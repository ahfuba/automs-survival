using Automs.Core.Content;
using Automs.Core.Physics;

namespace Automs.Core.Tests;

public sealed class PhysicsTests
{
    private static readonly GameContent Content = GameContent.CreateBase();

    private static HashSet<(int, int, int)> Covered(IEnumerable<BlockBox> boxes)
    {
        var covered = new HashSet<(int, int, int)>();
        foreach (var box in boxes)
            for (var z = 0; z < box.Size.Z; z++)
            for (var y = 0; y < box.Size.Y; y++)
            for (var x = 0; x < box.Size.X; x++)
                Assert.True(covered.Add((box.Min.X + x, box.Min.Y + y, box.Min.Z + z)), "boxes overlap");
        return covered;
    }

    [Fact]
    public void A_solid_wall_becomes_one_box()
    {
        var wall = new List<(int, int, int)>();
        for (var x = 0; x < 8; x++)
        for (var y = 0; y < 4; y++)
            wall.Add((x, y, 3));
        var boxes = BoxMerger.Merge(wall);
        Assert.Single(boxes);
        Assert.Equal((8, 4, 1), boxes[0].Size);
    }

    [Fact]
    public void Merged_boxes_cover_exactly_the_blocks_once()
    {
        var random = new Random(7);
        var blocks = new HashSet<(int, int, int)>();
        while (blocks.Count < 300)
            blocks.Add((random.Next(10), random.Next(10), random.Next(10)));
        var boxes = BoxMerger.Merge(blocks);
        Assert.True(Covered(boxes).SetEquals(blocks));
        Assert.True(boxes.Count < blocks.Count);
    }

    [Fact]
    public void Merging_a_dense_grid_covers_exactly_the_filled_cells_once()
    {
        var random = new Random(3);
        const int sx = 9, sy = 7, sz = 11;
        var filled = new bool[sx * sy * sz];
        var cells = new HashSet<(int, int, int)>();
        for (var z = 0; z < sz; z++)
        for (var y = 0; y < sy; y++)
        for (var x = 0; x < sx; x++)
            if (y < 3 || random.Next(3) == 0)
            {
                filled[x + sx * (y + sy * z)] = true;
                cells.Add((x, y, z));
            }
        var boxes = BoxMerger.MergeGrid(filled, sx, sy, sz);
        Assert.Equal(cells.Count, boxes.Sum(b => b.Volume));
        Assert.True(Covered(boxes).SetEquals(cells));
        Assert.True(boxes.Count < cells.Count / 3);
    }

    [Fact]
    public void Blocks_of_different_kinds_never_share_a_box()
    {
        var blocks = Enumerable.Range(0, 6).Select(x => (x, 0, 0)).ToList();
        var boxes = BoxMerger.Merge(blocks, p => p.Item1 < 3 ? 0 : 1);
        Assert.Equal(2, boxes.Count);
        Assert.All(boxes, b => Assert.Equal(3, b.Volume));
    }

    [Fact]
    public void Blocks_get_their_materials()
    {
        var log = Content.Block(Content.BlockId(BaseBlocks.OakLogId));
        var leaves = Content.Block(Content.BlockId(BaseBlocks.OakLeavesId));
        var grass = Content.Block(Content.BlockId(BaseBlocks.GrassId));
        var bedrock = Content.Block(Content.BlockId(BaseBlocks.BedrockId));

        Assert.Same(PhysicsMaterials.Wood, log.Material);
        Assert.True(leaves.Material.Shatters && leaves.Material.Density < log.Material.Density);
        Assert.Same(PhysicsMaterials.Dirt, grass.Material);
        Assert.Equal(BlockSound.Grass, grass.Sound); // grass is dirt to physics, but sounds like grass
        Assert.True(bedrock.Material.IsUnbreakable);
        Assert.True(log.Material.Flammability > 0 && PhysicsMaterials.Stone.Flammability == 0);
        Assert.Equal(8, Content.Materials.Count);
    }
}
