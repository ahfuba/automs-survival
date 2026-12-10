using System.Collections.Concurrent;
using System.Diagnostics;
using Automs.Core.Lighting;
using Automs.Core.Meshing;
using Automs.Core.World;
using Godot;

namespace Automs.Game.World;

/// <summary>
/// Keeps chunks around a target (the player) generated and drawn. Generation, meshing and laying
/// the vertex buffers out the way the GPU takes them all run on worker threads; the main thread
/// only hands the ready buffers to the rendering server, within the shared
/// <see cref="FrameBudget"/>. Chunks are drawn straight through the rendering server (a mesh and
/// an instance each), not as nodes.
/// </summary>
public partial class ChunkStreamer : Node3D
{
    private readonly VoxelWorld _world;
    private readonly VoxelMesher _mesher;
    private readonly ShaderMaterial _material;
    private readonly ShaderMaterial _cutoutMaterial;
    private readonly Rid _materialRid, _cutoutRid;
    private readonly int _maxInFlight = Workers.Count;
    private readonly LightField _lightField;
    private readonly ChunkLight _light;
    private readonly Dictionary<ChunkPos, int> _lightVersions = [];
    private readonly HashSet<ChunkPos> _lightInFlight = [];
    private readonly Queue<ChunkPos> _relight = new();
    private readonly HashSet<ChunkPos> _relightQueued = [];

    private readonly Dictionary<ChunkPos, ChunkView> _views = [];
    private readonly Dictionary<ChunkPos, int> _versions = [];
    private readonly HashSet<ChunkPos> _inFlight = [];
    private readonly ConcurrentQueue<MeshResult> _results = new();
    private readonly Queue<ChunkPos> _remesh = new();
    private int _queueIndex;
    private ChunkPos? _center;

    public ChunkStreamer(VoxelWorld world, VoxelMesher mesher)
    {
        _world = world;
        _mesher = mesher;
        _material = BlockTextureAtlas.For(world.Content).CreateTerrainMaterial();
        _cutoutMaterial = BlockTextureAtlas.For(world.Content).CreateTerrainMaterial(cutout: true);
        // Chunks dissolve into the long view at the edge of what they cover (see FarFade).
        _material.SetShaderParameter("fade_out", true);
        _cutoutMaterial.SetShaderParameter("fade_out", true);
        _lightField = new LightField(world!);
        _light = new ChunkLight(_lightField.BoxSize);
        _material.SetShaderParameter("light_volumes", _light.Texture);
        _cutoutMaterial.SetShaderParameter("light_volumes", _light.Texture);
        foreach (var material in new[] { _material, _cutoutMaterial })
        {
            material.SetShaderParameter("light_slots", _light.Slots);
            material.SetShaderParameter("chunk_lit", true);
            material.SetShaderParameter("chunk_size", (float)world!.ChunkSize);
        }
        _materialRid = _material.GetRid();
        _cutoutRid = _cutoutMaterial.GetRid();
        _world.RegionChanged += OnRegionChanged;
        HorizontalRadius = Cells.Chunks(DefaultDistance, world?.ChunkSize ?? 32);
        VerticalRadius = Cells.Chunks(64, world?.ChunkSize ?? 32);
    }

    public ChunkStreamer() : this(null!, null!) { }

    public Node3D? Target { get; set; }
    /// <summary>How far round the player chunks are drawn by default, in metres (<c>--render-distance</c>); the long view takes over past it.</summary>
    public const int DefaultDistance = 256;

    /// <summary>How far chunks are drawn, in chunks (<see cref="DefaultDistance"/> around, 64 m up and down).</summary>
    public int HorizontalRadius { get; set; }
    public int VerticalRadius { get; set; }

    /// <summary>
    /// How far round the player chunks get their own light, in chunks (128 m). Past it the land is
    /// drawn in full daylight: caves that far off can't be seen into anyway.
    /// </summary>
    public int LightRadius { get; set; } = 8;

