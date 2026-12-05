using Automs.Core.Content;

namespace Automs.Core.World.Generation;

/// <summary>
/// Places trees on grass. Deterministic and independent of chunk order: each 6 × 6 m patch
/// may hold one tree at a hashed spot, so any chunk (or a single cell query) can work out
/// which trees reach into it, including trees rooted in neighboring chunks.
/// </summary>
/// <remarks>
/// <para>Trees are grown from saved designs (<see cref="TreeDesign"/>, in cells, or older ones in
/// 1 m blocks of 4 × 4 × 4 cells), rooted at any cell. With no designs, simple built-in shapes
/// in 1 m blocks stand in.</para>
/// Oaks grow in the lowlands; pines take over higher up; above the tree line there are none.
/// Trees compete for room: one only grows if no stronger tree nearby would tangle its branches
/// with it (see <see cref="TreeIn"/>), so felling one never leaves it hanging in a neighbour.
/// Forest density follows a slow noise, so there are woods, groves and open meadows.
/// </remarks>
public sealed class TreeGenerator
{
    /// <summary>The farthest a tree reaches sideways from its root cell, in cells (the built-in shapes, or bigger saved designs).</summary>
    public int MaxRadius { get; }

    /// <summary>The farthest a tree reaches above the ground it stands on, in cells.</summary>
    public int MaxHeight { get; }

    private const int B = Grid.BlockCells; // cells per tree block

    /// <summary>
    /// Saved designs by where they grow, as cells, each in its eight turns and mirrorings. Empty:
    /// the built-in shapes.
    /// </summary>
    private readonly Variant[][] _oakDesigns, _pineDesigns;
    private readonly GameContent _content;

    private const int Spacing = 6 * Grid.CellsPerMeter;    // one tree at most per patch this wide
    private const int PineLine = 40 * Grid.CellsPerMeter;  // above sea level: pines start mixing in
    private const int TreeLine = 110 * Grid.CellsPerMeter; // above sea level: no trees
    private const int MaxSlope = 2 * Grid.CellsPerMeter;   // over a metre to each side

    private readonly WorldSettings _settings;
    private readonly TerrainGenerator _terrain;
    private readonly ulong _seed;
    private readonly PerlinNoise _forest;
    private readonly ushort _oakLog, _oakLeaves, _pineLog, _pineLeaves;

    public TreeGenerator(WorldSettings settings, GameContent content, TerrainGenerator terrain)
    {
        _settings = settings;
        _terrain = terrain;
        _seed = Hashing.Derive(settings.Seed, 0x7EE5);
        _forest = new PerlinNoise(Hashing.Derive(settings.Seed, 5));
        _oakLog = content.BlockId(BaseBlocks.OakLogId);
        _oakLeaves = content.BlockId(BaseBlocks.OakLeavesId);
        _pineLog = content.BlockId(BaseBlocks.PineLogId);
        _pineLeaves = content.BlockId(BaseBlocks.PineLeavesId);

        _content = content;
        _oakDesigns = content.TreeDesigns.Where(d => d.Grows != TreeDesign.Pine).Select(Resolve).Where(d => d.Length > 0).ToArray();
        _pineDesigns = content.TreeDesigns.Where(d => d.Grows == TreeDesign.Pine).Select(Resolve).Where(d => d.Length > 0).ToArray();
        int radius = 3 * B, height = 14 * B; // the built-in shapes
        foreach (var variant in _oakDesigns.Concat(_pineDesigns).Select(d => d[0]))
        {
            radius = Math.Max(radius, variant.Radius + 1);
            height = Math.Max(height, variant.Height);
        }
        MaxRadius = radius;
        MaxHeight = height;
        _maxSpread = _oakDesigns.Concat(_pineDesigns).Select(d => d[0].Spread).DefaultIfEmpty(0).Max();
    }

    /// <summary>The farthest any design's wood reaches sideways, in cells.</summary>
    private readonly float _maxSpread;

    /// <summary>Trees by patch, once worked out (each takes looking at its neighbours).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(int, int), Tree?> _trees = new();

