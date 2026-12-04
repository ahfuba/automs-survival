namespace Automs.Game.World;

/// <summary>
/// The physics layers, and who collides with whom. Players are on a layer of their own that block
/// bodies don't see, so walking or running on a body never shoves it: bodies carry players, but
/// players don't push bodies.
/// </summary>
public static class PhysicsLayers
{
    public const uint Terrain = 1;
    public const uint Items = 2;
    public const uint Bodies = 4;
    public const uint Players = 8;

    /// <summary>What items bump into: the ground, each other, and bodies (they rest on them).</summary>
    public const uint ItemMask = Terrain | Items | Bodies;

    /// <summary>What bodies bump into: the ground and each other. Not players.</summary>
    public const uint BodyMask = Terrain | Bodies;

    /// <summary>What players bump into: the ground and bodies (to stand and ride on them).</summary>
    public const uint PlayerMask = Terrain | Bodies;
}
