using Automs.Core.Content;
using Automs.Core.Fluids;
using Automs.Core.World;
using Automs.Core.World.Generation;

namespace Automs.Core.Tests;

public class FluidTests
{
    private static readonly GameContent Content = GameContent.CreateBase();
    private static readonly byte Water = Content.FluidId(BaseFluids.WaterId);
    private static readonly byte Lava = Content.FluidId(BaseFluids.LavaId);
    private static readonly ushort Glass = Content.BlockId(BaseBlocks.GlassId);

    /// <summary>A world with the sky around (0, 320, 0) loaded: all air, no sea.</summary>
    private static (VoxelWorld World, FluidSimulation Sim) Sky()
    {
        var settings = new WorldSettings { Seed = 5 };
        var world = new VoxelWorld(new WorldTopology(settings), Content, new TerrainGenerator(settings, Content));
        for (var cy = 19; cy <= 21; cy++)
        for (var cz = -1; cz <= 1; cz++)
        for (var cx = -1; cx <= 1; cx++)
            world.GetOrGenerate(new ChunkPos(cx, cy, cz));
        return (world, new FluidSimulation(world));
    }

    /// <summary>A glass tray: floor at y, walls one high, inside x and z from 0 to size-1.</summary>
    private static void Tray(VoxelWorld world, int y, int size, int wall = 1)
    {
        for (var x = -1; x <= size; x++)
        for (var z = -1; z <= size; z++)
        {
            world.SetBlock(new BlockPos(x, y, z), Glass);
            if (x < 0 || z < 0 || x >= size || z >= size)
                for (var h = 1; h <= wall; h++)
                    world.SetBlock(new BlockPos(x, y + h, z), Glass);
        }
    }

    /// <summary>Source blocks of a liquid in a box.</summary>
    private static long Total(VoxelWorld world, byte type, int y0, int y1, int r = 12)
    {
        long sum = 0;
        for (var y = y0; y <= y1; y++)
        for (var z = -r; z <= r; z++)
        for (var x = -r; x <= r; x++)
        {
            var f = world.GetFluid(new BlockPos(x, y, z));
            if (f.Type == type)
                sum += f.IsSource ? 1 : 0;
        }
        return sum;
    }

    private static void Run(FluidSimulation sim, int steps)
    {
        for (var i = 0; i < steps; i++)
            sim.Step();
    }

    [Fact]
    public void Water_falls_and_spreads_seven_blocks_on_the_floor()
    {
        var (world, sim) = Sky();
        Tray(world, 320, 20, wall: 0);
        world.SetBlock(new BlockPos(10, 320, 10), Glass);
        sim.Pour(new BlockPos(10, 326, 10), Water, Fluid.Full);
        Run(sim, 200);
        // It fell (the source too: placed water doesn't hang) and spread round where it landed.
        var source = new BlockPos(10, 321, 10);
        Assert.True(world.GetFluid(source).IsSource);
        Assert.Equal(7, world.GetFluid(new BlockPos(11, 321, 10)).FlowLevel);
        Assert.Equal(1, world.GetFluid(new BlockPos(17, 321, 10)).FlowLevel);
        Assert.True(world.GetFluid(new BlockPos(18, 321, 10)).IsEmpty);
        Assert.Equal(1, Total(world, Water, 320, 330, 20));
    }

    [Fact]
    public void Placed_water_is_finite_and_the_flow_dries_up_when_taken()
    {
        var (world, sim) = Sky();
        Tray(world, 320, 9);
        sim.Pour(new BlockPos(4, 321, 4), Water, Fluid.Full);
        sim.Pour(new BlockPos(5, 321, 4), Water, Fluid.Full);
        Run(sim, 200);
        // Two placed sources make no third (only natural water does that).
        Assert.Equal(2, Total(world, Water, 321, 322));
        Assert.Equal(Water, sim.Take(new BlockPos(4, 321, 4), Fluid.Full).Type);
        Assert.Equal(Water, sim.Take(new BlockPos(5, 321, 4), Fluid.Full).Type);
        Run(sim, 200);
        for (var x = 0; x < 9; x++)
        for (var z = 0; z < 9; z++)
            Assert.True(world.GetFluid(new BlockPos(x, 321, z)).IsEmpty);
    }

    [Fact]
    public void Flowing_water_cant_be_scooped_up()
    {
        var (world, sim) = Sky();
        Tray(world, 320, 9);
        sim.Pour(new BlockPos(4, 321, 4), Water, Fluid.Full);
        Run(sim, 100);
        Assert.Equal(0, sim.Take(new BlockPos(7, 322, 4), Fluid.Full).Taken);
    }

    [Fact]
    public void Flow_heads_for_the_nearest_drop()
    {
        var (world, sim) = Sky();
        Tray(world, 320, 12, wall: 0);
        world.SetBlock(new BlockPos(9, 320, 5), 0); // a hole three blocks east
        sim.Pour(new BlockPos(6, 321, 5), Water, Fluid.Full);
        Run(sim, 200);
        Assert.False(world.GetFluid(new BlockPos(7, 321, 5)).IsEmpty);
        Assert.True(world.GetFluid(new BlockPos(5, 321, 5)).IsEmpty);
        Assert.True(world.GetFluid(new BlockPos(9, 320, 5)).IsFalling);
    }

