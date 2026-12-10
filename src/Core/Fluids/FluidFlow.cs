using System.Numerics;
using Automs.Core.World;

namespace Automs.Core.Fluids;

/// <summary>
/// The current in a liquid cell, in metres a second: what pushes players and items, and what
/// machines (water wheels) read. Worked out from the flow levels, so every client gets the same
/// answer from the cells it is sent.
/// </summary>
public static class FluidFlow
{
    /// <summary>Speed of flowing liquid sliding off its source (m/s at full slope).</summary>
    public const float FlowSpeed = 2.5f;

    /// <summary>Speed liquid falls at in a waterfall (m/s, downward).</summary>
    public const float FallSpeed = 6f;

    /// <summary>Speed of a river's natural water along its course.</summary>
    public const float RiverSpeed = 1.2f;

    /// <summary>
    /// The current at a cell. <paramref name="riverDir"/> gives a river's course at a column
    /// (null: not a river); natural water elsewhere (seas, lakes) holds still.
    /// </summary>
    public static Vector3 At(VoxelWorld world, BlockPos pos, Func<int, int, Vector2?>? riverDir = null)
    {
        var here = world.PeekFluid(pos);
        if (here.IsEmpty)
            return Vector3.Zero;
        if (here.IsFalling)
            return new Vector3(0, -FallSpeed, 0);
        if (here.IsSource)
            return here.IsNatural && riverDir?.Invoke(pos.X, pos.Z) is { } dir && dir.LengthSquared() > 0
                ? new Vector3(dir.X, 0, dir.Y) * (RiverSpeed / dir.Length())
                : Vector3.Zero;

        // Flowing: down the slope of levels, and hard towards any drop beside it.
        var flow = Vector2.Zero;
        Span<(int X, int Z)> sides = [(1, 0), (-1, 0), (0, 1), (0, -1)];
        foreach (var (dx, dz) in sides)
        {
            var next = new BlockPos(pos.X + dx, pos.Y, pos.Z + dz);
            if (world.IsSolid(next))
                continue;
            var there = world.PeekFluid(next);
            float slope;
            if (there.IsEmpty || there.Type != here.Type)
                slope = there.IsEmpty && !world.IsSolid(next with { Y = next.Y - 1 }) ? 4f : 0f;
            else
                slope = here.FlowLevel - there.FlowLevel;
            flow += new Vector2(dx, dz) * slope;
        }
        if (flow.LengthSquared() > 1)
            flow = Vector2.Normalize(flow);
        return new Vector3(flow.X, 0, flow.Y) * FlowSpeed;
    }
}
