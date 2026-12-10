using Automs.Core.Ids;

namespace Automs.Core.Fluids;

/// <summary>
/// A liquid: how it moves and how it looks. Data, so mods can add their own. Liquids move by
/// Minecraft-like rules (see <see cref="FluidSimulation"/>): sources, and flowing liquid that
/// thins out with distance from them.
/// </summary>
public sealed class FluidType
{
    /// <summary>Spreads once every this many fluid steps (20 a second): water every 4, lava far slower.</summary>
    public int FlowEvery { get; init; } = 4;

    /// <summary>How many blocks it flows over flat ground from a source (water 7, lava 3).</summary>
    public int Reach { get; init; } = 7;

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
/// A cell's fluid, packed in 16 bits: which fluid (6 bits, 0 for none), then whether it is a
/// <see cref="IsSource">source</see>, <see cref="IsNatural">natural</see> (endless) and
/// <see cref="IsFalling">falling</see>, and for flowing liquid its <see cref="FlowLevel"/> (1–7,
/// highest next to its source). Chunks store these.
/// </summary>
public readonly record struct Fluid(ushort Packed)
{
    /// <summary>A full cell in litres (a cubic metre), for what measures liquid (buckets, swimming, drawing).</summary>
    public const int Full = 1000;

    public const int MaxTypes = 63;

    /// <summary>The highest flow level: liquid right next to its source.</summary>
    public const int MaxFlow = 7;

    private const int SourceBit = 1 << 9, NaturalBit = 1 << 8, FallingBit = 1 << 7;

    public static readonly Fluid None = default;

    /// <summary>A source block: still, full, and feeding the flow round it. Natural sources (seas, lakes, rivers) never run out.</summary>
    public static Fluid Source(byte type, bool natural = false) =>
        type == 0 ? None : new Fluid((ushort)((type << 10) | SourceBit | (natural ? NaturalBit : 0)));

    /// <summary>Flowing liquid at a level (1–7), or falling (a column pouring down).</summary>
    public static Fluid Flowing(byte type, int level, bool falling = false) =>
        type == 0 || level <= 0 ? None : new Fluid((ushort)((type << 10) | (falling ? FallingBit : 0) | Math.Min(level, MaxFlow)));

    /// <summary>From an amount in litres: a full cell is a source; less is flowing liquid that deep.</summary>
    public static Fluid Of(byte type, int amount) =>
        amount <= 0 || type == 0 ? None
        : amount >= Full ? Source(type)
        : Flowing(type, Math.Clamp((int)MathF.Round(amount * 8f / Full), 1, MaxFlow));

    /// <summary>Which fluid (see <see cref="Content.GameContent.FluidType"/>), 0 for none.</summary>
    public byte Type => (byte)(Packed >> 10);

    public bool IsEmpty => Packed == 0;
    public bool IsSource => (Packed & SourceBit) != 0;
    public bool IsNatural => (Packed & NaturalBit) != 0;
    public bool IsFalling => (Packed & FallingBit) != 0;

    /// <summary>How strong the flow is: 8 for a source or falling liquid, 1–7 for flowing, 0 for none.</summary>
    public int FlowLevel => IsEmpty ? 0 : IsSource || IsFalling ? 8 : Packed & 7;

    /// <summary>Litres it stands for (a source or falling column is full; flowing liquid by its level).</summary>
    public int Amount => FlowLevel * Full / 8;

    /// <summary>How high it stands in its cell (0–1).</summary>
    public float Level => Amount / (float)Full;

    /// <summary>The state without the fluid type (10 bits), as saves store it.</summary>
    public int State => Packed & 0x3FF;

    public static Fluid FromState(byte type, int state) => type == 0 ? None : new Fluid((ushort)((type << 10) | (state & 0x3FF)));
}
