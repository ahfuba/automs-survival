using System.Numerics;
using Automs.Core.Content;

namespace Automs.Core.World;

/// <summary>
/// What a break or place touches: a box of cells, as many across as the tool works (4 = 1 m for
/// the hand and every ordinary tool, 1 for the chisel). It goes where you aim, in quarter-metre
/// steps: flush with the face you aim at, centred on the aimed point, so blocks no longer sit on
/// a 1 m grid.
/// </summary>
public static class Brush
{
    /// <summary>
    /// The cells breaking takes out: a box against the hit face, reaching <paramref name="size"/>
    /// cells into the surface, centred on the aimed point. Always contains the hit cell.
    /// </summary>
    public static (BlockPos Min, BlockPos Max) BreakBox(VoxelHit hit, int size) => Box(hit, size, inward: true);

    /// <summary>
    /// The cells placing fills: a box in front of the hit face, against it, centred on the aimed
    /// point. Always contains the cell in front of the hit one.
    /// </summary>
    public static (BlockPos Min, BlockPos Max) PlaceBox(VoxelHit hit, int size) => Box(hit, size, inward: false);

    private static (BlockPos Min, BlockPos Max) Box(VoxelHit hit, int size, bool inward)
    {
        size = Math.Max(1, size);
        Span<int> block = [hit.Block.X, hit.Block.Y, hit.Block.Z];
        Span<int> face = [hit.Face.X, hit.Face.Y, hit.Face.Z];
        Span<float> point = [hit.Point.X, hit.Point.Y, hit.Point.Z];
        Span<int> min = stackalloc int[3];
        Span<int> max = stackalloc int[3];
        for (var axis = 0; axis < 3; axis++)
        {
            if (face[axis] != 0)
            {
                // Along the face's normal: into the surface from the hit cell, or out from the face.
                var start = inward ? block[axis] : block[axis] + face[axis];
                var end = start - face[axis] * (inward ? 1 : -1) * (size - 1);
                min[axis] = Math.Min(start, end);
                max[axis] = Math.Max(start, end);
                continue;
            }
            // Across the face: centred on the aimed point, snapped to cells, but never leaving the aimed cell out.
            var low = (int)MathF.Floor(point[axis] - size / 2f + 0.5f);
            if (hit.Point == default || float.IsNaN(point[axis]))
                low = block[axis] - (size - 1) / 2;
            low = Math.Clamp(low, block[axis] - size + 1, block[axis]);
            min[axis] = low;
            max[axis] = low + size - 1;
        }
        return (new BlockPos(min[0], min[1], min[2]), new BlockPos(max[0], max[1], max[2]));
    }

    /// <summary>The solid, breakable cells in a box, and what they are.</summary>
    public static List<(BlockPos Pos, ushort Id)> Breakable(VoxelWorld world, BlockPos min, BlockPos max)
    {
        var found = new List<(BlockPos, ushort)>();
        foreach (var pos in VoxelWorld.Box(min, max))
        {
            var id = world.GetBlock(pos);
            if (world.Content.IsSolid(id) && world.Content.Block(id).IsBreakable)
                found.Add((pos, id));
        }
        return found;
    }

    /// <summary>The empty cells in a box (inside the world), lowest layer first: where placing puts material.</summary>
    public static List<BlockPos> Open(VoxelWorld world, BlockPos min, BlockPos max) =>
        VoxelWorld.Box(min, max).Where(p => world.Topology.Contains(p) && !world.IsSolid(p)).ToList();

    /// <summary>
    /// How long breaking takes: each cell's share of its block's time (a full metre of dirt takes
    /// dirt's time, half a metre half as long), divided by the tool's speed on the blocks it is for.
    /// Infinite if nothing in it can be broken.
    /// </summary>
    public static float BreakSeconds(GameContent content, IEnumerable<ushort> cells, ToolInfo? tool)
    {
        var seconds = 0f;
        var any = false;
        foreach (var id in cells)
        {
            var block = content.Block(id);
            if (!block.IsSolid || !block.IsBreakable)
                continue;
            any = true;
            seconds += block.BreakSeconds / Grid.CellsPerBlock / SpeedOn(content, tool, id);
        }
        return any ? seconds : float.PositiveInfinity;
    }

    /// <summary>How many times faster than the hand a tool breaks a block (1 if it isn't for it).</summary>
    public static float SpeedOn(GameContent content, ToolInfo? tool, ushort block)
    {
        if (tool is null)
            return 1f;
        if (tool.Mineable is { } tag && !content.BlockTags.Contains(tag, content.Blocks.Get(block)))
            return 1f;
        return Math.Max(tool.Speed, 0.01f);
    }

    /// <summary>The material each removed cell gives, added up per item, in cells.</summary>
    public static Dictionary<int, int> Drops(GameContent content, IEnumerable<ushort> removed)
    {
        var drops = new Dictionary<int, int>();
        foreach (var id in removed)
        {
            var item = content.DropOf(id);
            if (item != GameContent.NoItem)
                drops[item] = drops.GetValueOrDefault(item) + 1;
        }
        return drops;
    }
}
