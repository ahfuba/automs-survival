using Automs.Core.Content;
using Automs.Core.Items;
using Automs.Core.Meshing;
using Automs.Core.Saving;
using Automs.Core.World;
using Automs.Game.Audio;
using Automs.Game.Items;
using Godot;

namespace Automs.Game.World;

/// <summary>One block of a block body, in the body's own block coordinates.</summary>
/// <summary>One block of a body. <see cref="Rotation"/>: how it's turned within the body, as in the world.</summary>
public readonly record struct BodyBlock(Vector3I Local, ushort Id, bool Worked, byte Rotation = 0);

/// <summary>What a player is aiming at on a block body: the body, one of its blocks, and where that block is now.</summary>
public readonly record struct BodyHit(int Body, Vector3I Local, ushort Block, Node3D Node, Transform3D BlockTransform, Vector3 Point, float Distance);

/// <summary>
/// Block bodies: groups of blocks that came loose from the world and move as one rigid body. A
/// felled tree, a build whose support was knocked out, a chunk of undercut rock; later,
/// contraptions. They fall, tumble and land, and lie where they settle until chopped apart.
/// </summary>
/// <remarks>
/// <para><b>Impacts are per block, where the contact is.</b> Each physics step, every contact
/// point is traced to the body's block there. That block's hit is how sharply its speed into the
/// surface changed. If the hit beats its material's <see cref="Core.Physics.PhysicsMaterial.ImpactThreshold"/>, the
/// block breaks (and drops). It soaks up that much of the hit, and the body keeps the rest of its
/// speed, so a crash chews through fragile blocks and stops at sturdy ones. Blocks that touch
/// nothing never break.</para>
/// <para>When breaking cuts a body in two, each part becomes its own body.</para>
/// <para>The server simulates them; clients draw mirrors that follow the poses it sends (as with
/// items), with a static collider so players can stand on them and aim at them. Bodies are meshed
/// by the terrain mesher from their own blocks, counted from the world block where they came
/// loose, so they look and are textured exactly as they did in place.</para>
/// </remarks>
public partial class BlockBodies : Node3D
{
    public const uint BodyLayer = PhysicsLayers.Bodies;
    private const double StateInterval = 0.05;
    private const float GravityScale = 1.5f;    // falling a little faster than real feels heavier
    private const float BoxInset = 0.02f;       // colliders sit this far inside each block face (see SetShapes)
    private const float SettleSpeed = 0.3f;     // m/s (and rad/s × reach): slower than this counts as settling
    private const double SettleDampAfter = 0.2; // seconds of settling before damping ramps up
    private const double SettleSleepAfter = 0.5; // seconds of settling before it's put to sleep
    private const float SettleDamp = 6f;
    private const float BaseAngularDamp = 0.3f;
    private const double ImpactGrace = 0.3;  // just after coming loose, settling onto what's below isn't an impact
    private const string BodyMeta = "block_body";

    private readonly GameContent _content;
    private readonly SurfaceNetsMesher _mesher;
    private readonly ItemSync _items;
    private readonly Dictionary<int, Body> _bodies = []; // server
    private readonly Dictionary<int, View> _views = [];  // clients
    private int _nextId = 1;
    private double _sinceState;

