using System.Collections.Concurrent;
using Automs.Core.Content;
using Automs.Core.World;
using Automs.Core.World.Generation;
using Godot;

namespace Automs.Game.World;

/// <summary>
/// The long view: the whole world drawn out to its far side, as simplified terrain in rings that
/// get coarser with distance (<see cref="FarView"/>), so mountains kilometres away stand on the
/// horizon. Worked out on this machine from the world's seed, so it costs the server and the
/// network nothing.
/// </summary>
/// <remarks>
/// <para>Where real chunks are drawn, the far terrain is cut away (per chunk, and only at the
/// heights the chunks cover), so it fills in exactly what they don't: the land beyond them, land
/// still loading, and valleys far below a mountain top that are out of the chunks' reach.</para>
/// <para>Tiles are sampled and laid out on a thread of their own at low priority, so they never
/// hold up the chunks. A tile that leaves the view stays until whatever replaces it is ready, so
/// moving never opens a gap.</para>
/// <para>What can be seen is limited by the world and the air, as it is by eye: the haze is set
/// for a clear day, about 50 km of visibility.</para>
/// </remarks>
public partial class FarTerrain : Node3D
{
    private readonly int MaskSize; // chunk columns round the viewer that the cut-away covers: all the drawn ones

    private readonly VoxelWorld _world;
    private readonly ChunkStreamer _streamer;
    private readonly FarView _view;
    private readonly ShaderMaterial _ground, _water, _treeBlocks;

    /// <summary>
    /// Blocks dissolve into the far terrain over this band (metres from the viewer), ending just
    /// inside what the chunks always cover (the render distance).
    /// </summary>
    private readonly float BlocksFrom, BlocksTo;
    private const float BlocksBand = 44, BlocksInside = 4;

    /// <summary>
    /// Far trees thin out into the forest canopy over this band; the levels with trees
    /// (<see cref="FarView.TreeLevels"/>) always reach past it.
    /// </summary>
    private const float TreesFrom = 1500, TreesTo = 1950;

    private readonly Dictionary<FarTileKey, Tile> _shown = [];
    private readonly HashSet<FarTileKey> _wanted = [];
    private readonly List<FarTileKey> _retiring = [];
    private readonly ConcurrentQueue<Built> _built = new();
    private readonly object _lock = new();
    private List<Job> _queue = [];               // under _lock: still to build, in order
    private readonly HashSet<Job> _building = [];  // under _lock
    private readonly Dictionary<FarTileKey, Surface?> _earlyTrees = []; // trees built before their tile's ground

    /// <summary>
    /// A piece of work: a tile's ground and water, or (second, being slower) its trees. <c>Edit</c>
    /// counts the changes to the world (<see cref="FarEdits"/>) it was queued after.
    /// </summary>
    private readonly record struct Job(FarTileKey Key, bool Trees, int Edit = 0);

    private readonly FarEdits _edits;
    private int _editCount;
    private readonly Dictionary<FarTileKey, int> _editedAt = [];        // the change a tile was last touched by
    private readonly HashSet<(FarTileKey Key, bool Trees)> _rebuild = []; // shown, but out of date
    private (int, int)? _center;
    private bool _changed;

    // Which chunks are drawn: a bit per chunk layer, per chunk column.
    private readonly Dictionary<(int, int), ulong> _drawn = [];
    private readonly int _layerOffset;
    private readonly Image _mask;
    private readonly ImageTexture _maskTexture;
    private (int, int) _maskOrigin = (int.MinValue, 0);
    private bool _maskDirty = true;

