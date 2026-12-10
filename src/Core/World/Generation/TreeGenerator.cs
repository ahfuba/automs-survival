using System.Collections.Concurrent;
using Automs.Core.Content;

namespace Automs.Core.World.Generation;

/// <summary>
/// Places trees on grass. Deterministic and independent of chunk order: each 5 × 5 m patch
/// may hold one tree at a hashed spot, so any chunk (or a single cell query) can work out
/// which trees reach into it, including trees rooted in neighboring chunks.
/// </summary>
/// <remarks>
/// Each tree is grown branch by branch from its hash (<see cref="TreeGrowth"/>). Oaks grow in the
/// lowlands; pines take over higher up; above the tree line there are none. Trees compete for
/// room: one only grows if no stronger tree nearby would tangle its crown with it (see
/// <see cref="TreeIn"/>), so felling one never leaves it hanging in a neighbour. Forest density
/// follows a slow noise, so there are woods, groves and open meadows.
/// </remarks>
public sealed class TreeGenerator
{
    /// <summary>The farthest a tree reaches sideways from its root cell, in cells.</summary>
    public int MaxRadius => TreeGrowth.MaxRadius;

    /// <summary>The farthest a tree reaches above the ground it stands on, in cells.</summary>
    public int MaxHeight => TreeGrowth.MaxHeight;

    private const int Spacing = 5;     // one tree at most per patch this wide
    private const int PineLine = 40;   // above sea level: pines start mixing in
    private const int MaxSlope = 2;    // over two metres to each side

    private readonly WorldSettings _settings;
    private readonly TerrainGenerator _terrain;
    private readonly GameContent _content;
    private readonly HashSet<ushort> _logs = [];
    private readonly ulong _seed;
    private readonly PerlinNoise _forest;
    private readonly bool[] _log;
    private readonly ushort _grass;

    /// <summary>Trees by patch, once worked out (each takes looking at its neighbours).</summary>
    private readonly ConcurrentDictionary<(int, int), Tree?> _trees = new();

    /// <summary>Grown trees by patch.</summary>
    private readonly ConcurrentDictionary<(int, int), Grown> _grown = new();

    public TreeGenerator(WorldSettings settings, GameContent content, TerrainGenerator terrain)
    {
        _settings = settings;
        _terrain = terrain;
        _content = content;
        foreach (var entry in content.BlockTags.Get(BaseBlocks.Logs))
            _logs.Add((ushort)entry.RuntimeId);
        _seed = Hashing.Derive(settings.Seed, 0x7EE5);
        _forest = new PerlinNoise(Hashing.Derive(settings.Seed, 5));
        _log = content.BranchTable.ToArray();
        _grass = content.BlockId(BaseBlocks.GrassId);
    }

    private readonly record struct Tree(int X, int Ground, int Z, TreeSpecies Species, ulong Hash, int PatchX, int PatchZ, bool Bare = false);

    /// <summary>
    /// A grown tree's cells sorted by height, with where each layer starts (<see cref="Layers"/>[y]
    /// to [y + 1]), so a query only looks at the layers it covers. <see cref="Spread"/>: how far it
    /// reaches sideways from the trunk, leaves included.
    /// </summary>
    private sealed record Grown(TreeCell[] Cells, int[] Layers, int Height, float Spread);

    /// <summary>
    /// Calls <paramref name="place"/> for every tree cell in the given cell box (inclusive), in a
    /// fixed order, with its block, rotation and shape. Wood wins over leaves; leaves only fill
    /// air, so callers apply the rule (see <see cref="Combine"/>).
    /// </summary>
    public void ForEachBlock(int minX, int minY, int minZ, int maxX, int maxY, int maxZ, Action<int, int, int, ushort, byte, byte> place)
    {
        var patchMinX = FloorDiv(minX - MaxRadius, Spacing);
        var patchMaxX = FloorDiv(maxX + MaxRadius, Spacing);
        var patchMinZ = FloorDiv(minZ - MaxRadius, Spacing);
        var patchMaxZ = FloorDiv(maxZ + MaxRadius, Spacing);
        for (var pz = patchMinZ; pz <= patchMaxZ; pz++)
        for (var px = patchMinX; px <= patchMaxX; px++)
        {
            if (TreeIn(px, pz) is not { } tree)
                continue;
            if (tree.Ground + MaxHeight < minY || tree.Ground > maxY ||
                tree.X + MaxRadius < minX || tree.X - MaxRadius > maxX ||
                tree.Z + MaxRadius < minZ || tree.Z - MaxRadius > maxZ)
                continue;
            var grown = GrownOf(tree);
            var y0 = Math.Max(minY - tree.Ground, 0);
            var y1 = Math.Min(maxY - tree.Ground, grown.Height - 1);
            if (y0 > y1)
                continue;
            for (var i = grown.Layers[y0]; i < grown.Layers[y1 + 1]; i++)
            {
                var cell = grown.Cells[i];
                int x = tree.X + cell.X, z = tree.Z + cell.Z;
                if (x >= minX && x <= maxX && z >= minZ && z <= maxZ)
                    place(x, tree.Ground + cell.Y, z, cell.Id, cell.Rotation, cell.Shape);
            }
        }
    }

