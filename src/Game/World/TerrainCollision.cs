using System.Collections.Concurrent;
using Automs.Core.Physics;
using Automs.Core.World;
using Godot;

namespace Automs.Game.World;

/// <summary>
/// Ground for block bodies (felled trees, things that lost their footing), and only around the
/// ones that are moving. Players and items never need it: they collide with the cell grid
/// directly (<see cref="GridCollision"/>). With nothing falling, there are no terrain colliders.
/// </summary>
/// <remarks>
/// <para>A chunk's ground is its solid cells merged into boxes on a worker thread (a flat chunk
/// is a handful, deep rock one), made straight on the physics server: one static body, its
/// shapes added while it's outside the physics world so the engine builds it once. Box shapes of
/// one size are shared. Standing leaves are left out: falling bodies crash through crowns.</para>
/// <para>Edits rebuild touched chunks the same frame (see <see cref="FlushEdits"/>), so nothing
/// falls through a fresh hole's floor.</para>
/// </remarks>
public partial class TerrainCollision : Node3D
{
    /// <summary>How far past a body's reach (its radius) ground is built, in metres.</summary>
    private const float Margin = 4f;

    /// <summary>How much further ground stays before it is dropped, in metres (so a body rocking at the edge doesn't rebuild it).</summary>
    private const float KeepMargin = 8f;

    private readonly VoxelWorld _world;
    private readonly Func<IEnumerable<(Vector3 Center, float Radius)>> _targets;
    private readonly int _maxInFlight = Math.Max(1, Workers.Count / 2);

    /// <summary>Each chunk with ground built: its static body (an empty Rid for a chunk with no ground).</summary>
    private readonly Dictionary<ChunkPos, Rid> _bodies = [];
    private readonly Dictionary<ChunkPos, int> _versions = [];
    private readonly HashSet<ChunkPos> _inFlight = [];
    private readonly ConcurrentQueue<Result> _results = new();
    private readonly HashSet<ChunkPos> _wanted = [];
    private readonly HashSet<ChunkPos> _keep = [];
    private readonly List<ChunkPos> _queue = [];
    private readonly List<ChunkPos> _drop = [];
    private readonly List<(Vector3 Center, float Radius)> _targetList = [];
    private readonly Dictionary<(int, int, int), Rid> _shapes = [];
    private readonly bool[] _ground;

    public TerrainCollision(VoxelWorld world, Func<IEnumerable<(Vector3 Center, float Radius)>> targets)
    {
        _world = world;
        _targets = targets;
        _world.RegionChanged += OnRegionChanged;
        var solid = world.Content.SolidTable;
        var cutout = world.Content.CutoutTable;
        _ground = new bool[solid.Length];
        for (var i = 0; i < solid.Length; i++)
            _ground[i] = solid[i] && !cutout[i];
    }

    public TerrainCollision() : this(null!, null!) { }

    /// <summary>Chunks with ground built.</summary>
    public int ColliderCount => _bodies.Count;

    public override void _ExitTree()
    {
        _world.RegionChanged -= OnRegionChanged;
        foreach (var body in _bodies.Values)
            if (body.IsValid)
                PhysicsServer3D.FreeRid(body);
        _bodies.Clear();
        foreach (var shape in _shapes.Values)
            PhysicsServer3D.FreeRid(shape);
        _shapes.Clear();
    }

    /// <summary>True when the ground at and just below a position (a metre and a half) is solid to physics.</summary>
    public bool IsReadyAt(Vector3 position)
    {
        var at = _world.Topology.ChunkOf(_world.Topology.CellAt(position.X, position.Y, position.Z));
        var below = _world.Topology.ChunkOf(_world.Topology.CellAt(position.X, position.Y - 1.5f, position.Z));
        return _bodies.ContainsKey(at) && (below == at || _bodies.ContainsKey(below) || !_world.ChunkExists(below));
    }

