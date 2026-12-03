using Automs.Core.Content;
using Automs.Core.Items;
using Automs.Core.Meshing;
using Automs.Core.World;
using Automs.Game.Items;
using Godot;

namespace Automs.Game.World;

/// <summary>
/// Felled trees: the cut-off part of a tree tips over as one rigid body, hits the ground, and
/// breaks into log drops with a burst of leaves. The server simulates them; clients draw mirrors
/// that follow the poses it sends (as with items).
/// </summary>
/// <remarks>
/// A falling tree is meshed by the terrain mesher from its own blocks, at the world position it
/// was cut from, so it looks exactly like the tree that stood there. Trees only collide with
/// terrain: they pass through players, items and each other.
/// </remarks>
public partial class FallingTrees : Node3D
{
    public const uint TreeLayer = 4;
    private const double StateInterval = 0.05;
    private const double MaxFallTime = 8;
    private const float LandTilt = 1.2f;     // radians from upright: lying down enough to break up
    private const float TipSpeed = 0.35f;    // radians per second, the initial nudge
    private const float LogMass = 60f;
    private const float LeavesMass = 8f;

    private readonly GameContent _content;
    private readonly SurfaceNetsMesher _mesher;
    private readonly ItemSync _items;
    private readonly TreeFelling _felling;
    private readonly Dictionary<int, Tree> _trees = [];     // server
    private readonly Dictionary<int, ItemView> _views = [];  // clients
    private int _nextId = 1;
    private double _sinceState;

    public FallingTrees(GameContent content, SurfaceNetsMesher mesher, ItemSync items)
    {
        _content = content;
        _mesher = mesher;
        _items = items;
        _felling = content is null ? null! : new TreeFelling(content);
    }

    public FallingTrees() : this(null!, null!, null!) { }

    public bool IsServer { get; set; }
    public bool Networked { get; set; }
    public bool Draw { get; set; } = true;
    public TerrainCollision? Collision { get; set; }

    public int Count => IsServer ? _trees.Count : _views.Count;

    // ── Server ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Starts a tree falling. The blocks must already be gone from the world. It tips toward
    /// <paramref name="direction"/> (horizontal); <paramref name="drops"/> says whether its logs drop as items.
    /// </summary>
    public void Fell(IReadOnlyList<(BlockPos Pos, ushort Id)> blocks, Vector3 direction, bool drops)
    {
        if (!IsServer || blocks.Count == 0)
            return;
        var (origin, packed) = Pack(blocks);
        var id = _nextId++;
        var body = new RigidBody3D
        {
            Name = $"Tree{id}",
            Position = origin,
            CollisionLayer = TreeLayer,
            CollisionMask = ItemEntity.TerrainLayer,
            ContactMonitor = true,
            MaxContactsReported = 4,
            ContinuousCd = true,
            AngularDamp = 0.3f,
            PhysicsMaterialOverride = new PhysicsMaterial { Friction = 1f, Bounce = 0.05f },
        };

        // One box per block; the center of mass from the blocks' weights (logs heavy, leaves light).
        var mass = 0f;
        var weighted = Vector3.Zero;
        var pivot = new Vector3(0, float.MaxValue, 0);
        foreach (var (pos, block) in blocks)
        {
            var center = new Vector3(pos.X, pos.Y, pos.Z) - origin + new Vector3(0.5f, 0.5f, 0.5f);
            var isLog = _felling.IsLog(block);
            var m = isLog ? LogMass : LeavesMass;
            mass += m;
            weighted += center * m;
            if (isLog && center.Y - 0.5f < pivot.Y)
                pivot = center with { Y = center.Y - 0.5f };
            var size = isLog ? 1f : 0.85f;
            body.AddChild(new CollisionShape3D { Shape = new BoxShape3D { Size = new Vector3(size, size, size) }, Position = center });
        }
        var com = weighted / mass;
        if (pivot.Y == float.MaxValue)
            pivot = com;
        body.Mass = mass;
        body.CenterOfMassMode = RigidBody3D.CenterOfMassModeEnum.Custom;
        body.CenterOfMass = com;

        // Tip over around the bottom of the trunk, top first toward the given direction.
        direction = new Vector3(direction.X, 0, direction.Z);
        if (direction.LengthSquared() < 1e-4f)
            direction = Vector3.Forward;
        direction = direction.Normalized();
        var spin = Vector3.Up.Cross(direction) * TipSpeed;
        body.AngularVelocity = spin;
        body.LinearVelocity = spin.Cross(com - pivot);

        if (Draw)
            body.AddChild(BuildModel(origin, packed));
        AddChild(body);
        _trees[id] = new Tree(id, body, blocks.ToList(), drops);
        if (Networked)
            Rpc(MethodName.TreeFelled, id, origin, packed);
    }

