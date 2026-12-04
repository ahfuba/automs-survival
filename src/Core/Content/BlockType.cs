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

    /// <summary>How the block turns when placed (logs lie along the face you place them on; most blocks don't turn).</summary>
    public BlockRotation Rotation { get; init; }

    /// <summary>
    /// Turns and mirrors the texture randomly per block in the terrain, so natural materials don't
    /// show a repeating grid. Sides with a texture of their own (bark, grass sides) are only mirrored
    /// left to right, so they stay upright. Leave off for directional textures such as planks.
    /// </summary>
    public bool RandomTextureOrientation { get; init; }

    /// <summary>
    /// How strongly this material spreads over its neighbors' faces in natural terrain: where two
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

    /// <summary>
    /// Which surface the block is meshed with. Blocks only smooth into others of the same group:
    /// trees (group 1) are drawn as their own shapes and never melt into the ground (group 0).
    /// </summary>
    public int MeshGroup { get; init; }

    /// <summary>
    /// Drawn as crisp cubes whose texture's fully transparent pixels are see-through (leaves).
    /// Every face shows, even between two such blocks, so you see into the crown through the gaps.
    /// Still a whole solid block to mining, physics, collision and saves.
    /// </summary>
    public bool Cutout { get; init; }

    /// <summary>How much the material's surface is randomly roughened (0 = none, 1 = very jagged). Natural terrain only.</summary>
    public float Jaggedness { get; init; }

    /// <summary>The item dropped when broken. Null means the item with the block's own ID, if there is one.</summary>
    public Ids.ResourceId? Drops { get; init; }

    /// <summary>What the block is made of physically: weight, friction, how hits and loads break it, how it burns.</summary>
    public Physics.PhysicsMaterial Material { get; init; } = Physics.PhysicsMaterials.Stone;

    /// <summary>Overrides the material's sound (grass is dirt to physics, but sounds like grass).</summary>
    public BlockSound? SoundOverride { get; init; }

    /// <summary>What the block sounds like underfoot and when hit.</summary>
    public BlockSound Sound => SoundOverride ?? Material.Sound;

    /// <summary>False for blocks that drop nothing when broken (leaves, for now).</summary>
    public bool DropsItem { get; init; } = true;

    public bool IsBreakable => Hardness >= 0;

    /// <summary>Seconds to break by hand.</summary>
    public float BreakSeconds => IsBreakable ? Hardness * 1.5f : float.PositiveInfinity;
}

/// <summary>The material sounds a block uses.</summary>
public enum BlockSound { Generic, Grass, Dirt, Sand, Stone, Wood, Leaves }

/// <summary>
/// Texture names for a block's faces. Null means "find it by the block's name". The front is for
/// blocks that face the player (<see cref="BlockRotation.Horizontal"/>); without one it uses the side.
/// </summary>
public sealed record BlockTextures(string? Top = null, string? Side = null, string? Bottom = null, string? Front = null);
