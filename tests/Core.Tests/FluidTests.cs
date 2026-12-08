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

    private static long Total(VoxelWorld world, byte type, int y0, int y1, int r = 12)
    {
        long sum = 0;
        for (var y = y0; y <= y1; y++)
        for (var z = -r; z <= r; z++)
        for (var x = -r; x <= r; x++)
        {
            var f = world.GetFluid(new BlockPos(x, y, z));
            if (f.Type == type)
                sum += f.Amount;
        }
        return sum;
    }

    private static void Run(FluidSimulation sim, int steps)
    {
        for (var i = 0; i < steps; i++)
            sim.Step();
    }

    [Fact]
    public void Water_falls_and_lands()
    {
        var (world, sim) = Sky();
        Tray(world, 320, 1);
        sim.Pour(new BlockPos(0, 330, 0), Water, Fluid.Full);
        Run(sim, 20);
        Assert.Equal(Fluid.Full, world.GetFluid(new BlockPos(0, 321, 0)).Amount);
        Assert.True(world.GetFluid(new BlockPos(0, 330, 0)).IsEmpty);
    }

    [Fact]
    public void Water_levels_out_in_a_tray_and_keeps_its_volume()
    {
        var (world, sim) = Sky();
        Tray(world, 320, 4);
        for (var i = 0; i < 4; i++)
            sim.Pour(new BlockPos(0, 321 + i, 0), Water, Fluid.Full);
        Run(sim, 300);
        Assert.Equal(4 * Fluid.Full, Total(world, Water, 321, 326));
        for (var x = 0; x < 4; x++)
        for (var z = 0; z < 4; z++)
            Assert.InRange(world.GetFluid(new BlockPos(x, 321, z)).Amount, 200, 300);
        Assert.Equal(0, sim.ActiveCount); // and then sleeps
    }

    [Fact]
    public void A_thin_film_stays_a_puddle_and_dries_up()
    {
        var (world, sim) = Sky();
        Tray(world, 320, 8, wall: 0);
        sim.Pour(new BlockPos(3, 321, 3), Water, 30);
        Run(sim, 20);
        Assert.InRange(world.GetFluid(new BlockPos(3, 321, 3)).Amount, 27, 30);
        Run(sim, 15 * 31);
        Assert.True(world.GetFluid(new BlockPos(3, 321, 3)).IsEmpty);
    }

    [Fact]
    public void Water_runs_off_an_edge()
    {
        var (world, sim) = Sky();
        // A one-cell ledge with nothing around it: everything ends up below the ledge's level.
        world.SetBlock(new BlockPos(0, 320, 0), Glass);
        sim.Pour(new BlockPos(0, 321, 0), Water, Fluid.Full);
        Run(sim, 60);
        Assert.True(world.GetFluid(new BlockPos(0, 321, 0)).Amount < 40);
        Assert.True(Total(world, Water, 304, 320) > 900);
    }

    [Fact]
    public void Digging_a_wall_lets_water_out_and_a_block_pushes_it_aside()
    {
        var (world, sim) = Sky();
        Tray(world, 320, 2);
        sim.Pour(new BlockPos(0, 321, 0), Water, Fluid.Full);
        sim.Pour(new BlockPos(1, 321, 0), Water, Fluid.Full);
        Run(sim, 100);
        Assert.Equal(0, sim.ActiveCount);

        world.SetBlock(new BlockPos(2, 321, 0), GameContent.Air); // dig the wall
        Run(sim, 30);
        Assert.True(Total(world, Water, 321, 321, 1) < 2 * Fluid.Full);
        Assert.InRange(Total(world, Water, 304, 330), 2 * Fluid.Full - 30, 2 * Fluid.Full); // puddles dry a little

        var before = Total(world, Water, 304, 330);
        var full = new BlockPos(0, 321, 1);
        var there = world.GetFluid(full);
        world.SetBlock(full, Glass);
        Assert.True(world.GetFluid(full).IsEmpty);
        Run(sim, 2);
        Assert.InRange(Total(world, Water, 304, 330), before - 5, before);
        Assert.True(there.Amount > 0);
    }

    [Fact]
    public void Lava_meeting_water_sets_into_rock()
    {
        var (world, sim) = Sky();
        Tray(world, 320, 4);
        sim.Pour(new BlockPos(0, 321, 0), Lava, Fluid.Full);
        sim.Pour(new BlockPos(1, 321, 0), Water, Fluid.Full);
        Run(sim, 2);
        Assert.Equal(Content.BlockId(BaseBlocks.BasaltId), world.GetBlock(new BlockPos(0, 321, 0)));
        Assert.True(world.GetFluid(new BlockPos(0, 321, 0)).IsEmpty);
    }

    [Fact]
    public void Lava_is_slow()
    {
        var (world, sim) = Sky();
        Tray(world, 320, 6);
        sim.Pour(new BlockPos(0, 321, 0), Lava, Fluid.Full);
        Run(sim, 5);
        Assert.Equal(Fluid.Full, world.GetFluid(new BlockPos(0, 321, 0)).Amount);
        Run(sim, 60);
        Assert.True(world.GetFluid(new BlockPos(0, 321, 0)).Amount < Fluid.Full);
        Assert.Equal(Fluid.Full, Total(world, Lava, 321, 322));
    }

    [Fact]
    public void Take_fills_a_bucket_from_the_nearest_cells()
    {
        var (world, sim) = Sky();
        Tray(world, 320, 4);
        for (var i = 0; i < 3; i++)
            sim.Pour(new BlockPos(0, 321 + i, 0), Water, Fluid.Full);
        Run(sim, 300);
        var (type, taken) = sim.Take(new BlockPos(1, 321, 1), Fluid.Full);
        Assert.Equal(Water, type);
        Assert.Equal(Fluid.Full, taken);
        Assert.Equal(2 * Fluid.Full, Total(world, Water, 321, 325));
    }

    [Fact]
    public void The_sea_is_generated_and_refills()
    {
        var settings = new WorldSettings { Seed = 20261202 };
        var generator = new TerrainGenerator(settings, Content);
        // Find sea: a column whose ground is well below sea level.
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
        Assert.Equal(new Fluid(Fluid.Of(Water, Fluid.Full).Packed), world.GetFluid(p));
        var sim = new FluidSimulation(world);
        sim.Take(p, Fluid.Full);
        Run(sim, 20);
        Assert.Equal(Fluid.Full, world.GetFluid(p).Amount);
    }

    [Fact]
    public void Fluids_are_saved_with_their_chunk()
    {
        var (world, sim) = Sky();
        Tray(world, 320, 3);
        sim.Pour(new BlockPos(0, 321, 0), Water, 700);
        sim.Pour(new BlockPos(2, 321, 2), Lava, 300);
        var chunk = world.GetOrGenerate(world.Topology.ChunkOf(new BlockPos(0, 321, 0)));
        var decoded = Automs.Core.Saving.ChunkCodec.Decode(Automs.Core.Saving.ChunkCodec.Encode(chunk, Content), chunk.Pos, 16, Content, out _);
        Assert.Equal(chunk.Fluids, decoded.Fluids);
        Assert.Equal(chunk.Cells, decoded.Cells);
    }
}