    public override void _Process(double delta)
    {
        using var frameTimer = FrameTimers.Time("colliders");
        FlushEdits();
        Retarget();
        Schedule();
        ApplyResults();
    }

    /// <summary>Works out which chunks need ground (near a body) and drops what's well away from every one.</summary>
    private void Retarget()
    {
        _targetList.Clear();
        _targetList.AddRange(_targets());
        _wanted.Clear();
        _keep.Clear();
        foreach (var (center, radius) in _targetList)
        {
            Around(center, radius + Margin, _wanted);
            Around(center, radius + Margin + KeepMargin, _keep);
        }

        _queue.Clear();
        foreach (var pos in _wanted)
            if (!_bodies.ContainsKey(pos) && !_inFlight.Contains(pos))
                _queue.Add(pos);
        _queue.Sort((a, b) => Priority(a).CompareTo(Priority(b)));

        _drop.Clear();
        foreach (var pos in _bodies.Keys)
            if (!_keep.Contains(pos))
                _drop.Add(pos);
        foreach (var pos in _drop)
        {
            if (_bodies[pos].IsValid)
                PhysicsServer3D.FreeRid(_bodies[pos]);
            _bodies.Remove(pos);
        }

        void Around(Vector3 center, float reach, HashSet<ChunkPos> into)
        {
            var low = _world.Topology.ChunkOf(_world.Topology.CellAt(center.X - reach, center.Y - reach, center.Z - reach));
            var high = _world.Topology.ChunkOf(_world.Topology.CellAt(center.X + reach, center.Y + reach, center.Z + reach));
            for (var y = low.Y; y <= high.Y; y++)
            for (var z = low.Z; z <= high.Z; z++)
            for (var x = low.X; x <= high.X; x++)
            {
                var pos = new ChunkPos(x, y, z);
                if (_world.ChunkExists(pos))
                    into.Add(pos);
            }
        }
    }

    /// <summary>Nearest a body first, and the chunk under it before the rest.</summary>
    private float Priority(ChunkPos pos)
    {
        var size = _world.ChunkSize * Cells.Size;
        var middle = (new Vector3(pos.X, pos.Y, pos.Z) + Vector3.One * 0.5f) * size;
        var best = float.MaxValue;
        foreach (var (center, _) in _targetList)
            best = Math.Min(best, (middle - center).LengthSquared());
        return best;
    }

    private void Schedule()
    {
        foreach (var pos in _queue)
        {
            if (_inFlight.Count >= _maxInFlight)
                break;
            _inFlight.Add(pos);
            var version = _versions.GetValueOrDefault(pos);
            Workers.Run(() =>
            {
                try
                {
                    _results.Enqueue(new Result(pos, version, Boxes(pos), null));
                }
                catch (Exception e)
                {
                    _results.Enqueue(new Result(pos, version, [], e));
                }
            });
        }
    }

    /// <summary>A chunk's ground as boxes, in cells from its corner. Safe on any thread.</summary>
    private List<BlockBox> Boxes(ChunkPos pos)
    {
        var chunk = _world.GetOrGenerate(pos);
        var size = chunk.Size;
        if (chunk.Uniform is { } id)
            return _ground[id] ? [new BlockBox((0, 0, 0), (size, size, size), 0)] : [];
        var cells = chunk.Cells!;
        // The chunk stores x + size * (y + size * z), the order MergeGrid wants.
        var filled = new bool[cells.Length];
        var any = false;
        for (var i = 0; i < cells.Length; i++)
            any |= filled[i] = _ground[cells[i]];
        return any ? BoxMerger.MergeGrid(filled, size, size, size) : [];
    }

