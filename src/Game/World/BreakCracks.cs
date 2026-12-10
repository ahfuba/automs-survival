using Automs.Core.World;
using Godot;

namespace Automs.Game.World;

/// <summary>
/// The cracks that spread over what someone is breaking (a 1 m box):
/// yours and other players'. Drawn on a box a hair over the one being broken, one crack texture
/// across each face.
/// </summary>
/// <remarks>
/// The stages are <c>assets/textures/util/breaking_1.png</c>, <c>breaking_2.png</c>, … (as many as
/// exist); if there are none, generated random cracks stand in. Only where a stage is (mostly)
/// opaque counts: it is a 1-bit mask. The cracks take no colour from it; each pixel contrasts with
/// what is under it on screen, dark on a light block and light on a dark one, so they show on
/// anything (and on the compatibility renderer, which draws no decals).
/// </remarks>
public partial class BreakCracks : Node3D
{
    private const string Folder = "res://assets/textures/util/";
    private const int GeneratedStages = 10;
    private const int TextureSize = 16;
    // The crack box is a hair bigger than the box being broken, to sit just over its faces.
    private const float Margin = 0.02f;

    private const string ShaderCode = """
        shader_type spatial;
        render_mode unshaded, cull_back, depth_draw_never, shadows_disabled, fog_disabled;

        uniform sampler2D mask : filter_nearest, repeat_disable;
        uniform sampler2D under : hint_screen_texture, filter_nearest;
        uniform vec3 box_size = vec3(1.0);

        varying vec3 at;      // 0-1 across the box
        varying vec3 facing;  // the face's normal, in the box's frame

        void vertex() {
            at = VERTEX / box_size + 0.5;
            facing = NORMAL;
        }

        void fragment() {
            // One crack texture across each face.
            vec3 n = abs(facing);
            vec2 uv = n.y > 0.5 ? at.xz : (n.x > 0.5 ? vec2(at.z, 1.0 - at.y) : vec2(at.x, 1.0 - at.y));
            if (texture(mask, uv).a < 0.5)
                discard;
            // What is under it on screen, turned the other way: a light block gets dark cracks,
            // a dark one light cracks.
            vec3 colour = texture(under, SCREEN_UV).rgb;
            float light = dot(colour, vec3(0.2126, 0.7152, 0.0722));
            ALBEDO = light > 0.12 ? colour * 0.25 : mix(colour, vec3(0.8), 0.6);
            ALPHA = 1.0;
        }
        """;

    private static ImageTexture[]? _textures;
    private static Shader? _shader;

    private readonly VoxelWorld _world;
    private readonly Dictionary<long, Entry> _entries = [];

    public BreakCracks(VoxelWorld world)
    {
        _world = world;
        _world.RegionChanged += OnRegionChanged;
    }

    public BreakCracks() : this(null!) { }

    public override void _ExitTree() => _world.RegionChanged -= OnRegionChanged;

    /// <summary>Shows cracks over a box of cells at a given progress (0–1). The key identifies who is breaking.</summary>
    public void Show(long key, BlockPos min, BlockPos max, float progress) =>
        Place(key, (min, max), this, Cells.Center(min, max), Cells.Extent(min, max)).Progress = progress;

    /// <summary>
    /// Shows cracks on something that moves (a block body): attached to <paramref name="parent"/>,
    /// over the box of its cells from <paramref name="min"/> to <paramref name="max"/> (inclusive, in its cells).
    /// </summary>
    public void ShowOn(long key, Node3D parent, Vector3I min, Vector3I max, float progress)
    {
        var size = (Vector3)(max - min + Vector3I.One) * Cells.Size;
        Place(key, (parent, min, max), parent, (Vector3)min * Cells.Size + size / 2, size).Progress = progress;
    }

    /// <summary>Shows cracks that grow by themselves over <paramref name="seconds"/> (another player's breaking).</summary>
    public void ShowTimed(long key, BlockPos min, BlockPos max, double seconds)
    {
        var entry = Place(key, (min, max), this, Cells.Center(min, max), Cells.Extent(min, max));
        entry.Progress = 0;
        entry.Duration = Math.Max(0.05, seconds);
    }

    public void Hide(long key)
    {
        if (_entries.Remove(key, out var entry) && IsInstanceValid(entry.Root))
            entry.Root.QueueFree();
    }

    public override void _Process(double delta)
    {
        using var frameTimer = FrameTimers.Time("cracks");
        foreach (var entry in _entries.Values)
        {
            if (!IsInstanceValid(entry.Root))
                continue; // it was on a block body that is gone
            if (entry.Duration > 0)
                entry.Progress = (float)Math.Min(0.99, entry.Progress + delta / entry.Duration);
            var stages = Textures().Length;
            var stage = Math.Clamp((int)(entry.Progress * stages), 0, stages - 1);
            if (stage == entry.Stage)
                continue;
            entry.Stage = stage;
            entry.Material.SetShaderParameter("mask", Textures()[stage]);
        }
    }

