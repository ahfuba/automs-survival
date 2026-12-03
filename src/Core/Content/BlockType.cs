namespace Automs.Core.Content;

/// <summary>
/// A kind of terrain-grid block (dirt, stone...). Properties will move into data files
/// once the content-pack loader exists; for now the base game registers them in code.
/// </summary>
public sealed class BlockType
{
    /// <summary>Solid blocks form the terrain surface and collide; non-solid blocks (air) do not.</summary>
    public bool IsSolid { get; init; } = true;

    /// <summary>
    /// How tough the block is. Breaking by hand takes <c>Hardness × 1.5</c> seconds (tools will
    /// speed that up). Zero breaks instantly; negative means unbreakable.
    /// </summary>
    public float Hardness { get; init; } = 1f;

    /// <summary>Placeholder color (linear RGB, 0–1) until the user's pixel textures exist.</summary>
    public (float R, float G, float B) Color { get; init; } = (1f, 0f, 1f);

    /// <summary>
    /// How rounded this material looks in natural terrain: 0 = cube corners, 1 = fully smooth.
    /// Blocks a player has dug next to or placed are always drawn blocky, whatever this says.
    /// </summary>
    public float Smoothness { get; init; } = 0.8f;

    /// <summary>How much the material's surface is randomly roughened (0 = none, 1 = very jagged). Natural terrain only.</summary>
    public float Jaggedness { get; init; }

    /// <summary>The item dropped when broken. Null means the item with the block's own ID, if there is one.</summary>
    public Ids.ResourceId? Drops { get; init; }

    /// <summary>False for blocks that drop nothing when broken (leaves, for now).</summary>
    public bool DropsItem { get; init; } = true;

    public bool IsBreakable => Hardness >= 0;

    /// <summary>Seconds to break by hand.</summary>
    public float BreakSeconds => IsBreakable ? Hardness * 1.5f : float.PositiveInfinity;
}