    /// <summary>The tree block at one position, or air.</summary>
    public ushort BlockAt(int x, int y, int z)
    {
        var result = GameContent.Air;
        ForEachBlock(x, y, z, x, y, z, (_, _, _, id, _, _) => result = Combine(result, id));
        return result;
    }

    /// <summary>Wood replaces leaves; leaves only fill air.</summary>
    public ushort Combine(ushort existing, ushort incoming) =>
        existing == GameContent.Air || (_log[incoming] && !_log[existing]) ? incoming : existing;

    /// <summary>
    /// The tree in a patch, if any: a <see cref="Candidate"/> that no stronger candidate nearby
    /// (by hash) crowds out. Two trees crowd each other when their crowns could meet.
    /// </summary>
    private Tree? TreeIn(int patchX, int patchZ)
    {
        if (_trees.TryGetValue((patchX, patchZ), out var known))
            return known;
        var tree = Candidate(patchX, patchZ);
        if (tree is { } mine)
        {
            var grown = GrownOf(mine);
            var mySpread = grown.Spread;
            var reach = (int)MathF.Ceiling((mySpread + MaxRadius + 1) / Spacing);
            for (var dz = -reach; dz <= reach && tree is not null; dz++)
            for (var dx = -reach; dx <= reach && tree is not null; dx++)
            {
                if ((dx, dz) == (0, 0) || Candidate(patchX + dx, patchZ + dz) is not { } other || other.Hash < mine.Hash)
                    continue;
                float x = other.X - mine.X, z = other.Z - mine.Z;
                var room = mySpread + MaxRadius + 1;
                if (x * x + z * z >= room * room)
                    continue; // too far to matter, without growing it
                room = mySpread + GrownOf(other).Spread + 1;
                if (x * x + z * z < room * room)
                    tree = null; // crowded out by a stronger neighbour
            }
            if (tree is not null && grown.Cells.Length == 0)
                tree = mine with { Bare = true }; // no tree grows here, though the spot still crowds others
        }
        if (_trees.Count > 200_000)
            _trees.Clear(); // only a cache
        _trees[(patchX, patchZ)] = tree;
        return tree;
    }

    /// <summary>
    /// Seen from afar: how much grassy, gentle ground at a column the tree crowns cover (0–1), and
    /// the share of pines among them. From the same forest density and height limits as the trees.
    /// </summary>
    public (float Cover, float Pines) Cover(int x, int z, int aboveSea)
    {
        var biome = _terrain.BiomeAt(x, z);
        if (aboveSea <= 1 || aboveSea > biome.TreeLine * Grid.CellsPerMeter)
            return (0, 0);
        var density = Math.Clamp((0.15 + _forest.Fbm2(x * 0.006, z * 0.006, 3) * 1.0) * biome.Trees, 0, 0.9);
        // A crown spreads several metres over a 5 m patch, but neighbours crowd each other out.
        var cover = (float)Math.Min(1, density * 1.6);
        var pines = (float)Math.Clamp((aboveSea - PineLine) / 30.0 + biome.Pines, 0, 1);
        return (cover, pines);
    }

    /// <summary>
    /// Calls <paramref name="tree"/> for each tree rooted in a box of columns (cells, inclusive):
    /// where it stands (its root column and the cell it grows from) and its blocks, relative to
    /// that cell. The same trees the chunks get, for the long view.
    /// </summary>
    /// <param name="exact">
    /// True: each tree grown as the chunks grow it. False (coarse far tiles, where a branch is
    /// smaller than a block): a shape of the same species from a small library of trees grown
    /// once on level ground, picked by the tree's hash. The long view covers hundreds of
    /// thousands of trees; growing each, again and again as tiles are rebuilt, was most of what
    /// flying allocated.
    /// </param>
    public void ForEachTree(int minX, int minZ, int maxX, int maxZ, Action<int, int, int, TreeCell[]> tree, bool exact = true)
    {
        int p0x = FloorDiv(minX, Spacing), p1x = FloorDiv(maxX, Spacing);
        int p0z = FloorDiv(minZ, Spacing), p1z = FloorDiv(maxZ, Spacing);
        for (var pz = p0z; pz <= p1z; pz++)
        for (var px = p0x; px <= p1x; px++)
        {
            if (TreeIn(px, pz) is not { } found || found.Bare || found.X < minX || found.X > maxX || found.Z < minZ || found.Z > maxZ)
                continue;
            var cells = exact ? GrownOf(found).Cells : TemplateOf(found.Species, found.Hash);
            if (cells.Length > 0)
                tree(found.X, found.Ground, found.Z, cells);
        }
    }

