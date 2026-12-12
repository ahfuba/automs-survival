using Automs.Core.Health;

namespace Automs.Core.Tests;

public class BodyHealthTests
{
    private static int Part(string id) => BodyPlan.Humanoid.IndexOf(id);

    [Fact]
    public void Short_falls_are_safe_long_ones_break_legs_and_kill()
    {
        var body = new BodyHealth(BodyPlan.Humanoid);
        body.Fall(3);
        Assert.Equal(30, body.Health(Part("left_lower_leg")));

        body = new BodyHealth(BodyPlan.Humanoid);
        body.Fall(10);
        Assert.False(body.IsDead);
        Assert.True(body.Broken(Part("left_lower_leg")));
        Assert.False(body.CanSprint);

        body = new BodyHealth(BodyPlan.Humanoid);
        body.Fall(24);
        Assert.True(body.IsDead);
    }

    [Fact]
    public void Cutting_off_an_upper_arm_takes_the_forearm_and_bleeds()
    {
        var body = new BodyHealth(BodyPlan.Humanoid);
        var lost = body.Hurt(Part("right_upper_arm"), 50, DamageKind.Cut);
        Assert.Contains(Part("right_lower_arm"), lost);
        Assert.Equal(PartState.Severed, body.State(Part("right_upper_arm")));
        Assert.True(body.Bleeding > 0);
        Assert.False(body.IsDead);
        Assert.Equal(0.7f, body.WorkScale, 3); // the left arm, a little clumsier
        for (var i = 0; i < 600; i++)
            body.Tick(0.5f);
        Assert.False(body.IsDead); // it clots before too much is lost
        Assert.True(body.Lost(Part("right_lower_arm")));
    }

    [Fact]
    public void A_crushed_head_kills_and_respawn_restores()
    {
        var body = new BodyHealth(BodyPlan.Humanoid);
        body.Crush(500, 0.8f, 1f);
        Assert.True(body.IsDead);
        Assert.Equal(PartState.Crushed, body.State(Part("head")));
        body.Restore();
        Assert.False(body.IsDead);
        Assert.Equal(1f, body.MoveScale);
    }

    [Fact]
    public void Crushing_the_legs_leaves_you_crawling()
    {
        var body = new BodyHealth(BodyPlan.Humanoid);
        body.Crush(200, 0f, 0.36f);
        Assert.False(body.IsDead);
        Assert.Equal(0f, body.JumpScale);
        Assert.True(body.MoveScale < 0.3f);
    }

    [Fact]
    public void Bones_mend_and_bruises_heal()
    {
        var body = new BodyHealth(BodyPlan.Humanoid);
        body.Hurt(Part("left_upper_leg"), 20, DamageKind.Blunt);
        Assert.True(body.Broken(Part("left_upper_leg")));
        for (var i = 0; i < 1000; i++)
            body.Tick(0.5f);
        Assert.False(body.Broken(Part("left_upper_leg")));
        Assert.Equal(30, body.Health(Part("left_upper_leg")), 1);
    }

    [Fact]
    public void Snapshots_round_trip()
    {
        var body = new BodyHealth(BodyPlan.Humanoid);
        body.Hurt(Part("left_lower_arm"), 30, DamageKind.Cut);
        body.Fall(9);
        var copy = new BodyHealth(BodyPlan.Humanoid);
        copy.Apply(body.Encode());
        for (var i = 0; i < BodyPlan.Humanoid.Parts.Count; i++)
        {
            Assert.Equal(body.State(i), copy.State(i));
            Assert.Equal(body.Health(i), copy.Health(i), 0);
        }
    }

    [Fact]
    public void Blows_land_on_the_part_where_they_hit()
    {
        var plan = BodyPlan.Humanoid;
        Assert.Equal(Part("head"), plan.PartAt(0.95f, 0));
        Assert.Equal(Part("right_upper_arm"), plan.PartAt(0.7f, 0.9f));
        Assert.Equal(Part("left_lower_leg"), plan.PartAt(0.05f, -0.5f));
    }
}
