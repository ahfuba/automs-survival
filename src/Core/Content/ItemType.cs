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

    /// <summary>Placeholder color (same space as <see cref="BlockType.Color"/>) until item textures exist.</summary>
    public (float R, float G, float B) Color { get; init; } = (1f, 0f, 1f);
}
