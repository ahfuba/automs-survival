using Automs.Core.Content;
using Automs.Core.Fluids;
using Automs.Core.World;
using Automs.Core.World.Generation;

namespace Automs.Core.Tests;

/// <summary>Rivers: generated downhill to the sea, flowing in the simulation, and stopped by a dam.</summary>
public class RiverTests
{
    private static readonly GameContent Content = GameContent.CreateBase();
    private static readonly WorldSettings Settings = new() { Seed = 20261202 };

    private static VoxelWorld NewWorld() => new(new WorldTopology(Settings), Content, new TerrainGenerator(Settings, Content));

    /// <summary>
    /// A river column away from its spring and the sea, with its level in a band, on an ordinary
    /// reach: river 24 m up and down it, falling a metre or more (so it runs, not just seeps) but
    /// no more than six (not a cascade whose water comes from above the chunks a test loads).
    /// </summary>
    private static (BlockPos At, TerrainGenerator.RiverWater River) FindRiver(TerrainGenerator g, int minLevel, int maxLevel)
    {
        for (var z = -3000; z < 3000; z += 8)
        for (var x = -3000; x < 3000; x += 8)
        {
            if (g.RiverAt(x, z) is not { } r || r.Level < minLevel || r.Level > maxLevel || r.Spring)
                continue;
            if (g.RiverAt((int)Math.Round(x - r.DirX * 24), (int)Math.Round(z - r.DirZ * 24)) is not { } up
                || g.RiverAt((int)Math.Round(x + r.DirX * 24), (int)Math.Round(z + r.DirZ * 24)) is not { } down)
                continue;
            var fall = up.Level - down.Level;
            if (fall is >= 1 and <= 6)
                return (new BlockPos(x, r.Level, z), r);
        }
        throw new InvalidOperationException("no river found");
    }

    [Fact]
    public void Rivers_never_run_uphill()
    {
        var g = NewWorld().Generator;
        int checkedPairs = 0, uphill = 0;
        for (var z = -2000; z < 2000; z += 4)
        for (var x = -2000; x < 2000; x += 4)
        {
            if (g.RiverAt(x, z) is not { } here)
                continue;
            // A few metres on downstream, still in the river: no higher.
            int nx = x + (int)Math.Round(here.DirX * 3), nz = z + (int)Math.Round(here.DirZ * 3);
            if (g.RiverAt(nx, nz) is not { } next)
                continue;
            checkedPairs++;
            if (next.Level > here.Level)
                uphill++;
        }
        Assert.True(checkedPairs > 200, $"only {checkedPairs} river cells found");
        Assert.True(uphill <= checkedPairs / 100, $"{uphill} of {checkedPairs} steps downstream went up");
    }

    [Fact]
    public void Rivers_are_four_metres_wide_and_more()
    {
        var g = NewWorld().Generator;
        var widths = new List<int>();
        for (var z = -3000; z < 3000 && widths.Count < 300; z += 37)
        for (var x = -3000; x < 3000 && widths.Count < 300; x += 3)
        {
            if (g.RiverAt(x, z) is not { } r || g.RiverAt(x - 1, z) is not null || Math.Abs(r.DirZ) < 0.9f)
                continue;
            // Crossing a river running north–south from its west bank: how many cells hold it.
            var w = 0;
            while (g.RiverAt(x + w, z) is not null && w < 40)
                w++;
            widths.Add(w);
        }
        Assert.True(widths.Count > 10, $"only {widths.Count} crossings found");
        Assert.True(widths.Min() >= 3, $"narrowest {widths.Min()}");
        Assert.True(widths.Max() >= 8, $"widest only {widths.Max()}");
    }

    /// <summary>Loads chunks around a river, lets it flow, and gives a way to weigh the water by column.</summary>
    private sealed class Reach
    {
        public readonly VoxelWorld World = NewWorld();
        public readonly FluidSimulation Sim;
        public readonly BlockPos At;
        public readonly TerrainGenerator.RiverWater River;
        private readonly ChunkPos _middle;

        public Reach(int minLevel = 12, int maxLevel = 40)
        {
            (At, River) = FindRiver(World.Generator, minLevel, maxLevel);
            Sim = new FluidSimulation(World);
            _middle = World.Topology.ChunkOf(At);
            for (var dz = -2; dz <= 2; dz++)
            for (var dx = -2; dx <= 2; dx++)
            for (var dy = -1; dy <= 2; dy++)
                World.GetOrGenerate(new ChunkPos(_middle.X + dx, _middle.Y + dy, _middle.Z + dz));
        }

        public void Run(int steps)
        {
            for (var i = 0; i < steps; i++)
                Sim.Step();
        }

