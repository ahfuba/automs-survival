using System.Collections.Concurrent;
using Automs.Core.Meshing;
using Automs.Core.World;
using Godot;

namespace Automs.Game.World;

/// <summary>
/// Draws the liquids of the chunks the terrain shows, one mesh per chunk apart from the
/// terrain's (fluids change far more often than blocks: a flood redraws only its water). Water
/// is see-through with moving ripples; lava is opaque and glows.
/// </summary>
/// <remarks>
/// Meshing runs on the worker threads; the main thread only hands finished arrays to the
/// rendering server, within the shared <see cref="FrameBudget"/>. (Meshing here, waiting for
/// a dozen chunks a frame, cost up to 70 ms a frame while flying over the sea.)
/// </remarks>
public partial class FluidView : Node3D
{
    /// <summary>The most chunks being meshed at once; the rest wait their turn.</summary>
    private const int MaxInFlight = 6;

    private readonly VoxelWorld _world;
    private readonly ChunkStreamer _streamer;
    private readonly Dictionary<ChunkPos, (Rid Mesh, Rid Instance)> _views = [];
    private readonly HashSet<ChunkPos> _shown = [];
    private readonly HashSet<ChunkPos> _dirty = [];
    private readonly HashSet<ChunkPos> _inFlight = [];
    private readonly Dictionary<ChunkPos, int> _versions = []; // bumped by every change, so stale meshes are dropped
    private readonly ConcurrentQueue<Result> _results = new();

    private sealed record Packed(Vector3[] Vertices, Vector3[] Normals, Color[] Colors, float[] Custom, int[] Indices);

    private readonly record struct Result(ChunkPos Pos, int Version, Packed? Clear, Packed? Opaque, Exception? Error);
    private readonly ShaderMaterial _clear, _opaque;

    public FluidView(VoxelWorld world, ChunkStreamer streamer)
    {
        _world = world;
        _streamer = streamer;
        _clear = new ShaderMaterial { Shader = new Shader { Code = ShaderCode(transparent: true) } };
        _opaque = new ShaderMaterial { Shader = new Shader { Code = ShaderCode(transparent: false) } };
        streamer.ChunkShown += OnShown;
        streamer.ChunkHidden += OnHidden;
        world.FluidsChanged += OnFluids;
        world.RegionChanged += OnRegion;
    }

    public FluidView() : this(null!, null!) { }

    public override void _ExitTree()
    {
        _streamer.ChunkShown -= OnShown;
        _streamer.ChunkHidden -= OnHidden;
        _world.FluidsChanged -= OnFluids;
        _world.RegionChanged -= OnRegion;
        foreach (var pos in _views.Keys.ToList())
            Free(pos);
    }

    private void OnShown(ChunkPos pos)
    {
        _shown.Add(pos);
        _dirty.Add(pos);
        _versions[pos] = _versions.GetValueOrDefault(pos) + 1;
        // Neighbours drawn before this one was loaded left their faces on its side open.
        foreach (var (dx, dy, dz) in Neighbours)
        {
            var next = new ChunkPos(pos.X + dx, pos.Y + dy, pos.Z + dz);
            if (_views.ContainsKey(next))
            {
                _dirty.Add(next);
                _versions[next] = _versions.GetValueOrDefault(next) + 1;
            }
        }
    }

    private static readonly (int, int, int)[] Neighbours = [(1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1)];

    private void OnHidden(ChunkPos pos)
    {
        _shown.Remove(pos);
        _dirty.Remove(pos);
        _versions.Remove(pos);
        Free(pos);
    }

    private void OnFluids(IReadOnlyCollection<BlockPos> changed)
    {
        foreach (var cell in changed)
            Touch(cell, cell);
    }

    private void OnRegion(BlockPos min, BlockPos max) => Touch(min, max);

    /// <summary>Marks the chunks that draw these cells: their own, and the neighbours at a border (corners average across).</summary>
    private void Touch(BlockPos min, BlockPos max)
    {
        foreach (var pos in Cells.ChunksAround(_world, min, max))
            if (_shown.Contains(pos))
            {
                _dirty.Add(pos);
                _versions[pos] = _versions.GetValueOrDefault(pos) + 1;
            }
    }

