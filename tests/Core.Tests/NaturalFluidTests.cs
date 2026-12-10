using Automs.Core.Content;
using Automs.Core.Fluids;
using Automs.Core.World;
using Automs.Core.World.Generation;

namespace Automs.Core.Tests;

public class NaturalFluidTests
{
    private static readonly GameContent Content = GameContent.CreateBase();

    [Theory]
    [InlineData("brine")]
    [InlineData("mud")]
    [InlineData("hot_spring_water")]
    public void Lakes_of_each_kind_are_generated(string name)
    {
        var settings = new WorldSettings { Seed = 20261202 };
        var g = new TerrainGenerator(settings, Content);
        var type = Content.FluidId(Ids.ResourceId.Base(name));
        for (var z = -12000; z < 12000; z += 128)
        for (var x = -12000; x < 12000; x += 128)
        {
            var y = g.SurfaceHeight(x, z) + 1;
            if (y > settings.SeaLevel + 1 && g.FluidAt(x, y, z) is { Type: var t } f && t == type)
            {
                Assert.True(f.IsSource && f.IsNatural);
                return;
            }
        }
        Assert.Fail($"no {name} lake found");
    }

    [Fact]
    public void Oil_pools_in_deep_caves()
    {
        var settings = new WorldSettings { Seed = 20261202 };
        var g = new TerrainGenerator(settings, Content);
        var oil = Content.FluidId(BaseFluids.OilId);
        var found = 0;
        for (var z = -800; z < 800; z += 8)
        for (var x = -800; x < 800; x += 8)
        for (var y = settings.MinY + 20; y < settings.MinY + 80; y += 2)
            if (g.FluidAt(x, y, z).Type == oil)
                found++;
        Assert.True(found > 20, $"only {found} oil cells");
    }
}
