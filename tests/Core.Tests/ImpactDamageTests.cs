using Automs.Core.Physics;

namespace Automs.Core.Tests;

public sealed class ImpactDamageTests
{
    [Fact]
    public void A_hit_under_the_threshold_does_no_damage()
    {
        Assert.Equal(0f, ImpactDamage.Damage(PhysicsMaterials.Stone.ImpactThreshold - 1, PhysicsMaterials.Stone));
    }

    [Fact]
    public void Damage_adds_up_until_the_block_has_taken_more_than_its_toughness()
    {
        var stone = PhysicsMaterials.Stone;
        var hit = stone.ImpactThreshold + stone.Toughness * 0.6f;
        var damage = ImpactDamage.Damage(hit, stone);
        Assert.False(ImpactDamage.Breaks(damage, stone)); // one hard landing cracks it
        damage += ImpactDamage.Damage(hit, stone);
        Assert.True(ImpactDamage.Breaks(damage, stone)); // the second breaks it
    }

    [Fact]
    public void Light_things_hardly_hurt_dense_ones_and_dense_ones_hit_with_everything()
    {
        Assert.True(ImpactDamage.Severity(PhysicsMaterials.Leaves, PhysicsMaterials.Stone) < 0.25f);
        Assert.Equal(1f, ImpactDamage.Severity(PhysicsMaterials.Stone, PhysicsMaterials.Dirt));
        Assert.Equal(1f, ImpactDamage.Severity(PhysicsMaterials.Stone, PhysicsMaterials.Stone));
    }

    [Fact]
    public void Damage_spreads_to_neighbours_within_the_spread_and_fades()
    {
        var one = ImpactDamage.Around(1.2f);
        Assert.Equal((0, 0, 0, 1f), one[0]);
        Assert.Equal(7, one.Count); // the block and its six face neighbours (diagonals are 1.41 away)
        Assert.All(one.Skip(1), c => Assert.InRange(c.Share, 0.3f, 0.7f));
        Assert.Single(ImpactDamage.Around(0.8f)); // under one block: only where it landed
        Assert.Equal(19, ImpactDamage.Around(1.5f).Count); // and the edge diagonals
    }
}
