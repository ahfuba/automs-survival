using Automs.Core.Content;

namespace Automs.Core.Physics;

/// <summary>What a material creaks or grinds like under load.</summary>
public enum StressSound { None, WoodCreak, StoneGrind }

/// <summary>
/// How a material behaves physically: how heavy it is, how it slides and lands, how much a hit or
/// a pull takes to break it, how it sounds, and (for systems still to come) how it burns and
/// conducts. Blocks point at one; many blocks share one (stone, cobblestone and deepslate are all
/// stone).
/// </summary>
/// <remarks>
/// The numbers are tuned for how the game feels, not taken from real physics: a block weighs
/// tens of kilograms, not the real tonne of a cubic meter of rock, so bodies stay lively.
/// A new parameter is one property with a default here, so every material has a value for it.
/// </remarks>
public sealed record PhysicsMaterial
{
    // ── Moving bodies ────────────────────────────────────────────────────────

    /// <summary>Kilograms per block.</summary>
    public float Density { get; init; } = 60f;

    /// <summary>Sliding friction (0 = ice, 1 = grippy).</summary>
    public float Friction { get; init; } = 0.9f;

    /// <summary>How much it bounces (0 = dead stop, 1 = no loss).</summary>
    public float Bounce { get; init; } = 0.03f;

    // ── Impacts ──────────────────────────────────────────────────────────────

    /// <summary>Hits slower than this (m/s into the surface) do this material no harm.</summary>
    public float ImpactThreshold { get; init; } = 10f;

    /// <summary>
    /// How much hit, beyond <see cref="ImpactThreshold"/>, a block takes in all before it breaks
    /// (m/s, summed over hits). Infinite for unbreakable blocks.
    /// </summary>
    public float Toughness { get; init; } = 4f;

    /// <summary>How far, in blocks, a hit's damage spreads around where it landed.</summary>
    public float Spread { get; init; } = 1f;

    /// <summary>Breaks into nothing when broken by a hit (leaves), rather than dropping.</summary>
    public bool Shatters { get; init; }

    /// <summary>How big its debris bursts are, relative to a normal block.</summary>
    public float DebrisScale { get; init; } = 1f;

    /// <summary>What it sounds like underfoot and when hit. A block can override it.</summary>
    public BlockSound Sound { get; init; } = BlockSound.Generic;

    // ── Standing builds (see World.StructureLimits) ─────────────────────────

    /// <summary>
    /// How much bending a sideways joint takes, in kilogram-metres: the weight reaching out past
    /// it times how far out its middle is. Sets how far a beam of it reaches out bare (about
    /// √(2 × Bending ÷ Density) blocks) and how much its end carries.
    /// </summary>
    public float Bending { get; init; } = 800f;

    /// <summary>How much weight (kilograms) a block of it holds hanging underneath.</summary>
    public float Tension { get; init; } = 600f;

    // ── Structural stress ────────────────────────────────────────────────────

    /// <summary>How much bending or pulling a joint between two blocks of this material takes before it snaps.</summary>
    public float Strength { get; init; } = 20f;

    /// <summary>How much twisting a joint takes before it snaps.</summary>
    public float TorsionResistance { get; init; } = 15f;

    /// <summary>0 = creaks and bends a long time before giving way (wood); 1 = snaps with little warning (stone).</summary>
    public float Brittleness { get; init; } = 0.5f;

    /// <summary>What it sounds like under load.</summary>
    public StressSound StressSound { get; init; } = StressSound.None;

    // ── Heat, fire, electricity, water (for systems still to come) ───────────

    /// <summary>How much fuel it is: how long and hot it burns (0 = doesn't burn).</summary>
    public float Flammability { get; init; }

    /// <summary>How easily it catches fire (0 = never, 1 = at a spark).</summary>
    public float Ignitability { get; init; }

    /// <summary>How well it passes heat on (roughly W/m·K).</summary>
    public float ThermalConductivity { get; init; } = 1f;

    /// <summary>How well it carries current (0 = insulator, 1 = metal).</summary>
    public float ElectricalConductivity { get; init; }

    /// <summary>How much heat it soaks up before warming (roughly kJ/kg·K).</summary>
    public float HeatCapacity { get; init; } = 1f;

    /// <summary>How well it floats: lift in water against its own weight (above 1 floats).</summary>
    public float Buoyancy { get; init; } = 0.5f;

    public bool IsUnbreakable => float.IsPositiveInfinity(Toughness);
}