    public FarTerrain(VoxelWorld world, ChunkStreamer streamer, FarEdits edits)
    {
        _world = world;
        _streamer = streamer;
        _edits = edits;
        var settings = world.Topology.Settings;
        _view = new FarView(settings);
        _layerOffset = -settings.MinY / settings.ChunkSize;
        var reach = streamer.HorizontalRadius * settings.ChunkSize * Grid.CellSize;
        BlocksTo = Math.Max(BlocksBand, reach - BlocksInside);
        BlocksFrom = BlocksTo - BlocksBand;
        MaskSize = 2 * (streamer.HorizontalRadius + 2);

        var atlas = BlockTextureAtlas.For(world.Content);
        var content = world.Content;
        var oakLeaves = atlas.Average(content.BlockId(BaseBlocks.OakLeavesId), 0);
        var pineLeaves = atlas.Average(content.BlockId(BaseBlocks.PineLeavesId), 0);

        _mask = Image.CreateEmpty(MaskSize, MaskSize, false, Image.Format.Rgf);
        _maskTexture = ImageTexture.CreateFromImage(_mask);
        double minX = settings.MinX * Grid.CellSize, minZ = settings.MinZ * Grid.CellSize;
        var bounds = new Vector4((float)minX, (float)minZ,
            (float)(minX + settings.WidthBlocks * Grid.CellSize), (float)(minZ + settings.DepthBlocks * Grid.CellSize));
        if (settings.WrapEastWest)
            bounds = new Vector4(-1e9f, bounds.Y, 1e9f, bounds.W);
        _ground = Material("res://src/Game/World/FarTerrain.gdshader", bounds, settings.ChunkSize);
        _water = Material("res://src/Game/World/FarWater.gdshader", bounds, settings.ChunkSize);
        _treeBlocks = Material("res://src/Game/World/FarTerrain.gdshader", bounds, settings.ChunkSize);
        foreach (var material in new[] { _ground, _treeBlocks })
        {
            material.SetShaderParameter("block_textures", atlas.Array);
            material.SetShaderParameter("block_info", atlas.Info);
            material.SetShaderParameter("oak_leaves", oakLeaves.LinearToSrgb());
            material.SetShaderParameter("pine_leaves", pineLeaves.LinearToSrgb());
        }
        _treeBlocks.SetShaderParameter("trees", true);
        FarFade.SetBands(BlocksFrom, BlocksTo, TreesFrom, TreesTo);

        streamer.ChunkShown += OnChunkShown;
        streamer.ChunkHidden += OnChunkHidden;
        edits.Changed += OnEdited;
        var threads = Math.Clamp(System.Environment.ProcessorCount / 3, 1, 4);
        for (var i = 0; i < threads; i++)
            new Thread(Work) { IsBackground = true, Priority = ThreadPriority.Lowest, Name = $"Far terrain {i}" }.Start();
    }

    public FarTerrain() : this(null!, null!, null!) { }

    /// <summary>Tiles drawn, and still to build (for the debug overlay).</summary>
    public int TileCount => _shown.Count;
    public int Pending
    {
        get { lock (_lock) return _queue.Count + _building.Count; }
    }

    private ShaderMaterial Material(string path, Vector4 bounds, int chunkSize)
    {
        var material = new ShaderMaterial { Shader = GD.Load<Shader>(path) };
        material.SetShaderParameter("drawn_chunks", _maskTexture);
        material.SetShaderParameter("world_bounds", bounds);
        material.SetShaderParameter("chunk_size", (float)(chunkSize * Grid.CellSize));
        material.SetShaderParameter("mask_size", MaskSize);
        return material;
    }

    public override void _ExitTree()
    {
        _streamer.ChunkShown -= OnChunkShown;
        _streamer.ChunkHidden -= OnChunkHidden;
        _edits.Changed -= OnEdited;
        lock (_lock)
        {
            _queue = [];
            _stopping = true;
            Monitor.PulseAll(_lock);
        }
        foreach (var tile in _shown.Values)
            tile.Free();
        _shown.Clear();
        FarFade.Reset();
    }

    private bool _stopping;

    public override void _Process(double delta)
    {
        var camera = GetViewport().GetCamera3D();
        Vector3? eye = camera?.GlobalPosition ?? _streamer.Target?.GlobalPosition;
        if (eye is not { } at)
            return;
        FarFade.SetViewer(at);
        var size0 = FarView.TileSize(0);
        var center = ((int)Math.Floor(at.X / size0), (int)Math.Floor(at.Z / size0));
        if (center != _center)
        {
            using var _ = FrameTimers.Time("far: replan");
            _center = center;
            Replan(at);
        }
        using (FrameTimers.Time("far: upload"))
            Apply();
        if (_changed)
        {
            using var _ = FrameTimers.Time("far: retire");
            _changed = false;
            Retire();
        }
        using (FrameTimers.Time("far: mask"))
            UpdateMask(at);
    }

    // ---------------------------------------------------------------- which tiles

