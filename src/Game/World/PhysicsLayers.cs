namespace Automs.Game.World;

/// <summary>
/// The physics layers. Only block bodies really live in the physics engine: players and items
/// collide with the terrain grid directly (<see cref="Core.Physics.GridCollision"/>) and ask the
/// engine only about bodies. Terrain colliders exist only around bodies that are moving (see
/// <see cref="TerrainCollision"/>). Bodies don't see players in the engine: a player's weight and
/// pushes reach a body as forces the server applies (see <c>NetSession.PressPlayers</c>), not contacts.
/// </summary>
public static class PhysicsLayers
{
    /// <summary>Ground built for falling bodies.</summary>
    public const uint Terrain = 1;
    public const uint Bodies = 4;
    public const uint Players = 8;

    /// <summary>
    /// Only for aiming: the leaves of a body with wood in it (a felled crown). Nothing bumps into
    /// them (they'd cost a lot and just get crushed), but players can still aim at them and chop.
    /// </summary>
    public const uint Aim = 16;

    /// <summary>What bodies bump into: the ground and each other. Not players.</summary>
    public const uint BodyMask = Terrain | Bodies;
}
