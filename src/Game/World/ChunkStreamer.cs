using System.Collections.Concurrent;
using System.Diagnostics;
using Automs.Core.Meshing;
using Automs.Core.World;
using Godot;

namespace Automs.Game.World;

/// <summary>
/// Keeps chunks around a target (the player) generated and drawn. Generation and meshing run on
/// worker threads; turning results into Godot meshes happens on the main thread under a
/// per-frame time budget so streaming never causes hitches. Colliders are
/// <see cref="TerrainCollision"/>'s job.
/// </summary>
public partial class ChunkStreamer : Node3D
{
    private const double ApplyBudgetMs = 4.0;

    private readonly VoxelWorld _world;
    private readonly SurfaceNetsMesher _mesher;
    private readonly ShaderMaterial _material;
    private readonly ShaderMaterial _cutoutMaterial;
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
        _material = BlockTextureAtlas.For(world.Content).CreateTerrainMaterial();
        _cutoutMaterial = BlockTextureAtlas.For(world.Content).CreateTerrainMaterial(cutout: true);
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

    public override void _Process(double delta)
    {
        FlushEdits();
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
                _dirty.Add(target);
        }
    }

    /// <summary>
    /// Chunks edited since the last frame. They're remeshed together once per frame, not once per
    /// block: a felled tree takes dozens of blocks out at once, and remeshing a chunk per block
    /// froze the game for a moment.
    /// </summary>
    private readonly HashSet<ChunkPos> _dirty = [];

    /// <summary>Remeshes the edited chunks now (in parallel), so edits show the same frame.</summary>
    private void FlushEdits()
    {
        if (_dirty.Count == 0)
            return;
        var targets = _dirty.ToArray();
        _dirty.Clear();
        var meshes = new MeshData[targets.Length];
        Parallel.For(0, targets.Length, i => meshes[i] = _mesher.Mesh(_world, targets[i]));
        for (var i = 0; i < targets.Length; i++)
            Apply(targets[i], meshes[i]);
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
        var arrayMesh = ToArrayMesh(mesh, _material, _cutoutMaterial);
        view.Mesh = new MeshInstance3D { Mesh = arrayMesh, Position = origin };
        AddChild(view.Mesh);
    }

    /// <summary>
    /// Turns mesher output into a drawable mesh for the terrain shader: one surface for ordinary
    /// faces with <paramref name="material"/>, and one for see-through faces (leaves) with
    /// <paramref name="cutoutMaterial"/>.
    /// </summary>
    public static ArrayMesh ToArrayMesh(MeshData mesh, Material material, Material cutoutMaterial)
    {
        var arrayMesh = new ArrayMesh();
        AddSurface(arrayMesh, mesh, cutout: false, material);
        AddSurface(arrayMesh, mesh, cutout: true, cutoutMaterial);
        return arrayMesh;
    }

    /// <summary>Adds the triangles of one kind (see-through or not) as a surface, if there are any.</summary>
    private static void AddSurface(ArrayMesh arrayMesh, MeshData mesh, bool cutout, Material material)
    {
        var remap = new Dictionary<int, int>();
        var indices = new List<int>();
        for (var t = 0; t < mesh.Indices.Length; t += 3)
        {
            if (CutoutMesher.IsCutout(mesh.Faces[mesh.Indices[t]].W) != cutout)
                continue;
            for (var k = 0; k < 3; k++)
            {
                var source = mesh.Indices[t + k];
                if (!remap.TryGetValue(source, out var index))
                    remap[source] = index = remap.Count;
                indices.Add(index);
            }
        }
        if (indices.Count == 0)
            return;

        var count = remap.Count;
        var vertices = new Vector3[count];
        var normals = new Vector3[count];
        var uvs = new Vector2[count];
        var faces = new float[count * 4];
        var corners = new float[count * 4];
        var textures = new float[count * 2];
        foreach (var (source, i) in remap)
        {
            var v = mesh.Positions[source];
            var n = mesh.Normals[source];
            vertices[i] = new Vector3(v.X, v.Y, v.Z);
            normals[i] = new Vector3(n.X, n.Y, n.Z);
            uvs[i] = new Vector2(mesh.FaceUvs[source].X, mesh.FaceUvs[source].Y);
            var f = mesh.Faces[source];
            var c = mesh.Corners[source];
            faces[i * 4] = f.X; faces[i * 4 + 1] = f.Y; faces[i * 4 + 2] = f.Z; faces[i * 4 + 3] = f.W;
            corners[i * 4] = c.X; corners[i * 4 + 1] = c.Y; corners[i * 4 + 2] = c.Z; corners[i * 4 + 3] = c.W;
            textures[i * 2] = mesh.Textures[source].X;
            textures[i * 2 + 1] = mesh.Textures[source].Y;
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = vertices;
        arrays[(int)Mesh.ArrayType.Normal] = normals;
        arrays[(int)Mesh.ArrayType.TexUV] = uvs;
        arrays[(int)Mesh.ArrayType.Custom0] = faces;
        arrays[(int)Mesh.ArrayType.Custom1] = corners;
        arrays[(int)Mesh.ArrayType.Custom2] = textures;
        arrays[(int)Mesh.ArrayType.Index] = indices.ToArray();
        arrayMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays, flags: CustomFormats);
        arrayMesh.SurfaceSetMaterial(arrayMesh.GetSurfaceCount() - 1, material);
    }

    /// <summary>Both custom vertex channels hold four full floats (block IDs need the precision).</summary>
    private static readonly Mesh.ArrayFormat CustomFormats =
        (Mesh.ArrayFormat)((long)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom0Shift) |
        (Mesh.ArrayFormat)((long)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom1Shift) |
        (Mesh.ArrayFormat)((long)Mesh.ArrayCustomFormat.RgFloat << (int)Mesh.ArrayFormat.FormatCustom2Shift);

    private sealed class ChunkView
    {
        public MeshInstance3D? Mesh;

        public void Free() => Mesh?.QueueFree();
    }

    private readonly record struct MeshResult(ChunkPos Pos, int Version, MeshData Mesh, Exception? Error);
}
