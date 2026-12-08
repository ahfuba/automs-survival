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
    private const int MaskSize = 32; // chunk columns round the viewer that the cut-away covers

    private readonly VoxelWorld _world;
    private readonly ChunkStreamer _streamer;
    private readonly FarView _view;
    private readonly ShaderMaterial _ground, _water;
    private readonly Color[] _colours;
    private readonly Color _oak, _pine;
    private readonly ushort _grass;

    private readonly Dictionary<FarTileKey, Tile> _shown = [];
    private readonly HashSet<FarTileKey> _wanted = [];
    private readonly List<FarTileKey> _retiring = [];
    private readonly ConcurrentQueue<Built> _built = new();
    private readonly object _lock = new();
    private List<FarTileKey> _queue = [];       // under _lock: tiles still to build, in order
    private readonly HashSet<FarTileKey> _building = []; // under _lock
    private (int, int)? _center;
    private bool _changed;

    // Which chunks are drawn: a bit per chunk layer, per chunk column.
    private readonly Dictionary<(int, int), ulong> _drawn = [];
    private readonly int _layerOffset;
    private readonly Image _mask;
    private readonly ImageTexture _maskTexture;
    private (int, int) _maskOrigin = (int.MinValue, 0);
    private bool _maskDirty = true;

    public FarTerrain(VoxelWorld world, ChunkStreamer streamer)
    {
        _world = world;
        _streamer = streamer;
        var settings = world.Topology.Settings;
        _view = new FarView(settings);
        _layerOffset = -settings.MinY / settings.ChunkSize;

        var atlas = BlockTextureAtlas.For(world.Content);
        _colours = new Color[world.Content.Blocks.Count];
        for (var id = 0; id < _colours.Length; id++)
            _colours[id] = atlas.Average((ushort)id, 0);
        _oak = atlas.Average(world.Content.BlockId(BaseBlocks.OakLeavesId), 0);
        _pine = atlas.Average(world.Content.BlockId(BaseBlocks.PineLeavesId), 0);
        _grass = world.Content.BlockId(BaseBlocks.GrassId);

        _mask = Image.CreateEmpty(MaskSize, MaskSize, false, Image.Format.Rgf);
        _maskTexture = ImageTexture.CreateFromImage(_mask);
        double minX = settings.MinX * Grid.CellSize, minZ = settings.MinZ * Grid.CellSize;
        var bounds = new Vector4((float)minX, (float)minZ,
            (float)(minX + settings.WidthBlocks * Grid.CellSize), (float)(minZ + settings.DepthBlocks * Grid.CellSize));
        if (settings.WrapEastWest)
            bounds = new Vector4(-1e9f, bounds.Y, 1e9f, bounds.W);
        _ground = Material("res://src/Game/World/FarTerrain.gdshader", bounds, settings.ChunkSize);
        _water = Material("res://src/Game/World/FarWater.gdshader", bounds, settings.ChunkSize);

        streamer.ChunkShown += OnChunkShown;
        streamer.ChunkHidden += OnChunkHidden;
        var threads = Math.Clamp(System.Environment.ProcessorCount / 4, 1, 2);
        for (var i = 0; i < threads; i++)
            new Thread(Work) { IsBackground = true, Priority = ThreadPriority.Lowest, Name = $"Far terrain {i}" }.Start();
    }

    public FarTerrain() : this(null!, null!) { }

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
        lock (_lock)
        {
            _queue = [];
            _stopping = true;
            Monitor.PulseAll(_lock);
        }
        foreach (var tile in _shown.Values)
            tile.Free();
        _shown.Clear();
    }

    private bool _stopping;

    public override void _Process(double delta)
    {
        var camera = GetViewport().GetCamera3D();
        Vector3? eye = camera?.GlobalPosition ?? _streamer.Target?.GlobalPosition;
        if (eye is not { } at)
            return;
        var size0 = FarView.TileSize(0);
        var center = ((int)Math.Floor(at.X / size0), (int)Math.Floor(at.Z / size0));
        if (center != _center)
        {
            _center = center;
            Replan(at);
        }
        Apply();
        if (_changed)
        {
            _changed = false;
            Retire();
        }
        UpdateMask(at);
    }

    // ---------------------------------------------------------------- which tiles

    /// <summary>Works out the tiles for a new viewpoint and queues those not yet drawn, finest and nearest first.</summary>
    private void Replan(Vector3 at)
    {
        var tiles = _view.Tiles(at.X, at.Z);
        _wanted.Clear();
        _wanted.UnionWith(tiles);
        var missing = tiles.Where(t => !_shown.ContainsKey(t)).ToList();
        missing.Sort((a, b) => Order(a, at).CompareTo(Order(b, at)));
        lock (_lock)
        {
            missing.RemoveAll(_building.Contains);
            _queue = missing;
            Monitor.PulseAll(_lock);
        }
        foreach (var key in _shown.Keys)
            if (!_wanted.Contains(key) && !_retiring.Contains(key))
                _retiring.Add(key);
        _changed = true;
    }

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
            FarTileKey key;
            lock (_lock)
            {
                while (_queue.Count == 0 && !_stopping)
                    Monitor.Wait(_lock);
                if (_stopping)
                    return;
                key = _queue[0];
                _queue.RemoveAt(0);
                _building.Add(key);
            }
            try
            {
                _built.Enqueue(Build(key));
            }
            catch (Exception e)
            {
                GD.PushError($"Building far terrain {key} failed: {e}");
                _built.Enqueue(new Built(key, null, null));
            }
        }
    }

    /// <summary>The arrays of one surface: positions (relative to the tile's corner), normals, colours, triangles.</summary>
    private sealed record Surface(Vector3[] Vertices, Vector3[] Normals, Color[] Colours, int[] Indices);

    private sealed record Built(FarTileKey Key, Surface? Ground, Surface? Water);

    private Built Build(FarTileKey key)
    {
        const int q = FarView.Quads, n = q + 3;
        var points = FarView.Sample(_world.Generator, key);
        float s = FarView.Spacing(key.Level);

        // Heights, with the forest canopy standing over the ground.
        var heights = new float[n * n];
        for (var i = 0; i < heights.Length; i++)
        {
            var p = points[i];
            heights[i] = p.Ground + p.Forest * Mathf.Lerp(8f, 13f, p.Pines) * 0.85f;
        }

        // Ground: (q+1)² vertices, then a skirt hanging from each edge to hide cracks where a
        // finer ring meets a coarser one.
        var count = (q + 1) * (q + 1);
        var skirt = 4 * (q + 1);
        var vertices = new Vector3[count + skirt];
        var normals = new Vector3[count + skirt];
        var colours = new Color[count + skirt];
        bool anyWater = false;
        for (var j = 0; j <= q; j++)
        for (var i = 0; i <= q; i++)
        {
            int at = (i + 1) + (j + 1) * n;
            var v = i + j * (q + 1);
            vertices[v] = new Vector3(i * s, heights[at], j * s);
            normals[v] = new Vector3(heights[at - 1] - heights[at + 1], 2 * s, heights[at - n] - heights[at + n]).Normalized();
            colours[v] = Colour(points[at]);
            anyWater |= !float.IsNaN(points[at].Water);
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
            colours[k] = colours[v];
            k++;
        }
        var indices = new List<int>(q * q * 6 + 4 * q * 12);
        for (var j = 0; j < q; j++)
        for (var i = 0; i < q; i++)
        {
            int a = i + j * (q + 1), b = a + 1, c = a + q + 1, d = c + 1;
            // Split each quad along the diagonal that follows the ground better.
            if (Math.Abs(vertices[a].Y - vertices[d].Y) <= Math.Abs(vertices[b].Y - vertices[c].Y))
                indices.AddRange([a, b, d, a, d, c]); // clockwise from above: Godot's front faces
            else
                indices.AddRange([a, b, c, b, d, c]);
        }
        for (var e = 0; e < 4; e++)
        for (var t = 0; t < q; t++)
        {
            int top0 = Edge(e, t), top1 = Edge(e, t + 1);
            int low0 = count + e * (q + 1) + t, low1 = low0 + 1;
            // Both sides: seen from outside a coarser ring, or from inside it.
            indices.AddRange([top0, low0, top1, top1, low0, low1, top0, top1, low0, top1, low1, low0]);
        }
        var ground = new Surface(vertices, normals, colours, [.. indices]);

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
            water = new Surface(wv, wn, wc, wi);
        }
        return new Built(key, ground, water);

        static int Edge(int e, int t) => e switch
        {
            0 => t,
            1 => q + t * (q + 1),
            2 => (q - t) + q * (q + 1),
            _ => (q - t) * (q + 1),
        };
    }

    /// <summary>How a point looks from afar: its top block's colour, under any forest's canopy.</summary>
    private Color Colour(DistantPoint p)
    {
        var colour = _colours[p.Block];
        if (p.Forest > 0)
        {
            // Crowns in their own shade: darker than the leaves in full sun.
            var canopy = _oak.Lerp(_pine, p.Pines) * 0.7f;
            colour = colour.Lerp(canopy, p.Forest);
        }
        return colour;
    }

    // ---------------------------------------------------------------- drawing (main thread)

    private void Apply()
    {
        while (FrameBudget.HasTime && _built.TryDequeue(out var built))
        {
            using var spend = FrameBudget.Measure();
            lock (_lock)
                _building.Remove(built.Key);
            if (!_wanted.Contains(built.Key) || built.Ground is null)
                continue; // no longer in view (or failed)
            if (_shown.Remove(built.Key, out var old))
                old.Free();
            var tile = new Tile();
            tile.Mesh = RenderingServer.MeshCreate();
            AddSurface(tile.Mesh, built.Ground, _ground, 0);
            if (built.Water is not null)
                AddSurface(tile.Mesh, built.Water, _water, 1);
            tile.Instance = RenderingServer.InstanceCreate2(tile.Mesh, GetWorld3D().Scenario);
            var (x, z) = FarView.Corner(built.Key);
            RenderingServer.InstanceSetTransform(tile.Instance, new Transform3D(Basis.Identity, new Vector3(x, 0, z)));
            RenderingServer.InstanceGeometrySetCastShadowsSetting(tile.Instance, RenderingServer.ShadowCastingSetting.Off);
            _shown[built.Key] = tile;
            _changed = true;
        }
        if (!_reported && _shown.Count > 0 && Pending == 0 && _built.IsEmpty)
        {
            _reported = true;
            GD.Print($"Far terrain: {_shown.Count} tiles, the whole view ready {_clock.Elapsed.TotalSeconds:F1} s after start");
        }
    }

    private bool _reported;
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

    private static void AddSurface(Rid mesh, Surface surface, ShaderMaterial material, int index)
    {
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = surface.Vertices;
        arrays[(int)Mesh.ArrayType.Normal] = surface.Normals;
        arrays[(int)Mesh.ArrayType.Color] = surface.Colours;
        arrays[(int)Mesh.ArrayType.Index] = surface.Indices;
        RenderingServer.MeshAddSurfaceFromArrays(mesh, RenderingServer.PrimitiveType.Triangles, arrays);
        RenderingServer.MeshSurfaceSetMaterial(mesh, index, material.GetRid());
    }

    private sealed class Tile
    {
        public Rid Mesh, Instance;

        public void Free()
        {
            if (Instance.IsValid)
                RenderingServer.FreeRid(Instance);
            if (Mesh.IsValid)
                RenderingServer.FreeRid(Mesh);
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
    }
}
