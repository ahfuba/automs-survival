using System.Collections.Concurrent;
using System.Diagnostics;
using Automs.Core.Meshing;
using Automs.Core.World;
using Godot;

namespace Automs.Game.World;

/// <summary>
/// Terrain colliders around a set of points (players). Built from the same smooth mesh the
/// player sees, so physical things rest exactly on the drawn ground. Runs on every machine that
/// simulates physics: the server (around every player) and each client (around itself).
/// </summary>
/// <remarks>
/// Meshing runs on worker threads; colliders are created on the main thread under a time budget.
/// Edits rebuild the touched chunks at once, so nothing falls through a fresh hole's floor.
/// </remarks>
public partial class TerrainCollision : Node3D
{
    private const double ApplyBudgetMs = 3.0;

    private readonly VoxelWorld _world;
    private readonly SurfaceNetsMesher _mesher;
    private readonly Func<IEnumerable<Vector3>> _targets;
    private readonly int _maxInFlight = Math.Max(1, System.Environment.ProcessorCount / 2);

    private readonly Dictionary<ChunkPos, StaticBody3D?> _bodies = [];
    private readonly Dictionary<ChunkPos, int> _versions = [];
    private readonly HashSet<ChunkPos> _inFlight = [];
    private readonly ConcurrentQueue<Result> _results = new();
    private readonly HashSet<ChunkPos> _wanted = [];
    private readonly List<ChunkPos> _queue = [];
    private readonly Queue<ChunkPos> _rebuild = new();
    private List<ChunkPos> _centers = [];
    private int _queueIndex;

    public TerrainCollision(VoxelWorld world, SurfaceNetsMesher mesher, Func<IEnumerable<Vector3>> targets)
    {
        _world = world;
        _mesher = mesher;
        _targets = targets;
        _world.BlockChanged += OnBlockChanged;
    }

    public TerrainCollision() : this(null!, null!, null!) { }

    public int HorizontalRadius { get; set; } = 3;
    public int VerticalRadius { get; set; } = 2;
    public int ColliderCount => _bodies.Count;

    public override void _ExitTree() => _world.BlockChanged -= OnBlockChanged;

    /// <summary>True when the ground at and just below a position is solid to physics.</summary>
    public bool IsReadyAt(Vector3 position)
    {
        var chunk = _world.Topology.ChunkOf(_world.Topology.BlockAt(position.X, position.Y, position.Z));
        return _bodies.ContainsKey(chunk) && _bodies.ContainsKey(chunk with { Y = chunk.Y - 1 });
    }

    /// <summary>Rebuilds every collider in the background (after a meshing setting changes).</summary>
    public void RebuildAll()
    {
        _rebuild.Clear();
        foreach (var pos in _bodies.Keys)
            _rebuild.Enqueue(pos);
    }

    public override void _Process(double delta)
    {
        FlushEdits();
        var centers = _targets()
            .Select(p => _world.Topology.ChunkOf(_world.Topology.BlockAt(p.X, p.Y, p.Z)))
            .Distinct()
            .OrderBy(c => (c.X, c.Y, c.Z))
            .ToList();
        if (!centers.SequenceEqual(_centers))
        {
            _centers = centers;
            Retarget();
        }
        Schedule();
        ApplyResults();
    }

    private void Retarget()
    {
        _wanted.Clear();
        foreach (var center in _centers)
            for (var dz = -HorizontalRadius; dz <= HorizontalRadius; dz++)
            for (var dx = -HorizontalRadius; dx <= HorizontalRadius; dx++)
            {
                if (dx * dx + dz * dz > HorizontalRadius * HorizontalRadius)
                    continue;
                for (var dy = -VerticalRadius; dy <= VerticalRadius; dy++)
                {
                    var pos = new ChunkPos(center.X + dx, center.Y + dy, center.Z + dz);
                    if (_world.ChunkExists(pos))
                        _wanted.Add(pos);
                }
            }

        _queue.Clear();
        _queueIndex = 0;
        _queue.AddRange(_wanted.Where(p => !_bodies.ContainsKey(p)));
        _queue.Sort((a, b) => Priority(a).CompareTo(Priority(b)));

        // Keep a margin around what is wanted so walking back and forth doesn't rebuild.
        foreach (var pos in _bodies.Keys.Where(p => !NearWanted(p)).ToList())
        {
            _bodies[pos]?.QueueFree();
            _bodies.Remove(pos);
        }
    }

    private int Priority(ChunkPos pos)
    {
        var best = int.MaxValue;
        foreach (var c in _centers)
        {
            int dx = pos.X - c.X, dy = pos.Y - c.Y, dz = pos.Z - c.Z;
            best = Math.Min(best, dx * dx + dz * dz + 2 * dy * dy);
        }
        return best;
    }