    /// <summary>Works out the tiles for a new viewpoint and queues those not yet drawn, finest and nearest first.</summary>
    private void Replan(Vector3 at)
    {
        var tiles = _view.Tiles(at.X, at.Z);
        _wanted.Clear();
        _wanted.UnionWith(tiles);
        // All the ground first (it's quick: the whole view in seconds), then the trees.
        var missing = tiles.Where(t => !_shown.ContainsKey(t)).OrderBy(t => Order(t, at)).Select(t => new Job(t, false))
            .Concat(tiles.Where(t => t.Level <= FarView.TreeLevels && !(_shown.GetValueOrDefault(t)?.HasTrees ?? false) && !_earlyTrees.ContainsKey(t))
                .OrderBy(t => Order(t, at)).Select(t => new Job(t, true)))
            .ToList();
        foreach (var key in _earlyTrees.Keys.Where(k => !_wanted.Contains(k)).ToList())
            _earlyTrees.Remove(key);
        _rebuild.RemoveWhere(r => !_wanted.Contains(r.Key));
        lock (_lock)
        {
            missing.RemoveAll(_building.Contains);
            missing.InsertRange(0, RebuildJobs());
            _queue = missing;
            Monitor.PulseAll(_lock);
        }
        foreach (var key in _shown.Keys)
            if (!_wanted.Contains(key) && !_retiring.Contains(key))
                _retiring.Add(key);
        _changed = true;
    }

