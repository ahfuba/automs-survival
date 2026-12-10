using Automs.Core.Meshing;
using Automs.Core.World;
using Godot;

namespace Automs.Game.World;

/// <summary>
/// Draws the liquids of the chunks the terrain shows, one mesh per chunk apart from the
/// terrain's (fluids change far more often than blocks: a flood redraws only its water). Water
/// is see-through with moving ripples; lava is opaque and glows.
/// </summary>
public partial class FluidView : Node3D
{
    /// <summary>The most chunks redrawn in a frame; the rest wait for the next.</summary>
    private const int PerFrame = 12;

    private readonly VoxelWorld _world;
    private readonly ChunkStreamer _streamer;
    private readonly Dictionary<ChunkPos, (Rid Mesh, Rid Instance)> _views = [];
    private readonly HashSet<ChunkPos> _shown = [];
    private readonly HashSet<ChunkPos> _dirty = [];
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
        // Neighbours drawn before this one was loaded left their faces on its side open.
        foreach (var (dx, dy, dz) in Neighbours)
        {
            var next = new ChunkPos(pos.X + dx, pos.Y + dy, pos.Z + dz);
            if (_views.ContainsKey(next))
                _dirty.Add(next);
        }
    }

    private static readonly (int, int, int)[] Neighbours = [(1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1)];

    private void OnHidden(ChunkPos pos)
    {
        _shown.Remove(pos);
        _dirty.Remove(pos);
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
                _dirty.Add(pos);
    }

    public override void _Process(double delta)
    {
        using var frameTimer = FrameTimers.Time("fluid view");
        if (_dirty.Count == 0)
            return;
        var targets = _dirty.Take(PerFrame).ToArray();
        foreach (var pos in targets)
            _dirty.Remove(pos);
        var meshes = new (FluidMeshData Clear, FluidMeshData Opaque)[targets.Length];
        Parallel.For(0, targets.Length, i => meshes[i] = FluidMesher.Mesh(_world, targets[i]));
        for (var i = 0; i < targets.Length; i++)
            Apply(targets[i], meshes[i].Clear, meshes[i].Opaque);
    }

    private void Apply(ChunkPos pos, FluidMeshData clear, FluidMeshData opaque)
    {
        Free(pos);
        if (clear.IsEmpty && opaque.IsEmpty)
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

    private static void AddSurface(Rid mesh, FluidMeshData data, Rid material, ref int surfaces)
    {
        if (data.IsEmpty)
            return;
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
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = vertices;
        arrays[(int)Mesh.ArrayType.Normal] = normals;
        arrays[(int)Mesh.ArrayType.Color] = colors;
        arrays[(int)Mesh.ArrayType.Custom0] = custom;
        arrays[(int)Mesh.ArrayType.Index] = data.Indices.ToArray();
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
