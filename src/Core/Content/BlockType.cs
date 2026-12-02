namespace Automs.Core.Content;

/// <summary>
/// A kind of terrain-grid block (dirt, stone...). Properties will move into data files
/// once the content-pack loader exists; for now the base game registers them in code.
/// </summary>
public sealed class BlockType
{
    /// <summary>Solid blocks form the terrain surface and collide; non-solid blocks (air) do not.</summary>
    public bool IsSolid { get; init; } = true;

    /// <summary>How long it takes to break, in seconds by hand. Negative means unbreakable.</summary>
    public float Hardness { get; init; } = 1f;

    /// <summary>Placeholder color (linear RGB, 0–1) until the user's pixel textures exist.</summary>
    public (float R, float G, float B) Color { get; init; } = (1f, 0f, 1f);

    public bool IsBreakable => Hardness >= 0;
}