    /// <summary>
    /// A changed column (from the server): every tile over it is rebuilt, finest first, while the
    /// old one stays shown until the new one is ready.
    /// </summary>
    private void OnEdited(FarColumn column)
    {
        if (!IsInsideTree())
            return;
        _editCount++;
        double x = column.X * column.Size * Grid.CellSize, z = column.Z * column.Size * Grid.CellSize;
        for (var level = 0; level < _view.Levels; level++)
        {
            var size = FarView.TileSize(level);
            var key = new FarTileKey(level, (int)Math.Floor(x / size), (int)Math.Floor(z / size));
            if (!_wanted.Contains(key))
                continue;
            _editedAt[key] = _editCount;
            if (_shown.ContainsKey(key))
                _rebuild.Add((key, false));
            if (level <= FarView.TreeLevels && (_shown.GetValueOrDefault(key)?.HasTrees ?? false))
                _rebuild.Add((key, true));
        }
        lock (_lock)
        {
            var jobs = RebuildJobs();
            _queue.RemoveAll(j => jobs.Any(r => r.Key == j.Key && r.Trees == j.Trees));
            _queue.InsertRange(0, jobs);
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>Jobs for the tiles shown out of date, finest first (under <see cref="_lock"/> or before taking it).</summary>
    private List<Job> RebuildJobs() =>
        _rebuild.OrderBy(r => r.Key.Level).ThenBy(r => r.Trees)
            .Select(r => new Job(r.Key, r.Trees, _editedAt.GetValueOrDefault(r.Key)))
            .Where(j => !_building.Contains(j))
            .ToList();

    /// <summary>Build order: by level, then by distance within it (in tiles).</summary>
    private static double Order(FarTileKey key, Vector3 at)
    {
        var (x, z) = FarView.Corner(key);
        var half = FarView.TileSize(key.Level) / 2.0;
        var d = Math.Max(Math.Abs(x + half - at.X), Math.Abs(z + half - at.Z)) / FarView.TileSize(key.Level);
        return key.Level * 1000 + d;
    }

    /// <summary>Takes away tiles that left the view once everything that covers their ground is drawn.</summary>
    private void Retire()
    {
        if (_retiring.Count == 0)
            return;
        var waiting = _wanted.Where(k => !_shown.ContainsKey(k)).Select(Area).ToList();
        for (var i = _retiring.Count - 1; i >= 0; i--)
        {
            var key = _retiring[i];
            if (_wanted.Contains(key))
            {
                _retiring.RemoveAt(i); // wanted again
                continue;
            }
            var area = Area(key);
            if (waiting.Any(w => w.Intersects(area)))
                continue;
            if (_shown.Remove(key, out var tile))
                tile.Free();
            _retiring.RemoveAt(i);
        }
    }

    private static Rect2 Area(FarTileKey key)
    {
        var (x, z) = FarView.Corner(key);
        var size = FarView.TileSize(key.Level);
        // A hair smaller, so tiles that only share an edge don't count as overlapping.
        return new Rect2(x + 0.01f, z + 0.01f, size - 0.02f, size - 0.02f);
    }

    // ---------------------------------------------------------------- building tiles (worker threads)

    private void Work()
    {
        while (true)
        {
            Job job;
            lock (_lock)
            {
                while (_queue.Count == 0 && !_stopping)
                    Monitor.Wait(_lock);
                if (_stopping)
                    return;
                job = _queue[0];
                _queue.RemoveAt(0);
                _building.Add(job);
            }
            try
            {
                _built.Enqueue(job.Trees ? new Built(job, null, null, BuildTrees(job.Key)) : Build(job.Key) with { Job = job });
            }
            catch (Exception e)
            {
                GD.PushError($"Building far terrain {job} failed: {e}");
                _built.Enqueue(new Built(job, null, null));
            }
        }
    }

    /// <summary>
    /// The arrays of one surface: positions (relative to the tile's corner), normals, and per
    /// vertex either a colour or four numbers for the shader (block, forest cover, share of pines,
    /// canopy height).
    /// </summary>
    private sealed record Surface(Vector3[] Vertices, Vector3[] Normals, Color[]? Colours, float[]? Custom, int[] Indices);

    /// <summary>A finished job: a tile's ground and water, or its trees.</summary>
    private sealed record Built(Job Job, Surface? Ground, Surface? Water, Surface? Trees = null);

    private Built Build(FarTileKey key)
    {
        const int q = FarView.Quads, n = q + 3;
        var points = FarView.Sample(_world.Generator, key, _edits);
        float s = FarView.Spacing(key.Level);

        // Ground: (q+1)² vertices, then a skirt hanging from each edge to hide cracks where a
        // finer ring meets a coarser one.
        var count = (q + 1) * (q + 1);
        var skirt = 4 * (q + 1);
        var vertices = new Vector3[count + skirt];
        var normals = new Vector3[count + skirt];
        var custom = new float[(count + skirt) * 4];
        bool anyWater = false;
        for (var j = 0; j <= q; j++)
        for (var i = 0; i <= q; i++)
        {
            int at = (i + 1) + (j + 1) * n;
            var v = i + j * (q + 1);
            var p = points[at];
            vertices[v] = new Vector3(i * s, p.Ground, j * s);
            normals[v] = new Vector3(points[at - 1].Ground - points[at + 1].Ground, 2 * s, points[at - n].Ground - points[at + n].Ground).Normalized();
            custom[v * 4] = p.Block;
            custom[v * 4 + 1] = p.Forest;
            custom[v * 4 + 2] = p.Pines;
            custom[v * 4 + 3] = p.Forest * Mathf.Lerp(8f, 13f, p.Pines) * 0.85f; // the canopy's height
            anyWater |= !float.IsNaN(p.Water);
        }
        var drop = 2 * s + 6;
        var k = count;
        for (var e = 0; e < 4; e++)
        for (var t = 0; t <= q; t++)
        {
            var (i, j) = e switch { 0 => (t, 0), 1 => (q, t), 2 => (q - t, q), _ => (0, q - t) };
            var v = i + j * (q + 1);
            vertices[k] = vertices[v] - new Vector3(0, drop, 0);
            normals[k] = normals[v];
            Array.Copy(custom, v * 4, custom, k * 4, 4);
            k++;
        }
        var indices = new List<int>(q * q * 6 + 4 * q * 12);
        for (var j = 0; j < q; j++)
        for (var i = 0; i < q; i++)
        {
            int a = i + j * (q + 1), b = a + 1, c = a + q + 1, d = c + 1;
            // Split each quad along the diagonal that follows the ground better. Clockwise from
            // above (Godot's front faces); the first corner names the triangle's block.
            if (Math.Abs(vertices[a].Y - vertices[d].Y) <= Math.Abs(vertices[b].Y - vertices[c].Y))
                indices.AddRange([a, b, d, d, c, a]);
            else
                indices.AddRange([a, b, c, d, c, b]);
        }
        for (var e = 0; e < 4; e++)
        for (var t = 0; t < q; t++)
        {
            int top0 = Edge(e, t), top1 = Edge(e, t + 1);
            int low0 = count + e * (q + 1) + t, low1 = low0 + 1;
            // Both sides: seen from outside a coarser ring, or from inside it.
            indices.AddRange([top0, low0, top1, top1, low0, low1, top0, top1, low0, top1, low1, low0]);
        }
        var ground = new Surface(vertices, normals, null, custom, [.. indices]);

        Surface? water = null;
        if (anyWater)
        {
            var wv = new Vector3[count];
            var wn = new Vector3[count];
            var wc = new Color[count];
            for (var j = 0; j <= q; j++)
            for (var i = 0; i <= q; i++)
            {
                var p = points[(i + 1) + (j + 1) * n];
                var v = i + j * (q + 1);
                // Dry points sink under the ground, so the water's edge meets the shore.
                wv[v] = new Vector3(i * s, float.IsNaN(p.Water) ? p.Ground - 2 * s : p.Water - 0.1f, j * s);
                wn[v] = Vector3.Up;
                wc[v] = new Color(1, 1, 1, Mathf.Clamp((float.IsNaN(p.Water) ? 0 : p.Water - p.Ground) / 12f, 0, 1));
            }
            var wi = new int[q * q * 6];
            var w = 0;
            for (var j = 0; j < q; j++)
            for (var i = 0; i < q; i++)
            {
                int a = i + j * (q + 1), b = a + 1, c = a + q + 1, d = c + 1;
                wi[w++] = a; wi[w++] = b; wi[w++] = d; wi[w++] = a; wi[w++] = d; wi[w++] = c;
            }
            water = new Surface(wv, wn, wc, null, wi);
        }

        return new Built(new Job(key, false), ground, water);

        static int Edge(int e, int t) => e switch
        {
            0 => t,
            1 => q + t * (q + 1),
            2 => (q - t) + q * (q + 1),
            _ => (q - t) * (q + 1),
        };
    }

    /// <summary>
    /// A tile's trees as a block LOD (<see cref="FarView.TreeBlocks"/>): the real trees, in blocks
    /// that grow with distance. Only the faces between a block and open air, as the chunks draw them.
    /// </summary>
    private Surface? BuildTrees(FarTileKey key)
    {
        var size = FarView.TreeBlock(key.Level);
        var blocks = FarView.TreeBlocks(_world.Generator, key, size, _edits);
        if (blocks.Count == 0)
            return null;
        var (x0, z0) = FarView.Corner(key);
        var vertices = new List<Vector3>();
        var normals = new List<Vector3>();
        var custom = new List<float>();
        var indices = new List<int>();
        var half = size / 2f;
        foreach (var ((bx, by, bz), id) in blocks)
        {
            var center = new Vector3((bx + 0.5f) * size - x0, (by + 0.5f) * size, (bz + 0.5f) * size - z0);
            foreach (var (normal, u, v, (dx, dy, dz)) in Faces)
            {
                if (blocks.ContainsKey((bx + dx, by + dy, bz + dz)))
                    continue; // hidden against its neighbour
                var c = center + normal * half;
                var first = vertices.Count;
                vertices.AddRange([c - (u + v) * half, c + (v - u) * half, c + (u + v) * half, c + (u - v) * half]);
                for (var i = 0; i < 4; i++)
                {
                    normals.Add(normal);
                    custom.AddRange([id, 0, 0, 0]);
                }
                indices.AddRange([first, first + 1, first + 2, first, first + 2, first + 3]);
            }
        }
        return new Surface([.. vertices], [.. normals], null, [.. custom], [.. indices]);
    }

    /// <summary>A block's six faces: outward normal, the axes to its right and up seen from outside (so corners run clockwise), and the neighbour it faces.</summary>
    private static readonly (Vector3 N, Vector3 U, Vector3 V, (int, int, int) To)[] Faces =
    [
        (Vector3.Up, Vector3.Right, Vector3.Forward, (0, 1, 0)),
        (Vector3.Down, Vector3.Right, Vector3.Back, (0, -1, 0)),
        (Vector3.Right, Vector3.Forward, Vector3.Up, (1, 0, 0)),
        (Vector3.Left, Vector3.Back, Vector3.Up, (-1, 0, 0)),
        (Vector3.Back, Vector3.Right, Vector3.Up, (0, 0, 1)),
        (Vector3.Forward, Vector3.Left, Vector3.Up, (0, 0, -1)),
    ];

    // ---------------------------------------------------------------- drawing (main thread)

    private void Apply()
    {
        var stale = false;
        while (FrameBudget.HasTime && _built.TryDequeue(out var built))
        {
            using var spend = FrameBudget.Measure();
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            using var report = new SlowReport(built, started);
            var key = built.Job.Key;
            lock (_lock)
                _building.Remove(built.Job);
            if (!_wanted.Contains(key))
                continue; // no longer in view
            if (built.Job.Edit >= _editedAt.GetValueOrDefault(key))
                _rebuild.Remove((key, built.Job.Trees)); // up to date
            else
                stale = _rebuild.Add((key, built.Job.Trees)) | stale; // built before a change: shown for now, built again
            if (built.Job.Trees)
            {
                if (_shown.TryGetValue(key, out var shown))
                    shown.SetTrees(built.Trees, _treeBlocks, GetWorld3D().Scenario);
                else
                    _earlyTrees[key] = built.Trees; // its ground comes later
                continue;
            }
            if (built.Ground is null)
                continue; // failed
            var tile = new Tile();
            if (_shown.Remove(key, out var old))
            {
                tile.TakeTrees(old); // until its own are rebuilt
                old.Free();
            }
            var scenario = GetWorld3D().Scenario;
            tile.Mesh = RenderingServer.MeshCreate();
            AddSurface(tile.Mesh, built.Ground, _ground, 0);
            if (built.Water is not null)
                AddSurface(tile.Mesh, built.Water, _water, 1);
            tile.Instance = RenderingServer.InstanceCreate2(tile.Mesh, scenario);
            tile.Corner = FarView.Corner(key);
            RenderingServer.InstanceSetTransform(tile.Instance, new Transform3D(Basis.Identity, new Vector3(tile.Corner.X, 0, tile.Corner.Z)));
            RenderingServer.InstanceGeometrySetCastShadowsSetting(tile.Instance, RenderingServer.ShadowCastingSetting.Off);
            if (_earlyTrees.Remove(key, out var trees))
                tile.SetTrees(trees, _treeBlocks, scenario);
            else if (tile.TreeInstance.IsValid)
                RenderingServer.InstanceSetTransform(tile.TreeInstance, new Transform3D(Basis.Identity, new Vector3(tile.Corner.X, 0, tile.Corner.Z)));
            _shown[key] = tile;
            _changed = true;
        }
        if (stale)
            lock (_lock)
            {
                var jobs = RebuildJobs();
                _queue.RemoveAll(j => jobs.Any(r => r.Key == j.Key && r.Trees == j.Trees));
                _queue.InsertRange(0, jobs);
                Monitor.PulseAll(_lock);
            }
        if (!_reported && _shown.Count > 0 && Pending == 0 && _built.IsEmpty)
        {
            _reported = true;
            GD.Print($"Far terrain: {_shown.Count} tiles and their trees, the whole view ready {_clock.Elapsed.TotalSeconds:F1} s after start");
        }
        if (!_groundReported && _shown.Count >= _wanted.Count && _wanted.Count > 0)
        {
            _groundReported = true;
            GD.Print($"Far terrain: the ground of all {_shown.Count} tiles ready {_clock.Elapsed.TotalSeconds:F1} s after start");
        }
    }

    private bool _groundReported;

    /// <summary>With <c>--debug-hitches</c>: logs a tile whose upload alone took over 8 ms, and how big it was.</summary>
    private readonly struct SlowReport(Built built, long started) : IDisposable
    {
        public void Dispose()
        {
            if (!FrameTimers.Enabled)
                return;
            var ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (ms > 8)
                GD.Print($"Far upload: {ms:0.0} ms for tile {built.Job.Key} ({(built.Job.Trees ? "trees" : "ground")}), " +
                    $"{(built.Job.Trees ? built.Trees?.Vertices.Length ?? 0 : built.Ground?.Vertices.Length ?? 0) + (built.Water?.Vertices.Length ?? 0)} vertices");
        }
    }

    private bool _reported;
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>Custom 0 holds four full floats: block, forest cover, share of pines, canopy height.</summary>
    private static readonly RenderingServer.ArrayFormat CustomFormat =
        (RenderingServer.ArrayFormat)((long)RenderingServer.ArrayCustomFormat.RgbaFloat << (int)RenderingServer.ArrayFormat.FormatCustom0Shift);

    private static void AddSurface(Rid mesh, Surface surface, ShaderMaterial material, int index)
    {
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = surface.Vertices;
        arrays[(int)Mesh.ArrayType.Normal] = surface.Normals;
        if (surface.Colours is not null)
            arrays[(int)Mesh.ArrayType.Color] = surface.Colours;
        if (surface.Custom is not null)
            arrays[(int)Mesh.ArrayType.Custom0] = surface.Custom;
        arrays[(int)Mesh.ArrayType.Index] = surface.Indices;
        RenderingServer.MeshAddSurfaceFromArrays(mesh, RenderingServer.PrimitiveType.Triangles, arrays,
            compressFormat: surface.Custom is not null ? CustomFormat : 0);
        RenderingServer.MeshSurfaceSetMaterial(mesh, index, material.GetRid());
    }

    private sealed class Tile
    {
        public Rid Mesh, Instance, TreeMesh, TreeInstance;
        public (int X, int Z) Corner;

        /// <summary>Whether its trees have been built (a tile may have none).</summary>
        public bool HasTrees { get; private set; }

        public void SetTrees(Surface? trees, ShaderMaterial material, Rid scenario)
        {
            FreeTrees();
            HasTrees = true;
            if (trees is null)
                return;
            TreeMesh = RenderingServer.MeshCreate();
            AddSurface(TreeMesh, trees, material, 0);
            TreeInstance = RenderingServer.InstanceCreate2(TreeMesh, scenario);
            RenderingServer.InstanceSetTransform(TreeInstance, new Transform3D(Basis.Identity, new Vector3(Corner.X, 0, Corner.Z)));
            RenderingServer.InstanceGeometrySetCastShadowsSetting(TreeInstance, RenderingServer.ShadowCastingSetting.Off);
        }

        /// <summary>Takes over another tile's trees (it no longer owns them).</summary>
        public void TakeTrees(Tile other)
        {
            (TreeMesh, TreeInstance, HasTrees) = (other.TreeMesh, other.TreeInstance, other.HasTrees);
            other.TreeMesh = other.TreeInstance = default;
        }

        private void FreeTrees()
        {
            foreach (var rid in new[] { TreeInstance, TreeMesh })
                if (rid.IsValid)
                    RenderingServer.FreeRid(rid);
            TreeMesh = TreeInstance = default;
        }

        public void Free()
        {
            foreach (var rid in new[] { Instance, TreeInstance, Mesh, TreeMesh })
                if (rid.IsValid)
                    RenderingServer.FreeRid(rid);
        }
    }

    // ---------------------------------------------------------------- where chunks are drawn

    private void OnChunkShown(ChunkPos pos) => SetDrawn(pos, true);
    private void OnChunkHidden(ChunkPos pos) => SetDrawn(pos, false);

    private void SetDrawn(ChunkPos pos, bool drawn)
    {
        var layer = pos.Y + _layerOffset;
        if (layer is < 0 or > 63)
            return;
        var bits = _drawn.GetValueOrDefault((pos.X, pos.Z));
        bits = drawn ? bits | (1UL << layer) : bits & ~(1UL << layer);
        if (bits == 0)
            _drawn.Remove((pos.X, pos.Z));
        else
            _drawn[(pos.X, pos.Z)] = bits;
        _maskDirty = true;
    }

    /// <summary>
    /// Writes which heights the drawn chunks cover, per chunk column round the viewer, for the
    /// shaders to cut the far terrain away there: R the lowest drawn layer, G one past the highest.
    /// </summary>
    private void UpdateMask(Vector3 at)
    {
        var size = _world.ChunkSize * Grid.CellSize;
        var origin = ((int)Math.Floor(at.X / size) - MaskSize / 2, (int)Math.Floor(at.Z / size) - MaskSize / 2);
        if (origin == _maskOrigin && !_maskDirty)
            return;
        _maskOrigin = origin;
        _maskDirty = false;
        for (var z = 0; z < MaskSize; z++)
        for (var x = 0; x < MaskSize; x++)
        {
            var bits = _drawn.GetValueOrDefault((origin.Item1 + x, origin.Item2 + z));
            if (bits == 0)
            {
                _mask.SetPixel(x, z, new Color(0, 0, 0));
                continue;
            }
            var low = System.Numerics.BitOperations.TrailingZeroCount(bits) - _layerOffset;
            var high = 64 - System.Numerics.BitOperations.LeadingZeroCount(bits) - _layerOffset;
            _mask.SetPixel(x, z, new Color(low, high, 0));
        }
        _maskTexture.Update(_mask);
        var o = new Vector2I(origin.Item1, origin.Item2);
        _ground.SetShaderParameter("mask_origin", o);
        _water.SetShaderParameter("mask_origin", o);
        _treeBlocks.SetShaderParameter("mask_origin", o);
    }
}
