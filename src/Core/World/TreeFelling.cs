using Automs.Core.Content;

namespace Automs.Core.World;

/// <summary>
/// Works out which part of a tree comes down when a log is cut: the natural logs that no longer
/// stand on anything, plus the leaves that belong to them. The caller removes those cells from
/// the world and lets them fall as one body. Works on cells (a 1 m log is 4 × 4 × 4 of them).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Only natural (generated) logs and leaves fall. Logs and leaves a player placed are
/// building material, and builds will get their own ground rule.</item>
/// <item>A group of connected logs stands if any of them rests on a solid block that isn't part
/// of a tree. Touching a hillside from the side doesn't hold a tree up.</item>
/// <item>Leaves go with the logs they are closest to (through other leaves), within a few
/// metres, so a felled tree doesn't strip the crown off a neighbor.</item>
/// <item>Bounded: a log group bigger than <see cref="MaxLogs"/> counts as standing.</item>
/// </list>
/// </remarks>
public sealed class TreeFelling
{
    /// <summary>The most log cells that can fall at once (256 m³ of trunk); a bigger group counts as standing.</summary>
    public const int MaxLogs = 256 * Grid.CellsPerBlock;

    /// <summary>How far (in cell steps through leaves, 6 m) leaves can be from their log and still come along.</summary>
    public const int LeafReach = 6 * Grid.CellsPerMeter;

    private readonly GameContent _content;
    private readonly bool[] _log;
    private readonly bool[] _leaves;

    public TreeFelling(GameContent content)
    {
        _content = content;
        _log = new bool[content.Blocks.Count];
        _leaves = new bool[content.Blocks.Count];
        foreach (var entry in content.BlockTags.Get(BaseBlocks.Logs))
            _log[entry.RuntimeId] = true;
        foreach (var entry in content.BlockTags.Get(BaseBlocks.Leaves))
            _leaves[entry.RuntimeId] = true;
    }

    public bool IsLog(ushort id) => _log[id];

    public bool IsLeaves(ushort id) => _leaves[id];

    /// <summary>
    /// After the cell at <paramref name="removed"/> has been cleared: the natural tree cells that
    /// lost their footing, logs first. Empty when nothing falls (or the cell wasn't a log).
    /// </summary>
    public List<(BlockPos Pos, ushort Id)> Detached(VoxelWorld world, BlockPos removed, ushort removedId) =>
        Detached(world, [(removed, removedId)]);

    /// <summary>
    /// After the cells in <paramref name="removed"/> have been cleared (one break): the natural
    /// tree cells that lost their footing, logs first. Empty when nothing falls (or no log was cut).
    /// </summary>
    /// <summary>
    /// The natural logs left holding a trunk up after a cut that took at least half of it: what's
    /// left of the trunk in the layers the cut went through, next to it. Trunks are thicker than
    /// a 1 m cut, so cutting halfway through is enough to fell a tree; the rest snaps (the caller
    /// breaks these, then works out what falls). Empty if the cut took less than half.
    /// </summary>
    public List<BlockPos> Hinge(VoxelWorld world, IReadOnlyCollection<(BlockPos Pos, ushort Id)> removed)
    {
        var cut = removed.Where(r => _log[r.Id]).Select(r => r.Pos).ToList();
        if (cut.Count == 0)
            return [];
        int minY = cut.Min(p => p.Y), maxY = cut.Max(p => p.Y);
        int minX = cut.Min(p => p.X) - HingeReach, maxX = cut.Max(p => p.X) + HingeReach;
        int minZ = cut.Min(p => p.Z) - HingeReach, maxZ = cut.Max(p => p.Z) + HingeReach;
        // What's left of the trunk in those layers: natural logs joined to the cut sideways.
        var cutSet = cut.ToHashSet();
        var left = new HashSet<BlockPos>();
        var queue = new Queue<BlockPos>(cut);
        while (queue.Count > 0)
        {
            var pos = queue.Dequeue();
            for (var dz = -1; dz <= 1; dz++)
            for (var dx = -1; dx <= 1; dx++)
            {
                var next = new BlockPos(pos.X + dx, pos.Y, pos.Z + dz);
                if (next.X < minX || next.X > maxX || next.Z < minZ || next.Z > maxZ || cutSet.Contains(next) || left.Contains(next))
                    continue;
                if (!IsNaturalLog(world, next))
                    continue;
                left.Add(next);
                queue.Enqueue(next);
            }
        }
        if (left.Count == 0)
            return [];
        // The whole trunk just above the cut, for how much of it is gone (earlier cuts count too).
        var above = new HashSet<BlockPos>();
        var layer = new Queue<BlockPos>();
        foreach (var p in cut.Concat(left))
        {
            var up = p with { Y = maxY + 1 };
            if (IsNaturalLog(world, up) && above.Add(up))
                layer.Enqueue(up);
        }
        while (layer.Count > 0)
        {
            var pos = layer.Dequeue();
            for (var dz = -1; dz <= 1; dz++)
            for (var dx = -1; dx <= 1; dx++)
            {
                var next = new BlockPos(pos.X + dx, pos.Y, pos.Z + dz);
                if (next.X >= minX && next.X <= maxX && next.Z >= minZ && next.Z <= maxZ && !above.Contains(next) && IsNaturalLog(world, next))
                {
                    above.Add(next);
                    layer.Enqueue(next);
                }
            }
        }
        var leftPerLayer = left.Count / (float)(maxY - minY + 1);
        return leftPerLayer * 2 <= above.Count ? left.ToList() : [];
    }