    public override void _Process(double delta)
    {
        using var frameTimer = FrameTimers.Time("fluid view");
        while (FrameBudget.HasTime && _results.TryDequeue(out var result))
        {
            using var spend = FrameBudget.Measure();
            _inFlight.Remove(result.Pos);
            if (result.Error is not null)
            {
                GD.PushError($"Meshing the fluids of chunk {result.Pos} failed: {result.Error}");
                continue;
            }
            // Gone from view, or changed while meshing (it is dirty again and goes round once more).
            if (!_shown.Contains(result.Pos) || result.Version != _versions.GetValueOrDefault(result.Pos))
                continue;
            Apply(result.Pos, result.Clear, result.Opaque);
        }
        if (_dirty.Count == 0 || _inFlight.Count >= MaxInFlight)
            return;
        _picked.Clear();
        foreach (var pos in _dirty)
        {
            if (_inFlight.Count >= MaxInFlight)
                break;
            if (_inFlight.Contains(pos))
                continue; // waits for the one in flight (stale) to come back
            _picked.Add(pos);
            MeshInBackground(pos);
        }
        _dirty.ExceptWith(_picked);
    }

    private readonly List<ChunkPos> _picked = [];

    private void MeshInBackground(ChunkPos pos)
    {
        _inFlight.Add(pos);
        var version = _versions.GetValueOrDefault(pos);
        Workers.Run(() =>
        {
            try
            {
                var (clear, opaque) = FluidMesher.Mesh(_world, pos);
                _results.Enqueue(new Result(pos, version, Pack(clear), Pack(opaque), null));
            }
            catch (Exception e)
            {
                _results.Enqueue(new Result(pos, version, null, null, e));
            }
        });
    }

    private void Apply(ChunkPos pos, Packed? clear, Packed? opaque)
    {
        Free(pos);
        if (clear is null && opaque is null)
            return;
        var mesh = RenderingServer.MeshCreate();
        var surfaces = 0;
        AddSurface(mesh, opaque, _opaque.GetRid(), ref surfaces);
        AddSurface(mesh, clear, _clear.GetRid(), ref surfaces);
        var instance = RenderingServer.InstanceCreate2(mesh, GetWorld3D().Scenario);
        RenderingServer.InstanceSetTransform(instance, new Transform3D(Basis.Identity, Cells.ChunkCorner(pos, _world.ChunkSize)));
        RenderingServer.InstanceGeometrySetCastShadowsSetting(instance, RenderingServer.ShadowCastingSetting.Off);
        _views[pos] = (mesh, instance);
    }

    /// <summary>Lays a mesh out the way the rendering server takes it (on a worker), or null if empty.</summary>
    private static Packed? Pack(FluidMeshData data)
    {
        if (data.IsEmpty)
            return null;
        var count = data.Positions.Count;
        var vertices = new Vector3[count];
        var normals = new Vector3[count];
        var colors = new Color[count];
        var custom = new float[count * 3];
        for (var i = 0; i < count; i++)
        {
            var p = data.Positions[i];
            var n = data.Normals[i];
            var c = data.Colors[i];
            var g = data.Glow[i];
            vertices[i] = new Vector3(p.X, p.Y, p.Z);
            normals[i] = new Vector3(n.X, n.Y, n.Z);
            colors[i] = new Color(c.X, c.Y, c.Z, c.W);
            custom[i * 3] = g.X;
            custom[i * 3 + 1] = g.Y;
            custom[i * 3 + 2] = g.Z;
        }
        return new Packed(vertices, normals, colors, custom, data.Indices.ToArray());
    }

    private static void AddSurface(Rid mesh, Packed? data, Rid material, ref int surfaces)
    {
        if (data is null)
            return;
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = data.Vertices;
        arrays[(int)Mesh.ArrayType.Normal] = data.Normals;
        arrays[(int)Mesh.ArrayType.Color] = data.Colors;
        arrays[(int)Mesh.ArrayType.Custom0] = data.Custom;
        arrays[(int)Mesh.ArrayType.Index] = data.Indices;
        var format = (RenderingServer.ArrayFormat)((long)Mesh.ArrayCustomFormat.RgbFloat << (int)Mesh.ArrayFormat.FormatCustom0Shift);
        RenderingServer.MeshAddSurfaceFromArrays(mesh, RenderingServer.PrimitiveType.Triangles, arrays, compressFormat: format);
        RenderingServer.MeshSurfaceSetMaterial(mesh, surfaces++, material);
    }