    /// <summary>Chunks with their light on the GPU, and how many can be.</summary>
    public (int InUse, int Capacity) LightSlots => (_light.InUse, _light.Capacity);

    public int ViewCount => _views.Count;
    public int InFlightCount => _inFlight.Count;
    public int QueuedCount => Offsets().Length - _queueIndex + _remesh.Count;

    public VoxelMesher Mesher => _mesher;

    /// <summary>A chunk's terrain was drawn (first shown, or redrawn after an edit).</summary>
    public event Action<ChunkPos>? ChunkShown;

    /// <summary>A chunk went out of view.</summary>
    public event Action<ChunkPos>? ChunkHidden;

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

    public override void _ExitTree()
    {
        _world.RegionChanged -= OnRegionChanged;
        foreach (var view in _views.Values)
            view.Free(_light);
        _views.Clear();
        _light.Dispose();
    }

    public override void _Process(double delta)
    {
        using (FrameTimers.Time("chunks: edits"))
            FlushEdits();
        if (Target is null)
            return;

        var p = Target.GlobalPosition;
        var center = _world.Topology.ChunkOf(_world.Topology.CellAt(p.X, p.Y, p.Z));
        if (center != _center)
        {
            using var _ = FrameTimers.Time("chunks: new centre");
            _center = center;
            _queueIndex = 0; // nearest first again, around the new centre
            UnloadFarViews(center);
            UpdateLightRange(center);
            _unloadScan = _world.LoadedPositions;
            _unloadIndex = 0;
        }

        using (FrameTimers.Time("chunks: unload"))
            UnloadFarData(center);
        using (FrameTimers.Time("chunks: schedule"))
            Schedule(center);
        using (FrameTimers.Time("chunks: upload"))
            ApplyResults(center);
        _light.Flush();
    }

    /// <summary>
    /// Every chunk offset in view range, nearest first (vertical distance weighted more: what you
    /// stand on and see matters most). Worked out once; streaming walks it from the current
    /// centre instead of building and sorting a queue of thousands of chunks each time the
    /// player crosses a chunk border.
    /// </summary>
    private ChunkPos[] Offsets()
    {
        if (_offsets is not null && _offsetRadii == (HorizontalRadius, VerticalRadius))
            return _offsets;
        var offsets = new List<ChunkPos>();
        for (var dz = -HorizontalRadius; dz <= HorizontalRadius; dz++)
        for (var dx = -HorizontalRadius; dx <= HorizontalRadius; dx++)
        {
            if (dx * dx + dz * dz > HorizontalRadius * HorizontalRadius)
                continue;
            for (var dy = -VerticalRadius; dy <= VerticalRadius; dy++)
                offsets.Add(new ChunkPos(dx, dy, dz));
        }
        offsets.Sort((a, b) => Priority(a, default).CompareTo(Priority(b, default)));
        _offsetRadii = (HorizontalRadius, VerticalRadius);
        return _offsets = [.. offsets];
    }

    private ChunkPos[]? _offsets;
    private (int, int) _offsetRadii;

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

    private void UnloadFarViews(ChunkPos center)
    {
        _far.Clear();
        foreach (var pos in _views.Keys)
            if (!InRange(pos, center, 1))
                _far.Add(pos);
        foreach (var pos in _far)
        {
            _views[pos].Free(_light);
            _views.Remove(pos);
            ChunkHidden?.Invoke(pos);
        }
    }

    private readonly List<ChunkPos> _far = [];

    /// <summary>Chunks in memory to look over for unloading, a slice per frame (see <see cref="UnloadFarData"/>).</summary>
    private ChunkPos[] _unloadScan = [];
    private int _unloadIndex;
    private const int UnloadPerFrame = 256;

