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

    /// <summary>
    /// Which textures (in <c>assets/textures/blocks</c>, without ".png") the faces use. Unset faces
    /// look for <c>name_top</c>, <c>name_side</c> or <c>name_bottom</c>, then <c>name</c>, where name is the
    /// block's ID path; a bottom with neither uses the top's texture. A block with no texture file is drawn in <see cref="Color"/>.
    /// </summary>
    public BlockTextures Textures { get; init; } = new();

    /// <summary>
    /// Turns and mirrors the texture randomly per block in the terrain, so natural materials don't
    /// show a repeating grid. Sides with a texture of their own (bark, grass sides) are only mirrored
    /// left to right, so they stay upright. Leave off for directional textures such as planks.
    /// </summary>
    public bool RandomTextureOrientation { get; init; }

    /// <summary>
    /// Self blending: where this block meets more of itself, the textures interlock along a ragged
    /// pixel edge instead of meeting at a straight seam, so the block grid disappears.
    /// </summary>
    public bool SelfBlend { get; init; }

    /// <summary>
    /// Whether <see cref="SelfBlend"/> still applies when a player placed the block. On for loose
    /// materials (a dumped pile of dirt looks like ground); off for ones that should read as built.
    /// </summary>
    public bool SelfBlendWhenPlaced { get; init; }

    /// <summary>
    /// Global blending: how strongly this material spreads over its neighbors' faces in natural terrain: where two
    /// materials meet, the higher priority creeps over the lower along a ragged pixel edge.
    /// Zero (stone, deepslate) neither spreads nor is spread over: hard edges.
    /// </summary>
    public int BlendPriority { get; init; }

    /// <summary>How far, in blocks (0–1), this material spreads onto a neighbor's face.</summary>
    public float BlendReach { get; init; } = 0.5f;

    /// <summary>Fallback color (sRGB, 0–1) for faces without a texture, and for item icons until they use textures.</summary>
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

/// <summary>Texture names for a block's faces. Null means "find it by the block's name".</summary>
public sealed record BlockTextures(string? Top = null, string? Side = null, string? Bottom = null);
