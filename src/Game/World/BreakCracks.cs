using Automs.Core.World;
using Godot;

namespace Automs.Game.World;

/// <summary>
/// The cracks that spread over a block while someone is breaking it: yours and other players'.
/// Drawn with decals, so they follow the real surface whether it is smooth or blocky.
/// </summary>
/// <remarks>
/// The crack art is generated (pixel-art random cracks in 10 stages) until real textures exist.
/// </remarks>
public partial class BreakCracks : Node3D
{
    public const int Stages = 10;
    private const int TextureSize = 16;
    private const float BoxSize = 1.2f; // a little over a block, to catch rounded surfaces

    private static ImageTexture[]? _textures;

    private readonly VoxelWorld _world;
    private readonly Dictionary<long, Entry> _entries = [];

    public BreakCracks(VoxelWorld world)
    {
        _world = world;
        _world.BlockChanged += OnBlockChanged;
    }

    public BreakCracks() : this(null!) { }

    public override void _ExitTree() => _world.BlockChanged -= OnBlockChanged;

    /// <summary>Shows cracks on a block at a given progress (0–1). The key identifies who is breaking.</summary>
    public void Show(long key, BlockPos pos, float progress) => Place(key, pos).Progress = progress;

    /// <summary>Shows cracks that grow by themselves over <paramref name="seconds"/> (another player's breaking).</summary>
    public void ShowTimed(long key, BlockPos pos, double seconds)
    {
        var entry = Place(key, pos);
        entry.Progress = 0;
        entry.Duration = Math.Max(0.05, seconds);
    }

    public void Hide(long key)
    {
        if (_entries.Remove(key, out var entry))
            entry.Root.QueueFree();
    }

    public override void _Process(double delta)
    {
        foreach (var entry in _entries.Values)
        {
            if (entry.Duration > 0)
                entry.Progress = (float)Math.Min(0.99, entry.Progress + delta / entry.Duration);
            var stage = Math.Clamp((int)(entry.Progress * Stages), 0, Stages - 1);
            if (stage == entry.Stage)
                continue;
            entry.Stage = stage;
            foreach (var decal in entry.Decals)
                decal.TextureAlbedo = Textures()[stage];
        }
    }

    private Entry Place(long key, BlockPos pos)
    {
        if (_entries.TryGetValue(key, out var entry) && entry.Pos == pos)
            return entry;
        Hide(key);
        var root = new Node3D { Position = new Vector3(pos.X + 0.5f, pos.Y + 0.5f, pos.Z + 0.5f) };
        var decals = new List<Decal>();
        // One decal per face direction: each projects onto surfaces facing its way.
        foreach (var normal in new[] { Vector3.Up, Vector3.Down, Vector3.Right, Vector3.Left, Vector3.Back, Vector3.Forward })
        {
            var decal = new Decal
            {
                Size = new Vector3(BoxSize, BoxSize, BoxSize),
                TextureAlbedo = Textures()[0],
                NormalFade = 0.4f,
                UpperFade = 0f,
                LowerFade = 0f,
                Basis = FaceBasis(normal),
            };
            root.AddChild(decal);
            decals.Add(decal);
        }
        AddChild(root);
        entry = new Entry(pos, root, decals);
        _entries[key] = entry;
        return entry;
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

    private void OnBlockChanged(BlockPos pos, ushort oldId, ushort newId)
    {
        foreach (var key in _entries.Where(e => e.Value.Pos == pos).Select(e => e.Key).ToList())
            Hide(key);
    }

    /// <summary>Ten crack stages from one random crack pattern, revealed a bit more each stage.</summary>
    private static ImageTexture[] Textures()
    {
        if (_textures is not null)
            return _textures;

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

        _textures = new ImageTexture[Stages];
        for (var stage = 0; stage < Stages; stage++)
        {
            var shown = step * (stage + 1) / Stages;
            var image = Image.CreateEmpty(TextureSize, TextureSize, false, Image.Format.Rgba8);
            for (var y = 0; y < TextureSize; y++)
            for (var x = 0; x < TextureSize; x++)
                image.SetPixel(x, y, order[x + y * TextureSize] < shown ? new Color(0.05f, 0.04f, 0.03f, 0.8f) : Colors.Transparent);
            _textures[stage] = ImageTexture.CreateFromImage(image);
        }
        return _textures;
    }

    private sealed class Entry(BlockPos pos, Node3D root, List<Decal> decals)
    {
        public BlockPos Pos { get; } = pos;
        public Node3D Root { get; } = root;
        public List<Decal> Decals { get; } = decals;
        public float Progress { get; set; }
        public double Duration { get; set; }
        public int Stage { get; set; } = -1;
    }
}