    /// <summary>
    /// Drops data for chunks well out of range (border chunks only generated to mesh their
    /// neighbours, and what the player left behind), a slice of them per frame.
    /// </summary>
    private void UnloadFarData(ChunkPos center)
    {
        var end = Math.Min(_unloadScan.Length, _unloadIndex + UnloadPerFrame);
        for (; _unloadIndex < end; _unloadIndex++)
            if (!InRange(_unloadScan[_unloadIndex], center, 2))
                _world.TryUnload(_unloadScan[_unloadIndex]);
    }

    private void Schedule(ChunkPos center)
    {
        var offsets = Offsets();
        // Edited chunks first. One still being meshed from before the edit waits for that to
        // come back (it is thrown away, being out of date) and goes next time.
        if (_soon.Count > 0)
        {
            _soonPicked.Clear();
            foreach (var pos in _soon)
            {
                if (_inFlight.Count >= _maxInFlight)
                    break;
                if (_inFlight.Contains(pos))
                    continue;
                _soonPicked.Add(pos);
                MeshInBackground(pos);
            }
            _soon.ExceptWith(_soonPicked);
        }
        // Relighting takes a few workers at most: new chunks showing up matters more.
        var lightJobs = Math.Max(1, _maxInFlight / 4);
        for (var tries = _relight.Count; tries > 0 && _lightInFlight.Count < lightJobs && _inFlight.Count + _lightInFlight.Count < _maxInFlight && _relight.TryDequeue(out var dark); tries--)
        {
            _relightQueued.Remove(dark);
            if (_views.ContainsKey(dark) && !_inFlight.Contains(dark) && !_lightInFlight.Contains(dark))
                LightInBackground(dark);
            else if (_views.ContainsKey(dark) && _relightQueued.Add(dark))
                _relight.Enqueue(dark); // busy: after the job running now
        }
        while (_inFlight.Count + _lightInFlight.Count < _maxInFlight && (_remesh.Count > 0 || _queueIndex < offsets.Length))
        {
            ChunkPos pos;
            if (_remesh.TryDequeue(out pos))
            {
                if (!_views.ContainsKey(pos) || _inFlight.Contains(pos))
                    continue;
            }
            else
            {
                var offset = offsets[_queueIndex++];
                pos = new ChunkPos(center.X + offset.X, center.Y + offset.Y, center.Z + offset.Z);
                if (_views.ContainsKey(pos) || !_world.ChunkExists(pos) || _inFlight.Contains(pos))
                    continue;
            }

            MeshInBackground(pos);
        }
    }

    /// <summary>Meshes a chunk on a worker; the result comes back through <see cref="ApplyResults"/>.</summary>
    private void MeshInBackground(ChunkPos pos)
    {
        _inFlight.Add(pos);
        var version = _versions.GetValueOrDefault(pos);
        var lightVersion = _lightVersions.GetValueOrDefault(pos);
        // Only the chunks right round the player are lit before they show (so the cave you stand in
        // never flashes bright); the rest show at once and are lit just after, in the background.
        var lit = InLightRange(pos) && Near(pos, 2);
        Workers.Run(() =>
        {
            try
            {
                var mesh = _mesher.Mesh(_world, pos);
                var light = lit && !mesh.IsEmpty ? Light(pos) : null;
                _results.Enqueue(new MeshResult(pos, version, Pack(mesh), null, lit && !mesh.IsEmpty, light, lightVersion));
            }
            catch (Exception e)
            {
                _results.Enqueue(new MeshResult(pos, version, Pack(MeshData.Empty), e));
            }
        });
    }

    /// <summary>Relights a drawn chunk on a worker (light near it changed), leaving its mesh.</summary>
    private void LightInBackground(ChunkPos pos)
    {
        _lightInFlight.Add(pos);
        var lightVersion = _lightVersions.GetValueOrDefault(pos);
        Workers.Run(() =>
        {
            try
            {
                _results.Enqueue(new MeshResult(pos, 0, null, null, true, Light(pos), lightVersion));
            }
            catch (Exception e)
            {
                _results.Enqueue(new MeshResult(pos, 0, null, e, true, null, lightVersion));
            }
        });
    }