    /// <summary>Whether a block is wood (wins over leaves where trees overlap).</summary>
    public bool IsLog(ushort block) => _log[block];

    /// <summary>Whether a block is leaves (for the long view: a build's blocks count as solid, like wood).</summary>
    public bool IsLeaves(ushort block) => _content.Block(block).Sound == BlockSound.Leaves;

    /// <summary>Whether a patch would hold a tree, before neighbours compete (see <see cref="TreeIn"/>).</summary>
    private Tree? Candidate(int patchX, int patchZ)
    {
        var hash = Hash(patchX, patchZ);
        var x = patchX * Spacing + (int)(hash % Spacing);
        var z = patchZ * Spacing + (int)((hash >> 8) % Spacing);

        // Forests, groves and meadows: density from a slow noise, thicker or thinner by biome.
        var biome = _terrain.BiomeAt(x, z);
        var density = Math.Clamp((0.15 + _forest.Fbm2(x * 0.006, z * 0.006, 3) * 1.0) * biome.Trees, 0, 0.9);
        if (Unit(hash >> 16) >= density)
            return null;

        var ground = _terrain.SurfaceHeight(x, z);
        var aboveSea = ground - _settings.SeaLevel;
        if (aboveSea <= 1 || aboveSea > biome.TreeLine * Grid.CellsPerMeter)
            return null; // beach sand or bare mountain
        for (var i = 0; i < 4; i++)
        {
            var (dx, dz) = i switch { 0 => (2, 0), 1 => (-2, 0), 2 => (0, 2), _ => (0, -2) };
            if (Math.Abs(_terrain.SurfaceHeight(x + dx, z + dz) - ground) > MaxSlope)
                return null; // too steep
        }
        if (_terrain.SurfaceBlock(x, z) != _grass)
            return null; // bare rock or sand

        var pineChance = Math.Clamp((aboveSea - PineLine) / 30.0 + biome.Pines, 0, 1);
        var species = Unit(hash >> 24) < pineChance ? TreeSpecies.Pine : TreeSpecies.Oak;
        return new Tree(x, ground + 1, z, species, hash, patchX, patchZ);
    }

    /// <summary>How many shapes of each species the far view picks from.</summary>
    private const int Templates = 48;

    private readonly TreeCell[]?[] _templates = new TreeCell[]?[Enum.GetValues<TreeSpecies>().Length * Templates];

    /// <summary>One of a species' library shapes (grown on level ground the first time it is asked for).</summary>
    private TreeCell[] TemplateOf(TreeSpecies species, ulong hash)
    {
        var index = (int)species * Templates + (int)((hash >> 40) % Templates);
        if (_templates[index] is { } known)
            return known;
        var cells = TreeGrowth.Grow(_content, species, (ulong)index * 0x9E3779B97F4A7C15UL + 12345, (_, _) => -1);
        return _templates[index] = cells;
    }

    /// <summary>A tree's cells, grown once.</summary>
    private Grown GrownOf(Tree tree)
    {
        if (_grown.TryGetValue((tree.PatchX, tree.PatchZ), out var known))
            return known;
        var root = tree.Ground - 1;
        int GroundAt(int dx, int dz) => _terrain.SurfaceHeight(tree.X + dx, tree.Z + dz) - root - 1;
        var cells = TreeGrowth.Grow(_content, tree.Species, tree.Hash, GroundAt);
        Array.Sort(cells, static (a, b) => a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.Z != b.Z ? a.Z.CompareTo(b.Z) : a.X.CompareTo(b.X));
        // On a slope a low limb can come down onto the rising ground beside the tree, and then
        // the tree would stay propped up there when its trunk is cut: no tree grows there.
        if (cells.Any(c => c.Y > 0 && _logs.Contains(c.Id) && (c.X != 0 || c.Z != 0) && GroundAt(c.X, c.Z) >= c.Y - 1))
            cells = [];
        var height = cells.Length == 0 ? 0 : cells[^1].Y + 1;
        var layers = new int[height + 1];
        var i = 0;
        for (var y = 0; y <= height; y++)
        {
            while (i < cells.Length && cells[i].Y < y)
                i++;
            layers[y] = i;
        }
        var spread = cells.Length == 0 ? 0 : cells.Max(c => MathF.Sqrt(c.X * c.X + c.Z * c.Z));
        var grown = new Grown(cells, layers, height, spread);
        if (_grown.Count > 20_000)
            _grown.Clear(); // only a cache
        _grown[(tree.PatchX, tree.PatchZ)] = grown;
        return grown;
    }

    private ulong Hash(int cellX, int cellZ)
    {
        var state = _seed ^ ((ulong)(uint)cellX * 0x9E3779B97F4A7C15UL) ^ ((ulong)(uint)cellZ * 0xC2B2AE3D27D4EB4FUL);
        return Hashing.SplitMix64(ref state);
    }

    private static double Unit(ulong bits) => (bits & 0xFFFFFF) / (double)0x1000000;

    private static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);
}