    /// <summary>Breaks every falling tree up now (before saving, so nothing is lost mid-fall).</summary>
    public void FinishAll()
    {
        foreach (var tree in _trees.Values.ToList())
            BreakUp(tree);
    }

    /// <summary>Tells a joining player about trees that are falling right now.</summary>
    public void SendAllTo(long peer)
    {
        foreach (var tree in _trees.Values)
        {
            var (origin, packed) = Pack(tree.Blocks);
            RpcId(peer, MethodName.TreeFelled, tree.Id, origin, packed);
            RpcId(peer, MethodName.TreePoses, new[] { tree.Id }, new[] { tree.Body.Position }, new[] { PackRotation(tree.Body.Quaternion) });
        }
    }

    public override void _PhysicsProcess(double delta)
    {
        if (!IsServer)
            return;
        foreach (var tree in _trees.Values.ToList())
        {
            tree.Age += delta;
            var ready = Collision?.IsReadyAt(tree.Body.GlobalPosition) ?? true;
            if (tree.Body.Freeze == ready)
                tree.Body.Freeze = !ready;
            var tilt = tree.Body.Basis.Y.AngleTo(Vector3.Up);
            var landed = tilt > LandTilt && tree.Body.GetContactCount() > 0;
            // Caught on something (a neighbor's crown, a hillside) and come to a stop.
            var stalled = tree.Body.AngularVelocity.Length() < 0.08f && tree.Body.LinearVelocity.Length() < 0.3f;
            var stuck = tree.Age > 1 && (stalled || tree.Body.Sleeping);
            if (landed || stuck || tree.Age > MaxFallTime)
                BreakUp(tree);
        }

        _sinceState += delta;
        if (_sinceState >= StateInterval && Networked && _trees.Count > 0)
        {
            _sinceState = 0;
            var list = _trees.Values.ToList();
            Rpc(MethodName.TreePoses, list.Select(t => t.Id).ToArray(), list.Select(t => t.Body.Position).ToArray(),
                list.Select(t => PackRotation(t.Body.Quaternion)).ToArray());
        }
    }

    /// <summary>The tree comes apart: each log becomes a dropped item where it lay, the leaves burst.</summary>
    private void BreakUp(Tree tree)
    {
        if (!_trees.Remove(tree.Id))
            return;
        var transform = tree.Body.Transform; // this node sits at the world origin
        var (min, _) = Pack(tree.Blocks);
        var random = Random.Shared;
        var leaves = new List<Vector3>();
        foreach (var (pos, block) in tree.Blocks)
        {
            var local = new Vector3(pos.X, pos.Y, pos.Z) - min + new Vector3(0.5f, 0.5f, 0.5f);
            var at = transform * local;
            if (!_felling.IsLog(block))
            {
                leaves.Add(at);
                continue;
            }
            var drop = _content.DropOf(block);
            if (!tree.Drops || drop == GameContent.NoItem)
                continue;
            var velocity = tree.Body.LinearVelocity * 0.3f +
                new Vector3(random.NextSingle() - 0.5f, 1.5f + random.NextSingle(), random.NextSingle() - 0.5f);
            _items.Spawn(new ItemStack(drop, 1), at, tree.Body.Quaternion, velocity, Vector3.Zero, 0.4);
        }
        if (Draw && IsInsideTree())
            Burst(leaves, LeafColor(tree.Blocks));
        tree.Body.QueueFree();
        if (Networked)
            Rpc(MethodName.TreeBroke, tree.Id, leaves.ToArray(), LeafColor(tree.Blocks));
    }