    private void Free(ChunkPos pos)
    {
        if (!_views.Remove(pos, out var view))
            return;
        RenderingServer.FreeRid(view.Instance);
        RenderingServer.FreeRid(view.Mesh);
    }

    /// <summary>
    /// The fluid shader: colour from the vertex (sRGB), ripples of value noise drifting the way
    /// the surface runs. See-through fluids blend and shine; glowing ones are lit from within.
    /// </summary>
    private static string ShaderCode(bool transparent) => $$"""
        shader_type spatial;
        render_mode {{(transparent ? "blend_mix, depth_draw_never," : "")}} cull_disabled, specular_schlick_ggx;

        uniform sampler2D depth_tex : hint_depth_texture, filter_nearest;
        uniform sampler2D screen_tex : hint_screen_texture, filter_linear;
        #include "res://src/Game/World/FarFade.gdshaderinc"
        varying vec3 world_pos;
        varying vec3 world_normal;
        varying vec3 extra;

        void vertex() {
            world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
            world_normal = (MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz;
            extra = CUSTOM0.xyz;
        }

        float hash(vec2 p) { return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453); }
        float noise(vec2 p) {
            vec2 i = floor(p), f = fract(p);
            vec2 u = f * f * (3.0 - 2.0 * f);
            return mix(mix(hash(i), hash(i + vec2(1, 0)), u.x), mix(hash(i + vec2(0, 1)), hash(i + vec2(1, 1)), u.x), u.y);
        }

        void fragment() {
            // Dissolves into the long view's water over the hand-over band (see FarFade).
            if (far_dither(FRAGCOORD.xy) < far_blend(world_pos))
                discard;
            vec3 base = pow(COLOR.rgb, vec3(2.2));
            vec2 flow = extra.yz;
            vec2 uv = world_pos.xz + vec2(world_pos.y * 0.37, 0.0);
            float t = TIME;
            float n = 0.55 * noise(uv * 1.1 - flow * t * 1.6 + vec2(t * 0.11, t * 0.07))
                    + 0.45 * noise(uv * 2.7 + vec2(-t * 0.23, t * 0.19) - flow * t * 2.0);
            if (extra.x > 0.5) {
                float crust = smoothstep(0.55, 0.8, noise(uv * 0.8 + vec2(t * 0.03, -t * 0.02) - flow * t * 0.3));
                ALBEDO = base * 0.25;
                EMISSION = mix(base * (1.3 + 1.1 * n), base * 0.12, crust * 0.8);
                ROUGHNESS = 0.9;
            } else {
                // What's behind, seen through the water: reds fade first, then everything into
                // the water's own colour. From below the surface (looking up out of it) only a
                // little water is in the way.
                float tilt = (n - 0.5) * 0.3;
                vec2 bent = clamp(SCREEN_UV + vec2(tilt, tilt * 0.6) * 0.02, vec2(0.002), vec2(0.998));
                float depth = texture(depth_tex, bent).r;
                vec4 behind = INV_PROJECTION_MATRIX * vec4(bent * 2.0 - 1.0, depth, 1.0);
                float thickness = max(0.0, -behind.z / behind.w + VERTEX.z);
                bool below = dot(world_normal, CAMERA_POSITION_WORLD - world_pos) < 0.0;
                thickness = below ? 0.6 : min(thickness, 200.0);
                vec3 through = exp(-vec3(0.45, 0.16, 0.08) * thickness);
                float fog = max(1.0 - exp(-thickness * (0.08 + 0.25 * COLOR.a)), 0.22);
                vec3 seen = texture(screen_tex, bent).rgb * through;
                ALBEDO = base * fog * (0.9 + 0.2 * n);
                EMISSION = seen * (1.0 - fog);
                ROUGHNESS = 0.1;
                SPECULAR = 0.4;
                NORMAL = normalize(NORMAL + VIEW_MATRIX[0].xyz * tilt + VIEW_MATRIX[2].xyz * tilt * 0.5);
                {{(transparent ? "ALPHA = 1.0;" : "")}}
            }
        }
        """;
}
