using System.Collections.Concurrent;
using System.Diagnostics;
using Automs.Core.Meshing;
using Automs.Core.World;
using Godot;

namespace Automs.Game.World;

/// <summary>
/// Keeps chunks around a target (the player) generated, meshed and collidable. Generation and
/// meshing run on worker threads; turning results into Godot meshes and colliders happens on
/// the main thread under a per-frame time budget so streaming never causes hitches.
/// </summary>
public partial class ChunkStreamer : Node3D
{
    private const double ApplyBudgetMs = 4.0;

    private readonly VoxelWorld _world;
    private readonly SurfaceNetsMesher _mesher;
    private readonly StandardMaterial3D _material;
    private readonly int _maxInFlight = Math.Max(1, System.Environment.ProcessorCount - 2);

    private readonly Dictionary<ChunkPos, ChunkView> _views = [];
    private readonly Dictionary<ChunkPos, int> _versions = [];
    private readonly HashSet<ChunkPos> _inFlight = [];
    private readonly ConcurrentQueue<MeshResult> _results = new();
    private readonly List<ChunkPos> _queue = [];
    private readonly Queue<ChunkPos> _remesh = new();
    private int _queueIndex;
    private ChunkPos? _center;

    public ChunkStreamer(VoxelWorld world, SurfaceNetsMesher mesher)
    {
        _world = world;
        _mesher = mesher;
        _material = new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true,
            VertexColorIsSrgb = true,
            Roughness = 1f,
        };
        _world.BlockChanged += OnBlockChanged;
    }

    public ChunkStreamer() : this(null!, null!) { }

    public Node3D? Target { get; set; }
    public int HorizontalRadius { get; set; } = 8;
    public int VerticalRadius { get; set; } = 4;

    public int ViewCount => _views.Count;
    public int InFlightCount => _inFlight.Count;
    public int QueuedCount => _queue.Count - _queueIndex + _remesh.Count;

    public SurfaceNetsMesher Mesher => _mesher;

    /// <summary>
    /// Rebuilds every shown chunk in the background (after a meshing setting changes). Old
    /// meshes and colliders stay until their replacements arrive, so nothing flickers or drops.
    /// </summary>
    public void RemeshAll()
    {
        _remesh.Clear();
        var center = _center ?? default;
        foreach (var pos in _views.Keys.OrderBy(p => Priority(p, center)))
            _remesh.Enqueue(pos);
    }

    public override void _ExitTree() => _world.BlockChanged -= OnBlockChanged;

    /// <summary>True when the chunks at and just below a position have their colliders built.</summary>
    public bool IsReadyAt(Vector3 position)
    {
        var chunk = _world.Topology.ChunkOf(_world.Topology.BlockAt(position.X, position.Y, position.Z));
        return _views.ContainsKey(chunk) && _views.ContainsKey(chunk with { Y = chunk.Y - 1 });
    }

    public override void _Process(double delta)
    {
        if (Target is null)
            return;

        var p = Target.GlobalPosition;
        var center = _world.Topology.ChunkOf(_world.Topology.BlockAt(p.X, p.Y, p.Z));
        if (center != _center)
        {
            _center = center;
            RebuildQueue(center);
            UnloadFarChunks(center);
        }

        Schedule();
        ApplyResults(center);
    }

    private void RebuildQueue(ChunkPos center)
    {
        _queue.Clear();
        _queueIndex = 0;
        for (var dz = -HorizontalRadius; dz <= HorizontalRadius; dz++)
        for (var dx = -HorizontalRadius; dx <= HorizontalRadius; dx++)
        {
            if (dx * dx + dz * dz > HorizontalRadius * HorizontalRadius)
                continue;
            for (var dy = -VerticalRadius; dy <= VerticalRadius; dy++)
            {
                var pos = new ChunkPos(center.X + dx, center.Y + dy, center.Z + dz);
                if (!_views.ContainsKey(pos) && _world.ChunkExists(pos))
                    _queue.Add(pos);
            }
        }
        // Nearest first, with vertical distance weighted more: what you stand on and see matters most.
        _queue.Sort((a, b) => Priority(a, center).CompareTo(Priority(b, center)));
    }

    private static int Priority(ChunkPos pos, ChunkPos center)
    {
        int dx = pos.X - center.X, dy = pos.Y - center.Y, dz = pos.Z - center.Z;
        return dx * dx + dz * dz + 2 * dy * dy;
    }

    private bool InRange(ChunkPos pos, ChunkPos center, int margin)
    {
        int dx = pos.X - center.X, dz = pos.Z - center.Z, r = HorizontalRadius + margin;
        return dx * dx + dz * dz <= r * r && Math.Abs(pos.Y - center.Y) <= VerticalRadius + margin;
    }

    private void UnloadFarChunks(ChunkPos center)
    {
        foreach (var pos in _views.Keys.Where(pos => !InRange(pos, center, 1)).ToList())
        {
            _views[pos].Free();
            _views.Remove(pos);
        }
        // Also drop data for border chunks that were only generated to mesh their neighbors.
        foreach (var pos in _world.LoadedPositions)
            if (!InRange(pos, center, 2))
                _world.TryUnload(pos);
    }

    private void Schedule()
    {
        while (_inFlight.Count < _maxInFlight && (_remesh.Count > 0 || _queueIndex < _queue.Count))
        {
            ChunkPos pos;
            if (_remesh.TryDequeue(out pos))
            {
                if (!_views.ContainsKey(pos) || !_inFlight.Add(pos))
                    continue;
            }
            else
            {
                pos = _queue[_queueIndex++];
                if (_views.ContainsKey(pos) || !_inFlight.Add(pos))
                    continue;
            }

            var version = _versions.GetValueOrDefault(pos);
            Task.Run(() =>
            {
                try
                {
                    _results.Enqueue(new MeshResult(pos, version, _mesher.Mesh(_world, pos), null));
                }
                catch (Exception e)
                {
                    _results.Enqueue(new MeshResult(pos, version, MeshData.Empty, e));
                }
            });
        }
    }

    private void ApplyResults(ChunkPos center)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed.TotalMilliseconds < ApplyBudgetMs && _results.TryDequeue(out var result))
        {
            _inFlight.Remove(result.Pos);
            if (result.Error is not null)
            {
                GD.PushError($"Meshing chunk {result.Pos} failed: {result.Error}");
                continue;
            }
            if (!InRange(result.Pos, center, 1))
                continue;
            if (result.Version != _versions.GetValueOrDefault(result.Pos))
                continue; // edited while meshing; the edit already remeshed it
            Apply(result.Pos, result.Mesh);
        }
    }

    private void OnBlockChanged(BlockPos pos, ushort oldId, ushort newId)
    {
        // A block is sampled by its own chunk and, at a chunk border, by the neighbors there.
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
            if (_views.ContainsKey(target) || _inFlight.Contains(target))
                Apply(target, _mesher.Mesh(_world, target));
        }
    }

    private void Apply(ChunkPos pos, MeshData mesh)
    {
        if (_views.Remove(pos, out var old))
            old.Free();

        var view = new ChunkView();
        _views[pos] = view;
        if (mesh.IsEmpty)
            return;

        var origin = new Vector3(pos.X, pos.Y, pos.Z) * _world.ChunkSize;
        var vertices = new Vector3[mesh.Positions.Length];
        var normals = new Vector3[mesh.Normals.Length];
        var colors = new Color[mesh.Colors.Length];
        for (var i = 0; i < vertices.Length; i++)
        {
            var v = mesh.Positions[i];
            var n = mesh.Normals[i];
            var c = mesh.Colors[i];
            vertices[i] = new Vector3(v.X, v.Y, v.Z);
            normals[i] = new Vector3(n.X, n.Y, n.Z);
            colors[i] = new Color(c.X, c.Y, c.Z);
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = vertices;
        arrays[(int)Mesh.ArrayType.Normal] = normals;
        arrays[(int)Mesh.ArrayType.Color] = colors;
        arrays[(int)Mesh.ArrayType.Index] = mesh.Indices;

        var arrayMesh = new ArrayMesh();
        arrayMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        arrayMesh.SurfaceSetMaterial(0, _material);

        view.Mesh = new MeshInstance3D { Mesh = arrayMesh, Position = origin };
        AddChild(view.Mesh);

        var faces = new Vector3[mesh.Indices.Length];
        for (var i = 0; i < faces.Length; i++)
            faces[i] = vertices[mesh.Indices[i]];
        var shape = new ConcavePolygonShape3D();
        shape.SetFaces(faces);
        view.Body = new StaticBody3D { Position = origin };
        view.Body.AddChild(new CollisionShape3D { Shape = shape });
        AddChild(view.Body);
    }

    private sealed class ChunkView
    {
        public MeshInstance3D? Mesh;
        public StaticBody3D? Body;

        public void Free()
        {
            Mesh?.QueueFree();
            Body?.QueueFree();
        }
    }

    private readonly record struct MeshResult(ChunkPos Pos, int Version, MeshData Mesh, Exception? Error);
}