    /// <summary>A chunk's light as texels, or null for all open sky (worker threads).</summary>
    private byte[]? Light(ChunkPos pos) => _lightField.Compute(pos) is { } light ? ChunkLight.Pack(light) : null;

    private bool Near(ChunkPos pos, int chunks) =>
        _center is { } c && Math.Abs(pos.X - c.X) <= chunks && Math.Abs(pos.Y - c.Y) <= chunks && Math.Abs(pos.Z - c.Z) <= chunks;

    private bool InLightRange(ChunkPos pos)
    {
        if (_center is not { } c)
            return false;
        int dx = pos.X - c.X, dy = pos.Y - c.Y, dz = pos.Z - c.Z;
        return dx * dx + dz * dz <= LightRadius * LightRadius && Math.Abs(dy) <= LightRadius;
    }

    /// <summary>The player moved on: chunks coming into light range get lit, those leaving give back their layer.</summary>
    private void UpdateLightRange(ChunkPos center)
    {
        foreach (var (pos, view) in _views)
        {
            if (!view.Instance.IsValid)
                continue;
            var inRange = InLightRange(pos);
            if (!inRange && view.Lit)
            {
                int dx = pos.X - center.X, dz = pos.Z - center.Z, r = LightRadius + 1;
                if (dx * dx + dz * dz <= r * r && Math.Abs(pos.Y - center.Y) <= r)
                    continue; // keep it a little past the edge, so walking to and fro doesn't relight
                view.SetLight(_light, null, computed: false);
            }
            else if (inRange && !view.Lit)
                QueueRelight(pos);
        }
    }

    private void QueueRelight(ChunkPos pos)
    {
        _lightVersions[pos] = _lightVersions.GetValueOrDefault(pos) + 1;
        if (_relightQueued.Add(pos))
            _relight.Enqueue(pos);
    }

    private void ApplyResults(ChunkPos center)
    {
        while (FrameBudget.HasTime && _results.TryDequeue(out var result))
        {
            using var spend = FrameBudget.Measure();
            if (result.Mesh is null)
            {
                // Light only.
                _lightInFlight.Remove(result.Pos);
                if (result.Error is not null)
                    GD.PushError($"Lighting chunk {result.Pos} failed: {result.Error}");
                else if (result.LightVersion == _lightVersions.GetValueOrDefault(result.Pos) && _views.TryGetValue(result.Pos, out var lit) && InLightRange(result.Pos))
                    lit.SetLight(_light, result.Light);
                continue;
            }
            _inFlight.Remove(result.Pos);
            if (result.Error is not null)
            {
                GD.PushError($"Meshing chunk {result.Pos} failed: {result.Error}");
                continue;
            }
            if (!InRange(result.Pos, center, 1) || result.Version != _versions.GetValueOrDefault(result.Pos))
                continue; // out of range now, or edited while meshing (the edit already remeshed it)
            Apply(result.Pos, result.Mesh);
            if (!result.Lit && !result.Mesh.IsEmpty && InLightRange(result.Pos) && !_views[result.Pos].Lit)
                QueueRelight(result.Pos);
            if (result.Lit)
            {
                if (result.LightVersion == _lightVersions.GetValueOrDefault(result.Pos))
                    _views[result.Pos].SetLight(_light, result.Light);
                else
                    QueueRelight(result.Pos); // the light changed meanwhile
            }
        }
    }

