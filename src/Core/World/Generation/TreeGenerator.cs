using Automs.Core.Content;

namespace Automs.Core.World.Generation;

/// <summary>
/// Places trees on grass. Deterministic and independent of chunk order: each 6 × 6 column cell
/// may hold one tree at a hashed spot, so any chunk (or a single block query) can work out
/// which trees reach into it, including trees rooted in neighboring chunks.
/// </summary>
/// <remarks>
/// Oaks grow in the lowlands; pines take over higher up; above the tree line there are none.
/// Forest density follows a slow noise, so there are woods, groves and open meadows.
/// </remarks>
public sealed class TreeGenerator
{
    /// <summary>The farthest a tree reaches sideways from its trunk (the built-in shapes, or bigger saved designs).</summary>
    public int MaxRadius { get; } = 2;

    /// <summary>The farthest a tree reaches above the ground it stands on.</summary>
    public int MaxHeight { get; } = 13;

    /// <summary>Saved designs by where they grow, as runtime blocks. Empty: the built-in shape.</summary>
    private readonly (int X, int Y, int Z, ushort Id, byte Rotation)[][] _oakDesigns, _pineDesigns;
    private readonly GameContent _content;

    private const int CellSize = 6;
    private const int PineLine = 40;   // above sea level: pines start mixing in
    private const int TreeLine = 110;  // above sea level: no trees
    private const int MaxSlope = 2;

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
        (int, int, int, ushort, byte)[] Resolve(TreeDesign design) => design.Blocks
            .Where(b => b.Y >= 0 && content.Blocks.TryGet(b.Block, out _)) // never below the trunk base
            .Select(b => (b.X, b.Y, b.Z, content.BlockId(b.Block), b.Rotation))
            .ToArray();
        _oakDesigns = content.TreeDesigns.Where(d => d.Grows != TreeDesign.Pine).Select(Resolve).Where(d => d.Length > 0).ToArray();
        _pineDesigns = content.TreeDesigns.Where(d => d.Grows == TreeDesign.Pine).Select(Resolve).Where(d => d.Length > 0).ToArray();
        foreach (var design in _oakDesigns.Concat(_pineDesigns))
        foreach (var (x, y, z, _, _) in design)
        {
            MaxRadius = Math.Max(MaxRadius, Math.Max(Math.Abs(x), Math.Abs(z)));
            MaxHeight = Math.Max(MaxHeight, y + 1);
        }
    }

    private enum Species { Oak, Pine }

    private readonly record struct Tree(int X, int Ground, int Z, Species Species, ulong Hash);

    /// <summary>
    /// Calls <paramref name="place"/> for every tree block in the given block box (inclusive),
    /// in a fixed order. Logs win over leaves; leaves only fill air, so callers apply the rule.
    /// </summary>
    /// <remarks>The last argument is the block's rotation (<see cref="BlockRotations"/>).</remarks>
    public void ForEachBlock(int minX, int minY, int minZ, int maxX, int maxY, int maxZ, Action<int, int, int, ushort, byte> place)
    {
        var cellMinX = FloorDiv(minX - MaxRadius, CellSize);
        var cellMaxX = FloorDiv(maxX + MaxRadius, CellSize);
        var cellMinZ = FloorDiv(minZ - MaxRadius, CellSize);
        var cellMaxZ = FloorDiv(maxZ + MaxRadius, CellSize);
        for (var cz = cellMinZ; cz <= cellMaxZ; cz++)
        for (var cx = cellMinX; cx <= cellMaxX; cx++)
        {
            if (TreeIn(cx, cz) is not { } tree)
                continue;
            if (tree.Ground + MaxHeight < minY || tree.Ground > maxY ||
                tree.X + MaxRadius < minX || tree.X - MaxRadius > maxX ||
                tree.Z + MaxRadius < minZ || tree.Z - MaxRadius > maxZ)
                continue;
            Emit(tree, (x, y, z, id, rotation) =>
            {
                if (x >= minX && x <= maxX && y >= minY && y <= maxY && z >= minZ && z <= maxZ)
                    place(x, y, z, id, rotation);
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

    private Tree? TreeIn(int cellX, int cellZ)
    {
        var hash = Hash(cellX, cellZ);
        var x = cellX * CellSize + (int)(hash % CellSize);
        var z = cellZ * CellSize + (int)((hash >> 8) % CellSize);

        // Forests, groves and meadows: density from a slow noise.
        var density = Math.Clamp(0.12 + _forest.Fbm2(x * 0.006, z * 0.006, 3) * 0.9, 0, 0.8);
        if (Unit(hash >> 16) >= density)
            return null;

        var ground = _terrain.SurfaceHeight(x, z);
        var aboveSea = ground - _settings.SeaLevel;
        if (aboveSea <= 1 || aboveSea > TreeLine)
            return null; // beach sand or bare mountain
        for (var i = 0; i < 4; i++)
        {
            var (dx, dz) = i switch { 0 => (1, 0), 1 => (-1, 0), 2 => (0, 1), _ => (0, -1) };
            if (Math.Abs(_terrain.SurfaceHeight(x + dx, z + dz) - ground) > MaxSlope)
                return null; // too steep
        }

        var pineChance = Math.Clamp((aboveSea - PineLine) / 30.0, 0, 1);
        var species = Unit(hash >> 24) < pineChance ? Species.Pine : Species.Oak;
        return new Tree(x, ground + 1, z, species, hash);
    }

    /// <summary>Lists a tree's blocks: leaves first, then the trunk.</summary>
    private void Emit(Tree tree, Action<int, int, int, ushort, byte> place)
    {
        var random = tree.Hash;
        var designs = tree.Species == Species.Pine ? _pineDesigns : _oakDesigns;
        if (designs.Length > 0)
        {
            // A saved design, picked and turned (a quarter turn at a time) and mirrored by the hash.
            var design = designs[(int)(Hashing.SplitMix64(ref random) % (ulong)designs.Length)];
            var turns = (int)(Hashing.SplitMix64(ref random) % 4);
            var mirror = Hashing.SplitMix64(ref random) % 2 == 1;
            foreach (var (bx, by, bz, id, rotation) in design)
            {
                var (x, z) = (mirror ? -bx : bx, bz);
                for (var t = 0; t < turns; t++)
                    (x, z) = (-z, x);
                place(tree.X + x, tree.Ground + by, tree.Z + z, id, BlockRotations.Turned(_content.RotationTable[id], rotation, turns, mirror));
            }
            return;
        }
        Built(tree, (x, y, z, id) => place(x, y, z, id, 0));
    }

    /// <summary>The built-in shapes, for kinds with no saved designs.</summary>
    private void Built(Tree tree, Action<int, int, int, ushort> place)
    {
        var random = tree.Hash;
        if (tree.Species == Species.Oak)
        {
            var trunk = 4 + (int)(Hashing.SplitMix64(ref random) % 3); // 4–6
            var top = tree.Ground + trunk;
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
                    place(tree.X + dx, top + dy, tree.Z + dz, _oakLeaves);
                }
            }
            for (var y = tree.Ground; y < top; y++)
                place(tree.X, y, tree.Z, _oakLog);
        }
        else
        {
            var trunk = 7 + (int)(Hashing.SplitMix64(ref random) % 4); // 7–10
            var top = tree.Ground + trunk;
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
                    place(tree.X + dx, y, tree.Z + dz, _pineLeaves);
                }
            }
            place(tree.X, top + 1, tree.Z, _pineLeaves);
            for (var y = tree.Ground; y <= top; y++)
                place(tree.X, y, tree.Z, _pineLog);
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
