using Automs.Core.Content;
using Automs.Core.World;
using Automs.Core.World.Generation;

namespace Automs.Core.Tests;

public sealed class GroundTests
{
    private static readonly GameContent Content = GameContent.CreateBase();

    private static VoxelWorld NewWorld() =>
        new(new WorldTopology(new WorldSettings { Seed = 99 }), Content, new TerrainGenerator(new WorldSettings { Seed = 99 }, Content));

    [Fact]
    public void Knocking_out_a_post_drops_the_beam_it_held()
    {
        var world = NewWorld();
        var support = new GroundSupport(Content);
        var planks = Content.BlockId(BaseBlocks.OakPlanksId);
        var ground = world.Generator.SurfaceHeight(0, 0);
        // A post three blocks high with a beam four blocks long on top, high in the air.
        var top = ground + 20;
        for (var y = ground + 1; y <= top; y++)
            world.SetBlock(new BlockPos(0, y, 0), planks);
        for (var x = 1; x <= 4; x++)
            world.SetBlock(new BlockPos(x, top, 0), planks);

        var cut = new BlockPos(0, top - 2, 0);
        world.SetBlock(cut, GameContent.Air);
        var floating = support.Floating(world, cut);

        Assert.Single(floating);
        Assert.Equal(1 + 1 + 4, floating[0].Count); // the post above the cut, the top, the beam
        Assert.All(floating[0], b => Assert.True(b.Pos.Y >= top - 1));
    }

    [Fact]
    public void Breaking_a_metre_out_of_a_post_drops_what_it_held()
    {
        var world = NewWorld();
        var support = new GroundSupport(Content);
        var planks = Content.BlockId(BaseBlocks.OakPlanksId);
        var ground = world.Generator.SurfaceHeight(0, 0);
        // A 1 m post 5 m high, with a 1 m block hanging off its top, in a cleared space (no tree in it).
        world.SetCells(VoxelWorld.Box(new BlockPos(-8, ground + 1, -8), new BlockPos(15, ground + 30, 11)), GameContent.Air);
        world.SetCells(VoxelWorld.Box(new BlockPos(0, ground + 1, 0), new BlockPos(3, ground + 20, 3)), planks);
        world.SetCells(VoxelWorld.Box(new BlockPos(4, ground + 17, 0), new BlockPos(7, ground + 20, 3)), planks);
        var cut = VoxelWorld.Box(new BlockPos(0, ground + 9, 0), new BlockPos(3, ground + 12, 3)).ToList();
        world.SetCells(cut, GameContent.Air);

        var floating = support.Floating(world, cut);
        Assert.Single(floating);
        Assert.Equal(2 * 64 + 64, floating[0].Count); // 2 m of post above the cut and the block on it
    }

    [Fact]
    public void Sand_poured_on_one_spot_heaps_up_no_steeper_than_45_degrees()
    {
        var world = NewWorld();
        var sand = Content.BlockId(BaseBlocks.SandId);
        var stone = Content.BlockId(BaseBlocks.StoneId);
        // A flat stone floor high in the air, so the terrain doesn't matter.
        const int floor = 400, half = 24;
        world.SetCells(VoxelWorld.Box(new BlockPos(-half, floor, -half), new BlockPos(half, floor, half)), stone);

        // Pour 200 cells, one at a time, onto the middle: each falls, slides off edges, and lands.
        for (var n = 0; n < 200; n++)
        {
            var at = LooseSoil.Rest(world, new BlockPos(0, floor + 60, 0))!.Value;
            for (var slides = 0; slides < 100 && LooseSoil.Slide(world, at) is { } side; slides++)
                at = LooseSoil.Rest(world, side)!.Value;
            Assert.NotNull(LooseSoil.Land(world, at, sand));
        }

        int Height(int x, int z)
        {
            var h = 0;
            while (world.GetBlock(new BlockPos(x, floor + 1 + h, z)) == sand)
                h++;
            return h;
        }
        var peak = Height(0, 0);
        Assert.True(peak >= 4, $"heap is only {peak} cells high");
        for (var x = -half + 1; x < half; x++)
        for (var z = -half + 1; z < half; z++)
        {
            var h = Height(x, z);
            Assert.True(Math.Abs(h - Height(x + 1, z)) <= 1 && Math.Abs(h - Height(x, z + 1)) <= 1, $"too steep at {x},{z}");
        }
    }

    [Fact]
    public void Digging_into_the_ground_drops_nothing()
    {
        var world = NewWorld();
        var support = new GroundSupport(Content);
        var pos = new BlockPos(3, world.Generator.SurfaceHeight(3, 3), 3);
        world.SetBlock(pos, GameContent.Air);
        Assert.Empty(support.Floating(world, pos));
    }
}
