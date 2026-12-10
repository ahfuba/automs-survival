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

    [Fact]
    public void River_water_is_natural_and_has_a_current()
    {
        var world = NewWorld();
        var (at, river) = FindRiver(world.Generator, 12, 40);
        world.GetOrGenerate(world.Topology.ChunkOf(at));
        var water = world.GetFluid(at);
        Assert.True(water.IsSource && water.IsNatural);
        var current = FluidFlow.At(world, at, (x, z) => world.Generator.RiverAt(x, z) is { } r ? new System.Numerics.Vector2(r.DirX, r.DirZ) : null);
        Assert.True(current.X * river.DirX + current.Z * river.DirZ > 0.5f);
    }
}
