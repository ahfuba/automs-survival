using Automs.Core.Content;
using Automs.Core.Items;
using Automs.Core.Meshing;
using Automs.Core.Saving;
using Automs.Core.World;
using Automs.Game.Audio;
using Automs.Game.Items;
using Godot;
using ImpactDamage = Automs.Core.Physics.ImpactDamage;

namespace Automs.Game.World;

/// <summary>
/// One cell of a block body, in the body's own cell coordinates. <see cref="Rotation"/>: how its
/// block is turned within the body, as in the world.
/// </summary>
public readonly record struct BodyBlock(Vector3I Local, ushort Id, bool Worked, byte Rotation = 0, byte Shape = 0);

/// <summary>
/// What a player is aiming at on a block body: the body, the cell hit and the face (in the body's
/// cell coordinates), where on it (<see cref="LocalPoint"/>, in the body's cells, for centring the
/// brush), and the node the body's cells are counted in.
/// </summary>
public readonly record struct BodyHit(int Body, Vector3I Local, Vector3I Face, Vector3 LocalPoint, ushort Block, Node3D Node, Vector3 Point, float Distance);

/// <summary>
/// Block bodies: groups of cells that came loose from the world and move as one rigid body. A
/// felled tree, a build whose support was knocked out, a chunk of undercut rock; later,
/// contraptions. They fall, tumble and land, and lie where they settle until chopped apart.
/// Bodies count in cells, like the world; the scene is in metres (<see cref="Cells"/>).
/// </summary>
/// <remarks>
/// <para><b>Impacts are per contact, where it is.</b> Each physics step, every contact point is
/// traced to the body's cell there. That cell's hit is how sharply its speed into the surface
/// changed, and the blow is that times its mass; what it hit (the ground, or another body) takes
/// the same blow (<see cref="ImpactDamage.Exchange"/>: momentum, and the weaker giving first).
/// Past a material's <see cref="Core.Physics.PhysicsMaterial.ImpactThreshold"/> a hit is damage:
/// it spreads around the cell like a crater, adds up over hits, and a cell that has taken more
/// than its toughness breaks (and drops). A broken cell soaks up its threshold's worth of the hit,
/// and the body keeps the rest of its speed, so a crash chews through fragile material and stops
/// at sturdy ones. Ground knocked out goes through <see cref="GroundBroken"/>. Damage shows as
/// cracks (on every client) and is saved; hard hits throw up dust.
/// Shattering material (leaves) on a body with wood in it crumples wherever it touches
/// anything, however gently, so a tree never ends up propped on its own crown.</para>
/// <para>When breaking cuts a body in two, each part becomes its own body.</para>
/// <para>The server simulates them; clients draw mirrors that follow the poses it sends (as with
/// items), with a static collider so players can stand on them and aim at them. Bodies are meshed
/// by the terrain mesher from their own cells, counted from the world cell where they came
/// loose, so they look and are textured exactly as they did in place.</para>
/// </remarks>
public partial class BlockBodies : Node3D
{
    public const uint BodyLayer = PhysicsLayers.Bodies;

    /// <summary>What to aim at bodies with: their colliders, and the leaves only aimed at (see <see cref="PhysicsLayers.Aim"/>).</summary>
    public const uint AimMask = PhysicsLayers.Bodies | PhysicsLayers.Aim;

    /// <summary>Bodies with more cells than this collide in half-metre boxes, so a felled tree stays cheap to simulate.</summary>
    private const int CoarseAbove = 4096;

    /// <summary>
    /// Bodies of up to this many cells (a few metres' worth) get continuous collision detection,
    /// so small fast pieces can't pass through thin ground. Bigger ones are too big to slip
    /// through anything, and for a felled tree it cost most of a frame every physics step.
    /// </summary>
    private const int ContinuousUpTo = 512;
    private const double StateInterval = 0.05;
    private const float GravityScale = 1.5f;    // falling a little faster than real feels heavier
    private const float BoxInset = 0.02f;       // colliders sit this far inside each face (see SetShapes)
    private const float LeafInset = 0.075f;     // shattering material's colliders sit further in, so crowns sink a little into what they land on
    private const int MaxBurstPoints = 256;     // particles come from at most this many broken cells
    private const float PuffSpeed = 6f;         // m/s: hits harder than this throw up dust
    private const double PuffInterval = 0.12;   // seconds: at most this often per body
    private const float SettleSpeed = 0.3f;     // m/s (and rad/s × reach): slower than this counts as settling
    private const double SettleDampAfter = 0.2; // seconds of settling before damping ramps up
    private const double SettleSleepAfter = 0.5; // seconds of settling before it's put to sleep
    private const float SettleDamp = 6f;
    private const float BaseAngularDamp = 0.3f;

    /// <summary>
    /// Angular damping of a felled tree's bare wood once its crown is off: a tangle of limbs
    /// doesn't roll like a ball (it tumbled twenty metres down a hillside).
    /// </summary>
    private const float BareTreeAngularDamp = 3f;

    private static float AngularDampOf(Body body) => body.Shed ? BareTreeAngularDamp : BaseAngularDamp;
    private const double ImpactGrace = 0.3;  // just after coming loose, settling onto what's below isn't an impact
    private const string BodyMeta = "block_body";

    private readonly GameContent _content;
    private readonly VoxelMesher _mesher;
    private readonly ItemSync _items;
    private readonly Dictionary<int, Body> _bodies = []; // server
    private readonly Dictionary<int, View> _views = [];  // clients
    private int _nextId = 1;
    private double _sinceState;

    public BlockBodies(GameContent content, VoxelMesher mesher, ItemSync items)
    {
        _content = content;
        _mesher = mesher;
        _items = items;
    }

    public BlockBodies() : this(null!, null!, null!) { }

    public bool IsServer { get; set; }
    public bool Networked { get; set; }
    public bool Draw { get; set; } = true;
    public TerrainCollision? Collision { get; set; }

    /// <summary>Prints every body's speed and state a few times a second (<c>--debug-bodies</c>), to check how they settle.</summary>
    public bool DebugLog { get; set; }
    private double _sinceDebug;

    public int Count => IsServer ? _bodies.Count : _views.Count;

    private VoxelWorld? _world;

    /// <summary>Watches the world, so bodies resting on blocks wake up when those blocks change.</summary>
    public void Attach(VoxelWorld world)
    {
        _world = world;
        world.RegionChanged += OnRegionChanged;
        world.FluidsChanged += OnFluidsChanged;
    }

    public override void _ExitTree()
    {
        if (_world is not null)
        {
            _world.RegionChanged -= OnRegionChanged;
            _world.FluidsChanged -= OnFluidsChanged;
        }
    }

    /// <summary>
    /// A body at rest sleeps, and the physics engine doesn't wake it when the terrain under it
    /// changes. So any change near a body wakes it: dig out its support and it falls again.
    /// </summary>
    private void OnRegionChanged(BlockPos min, BlockPos max)
    {
        if (!IsServer)
            return;
        WakeNear(Cells.Center(min, max), Cells.Extent(min, max).Length() / 2);
        // A changed cell starts over: damage was the old block's.
        if (_groundDamage.Count > 0)
        {
            if ((long)(max.X - min.X + 1) * (max.Y - min.Y + 1) * (max.Z - min.Z + 1) <= _groundDamage.Count)
            {
                foreach (var cell in VoxelWorld.Box(min, max))
                    ForgetGroundDamage(cell);
            }
            else
            {
                foreach (var cell in _groundDamage.Keys.Where(c => c.X >= min.X && c.X <= max.X && c.Y >= min.Y && c.Y <= max.Y && c.Z >= min.Z && c.Z <= max.Z).ToList())
                    ForgetGroundDamage(cell);
            }
        }
    }

    /// <summary>Wakes every body that reaches within <paramref name="reach"/> (plus a margin) of a point.</summary>
    private void WakeNear(Vector3 at, float reach)
    {
        foreach (var body in _bodies.Values)
        {
            var center = body.Rigid.Transform * body.Rigid.CenterOfMass;
            if (center.DistanceTo(at) <= body.Radius + reach + 0.7f)
                body.Rigid.Sleeping = false;
        }
    }

    /// <summary>Where each body that is moving (or waiting for ground to be built under it) is, and how far it reaches, so ground is built there.</summary>
    public IEnumerable<(Vector3 Center, float Radius)> MovingCenters()
    {
        foreach (var b in _bodies.Values)
            if (!b.Rigid.Sleeping || b.Rigid.Freeze)
                yield return (b.Rigid.Transform * b.Rigid.CenterOfMass, b.Radius);
    }

    /// <summary>The bodies being stepped this tick (a copy: stepping may add or remove bodies).</summary>
    private readonly List<Body> _ticking = [];

    /// <summary>Wakes the bodies around one that changed shape or went away: they may have rested on it.</summary>
    private void WakeAround(Body body) => WakeNear(body.Rigid.Transform * body.Rigid.CenterOfMass, body.Radius);

    // ── Server: creating ─────────────────────────────────────────────────────

    /// <summary>
    /// Turns cells (already removed from the world) into a body, at rest where they were.
    /// <paramref name="drops"/> says whether its cells drop items when they break. Returns its id.
    /// </summary>
    /// <remarks>
    /// With <paramref name="held"/>, it stays still until <see cref="Release"/>d: the caller takes
    /// the cells out of the world a frame later, to spread the work (the body looks just like them).
    /// </remarks>
    public int Spawn(IReadOnlyList<(BlockPos Pos, ushort Id, bool Worked, byte Rotation, byte Shape)> blocks, bool drops, PreparedBody? prepared = null, bool held = false)
    {
        if (!IsServer || blocks.Count == 0)
            return 0;
        // The blocks were just taken out of the world; take them out of its colliders too, or
        // the body starts inside them and is stopped dead (a felled tree wouldn't tip).
        Collision?.FlushEdits();
        Body body;
        if (prepared is not null && prepared.Local.Count == blocks.Count)
            body = Add(prepared.Origin, prepared.Local, new Transform3D(Basis.Identity, Cells.Corner(ToBlockPos(prepared.Origin))), drops, prepared.Model, prepared.Shapes, prepared.Mass);
        else
        {
            var origin = new Vector3I(blocks.Min(b => b.Pos.X), blocks.Min(b => b.Pos.Y), blocks.Min(b => b.Pos.Z));
            var local = blocks.Select(b => new BodyBlock(new Vector3I(b.Pos.X, b.Pos.Y, b.Pos.Z) - origin, b.Id, b.Worked, b.Rotation, b.Shape)).ToList();
            body = Add(origin, local, new Transform3D(Basis.Identity, Cells.Corner(ToBlockPos(origin))), drops);
        }
        if (held)
        {
            body.Held = true;
            body.Rigid.Freeze = true;
        }
        return body.Id;
    }

    /// <summary>Lets a body <see cref="Spawn"/>ed held start moving (once there is ground under it).</summary>
    public void Release(int id)
    {
        if (_bodies.TryGetValue(id, out var body))
            body.Held = false;
    }

    /// <summary>A body's model worked out ahead of <see cref="Spawn"/>, off the main thread (see <see cref="Prepare"/>).</summary>
    public sealed record PreparedBody(Vector3I Origin, List<BodyBlock> Local, MeshInstance3D? Model, ShapePlan Shapes, MassPlan Mass);

    /// <summary>
    /// Works out everything about cells about to become a body (its model, colliders and mass)
    /// on any thread, so making it on the main thread is quick. Pass the result to <see cref="Spawn"/>.
    /// </summary>
    public PreparedBody Prepare(IReadOnlyList<(BlockPos Pos, ushort Id, bool Worked, byte Rotation, byte Shape)> blocks)
    {
        var origin = new Vector3I(blocks.Min(b => b.Pos.X), blocks.Min(b => b.Pos.Y), blocks.Min(b => b.Pos.Z));
        var local = blocks.Select(b => new BodyBlock(new Vector3I(b.Pos.X, b.Pos.Y, b.Pos.Z) - origin, b.Id, b.Worked, b.Rotation, b.Shape)).ToList();
        return new PreparedBody(origin, local, Draw ? BuildModel(origin, local) : null, PlanShapes(local), PlanMass(local));
    }

    /// <summary>
    /// Starts a body tipping over: turning at <paramref name="spin"/> (radians per second) around
    /// <paramref name="pivot"/> (world). It's kept turning until it has tipped
    /// <see cref="TipDone"/> (or for <see cref="TipFor"/>), then falls freely: a felled tree
    /// dropping onto its stump landed flat on its foot and stood there.
    /// </summary>
    public void Tip(int id, Vector3 spin, Vector3 pivot)
    {
        if (!_bodies.TryGetValue(id, out var body) || spin.LengthSquared() < 1e-6f)
            return;
        var center = body.Rigid.Transform * body.Rigid.CenterOfMass;
        body.Rigid.AngularVelocity = spin;
        body.Rigid.LinearVelocity = spin.Cross(center - pivot);
        body.Tipping = (spin.Normalized(), spin.Length());
    }

    /// <summary>How far a tipping body is kept turning: the cosine of its tilt (30°).</summary>
    private const float TipDone = 0.87f;

    /// <summary>For how long at most a tipping body is kept turning, in seconds (it may be stuck against something).</summary>
    private const double TipFor = 4;

    /// <summary>Keeps a tipping body turning (see <see cref="Tip"/>).</summary>
    private static void KeepTipping(Body body)
    {
        if (body.Tipping is not { } tipping)
            return;
        var rigid = body.Rigid;
        if (body.Age > TipFor || CellFrame(body).Basis.Y.Normalized().Dot(Vector3.Up) < TipDone)
        {
            body.Tipping = null;
            return;
        }
        var along = rigid.AngularVelocity.Dot(tipping.Axis);
        if (along < tipping.Speed)
        {
            rigid.AngularVelocity += tipping.Axis * (tipping.Speed - along);
            rigid.Sleeping = false;
        }
    }

    private Body Add(Vector3I origin, List<BodyBlock> blocks, Transform3D transform, bool drops, MeshInstance3D? model = null, ShapePlan? shapes = null, MassPlan? mass = null, double age = 0)
    {
        var id = _nextId++;
        var rigid = new ContactBody
        {
            Name = $"Body{id}",
            Transform = transform,
            CollisionLayer = BodyLayer,
            CollisionMask = PhysicsLayers.BodyMask,
            ContactMonitor = true,
            MaxContactsReported = 32,
            ContinuousCd = blocks.Count <= ContinuousUpTo,
            AngularDamp = BaseAngularDamp,
            GravityScale = GravityScale,
            PhysicsMaterialOverride = new PhysicsMaterial(),
            CenterOfMassMode = RigidBody3D.CenterOfMassModeEnum.Custom,
        };
        rigid.SetMeta(BodyMeta, id);
        var cellsNode = new Node3D { Name = "Cells" };
        rigid.AddChild(cellsNode);
        var body = new Body(id, origin, blocks, rigid, cellsNode, drops) { Age = age, ReadyModel = model, ReadyShapes = shapes, ReadyMass = mass };
        Reshape(body);
        AddChild(rigid);
        _bodies[id] = body;
        if (Networked)
        {
            var cells = CellFrame(body);
            Rpc(MethodName.BodyAdded, id, origin, Pack(blocks), cells.Origin, PackRotation(cells.Basis.GetRotationQuaternion()));
        }
        return body;
    }