    /// <summary>
    /// One way a design can stand: its cells turned and mirrored, sorted by height, with where each
    /// layer starts (<see cref="Layers"/>[y] to [y + 1]), so a query only looks at the layers it covers.
    /// </summary>
    /// <see cref="Spread"/>: how far its wood reaches sideways from the trunk, in cells.
    private sealed record Variant((int X, int Y, int Z, ushort Id, byte Rotation)[] Cells, int[] Layers, int Radius, int Height, float Spread);

    /// <summary>A design as cells in all eight turns (index turns + 4 × mirrored), or none if it has no cells.</summary>
    private Variant[] Resolve(TreeDesign design)
    {
        // Each position is Scale × Scale × Scale cells. Turns go about the middle of the base
        // (the middle of cell (0, 0, 0), or of block (0, 0, 0)), so the trunk stays put.
        var scale = design.Scale;
        var pivot = scale - 1; // x turns to pivot - z
        var cells = new List<(int X, int Y, int Z, ushort Id, byte Rotation)>();
        foreach (var block in design.Blocks)
        {
            if (block.Y < 0 || !_content.Blocks.TryGet(block.Block, out var entry))
                continue; // never below the trunk base
            for (var dy = 0; dy < scale; dy++)
            for (var dz = 0; dz < scale; dz++)
            for (var dx = 0; dx < scale; dx++)
                cells.Add((block.X * scale + dx, block.Y * scale + dy, block.Z * scale + dz, (ushort)entry.RuntimeId, block.Rotation));
        }
        if (cells.Count == 0)
            return [];
        var variants = new Variant[8];
        for (var v = 0; v < 8; v++)
        {
            var (turns, mirror) = (v % 4, v >= 4);
            var turned = cells.Select(c =>
            {
                var (x, z) = (mirror ? pivot - c.X : c.X, c.Z);
                for (var t = 0; t < turns; t++)
                    (x, z) = (pivot - z, x);
                return (x, c.Y, z, c.Id, BlockRotations.Turned(_content.RotationTable[c.Id], c.Rotation, turns, mirror));
            }).OrderBy(c => c.Y).ThenBy(c => c.z).ThenBy(c => c.x).ToArray();
            var height = turned[^1].Y + 1;
            var layers = new int[height + 1];
            var i = 0;
            for (var y = 0; y <= height; y++)
            {
                while (i < turned.Length && turned[i].Y < y)
                    i++;
                layers[y] = i;
            }
            var radius = turned.Max(c => Math.Max(Math.Abs(c.x), Math.Abs(c.z)));
            var logs = turned.Where(c => IsLog(c.Item4)).ToList();
            var spread = logs.Count == 0 ? 0 : logs.Max(c => MathF.Sqrt(c.x * c.x + c.z * c.z));
            variants[v] = new Variant(turned, layers, radius, height, spread);
        }
        return variants;
    }

    private enum Species { Oak, Pine }

    private readonly record struct Tree(int X, int Ground, int Z, Species Species, ulong Hash);

