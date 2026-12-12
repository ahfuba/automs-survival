namespace Automs.Core.Health;

/// <summary>What a body part does, which decides what losing it costs.</summary>
public enum PartRole : byte { Head, Torso, Arm, Leg }

/// <summary>
/// One part of a body: its role, how much it takes (health points), whether losing it kills,
/// and where it is, as a fraction of the body's height (bottom to top) and side (−1 left, 0 middle, 1 right).
/// <see cref="Parent"/> is the part it hangs from (a lower arm from the upper arm): losing a part
/// loses everything hanging from it.
/// </summary>
public sealed record BodyPart(string Id, PartRole Role, float MaxHealth, bool Vital, float Bottom, float Top, int Side, int Parent = -1)
{
    /// <summary>Whether this part is the lower bone of a limb (a forearm or shin).</summary>
    public bool Lower => Parent >= 0 && Role is PartRole.Arm or PartRole.Leg;
}

/// <summary>
/// The parts of a kind of body and how much blood it holds. Data, so creatures can have their
/// own (four legs, no arms, six legs…); the player is <see cref="Humanoid"/>.
/// </summary>
public sealed class BodyPlan
{
    public BodyPlan(string id, IReadOnlyList<BodyPart> parts, float blood)
    {
        Id = id;
        Parts = parts;
        Blood = blood;
        for (var i = 0; i < parts.Count; i++)
            if (parts[i].Parent >= i)
                throw new ArgumentException($"Part {parts[i].Id} must come after its parent.");
    }

    public string Id { get; }
    public IReadOnlyList<BodyPart> Parts { get; }

    /// <summary>Litres of blood when whole; losing too much kills (see <see cref="BodyHealth"/>).</summary>
    public float Blood { get; }

    public int IndexOf(string id)
    {
        for (var i = 0; i < Parts.Count; i++)
            if (Parts[i].Id == id)
                return i;
        return -1;
    }

    /// <summary>
    /// The part at a height (a fraction of the body's height, 0 feet to 1 top) and side (−1 to 1,
    /// left to right): what a blow there hits. Arms win over the torso out at the sides.
    /// </summary>
    public int PartAt(float height, float side)
    {
        var best = -1;
        var bestScore = float.MaxValue;
        for (var i = 0; i < Parts.Count; i++)
        {
            var p = Parts[i];
            var dy = height < p.Bottom ? p.Bottom - height : height > p.Top ? height - p.Top : 0;
            var ds = Math.Abs(side - p.Side) * (p.Side == 0 && Math.Abs(side) > 0.6f ? 2f : 1f);
            var score = dy * 4 + ds;
            if (score < bestScore)
            {
                bestScore = score;
                best = i;
            }
        }
        return best;
    }

    /// <summary>
    /// A person: a head, two-boned torso, arms and legs. Heights for a 1.8 m body, like the
    /// player's. Losing the head or either half of the torso kills.
    /// </summary>
    public static readonly BodyPlan Humanoid = new("humanoid",
    [
        new("head", PartRole.Head, 25, Vital: true, 0.80f, 1.00f, 0),
        new("upper_torso", PartRole.Torso, 40, Vital: true, 0.56f, 0.80f, 0),
        new("lower_torso", PartRole.Torso, 40, Vital: true, 0.37f, 0.56f, 0, Parent: 1),
        new("left_upper_arm", PartRole.Arm, 20, Vital: false, 0.56f, 0.78f, -1, Parent: 1),
        new("left_lower_arm", PartRole.Arm, 18, Vital: false, 0.37f, 0.56f, -1, Parent: 3),
        new("right_upper_arm", PartRole.Arm, 20, Vital: false, 0.56f, 0.78f, 1, Parent: 1),
        new("right_lower_arm", PartRole.Arm, 18, Vital: false, 0.37f, 0.56f, 1, Parent: 5),
        new("left_upper_leg", PartRole.Leg, 30, Vital: false, 0.19f, 0.37f, -1, Parent: 2),
        new("left_lower_leg", PartRole.Leg, 30, Vital: false, 0.00f, 0.19f, -1, Parent: 7),
        new("right_upper_leg", PartRole.Leg, 30, Vital: false, 0.19f, 0.37f, 1, Parent: 2),
        new("right_lower_leg", PartRole.Leg, 30, Vital: false, 0.00f, 0.19f, 1, Parent: 9),
    ], blood: 5f);
}
