using Automs.Core.World;
using Godot;

namespace Automs.Game.World;

/// <summary>
/// The cracks that spread over what someone is breaking (a 1 m box, or one cell with a chisel):
/// yours and other players'. Drawn with decals over the box, one crack texture across it.
/// </summary>
/// <remarks>
/// The stages are <c>assets/textures/util/breaking_1.png</c>, <c>breaking_2.png</c>, … (as many as
/// exist); if there are none, generated random cracks stand in.
/// </remarks>
public partial class BreakCracks : Node3D
{
    private const string Folder = "res://assets/textures/util/";
    private const int GeneratedStages = 10;
    private const int TextureSize = 16;
    // The decal box is a hair bigger than the box being broken, to catch its faces.
    private const float Margin = 0.02f;

    private static ImageTexture[]? _textures;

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
            foreach (var decal in entry.Decals)
                decal.TextureAlbedo = Textures()[stage];
        }
    }

    private Entry Place(long key, object target, Node3D parent, Vector3 center, Vector3 size)
    {
        if (_entries.TryGetValue(key, out var entry) && entry.Target.Equals(target) && IsInstanceValid(entry.Root))
            return entry;
        Hide(key);
        var root = new Node3D { Position = center };
        var decals = new List<Decal>();
        // One decal per face direction: each projects onto surfaces facing its way.
        foreach (var normal in new[] { Vector3.Up, Vector3.Down, Vector3.Right, Vector3.Left, Vector3.Back, Vector3.Forward })
        {
            var decal = new Decal
            {
                Size = DecalSize(size, normal),
                TextureAlbedo = Textures()[0],
                NormalFade = 0.4f,
                UpperFade = 0f,
                LowerFade = 0f,
                Basis = FaceBasis(normal),
            };
            root.AddChild(decal);
            decals.Add(decal);
        }
        parent.AddChild(root);
        entry = new Entry(target, root, decals);
        _entries[key] = entry;
        return entry;
    }

    /// <summary>The decal's size in its own frame (its Y is the face normal), a hair over the box.</summary>
    private static Vector3 DecalSize(Vector3 box, Vector3 normal)
    {
        var size = normal.Y != 0 ? box : normal.X != 0 ? new Vector3(box.Y, box.X, box.Z) : new Vector3(box.X, box.Z, box.Y);
        return size + Vector3.One * Margin;
    }

    /// <summary>A rotation whose up axis (the decal's projection side) is the given face normal.</summary>
    private static Basis FaceBasis(Vector3 normal)
    {
        if (normal == Vector3.Up)
            return Basis.Identity;
        if (normal == Vector3.Down)
            return new Basis(Vector3.Right, Mathf.Pi);
        return new Basis(new Quaternion(Vector3.Up, normal));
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

        _textures = [.. images.Select(image => ImageTexture.CreateFromImage(WithMipmaps(image)))];
        return _textures;
    }

    private static Image WithMipmaps(Image image)
    {
        var copy = (Image)image.Duplicate();
        copy.Convert(Image.Format.Rgba8);
        copy.GenerateMipmaps();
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

    private sealed class Entry(object target, Node3D root, List<Decal> decals)
    {
        /// <summary>What is cracking: a box of world cells (min, max), or a (node, cell) pair.</summary>
        public object Target { get; } = target;
        public Node3D Root { get; } = root;
        public List<Decal> Decals { get; } = decals;
        public float Progress { get; set; }
        public double Duration { get; set; }
        public int Stage { get; set; } = -1;
    }
}
