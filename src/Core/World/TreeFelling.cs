using Automs.Core.Content;

namespace Automs.Core.World;

/// <summary>
/// Works out which part of a tree comes down when a log is cut: the natural logs that no longer
/// stand on anything, plus the leaves that belong to them. The caller removes those blocks from
/// the world and lets them fall as one body.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Only natural (generated) logs and leaves fall. Logs and leaves a player placed are
/// building material, and builds will get their own ground rule.</item>
/// <item>A group of connected logs stands if any of them rests on a solid block that isn't part
/// of a tree. Touching a hillside from the side doesn't hold a tree up.</item>
/// <item>Leaves go with the logs they are closest to (through other leaves), within a few
/// blocks, so a felled tree doesn't strip the crown off a neighbor.</item>
/// <item>Bounded: a log group bigger than <see cref="MaxLogs"/> counts as standing.</item>
/// </list>
/// </remarks>
public sealed class TreeFelling
{
    public const int MaxLogs = 256;

    /// <summary>How far (in steps through leaves) leaves can be from their log and still come along.</summary>
    public const int LeafReach = 6;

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
    /// After the block at <paramref name="removed"/> has been cleared: the natural tree blocks that
    /// lost their footing, logs first. Empty when nothing falls (or the block wasn't a log).
    /// </summary>
    public List<(BlockPos Pos, ushort Id)> Detached(VoxelWorld world, BlockPos removed, ushort removedId)
    {
        var result = new List<(BlockPos, ushort)>();
        if (!_log[removedId])
            return result;

        // Logs: each group of connected natural logs next to the cut, checked on its own.
        var seen = new HashSet<BlockPos>();
        var falling = new List<BlockPos>();
        foreach (var start in Neighbors26(removed))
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
        int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue;
        int maxX = int.MinValue, maxY = int.MinValue, maxZ = int.MinValue;
        foreach (var p in falling)
        {
            minX = Math.Min(minX, p.X); minY = Math.Min(minY, p.Y); minZ = Math.Min(minZ, p.Z);
            maxX = Math.Max(maxX, p.X); maxY = Math.Max(maxY, p.Y); maxZ = Math.Max(maxZ, p.Z);
        }

        // Who reached each leaf first: true = a falling log, false = a standing one.
        var owner = new Dictionary<BlockPos, bool>();
        var frontier = new List<(BlockPos Pos, bool Falls)>();
        foreach (var p in falling)
            frontier.Add((p, true));
        var r = 2 * LeafReach;
        for (var z = minZ - r; z <= maxZ + r; z++)
        for (var y = minY - r; y <= maxY + r; y++)
        for (var x = minX - r; x <= maxX + r; x++)
        {
            var p = new BlockPos(x, y, z);
            if (!fallingSet.Contains(p) && IsNaturalLog(world, p))
                frontier.Add((p, false));
        }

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