    [Fact]
    public void Placed_water_finds_its_level_in_a_u_bend()
    {
        var (world, sim) = Sky();
        // A U of glass: two shafts (x 0 and x 4), joined along the bottom at y 321.
        for (var x = -1; x <= 5; x++)
        for (var y = 320; y <= 330; y++)
        for (var z = -1; z <= 1; z++)
        {
            var inside = z == 0 && (y == 321 && x >= 0 && x <= 4 || y > 321 && (x == 0 || x == 4));
            if (!inside)
                world.SetBlock(new BlockPos(x, y, z), Glass);
        }
        for (var x = 1; x <= 4; x++)
            world.SetBlock(new BlockPos(x, 320, 0), Glass);
        // Fill the left shaft and the bottom; the right shaft starts dry.
        for (var x = 0; x <= 4; x++)
            sim.Pour(new BlockPos(x, 321, 0), Water, Fluid.Full);
        for (var y = 322; y <= 327; y++)
            sim.Pour(new BlockPos(0, y, 0), Water, Fluid.Full);
        Run(sim, 2000);
        // Eleven sources: the bottom (5) and three up each side.
        Assert.Equal(11, Total(world, Water, 320, 330, 6));
        Assert.True(world.GetFluid(new BlockPos(4, 324, 0)).IsSource);
        Assert.True(world.GetFluid(new BlockPos(0, 324, 0)).IsSource);
        Assert.False(world.GetFluid(new BlockPos(0, 325, 0)).IsSource);
    }

    [Fact]
    public void Lava_meeting_water_sets_into_rock()
    {
        var (world, sim) = Sky();
        Tray(world, 320, 5);
        sim.Pour(new BlockPos(0, 321, 0), Lava, Fluid.Full);
        sim.Pour(new BlockPos(1, 321, 0), Water, Fluid.Full);
        Run(sim, 100);
        Assert.Equal(Content.BlockId(BaseBlocks.BasaltId), world.GetBlock(new BlockPos(0, 321, 0)));
    }

    [Fact]
    public void Lava_is_slow_and_short()
    {
        var (world, sim) = Sky();
        Tray(world, 320, 12, wall: 0);
        sim.Pour(new BlockPos(5, 321, 5), Lava, Fluid.Full);
        Run(sim, 15);
        Assert.True(world.GetFluid(new BlockPos(6, 321, 5)).IsEmpty);
        Run(sim, 400);
        Assert.False(world.GetFluid(new BlockPos(8, 321, 5)).IsEmpty);
        Assert.True(world.GetFluid(new BlockPos(9, 321, 5)).IsEmpty);
    }

    [Fact]
    public void Currents_run_down_the_flow_and_fall_in_waterfalls()
    {
        var (world, sim) = Sky();
        Tray(world, 320, 12, wall: 0);
        world.SetBlock(new BlockPos(5, 323, 5), Glass); // a ledge: the water pours off it
        sim.Pour(new BlockPos(5, 324, 5), Water, Fluid.Full);
        Run(sim, 200);
        Assert.True(world.GetFluid(new BlockPos(5, 324, 5)).IsSource);
        Assert.True(FluidFlow.At(world, new BlockPos(6, 322, 5)).Y < 0);
        Assert.True(FluidFlow.At(world, new BlockPos(8, 321, 5)).X > 0);
        Assert.True(FluidFlow.At(world, new BlockPos(5, 321, 2)).Z < 0);
    }

    private static (VoxelWorld World, BlockPos Sea) SeaWorld()
    {
        var settings = new WorldSettings { Seed = 20261202 };
        var generator = new TerrainGenerator(settings, Content);
        BlockPos? sea = null;
        for (var x = 0; x < 4000 && sea is null; x += 16)
        for (var z = 0; z < 4000 && sea is null; z += 64)
            if (generator.SurfaceHeight(x, z) < settings.SeaLevel - 3)
                sea = new BlockPos(x, settings.SeaLevel, z);
        Assert.NotNull(sea);
        var world = new VoxelWorld(new WorldTopology(settings), Content, generator);
        var p = sea.Value;
        for (var cy = -1; cy <= 0; cy++)
        for (var cz = -1; cz <= 1; cz++)
        for (var cx = -1; cx <= 1; cx++)
            world.GetOrGenerate(new ChunkPos(Math.DivRem(p.X, 16).Quotient + cx, cy, Math.DivRem(p.Z, 16).Quotient + cz));
        return (world, p);
    }

    [Fact]
    public void The_sea_is_natural_and_never_runs_out()
    {
        var (world, p) = SeaWorld();
        Assert.Equal(Fluid.Source(Water, natural: true), world.GetFluid(p));
        var sim = new FluidSimulation(world);
        for (var i = 0; i < 5; i++)
            Assert.Equal(Fluid.Full, sim.Take(p, Fluid.Full).Taken);
        Run(sim, 20);
        Assert.Equal(Fluid.Source(Water, natural: true), world.GetFluid(p));
    }

    [Fact]
    public void Fluids_are_saved_with_their_chunk()
    {
        var (world, sim) = Sky();
        Tray(world, 320, 3);
        sim.Pour(new BlockPos(0, 321, 0), Water, Fluid.Full);
        sim.Pour(new BlockPos(2, 321, 2), Lava, Fluid.Full);
        Run(sim, 30);
        var chunk = world.GetOrGenerate(world.Topology.ChunkOf(new BlockPos(0, 321, 0)));
        var decoded = Automs.Core.Saving.ChunkCodec.Decode(Automs.Core.Saving.ChunkCodec.Encode(chunk, Content), chunk.Pos, 16, Content, out _);
        Assert.Equal(chunk.Fluids, decoded.Fluids);
        Assert.Equal(chunk.Cells, decoded.Cells);
    }
}
