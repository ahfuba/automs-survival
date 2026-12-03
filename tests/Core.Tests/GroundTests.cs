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
    public void Digging_into_the_ground_drops_nothing()
    {
        var world = NewWorld();
        var support = new GroundSupport(Content);
        var pos = new BlockPos(3, world.Generator.SurfaceHeight(3, 3), 3);
        world.SetBlock(pos, GameContent.Air);
        Assert.Empty(support.Floating(world, pos));
    }
}
