using Automs.Core.Ids;

namespace Automs.Core.Content;

/// <summary>
/// A kind of item (a stone block, a pickaxe, an apple...). Like blocks, properties will move
/// into data files once the content-pack loader exists.
/// </summary>
public sealed class ItemType
{
    /// <summary>How many fit in one inventory slot.</summary>
    public int MaxStack { get; init; } = 64;

    /// <summary>The terrain block this item places, if any. Block items are drawn as small cubes.</summary>
    public ResourceId? PlacesBlock { get; init; }

    /// <summary>
    /// A material counted in cells (<see cref="World.Grid.CellsPerBlock"/> to a 1 m block), shown as whole blocks plus a bar for the rest.
    /// Block items are: breaking gives the cells taken out, placing uses the cells filled.
    /// </summary>
    public bool Measured { get; init; }

    /// <summary>How much "one" of it is, in its count: a cubic metre of a material, else one item.</summary>
    public int Unit => Measured ? World.Grid.CellsPerBlock : 1;

    /// <summary>What it does as a tool, if it is one. Held, it changes the size and speed of breaking.</summary>
    public ToolInfo? Tool { get; init; }

    /// <summary>
    /// A bucket: carries a cubic metre of a fluid. Empty (<see cref="BucketInfo.Fluid"/> null) it
    /// scoops up the fluid aimed at; full, it pours it out.
    /// </summary>
    public BucketInfo? Bucket { get; init; }

    /// <summary>
    /// A physgun (creative only): held, the left button picks up a block body or an item and
    /// carries it at a distance; the right button freezes it in place.
    /// </summary>
    public bool Physgun { get; init; }

    /// <summary>How well it floats, dropped in water (above 1 floats). Null: its block's material, or it sinks.</summary>
    public float? Buoyancy { get; init; }

    /// <summary>Placeholder color (same space as <see cref="BlockType.Color"/>) until item textures exist.</summary>
    public (float R, float G, float B) Color { get; init; } = (1f, 0f, 1f);
}

/// <summary>
/// A tool. Every tool breaks the same size as the hand (1 m) unless it is a fine tool; better
/// tiers of a kind break faster.
/// </summary>
/// <param name="Cells">How many cells across it breaks and places: cells per metre for every tool for now.</param>
/// <param name="Mineable">The blocks it is for (<c>#base:mineable/pickaxe</c>); null for all.</param>
/// <param name="Speed">How many times faster than the hand it breaks those blocks.</param>
public sealed record ToolInfo(int Cells, Tags.TagKey? Mineable, float Speed);

/// <param name="Fluid">The fluid it holds, or null for an empty bucket.</param>
public sealed record BucketInfo(Ids.ResourceId? Fluid);
