using Automs.Core.Content;

namespace Automs.Core.World;

/// <summary>
/// The ground rule: cells stay up only while they connect, face to face, to the ground. After
/// cells are removed, each group of solid cells that touched them is followed; a group that turns
/// out to be a closed, floating island comes loose and falls as one body.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>It applies to every block, placed or natural: a beam whose post is knocked out, or a
/// chunk of rock undercut from below.</item>
/// <item>"Ground" is simply a big connected mass. A group bigger than <see cref="MaxCells"/> counts as
/// grounded without looking further, which bounds the cost (and means no one can freeze a server
/// with a huge build).</item>
/// <item>Unbreakable blocks (bedrock) are always ground, and so is untouched ground well below the
/// natural surface.</item>
/// <item>Natural trees are left to <see cref="TreeFelling"/>: reaching one counts as ground, so a
/// felled tree isn't also picked up here (or flooded through, tens of thousands of cells).</item>
/// </list>
/// </remarks>
public sealed class GroundSupport
{
    /// <summary>A group of more cells than this (about 1000 m³) counts as ground.</summary>
    public const int MaxCells = 65536;

    private readonly GameContent _content;
    private readonly bool[] _tree;

    public GroundSupport(GameContent content)
    {
        _content = content;
        _tree = new bool[content.Blocks.Count];
        foreach (var entry in content.BlockTags.Get(BaseBlocks.Logs).Concat(content.BlockTags.Get(BaseBlocks.Leaves)))
            _tree[entry.RuntimeId] = true;
    }

    /// <summary>
    /// After <paramref name="removed"/> was cleared: the groups of cells next to it that no longer
    /// reach the ground. Empty when everything still stands.
    /// </summary>
    public List<List<(BlockPos Pos, ushort Id)>> Floating(VoxelWorld world, BlockPos removed) => Floating(world, [removed]);

    /// <summary>
    /// After the cells in <paramref name="removed"/> were cleared (one break): the groups of cells
    /// next to them that no longer reach the ground. Empty when everything still stands.
    /// </summary>
    public List<List<(BlockPos Pos, ushort Id)>> Floating(VoxelWorld world, IReadOnlyCollection<BlockPos> removed)
    {
        var result = new List<List<(BlockPos, ushort)>>();
        var seen = new HashSet<BlockPos>();
        var cells = new CellReader(world);
        var surface = new Dictionary<(int, int), int>();
        bool Solid(BlockPos pos) => _content.IsSolid(cells.Get(pos));
        // Untouched ground well below the natural surface holds whatever reaches it, so a check
        // ends there instead of flooding through the hillside.
        bool Bedded(BlockPos pos)
        {
            if (!surface.TryGetValue((pos.X, pos.Z), out var height))
                surface[(pos.X, pos.Z)] = height = world.Generator.SurfaceHeight(pos.X, pos.Z);
            return pos.Y < height - BeddedDepth && !cells.IsWorked(pos);
        }
        foreach (var start in removed.SelectMany(Neighbors))
        {
            if (seen.Contains(start) || !Solid(start))
                continue;
            var group = new List<(BlockPos, ushort)>();
            var grounded = false;
            var queue = new Queue<BlockPos>();
            queue.Enqueue(start);
            seen.Add(start);
            while (queue.Count > 0)
            {
                var pos = queue.Dequeue();
                var id = cells.Get(pos);
                if (!_content.Block(id).IsBreakable || group.Count >= MaxCells || !world.Topology.Contains(pos) || Bedded(pos)
                    || (_tree[id] && !cells.IsWorked(pos)))
                {
                    grounded = true;
                    break;
                }
                group.Add((pos, id));
                foreach (var next in Neighbors(pos))
                    if (seen.Add(next) && Solid(next))
                        queue.Enqueue(next);
            }
            if (!grounded)
                result.Add(group);
        }
        return result;
    }

    /// <summary>How deep under the natural surface untouched ground counts as solid footing, in cells (2 m).</summary>
    private const int BeddedDepth = 2 * Grid.CellsPerMeter;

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
