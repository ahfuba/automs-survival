namespace Automs.Core.Physics;

/// <summary>
/// How a hit damages blocks: the rules shared by block bodies, each other and the world they land on.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Two things meeting push on each other equally (<see cref="Exchange"/>): the blow is the
/// moving body's change of momentum at the contact, shared by its cells touching, and the same on
/// both sides. What it does to a cell is that blow over the cell's own mass: a stone block hits a
/// light glass pane far harder than the pane hits it, and leaves never dent stone. No cell is hit
/// harder than the speed the two met at.</item>
/// <item>The weaker side gives first: if the blow breaks it, the other feels only what that took,
/// so a stone dart punches through glass and flies on unharmed, and a boulder landing in dirt digs
/// in instead of smashing.</item>
/// <item>Past a block's <see cref="PhysicsMaterial.ImpactThreshold"/>, the rest of its hit is
/// damage. It adds up over hits, and the block breaks once it has taken more than its
/// <see cref="PhysicsMaterial.Toughness"/>: a hard landing cracks it, a second one breaks it.</item>
/// <item>Damage spreads like a crater, to blocks within the hit block's
/// <see cref="PhysicsMaterial.Spread"/>, fading with distance (<see cref="Around"/>).</item>
/// </list>
/// </remarks>
public static class ImpactDamage
{
    /// <summary>One side of a contact: the cell's material, its mass (kg) and the damage it has taken so far.</summary>
    public readonly record struct Side(PhysicsMaterial Material, float CellMass, float Damage = 0)
    {
        /// <summary>The blow (N·s) that breaks this cell: enough to push its hit past its threshold and the toughness it has left.</summary>
        public float BreakingBlow =>
            float.IsPositiveInfinity(Material.Toughness) ? float.PositiveInfinity
                : CellMass * (Material.ImpactThreshold + Math.Max(0f, Material.Toughness - Damage));
    }

    /// <summary>
    /// A contact between a cell of body A and a cell of B (another body, or the ground: then
    /// <paramref name="massB"/> is infinite). <paramref name="change"/> is how sharply A's cell
    /// was stopped (m/s); <paramref name="touching"/>, how many of A's cells touch B this step
    /// (they share the blow). Returns the hit each cell takes (m/s, to measure against its threshold).
    /// </summary>
    public static (float A, float B) Exchange(float massA, float massB, float change, int touching, Side a, Side b)
    {
        if (change <= 0 || massA <= 0)
            return (0, 0);
        // Momentum: A's change of speed is the blow over its mass, and they met at the speed
        // that, shared out between both masses, makes that change.
        var closing = float.IsPositiveInfinity(massB) ? change : change * (1 + massA / massB);
        var blow = massA * change / Math.Max(1, touching);
        float HitOf(Side side, float onIt) => Math.Min(closing, onIt / Math.Max(side.CellMass, 0.01f));
        var hitA = HitOf(a, blow);
        var hitB = HitOf(b, blow);
        // Integrity: if the weaker breaks, the stronger feels only what breaking it took.
        var aWeaker = a.BreakingBlow <= b.BreakingBlow;
        var (weak, weakHit) = aWeaker ? (a, hitA) : (b, hitB);
        if (Breaks(Damage(weakHit, weak.Material) + weak.Damage, weak.Material))
        {
            if (aWeaker)
                hitB = Math.Min(hitB, HitOf(b, a.BreakingBlow));
            else
                hitA = Math.Min(hitA, HitOf(a, b.BreakingBlow));
        }
        return (hitA, hitB);
    }

    /// <summary>
    /// The damage a hit of <paramref name="hit"/> (m/s, see <see cref="Exchange"/>)
    /// does a block of <paramref name="material"/> that gets <paramref name="share"/> of it (1 where it landed).
    /// </summary>
    public static float Damage(float hit, PhysicsMaterial material, float share = 1f) =>
        Math.Max(0f, hit - material.ImpactThreshold) * share;

    /// <summary>Whether a block that has taken <paramref name="damage"/> in all is broken.</summary>
    public static bool Breaks(float damage, PhysicsMaterial material) => damage > material.Toughness;

    /// <summary>
    /// The cells a hit's damage reaches, as offsets from where it landed, with the share each
    /// gets: all of it there, fading to nothing just past <paramref name="spread"/> blocks
    /// (centre to centre). Spread under 1 keeps it to the one block.
    /// </summary>
    public static IReadOnlyList<(int X, int Y, int Z, float Share)> Around(float spread)
    {
        var key = (int)MathF.Round(Math.Clamp(spread, 0f, MaxSpread) * 100);
        lock (Cache)
        {
            if (Cache.TryGetValue(key, out var known))
                return known;
            var s = key / 100f;
            var reach = (int)MathF.Floor(s);
            var cells = new List<(int, int, int, float)>();
            for (var z = -reach; z <= reach; z++)
            for (var y = -reach; y <= reach; y++)
            for (var x = -reach; x <= reach; x++)
            {
                var d = MathF.Sqrt(x * x + y * y + z * z);
                if (d <= s)
                    cells.Add((x, y, z, 1f - d / (s + 1f)));
            }
            cells.Sort((a, b) => b.Item4.CompareTo(a.Item4)); // where it landed first
            return Cache[key] = cells;
        }
    }

    /// <summary>The farthest a hit's damage is taken to spread, in blocks (keeps a bad value cheap).</summary>
    public const float MaxSpread = 4f;

    private static readonly Dictionary<int, IReadOnlyList<(int, int, int, float)>> Cache = [];
}