    /// <summary>
    /// Puts ground from the background in place, within the shared <see cref="FrameBudget"/>, but
    /// always at least one chunk a frame: a body waits frozen for it, and chunk loading alone can
    /// spend the whole budget for seconds.
    /// </summary>
    private void ApplyResults()
    {
        var first = true;
        while ((first || FrameBudget.HasTime) && _results.TryDequeue(out var result))
        {
            first = false;
            _inFlight.Remove(result.Pos);
            if (result.Error is not null)
            {
                GD.PushError($"Ground for chunk {result.Pos} failed: {result.Error}");
                continue;
            }
            // Edited meanwhile (the edit rebuilt it) or no longer wanted: drop it.
            if (!_keep.Contains(result.Pos) || result.Version != _versions.GetValueOrDefault(result.Pos))
                continue;
            using (FrameBudget.Measure())
                SetChunk(result.Pos, result.Boxes);
        }
    }

    private void OnRegionChanged(BlockPos min, BlockPos max)
    {
        foreach (var target in Cells.ChunksAround(_world, min, max))
        {
            _versions[target] = _versions.GetValueOrDefault(target) + 1;
            if (_bodies.ContainsKey(target) || _inFlight.Contains(target))
                _dirty.Add(target);
        }
    }

    /// <summary>Chunks edited since the last frame, rebuilt together once per frame.</summary>
    private readonly HashSet<ChunkPos> _dirty = [];

    /// <summary>
    /// Rebuilds the edited chunks' ground now (in parallel). Runs every frame, and also right
    /// before blocks come out of the world as a body: the body must not start inside the ground
    /// of the very blocks it was made from.
    /// </summary>
    public void FlushEdits()
    {
        if (_dirty.Count == 0)
            return;
        var targets = _dirty.ToArray();
        _dirty.Clear();
        var boxes = new List<BlockBox>[targets.Length];
        Parallel.For(0, targets.Length, i => boxes[i] = Boxes(targets[i]));
        for (var i = 0; i < targets.Length; i++)
            SetChunk(targets[i], boxes[i]);
    }

    /// <summary>Replaces a chunk's ground with <paramref name="boxes"/> (in cells from its corner).</summary>
    private void SetChunk(ChunkPos pos, List<BlockBox> boxes)
    {
        if (_bodies.TryGetValue(pos, out var old) && old.IsValid)
            PhysicsServer3D.FreeRid(old);
        if (boxes.Count == 0)
        {
            _bodies[pos] = default;
            return;
        }
        var body = PhysicsServer3D.BodyCreate();
        PhysicsServer3D.BodySetMode(body, PhysicsServer3D.BodyMode.Static);
        PhysicsServer3D.BodySetCollisionLayer(body, PhysicsLayers.Terrain);
        PhysicsServer3D.BodySetCollisionMask(body, 0);
        PhysicsServer3D.BodySetState(body, PhysicsServer3D.BodyState.Transform,
            new Transform3D(Basis.Identity, Cells.ChunkCorner(pos, _world.ChunkSize)));
        // All shapes first, then into the physics world: the engine builds the body once.
        foreach (var box in boxes)
        {
            var size = new Vector3(box.Size.X, box.Size.Y, box.Size.Z) * Cells.Size;
            var center = new Vector3(box.Min.X, box.Min.Y, box.Min.Z) * Cells.Size + size / 2;
            PhysicsServer3D.BodyAddShape(body, Shape(box.Size), new Transform3D(Basis.Identity, center));
        }
        PhysicsServer3D.BodySetSpace(body, GetWorld3D().Space);
        _bodies[pos] = body;
    }

    /// <summary>A box shape of a size (in cells), shared by every box that size.</summary>
    private Rid Shape((int X, int Y, int Z) cells)
    {
        if (_shapes.TryGetValue(cells, out var shape))
            return shape;
        shape = PhysicsServer3D.BoxShapeCreate();
        PhysicsServer3D.ShapeSetData(shape, new Vector3(cells.X, cells.Y, cells.Z) * (Cells.Size / 2));
        _shapes[cells] = shape;
        return shape;
    }

    private readonly record struct Result(ChunkPos Pos, int Version, List<BlockBox> Boxes, Exception? Error);
}