    // ── Clients ──────────────────────────────────────────────────────────────

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void TreeFelled(int id, Vector3 origin, int[] packed)
    {
        if (!Draw)
            return;
        if (_views.Remove(id, out var old))
            old.QueueFree();
        var view = new ItemView { Name = $"TreeView{id}" };
        view.Model = BuildModel(origin, packed);
        view.AddChild(view.Model);
        view.SetPose(origin, Quaternion.Identity, snap: true);
        AddChild(view);
        _views[id] = view;
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.UnreliableOrdered)]
    private void TreePoses(int[] ids, Vector3[] positions, Vector4[] rotations)
    {
        var count = Math.Min(ids.Length, Math.Min(positions.Length, rotations.Length));
        for (var i = 0; i < count; i++)
            if (_views.TryGetValue(ids[i], out var view))
                view.SetPose(positions[i], new Quaternion(rotations[i].X, rotations[i].Y, rotations[i].Z, rotations[i].W).Normalized());
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void TreeBroke(int id, Vector3[] leaves, Color color)
    {
        if (_views.Remove(id, out var view))
            view.QueueFree();
        if (Draw)
            Burst(leaves, color);
    }

    // ── Drawing ──────────────────────────────────────────────────────────────

    /// <summary>The tree's mesh, made by the terrain mesher from its blocks, in block-local coordinates.</summary>
    private Node3D BuildModel(Vector3 origin, int[] packed)
    {
        int sx = 1, sy = 1, sz = 1;
        for (var i = 0; i < packed.Length; i += 4)
        {
            sx = Math.Max(sx, packed[i] + 1);
            sy = Math.Max(sy, packed[i + 1] + 1);
            sz = Math.Max(sz, packed[i + 2] + 1);
        }
        var size = Math.Max(sx, Math.Max(sy, sz));
        var n = size + 2;
        var samples = new ushort[n * n * n];
        for (var i = 0; i < packed.Length; i += 4)
            samples[(packed[i] + 1) + (packed[i + 1] + 1) * n + (packed[i + 2] + 1) * n * n] = (ushort)packed[i + 3];
        var start = new BlockPos(Mathf.RoundToInt(origin.X), Mathf.RoundToInt(origin.Y), Mathf.RoundToInt(origin.Z));
        var mesh = _mesher.Mesh(samples, size, start);

        var material = BlockTextureAtlas.For(_content).CreateTerrainMaterial();
        material.SetShaderParameter("object_space", true);
        material.SetShaderParameter("grid_offset", origin);
        return new MeshInstance3D { Mesh = mesh.IsEmpty ? null : ChunkStreamer.ToArrayMesh(mesh, material) };
    }

    /// <summary>A puff of leaf bits from where the leaves were when the tree broke up.</summary>
    private void Burst(IReadOnlyList<Vector3> leaves, Color color)
    {
        if (leaves.Count == 0)
            return;
        var particles = new CpuParticles3D
        {
            Emitting = false,
            OneShot = true,
            Amount = Math.Clamp(leaves.Count * 3, 12, 150),
            Lifetime = 1.4,
            Explosiveness = 0.9f,
            Mesh = new BoxMesh { Size = new Vector3(0.12f, 0.12f, 0.12f), Material = new StandardMaterial3D { AlbedoColor = color, Roughness = 1f } },
            EmissionShape = CpuParticles3D.EmissionShapeEnum.Points,
            EmissionPoints = leaves.ToArray(),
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

    private Color LeafColor(List<(BlockPos Pos, ushort Id)> blocks)
    {
        foreach (var (_, block) in blocks)
        {
            if (_felling.IsLog(block))
                continue;
            var (r, g, b) = _content.Block(block).Color;
            return new Color(r, g, b);
        }
        return new Color(0.2f, 0.4f, 0.15f);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    /// <summary>The blocks' lowest corner, and the blocks as (dx, dy, dz, id) from it.</summary>
    private static (Vector3 Origin, int[] Packed) Pack(IReadOnlyList<(BlockPos Pos, ushort Id)> blocks)
    {
        int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue;
        foreach (var (p, _) in blocks)
        {
            minX = Math.Min(minX, p.X);
            minY = Math.Min(minY, p.Y);
            minZ = Math.Min(minZ, p.Z);
        }
        var packed = new int[blocks.Count * 4];
        for (var i = 0; i < blocks.Count; i++)
        {
            var (p, id) = blocks[i];
            packed[i * 4] = p.X - minX;
            packed[i * 4 + 1] = p.Y - minY;
            packed[i * 4 + 2] = p.Z - minZ;
            packed[i * 4 + 3] = id;
        }
        return (new Vector3(minX, minY, minZ), packed);
    }

    private static Vector4 PackRotation(Quaternion q) => new(q.X, q.Y, q.Z, q.W);

    private sealed class Tree(int id, RigidBody3D body, List<(BlockPos Pos, ushort Id)> blocks, bool drops)
    {
        public int Id { get; } = id;
        public RigidBody3D Body { get; } = body;
        public List<(BlockPos Pos, ushort Id)> Blocks { get; } = blocks;
        public bool Drops { get; } = drops;
        public double Age { get; set; }
    }
}