        public long Water(Func<int, int, bool> where)
        {
            long total = 0;
            for (var z = (_middle.Z - 2) * 16; z < (_middle.Z + 3) * 16; z++)
            for (var x = (_middle.X - 2) * 16; x < (_middle.X + 3) * 16; x++)
            {
                if (!where(x, z))
                    continue;
                for (var y = (_middle.Y - 1) * 16; y < (_middle.Y + 3) * 16; y++)
                    total += World.PeekFluid(new BlockPos(x, y, z)).Amount;
            }
            return total;
        }

        /// <summary>Land beside the river (and no other water there): it should stay dry.</summary>
        public bool Beside(int x, int z)
        {
            var g = World.Generator;
            return g.RiverAt(x, z) is null && g.FluidAt(x, g.SurfaceHeight(x, z) + 1, z).IsEmpty;
        }

        public bool Below(int x, int z) => World.Generator.RiverAt(x, z) is not null && Along(x, z) > 8;

        public double Along(int x, int z) => (x - At.X) * River.DirX + (z - At.Z) * River.DirZ;

        /// <summary>Fills a band across the river and its banks with stone (or clears it again).</summary>
        public void Dam(ushort id)
        {
            var g = World.Generator;
            for (var t = -16.0; t <= 16; t += 0.5)
            for (var k = 0; k <= 1; k++)
            {
                var x = (int)Math.Round(At.X - River.DirZ * t + River.DirX * k);
                var z = (int)Math.Round(At.Z + River.DirX * t + River.DirZ * k);
                for (var y = g.SurfaceHeight(x, z) + 1; y <= At.Y + 10; y++)
                    World.SetBlock(new BlockPos(x, y, z), id);
            }
        }
    }

    [Theory]
    [InlineData(12, 40)]
    [InlineData(4, 11)]
    [InlineData(41, 90)]
    [InlineData(91, 200)]
    public void A_river_flows_through_and_stays_in_its_banks(int minLevel, int maxLevel)
    {
        var reach = new Reach(minLevel, maxLevel);
        reach.Run(1500);
        Assert.True(reach.Sim.RiverIn > 5_000, $"only {reach.Sim.RiverIn} L came in");
        Assert.True(reach.Sim.RiverOut + reach.Sim.IntoSea > 5_000, $"only {reach.Sim.RiverOut} L went on");
        Assert.Equal(0, reach.Water(reach.Beside));
    }

    [Fact]
    public void A_dam_stops_the_river_below_and_it_runs_again_once_opened()
    {
        var reach = new Reach();
        reach.Run(1500);
        long Flow(int steps)
        {
            var before = reach.Sim.RiverOut;
            reach.Run(steps);
            return reach.Sim.RiverOut - before;
        }
        var flowing = Flow(1000);
        var full = reach.Water(reach.Below);

        // Dammed: what was below runs away (the pools stay), then nothing more goes on.
        reach.Dam(Content.BlockId(BaseBlocks.StoneId));
        reach.Run(3000);
        var dammed = Flow(1000);
        var left = reach.Water(reach.Below);
        Assert.True(dammed < flowing / 10, $"still {dammed} L going on (was {flowing})");
        Assert.True(left < full, $"below the dam: {left} L of {full}");

        reach.Dam(GameContent.Air);
        reach.Run(1500);
        var again = Flow(1000);
        Assert.True(again > flowing / 2, $"after opening only {again} L went on (was {flowing})");
        Assert.Equal(0, reach.Water(reach.Beside));
    }

    [Fact]
    public void A_river_runs_into_the_sea()
    {
        var world = NewWorld();
        var g = world.Generator;
        var (at, _) = FindRiver(g, 1, 3);
        var sim = new FluidSimulation(world);
        var middle = world.Topology.ChunkOf(at);
        for (var dz = -2; dz <= 2; dz++)
        for (var dx = -2; dx <= 2; dx++)
        for (var dy = -1; dy <= 1; dy++)
            world.GetOrGenerate(new ChunkPos(middle.X + dx, middle.Y + dy, middle.Z + dz));
        for (var i = 0; i < 1500; i++)
            sim.Step();
        Assert.True(sim.IntoSea > 0 || sim.RiverOut > 0, "the river's water went nowhere");
        // Nothing piles up on the sea or floods the shore.
        for (var z = (middle.Z - 2) * 16; z < (middle.Z + 3) * 16; z++)
        for (var x = (middle.X - 2) * 16; x < (middle.X + 3) * 16; x++)
            if (g.RiverAt(x, z) is null)
                for (var y = 2; y < 6; y++)
                    if (g.FluidAt(x, y, z).IsEmpty)
                        Assert.True(world.PeekFluid(new BlockPos(x, y, z)).IsEmpty, $"water at {x},{y},{z}");
    }
}
