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

    private static ImpactDamage.Side Cell(PhysicsMaterial m) => new(m, m.Density);

    [Fact]
    public void A_block_landing_on_the_same_stuff_both_take_the_landing_speed()
    {
        var stone = Cell(PhysicsMaterials.Stone);
        var (a, b) = ImpactDamage.Exchange(150, float.PositiveInfinity, 14, 1, stone, stone);
        Assert.Equal(14f, a, 3);
        Assert.Equal(14f, b, 3);
    }

    [Fact]
    public void Leaves_never_dent_stone()
    {
        var (leaves, stone) = ImpactDamage.Exchange(6, float.PositiveInfinity, 20, 1, Cell(PhysicsMaterials.Leaves), Cell(PhysicsMaterials.Stone));
        Assert.Equal(20f, leaves, 3);
        Assert.True(stone < 1f);
    }

    [Fact]
    public void Momentum_decides_how_fast_two_bodies_met()
    {
        // Two equal bodies meeting at 20 m/s each lose 10: they met at 20.
        var stone = Cell(PhysicsMaterials.Stone);
        var (a, b) = ImpactDamage.Exchange(150, 150, 10, 1, stone, stone);
        Assert.Equal(10f, a, 3); // the blow (1500 N·s) over the 150 kg cell
        Assert.Equal(10f, b, 3);
        // A light pebble stopped dead against a heavy body barely moved it: they met at about the pebble's speed.
        var (pebble, wall) = ImpactDamage.Exchange(150, 15000, 10, 1, stone, stone);
        Assert.Equal(10f, pebble, 3);
        Assert.Equal(10f, wall, 3);
    }

    [Fact]
    public void A_stone_dart_shatters_a_glass_pane_and_comes_through_unharmed()
    {
        var glass = Cell(PhysicsMaterials.Glass);
        var stone = Cell(PhysicsMaterials.Stone);
        // A 150 kg dart at 15 m/s into a 9-cell pane, stopping as if the two stuck together.
        var (dart, pane) = ImpactDamage.Exchange(150, 9 * glass.CellMass, 15 * 9 * glass.CellMass / (150 + 9 * glass.CellMass), 1, stone, glass);
        Assert.True(ImpactDamage.Breaks(ImpactDamage.Damage(pane, PhysicsMaterials.Glass), PhysicsMaterials.Glass));
        Assert.Equal(0f, ImpactDamage.Damage(dart, PhysicsMaterials.Stone));
    }

    [Fact]
    public void A_boulder_landing_in_dirt_digs_in_instead_of_breaking()
    {
        var (boulder, dirt) = ImpactDamage.Exchange(1200, float.PositiveInfinity, 21, 4, Cell(PhysicsMaterials.Stone), Cell(PhysicsMaterials.Dirt));
        Assert.True(ImpactDamage.Breaks(ImpactDamage.Damage(dirt, PhysicsMaterials.Dirt), PhysicsMaterials.Dirt));
        Assert.Equal(0f, ImpactDamage.Damage(boulder, PhysicsMaterials.Stone));
    }

    [Fact]
    public void Unbreakable_ground_never_gives_way()
    {
        var (stone, _) = ImpactDamage.Exchange(150, float.PositiveInfinity, 30, 1, Cell(PhysicsMaterials.Stone), Cell(PhysicsMaterials.Bedrock));
        Assert.Equal(30f, stone, 3);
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