    public BlockBodies(GameContent content, SurfaceNetsMesher mesher, ItemSync items)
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
        world.BlockChanged += OnBlockChanged;
    }

    public override void _ExitTree()
    {
        if (_world is not null)
            _world.BlockChanged -= OnBlockChanged;
    }

    /// <summary>
    /// A body at rest sleeps, and the physics engine doesn't wake it when the terrain under it
    /// changes. So any change near a body wakes it: dig out its support and it falls again.
    /// </summary>
    private void OnBlockChanged(BlockPos pos, ushort oldId, ushort newId)
    {
        if (!IsServer)
            return;
        WakeNear(new Vector3(pos.X + 0.5f, pos.Y + 0.5f, pos.Z + 0.5f), 0.87f);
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

    /// <summary>Where each body that is moving (or waiting for ground to be built under it) is, so ground colliders are made there.</summary>
    public IEnumerable<Vector3> MovingCenters() =>
        _bodies.Values.Where(b => !b.Rigid.Sleeping).Select(b => b.Rigid.Transform * b.Rigid.CenterOfMass);

    /// <summary>Wakes the bodies around one that changed shape or went away: they may have rested on it.</summary>
    private void WakeAround(Body body) => WakeNear(body.Rigid.Transform * body.Rigid.CenterOfMass, body.Radius);

    // ── Server: creating ─────────────────────────────────────────────────────

    /// <summary>
    /// Turns blocks (already removed from the world) into a body, at rest where they were.
    /// <paramref name="drops"/> says whether its blocks drop items when they break. Returns its id.
    /// </summary>
    public int Spawn(IReadOnlyList<(BlockPos Pos, ushort Id, bool Worked, byte Rotation)> blocks, bool drops)
    {
        if (!IsServer || blocks.Count == 0)
            return 0;
        // The blocks were just taken out of the world; take them out of its colliders too, or
        // the body starts inside them and is stopped dead (a felled tree wouldn't tip).
        Collision?.FlushEdits();
        var origin = new Vector3I(blocks.Min(b => b.Pos.X), blocks.Min(b => b.Pos.Y), blocks.Min(b => b.Pos.Z));
        var local = blocks.Select(b => new BodyBlock(new Vector3I(b.Pos.X, b.Pos.Y, b.Pos.Z) - origin, b.Id, b.Worked, b.Rotation)).ToList();
        return Add(origin, local, new Transform3D(Basis.Identity, origin), drops).Id;
    }

    /// <summary>Starts a body tipping over: turning at <paramref name="spin"/> (radians per second) around <paramref name="pivot"/> (world). From there it falls freely.</summary>
    public void Tip(int id, Vector3 spin, Vector3 pivot)
    {
        if (!_bodies.TryGetValue(id, out var body))
            return;
        var center = body.Rigid.Transform * body.Rigid.CenterOfMass;
        body.Rigid.AngularVelocity = spin;
        body.Rigid.LinearVelocity = spin.Cross(center - pivot);
    }

    private Body Add(Vector3I origin, List<BodyBlock> blocks, Transform3D transform, bool drops, double age = 0)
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
            ContinuousCd = true,
            AngularDamp = BaseAngularDamp,
            GravityScale = GravityScale,
            PhysicsMaterialOverride = new PhysicsMaterial(),
            CenterOfMassMode = RigidBody3D.CenterOfMassModeEnum.Custom,
        };
        rigid.SetMeta(BodyMeta, id);
        var body = new Body(id, origin, blocks, rigid, drops) { Age = age };
        Reshape(body);
        AddChild(rigid);
        _bodies[id] = body;
        if (Networked)
            Rpc(MethodName.BodyAdded, id, origin, Pack(blocks), rigid.Position, PackRotation(rigid.Quaternion));
        return body;
    }

    /// <summary>Rebuilds a body's colliders, mass, center of mass and model from its blocks.</summary>
    private void Reshape(Body body)
    {
        var rigid = body.Rigid;
        SetShapes(rigid, body.Blocks);
        var mass = 0f;
        var weighted = Vector3.Zero;
        var friction = 0f;
        var bounce = 0f;
        foreach (var block in body.Blocks)
        {
            var material = _content.Block(block.Id).Material;
            var m = material.Density;
            mass += m;
            weighted += Center(block.Local) * m;
            friction += material.Friction * m;
            bounce += material.Bounce * m;
        }
        rigid.Mass = Math.Max(mass, 0.1f);
        rigid.CenterOfMass = weighted / Math.Max(mass, 0.1f);
        // One surface for the whole body: its materials' friction and bounce, weighted by mass.
        rigid.PhysicsMaterialOverride.Friction = friction / Math.Max(mass, 0.1f);
        rigid.PhysicsMaterialOverride.Bounce = bounce / Math.Max(mass, 0.1f);
        body.Radius = body.Blocks.Max(b => Center(b.Local).DistanceTo(rigid.CenterOfMass)) + 0.87f;
        if (Draw)
        {
            body.Model?.QueueFree();
            body.Model = BuildModel(body.Origin, body.Blocks);
            rigid.AddChild(body.Model);
        }
    }

    // ── Server: simulation ───────────────────────────────────────────────────

    public override void _PhysicsProcess(double delta)
    {
        if (!IsServer)
            return;
        foreach (var body in _bodies.Values.ToList())
        {
            body.Age += delta;
            var rigid = body.Rigid;
            var ready = Collision?.IsReadyAt(rigid.Transform * rigid.CenterOfMass) ?? true;
            if (rigid.Freeze == ready)
                rigid.Freeze = !ready;
            if (rigid.Freeze || rigid.Sleeping)
            {
                body.Previous = null;
                body.PreviousLinear = null;
                body.LastChange = null;
                body.Settling = 0;
                continue;
            }
            Impacts(body);
            if (_bodies.ContainsKey(body.Id))
                Settle(body, delta);
        }

        _sinceDebug += delta;
        if (DebugLog && _sinceDebug >= 0.25)
        {
            _sinceDebug = 0;
            foreach (var b in _bodies.Values)
                GD.Print($"body {b.Id} age {b.Age:0.00}s blocks {b.Blocks.Count} speed {b.Rigid.LinearVelocity.Length():0.000} spin {b.Rigid.AngularVelocity.Length():0.000} "
                    + $"{(b.Rigid.Freeze ? "frozen" : b.Rigid.Sleeping ? "asleep" : "awake")} pos {b.Rigid.Transform * b.Rigid.CenterOfMass:0.00}");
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
                rigid.AngularDamp = BaseAngularDamp;
            }
            return;
        }
        body.Settling += delta;
        if (body.Settling >= SettleSleepAfter)
        {
            rigid.LinearVelocity = Vector3.Zero;
            rigid.AngularVelocity = Vector3.Zero;
            rigid.LinearDamp = 0;
            rigid.AngularDamp = BaseAngularDamp;
            rigid.Sleeping = true;
            body.Settling = 0;
        }
        else if (body.Settling >= SettleDampAfter)
        {
            var ramp = (float)((body.Settling - SettleDampAfter) / (SettleSleepAfter - SettleDampAfter));
            rigid.LinearDamp = SettleDamp * ramp;
            rigid.AngularDamp = BaseAngularDamp + SettleDamp * ramp;
        }
    }

    /// <summary>
    /// Finds the blocks that hit something since the last step and breaks those that took more
    /// than they can. A broken block soaks up its integrity's worth of the hit; the body gets the
    /// rest of its speed back, so it carries on into the gap.
    /// </summary>
    private void Impacts(Body body)
    {
        var rigid = body.Rigid;
        var transform = rigid.Transform;
        var now = Velocities(body);
        Vector3 VelocityAt(Vector3I local) => now[local];

        var broken = new List<int>();
        var giveBack = Vector3.Zero;
        var loudest = (Hit: 0f, Point: Vector3.Zero, Index: -1);
        if (body.Previous is not null && body.Age > ImpactGrace)
        {
            var inverse = transform.AffineInverse();
            var checkedBlocks = new HashSet<Vector3I>();
            foreach (var (point, normal) in rigid.Contacts)
            {
                if (BlockAt(body, inverse * point, inverse.Basis * normal) is not { } index)
                    continue;
                var local = body.Blocks[index].Local;
                if (!checkedBlocks.Add(local) || !body.Previous.TryGetValue(local, out var before))
                    continue;
                // How sharply it was stopped against the surface. Contacts are reported a step
                // after the collision changed the speed, so the change may be last step's.
                var change = (VelocityAt(local) - before).Project(normal);
                if (body.LastChange?.TryGetValue(local, out var earlier) == true && earlier.Project(normal).Length() > change.Length())
                    change = earlier.Project(normal);
                var hit = change.Length();
                if (hit > loudest.Hit)
                    loudest = (hit, point, index);
                var integrity = _content.Block(body.Blocks[index].Id).Material.ImpactThreshold;
                if (hit <= integrity)
                    continue;
                broken.Add(index);
                giveBack -= change * (1 - integrity / hit); // the part of the hit this block didn't absorb
            }
        }

        if (loudest.Hit > NoiseSpeed && body.Age - body.LastNoise > NoiseInterval)
        {
            body.LastNoise = body.Age;
            var leaves = _content.Block(body.Blocks[loudest.Index].Id).Sound == BlockSound.Leaves;
            Noise(leaves ? NoiseKind.Rustle : NoiseKind.Thud, loudest.Point, Mathf.Clamp((loudest.Hit - NoiseSpeed) / 8f, 0f, 1f), body.Blocks.Count);
        }

        // Each block's change of velocity this step, for the contacts the next step reports.
        body.LastChange = body.Previous is null ? null
            : body.Blocks.Where(b => body.Previous.ContainsKey(b.Local)).ToDictionary(b => b.Local, b => now[b.Local] - body.Previous[b.Local]);
        if (broken.Count > 0)
        {
            // Carry on into the gap the broken blocks leave, but only if nothing else of the body
            // is held up in that direction. Otherwise there is no gap: a log lying on the ground
            // under its shattering leaves was shoved back into the ground every step, so it
            // jittered and sank.
            // And never more than the body's own speed lost that way: a hit at the tip of a
            // spinning crown is mostly spin, and handing it all back as speed flung bodies away.
            if (giveBack.LengthSquared() > 1e-6f && body.PreviousLinear is { } before && !Blocked(body, broken, giveBack))
            {
                var along = giveBack.Normalized();
                var lost = Math.Max(0f, before.Dot(along) - rigid.LinearVelocity.Dot(along));
                rigid.LinearVelocity += along * Math.Min(giveBack.Length() / broken.Count, lost);
            }
            Break(body, broken, body.Drops);
        }
        // Remember every block's velocity, as it carries on, to measure the next hit against.
        if (_bodies.ContainsKey(body.Id))
        {
            body.Previous = Velocities(body);
            body.PreviousLinear = rigid.LinearVelocity;
        }
    }

    /// <summary>Whether a block other than <paramref name="broken"/> touches something that stops the body moving along <paramref name="motion"/>.</summary>
    private static bool Blocked(Body body, List<int> broken, Vector3 motion)
    {
        var inverse = body.Rigid.Transform.AffineInverse();
        var along = motion.Normalized();
        foreach (var (point, normal) in body.Rigid.Contacts)
        {
            if (Mathf.Abs(normal.Normalized().Dot(along)) < 0.5f)
                continue;
            if (BlockAt(body, inverse * point, inverse.Basis * normal) is { } index && !broken.Contains(index))
                return true;
        }
        return false;
    }

    /// <summary>Every block's velocity right now (its center's).</summary>
    private static Dictionary<Vector3I, Vector3> Velocities(Body body)
    {
        var rigid = body.Rigid;
        var center = rigid.Transform * rigid.CenterOfMass;
        return body.Blocks.ToDictionary(b => b.Local,
            b => rigid.LinearVelocity + rigid.AngularVelocity.Cross(rigid.Transform * Center(b.Local) - center));
    }

    /// <summary>The body's block at a contact point (body-local), looking just inside the surface.</summary>
    private static int? BlockAt(Body body, Vector3 point, Vector3 normal)
    {
        foreach (var offset in new[] { 0f, -0.05f, 0.05f, -0.2f, 0.2f })
        {
            var p = point + normal * offset;
            var local = new Vector3I(Mathf.FloorToInt(p.X), Mathf.FloorToInt(p.Y), Mathf.FloorToInt(p.Z));
            var index = body.IndexOf(local);
            if (index >= 0)
                return index;
        }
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
            Rpc(MethodName.BodyPoses, moving.Select(b => b.Id).ToArray(), moving.Select(b => b.Rigid.Position).ToArray(),
                moving.Select(b => PackRotation(b.Rigid.Quaternion)).ToArray());
        if (settled.Count > 0)
            Rpc(MethodName.BodyPosesSettled, settled.Select(b => b.Id).ToArray(), settled.Select(b => b.Rigid.Position).ToArray(),
                settled.Select(b => PackRotation(b.Rigid.Quaternion)).ToArray());
    }

    /// <summary>
    /// Breaks blocks out of a body: they drop as items (if <paramref name="drops"/>) and burst into
    /// bits. If what remains is in several parts, each becomes its own body, moving as it was.
    /// </summary>
    private void Break(Body body, List<int> indices, bool drops)
    {
        var rigid = body.Rigid;
        var gone = indices.ToHashSet();
        var rest = Enumerable.Range(0, body.Blocks.Count).Where(i => !gone.Contains(i)).ToList();
        var parts = TreeFelling.Pieces(rest.Select(i => ToBlockPos(body.Blocks[i].Local)).ToList())
            .Select(part => part.Select(j => rest[j]).ToList()).ToList();

        var center = rigid.Transform * rigid.CenterOfMass;
        Vector3 VelocityAt(Vector3 at) => rigid.LinearVelocity + rigid.AngularVelocity.Cross(at - center);
        var points = new List<Vector3>();
        var colors = new List<Color>();
        var random = Random.Shared;
        foreach (var i in gone)
        {
            var block = body.Blocks[i];
            var at = rigid.Transform * Center(block.Local);
            points.Add(at);
            colors.Add(BlockColor(block.Id));
            var drop = _content.DropOf(block.Id);
            if (!drops || drop == GameContent.NoItem)
                continue;
            var velocity = VelocityAt(at) * 0.5f + new Vector3(random.NextSingle() - 0.5f, 1.5f + random.NextSingle(), random.NextSingle() - 0.5f);
            _items.Spawn(new ItemStack(drop, 1), at, rigid.Quaternion, velocity, Vector3.Zero, 0.4);
        }
        if (gone.Any(i => _content.Block(body.Blocks[i].Id).Sound == BlockSound.Leaves))
            Noise(NoiseKind.Rustle, points[0], 0.5f, gone.Count);
        if (Draw && IsInsideTree())
            Burst(points, colors);
        if (Networked)
            Rpc(MethodName.Burst, points.ToArray(), colors.ToArray());
        WakeAround(body);

        if (parts.Count == 0)
        {
            Remove(body);
            return;
        }

        // The biggest part stays this body; the others split off, each moving as that part was.
        var blocks = body.Blocks;
        for (var k = 1; k < parts.Count; k++)
        {
            var split = Add(body.Origin, parts[k].Select(i => blocks[i]).ToList(), rigid.Transform, body.Drops, body.Age);
            split.Rigid.LinearVelocity = VelocityAt(rigid.Transform * split.Rigid.CenterOfMass);
            split.Rigid.AngularVelocity = rigid.AngularVelocity;
            split.Previous = Velocities(split);
            split.PreviousLinear = split.Rigid.LinearVelocity;
        }
        body.Blocks = parts[0].Select(i => blocks[i]).ToList();
        var angular = rigid.AngularVelocity;
        Reshape(body);
        rigid.LinearVelocity = VelocityAt(rigid.Transform * rigid.CenterOfMass);
        rigid.AngularVelocity = angular;
        rigid.Sleeping = false;
        if (Networked)
            Rpc(MethodName.BodyShape, body.Id, Pack(body.Blocks));
    }

    private void Remove(Body body)
    {
        if (!_bodies.Remove(body.Id))
            return;
        body.Rigid.QueueFree();
        if (Networked)
            Rpc(MethodName.BodyRemoved, body.Id);
    }

    // ── Server: chopping ─────────────────────────────────────────────────────

    /// <summary>Where a body's block is now (its center), or null if there is no such block.</summary>
    public Vector3? BlockCenter(int id, Vector3I local) =>
        _bodies.TryGetValue(id, out var body) && body.IndexOf(local) >= 0 ? body.Rigid.Transform * Center(local) : null;

    /// <summary>The block type at a body's block, or air.</summary>
    public ushort BlockAt(int id, Vector3I local) =>
        _bodies.TryGetValue(id, out var body) && body.IndexOf(local) is var i and >= 0 ? body.Blocks[i].Id : GameContent.Air;

    /// <summary>Gives a body a shove (a punch): <paramref name="impulse"/> in kg·m/s, at a world point.</summary>
    public void Push(int id, Vector3 point, Vector3 impulse)
    {
        if (!_bodies.TryGetValue(id, out var body) || body.Rigid.Freeze)
            return;
        body.Rigid.Sleeping = false;
        body.Rigid.ApplyImpulse(impulse, point - body.Rigid.GlobalPosition);
    }

    /// <summary>A player broke one block out of a body.</summary>
    public bool Chop(int id, Vector3I local, bool drops)
    {
        if (!_bodies.TryGetValue(id, out var body) || body.IndexOf(local) is not (var i and >= 0))
            return false;
        Break(body, [i], drops);
        return true;
    }

    // ── Server: saving and joining ───────────────────────────────────────────

    public List<BlockBodyRecord> ToRecords() =>
        _bodies.Values.Select(b => new BlockBodyRecord
        {
            OriginX = b.Origin.X, OriginY = b.Origin.Y, OriginZ = b.Origin.Z,
            X = b.Rigid.Position.X, Y = b.Rigid.Position.Y, Z = b.Rigid.Position.Z,
            Qx = b.Rigid.Quaternion.X, Qy = b.Rigid.Quaternion.Y, Qz = b.Rigid.Quaternion.Z, Qw = b.Rigid.Quaternion.W,
            Blocks = b.Blocks.Select(block => new BodyBlockRecord
            {
                X = block.Local.X, Y = block.Local.Y, Z = block.Local.Z,
                Block = _content.Blocks.Get(block.Id).Id.ToString(), Worked = block.Worked, Rotation = block.Rotation,
            }).ToList(),
        }).ToList();

    public void Load(IEnumerable<BlockBodyRecord> records)
    {
        foreach (var r in records)
        {
            var blocks = new List<BodyBlock>();
            foreach (var b in r.Blocks)
                if (Core.Ids.ResourceId.TryParse(b.Block, out var name) && _content.Blocks.TryGet(name, out var entry))
                    blocks.Add(new BodyBlock(new Vector3I(b.X, b.Y, b.Z), (ushort)entry.RuntimeId, b.Worked, (byte)Math.Clamp(b.Rotation, 0, 255)));
            if (blocks.Count == 0)
                continue;
            var rotation = new Quaternion(r.Qx, r.Qy, r.Qz, r.Qw);
            if (!rotation.IsNormalized())
                rotation = Quaternion.Identity;
            var transform = new Transform3D(new Basis(rotation), new Vector3((float)r.X, (float)r.Y, (float)r.Z));
            Add(new Vector3I(r.OriginX, r.OriginY, r.OriginZ), blocks, transform, drops: true, age: ImpactGrace);
        }
    }

    /// <summary>Tells a joining player about every body.</summary>
    public void SendAllTo(long peer)
    {
        foreach (var b in _bodies.Values)
            RpcId(peer, MethodName.BodyAdded, b.Id, b.Origin, Pack(b.Blocks), b.Rigid.Position, PackRotation(b.Rigid.Quaternion));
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
        view.Node.Model?.QueueFree();
        view.Node.Model = BuildModel(view.Origin, view.Blocks);
        view.Node.AddChild(view.Node.Model);
    }

    // ── Aiming (server and clients) ──────────────────────────────────────────

    /// <summary>Works out which block of which body a ray hit (from a physics ray against <see cref="BodyLayer"/>).</summary>
    public bool TryResolve(GodotObject collider, Vector3 point, Vector3 normal, float distance, out BodyHit hit)
    {
        hit = default;
        if (collider is not CollisionObject3D obj || !obj.HasMeta(BodyMeta))
            return false;
        var id = obj.GetMeta(BodyMeta).AsInt32();
        // The node whose transform the blocks are counted in: the server's body, or a client's view.
        Node3D? node = IsServer ? _bodies.GetValueOrDefault(id)?.Rigid : _views.GetValueOrDefault(id)?.Node;
        var blocks = IsServer ? _bodies.GetValueOrDefault(id)?.Blocks : _views.GetValueOrDefault(id)?.Blocks;
        if (node is null || blocks is null)
            return false;
        var inside = node.GlobalTransform.AffineInverse() * (point - normal * 0.02f);
        var local = new Vector3I(Mathf.FloorToInt(inside.X), Mathf.FloorToInt(inside.Y), Mathf.FloorToInt(inside.Z));
        foreach (var block in blocks)
        {
            if (block.Local != local)
                continue;
            hit = new BodyHit(id, local, block.Id, node, node.GlobalTransform * new Transform3D(Basis.Identity, local), point, distance);
            return true;
        }
        return false;
    }

    // ── Drawing ──────────────────────────────────────────────────────────────

    /// <summary>
    /// A body's colliders: its blocks merged into as few boxes as possible (fewer contacts, and
    /// no edges between neighboring boxes for things to catch on, which is what made resting
    /// bodies jitter). Blocks that shatter (leaves) get their own, smaller boxes.
    /// </summary>
    /// <remarks>
    /// Every box sits <see cref="BoxInset"/> inside its block faces. Smoothed terrain bulges a
    /// little into the cells next to it, so a group of blocks coming loose would otherwise start
    /// out overlapping the ground, and be kicked out of it.
    /// </remarks>
    private void SetShapes(CollisionObject3D obj, List<BodyBlock> blocks)
    {
        foreach (var child in obj.GetChildren())
        {
            if (child is not CollisionShape3D shape)
                continue;
            obj.RemoveChild(shape);
            shape.QueueFree();
        }
        var ids = blocks.ToDictionary(b => (b.Local.X, b.Local.Y, b.Local.Z), b => b.Id);
        var boxes = Core.Physics.BoxMerger.Merge(ids.Keys, p => _content.Block(ids[p]).Material.Shatters ? 1 : 0);
        foreach (var box in boxes)
        {
            var size = new Vector3(box.Size.X, box.Size.Y, box.Size.Z);
            var shrink = box.Kind == 1 ? 0.15f : 2 * BoxInset;
            obj.AddChild(new CollisionShape3D
            {
                Shape = new BoxShape3D { Size = size - new Vector3(shrink, shrink, shrink) },
                Position = new Vector3(box.Min.X, box.Min.Y, box.Min.Z) + size / 2,
            });
        }
    }

    /// <summary>A body's mesh, made by the terrain mesher from its blocks, in body-local coordinates.</summary>
    private MeshInstance3D BuildModel(Vector3I origin, List<BodyBlock> blocks)
    {
        // The mesher works like a chunk: it only draws faces whose lower block lies inside the
        // chunk, leaving faces on the low edges to the neighbor. A body has no neighbors, so its
        // blocks sit one block in from the low edges, and every face gets drawn.
        var size = 1;
        foreach (var b in blocks)
            size = Math.Max(size, Math.Max(b.Local.X, Math.Max(b.Local.Y, b.Local.Z)) + 2);
        var n = size + 2;
        var samples = new ushort[n * n * n];
        bool[]? worked = null;
        byte[]? rotations = null;
        foreach (var b in blocks)
        {
            var index = (b.Local.X + 2) + (b.Local.Y + 2) * n + (b.Local.Z + 2) * n * n;
            samples[index] = b.Id;
            if (b.Worked)
                (worked ??= new bool[samples.Length])[index] = true;
            if (b.Rotation != 0)
                (rotations ??= new byte[samples.Length])[index] = b.Rotation;
        }
        var start = origin - Vector3I.One;
        var mesh = _mesher.Mesh(samples, size, ToBlockPos(start), worked, rotations: rotations);

        var material = BlockTextureAtlas.For(_content).CreateTerrainMaterial();
        var cutout = BlockTextureAtlas.For(_content).CreateTerrainMaterial(cutout: true);
        foreach (var m in (ShaderMaterial[])[material, cutout])
        {
            m.SetShaderParameter("object_space", true);
            m.SetShaderParameter("grid_offset", (Vector3)start);
        }
        return new MeshInstance3D
        {
            Mesh = mesh.IsEmpty ? null : ChunkStreamer.ToArrayMesh(mesh, material, cutout),
            Position = -Vector3.One, // mesh coordinates count from one block below and behind the body's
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

    private static Vector3 Center(Vector3I local) => (Vector3)local + new Vector3(0.5f, 0.5f, 0.5f);

    private static BlockPos ToBlockPos(Vector3I v) => new(v.X, v.Y, v.Z);

    private static int[] Pack(List<BodyBlock> blocks)
    {
        var packed = new int[blocks.Count * 5];
        for (var i = 0; i < blocks.Count; i++)
        {
            var b = blocks[i];
            packed[i * 5] = b.Local.X;
            packed[i * 5 + 1] = b.Local.Y;
            packed[i * 5 + 2] = b.Local.Z;
            packed[i * 5 + 3] = b.Id;
            packed[i * 5 + 4] = (b.Worked ? 1 : 0) | (b.Rotation << 1);
        }
        return packed;
    }

    private static List<BodyBlock> Unpack(int[] packed)
    {
        var blocks = new List<BodyBlock>(packed.Length / 5);
        for (var i = 0; i + 4 < packed.Length; i += 5)
            blocks.Add(new BodyBlock(new Vector3I(packed[i], packed[i + 1], packed[i + 2]), (ushort)packed[i + 3], (packed[i + 4] & 1) != 0, (byte)(packed[i + 4] >> 1)));
        return blocks;
    }

    private static Vector4 PackRotation(Quaternion q) => new(q.X, q.Y, q.Z, q.W);
    private static Quaternion Unpack(Vector4 v) => new Quaternion(v.X, v.Y, v.Z, v.W).Normalized();

    /// <summary>A rigid body that keeps the contact points of its last physics step (Godot only shows them during the step).</summary>
    private sealed partial class ContactBody : RigidBody3D
    {
        public List<(Vector3 Point, Vector3 Normal)> Contacts { get; } = [];

        public override void _IntegrateForces(PhysicsDirectBodyState3D state)
        {
            Contacts.Clear();
            for (var i = 0; i < state.GetContactCount(); i++)
                Contacts.Add((state.GetContactLocalPosition(i), state.GetContactLocalNormal(i)));
        }
    }

    private sealed class Body(int id, Vector3I origin, List<BodyBlock> blocks, ContactBody rigid, bool drops)
    {
        public int Id { get; } = id;
        /// <summary>The world block its block coordinates count from (where it came loose).</summary>
        public Vector3I Origin { get; } = origin;
        public List<BodyBlock> Blocks { get; set; } = blocks;
        public ContactBody Rigid { get; } = rigid;
        public bool Drops { get; } = drops;
        public MeshInstance3D? Model { get; set; }
        public double Age { get; set; }
        public bool SentResting { get; set; }
        /// <summary>How far its blocks reach from its center of mass.</summary>
        public float Radius { get; set; }
        /// <summary>Each block's velocity last step, to measure hits; null to start over.</summary>
        public Dictionary<Vector3I, Vector3>? Previous { get; set; }
        public Vector3? PreviousLinear { get; set; }
        /// <summary>Each block's change of velocity over the last step.</summary>
        public Dictionary<Vector3I, Vector3>? LastChange { get; set; }
        /// <summary>How long it has been barely moving (see <c>Settle</c>).</summary>
        public double Settling { get; set; }
        /// <summary>When (by <see cref="Age"/>) it last made an impact sound.</summary>
        public double LastNoise { get; set; } = double.NegativeInfinity;

        public int IndexOf(Vector3I local) => Blocks.FindIndex(b => b.Local == local);
    }

    private sealed class View(Vector3I origin, List<BodyBlock> blocks, ItemView node, StaticBody3D collider)
    {
        public Vector3I Origin { get; } = origin;
        public List<BodyBlock> Blocks { get; set; } = blocks;
        public ItemView Node { get; } = node;
        public StaticBody3D Collider { get; } = collider;
    }
}