    /// <summary>How far past a cut (in cells, sideways) the rest of a trunk is looked for (see <see cref="Hinge"/>).</summary>
    private const int HingeReach = 2 * Grid.BlockCells;

    public List<(BlockPos Pos, ushort Id)> Detached(VoxelWorld world, IReadOnlyCollection<(BlockPos Pos, ushort Id)> removed)
    {
        var result = new List<(BlockPos, ushort)>();
        if (!removed.Any(r => _log[r.Id]))
            return result;

        // Logs: each group of connected natural logs next to the cut, checked on its own.
        var seen = new HashSet<BlockPos>();
        var falling = new List<BlockPos>();
        foreach (var start in removed.Where(r => _log[r.Id]).SelectMany(r => Neighbors26(r.Pos)))
        {
            if (seen.Contains(start) || !IsNaturalLog(world, start))
                continue;
            var group = new List<BlockPos>();
            var grounded = false;
            var queue = new Queue<BlockPos>();
            queue.Enqueue(start);
            seen.Add(start);
            while (queue.Count > 0)
            {
                var pos = queue.Dequeue();
                group.Add(pos);
                if (group.Count > MaxLogs)
                {
                    grounded = true;
                    break;
                }
                var below = pos with { Y = pos.Y - 1 };
                var belowId = world.GetBlock(below);
                if (_content.IsSolid(belowId) && !IsNaturalTree(world, below, belowId))
                    grounded = true;
                foreach (var next in Neighbors26(pos))
                    if (seen.Add(next) && IsNaturalLog(world, next))
                        queue.Enqueue(next);
            }
            if (!grounded)
                falling.AddRange(group);
        }
        if (falling.Count == 0)
            return result;

        foreach (var pos in falling)
            result.Add((pos, world.GetBlock(pos)));
        foreach (var pos in FallingLeaves(world, falling))
            result.Add((pos, world.GetBlock(pos)));
        return result;
    }

    /// <summary>
    /// Leaves reached first from a falling log, spreading through leaves from the falling logs and
    /// from every standing natural log nearby at the same time.
    /// </summary>
    private List<BlockPos> FallingLeaves(VoxelWorld world, List<BlockPos> falling)
    {
        var fallingSet = falling.ToHashSet();

        // The standing logs that could claim any of these leaves: those within reach, through
        // leaves, of the leaves the falling logs reach. Found by spreading through leaves, which
        // only looks at the crown, not the whole box around it.
        var standing = new HashSet<BlockPos>();
        var visited = new HashSet<BlockPos>();
        var wave = new List<BlockPos>(falling);
        for (var step = 0; step < 2 * LeafReach && wave.Count > 0; step++)
        {
            var next = new List<BlockPos>();
            foreach (var pos in wave)
            foreach (var n in Neighbors6(pos))
            {
                if (fallingSet.Contains(n) || !visited.Add(n))
                    continue;
                if (IsNaturalLeaves(world, n))
                    next.Add(n);
                else if (IsNaturalLog(world, n))
                    standing.Add(n);
            }
            wave = next;
        }

        // Who reached each leaf first: true = a falling log, false = a standing one.
        var owner = new Dictionary<BlockPos, bool>();
        var frontier = new List<(BlockPos Pos, bool Falls)>();
        foreach (var p in falling)
            frontier.Add((p, true));
        foreach (var p in standing)
            frontier.Add((p, false));

        for (var step = 0; step < LeafReach && frontier.Count > 0; step++)
        {
            var next = new List<(BlockPos, bool)>();
            // Standing trees claim first on ties, so a shared leaf stays up.
            foreach (var (pos, falls) in frontier.OrderBy(f => f.Falls))
            foreach (var n in Neighbors6(pos))
            {
                if (owner.ContainsKey(n) || !IsNaturalLeaves(world, n))
                    continue;
                owner[n] = falls;
                next.Add((n, falls));
            }
            frontier = next;
        }
        return owner.Where(e => e.Value).Select(e => e.Key).ToList();
    }