    private void OnRegionChanged(BlockPos min, BlockPos max)
    {
        // A cell is sampled by its own chunk and, at a chunk border, by the neighbours there.
        foreach (var target in Cells.ChunksAround(_world, min, max))
        {
            _versions[target] = _versions.GetValueOrDefault(target) + 1;
            if (_views.ContainsKey(target) || _inFlight.Contains(target))
                _dirty.Add(target);
        }
        // Light reaches 15 cells, and sky light falls all the way down: relight the chunks that
        // far round the change, and every one below it in those columns.
        var size = _world.ChunkSize;
        var m = LightField.Margin;
        int cx0 = FloorDiv(min.X - m, size), cx1 = FloorDiv(max.X + m, size);
        int cz0 = FloorDiv(min.Z - m, size), cz1 = FloorDiv(max.Z + m, size);
        int cy1 = FloorDiv(max.Y + m, size);
        var bottom = (_center?.Y ?? 0) - VerticalRadius - 1;
        for (var cz = cz0; cz <= cz1; cz++)
        for (var cx = cx0; cx <= cx1; cx++)
        for (var cy = cy1; cy >= bottom; cy--)
        {
            var pos = new ChunkPos(cx, cy, cz);
            if (!InLightRange(pos) || !_views.TryGetValue(pos, out var view) || !view.Instance.IsValid)
                continue;
            if (_dirty.Contains(pos))
                _lightVersions[pos] = _lightVersions.GetValueOrDefault(pos) + 1; // relit with its new mesh
            else
                QueueRelight(pos);
        }
    }

