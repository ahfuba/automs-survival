using Automs.Core.Content;
using Automs.Core.World;
using Automs.Core.World.Generation;

namespace Automs.Core.Tests;

public sealed class StructureLimitsTests
{
    private static readonly GameContent Content = GameContent.CreateBase();
    private static readonly ushort Planks = Content.BlockId(BaseBlocks.OakPlanksId);
    private static readonly ushort Stone = Content.BlockId(BaseBlocks.StoneId);
    private static readonly ushort Cobble = Content.BlockId(BaseBlocks.CobblestoneId);

    /// <summary>A world with a natural stone pad high in the air at (0, y, 0), the anchor for builds.</summary>
    private static (VoxelWorld World, int Y) Scene()
    {
        var world = new VoxelWorld(new WorldTopology(new WorldSettings { Seed = 99 }), Content, new TerrainGenerator(new WorldSettings { Seed = 99 }, Content));
        var y = world.Generator.SurfaceHeight(0, 0) + 30;
        world.SetBlock(new BlockPos(0, y, 0), Stone, worked: false);
        return (world, y);
    }

    /// <summary>A plank post two high on the pad, then a beam <paramref name="reach"/> long out along +X from its top.</summary>
    private static List<BlockPos> Cantilever(VoxelWorld world, int y, int reach, ushort id)
    {
        world.SetBlock(new BlockPos(0, y + 1, 0), id);
        world.SetBlock(new BlockPos(0, y + 2, 0), id);
        var beam = new List<BlockPos>();
        for (var x = 1; x <= reach; x++)
        {
            var p = new BlockPos(x, y + 2, 0);
            world.SetBlock(p, id);
            beam.Add(p);
        }
        return beam;
    }

    [Fact]
    public void A_short_plank_beam_holds()
    {
        var (world, y) = Scene();
        var beam = Cantilever(world, y, 3, Planks);
        Assert.Empty(new StructureLimits(Content).Overloaded(world, beam));
    }

    [Fact]
    public void A_long_plank_beam_breaks_off_at_its_root_and_the_post_stands()
    {
        var (world, y) = Scene();
        var beam = Cantilever(world, y, 12, Planks);
        var pieces = new StructureLimits(Content).Overloaded(world, beam);
        var piece = Assert.Single(pieces);
        Assert.Equal(beam.ToHashSet(), piece.Select(c => c.Pos).ToHashSet());
    }

    [Fact]
    public void Stone_reaches_less_far_than_planks()
    {
        var (planksWorld, y) = Scene();
        var limits = new StructureLimits(Content);
        Assert.Empty(limits.Overloaded(planksWorld, Cantilever(planksWorld, y, 5, Planks)));
        var (stoneWorld, y2) = Scene();
        Assert.NotEmpty(limits.Overloaded(stoneWorld, Cantilever(stoneWorld, y2, 5, Cobble)));
    }

    [Fact]
    public void A_load_on_the_end_of_a_beam_that_held_breaks_it()
    {
        var (world, y) = Scene();
        var limits = new StructureLimits(Content);
        var beam = Cantilever(world, y, 4, Planks);
        Assert.Empty(limits.Overloaded(world, beam));
        var end = beam[^1];
        var load = new List<BlockPos>();
        for (var i = 1; i <= 4; i++)
        {
            var p = end with { Y = end.Y + i };
            world.SetBlock(p, Cobble);
            load.Add(p);
        }
        Assert.NotEmpty(limits.Overloaded(world, load));
    }

    [Fact]
    public void A_post_carries_weight_straight_down_however_tall()
    {
        var (world, y) = Scene();
        var post = new List<BlockPos>();
        for (var i = 1; i <= 40; i++)
        {
            var p = new BlockPos(0, y + i, 0);
            world.SetBlock(p, Cobble);
            post.Add(p);
        }
        Assert.Empty(new StructureLimits(Content).Overloaded(world, post));
    }

    [Fact]
    public void A_stone_hanging_from_a_plank_ceiling_pulls_it_off_past_the_tension_limit()
    {
        var (world, y) = Scene();
        var limits = new StructureLimits(Content);
        // A plank one out from the pad's side, and a column of stone hanging under it.
        var hook = new BlockPos(1, y, 0);
        world.SetBlock(hook, Planks);
        var hanging = new List<BlockPos>();
        for (var i = 1; i <= 8; i++)
        {
            var p = hook with { Y = hook.Y - i };
            world.SetBlock(p, Cobble);
            hanging.Add(p);
        }
        Assert.NotEmpty(limits.Overloaded(world, hanging));
    }

    [Fact]
    public void Natural_ground_is_never_checked()
    {
        var (world, y) = Scene();
        var cells = new List<BlockPos>();
        for (var x = 1; x <= 20; x++)
        {
            var p = new BlockPos(x, y, 0);
            world.SetBlock(p, Stone, worked: false);
            cells.Add(p);
        }
        Assert.Empty(new StructureLimits(Content).Overloaded(world, cells));
    }
}