    /// <summary>
    /// Splits blocks into the groups that still hold together (touching, corners included),
    /// biggest first. Used when part of a felled tree breaks off.
    /// </summary>
    public static List<List<int>> Pieces(IReadOnlyList<BlockPos> blocks)
    {
        if (blocks.Count == 0)
            return [];
        // Cells by position in a flat grid over their box (with a border), for quick neighbour
        // lookups: a felled tree is tens of thousands of cells.
        int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue, maxZ = int.MinValue;
        foreach (var p in blocks)
        {
            minX = Math.Min(minX, p.X); minY = Math.Min(minY, p.Y); minZ = Math.Min(minZ, p.Z);
            maxX = Math.Max(maxX, p.X); maxY = Math.Max(maxY, p.Y); maxZ = Math.Max(maxZ, p.Z);
        }
        long sx = maxX - minX + 3, sy = maxY - minY + 3, sz = maxZ - minZ + 3;
        if (sx * sy * sz > 32_000_000)
            return PiecesSparse(blocks);
        var grid = new int[sx * sy * sz];
        long At(int x, int y, int z) => (x - minX + 1) + (y - minY + 1) * sx + (z - minZ + 1) * sx * sy;
        for (var i = 0; i < blocks.Count; i++)
            grid[At(blocks[i].X, blocks[i].Y, blocks[i].Z)] = i + 1;
        var seenCell = new bool[blocks.Count];
        var result = new List<List<int>>();
        for (var i = 0; i < blocks.Count; i++)
        {
            if (seenCell[i])
                continue;
            var piece = new List<int>();
            var queue = new Queue<int>();
            queue.Enqueue(i);
            seenCell[i] = true;
            while (queue.Count > 0)
            {
                var j = queue.Dequeue();
                piece.Add(j);
                var b = blocks[j];
                var center = At(b.X, b.Y, b.Z);
                for (var dz = -1; dz <= 1; dz++)
                for (var dy = -1; dy <= 1; dy++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    var k = grid[center + dx + dy * sx + dz * sx * sy] - 1;
                    if (k >= 0 && !seenCell[k])
                    {
                        seenCell[k] = true;
                        queue.Enqueue(k);
                    }
                }
            }
            result.Add(piece);
        }
        return result.OrderByDescending(p => p.Count).ToList();
    }

    /// <summary><see cref="Pieces"/> for cells spread too far apart for a grid.</summary>
    private static List<List<int>> PiecesSparse(IReadOnlyList<BlockPos> blocks)
    {
        var index = new Dictionary<BlockPos, int>();
        for (var i = 0; i < blocks.Count; i++)
            index[blocks[i]] = i;
        var seen = new bool[blocks.Count];
        var pieces = new List<List<int>>();
        for (var i = 0; i < blocks.Count; i++)
        {
            if (seen[i])
                continue;
            var piece = new List<int>();
            var queue = new Queue<int>();
            queue.Enqueue(i);
            seen[i] = true;
            while (queue.Count > 0)
            {
                var j = queue.Dequeue();
                piece.Add(j);
                foreach (var n in Neighbors26(blocks[j]))
                    if (index.TryGetValue(n, out var k) && !seen[k])
                    {
                        seen[k] = true;
                        queue.Enqueue(k);
                    }
            }
            pieces.Add(piece);
        }
        return pieces.OrderByDescending(p => p.Count).ToList();
    }

    private bool IsNaturalLog(VoxelWorld world, BlockPos pos) => _log[world.GetBlock(pos)] && !world.IsWorked(pos);

    private bool IsNaturalLeaves(VoxelWorld world, BlockPos pos) => _leaves[world.GetBlock(pos)] && !world.IsWorked(pos);

    private bool IsNaturalTree(VoxelWorld world, BlockPos pos, ushort id) =>
        (_log[id] || _leaves[id]) && !world.IsWorked(pos);

    private static IEnumerable<BlockPos> Neighbors6(BlockPos p)
    {
        yield return p with { X = p.X + 1 };
        yield return p with { X = p.X - 1 };
        yield return p with { Y = p.Y + 1 };
        yield return p with { Y = p.Y - 1 };
        yield return p with { Z = p.Z + 1 };
        yield return p with { Z = p.Z - 1 };
    }

    private static IEnumerable<BlockPos> Neighbors26(BlockPos p)
    {
        for (var dz = -1; dz <= 1; dz++)
        for (var dy = -1; dy <= 1; dy++)
        for (var dx = -1; dx <= 1; dx++)
            if (dx != 0 || dy != 0 || dz != 0)
                yield return new BlockPos(p.X + dx, p.Y + dy, p.Z + dz);
    }
}