    /// <summary>
    /// Calls <paramref name="place"/> for every tree cell in the given cell box (inclusive),
    /// in a fixed order. Logs win over leaves; leaves only fill air, so callers apply the rule.
    /// </summary>
    /// <remarks>The last argument is the block's rotation (<see cref="BlockRotations"/>).</remarks>
    public void ForEachBlock(int minX, int minY, int minZ, int maxX, int maxY, int maxZ, Action<int, int, int, ushort, byte> place)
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
            if (DesignOf(tree) is { } variant)
            {
                // Only the layers in the box, then only the cells in it.
                var y0 = Math.Max(minY - tree.Ground, 0);
                var y1 = Math.Min(maxY - tree.Ground, variant.Height - 1);
                if (y0 > y1)
                    continue;
                for (var i = variant.Layers[y0]; i < variant.Layers[y1 + 1]; i++)
                {
                    var (cx, cy, cz, id, rotation) = variant.Cells[i];
                    int x = tree.X + cx, z = tree.Z + cz;
                    if (x >= minX && x <= maxX && z >= minZ && z <= maxZ)
                        place(x, tree.Ground + cy, z, id, rotation);
                }
                continue;
            }
            // The built-in shapes: each block is B × B × B cells, starting at the root cell plus B times its block offset.
            Built(tree, (bx, by, bz, id) =>
            {
                int x0 = tree.X + bx * B, y0 = tree.Ground + by * B, z0 = tree.Z + bz * B;
                int x1 = Math.Min(x0 + B - 1, maxX), y1 = Math.Min(y0 + B - 1, maxY), z1 = Math.Min(z0 + B - 1, maxZ);
                for (var y = Math.Max(y0, minY); y <= y1; y++)
                for (var z = Math.Max(z0, minZ); z <= z1; z++)
                for (var x = Math.Max(x0, minX); x <= x1; x++)
                    place(x, y, z, id, 0);
            });
        }
    }

    /// <summary>The tree block at one position, or air.</summary>
    public ushort BlockAt(int x, int y, int z)
    {
        var result = GameContent.Air;
        ForEachBlock(x, y, z, x, y, z, (_, _, _, id, _) => result = Combine(result, id));
        return result;
    }

    /// <summary>Logs replace leaves; leaves only fill air.</summary>
    public ushort Combine(ushort existing, ushort incoming) =>
        existing == GameContent.Air || (IsLog(incoming) && !IsLog(existing)) ? incoming : existing;

    private bool IsLog(ushort id) => id == _oakLog || id == _pineLog;

    /// <summary>
    /// The tree in a patch, if any: a <see cref="Candidate"/> that no stronger candidate nearby
    /// (by hash) crowds out. Two trees crowd each other when their wood could meet: they stand
    /// closer than both their branch spreads together, plus a little room.
    /// </summary>
    private Tree? TreeIn(int patchX, int patchZ)
    {
        if (_trees.TryGetValue((patchX, patchZ), out var known))
            return known;
        var tree = Candidate(patchX, patchZ);
        if (tree is { } mine && _maxSpread > 0)
        {
            var mySpread = DesignOf(mine)?.Spread ?? 0;
            var reach = (int)MathF.Ceiling((mySpread + _maxSpread + 2) / Spacing);
            for (var dz = -reach; dz <= reach && tree is not null; dz++)
            for (var dx = -reach; dx <= reach && tree is not null; dx++)
            {
                if ((dx, dz) == (0, 0) || Candidate(patchX + dx, patchZ + dz) is not { } other || other.Hash < mine.Hash)
                    continue;
                var room = mySpread + (DesignOf(other)?.Spread ?? 0) + 2;
                float x = other.X - mine.X, z = other.Z - mine.Z;
                if (x * x + z * z < room * room)
                    tree = null; // crowded out by a stronger neighbour
            }
        }
        if (_trees.Count > 200_000)
            _trees.Clear(); // only a cache
        _trees[(patchX, patchZ)] = tree;
        return tree;
    }

    /// <summary>Whether a patch would hold a tree, before neighbours compete (see <see cref="TreeIn"/>).</summary>
    private Tree? Candidate(int patchX, int patchZ)
    {
        var hash = Hash(patchX, patchZ);
        var x = patchX * Spacing + (int)(hash % Spacing);
        var z = patchZ * Spacing + (int)((hash >> 8) % Spacing);

        // Forests, groves and meadows: density from a slow noise (shaped in metres).
        var density = Math.Clamp(0.12 + _forest.Fbm2(x * Grid.CellSize * 0.006, z * Grid.CellSize * 0.006, 3) * 0.9, 0, 0.8);
        if (Unit(hash >> 16) >= density)
            return null;

        // The trunk stands on the lowest corner of its footprint, so it never floats.
        var ground = int.MaxValue;
        for (var i = 0; i < 4; i++)
            ground = Math.Min(ground, _terrain.SurfaceHeight(x + (i & 1) * (B - 1), z + (i >> 1) * (B - 1)));
        var aboveSea = ground - _settings.SeaLevel;
        if (aboveSea <= Grid.CellsPerMeter || aboveSea > TreeLine)
            return null; // beach sand or bare mountain
        for (var i = 0; i < 4; i++)
        {
            var (dx, dz) = i switch { 0 => (B * 2, 0), 1 => (-B, 0), 2 => (0, B * 2), _ => (0, -B) };
            if (Math.Abs(_terrain.SurfaceHeight(x + dx, z + dz) - ground) > MaxSlope)
                return null; // too steep
        }

        var pineChance = Math.Clamp((aboveSea - PineLine) / (30.0 * Grid.CellsPerMeter), 0, 1);
        var species = Unit(hash >> 24) < pineChance ? Species.Pine : Species.Oak;
        return new Tree(x, ground + 1, z, species, hash);
    }

    /// <summary>The saved design a tree grows as, picked, turned (a quarter turn at a time) and mirrored by its hash; null if its kind has none.</summary>
    private Variant? DesignOf(Tree tree)
    {
        var designs = tree.Species == Species.Pine ? _pineDesigns : _oakDesigns;
        if (designs.Length == 0)
            return null;
        var random = tree.Hash;
        var design = designs[(int)(Hashing.SplitMix64(ref random) % (ulong)designs.Length)];
        var turns = (int)(Hashing.SplitMix64(ref random) % 4);
        var mirror = Hashing.SplitMix64(ref random) % 2 == 1;
        return design[turns + (mirror ? 4 : 0)];
    }

    /// <summary>The built-in shapes (in 1 m blocks from the root), for kinds with no saved designs.</summary>
    private void Built(Tree tree, Action<int, int, int, ushort> place)
    {
        var random = tree.Hash;
        if (tree.Species == Species.Oak)
        {
            var trunk = 4 + (int)(Hashing.SplitMix64(ref random) % 3); // 4–6
            var top = trunk;
            // A round crown: two wide layers around the trunk top, then two narrow ones.
            for (var dy = -2; dy <= 1; dy++)
            {
                var radius = dy <= 0 ? 2 : 1;
                for (var dz = -radius; dz <= radius; dz++)
                for (var dx = -radius; dx <= radius; dx++)
                {
                    var corner = Math.Abs(dx) == radius && Math.Abs(dz) == radius;
                    if (corner && (radius == 1 || Unit(Hashing.SplitMix64(ref random)) < 0.6))
                        continue;
                    place(dx, top + dy, dz, _oakLeaves);
                }
            }
            for (var y = 0; y < top; y++)
                place(0, y, 0, _oakLog);
        }
        else
        {
            var trunk = 7 + (int)(Hashing.SplitMix64(ref random) % 4); // 7–10
            var top = trunk;
            // A cone: wide skirts low down, narrowing to a point above the trunk.
            var layers = trunk - 2;
            for (var i = 0; i < layers; i++)
            {
                var y = top - layers + 1 + i;
                var fromTop = layers - 1 - i;
                var radius = fromTop >= 4 ? 2 : fromTop >= 1 ? 1 : 0;
                if (radius == 2 && (fromTop % 2 == 1))
                    radius = 1; // alternate wide and narrow tiers
                for (var dz = -radius; dz <= radius; dz++)
                for (var dx = -radius; dx <= radius; dx++)
                {
                    if (radius == 2 && Math.Abs(dx) == 2 && Math.Abs(dz) == 2)
                        continue;
                    place(dx, y, dz, _pineLeaves);
                }
            }
            place(0, top + 1, 0, _pineLeaves);
            for (var y = 0; y <= top; y++)
                place(0, y, 0, _pineLog);
        }
    }

    private ulong Hash(int cellX, int cellZ)
    {
        var state = _seed ^ ((ulong)(uint)cellX * 0x9E3779B97F4A7C15UL) ^ ((ulong)(uint)cellZ * 0xC2B2AE3D27D4EB4FUL);
        return Hashing.SplitMix64(ref state);
    }

    private static double Unit(ulong bits) => (bits & 0xFFFFFF) / (double)0x1000000;

    private static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);
}
