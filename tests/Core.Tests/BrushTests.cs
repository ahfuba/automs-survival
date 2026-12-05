using System.Numerics;
using Automs.Core.Content;
using Automs.Core.World;
using Automs.Core.World.Generation;

namespace Automs.Core.Tests;

public sealed class BrushTests
{
    private static readonly GameContent Content = GameContent.CreateBase();

    [Fact]
    public void Breaking_a_top_face_takes_a_metre_down_centred_on_the_aim()
    {
        // Aimed at the top of cell (10, 5, 20), at a point a little off the cell's middle.
        var hit = new VoxelHit(new BlockPos(10, 5, 20), new BlockPos(0, 1, 0), 2f, new Vector3(10.3f, 6f, 20.9f));
        var (min, max) = Brush.BreakBox(hit, 4);
        Assert.Equal(new BlockPos(8, 2, 19), min);
        Assert.Equal(new BlockPos(11, 5, 22), max);
    }

    [Fact]
    public void Placing_on_a_side_face_puts_a_metre_out_from_it()
    {
        // Aimed at the −X face of cell (10, 5, 20).
        var hit = new VoxelHit(new BlockPos(10, 5, 20), new BlockPos(-1, 0, 0), 2f, new Vector3(10f, 5.5f, 20.5f));
        var (min, max) = Brush.PlaceBox(hit, 4);
        Assert.Equal(new BlockPos(6, 4, 19), min);
        Assert.Equal(new BlockPos(9, 7, 22), max);
    }

    [Fact]
    public void Boxes_move_in_quarter_metre_steps_with_the_aim()
    {
        var a = Brush.BreakBox(new VoxelHit(new BlockPos(0, 0, 0), new BlockPos(0, 1, 0), 1f, new Vector3(0.4f, 1f, 0.4f)), 4);
        var b = Brush.BreakBox(new VoxelHit(new BlockPos(1, 0, 0), new BlockPos(0, 1, 0), 1f, new Vector3(1.4f, 1f, 0.4f)), 4);
        Assert.Equal(a.Min.X + 1, b.Min.X);
    }

    [Fact]
    public void The_box_always_holds_the_aimed_cell()
    {
        foreach (var x in new[] { 0.01f, 0.5f, 0.99f })
        {
            var hit = new VoxelHit(new BlockPos(0, 0, 0), new BlockPos(0, 0, -1), 1f, new Vector3(x, 0.5f, 0f));
            var (min, max) = Brush.BreakBox(hit, 4);
            Assert.InRange(0, min.X, max.X);
            Assert.InRange(0, min.Y, max.Y);
            Assert.Equal(0, min.Z);
            Assert.Equal(3, max.Z);
        }
    }

    [Fact]
    public void A_chisel_takes_exactly_the_aimed_cell_and_places_the_one_in_front()
    {
        var hit = new VoxelHit(new BlockPos(3, 4, 5), new BlockPos(0, 0, 1), 1f, new Vector3(3.9f, 4.1f, 6f));
        Assert.Equal((new BlockPos(3, 4, 5), new BlockPos(3, 4, 5)), Brush.BreakBox(hit, 1));
        Assert.Equal((new BlockPos(3, 4, 6), new BlockPos(3, 4, 6)), Brush.PlaceBox(hit, 1));
    }

    [Fact]
    public void Break_time_is_weighted_by_volume_and_sped_up_by_the_right_tool()
    {
        var dirt = Content.BlockId(BaseBlocks.DirtId);
        var stone = Content.BlockId(BaseBlocks.StoneId);
        var full = Enumerable.Repeat(dirt, 64).ToList();
        Assert.Equal(Content.Block(dirt).BreakSeconds, Brush.BreakSeconds(Content, full, null), 3);
        var half = full.Take(32).Concat(Enumerable.Repeat(GameContent.Air, 32));
        Assert.Equal(Content.Block(dirt).BreakSeconds / 2, Brush.BreakSeconds(Content, half, null), 3);
        Assert.True(float.IsPositiveInfinity(Brush.BreakSeconds(Content, Enumerable.Repeat(GameContent.Air, 64), null)));

        var pickaxe = Content.Item(Content.ItemId(BaseItems.StonePickaxeId)).Tool;
        var rock = Enumerable.Repeat(stone, 64).ToList();
        Assert.Equal(Content.Block(stone).BreakSeconds / 4, Brush.BreakSeconds(Content, rock, pickaxe), 3);
        Assert.Equal(Content.Block(dirt).BreakSeconds, Brush.BreakSeconds(Content, full, pickaxe), 3); // not a pickaxe block
    }

    [Fact]
    public void Breaking_gives_the_cells_taken_out_as_material()
    {
        var grass = Content.BlockId(BaseBlocks.GrassId);
        var dirt = Content.BlockId(BaseBlocks.DirtId);
        var leaves = Content.BlockId(BaseBlocks.OakLeavesId);
        var drops = Brush.Drops(Content, [.. Enumerable.Repeat(grass, 16), .. Enumerable.Repeat(dirt, 48), leaves]);
        Assert.Equal(64, drops[Content.ItemId(BaseBlocks.DirtId)]); // grass gives dirt; leaves give nothing
        Assert.Single(drops);
    }

    [Fact]
    public void Placing_fills_only_the_open_cells_lowest_first()
    {
        var world = new VoxelWorld(new WorldTopology(new WorldSettings { Seed = 1 }), Content, new TerrainGenerator(new WorldSettings { Seed = 1 }, Content));
        var y = Grid.Cells(300); // high in the air
        world.SetBlock(new BlockPos(1, y, 1), Content.BlockId(BaseBlocks.StoneId));
        var open = Brush.Open(world, new BlockPos(0, y, 0), new BlockPos(3, y + 3, 3));
        Assert.Equal(63, open.Count);
        Assert.Equal(y, open[0].Y);
        Assert.Equal(y + 3, open[^1].Y);
    }
}