    private Entry Place(long key, object target, Node3D parent, Vector3 center, Vector3 size)
    {
        if (_entries.TryGetValue(key, out var entry) && entry.Target.Equals(target) && IsInstanceValid(entry.Root))
            return entry;
        Hide(key);
        var root = new Node3D { Position = center };
        var material = new ShaderMaterial { Shader = _shader ??= new Shader { Code = ShaderCode } };
        material.SetShaderParameter("box_size", size + Vector3.One * Margin);
        material.SetShaderParameter("mask", Textures()[0]);
        root.AddChild(new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = size + Vector3.One * Margin },
            MaterialOverride = material,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        });
        parent.AddChild(root);
        entry = new Entry(target, root, material);
        _entries[key] = entry;
        return entry;
    }

    /// <summary>Cracks go away when what they were on changes (broken, or built over).</summary>
    private void OnRegionChanged(BlockPos min, BlockPos max)
    {
        foreach (var key in _entries.Where(e => e.Value.Target is (BlockPos a, BlockPos b) && Touches(a, b, min, max)).Select(e => e.Key).ToList())
            Hide(key);
    }

    private static bool Touches(BlockPos a, BlockPos b, BlockPos min, BlockPos max) =>
        a.X <= max.X && b.X >= min.X && a.Y <= max.Y && b.Y >= min.Y && a.Z <= max.Z && b.Z >= min.Z;

    /// <summary>The crack stages, loaded (or generated) on first use.</summary>
    private static ImageTexture[] Textures()
    {
        if (_textures is not null)
            return _textures;

        var images = new List<Image>();
        for (var n = 1; BlockTextureAtlas.Load($"{Folder}breaking_{n}.png") is { } image; n++)
            images.Add(image);
        if (images.Count == 0)
            images = Generated();
        else
            GD.Print($"Breaking stages: {images.Count} loaded from {Folder}");

        _textures = [.. images.Select(image => ImageTexture.CreateFromImage(Mask(image)))];
        return _textures;
    }

    /// <summary>The stage as a 1-bit mask: white where it is mostly opaque, clear elsewhere.</summary>
    private static Image Mask(Image image)
    {
        var copy = (Image)image.Duplicate();
        copy.Convert(Image.Format.Rgba8);
        for (var y = 0; y < copy.GetHeight(); y++)
        for (var x = 0; x < copy.GetWidth(); x++)
            copy.SetPixel(x, y, copy.GetPixel(x, y).A >= 0.5f ? Colors.White : Colors.Transparent);
        return copy;
    }

    /// <summary>Stand-in stages from one random crack pattern, revealed a bit more each stage.</summary>
    private static List<Image> Generated()
    {
        // Random walks branching out from near the middle; each pixel remembers when it appeared.
        var order = new int[TextureSize * TextureSize];
        Array.Fill(order, int.MaxValue);
        var random = new Random(1234);
        var step = 0;
        var walkers = new List<(int X, int Y)> { (7, 8), (8, 7) };
        while (step < 150 && walkers.Count > 0)
        {
            for (var i = 0; i < walkers.Count; i++)
            {
                var (x, y) = walkers[i];
                if (order[x + y * TextureSize] == int.MaxValue)
                    order[x + y * TextureSize] = step++;
                var dir = random.Next(4);
                x = Math.Clamp(x + (dir == 0 ? 1 : dir == 1 ? -1 : 0), 0, TextureSize - 1);
                y = Math.Clamp(y + (dir == 2 ? 1 : dir == 3 ? -1 : 0), 0, TextureSize - 1);
                walkers[i] = (x, y);
                if (random.NextDouble() < 0.06 && walkers.Count < 7)
                    walkers.Add((x, y));
            }
        }

        var images = new List<Image>();
        for (var stage = 0; stage < GeneratedStages; stage++)
        {
            var shown = step * (stage + 1) / GeneratedStages;
            var image = Image.CreateEmpty(TextureSize, TextureSize, false, Image.Format.Rgba8);
            for (var y = 0; y < TextureSize; y++)
            for (var x = 0; x < TextureSize; x++)
                image.SetPixel(x, y, order[x + y * TextureSize] < shown ? new Color(0.05f, 0.04f, 0.03f, 0.8f) : Colors.Transparent);
            images.Add(image);
        }
        return images;
    }

    private sealed class Entry(object target, Node3D root, ShaderMaterial material)
    {
        /// <summary>What is cracking: a box of world cells (min, max), or a (node, cell) pair.</summary>
        public object Target { get; } = target;
        public Node3D Root { get; } = root;
        public ShaderMaterial Material { get; } = material;
        public float Progress { get; set; }
        public double Duration { get; set; }
        public int Stage { get; set; } = -1;
    }
}