    private bool NearWanted(ChunkPos pos)
    {
        var r = HorizontalRadius + 1;
        foreach (var c in _centers)
        {
            int dx = pos.X - c.X, dz = pos.Z - c.Z;
            if (dx * dx + dz * dz <= r * r && Math.Abs(pos.Y - c.Y) <= VerticalRadius + 1)
                return true;
        }
        return false;
    }

    private void Schedule()
    {
        while (_inFlight.Count < _maxInFlight && (_rebuild.Count > 0 || _queueIndex < _queue.Count))
        {
            ChunkPos pos;
            if (_rebuild.TryDequeue(out pos))
            {
                if (!_bodies.ContainsKey(pos) || !_inFlight.Add(pos))
                    continue;
            }
            else
            {
                pos = _queue[_queueIndex++];
                if (_bodies.ContainsKey(pos) || !_inFlight.Add(pos))
                    continue;
            }

            var version = _versions.GetValueOrDefault(pos);
            Task.Run(() =>
            {
                try
                {
                    _results.Enqueue(new Result(pos, version, _mesher.Mesh(_world, pos, collision: true), null));
                }
                catch (Exception e)
                {
                    _results.Enqueue(new Result(pos, version, MeshData.Empty, e));
                }
            });
        }
    }

    private void ApplyResults()
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed.TotalMilliseconds < ApplyBudgetMs && _results.TryDequeue(out var result))
        {
            _inFlight.Remove(result.Pos);
            if (result.Error is not null)
            {
                GD.PushError($"Collision for chunk {result.Pos} failed: {result.Error}");
                continue;
            }
            if (!NearWanted(result.Pos) || result.Version != _versions.GetValueOrDefault(result.Pos))
                continue;
            Apply(result.Pos, result.Mesh);
        }
    }

    private void OnBlockChanged(BlockPos pos, ushort oldId, ushort newId)
    {
        var size = _world.ChunkSize;
        var chunk = _world.Topology.ChunkOf(pos);
        var (lx, ly, lz) = _world.Topology.LocalInChunk(pos);
        Span<int> xs = [0, lx == 0 ? -1 : lx == size - 1 ? 1 : 0];
        Span<int> ys = [0, ly == 0 ? -1 : ly == size - 1 ? 1 : 0];
        Span<int> zs = [0, lz == 0 ? -1 : lz == size - 1 ? 1 : 0];

        var done = new HashSet<ChunkPos>();
        foreach (var dx in xs)
        foreach (var dy in ys)
        foreach (var dz in zs)
        {
            var target = new ChunkPos(chunk.X + dx, chunk.Y + dy, chunk.Z + dz);
            if (!done.Add(target) || !_world.ChunkExists(target))
                continue;
            _versions[target] = _versions.GetValueOrDefault(target) + 1;
            if (_bodies.ContainsKey(target) || _inFlight.Contains(target))
                _dirty.Add(target);
        }
    }

    /// <summary>
    /// Chunks edited since the last frame. They're remeshed together once per frame, not once per
    /// block: a felled tree takes dozens of blocks out at once, and remeshing a chunk per block
    /// froze the game for a moment.
    /// </summary>
    private readonly HashSet<ChunkPos> _dirty = [];

    /// <summary>
    /// Remeshes the edited chunks now (in parallel). Runs every frame, and also right before
    /// blocks come out of the world as a body: the body must not start inside the colliders of
    /// the very blocks it was made from.
    /// </summary>
    public void FlushEdits()
    {
        if (_dirty.Count == 0)
            return;
        var targets = _dirty.ToArray();
        _dirty.Clear();
        var meshes = new MeshData[targets.Length];
        Parallel.For(0, targets.Length, i => meshes[i] = _mesher.Mesh(_world, targets[i], collision: true));
        for (var i = 0; i < targets.Length; i++)
            Apply(targets[i], meshes[i]);
    }

    private void Apply(ChunkPos pos, MeshData mesh)
    {
        if (_bodies.Remove(pos, out var old) && old is not null)
        {
            RemoveChild(old); // out of the physics world now, not at the end of the frame
            old.QueueFree();
        }
        if (mesh.IsEmpty)
        {
            _bodies[pos] = null; // nothing solid here, but it is known
            return;
        }

        var faces = new Vector3[mesh.Indices.Length];
        for (var i = 0; i < faces.Length; i++)
        {
            var v = mesh.Positions[mesh.Indices[i]];
            faces[i] = new Vector3(v.X, v.Y, v.Z);
        }
        var shape = new ConcavePolygonShape3D { BackfaceCollision = true };
        shape.SetFaces(faces);
        var body = new StaticBody3D { Position = new Vector3(pos.X, pos.Y, pos.Z) * _world.ChunkSize };
        body.AddChild(new CollisionShape3D { Shape = shape });
        AddChild(body);
        _bodies[pos] = body;
    }

    private readonly record struct Result(ChunkPos Pos, int Version, MeshData Mesh, Exception? Error);
}
