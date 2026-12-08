using Automs.Core.Ids;

namespace Automs.Core.Fluids;

/// <summary>
/// A liquid: how it moves and how it looks. Data, so mods can add their own. Amounts are
/// conserved: a cell holds 0 to <see cref="Fluid.Full"/> (a full cubic metre is 1000 L).
/// </summary>
public sealed class FluidType
{
    /// <summary>Moves once every this many fluid ticks: 1 for water, more for something thick like lava.</summary>
    public int FlowEvery { get; init; } = 1;

    /// <summary>
    /// Below this amount (in litres) a cell no longer spreads sideways on flat ground: it stays a
    /// shallow puddle instead of thinning out forever. It still runs off ledges.
    /// </summary>
    public int MinSpread { get; init; } = 40;

    /// <summary>Thin puddles slowly dry up (water does; lava doesn't).</summary>
    public bool Evaporates { get; init; }

    /// <summary>How heavy it is against water (1): what floats in it, and how high.</summary>
    public float Density { get; init; } = 1f;

    /// <summary>How much it slows things moving through it (0 none, 1 like treacle).</summary>
    public float Drag { get; init; } = 0.5f;

    /// <summary>How hard you can swim up in it (0: you can't, you wade).</summary>
    public float Swim { get; init; } = 1f;

    /// <summary>Colour (sRGB) and how see-through it is (0 clear, 1 opaque).</summary>
    public (float R, float G, float B) Color { get; init; } = (0.2f, 0.4f, 0.8f);

    public float Opacity { get; init; } = 0.6f;

    /// <summary>Lights itself up (lava).</summary>
    public bool Glows { get; init; }

    /// <summary>
    /// What happens where it meets another fluid: the fluid it reacts with, and the block this
    /// cell becomes (lava meeting water turns to rock). Null: they don't react.
    /// </summary>
    public (ResourceId Other, ResourceId BecomesWhenFull, ResourceId BecomesWhenShallow)? Reacts { get; init; }
}

/// <summary>
/// A cell's fluid, packed in 16 bits: the fluid (6 bits, 0 for none) and how much (10 bits, litres
/// up to <see cref="Full"/>). Chunks store these.
/// </summary>
public readonly record struct Fluid(ushort Packed)
{
    /// <summary>A full cell: a cubic metre.</summary>
    public const int Full = 1000;

    public const int MaxTypes = 63;

    public static readonly Fluid None = default;

    public static Fluid Of(byte type, int amount) =>
        amount <= 0 || type == 0 ? None : new Fluid((ushort)((type << 10) | Math.Min(amount, Full)));

    /// <summary>Which fluid (see <see cref="Content.GameContent.FluidType"/>), 0 for none.</summary>
    public byte Type => (byte)(Packed >> 10);

    /// <summary>Litres, 0 to <see cref="Full"/>.</summary>
    public int Amount => Packed & 0x3FF;

    public bool IsEmpty => Packed == 0;

    /// <summary>How high it stands in its cell (0–1).</summary>
    public float Level => Amount / (float)Full;
}