    /// <summary>Rebuilds a body's colliders, mass, center of mass and model from its cells.</summary>
    /// <param name="leavesOnly">Only leaves were taken off (see <see cref="ShedLeaves"/>): the wood's colliders stay as they are.</param>
    private void Reshape(Body body, bool leavesOnly = false)
    {
        var rigid = body.Rigid;
        var mass = body.ReadyMass ?? PlanMass(body.Blocks);
        body.ReadyMass = null;
        // The body is turned to its principal axes and centred on its centre of mass; its cells
        // (colliders, model) are turned back inside it, so they stay where they were.
        var cells = CellFrame(body);
        var (linear, spin, oldCenter) = (rigid.LinearVelocity, rigid.AngularVelocity, rigid.Transform * rigid.CenterOfMass);
        var oldFrame = body.Frame;
        body.Frame = mass.Frame;
        rigid.Transform = cells * body.Frame;
        body.CellsNode.Transform = body.Frame.AffineInverse();
        SetShapes(rigid, body.Blocks, leavesOnly, body.ReadyShapes, body.Frame.AffineInverse(), oldFrame.AffineInverse());
        body.ReadyShapes = null;
        rigid.Mass = mass.Mass;
        rigid.CenterOfMass = Vector3.Zero;
        rigid.Inertia = mass.Moments;
        // Moving the centre of mass doesn't change how the cells move: the new centre moves as
        // that point of the old body did.
        if (linear != Vector3.Zero || spin != Vector3.Zero)
            rigid.LinearVelocity = linear + spin.Cross(rigid.Transform.Origin - oldCenter);
        // One surface for the whole body: its materials' friction and bounce, weighted by mass.
        rigid.PhysicsMaterialOverride.Friction = mass.Friction;
        rigid.PhysicsMaterialOverride.Bounce = mass.Bounce;
        body.HasWood = mass.HasWood;
        body.Radius = mass.Radius;
        if (Draw)
        {
            if (body.Model is null)
            {
                // A new body is drawn at once (its cells just left the world).
                body.Model = body.ReadyModel ?? BuildModel(body.Origin, body.Blocks);
                body.ReadyModel = null;
                body.CellsNode.AddChild(body.Model);
            }
            else
            {
                // A changed one is remeshed in the background; it shows as it was until then.
                var version = ++body.ModelVersion;
                var blocks = body.Blocks;
                var origin = body.Origin;
                Workers.Run(() => BuildModel(origin, blocks)).ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully)
                        Callable.From(() =>
                        {
                            if (!IsInstanceValid(rigid) || version != body.ModelVersion || !_bodies.ContainsKey(body.Id))
                            {
                                t.Result.QueueFree();
                                return;
                            }
                            body.Model?.QueueFree();
                            body.Model = t.Result;
                            body.CellsNode.AddChild(body.Model);
                        }).CallDeferred();
                });
            }
        }
    }

    // ── Server: simulation ───────────────────────────────────────────────────

    public override void _PhysicsProcess(double delta)
    {
        if (!IsServer)
            return;
        ApplyLoads();
        _ticking.Clear();
        _ticking.AddRange(_bodies.Values);
        foreach (var body in _ticking)
        {
            body.Age += delta;
            var rigid = body.Rigid;
            if (!body.Held && !body.Grabbed && !rigid.Freeze && (body.SinceSpill += delta) >= SpillEvery)
            {
                body.SinceSpill = 0;
                if (SpillLoose(body) && !_bodies.ContainsKey(body.Id))
                    continue;
            }
            // Asleep, it needs no ground; awake, it waits (frozen) for ground to be built under it.
            // Pinned (the physgun) it hangs where it was left; grabbed, it goes where it's carried.
            var ready = !body.Held && !body.Pinned &&
                (body.Grabbed || (rigid.Sleeping && !rigid.Freeze) || (Collision?.IsReadyAt(rigid.Transform * rigid.CenterOfMass) ?? true));
            if (rigid.Freeze == ready)
                rigid.Freeze = !ready;
            if (!rigid.Freeze && !body.Grabbed)
            {
                KeepTipping(body);
                Float(body);
            }
            if (rigid.Sleeping && !body.CrushedBuried)
            {
                body.CrushedBuried = true;
                CrushBuried(body);
                if (!_bodies.ContainsKey(body.Id))
                    continue;
            }
            if (rigid.Freeze || rigid.Sleeping)
            {
                body.Previous = null;
                body.LastStart = body.LastPrevious = null;
                body.Settling = 0;
                continue;
            }
            body.CrushedBuried = false;
            if (body.Grabbed)
            {
                // Steered by a physgun its speed jumps every tick: that's not a hit.
                body.Previous = null;
                body.LastStart = body.LastPrevious = null;
                continue;
            }
            Impacts(body);
            if (_bodies.ContainsKey(body.Id) && body.Tipping is null && !body.Grabbed)
                Settle(body, delta);
        }
        ApplyHitsByOthers();
        SendCracks();

        _sinceDebug += delta;
        if (DebugLog && _sinceDebug >= 0.25)
        {
            _sinceDebug = 0;
            foreach (var b in _bodies.Values)
                GD.Print($"body {b.Id} age {b.Age:0.00}s blocks {b.Blocks.Count} speed {b.Rigid.LinearVelocity.Length():0.000} spin {b.Rigid.AngularVelocity.Length():0.000} "
                    + $"{(b.Held ? "held" : b.Rigid.Freeze ? "frozen (no ground yet)" : b.Rigid.Sleeping ? "asleep" : "awake")} pos {b.Rigid.Transform * b.Rigid.CenterOfMass:0.00}");
        }

        _sinceState += delta;
        if (_sinceState >= StateInterval && Networked && _bodies.Count > 0)
        {
            _sinceState = 0;
            SendPoses();
        }
    }

    /// <summary>
    /// Settle assist: once a body has been barely moving for a moment, it's damped hard and then
    /// put to sleep, so it comes to rest with weight instead of rocking, creeping or jittering.
    /// Anything that disturbs it (a hit, a change nearby) wakes it and resets this.
    /// </summary>
    private static void Settle(Body body, double delta)
    {
        var rigid = body.Rigid;
        var speed = rigid.LinearVelocity.Length() + rigid.AngularVelocity.Length() * Math.Min(body.Radius, 4f);
        if (speed > SettleSpeed || body.Age < ImpactGrace)
        {
            if (body.Settling > 0)
            {
                body.Settling = 0;
                rigid.LinearDamp = 0;
                rigid.AngularDamp = AngularDampOf(body);
            }
            return;
        }
        body.Settling += delta;
        if (body.Settling >= SettleSleepAfter)
        {
            rigid.LinearVelocity = Vector3.Zero;
            rigid.AngularVelocity = Vector3.Zero;
            rigid.LinearDamp = 0;
            rigid.AngularDamp = AngularDampOf(body);
            rigid.Sleeping = true;
            body.Settling = 0;
        }
        else if (body.Settling >= SettleDampAfter)
        {
            var ramp = (float)((body.Settling - SettleDampAfter) / (SettleSleepAfter - SettleDampAfter));
            rigid.LinearDamp = SettleDamp * ramp;
            rigid.AngularDamp = AngularDampOf(body) + SettleDamp * ramp;
        }
    }

    /// <summary>
    /// Finds the cells that hit something since the last step and breaks a clump around each that
    /// took more than it can. A broken clump soaks up its integrity's worth of the hit; the body
    /// gets the rest of its speed back, so it carries on into the gap.
    /// </summary>
    private void Impacts(Body body)
    {
        var rigid = body.Rigid;
        var transform = CellFrame(body);
        var now = Motion.Of(body);

        var broken = new HashSet<int>();
        var breaks = 0;
        var giveBack = Vector3.Zero;
        var loudest = (Hit: 0f, Point: Vector3.Zero, Index: -1, Other: (ushort?)null);
        var hitNow = new HashSet<Vector3I>();
        var groundHits = new Dictionary<BlockPos, float>();
        var stepDamage = new Dictionary<int, float>();
        var landings = new List<(int Index, Vector3 Change, float Own, float Threshold)>();
        if (body.Previous is { } previous && body.Age > ImpactGrace)
        {
            var inverse = transform.AffineInverse();
            // First what touched what: each of this body's cells, once per thing it touched.
            var touches = new List<(int Index, Vector3 Point, Vector3 Change, int Partner, BlockPos? Ground, int PartnerIndex)>();
            var touching = new Dictionary<int, HashSet<int>>(); // per thing touched (GroundPartner for the ground): which of our cells
            var seen = new Dictionary<(Vector3I, int), int>(); // where in touches, so the hardest contact of a pair is the one kept
            foreach (var (point, normal, collider) in rigid.Contacts)
            {
                if (BlockAt(body, inverse * point, inverse.Basis * normal) is not { } index)
                    continue;
                var local = body.Blocks[index].Local;
                // What it hit: another body (and its cell there), or the world's ground (and which cell).
                var partner = GroundPartner;
                var partnerIndex = -1;
                BlockPos? ground = null;
                if (BodyOf(collider) is { } otherId && otherId != body.Id && _bodies.TryGetValue(otherId, out var other))
                {
                    var otherInverse = CellFrame(other).AffineInverse();
                    if (BlockAt(other, otherInverse * point, otherInverse.Basis * normal) is not { } j)
                        continue;
                    (partner, partnerIndex) = (otherId, j);
                }
                else
                    ground = GroundAt(point, normal);
                // How sharply it was stopped against the surface. Contacts are reported a step
                // after the collision changed the speed, so the change may be last step's (unless
                // that one was counted last step already: damage adds up, so it mustn't count twice).
                var change = (now.At(local) - previous.At(local)).Project(normal);
                if (body.LastStart is { } lastStart && body.LastPrevious is { } lastPrevious && !body.HitLast.Contains(local))
                {
                    var earlier = (lastStart.At(local) - lastPrevious.At(local)).Project(normal);
                    if (earlier.Length() > change.Length())
                        change = earlier;
                }
                // A cell touching on several faces at once (landing beside a wall) is reported once per
                // face; the one it was stopped against is the hardest, not whichever came first.
                if (seen.TryGetValue((local, partner), out var at))
                {
                    if (change.Length() > touches[at].Change.Length())
                        touches[at] = (index, point, change, partner, ground, partnerIndex);
                }
                else
                {
                    seen[(local, partner)] = touches.Count;
                    touches.Add((index, point, change, partner, ground, partnerIndex));
                }
                if (change.Length() > CountedHit)
                    hitNow.Add(local); // counted this step: not again next step as a late contact
                (touching.TryGetValue(partner, out var cells) ? cells : touching[partner] = []).Add(index);
            }

            foreach (var (index, point, change, partner, ground, partnerIndex) in touches)
            {
                var hit = change.Length();
                var block = body.Blocks[index];
                var material = _content.Block(block.Id).Material;
                var other = partner == GroundPartner ? null : _bodies[partner];
                var otherBlock = other?.Blocks[partnerIndex];
                var otherId = otherBlock?.Id ?? (ground is { } on ? _world!.GetBlock(on) : (ushort?)null);
                if (hit > loudest.Hit)
                    loudest = (hit, point, index, otherId);
                if (material.Shatters && body.HasWood)
                {
                    // A felled tree's leaves have no colliders (see SetShapes), so this is wood
                    // touching beside them. They burst off together when it lands hard (below),
                    // keeping their weight until then so the tree tips over. Crumpling them a
                    // clump at a time re-split and reshaped the whole tree each time: a freeze.
                    continue;
                }
                // Two bodies meeting: the blow is worked out once a step, by whichever saw it first
                // (and not again the step after, when the same contact may be reported late).
                if (other is not null)
                {
                    var pair = (Math.Min(body.Id, partner), Math.Max(body.Id, partner));
                    if (_pairsLast.Contains(pair) || (_pairsNow.TryGetValue(pair, out var owner) && owner != body.Id))
                        continue;
                    _pairsNow[pair] = body.Id;
                }
                var own = new ImpactDamage.Side(material, CellMass(block), body.Damage.GetValueOrDefault(block.Local));
                float hitOwn, hitOther = 0;
                if (other is not null)
                {
                    var b = otherBlock!.Value;
                    var massOther = other.Rigid.Freeze || other.Held ? float.PositiveInfinity : other.Rigid.Mass;
                    var theirs = new ImpactDamage.Side(_content.Block(b.Id).Material, CellMass(b), other.Damage.GetValueOrDefault(b.Local));
                    (hitOwn, hitOther) = ImpactDamage.Exchange(rigid.Mass, massOther, hit, touching[partner].Count, own, theirs);
                }
                else if (otherId is { } groundId && _content.IsSolid(groundId))
                {
                    var g = ground!.Value;
                    var theirs = new ImpactDamage.Side(_content.Block(groundId).Material, CellMass(groundId, _world!.GetShape(g)), _groundDamage.GetValueOrDefault(g));
                    (hitOwn, hitOther) = ImpactDamage.Exchange(rigid.Mass, float.PositiveInfinity, hit, touching[partner].Count, own, theirs);
                    if (hitOther > groundHits.GetValueOrDefault(g))
                        groundHits[g] = hitOther;
                }
                else
                    continue; // ground just knocked out (its collider lags a step behind): nothing there to hit
                if (other is not null && hitOther > 0)
                    HitOther(other, otherBlock!.Value.Local, hitOther);
                if (hitOwn <= material.ImpactThreshold)
                    continue;
                // The damage spreads around where it landed, like a crater. A cell reached from
                // several contacts at once (a flat face landing) takes the hardest, not the sum.
                landings.Add((index, change, hitOwn, material.ImpactThreshold));
                foreach (var (x, y, z, share) in ImpactDamage.Around(material.Spread))
                {
                    var i = body.IndexOf(block.Local + new Vector3I(x, y, z));
                    if (i < 0)
                        continue;
                    var m = _content.Block(body.Blocks[i].Id).Material;
                    if (m.Shatters && body.HasWood)
                        continue;
                    var damage = ImpactDamage.Damage(hitOwn, m, share);
                    if (damage > stepDamage.GetValueOrDefault(i))
                        stepDamage[i] = damage;
                }
            }
        }
        // It adds up over hits: past its toughness a cell breaks.
        foreach (var (i, damage) in stepDamage)
            if (AddDamage(body, i, damage))
                broken.Add(i);
        foreach (var (index, change, own, threshold) in landings)
            if (broken.Contains(index))
            {
                breaks++;
                giveBack -= change * (1 - threshold / own); // the part of the hit this block didn't absorb
            }
        body.HitLast = hitNow;
        if (groundHits.Count > 0)
            DamageGround(groundHits);

        // A hard hit throws up dust and chips, of the body and of what it hit.
        if (loudest.Hit > PuffSpeed && body.Age - body.LastPuff > PuffInterval && loudest.Index >= 0)
        {
            body.LastPuff = body.Age;
            Puff(loudest.Point, loudest.Hit, body.Blocks[loudest.Index].Id, loudest.Other);
        }

        // A felled tree's crown bursts off when it hits the ground, leaving the wood to chop. Not
        // while it's still upright: its foot thumping down off the stump took the crown's weight
        // away, and the bare tree stood there balanced instead of falling.
        if (body.HasWood && !body.Shed && loudest.Hit > ShedHit && transform.Basis.Y.Normalized().Dot(Vector3.Up) < ShedTilt)
            ShedLeaves(body, broken);

        if (loudest.Hit > NoiseSpeed && body.Age - body.LastNoise > NoiseInterval)
        {
            body.LastNoise = body.Age;
            var leaves = _content.Block(body.Blocks[loudest.Index].Id).Sound == BlockSound.Leaves;
            Noise(leaves ? NoiseKind.Rustle : NoiseKind.Thud, loudest.Point, Mathf.Clamp((loudest.Hit - NoiseSpeed) / 8f, 0f, 1f), body.Blocks.Count);
        }

        // This step's motion and the last, for the contacts the next step reports.
        body.LastStart = body.Previous is null ? null : now;
        body.LastPrevious = body.Previous;
        if (broken.Count > 0)
        {
            // Carry on into the gap the broken cells leave, but only if nothing else of the body
            // is held up in that direction. Otherwise there is no gap: a log lying on the ground
            // under its shattering leaves was shoved back into the ground every step, so it
            // jittered and sank.
            // And never more than the body's own speed lost that way: a hit at the tip of a
            // spinning crown is mostly spin, and handing it all back as speed flung bodies away.
            if (giveBack.LengthSquared() > 1e-6f && body.Previous is { } before && !Blocked(body, broken, giveBack))
            {
                var along = giveBack.Normalized();
                var lost = Math.Max(0f, before.Linear.Dot(along) - rigid.LinearVelocity.Dot(along));
                rigid.LinearVelocity += along * Math.Min(giveBack.Length() / breaks, lost);
            }
            Break(body, broken, body.Drops);
        }
        // Remember how it moves, as it carries on, to measure the next hit against.
        if (_bodies.ContainsKey(body.Id))
            body.Previous = Motion.Of(body);
    }

    /// <summary>The world cell a body touches at a contact (world point and normal), if it's solid ground.</summary>
    private BlockPos? GroundAt(Vector3 point, Vector3 normal)
    {
        if (_world is null)
            return null;
        // The normal may point either way: the solid side is the ground.
        foreach (var offset in new[] { 0.05f, -0.05f, 0.15f, -0.15f })
        {
            var cell = Cells.At(point + normal.Normalized() * offset);
            if (_world.IsSolid(cell))
                return cell;
        }
        return null;
    }

    /// <summary>Hits slower than this (m/s) are just resting contact, not counted as a hit (see <c>HitLast</c>).</summary>
    private const float CountedHit = 0.5f;

    /// <summary>Stands for the ground among the bodies a body touches.</summary>
    private const int GroundPartner = 0;

    /// <summary>Pairs of bodies whose blow was worked out this step (by which of the two), and last step's.</summary>
    private Dictionary<(int, int), int> _pairsNow = [];
    private HashSet<(int, int)> _pairsLast = [];

    /// <summary>This step's damage to bodies hit by others (the hardest per cell), applied after every body has moved.</summary>
    private readonly Dictionary<int, Dictionary<Vector3I, float>> _hitByOthers = [];

    /// <summary>A cell's mass (kg): its material's weight per block, less for a thin branch.</summary>
    private float CellMass(ushort id, byte shape) => _content.Block(id).Material.Density * Brush.Share(_content, id, shape);

    private float CellMass(BodyBlock block) => CellMass(block.Id, block.Shape);

    /// <summary>Another body's cell took a hit (see <see cref="Impacts"/>): its damage spreads in that body, applied after this step.</summary>
    private void HitOther(Body other, Vector3I local, float hit)
    {
        var at = other.IndexOf(local);
        if (at < 0)
            return;
        var material = _content.Block(other.Blocks[at].Id).Material;
        if (hit <= material.ImpactThreshold)
            return;
        var cells = _hitByOthers.TryGetValue(other.Id, out var known) ? known : _hitByOthers[other.Id] = [];
        foreach (var (x, y, z, share) in ImpactDamage.Around(material.Spread))
        {
            var cell = local + new Vector3I(x, y, z);
            var i = other.IndexOf(cell);
            if (i < 0)
                continue;
            var m = _content.Block(other.Blocks[i].Id).Material;
            if (m.Shatters && other.HasWood)
                continue;
            var damage = ImpactDamage.Damage(hit, m, share);
            if (damage > cells.GetValueOrDefault(cell))
                cells[cell] = damage;
        }
    }

    /// <summary>The damage bodies took from others this step: added up, and cells past their toughness broken out.</summary>
    private void ApplyHitsByOthers()
    {
        foreach (var (id, cells) in _hitByOthers)
        {
            if (!_bodies.TryGetValue(id, out var body))
                continue;
            var broken = new HashSet<int>();
            foreach (var (cell, damage) in cells)
                if (body.IndexOf(cell) is var i and >= 0 && AddDamage(body, i, damage))
                    broken.Add(i);
            if (broken.Count > 0)
            {
                body.Rigid.Sleeping = false;
                Break(body, broken, body.Drops);
            }
        }
        _hitByOthers.Clear();
        _pairsLast = [.. _pairsNow.Keys];
        _pairsNow = [];
    }

    /// <summary>Adds damage to a body's cell; true if that breaks it (its damage is then forgotten).</summary>
    private bool AddDamage(Body body, int index, float damage)
    {
        var block = body.Blocks[index];
        var total = body.Damage.GetValueOrDefault(block.Local) + damage;
        MarkCrack(body.Id, block.Local);
        if (ImpactDamage.Breaks(total, _content.Block(block.Id).Material))
        {
            body.Damage.Remove(block.Local);
            return true;
        }
        body.Damage[block.Local] = total;
        return false;
    }

    // ── Cracks: damage shown ─────────────────────────────────────────────────

    /// <summary>Where cracks are drawn (players' breaking uses it too). Null: none drawn.</summary>
    public BreakCracks? Cracks { get; set; }

    /// <summary>At most this many damaged cells show cracks at once (each is a handful of decals).</summary>
    private const int MaxCracks = 512;

    /// <summary>Crack keys start here, clear of the players' own (their peer ids).</summary>
    private long _nextCrackKey = 1L << 40;

    /// <summary>The cracks shown, by body (0 for the ground) and cell.</summary>
    private readonly Dictionary<(int Body, Vector3I Cell), long> _crackKeys = [];

    /// <summary>Server: cells whose damage changed this step, by body (0 for the ground), to send.</summary>
    private readonly Dictionary<int, HashSet<Vector3I>> _cracksToSend = [];

    private void MarkCrack(int body, Vector3I cell) =>
        (_cracksToSend.TryGetValue(body, out var cells) ? cells : _cracksToSend[body] = []).Add(cell);

    private static Vector3I ToVector(BlockPos p) => new(p.X, p.Y, p.Z);

    private void SetGroundDamage(BlockPos cell, float damage)
    {
        // Past the limit the oldest is forgotten (it heals), so it can't grow without end.
        if (_groundDamage.Count >= MaxGroundDamage && !_groundDamage.ContainsKey(cell))
            ForgetGroundDamage(_groundDamage.Keys.First());
        _groundDamage[cell] = damage;
        MarkCrack(0, ToVector(cell));
    }

    private void ForgetGroundDamage(BlockPos cell)
    {
        if (_groundDamage.Remove(cell))
            MarkCrack(0, ToVector(cell));
    }

    /// <summary>How far a block is to breaking (0–1), for the crack stage; 0 for no damage.</summary>
    private float Fraction(ushort id, float damage)
    {
        var toughness = _content.Block(id).Material.Toughness;
        return damage <= 0 || !_content.IsSolid(id) || float.IsPositiveInfinity(toughness) || toughness <= 0
            ? 0 : Math.Clamp(damage / toughness, 0.02f, 0.99f);
    }

    private (int[] Cells, float[] Fractions) GroundCrackData(IEnumerable<BlockPos> cells)
    {
        var flat = new List<int>();
        var fractions = new List<float>();
        foreach (var c in cells)
        {
            flat.AddRange([c.X, c.Y, c.Z]);
            fractions.Add(_world is null ? 0 : Fraction(_world.GetBlock(c), _groundDamage.GetValueOrDefault(c)));
        }
        return (flat.ToArray(), fractions.ToArray());
    }

    private (int[] Cells, float[] Fractions) BodyCrackData(Body? body, IEnumerable<Vector3I> cells)
    {
        var flat = new List<int>();
        var fractions = new List<float>();
        foreach (var c in cells)
        {
            flat.AddRange([c.X, c.Y, c.Z]);
            var i = body?.IndexOf(c) ?? -1;
            fractions.Add(i < 0 ? 0 : Fraction(body!.Blocks[i].Id, body.Damage.GetValueOrDefault(c)));
        }
        return (flat.ToArray(), fractions.ToArray());
    }

    /// <summary>Server: sends this step's damage changes to everyone (and shows them here, if drawing).</summary>
    private void SendCracks()
    {
        foreach (var (id, changed) in _cracksToSend)
        {
            var (cells, fractions) = id == 0
                ? GroundCrackData(changed.Select(c => new BlockPos(c.X, c.Y, c.Z)))
                : BodyCrackData(_bodies.GetValueOrDefault(id), changed);
            if (Draw)
                ShowCracks(id, cells, fractions);
            if (Networked)
            {
                if (id == 0)
                    Rpc(MethodName.GroundCracks, cells, fractions);
                else
                    Rpc(MethodName.BodyCracks, id, cells, fractions);
            }
        }
        _cracksToSend.Clear();
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void GroundCracks(int[] cells, float[] fractions) => ShowCracks(0, cells, fractions);

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void BodyCracks(int id, int[] cells, float[] fractions) => ShowCracks(id, cells, fractions);

    /// <summary>
    /// Shows (or, at 0, takes away) cracks on damaged cells: of the ground (body 0) or of a body,
    /// on its model so they move with it. The more damaged, the further the cracks have run.
    /// </summary>
    private void ShowCracks(int body, int[] cells, float[] fractions)
    {
        if (Cracks is null || !Draw)
            return;
        var node = body == 0 ? null : IsServer ? _bodies.GetValueOrDefault(body)?.CellsNode : _views.GetValueOrDefault(body)?.Node;
        if (body != 0 && node is null)
            return;
        for (var i = 0; i < fractions.Length && i * 3 + 2 < cells.Length; i++)
        {
            var cell = new Vector3I(cells[i * 3], cells[i * 3 + 1], cells[i * 3 + 2]);
            var known = _crackKeys.TryGetValue((body, cell), out var key);
            if (fractions[i] <= 0)
            {
                if (known)
                {
                    Cracks.Hide(key);
                    _crackKeys.Remove((body, cell));
                }
                continue;
            }
            if (!known)
            {
                if (_crackKeys.Count >= MaxCracks)
                    continue;
                key = _nextCrackKey++;
                _crackKeys[(body, cell)] = key;
            }
            if (body == 0)
            {
                var at = new BlockPos(cell.X, cell.Y, cell.Z);
                Cracks.Show(key, at, at, fractions[i]);
            }
            else
                Cracks.ShowOn(key, node!, cell, cell, fractions[i]);
        }
    }

    /// <summary>Takes away every crack shown on a body (it's gone).</summary>
    private void ForgetCracks(int body)
    {
        foreach (var (k, key) in _crackKeys.Where(e => e.Key.Body == body).ToList())
        {
            Cracks?.Hide(key);
            _crackKeys.Remove(k);
        }
    }

    /// <summary>How many damaged cells show cracks here (for checks).</summary>
    public int CracksShown => _crackKeys.Count;

    /// <summary>Whether a world cell (body 0) or a body's cell shows cracks here (for checks).</summary>
    public bool ShowsCrack(int body, Vector3I cell) => _crackKeys.ContainsKey((body, cell));

    /// <summary>The ground's impact damage, for saving.</summary>
    public List<Core.Saving.GroundDamageRecord> GroundDamageRecords() =>
        _groundDamage.Select(e => new Core.Saving.GroundDamageRecord { X = e.Key.X, Y = e.Key.Y, Z = e.Key.Z, Damage = e.Value }).ToList();

    /// <summary>Puts back the ground's impact damage from a save.</summary>
    public void LoadGroundDamage(IEnumerable<Core.Saving.GroundDamageRecord> records)
    {
        foreach (var r in records)
            if (r.Damage > 0)
                SetGroundDamage(new BlockPos(r.X, r.Y, r.Z), r.Damage);
    }

    /// <summary>Damage built up in world cells by bodies landing on them (server), cleared when a cell changes.</summary>
    private readonly Dictionary<BlockPos, float> _groundDamage = [];

    /// <summary>More damaged cells than this and the oldest damage is forgotten (it heals), so it can't grow without end.</summary>
    private const int MaxGroundDamage = 4096;

    /// <summary>World cells knocked out by bodies landing on them (server). The session takes them out of the world.</summary>
    public event Action<List<(BlockPos Pos, ushort Id)>>? GroundBroken;

    /// <summary>
    /// The ground a body hit takes its share of the blow (see <see cref="ImpactDamage.Exchange"/>):
    /// it adds up, spreads around where it landed, and past its toughness the block is knocked
    /// out (dropping, as if mined). Unbreakable blocks never are.
    /// </summary>
    private void DamageGround(Dictionary<BlockPos, float> hits)
    {
        var world = _world!;
        var stepDamage = new Dictionary<BlockPos, float>();
        foreach (var (at, hit) in hits)
        {
            var landedOn = _content.Block(world.GetBlock(at));
            if (!landedOn.IsBreakable || hit <= landedOn.Material.ImpactThreshold)
                continue;
            foreach (var (x, y, z, share) in ImpactDamage.Around(landedOn.Material.Spread))
            {
                var cell = at.Offset(x, y, z);
                var id = world.GetBlock(cell);
                if (!_content.IsSolid(id) || !_content.Block(id).IsBreakable)
                    continue;
                // The hardest of this step's hits that reach it, not their sum (see Impacts).
                var damage = ImpactDamage.Damage(hit, _content.Block(id).Material, share);
                if (damage > stepDamage.GetValueOrDefault(cell))
                    stepDamage[cell] = damage;
            }
        }
        var broken = new List<(BlockPos, ushort)>();
        foreach (var (cell, damage) in stepDamage)
        {
            var id = world.GetBlock(cell);
            var total = _groundDamage.GetValueOrDefault(cell) + damage;
            if (ImpactDamage.Breaks(total, _content.Block(id).Material))
            {
                ForgetGroundDamage(cell);
                broken.Add((cell, id));
            }
            else
                SetGroundDamage(cell, total);
        }
        if (broken.Count == 0)
            return;
        // Bits fly from it, as from a broken body block.
        var points = broken.Select(b => Cells.Center(b.Item1, b.Item1)).ToArray();
        var colors = broken.Select(b => BlockColor(b.Item2)).ToArray();
        if (Draw && IsInsideTree())
            Burst(points, colors);
        if (Networked)
            Rpc(MethodName.Burst, points, colors);
        // After this step: taking cells out may shake bodies loose, which changes the body list.
        Callable.From(() => GroundBroken?.Invoke(broken)).CallDeferred();
    }

    /// <summary>Dust and chips thrown up where a body hit something hard: more the harder the hit.</summary>
    private void Puff(Vector3 at, float hit, ushort block, ushort? ground)
    {
        var count = Math.Clamp((int)((hit - PuffSpeed) / 3f) + 1, 1, 6);
        var points = new List<Vector3>();
        var colors = new List<Color>();
        foreach (var id in ground is { } g && _content.IsSolid(g) ? [block, g] : new[] { block })
            for (var i = 0; i < count; i++)
            {
                points.Add(at);
                colors.Add(BlockColor(id));
            }
        Puffs++;
        if (Draw && IsInsideTree())
            Burst(points, colors);
        if (Networked)
            Rpc(MethodName.Burst, points.ToArray(), colors.ToArray());
    }

    /// <summary>The impact damage a world cell has taken so far (server; 0 when none).</summary>
    public float GroundDamage(BlockPos cell) => _groundDamage.GetValueOrDefault(cell);

    /// <summary>The impact damage a body's cell has taken so far (server; 0 when none).</summary>
    public float DamageOf(int id, Vector3I local) => _bodies.TryGetValue(id, out var b) ? b.Damage.GetValueOrDefault(local) : 0;

    /// <summary>How many dust puffs hard hits have thrown up (server), for checks.</summary>
    public int Puffs { get; private set; }

    /// <summary>Whether a cell not in <paramref name="broken"/> touches something that stops the body moving along <paramref name="motion"/>.</summary>
    private static bool Blocked(Body body, HashSet<int> broken, Vector3 motion)
    {
        var inverse = CellFrame(body).AffineInverse();
        var along = motion.Normalized();
        foreach (var (point, normal, _) in body.Rigid.Contacts)
        {
            if (Mathf.Abs(normal.Normalized().Dot(along)) < 0.5f)
                continue;
            if (BlockAt(body, inverse * point, inverse.Basis * normal) is { } index && !broken.Contains(index))
                return true;
        }
        return false;
    }

    /// <summary>The body's cell at a contact point (body-local, in metres), looking just inside the surface.</summary>
    private static int? BlockAt(Body body, Vector3 point, Vector3 normal)
    {
        foreach (var offset in new[] { 0f, -0.03f, 0.03f, -0.08f, 0.08f })
        {
            var index = body.IndexOf(CellAt(point + normal * offset));
            if (index >= 0)
                return index;
        }
        // Big bodies collide in half-metre boxes, which may stick out past their cells: any cell next to it.
        var near = CellAt(point - normal * 0.05f);
        for (var z = -1; z <= 1; z++)
        for (var y = -1; y <= 1; y++)
        for (var x = -1; x <= 1; x++)
            if (body.IndexOf(near + new Vector3I(x, y, z)) is var i and >= 0)
                return i;
        return null;
    }

    private void SendPoses()
    {
        var moving = new List<Body>();
        var settled = new List<Body>();
        foreach (var b in _bodies.Values)
        {
            if (!b.Rigid.Sleeping && !b.Rigid.Freeze)
            {
                moving.Add(b);
                b.SentResting = false;
            }
            else if (!b.SentResting)
            {
                settled.Add(b);
                b.SentResting = true;
            }
        }
        if (moving.Count > 0)
            Rpc(MethodName.BodyPoses, moving.Select(b => b.Id).ToArray(), moving.Select(b => CellFrame(b).Origin).ToArray(),
                moving.Select(b => PackRotation(CellFrame(b).Basis.GetRotationQuaternion())).ToArray());
        if (settled.Count > 0)
            Rpc(MethodName.BodyPosesSettled, settled.Select(b => b.Id).ToArray(), settled.Select(b => CellFrame(b).Origin).ToArray(),
                settled.Select(b => PackRotation(CellFrame(b).Basis.GetRotationQuaternion())).ToArray());
    }

    /// <summary>
    /// Breaks cells out of a body: they drop as items (if <paramref name="drops"/>, added up per
    /// material) and burst into bits. If what remains is in several parts, each becomes its own
    /// body, moving as it was.
    /// </summary>
    private void Break(Body body, HashSet<int> gone, bool drops, bool burst = true)
    {
        var rigid = body.Rigid;
        var rest = Enumerable.Range(0, body.Blocks.Count).Where(i => !gone.Contains(i)).ToList();
        var parts = TreeFelling.Pieces(rest.Select(i => ToBlockPos(body.Blocks[i].Local)).ToList())
            .Select(part => part.Select(j => rest[j]).ToList()).ToList();

        var center = rigid.Transform * rigid.CenterOfMass;
        // Read once: reshaping takes the body out of the physics world for a moment.
        var (linear, spin) = (rigid.LinearVelocity, rigid.AngularVelocity);
        Vector3 VelocityAt(Vector3 at) => linear + spin.Cross(at - center);
        var points = new List<Vector3>();
        var colors = new List<Color>();
        var dropped = new Dictionary<int, (int Cells, Vector3 Sum)>();
        var step = Math.Max(1, gone.Count / MaxBurstPoints);
        var k = 0;
        var transform = CellFrame(body); // once: each read of it is a call into the engine
        foreach (var i in gone)
        {
            var block = body.Blocks[i];
            if (body.Damage.Remove(block.Local))
                MarkCrack(body.Id, block.Local);
            var at = transform * Center(block.Local);
            if (burst && k++ % step == 0)
            {
                points.Add(at);
                colors.Add(BlockColor(block.Id));
            }
            var drop = _content.DropOf(block.Id);
            if (drops && drop != GameContent.NoItem)
                dropped[drop] = dropped.TryGetValue(drop, out var d) ? (d.Cells + 1, d.Sum + at) : (1, at);
        }
        // What broke drops as one stack per material, from the middle of where it was.
        var random = Random.Shared;
        foreach (var (item, (cells, sum)) in dropped)
        {
            var at = sum / cells;
            var max = Math.Max(1, _content.Item(item).MaxStack);
            for (var left = cells; left > 0; left -= max)
            {
                var velocity = VelocityAt(at) * 0.5f + new Vector3(random.NextSingle() - 0.5f, 1.5f + random.NextSingle(), random.NextSingle() - 0.5f);
                _items.Spawn(new ItemStack(item, Math.Min(left, max)), at, transform.Basis.GetRotationQuaternion(), velocity, Vector3.Zero, 0.4);
            }
        }
        if (points.Count > 0 && gone.Any(i => _content.Block(body.Blocks[i].Id).Sound == BlockSound.Leaves))
            Noise(NoiseKind.Rustle, points[0], 0.5f, gone.Count);
        if (Draw && IsInsideTree() && points.Count > 0)
            Burst(points, colors);
        if (Networked && points.Count > 0)
            Rpc(MethodName.Burst, points.ToArray(), colors.ToArray());
        WakeAround(body);

        if (parts.Count == 0)
        {
            Remove(body);
            return;
        }

        // The biggest part stays this body; the others split off, each moving as that part was.
        var blocks = body.Blocks;
        for (var p = 1; p < parts.Count; p++)
        {
            var split = Add(body.Origin, parts[p].Select(i => blocks[i]).ToList(), transform, body.Drops, age: body.Age);
            split.Rigid.LinearVelocity = VelocityAt(split.Rigid.Transform * split.Rigid.CenterOfMass);
            split.Rigid.AngularVelocity = spin;
            // The damage its cells had taken goes with them.
            foreach (var b in split.Blocks)
                if (body.Damage.Remove(b.Local, out var damage))
                {
                    split.Damage[b.Local] = damage;
                    MarkCrack(body.Id, b.Local);
                    MarkCrack(split.Id, b.Local);
                }
            split.Previous = Motion.Of(split);
        }
        body.Blocks = parts[0].Select(i => blocks[i]).ToList();
        Reshape(body, leavesOnly: parts.Count == 1 && gone.All(i => _content.Block(blocks[i].Id).Material.Shatters));
        rigid.LinearVelocity = VelocityAt(rigid.Transform * rigid.CenterOfMass);
        rigid.AngularVelocity = spin;
        rigid.Sleeping = false;
        if (Networked)
            Rpc(MethodName.BodyShape, body.Id, Pack(body.Blocks));
    }

    private void Remove(Body body)
    {
        if (!_bodies.Remove(body.Id))
            return;
        ForgetCracks(body.Id);
        _cracksToSend.Remove(body.Id);
        body.Rigid.QueueFree();
        if (Networked)
            Rpc(MethodName.BodyRemoved, body.Id);
    }

    // ── Server: chopping ─────────────────────────────────────────────────────

    /// <summary>Where a body's cell is now (its center), or null if there is no such cell.</summary>
    public Vector3? BlockCenter(int id, Vector3I local) =>
        _bodies.TryGetValue(id, out var body) && body.IndexOf(local) >= 0 ? CellFrame(body) * Center(local) : null;

    /// <summary>Where a body's cell would be now (its center), whether or not anything is there; null if no such body.</summary>
    public Vector3? CellCenter(int id, Vector3I local)
    {
        // The server's body, or a client's view of it.
        Node3D? node = IsServer ? _bodies.GetValueOrDefault(id)?.CellsNode : _views.GetValueOrDefault(id)?.Node;
        return node is null ? null : node.GlobalTransform * Center(local);
    }

    /// <summary>
    /// A player placed a block onto a body: it becomes part of it and moves with it. Refused
    /// where the body already has a cell, or where the new cell would sit in the ground.
    /// </summary>
    public bool AddBlock(int id, Vector3I local, ushort block, byte rotation)
    {
        if (!_bodies.TryGetValue(id, out var body) || body.IndexOf(local) >= 0)
            return false;
        var at = CellFrame(body) * Center(local);
        if (_world is not null && _content.IsSolid(_world.GetBlock(Cells.At(at))))
            return false;
        body.Blocks = [.. body.Blocks, new BodyBlock(local, block, true, rotation)];
        body.ReadyShapes = null;
        body.ReadyMass = null;
        Reshape(body);
        body.Rigid.Sleeping = false;
        if (Networked)
            Rpc(MethodName.BodyShape, body.Id, Pack(body.Blocks));
        return true;
    }

    // ── Server: weight and knocks from players, items and sand ───────────────

    /// <summary>What presses on each body: gathered this tick, applied at the start of the next.</summary>
    private Dictionary<int, Pressure> _gathering = [], _pressing = [];

    /// <summary>A force and its turning effect about a body's centre of mass, summed over everything pressing on it.</summary>
    private readonly record struct Pressure(Vector3 Force, Vector3 Torque)
    {
        public Pressure Plus(Pressure other) => new(Force + other.Force, Torque + other.Torque);

        /// <summary>
        /// Whether two loads differ enough to matter: a player stepping on or off, a stack of
        /// items landing. A body asleep under one load isn't woken for the same load again.
        /// </summary>
        public bool Differs(Pressure other) => (Force - other.Force).Length() > 20f || (Torque - other.Torque).Length() > 20f;
    }

    /// <summary>
    /// Server: something that isn't a body (a player standing, an item lying) presses on a body
    /// with <paramref name="force"/> (newtons, world) at <paramref name="point"/> (world) this
    /// tick. Called every tick it rests there; it is applied the next.
    /// </summary>
    public void Press(int id, Vector3 point, Vector3 force)
    {
        if (!_bodies.TryGetValue(id, out var body))
            return;
        var load = new Pressure(force, (point - body.Rigid.Transform * body.Rigid.CenterOfMass).Cross(force));
        _gathering[id] = _gathering.TryGetValue(id, out var sum) ? sum.Plus(load) : load;
    }

    /// <summary>
    /// Server: a sudden knock on a body: <paramref name="impulse"/> (newton-seconds, world) at
    /// <paramref name="point"/>, as something lands on it or hits it. Wakes it.
    /// </summary>
    public void Strike(int id, Vector3 point, Vector3 impulse)
    {
        if (!_bodies.TryGetValue(id, out var body) || body.Rigid.Freeze || impulse.LengthSquared() < 1e-6f)
            return;
        body.Rigid.Sleeping = false;
        body.Settling = 0;
        body.Rigid.ApplyImpulse(impulse, point - body.Rigid.GlobalPosition);
        if (DebugLog)
            GD.Print($"body {body.Id}: struck with {impulse.Length():0} N·s");
    }

    /// <summary>The body a collider belongs to (a server body's own collider), or null.</summary>
    public int? BodyOf(GodotObject? collider) =>
        collider is not null && IsInstanceValid(collider) && collider is CollisionObject3D obj && obj.HasMeta(BodyMeta) && _bodies.ContainsKey(obj.GetMeta(BodyMeta).AsInt32())
            ? obj.GetMeta(BodyMeta).AsInt32()
            : null;

    /// <summary>How fast a point of a body is moving (world), or zero if there's no such body.</summary>
    public Vector3 VelocityAt(int id, Vector3 point) =>
        _bodies.TryGetValue(id, out var b) ? b.Rigid.LinearVelocity + b.Rigid.AngularVelocity.Cross(point - b.Rigid.Transform * b.Rigid.CenterOfMass) : Vector3.Zero;

    /// <summary>Whether a body is moving (awake, not held), so what rests on it should move too.</summary>
    public bool IsMoving(int id) => _bodies.TryGetValue(id, out var b) && !b.Rigid.Sleeping && !b.Rigid.Freeze;

    // ── Server: the physgun ──────────────────────────────────────────────────

    /// <summary>How quickly a carried body catches up with where it's held (seconds to close the gap).</summary>
    private const float CarryFollow = 0.08f;
    private const float CarryTurnFollow = 0.1f;
    private const float CarryMaxSpeed = 60f;
    private const float CarryMaxSpin = 15f;

    /// <summary>Server: a body's own (rigid) frame in the world, or null if there is no such body.</summary>
    public Transform3D? FrameOf(int id) => _bodies.TryGetValue(id, out var b) ? b.Rigid.GlobalTransform : null;

    /// <summary>
    /// The frame its cells are counted in (what <see cref="CellCenter"/> uses), on the server or a
    /// client: points given in it stay on the same spot of the body as it moves.
    /// </summary>
    public Transform3D? CellsFrameOf(int id)
    {
        Node3D? node = IsServer ? _bodies.GetValueOrDefault(id)?.CellsNode : _views.GetValueOrDefault(id)?.Node;
        return node is null || !IsInstanceValid(node) ? null : node.GlobalTransform;
    }

    /// <summary>Server: picks a body up with a physgun (no gravity, never settles) or lets it go (it keeps its speed).</summary>
    public bool SetGrabbed(int id, bool grabbed)
    {
        if (!_bodies.TryGetValue(id, out var body) || body.Held)
            return false;
        var rigid = body.Rigid;
        body.Grabbed = grabbed;
        if (grabbed)
            body.Pinned = false;
        rigid.GravityScale = grabbed ? 0 : GravityScale;
        rigid.CanSleep = !grabbed;
        rigid.LinearDamp = 0;
        rigid.AngularDamp = grabbed ? 0 : AngularDampOf(body);
        body.Settling = 0;
        body.Tipping = null;
        if (rigid.Freeze)
            rigid.Freeze = false;
        rigid.Sleeping = false;
        return true;
    }

    /// <summary>Server: freezes a body where it is (a physgun's right click), or lets it fall again.</summary>
    public void SetPinned(int id, bool pinned)
    {
        if (!_bodies.TryGetValue(id, out var body) || body.Held)
            return;
        if (pinned && body.Grabbed)
            SetGrabbed(id, false);
        body.Pinned = pinned;
        body.Rigid.LinearVelocity = Vector3.Zero;
        body.Rigid.AngularVelocity = Vector3.Zero;
        body.Rigid.Freeze = pinned;
        if (!pinned)
            body.Rigid.Sleeping = false;
    }

    public bool IsPinned(int id) => _bodies.TryGetValue(id, out var b) && b.Pinned;

    /// <summary>
    /// Server: steers a carried body so that <paramref name="point"/> (in its own frame) heads for
    /// <paramref name="target"/> and the body turns toward <paramref name="turn"/>. Sets its speed
    /// rather than pushing, the way a physgun does: it goes where it's held, whatever it weighs.
    /// </summary>
    public void Steer(int id, Vector3 point, Vector3 target, Basis turn)
    {
        if (!_bodies.TryGetValue(id, out var body) || !body.Grabbed)
            return;
        var rigid = body.Rigid;
        var frame = rigid.GlobalTransform;
        var com = rigid.CenterOfMass;
        var want = target - turn * (point - com);
        var velocity = (want - frame * com) / CarryFollow;
        rigid.LinearVelocity = velocity.LimitLength(CarryMaxSpeed);
        var error = (turn.GetRotationQuaternion() * frame.Basis.GetRotationQuaternion().Inverse()).Normalized();
        if (error.W < 0)
            error = -error;
        var angle = 2 * Mathf.Acos(Math.Clamp(error.W, -1f, 1f));
        var axis = new Vector3(error.X, error.Y, error.Z);
        rigid.AngularVelocity = angle < 1e-4f || axis.LengthSquared() < 1e-12f
            ? Vector3.Zero
            : (axis.Normalized() * angle / CarryTurnFollow).LimitLength(CarryMaxSpin);
        rigid.Sleeping = false;
    }

    /// <summary>Server: the first body a ray meets (its id, where, and the face's normal), or null.</summary>
    public (int Id, Vector3 Point, Vector3 Normal)? Ray(Vector3 from, Vector3 to)
    {
        if (!IsInsideTree())
            return null;
        var query = PhysicsRayQueryParameters3D.Create(from, to, PhysicsLayers.Bodies);
        var hit = GetWorld3D().DirectSpaceState.IntersectRay(query);
        if (hit.Count == 0 || BodyOf(hit["collider"].AsGodotObject()) is not { } id)
            return null;
        return (id, hit["position"].AsVector3(), hit["normal"].AsVector3());
    }

    /// <summary>
    /// Applies what pressed on each body last tick. A body asleep under the same load as when it
    /// fell asleep stays asleep (someone standing still on a settled beam costs nothing); a
    /// change (stepping on, stepping off) wakes it.
    /// </summary>
    private void ApplyLoads()
    {
        (_pressing, _gathering) = (_gathering, _pressing);
        _gathering.Clear();
        foreach (var body in _bodies.Values)
        {
            var load = _pressing.GetValueOrDefault(body.Id);
            var rigid = body.Rigid;
            if (rigid.Freeze || body.Held)
                continue;
            if (rigid.Sleeping)
            {
                if (!load.Differs(body.SleptLoad))
                    continue;
                rigid.Sleeping = false;
                body.Settling = 0;
            }
            body.SleptLoad = load;
            if (load.Force != Vector3.Zero)
            {
                rigid.ApplyCentralForce(load.Force);
                rigid.ApplyTorque(load.Torque);
            }
        }
        _pressing.Clear();
    }

    // ── Server: sand and bodies ──────────────────────────────────────────────

    /// <summary>How often a body's loose cells are looked at, in seconds: a pile pours off a layer at a time.</summary>
    private const double SpillEvery = 0.1;

    /// <summary>
    /// Loose cells (sand) stay on a body only where its face is within this of level: the cosine
    /// of the steepest slope sand rests on (37°). Steeper, they pour off.
    /// </summary>
    private const float SpillCos = 0.8f;

    /// <summary>
    /// Server: loose cells came off a body (it tipped, or what held them went), at a world cell,
    /// stepped one cell downhill when the body is too steep. They fall on as falling sand.
    /// </summary>
    public event Action<BlockPos, ushort>? Spilled;

    /// <summary>
    /// Loose cells (<see cref="BlockType.Falls"/>) ride on a body as long as there is something of
    /// the body right under them and it isn't tipped too steep; otherwise they come off it
    /// (<see cref="Spilled"/>). Returns whether any did.
    /// </summary>
    private bool SpillLoose(Body body)
    {
        var falls = _content.FallsTable;
        HashSet<int>? gone = null;
        var blocks = body.Blocks;
        var basis = CellFrame(body).Basis;
        var (down, level) = AxisOf(basis.Inverse() * Vector3.Down);
        var steep = level < SpillCos;
        for (var i = 0; i < blocks.Count; i++)
        {
            if (!falls[blocks[i].Id])
                continue;
            if (!steep && body.IndexOf(blocks[i].Local + down) >= 0)
                continue;
            (gone ??= []).Add(i);
        }
        if (gone is null)
        {
            Slump(body, down);
            return false;
        }
        // Downhill: the way the body's top face leans, flattened.
        var lean = basis * (Vector3)(-down);
        var downhill = !steep ? Vector3I.Zero
            : Mathf.Abs(lean.X) >= Mathf.Abs(lean.Z) ? new Vector3I(Math.Sign(lean.X), 0, 0) : new Vector3I(0, 0, Math.Sign(lean.Z));
        var transform = CellFrame(body);
        var spilled = gone.Select(i => (Cells.At(transform * Center(blocks[i].Local)).Offset(downhill.X, 0, downhill.Z), blocks[i].Id)).ToList();
        if (DebugLog)
            GD.Print($"body {body.Id}: {gone.Count} loose cell(s) came off ({(steep ? "too steep" : "nothing under them")}) down {down} level {level:0.00} at {string.Join(" ", gone.Select(i => blocks[i].Local))}");
        Break(body, gone, drops: false, burst: false);
        foreach (var (at, id) in spilled)
            Spilled?.Invoke(at, id);
        return true;
    }

    /// <summary>
    /// Loose cells riding a body settle into a heap, as they do on the ground (see
    /// <see cref="LooseSoil.Slide"/>): one with an open drop beside it moves over, a cell a
    /// tick. Over the body's edge, it then has nothing under it and comes off.
    /// </summary>
    private void Slump(Body body, Vector3I down)
    {
        var falls = _content.FallsTable;
        var blocks = body.Blocks;
        Span<Vector3I> sides = stackalloc Vector3I[4];
        var n = 0;
        foreach (var axis in (ReadOnlySpan<Vector3I>)[Vector3I.Right, Vector3I.Up, Vector3I.Back])
            if (axis != down && axis != -down)
            {
                sides[n++] = axis;
                sides[n++] = -axis;
            }
        var transform = CellFrame(body);
        var moved = false;
        for (var i = 0; i < blocks.Count; i++)
        {
            var cell = blocks[i];
            if (!falls[cell.Id])
                continue;
            var start = (int)(Automs.Core.World.Generation.Hashing.Random01(0, cell.Local.X, cell.Local.Y, cell.Local.Z, 0x5A2D) * 4);
            for (var k = 0; k < 4; k++)
            {
                var side = cell.Local + sides[(start + k) % 4];
                if (body.IndexOf(side) >= 0 || body.IndexOf(side + down) >= 0)
                    continue;
                if (_world is not null && _world.IsSolid(Cells.At(transform * Center(side))))
                    continue;
                blocks[i] = cell with { Local = side };
                body.Blocks = blocks; // re-index
                moved = true;
                break;
            }
        }
        if (!moved)
            return;
        body.ReadyShapes = null;
        body.ReadyMass = null;
        Reshape(body);
        body.Rigid.Sleeping = false;
        if (Networked)
            Rpc(MethodName.BodyShape, body.Id, Pack(body.Blocks));
    }

    /// <summary>
    /// Server: falling sand moving from <paramref name="from"/> down to <paramref name="to"/> (world
    /// metres, the middle of its column's bottom). If it meets a body on the way: on a face level
    /// enough to hold it, its cells join the body, stacked up from where it hit (Caught); on a side
    /// or a steep face, it is turned aside one cell the way the face leans (Dx, Dz). Null if it met none.
    /// Either way it knocks the body: all its momentum (falling at <paramref name="speed"/> m/s)
    /// when it lands and stays, a glancing part of it when it slides off.
    /// </summary>
    public (bool Caught, int Dx, int Dz)? CatchSand(Vector3 from, Vector3 to, IReadOnlyList<ushort> cells, float speed = 0)
    {
        if (!IsInsideTree() || from.Y <= to.Y)
            return null;
        var result = GetWorld3D().DirectSpaceState.IntersectRay(PhysicsRayQueryParameters3D.Create(from, to, PhysicsLayers.Bodies));
        if (result.Count == 0 || result["collider"].AsGodotObject() is not CollisionObject3D obj || !obj.HasMeta(BodyMeta) ||
            !_bodies.TryGetValue(obj.GetMeta(BodyMeta).AsInt32(), out var body))
            return null;
        var point = result["position"].AsVector3();
        var normal = result["normal"].AsVector3();
        var transform = CellFrame(body);
        var toLocal = transform.AffineInverse();
        var (up, level) = AxisOf(toLocal.Basis * Vector3.Up);
        if (level < SpillCos || normal.Y < SpillCos)
        {
            // Slides off: aside, the way the face it hit looks.
            var side = new Vector2(normal.X, normal.Z);
            if (side.LengthSquared() < 1e-4f)
            {
                var lean = transform.Basis * (Vector3)up;
                side = new Vector2(lean.X, lean.Z);
            }
            if (DebugLog)
                GD.Print($"body {body.Id}: falling sand slid off its side");
            Strike(body.Id, point, -normal * (MassOf(cells) * speed * Mathf.Abs(normal.Y) * GlancingShare));
            return Mathf.Abs(side.X) >= Mathf.Abs(side.Y) ? (false, Math.Sign(side.X), 0) : (false, 0, Math.Sign(side.Y));
        }
        var at = CellAt(toLocal * (point - normal * (0.05f * Cells.Size)));
        var added = new List<BodyBlock>();
        var taken = new HashSet<Vector3I>();
        var left = new List<(BlockPos, ushort)>();
        foreach (var id in cells)
        {
            var tries = 0;
            do
                at += up;
            while ((body.IndexOf(at) >= 0 || taken.Contains(at)) && ++tries < 64);
            var world = Cells.At(transform * Center(at));
            if (_world is not null && _world.IsSolid(world))
            {
                left.Add((world, id)); // no room on the body: falls on in the world
                continue;
            }
            taken.Add(at);
            added.Add(new BodyBlock(at, id, true));
        }
        if (added.Count > 0)
        {
            body.Blocks = [.. body.Blocks, .. added];
            body.ReadyShapes = null;
            body.ReadyMass = null;
            Reshape(body);
            body.Rigid.Sleeping = false;
            if (Networked)
                Rpc(MethodName.BodyShape, body.Id, Pack(body.Blocks));
        }
        if (DebugLog)
            GD.Print($"body {body.Id}: caught {added.Count} falling cell(s) at {at}");
        // After it joined: the body (now heavier) takes the sand's momentum, as one.
        Strike(body.Id, point, Vector3.Down * (MassOf(added.Select(b => b.Id)) * speed));
        foreach (var (pos, id) in left)
            Spilled?.Invoke(pos, id);
        return (true, 0, 0);
    }

    /// <summary>How much of falling sand's momentum a face it slides off takes.</summary>
    private const float GlancingShare = 0.5f;

    /// <summary>What some cells weigh, in kilograms.</summary>
    private float MassOf(IEnumerable<ushort> cells) => cells.Sum(id => _content.Block(id).Material.Density / Grid.CellsPerBlock);

    /// <summary>The body axis closest to a unit direction, and how close (the cosine between them).</summary>
    private static (Vector3I Axis, float Cos) AxisOf(Vector3 d)
    {
        var a = d.Abs();
        if (a.X >= a.Y && a.X >= a.Z)
            return (new Vector3I(Math.Sign(d.X), 0, 0), a.X);
        if (a.Y >= a.Z)
            return (new Vector3I(0, Math.Sign(d.Y), 0), a.Y);
        return (new Vector3I(0, 0, Math.Sign(d.Z)), a.Z);
    }

    /// <summary>
    /// What a body holds in a box of its cells (corners inclusive): one block id per cell that is
    /// there. Works on the server and on clients (from their mirror of the body).
    /// </summary>
    public List<ushort> CellsIn(int id, Vector3I min, Vector3I max)
    {
        var found = new List<ushort>();
        CellSet? cells = IsServer ? _bodies.GetValueOrDefault(id) : _views.GetValueOrDefault(id);
        if (cells is null)
            return found;
        for (var z = min.Z; z <= max.Z; z++)
        for (var y = min.Y; y <= max.Y; y++)
        for (var x = min.X; x <= max.X; x++)
            if (cells.IndexOf(new Vector3I(x, y, z)) is var i and >= 0)
                found.Add(cells.Blocks[i].Id);
        return found;
    }

    /// <summary>
    /// The tight box around a branch cell of a body (see <see cref="Branches.Bounds"/>), in metres
    /// on the body. False if that cell is not a branch.
    /// </summary>
    public bool TryBranchBounds(int id, Vector3I local, out Aabb box)
    {
        box = default;
        CellSet? cells = IsServer ? _bodies.GetValueOrDefault(id) : _views.GetValueOrDefault(id);
        if (cells is null || cells.IndexOf(local) is not (var index and >= 0))
            return false;
        var b = cells.Blocks[index];
        if (!Branches.IsBranch(_content.BranchTable, b.Id, b.Shape))
            return false;
        var width = Branches.Width(b.Shape);
        Span<int> arms = stackalloc int[6];
        for (var side = 0; side < 6; side++)
        {
            var (dx, dy, dz) = BlockRotations.Vector(side);
            var i = cells.IndexOf(local + new Vector3I(dx, dy, dz));
            arms[side] = i < 0 ? 0 : Branches.Arm(_content, side, width, cells.Blocks[i].Id, cells.Blocks[i].Shape);
        }
        var bounds = Branches.Bounds(width, arms);
        var min = new Vector3(bounds.Min.X, bounds.Min.Y, bounds.Min.Z);
        var max = new Vector3(bounds.Max.X, bounds.Max.Y, bounds.Max.Z);
        box = new Aabb(((Vector3)local + min) * Cells.Size, (max - min) * Cells.Size);
        return true;
    }

    /// <summary>Gives a body a shove (a punch): <paramref name="impulse"/> in kg·m/s, at a world point.</summary>
    public void Push(int id, Vector3 point, Vector3 impulse)
    {
        if (!_bodies.TryGetValue(id, out var body) || body.Rigid.Freeze)
            return;
        body.Rigid.Sleeping = false;
        body.Rigid.ApplyImpulse(impulse, point - body.Rigid.GlobalPosition);
    }

    /// <summary>
    /// How a body is doing, for checks (<c>--physics-checks</c>) and debugging: where its cells
    /// are (<see cref="Cells"/> takes a cell coordinate, counted in metres, to the world), how it
    /// moves, its mass and centre of mass (world), and the engine's handle for reading the rest.
    /// </summary>
    public readonly record struct BodyState(int Id, Transform3D Cells, Vector3 Linear, Vector3 Angular, float Mass, Vector3 CenterOfMass,
        bool Sleeping, bool Frozen, int Count, Rid Rid);

    /// <summary>Server: the state of a body, or null if there is none with that id.</summary>
    public BodyState? State(int id) =>
        _bodies.TryGetValue(id, out var b)
            ? new BodyState(id, CellFrame(b), b.Rigid.LinearVelocity, b.Rigid.AngularVelocity, b.Rigid.Mass, b.Rigid.Transform * b.Rigid.CenterOfMass,
                b.Rigid.Sleeping, b.Rigid.Freeze, b.Blocks.Count, b.Rigid.GetRid())
            : null;

    /// <summary>Server: every body's id.</summary>
    public IReadOnlyCollection<int> Ids => _bodies.Keys;

    /// <summary>Server: a body's cells, in its own cell coordinates.</summary>
    public IReadOnlyList<BodyBlock> BlocksOf(int id) => _bodies.TryGetValue(id, out var b) ? b.Blocks : [];

    /// <summary>A player broke a box of cells (corners inclusive) out of a body. Only breakable ones go.</summary>
    public bool Chop(int id, Vector3I min, Vector3I max, bool drops)
    {
        if (!_bodies.TryGetValue(id, out var body))
            return false;
        var chopped = new HashSet<int>();
        for (var z = min.Z; z <= max.Z; z++)
        for (var y = min.Y; y <= max.Y; y++)
        for (var x = min.X; x <= max.X; x++)
            if (body.IndexOf(new Vector3I(x, y, z)) is var i and >= 0 && _content.Block(body.Blocks[i].Id).IsBreakable)
                chopped.Add(i);
        if (chopped.Count == 0)
            return false;
        Break(body, chopped, drops);
        return true;
    }

    // ── Server: saving and joining ───────────────────────────────────────────

    public List<BlockBodyRecord> ToRecords() =>
        _bodies.Values.Select(b => new BlockBodyRecord
        {
            OriginX = b.Origin.X, OriginY = b.Origin.Y, OriginZ = b.Origin.Z,
            X = CellFrame(b).Origin.X, Y = CellFrame(b).Origin.Y, Z = CellFrame(b).Origin.Z,
            Qx = CellFrame(b).Basis.GetRotationQuaternion().X, Qy = CellFrame(b).Basis.GetRotationQuaternion().Y,
            Qz = CellFrame(b).Basis.GetRotationQuaternion().Z, Qw = CellFrame(b).Basis.GetRotationQuaternion().W,
            Pinned = b.Pinned,
            Blocks = b.Blocks.Select(block => new BodyBlockRecord
            {
                X = block.Local.X, Y = block.Local.Y, Z = block.Local.Z,
                Block = _content.Blocks.Get(block.Id).Id.ToString(), Worked = block.Worked, Rotation = block.Rotation, Shape = block.Shape,
                Damage = b.Damage.GetValueOrDefault(block.Local),
            }).ToList(),
        }).ToList();

    public void Load(IEnumerable<BlockBodyRecord> records)
    {
        foreach (var r in records)
        {
            var blocks = new List<BodyBlock>();
            foreach (var b in r.Blocks)
                if (Core.Ids.ResourceId.TryParse(b.Block, out var name) && _content.Blocks.TryGet(name, out var entry))
                    blocks.Add(new BodyBlock(new Vector3I(b.X, b.Y, b.Z), (ushort)entry.RuntimeId, b.Worked, (byte)Math.Clamp(b.Rotation, 0, 255), (byte)Math.Clamp(b.Shape, 0, Branches.FullWidth)));
            if (blocks.Count == 0)
                continue;
            var rotation = new Quaternion(r.Qx, r.Qy, r.Qz, r.Qw);
            if (!rotation.IsNormalized())
                rotation = Quaternion.Identity;
            var transform = new Transform3D(new Basis(rotation), new Vector3((float)r.X, (float)r.Y, (float)r.Z));
            var body = Add(new Vector3I(r.OriginX, r.OriginY, r.OriginZ), blocks, transform, drops: true, age: ImpactGrace);
            body.Pinned = r.Pinned;
            if (body.Pinned)
                body.Rigid.Freeze = true;
            foreach (var b in r.Blocks)
                if (b.Damage > 0 && body.IndexOf(new Vector3I(b.X, b.Y, b.Z)) >= 0)
                {
                    body.Damage[new Vector3I(b.X, b.Y, b.Z)] = b.Damage;
                    MarkCrack(body.Id, new Vector3I(b.X, b.Y, b.Z));
                }
        }
    }

    /// <summary>Tells a joining player about every body.</summary>
    public void SendAllTo(long peer)
    {
        foreach (var b in _bodies.Values)
            RpcId(peer, MethodName.BodyAdded, b.Id, b.Origin, Pack(b.Blocks), CellFrame(b).Origin, PackRotation(CellFrame(b).Basis.GetRotationQuaternion()));
        // And the cracks: in the ground, and in each body.
        if (_groundDamage.Count > 0)
        {
            var (cells, fractions) = GroundCrackData(_groundDamage.Keys);
            RpcId(peer, MethodName.GroundCracks, cells, fractions);
        }
        foreach (var b in _bodies.Values)
            if (b.Damage.Count > 0)
            {
                var (cells, fractions) = BodyCrackData(b, b.Damage.Keys);
                RpcId(peer, MethodName.BodyCracks, b.Id, cells, fractions);
            }
    }

    // ── Clients ──────────────────────────────────────────────────────────────

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void BodyAdded(int id, Vector3I origin, int[] packed, Vector3 position, Vector4 rotation)
    {
        if (!Draw)
            return;
        if (_views.Remove(id, out var old))
            old.Node.QueueFree();
        var node = new ItemView { Name = $"BodyView{id}" };
        var collider = new StaticBody3D { CollisionLayer = BodyLayer, CollisionMask = 0 };
        collider.SetMeta(BodyMeta, id);
        node.AddChild(collider);
        node.SetPose(position, Unpack(rotation), snap: true);
        AddChild(node);
        var view = new View(origin, Unpack(packed), node, collider);
        _views[id] = view;
        Refresh(view);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void BodyShape(int id, int[] packed)
    {
        if (!_views.TryGetValue(id, out var view))
            return;
        view.Blocks = Unpack(packed);
        Refresh(view);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void BodyRemoved(int id)
    {
        if (_views.Remove(id, out var view))
            view.Node.QueueFree();
        ForgetCracks(id);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.UnreliableOrdered)]
    private void BodyPoses(int[] ids, Vector3[] positions, Vector4[] rotations) => ApplyPoses(ids, positions, rotations);

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void BodyPosesSettled(int[] ids, Vector3[] positions, Vector4[] rotations) => ApplyPoses(ids, positions, rotations);

    private void ApplyPoses(int[] ids, Vector3[] positions, Vector4[] rotations)
    {
        var count = Math.Min(ids.Length, Math.Min(positions.Length, rotations.Length));
        for (var i = 0; i < count; i++)
            if (_views.TryGetValue(ids[i], out var view))
                view.Node.SetPose(positions[i], Unpack(rotations[i]));
    }

    // ── Sounds ───────────────────────────────────────────────────────────────

    private const float NoiseSpeed = 2f;          // m/s: softer bumps make no sound
    private const double NoiseInterval = 0.2;     // seconds between one body's impact sounds

    private enum NoiseKind { Thud, Rustle }

    /// <summary>
    /// An impact sound, here and for every client: a thud for something solid, a rustle for leaves.
    /// <paramref name="strength"/> (0–1) sets the loudness; a bigger body sounds deeper.
    /// </summary>
    private void Noise(NoiseKind kind, Vector3 at, float strength, int blocks)
    {
        if (Draw)
            PlayNoise((int)kind, at, strength, blocks);
        if (Networked)
            Rpc(MethodName.PlayNoise, (int)kind, at, strength, blocks);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Unreliable)]
    private void PlayNoise(int kind, Vector3 at, float strength, int blocks)
    {
        if (!Draw || !IsInsideTree())
            return;
        var deep = Mathf.Min(1f, blocks / 30f);
        if ((NoiseKind)kind == NoiseKind.Rustle)
            Sounds.PlayAt(this, at, Sounds.LeavesRustle, 0.85f, 1.15f, -10f + strength * 8f);
        else
            Sounds.PlayAt(this, at, Sounds.HitLow, 1.15f - deep * 0.4f, 1.25f - deep * 0.4f, -14f + strength * 14f);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void Burst(Vector3[] points, Color[] colors)
    {
        if (Draw)
            Burst((IReadOnlyList<Vector3>)points, colors);
    }

    private void Refresh(View view)
    {
        SetShapes(view.Collider, view.Blocks);
        if (view.Node.Model is null)
        {
            view.Node.Model = BuildModel(view.Origin, view.Blocks);
            view.Node.AddChild(view.Node.Model);
        }
        else
        {
            var version = ++view.ModelVersion;
            var blocks = view.Blocks;
            var node = view.Node;
            Workers.Run(() => BuildModel(view.Origin, blocks)).ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully)
                    Callable.From(() =>
                    {
                        if (!IsInstanceValid(node) || version != view.ModelVersion)
                        {
                            t.Result.QueueFree();
                            return;
                        }
                        node.Model?.QueueFree();
                        node.Model = t.Result;
                        node.AddChild(node.Model);
                    }).CallDeferred();
            });
        }
    }

    // ── Aiming (server and clients) ──────────────────────────────────────────

    /// <summary>Works out which cell of which body a ray hit (from a physics ray against <see cref="BodyLayer"/>).</summary>
    public bool TryResolve(GodotObject collider, Vector3 point, Vector3 normal, float distance, out BodyHit hit)
    {
        hit = default;
        if (collider is not CollisionObject3D obj || !obj.HasMeta(BodyMeta))
            return false;
        var id = obj.GetMeta(BodyMeta).AsInt32();
        // The node whose transform the cells are counted in: the server's body, or a client's view.
        Node3D? node = IsServer ? _bodies.GetValueOrDefault(id)?.CellsNode : _views.GetValueOrDefault(id)?.Node;
        CellSet? cells = IsServer ? _bodies.GetValueOrDefault(id) : _views.GetValueOrDefault(id);
        if (node is null || cells is null)
            return false;
        var toLocal = node.GlobalTransform.AffineInverse();
        // Colliders sit a little inside the faces (leaves more so), and big bodies collide in
        // coarse boxes (see SetShapes), so look deeper than the hit point, up to a metre.
        for (var depth = 0.03f; depth < 1.1f; depth += depth < 0.1f ? 0.06f : 0.1f)
        {
            var local = CellAt(toLocal * (point - normal * depth));
            if (cells.IndexOf(local) is not (var i and >= 0))
                continue;
            hit = new BodyHit(id, local, FaceOf(toLocal.Basis * normal), toLocal * point / Cells.Size, cells.Blocks[i].Id, node, point, distance);
            return true;
        }
        return false;
    }

    /// <summary>The axis a direction mostly points along, as a unit step (a face of a cell).</summary>
    private static Vector3I FaceOf(Vector3 normal)
    {
        var a = normal.Abs();
        if (a.Y >= a.X && a.Y >= a.Z)
            return new Vector3I(0, Math.Sign(normal.Y), 0);
        return a.X >= a.Z ? new Vector3I(Math.Sign(normal.X), 0, 0) : new Vector3I(0, 0, Math.Sign(normal.Z));
    }

    // ── Drawing ──────────────────────────────────────────────────────────────

    /// <summary>
    /// A body's colliders: its cells merged into as few boxes as possible (fewer contacts, and
    /// no edges between neighboring boxes for things to catch on, which is what made resting
    /// bodies jitter). A solid metre of cells is one box.
    /// </summary>
    /// <remarks>
    /// <para>Every box sits <see cref="BoxInset"/> inside its faces, so a group of cells coming loose
    /// doesn't start out touching the ground beside it and get kicked out of it.</para>
    /// <para>Kept cheap for big bodies: thousands of little boxes grinding on the ground brought a
    /// felled oak to a few frames a second. Leaves of a body with wood in it don't collide at all
    /// (they'd only be crushed; see <see cref="CrushBuried"/>): they get coarse metre boxes on a
    /// child only aimed at. And a body of more than <see cref="CoarseAbove"/> cells collides in
    /// half-metre boxes.</para>
    /// </remarks>
    /// <param name="frame">Takes cell coordinates (metres) into <paramref name="obj"/>'s own frame (see <see cref="Body.Frame"/>).</param>
    /// <param name="oldFrame">With <paramref name="leavesOnly"/>: the frame the kept colliders were placed with, to move them to the new one.</param>
    private void SetShapes(CollisionObject3D obj, List<BodyBlock> blocks, bool leavesOnly = false, ShapePlan? shapes = null,
        Transform3D? frame = null, Transform3D? oldFrame = null)
    {
        var toObj = frame ?? Transform3D.Identity;
        // Out of the physics world while its boxes change: in it, every box added or taken away
        // rebuilt the whole body's shape, so a few hundred boxes took a tenth of a second.
        var mode = obj.ProcessMode;
        if (obj.IsInsideTree())
            obj.ProcessMode = ProcessModeEnum.Disabled;
        if (!leavesOnly)
            foreach (var owner in obj.GetShapeOwners())
                obj.RemoveShapeOwner((uint)owner);
        else if (oldFrame is { } before && !before.IsEqualApprox(toObj))
        {
            // The wood's colliders stay, but the frame moved (the leaves' weight went): move them with it.
            var move = toObj * before.AffineInverse();
            foreach (var owner in obj.GetShapeOwners())
                obj.ShapeOwnerSetTransform((uint)owner, move * obj.ShapeOwnerGetTransform((uint)owner));
        }
        if (obj.GetNodeOrNull("Leaves") is { } oldLeaves)
        {
            obj.RemoveChild(oldLeaves);
            oldLeaves.QueueFree();
        }
        var plan = shapes ?? PlanShapes(blocks, leavesOnly);
        if (!leavesOnly)
        {
            AddBoxes(obj, plan.Solid, plan.Grid, toObj);
            foreach (var beam in plan.Beams)
            {
                var shrink = new Vector3(Math.Min(2 * BoxInset, beam.Size.X * 0.4f), Math.Min(2 * BoxInset, beam.Size.Y * 0.4f), Math.Min(2 * BoxInset, beam.Size.Z * 0.4f));
                var owner = obj.CreateShapeOwner(obj);
                obj.ShapeOwnerSetTransform(owner, toObj * new Transform3D(Basis.Identity, beam.GetCenter()));
                obj.ShapeOwnerAddShape(owner, BoxOf(beam.Size - shrink));
            }
        }

        // Leaves only aimed at, in metre boxes.
        if (plan.Leaves.Count > 0)
        {
            var aim = new StaticBody3D { Name = "Leaves", CollisionLayer = PhysicsLayers.Aim, CollisionMask = 0, Transform = toObj };
            aim.SetMeta(BodyMeta, obj.GetMeta(BodyMeta));
            AddBoxes(aim, plan.Leaves, Grid.BlockCells);
            obj.AddChild(aim);
        }
        obj.ProcessMode = mode;
    }

    /// <summary>
    /// A body's mass, centre of mass (in its cells' metres), principal moments of inertia and the
    /// frame they are along (<see cref="Body.Frame"/>), surface, whether it has wood, and how far
    /// it reaches from its centre.
    /// </summary>
    public sealed record MassPlan(float Mass, Vector3 Center, Vector3 Moments, Transform3D Frame, float Friction, float Bounce, bool HasWood, float Radius);

    /// <summary>
    /// Works out a body's mass and the rest from its cells; safe on any thread. Every cell weighs
    /// its material's density (a branch its share by thickness) and turns as a cube of that mass
    /// where it sits, so a stone end or a lopsided L turns as it should.
    /// </summary>
    private MassPlan PlanMass(List<BodyBlock> blocks)
    {
        var props = new Core.Physics.MassProperties();
        var friction = 0f;
        var bounce = 0f;
        var hasWood = false;
        foreach (var block in blocks)
        {
            var material = _content.Block(block.Id).Material;
            var m = material.Density / Grid.CellsPerBlock * Brush.Share(_content, block.Id, block.Shape); // density is per block
            var c = Center(block.Local);
            props.Add(new System.Numerics.Vector3(c.X, c.Y, c.Z), m, Core.Physics.MassProperties.CubeInertia(m, Cells.Size));
            friction += material.Friction * m;
            bounce += material.Bounce * m;
            hasWood |= !material.Shatters;
        }
        var mass = Math.Max(props.Mass, 0.1f);
        var center = new Vector3(props.Center.X, props.Center.Y, props.Center.Z);
        var reach = 0f;
        foreach (var block in blocks)
            reach = Math.Max(reach, Center(block.Local).DistanceSquaredTo(center));
        var (moments, axes) = props.Principal();
        // Never quite zero, which the engine would take as "work it out yourself".
        var floor = Math.Max(mass * Cells.Size * Cells.Size / 60f, 1e-3f);
        var inertia = new Vector3(Math.Max(moments.X, floor), Math.Max(moments.Y, floor), Math.Max(moments.Z, floor));
        var frame = new Transform3D(new Basis(new Quaternion(axes.X, axes.Y, axes.Z, axes.W).Normalized()), center);
        return new MassPlan(mass, center, inertia, frame, friction / mass, bounce / mass, hasWood, MathF.Sqrt(reach) + 0.87f * Cells.Size);
    }

    /// <summary>
    /// Whether any block body is in a box of cells (as this machine sees them): placing a block
    /// there would put it inside one.
    /// </summary>
    public bool Occupies(BlockPos min, BlockPos max)
    {
        if (!IsInsideTree())
            return false;
        var size = Cells.Extent(min, max) - Vector3.One * 0.04f; // touching a face is fine
        var query = new PhysicsShapeQueryParameters3D
        {
            Shape = new BoxShape3D { Size = size },
            Transform = new Transform3D(Basis.Identity, Cells.Center(min, max)),
            CollisionMask = PhysicsLayers.Bodies,
        };
        return GetWorld3D().DirectSpaceState.IntersectShape(query, 1).Count > 0;
    }

    /// <summary>
    /// A body's collider boxes, worked out (see <see cref="PlanShapes"/>) but not made yet.
    /// <see cref="Beams"/>: tree branches, as their own thin boxes in metres on the body.
    /// </summary>
    public sealed record ShapePlan(int Grid, List<Core.Physics.BlockBox> Solid, List<Core.Physics.BlockBox> Leaves, List<Aabb> Beams);

    /// <summary>Works out the boxes for <see cref="SetShapes"/>; safe on any thread.</summary>
    private ShapePlan PlanShapes(List<BodyBlock> blocks, bool leavesOnly = false)
    {
        bool Shatters(ushort id) => _content.Block(id).Material.Shatters;
        bool Beam(BodyBlock b) => Branches.IsBranch(_content.BranchTable, b.Id, b.Shape);
        var hasWood = blocks.Any(b => !Shatters(b.Id));
        var grid = blocks.Count > CoarseAbove ? 2 : 1;

        // Wood (and leaves, in a body with no wood), on the body. Branches collide as what they
        // look like (below), so a felled tree lies on its limbs and twigs never pass through.
        var solid = new Dictionary<(int X, int Y, int Z), int>();
        var leaves = new HashSet<(int X, int Y, int Z)>();
        var beams = new List<Aabb>();
        Dictionary<Vector3I, BodyBlock>? byCell = null;
        foreach (var b in blocks)
        {
            if (hasWood && Shatters(b.Id))
            {
                leaves.Add((FloorDiv(b.Local.X, Grid.BlockCells), FloorDiv(b.Local.Y, Grid.BlockCells), FloorDiv(b.Local.Z, Grid.BlockCells)));
                continue;
            }
            if (leavesOnly)
                continue;
            if (Beam(b))
            {
                byCell ??= blocks.ToDictionary(x => x.Local);
                AddBeam(b, byCell, beams);
                continue;
            }
            var key = (FloorDiv(b.Local.X, grid), FloorDiv(b.Local.Y, grid), FloorDiv(b.Local.Z, grid));
            var kind = Shatters(b.Id) ? 1 : 0;
            solid[key] = solid.TryGetValue(key, out var k) ? Math.Min(k, kind) : kind;
        }
        return new ShapePlan(grid, [.. Core.Physics.BoxMerger.Merge(solid.Keys, p => solid[p])], [.. Core.Physics.BoxMerger.Merge(leaves, _ => 1)], beams);
    }

    /// <summary>
    /// A branch cell's boxes (see <see cref="Branches"/>): its middle, and one box joining it to
    /// each wood neighbour on its high sides (and to whole logs on its low sides, which add none),
    /// as thick as the thinner of the two. Two boxes or so per cell, not seven.
    /// </summary>
    private void AddBeam(BodyBlock b, Dictionary<Vector3I, BodyBlock> byCell, List<Aabb> into)
    {
        var size = Cells.Size;
        var width = Branches.Width(b.Shape);
        var half = width / 16f;
        var corner = new Vector3(b.Local.X, b.Local.Y, b.Local.Z) * size;
        into.Add(new Aabb(corner + new Vector3(0.5f - half, 0.5f - half, 0.5f - half) * size, new Vector3(2 * half, 2 * half, 2 * half) * size));
        for (var axis = 0; axis < 3; axis++)
        for (var sign = -1; sign <= 1; sign += 2)
        {
            var step = axis == 0 ? new Vector3I(sign, 0, 0) : axis == 1 ? new Vector3I(0, sign, 0) : new Vector3I(0, 0, sign);
            if (!byCell.TryGetValue(b.Local + step, out var n) || !_content.BranchTable[n.Id])
                continue;
            var beam = Branches.IsBranch(_content.BranchTable, n.Id, n.Shape);
            if (sign < 0 && beam)
                continue; // that branch adds the join
            var otherHalf = Branches.Width(n.Shape) / 16f;
            var arm = Math.Min(width, Branches.Width(n.Shape)) / 16f;
            // Along the axis, in cells from this cell's corner: from my middle's face to theirs.
            // Below a whole log, the join runs from my low face (its face) to my middle.
            var (from, to) = sign > 0 ? (0.5f + half, 1.5f - otherHalf) : (0f, 0.5f - half);
            if (to - from <= 1e-3f)
                continue;
            var min = new Vector3(0.5f - arm, 0.5f - arm, 0.5f - arm);
            var max = new Vector3(0.5f + arm, 0.5f + arm, 0.5f + arm);
            min[axis] = from;
            max[axis] = to;
            into.Add(new Aabb(corner + min * size, (max - min) * size));
        }
    }

    /// <summary>
    /// Adds merged boxes (counted in steps of <paramref name="grid"/> cells) as collision shapes:
    /// straight to the body as shape owners (no node per box), with box shapes of one size shared.
    /// </summary>
    private static void AddBoxes(CollisionObject3D obj, IEnumerable<Core.Physics.BlockBox> boxes, int grid, Transform3D? frame = null)
    {
        var toObj = frame ?? Transform3D.Identity;
        foreach (var box in boxes)
        {
            var size = new Vector3(box.Size.X, box.Size.Y, box.Size.Z) * (grid * Cells.Size);
            var inset = box.Kind == 1 ? LeafInset : BoxInset;
            // Never shrink a thin box away: at most 40% of it on each axis.
            var shrink = new Vector3(Math.Min(2 * inset, size.X * 0.4f), Math.Min(2 * inset, size.Y * 0.4f), Math.Min(2 * inset, size.Z * 0.4f));
            var owner = obj.CreateShapeOwner(obj);
            obj.ShapeOwnerSetTransform(owner, toObj * new Transform3D(Basis.Identity, new Vector3(box.Min.X, box.Min.Y, box.Min.Z) * (grid * Cells.Size) + size / 2));
            obj.ShapeOwnerAddShape(owner, BoxOf(size - shrink));
        }
    }

    /// <summary>A box shape of a size, shared by every collider box that size.</summary>
    private static BoxShape3D BoxOf(Vector3 size)
    {
        if (!Boxes.TryGetValue(size, out var shape))
            Boxes[size] = shape = new BoxShape3D { Size = size };
        return shape;
    }

    private static readonly Dictionary<Vector3, BoxShape3D> Boxes = [];

    private static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);

    /// <summary>How hard a body with wood must hit something for its leaves to burst off, in m/s.</summary>
    private const float ShedHit = 1.5f;

    /// <summary>How far over a felled tree must have tipped before a hit sheds its crown: the cosine of the angle (40°).</summary>
    private const float ShedTilt = 0.77f;

    /// <summary>
    /// Adds every leaf of a body with wood to <paramref name="broken"/>: they burst off in a
    /// shower of particles (and drop nothing), so a felled tree is quick to chop up and cheap to
    /// simulate. Happens when it lands hard, or when it comes to rest.
    /// </summary>
    private void ShedLeaves(Body body, HashSet<int> broken)
    {
        body.Shed = true;
        body.Rigid.AngularDamp = Math.Max(body.Rigid.AngularDamp, BareTreeAngularDamp);
        for (var i = 0; i < body.Blocks.Count; i++)
            if (_content.Block(body.Blocks[i].Id).Material.Shatters)
                broken.Add(i);
    }

    /// <summary>
    /// When a body with wood comes to rest, its leaves that ended up inside the ground (they pass
    /// through it, see <see cref="SetShapes"/>) are crushed: gone, with a rustle of particles.
    /// </summary>
    private void CrushBuried(Body body)
    {
        if (_world is null || !body.HasWood)
            return;
        if (!body.Shed)
        {
            // Came to rest without landing hard (it slid off its stump): the leaves go now.
            var all = new HashSet<int>();
            ShedLeaves(body, all);
            if (all.Count > 0)
                Break(body, all, drops: false);
            return;
        }
        var transform = CellFrame(body);
        var crushed = new HashSet<int>();
        for (var i = 0; i < body.Blocks.Count; i++)
        {
            var cell = body.Blocks[i];
            if (!_content.Block(cell.Id).Material.Shatters)
                continue;
            var at = transform * (((Vector3)cell.Local + new Vector3(0.5f, 0.5f, 0.5f)) * Cells.Size);
            if (_world.IsSolid(Cells.At(at)))
                crushed.Add(i);
        }
        if (crushed.Count > 0)
            Break(body, crushed, drops: false);
    }

    /// <summary>A body's mesh, made by the terrain mesher from its cells, in body-local metres.</summary>
    /// <summary>A body's mesh, worked out from its cells (safe on any thread). <see cref="FinishModel"/> makes the node.</summary>
    /// <summary>
    /// A body's model, in body-local metres: its cells meshed, as a node not yet in the tree. Safe
    /// on any thread (nodes outside the tree may be built anywhere, and the rendering server takes
    /// calls from any thread), so new and changed bodies have it made in the background.
    /// </summary>
    private MeshInstance3D BuildModel(Vector3I origin, List<BodyBlock> blocks) => FinishModel(origin, PrepareModel(blocks));

    private (Vector3I Low, ChunkStreamer.PackedMesh Mesh) PrepareModel(List<BodyBlock> blocks)
    {
        // Meshed in the smallest box around its cells (a felled pine is tall and thin).
        var low = blocks[0].Local;
        var high = low;
        foreach (var b in blocks)
        {
            low = new Vector3I(Math.Min(low.X, b.Local.X), Math.Min(low.Y, b.Local.Y), Math.Min(low.Z, b.Local.Z));
            high = new Vector3I(Math.Max(high.X, b.Local.X), Math.Max(high.Y, b.Local.Y), Math.Max(high.Z, b.Local.Z));
        }
        var size = high - low + Vector3I.One;
        int nx = size.X + 2, ny = size.Y + 2;
        var samples = new ushort[nx * ny * (size.Z + 2)];
        byte[]? rotations = null, shapes = null;
        foreach (var b in blocks)
        {
            var p = b.Local - low;
            var index = (p.X + 1) + (p.Y + 1) * nx + (p.Z + 1) * nx * ny;
            samples[index] = b.Id;
            if (b.Rotation != 0)
                (rotations ??= new byte[samples.Length])[index] = b.Rotation;
            if (b.Shape != 0)
                (shapes ??= new byte[samples.Length])[index] = b.Shape;
        }
        return (low, ChunkStreamer.Pack(_mesher.Mesh(samples, size.X, size.Y, size.Z, rotations: rotations, cellSize: Cells.Size, shapes: shapes)));
    }

    /// <summary>A body's model from its prepared mesh, in body-local metres (see <see cref="BuildModel"/>).</summary>
    private MeshInstance3D FinishModel(Vector3I origin, (Vector3I Low, ChunkStreamer.PackedMesh Mesh) prepared)
    {
        var (low, mesh) = prepared;

        // Textures are projected from where the cells were in the world, so they don't change when they come loose.
        var material = BlockTextureAtlas.For(_content).CreateTerrainMaterial();
        var cutout = BlockTextureAtlas.For(_content).CreateTerrainMaterial(cutout: true);
        foreach (var m in (ShaderMaterial[])[material, cutout])
        {
            m.SetShaderParameter("object_space", true);
            m.SetShaderParameter("grid_offset", Cells.Corner(ToBlockPos(origin + low)));
        }
        return new MeshInstance3D
        {
            Mesh = mesh.IsEmpty ? null : ChunkStreamer.ToArrayMesh(mesh, material, cutout),
            Position = (Vector3)low * Cells.Size, // mesh coordinates count from the lowest corner of that box
        };
    }

    /// <summary>Bits flying from broken blocks, in each block's color.</summary>
    private void Burst(IReadOnlyList<Vector3> points, IReadOnlyList<Color> colors)
    {
        foreach (var group in Enumerable.Range(0, Math.Min(points.Count, colors.Count)).GroupBy(i => colors[i]))
        {
            var at = group.Select(i => points[i]).ToArray();
            var particles = new CpuParticles3D
            {
                Emitting = false,
                OneShot = true,
                Amount = Math.Clamp(at.Length * 4, 8, 160),
                Lifetime = 1.4,
                Explosiveness = 0.9f,
                Mesh = new BoxMesh { Size = new Vector3(0.12f, 0.12f, 0.12f), Material = new StandardMaterial3D { AlbedoColor = group.Key, Roughness = 1f } },
                EmissionShape = CpuParticles3D.EmissionShapeEnum.Points,
                EmissionPoints = at,
                Direction = Vector3.Up,
                Spread = 70f,
                InitialVelocityMin = 1f,
                InitialVelocityMax = 3f,
                Gravity = new Vector3(0, -6f, 0),
                DampingMin = 1f,
                DampingMax = 2f,
                AngularVelocityMin = -200f,
                AngularVelocityMax = 200f,
                ScaleAmountMin = 0.6f,
                ScaleAmountMax = 1.2f,
            };
            AddChild(particles);
            particles.Emitting = true;
            GetTree().CreateTimer(particles.Lifetime + 0.2).Timeout += particles.QueueFree;
        }
    }

    private Color BlockColor(ushort block)
    {
        var (r, g, b) = _content.Block(block).Color;
        return new Color(r, g, b);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    /// <summary>A body cell's center, body-local, in metres.</summary>
    /// <summary>Where a body's cells are: takes a cell coordinate (in metres) to the world.</summary>
    private static Transform3D CellFrame(Body body) => body.Rigid.Transform * body.Frame.AffineInverse();

    private static Vector3 Center(Vector3I local) => ((Vector3)local + new Vector3(0.5f, 0.5f, 0.5f)) * Cells.Size;

    /// <summary>The body cell a body-local point (in metres) is in.</summary>
    private static Vector3I CellAt(Vector3 local) =>
        new(Mathf.FloorToInt(local.X / Cells.Size), Mathf.FloorToInt(local.Y / Cells.Size), Mathf.FloorToInt(local.Z / Cells.Size));

    private static BlockPos ToBlockPos(Vector3I v) => new(v.X, v.Y, v.Z);

    /// <summary>
    /// A body's cells for sending: the box around them (lowest corner and size), then every cell
    /// of the box in order as runs of (length, value), value 0 for empty. A felled tree is
    /// thousands of cells but only a few hundred runs.
    /// </summary>
    private static int[] Pack(List<BodyBlock> blocks)
    {
        if (blocks.Count == 0)
            return [];
        var low = blocks[0].Local;
        var high = low;
        foreach (var b in blocks)
        {
            low = new Vector3I(Math.Min(low.X, b.Local.X), Math.Min(low.Y, b.Local.Y), Math.Min(low.Z, b.Local.Z));
            high = new Vector3I(Math.Max(high.X, b.Local.X), Math.Max(high.Y, b.Local.Y), Math.Max(high.Z, b.Local.Z));
        }
        var size = high - low + Vector3I.One;
        var values = new int[size.X * size.Y * size.Z];
        foreach (var b in blocks)
        {
            var p = b.Local - low;
            values[p.X + size.X * (p.Y + size.Y * p.Z)] = 1 | (b.Id << 1) | ((b.Worked ? 1 : 0) << 17) | ((b.Rotation & 7) << 18) | (b.Shape << 21);
        }
        var packed = new List<int> { low.X, low.Y, low.Z, size.X, size.Y, size.Z };
        for (var i = 0; i < values.Length;)
        {
            var start = i;
            while (i < values.Length && values[i] == values[start])
                i++;
            packed.Add(i - start);
            packed.Add(values[start]);
        }
        return packed.ToArray();
    }

    private static List<BodyBlock> Unpack(int[] packed)
    {
        var blocks = new List<BodyBlock>();
        if (packed.Length < 6)
            return blocks;
        var low = new Vector3I(packed[0], packed[1], packed[2]);
        var size = new Vector3I(packed[3], packed[4], packed[5]);
        var volume = (long)size.X * size.Y * size.Z;
        if (size.X <= 0 || size.Y <= 0 || size.Z <= 0 || volume > 1 << 24)
            return blocks;
        var at = 0;
        for (var r = 6; r + 1 < packed.Length; r += 2)
        {
            var length = packed[r];
            var value = packed[r + 1];
            if (length < 0 || at + length > volume)
                break;
            if ((value & 1) != 0)
                for (var i = at; i < at + length; i++)
                {
                    var p = new Vector3I(i % size.X, i / size.X % size.Y, i / (size.X * size.Y));
                    blocks.Add(new BodyBlock(low + p, (ushort)((value >> 1) & 0xFFFF), ((value >> 17) & 1) != 0, (byte)((value >> 18) & 7), (byte)((value >> 21) & 63)));
                }
            at += length;
        }
        return blocks;
    }

    private static Vector4 PackRotation(Quaternion q) => new(q.X, q.Y, q.Z, q.W);
    private static Quaternion Unpack(Vector4 v) => new Quaternion(v.X, v.Y, v.Z, v.W).Normalized();

    /// <summary>A rigid body that keeps the contact points of its last physics step (Godot only shows them during the step).</summary>
    private sealed partial class ContactBody : RigidBody3D
    {
        public List<(Vector3 Point, Vector3 Normal, GodotObject? Collider)> Contacts { get; } = [];

        public override void _IntegrateForces(PhysicsDirectBodyState3D state)
        {
            Contacts.Clear();
            for (var i = 0; i < state.GetContactCount(); i++)
                Contacts.Add((state.GetContactLocalPosition(i), state.GetContactLocalNormal(i), state.GetContactColliderObject(i)));
        }
    }

    /// <summary>How a body moved at one moment: enough to work out any of its cells' velocity then.</summary>
    private readonly record struct Motion(Vector3 Linear, Vector3 Angular, Transform3D Transform, Vector3 CenterOfMass)
    {
        public static Motion Of(Body body) =>
            new(body.Rigid.LinearVelocity, body.Rigid.AngularVelocity, CellFrame(body), body.Rigid.Transform * body.Rigid.CenterOfMass);

        /// <summary>The velocity of a cell's center.</summary>
        public Vector3 At(Vector3I local) => Linear + Angular.Cross(Transform * Center(local) - CenterOfMass);
    }

    /// <summary>A body's cells, with a lookup from position to index.</summary>
    private abstract class CellSet(List<BodyBlock> blocks)
    {
        private List<BodyBlock> _blocks = blocks;
        private Dictionary<Vector3I, int>? _index;

        public List<BodyBlock> Blocks
        {
            get => _blocks;
            set
            {
                _blocks = value;
                _index = null;
            }
        }

        /// <summary>The index of the cell at <paramref name="local"/>, or −1.</summary>
        public int IndexOf(Vector3I local)
        {
            if (_index is null)
            {
                _index = new Dictionary<Vector3I, int>(_blocks.Count);
                for (var i = 0; i < _blocks.Count; i++)
                    _index[_blocks[i].Local] = i;
            }
            return _index.TryGetValue(local, out var index) ? index : -1;
        }
    }

    private sealed class Body(int id, Vector3I origin, List<BodyBlock> blocks, ContactBody rigid, Node3D cellsNode, bool drops) : CellSet(blocks)
    {
        public int Id { get; } = id;

        /// <summary>
        /// Where the rigid body's own frame is among its cells: centred on the centre of mass and
        /// turned to the principal axes of inertia (see <see cref="MassPlan"/>). Identity until shaped.
        /// </summary>
        public Transform3D Frame { get; set; } = Transform3D.Identity;

        /// <summary>A child of the rigid body placed back on the cells (the inverse of <see cref="Frame"/>): the model and aiming hang off it.</summary>
        public Node3D CellsNode { get; } = cellsNode;
        /// <summary>The world cell its cell coordinates count from (where it came loose).</summary>
        public Vector3I Origin { get; } = origin;
        public ContactBody Rigid { get; } = rigid;
        public bool Drops { get; } = drops;
        public MeshInstance3D? Model { get; set; }
        public double Age { get; set; }
        public bool SentResting { get; set; }
        /// <summary>Since its loose cells were last looked at (see <see cref="SpillLoose"/>).</summary>
        public double SinceSpill { get; set; }
        /// <summary>How far its cells reach from its center of mass, in metres.</summary>
        public float Radius { get; set; }

        /// <summary>Whether it has anything sturdier than shattering material (wood under the leaves), which leaves can't hold up.</summary>
        public bool HasWood { get; set; }

        /// <summary>Whether its leaves buried in the ground have been crushed since it last came to rest.</summary>
        public bool CrushedBuried { get; set; }

        /// <summary>Whether its leaves have burst off (see <see cref="ShedLeaves"/>).</summary>
        public bool Shed { get; set; }

        /// <summary>While tipping over (see <see cref="Tip"/>): the axis and speed it's kept turning at.</summary>
        public (Vector3 Axis, float Speed)? Tipping { get; set; }

        /// <summary>Counts model rebuilds, so only the latest background one is shown.</summary>
        public int ModelVersion { get; set; }

        /// <summary>A model meshed ahead of time for a new body (see <see cref="Prepare"/>), used once.</summary>
        public MeshInstance3D? ReadyModel { get; set; }

        /// <summary>Mass worked out ahead of time for a new body (see <see cref="Prepare"/>), used once.</summary>
        public MassPlan? ReadyMass { get; set; }

        /// <summary>Kept still until released (see <see cref="Spawn"/>).</summary>
        public bool Held { get; set; }

        /// <summary>Carried by a physgun: no gravity, never settles; steered each tick (see <see cref="Steer"/>).</summary>
        public bool Grabbed { get; set; }

        /// <summary>Frozen in place by a physgun until unfrozen; saved.</summary>
        public bool Pinned { get; set; }

        /// <summary>Colliders worked out ahead of time for a new body (see <see cref="Prepare"/>), used once.</summary>
        public ShapePlan? ReadyShapes { get; set; }
        /// <summary>Impact damage its cells have taken so far (see <see cref="ImpactDamage"/>); a cell breaks past its toughness.</summary>
        public Dictionary<Vector3I, float> Damage { get; } = [];

        /// <summary>The cells hit last step: their hit was counted then, so a late contact for it isn't counted again.</summary>
        public HashSet<Vector3I> HitLast { get; set; } = [];

        /// <summary>When (its age) it last threw up dust from a hard hit.</summary>
        public double LastPuff { get; set; } = double.NegativeInfinity;

        /// <summary>How it moved at the end of the last step, to measure hits against; null to start over.</summary>
        public Motion? Previous { get; set; }
        /// <summary>How it moved at the start of the last step and at the end of the one before: that step's change, for contacts reported late.</summary>
        public Motion? LastStart { get; set; }
        public Motion? LastPrevious { get; set; }
        /// <summary>How long it has been barely moving (see <c>Settle</c>).</summary>
        public double Settling { get; set; }
        /// <summary>What pressed on it the last tick it was awake (see <see cref="ApplyLoads"/>).</summary>
        public Pressure SleptLoad { get; set; }

        /// <summary>When (by <see cref="Age"/>) it last made an impact sound.</summary>
        public double LastNoise { get; set; } = double.NegativeInfinity;
    }

    private sealed class View(Vector3I origin, List<BodyBlock> blocks, ItemView node, StaticBody3D collider) : CellSet(blocks)
    {
        public Vector3I Origin { get; } = origin;
        public ItemView Node { get; } = node;
        public StaticBody3D Collider { get; } = collider;

        /// <summary>Counts model rebuilds, so only the latest background one is shown.</summary>
        public int ModelVersion { get; set; }
    }
}