    private static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);

    /// <summary>
    /// Chunks edited since the last frame. They're remeshed together once per frame, not once per
    /// edit: a felled tree takes many cells out at once.
    /// </summary>
    private readonly HashSet<ChunkPos> _dirty = [];

    /// <summary>Remeshes the edited chunks now (in parallel), so edits show the same frame.</summary>
    private void FlushEdits()
    {
        if (_dirty.Count == 0)
            return;
        // A big change (a felled tree leaving the world) is remeshed in the background; the old
        // meshes show until the new ones arrive.
        if (_dirty.Count > SyncFlushMax)
        {
            _soon.UnionWith(_dirty);
            _dirty.Clear();
            return;
        }
        var targets = _dirty.ToArray();
        _dirty.Clear();
        var meshes = new PackedMesh[targets.Length];
        var lights = new byte[]?[targets.Length];
        var lit = targets.Select(InLightRange).ToArray();
        // Packed in parallel, but made into meshes here: rendering-server calls from other threads
        // wait for the main thread, which would be waiting right here for them.
        Parallel.For(0, targets.Length, i =>
        {
            var mesh = _mesher.Mesh(_world, targets[i]);
            lit[i] &= !mesh.IsEmpty;
            if (lit[i])
                lights[i] = Light(targets[i]);
            meshes[i] = Pack(mesh);
        });
        for (var i = 0; i < targets.Length; i++)
        {
            _soon.Remove(targets[i]);
            Apply(targets[i], meshes[i]);
            if (lit[i])
                _views[targets[i]].SetLight(_light, lights[i]);
        }
    }

    /// <summary>
    /// The most edited chunks remeshed at once, the same frame (a player's 1 m break touches up
    /// to eight). Bigger changes are remeshed in the background (see <see cref="_soon"/>).
    /// </summary>
    private const int SyncFlushMax = 8;

    /// <summary>Edited chunks to remesh in the background, before any new ones.</summary>
    private readonly HashSet<ChunkPos> _soon = [];

    private readonly List<ChunkPos> _soonPicked = [];

    private void Apply(ChunkPos pos, PackedMesh mesh)
    {
        var slot = -1;
        var wasLit = false;
        if (_views.Remove(pos, out var old))
        {
            slot = old.Free(_light, keepSlot: !mesh.IsEmpty);
            wasLit = old.Lit;
        }

        var view = new ChunkView { Pos = pos };
        _views[pos] = view;
        ChunkShown?.Invoke(pos);
        if (mesh.IsEmpty)
            return;
        view.Mesh = CreateMesh(mesh, _materialRid, _cutoutRid);
        view.Instance = RenderingServer.InstanceCreate2(view.Mesh, GetWorld3D().Scenario);
        RenderingServer.InstanceSetTransform(view.Instance, new Transform3D(Basis.Identity, Cells.ChunkCorner(pos, _world.ChunkSize)));
        if (slot >= 0)
        {
            // Keeps the old light until the new arrives (with this mesh, or soon after).
            view.Slot = slot;
            view.Lit = wasLit;
        }
    }

    /// <summary>
    /// Makes a rendering-server mesh from <see cref="Pack"/>ed surfaces (main thread: from other
    /// threads, rendering-server calls wait for the main thread). Free it with
    /// <see cref="RenderingServer.FreeRid"/>.
    /// </summary>
    public static Rid CreateMesh(PackedMesh packed, Rid material, Rid cutoutMaterial)
    {
        var mesh = RenderingServer.MeshCreate();
        var surfaces = 0;
        AddSurface(mesh, packed.Opaque, material, ref surfaces);
        AddSurface(mesh, packed.Cutout, cutoutMaterial, ref surfaces);
        return mesh;
    }

    /// <remarks>
    /// Never ask the rendering server anything back here (such as how many surfaces the mesh
    /// has): rendering runs on its own thread, and a question waits for it to finish drawing the
    /// frame, up to tens of milliseconds.
    /// </remarks>
    private static void AddSurface(Rid mesh, PackedSurface? surface, Rid material, ref int surfaces)
    {
        if (surface is null)
            return;
        RenderingServer.MeshAddSurfaceFromArrays(mesh, RenderingServer.PrimitiveType.Triangles, Arrays(surface), compressFormat: (RenderingServer.ArrayFormat)(long)CustomFormats);
        RenderingServer.MeshSurfaceSetMaterial(mesh, surfaces++, material);
    }

    /// <summary>
    /// Turns mesher output into a drawable mesh for the terrain shader: one surface for ordinary
    /// faces with <paramref name="material"/>, and one for see-through faces (leaves) with
    /// <paramref name="cutoutMaterial"/>.
    /// </summary>
    public static ArrayMesh ToArrayMesh(MeshData mesh, Material material, Material cutoutMaterial) =>
        ToArrayMesh(Pack(mesh), material, cutoutMaterial);

    /// <summary>Makes a drawable mesh from <see cref="Pack"/>'s arrays (main thread; the cheap part).</summary>
    public static ArrayMesh ToArrayMesh(PackedMesh packed, Material material, Material cutoutMaterial)
    {
        var arrayMesh = new ArrayMesh();
        AddSurface(arrayMesh, packed.Opaque, material);
        AddSurface(arrayMesh, packed.Cutout, cutoutMaterial);
        return arrayMesh;
    }

    /// <summary>A mesh split into its surfaces and laid out as the terrain shader reads it.</summary>
    public sealed record PackedMesh(PackedSurface? Opaque, PackedSurface? Cutout)
    {
        public bool IsEmpty => Opaque is null && Cutout is null;

    }

    public sealed record PackedSurface(Vector3[] Vertices, Vector3[] Normals, float[] Faces, float[] Textures, int[] Indices);

    /// <summary>
    /// Lays mesher output out for drawing: one surface for ordinary faces and one for see-through
    /// faces (leaves). Safe on any thread, so it's done where the meshing is: for a leafy chunk
    /// this was a good part of a frame.
    /// </summary>
    public static PackedMesh Pack(MeshData mesh) =>
        mesh.IsEmpty ? new PackedMesh(null, null) : new PackedMesh(PackSurface(mesh, cutout: false), PackSurface(mesh, cutout: true));


    /// <summary>The triangles of one kind (see-through or not), or null if there are none.</summary>
    private static PackedSurface? PackSurface(MeshData mesh, bool cutout)
    {
        var remap = new int[mesh.Positions.Length];
        Array.Fill(remap, -1);
        var count = 0;
        var indices = new List<int>();
        for (var t = 0; t < mesh.Indices.Length; t += 3)
        {
            if (VoxelMesher.IsCutout(mesh.Faces[mesh.Indices[t]].W) != cutout)
                continue;
            for (var k = 0; k < 3; k++)
            {
                var source = mesh.Indices[t + k];
                if (remap[source] < 0)
                    remap[source] = count++;
                indices.Add(remap[source]);
            }
        }
        if (indices.Count == 0)
            return null;

        var vertices = new Vector3[count];
        var normals = new Vector3[count];
        var faces = new float[count * 4];
        var textures = new float[count * 2];
        for (var source = 0; source < remap.Length; source++)
        {
            var i = remap[source];
            if (i < 0)
                continue;
            var v = mesh.Positions[source];
            var n = mesh.Normals[source];
            vertices[i] = new Vector3(v.X, v.Y, v.Z);
            normals[i] = new Vector3(n.X, n.Y, n.Z);
            var f = mesh.Faces[source];
            faces[i * 4] = f.X; faces[i * 4 + 1] = f.Y; faces[i * 4 + 2] = f.Z; faces[i * 4 + 3] = f.W;
            textures[i * 2] = mesh.Textures[source].X;
            textures[i * 2 + 1] = mesh.Textures[source].Y;
        }
        return new PackedSurface(vertices, normals, faces, textures, indices.ToArray());
    }

    private static void AddSurface(ArrayMesh arrayMesh, PackedSurface? surface, Material material)
    {
        if (surface is null)
            return;
        arrayMesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, Arrays(surface), flags: CustomFormats);
        arrayMesh.SurfaceSetMaterial(arrayMesh.GetSurfaceCount() - 1, material);
    }

    private static Godot.Collections.Array Arrays(PackedSurface surface)
    {
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = surface.Vertices;
        arrays[(int)Mesh.ArrayType.Normal] = surface.Normals;
        arrays[(int)Mesh.ArrayType.Custom0] = surface.Faces;
        arrays[(int)Mesh.ArrayType.Custom1] = surface.Textures;
        arrays[(int)Mesh.ArrayType.Index] = surface.Indices;
        return arrays;
    }

    /// <summary>Custom 0 holds four full floats (block IDs need the precision), custom 1 two (which texture, and its turns).</summary>
    private static readonly Mesh.ArrayFormat CustomFormats =
        (Mesh.ArrayFormat)((long)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom0Shift) |
        (Mesh.ArrayFormat)((long)Mesh.ArrayCustomFormat.RgFloat << (int)Mesh.ArrayFormat.FormatCustom1Shift);

    /// <summary>A drawn chunk: its rendering-server mesh and instance (both empty for a chunk with nothing to draw).</summary>
    private sealed class ChunkView
    {
        public Rid Mesh, Instance;
        public ChunkPos Pos;

        /// <summary>Its layer in <see cref="ChunkLight"/>, or −1 (drawn in full daylight).</summary>
        public int Slot = -1;

        /// <summary>Whether its light was worked out (it may still have no layer: all open sky).</summary>
        public bool Lit;

        /// <summary>Gives it its light (texels), or none (null: full daylight).</summary>
        public void SetLight(ChunkLight light, byte[]? texels, bool computed = true)
        {
            Lit = computed;
            if (texels is null)
            {
                light.Release(Slot);
                Slot = -1;
            }
            else
            {
                if (Slot < 0)
                    Slot = light.Take();
                if (Slot >= 0)
                    light.Upload(Slot, texels);
            }
            light.Map(Pos, Slot);
        }

        /// <summary>Frees it; its light layer too, unless kept for the chunk's next mesh (returned).</summary>
        public int Free(ChunkLight light, bool keepSlot = false)
        {
            if (Instance.IsValid)
                RenderingServer.FreeRid(Instance);
            if (Mesh.IsValid)
                RenderingServer.FreeRid(Mesh);
            if (keepSlot)
                return Slot;
            if (Slot >= 0)
                light.Map(Pos, -1);
            light.Release(Slot);
            return -1;
        }
    }

    private readonly record struct MeshResult(ChunkPos Pos, int Version, PackedMesh? Mesh, Exception? Error,
        bool Lit = false, byte[]? Light = null, int LightVersion = 0);

}
