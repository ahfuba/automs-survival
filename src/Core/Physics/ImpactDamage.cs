namespace Automs.Core.Physics;

/// <summary>
/// How a hit damages blocks: the rules shared by block bodies and the world they land on.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A hit is a speed (m/s): how sharply a cell was stopped against what it touched.</item>
/// <item>What it hit matters: soft or light things hardly hurt dense ones (<see cref="Severity"/>),
/// so leaves never dent stone, while a stone block lands on dirt with all its force.</item>
/// <item>Past a block's <see cref="PhysicsMaterial.ImpactThreshold"/>, the rest of the hit is
/// damage. It adds up over hits, and the block breaks once it has taken more than its
/// <see cref="PhysicsMaterial.Toughness"/>: a hard landing cracks it, a second one breaks it.</item>
/// <item>Damage spreads like a crater, to blocks within the hit block's
/// <see cref="PhysicsMaterial.Spread"/>, fading with distance (<see cref="Around"/>).</item>
/// </list>
/// </remarks>
public static class ImpactDamage
{
    /// <summary>
    /// How much of a hit reaches <paramref name="target"/> when <paramref name="hitter"/> strikes
    /// it (0–1): all of it from anything at least as dense, less from lighter stuff (the square
    /// root of the density ratio).
    /// </summary>
    public static float Severity(PhysicsMaterial hitter, PhysicsMaterial target) =>
        target.Density <= 0 ? 1f : MathF.Sqrt(Math.Clamp(hitter.Density / target.Density, 0f, 1f));

    /// <summary>
    /// The damage a hit of <paramref name="hit"/> (m/s, already scaled by <see cref="Severity"/>)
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
