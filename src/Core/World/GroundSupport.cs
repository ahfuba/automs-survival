using Automs.Core.Content;

namespace Automs.Core.World;

/// <summary>
/// The ground rule: blocks stay up only while they connect, face to face, to the ground. After a
/// block is removed, each group of solid blocks that touched it is followed; a group that turns
/// out to be a closed, floating island comes loose and falls as one body.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>It applies to every block, placed or natural: a beam whose post is knocked out, or a
/// chunk of rock undercut from below.</item>
/// <item>"Ground" is simply a big connected mass. A group bigger than <see cref="MaxBlocks"/> counts as
/// grounded without looking further, which bounds the cost (and means no one can freeze a server
/// with a huge build).</item>
/// <item>Unbreakable blocks (bedrock) are always ground.</item>
/// </list>
/// </remarks>
public sealed class GroundSupport
{
    public const int MaxBlocks = 4096;

    private readonly GameContent _content;

    public GroundSupport(GameContent content) => _content = content;

    /// <summary>
    /// After <paramref name="removed"/> was cleared: the groups of blocks next to it that no longer
    /// reach the ground. Empty when everything still stands.
    /// </summary>
    public List<List<(BlockPos Pos, ushort Id)>> Floating(VoxelWorld world, BlockPos removed)
    {
        var result = new List<List<(BlockPos, ushort)>>();
        var seen = new HashSet<BlockPos>();
        foreach (var start in Neighbors(removed))
        {
            if (seen.Contains(start) || !world.IsSolid(start))
                continue;
            var group = new List<(BlockPos, ushort)>();
            var grounded = false;
            var queue = new Queue<BlockPos>();
            queue.Enqueue(start);
            seen.Add(start);
            while (queue.Count > 0)
            {
                var pos = queue.Dequeue();
                var id = world.GetBlock(pos);
                if (!_content.Block(id).IsBreakable || group.Count >= MaxBlocks || !world.Topology.Contains(pos))
                {
                    grounded = true;
                    break;
                }
                group.Add((pos, id));
                foreach (var next in Neighbors(pos))
                    if (seen.Add(next) && world.IsSolid(next))
                        queue.Enqueue(next);
            }
            if (!grounded)
                result.Add(group);
        }
        return result;
    }

    private static IEnumerable<BlockPos> Neighbors(BlockPos p)
    {
        yield return p with { X = p.X + 1 };
        yield return p with { X = p.X - 1 };
        yield return p with { Y = p.Y + 1 };
        yield return p with { Y = p.Y - 1 };
        yield return p with { Z = p.Z + 1 };
        yield return p with { Z = p.Z - 1 };
    }
}
