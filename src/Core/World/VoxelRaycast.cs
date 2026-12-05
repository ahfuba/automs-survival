using System.Numerics;

namespace Automs.Core.World;

/// <summary>
/// The result of a voxel raycast: the cell hit, the face it was entered through, how far along
/// the ray, and where the ray met it (in the units the ray was cast in).
/// </summary>
public readonly record struct VoxelHit(BlockPos Block, BlockPos Face, float Distance, Vector3 Point = default)
{
    /// <summary>The empty cell in front of the hit face, where a placed block would go.</summary>
    public BlockPos Adjacent => Block.Offset(Face.X, Face.Y, Face.Z);
}

/// <summary>Walks the cell grid along a ray (Amanatides–Woo), cell by cell, without physics.</summary>
public static class VoxelRaycast
{
    /// <summary>
    /// Casts a ray given in metres through the cell grid. The hit's distance is in metres; its
    /// point is in cells (a cell is 1 × 1 × 1 there), ready for <see cref="Brush"/>.
    /// </summary>
    public static VoxelHit? CastMeters(Vector3 originMeters, Vector3 direction, float maxMeters, Func<BlockPos, bool> isSolid)
    {
        var hit = Cast(originMeters * Grid.CellsPerMeter, direction, maxMeters * Grid.CellsPerMeter, isSolid);
        return hit is { } h ? h with { Distance = h.Distance * Grid.CellSize } : null;
    }

    public static VoxelHit? Cast(Vector3 origin, Vector3 direction, float maxDistance, Func<BlockPos, bool> isSolid)
    {
        if (direction.LengthSquared() < 1e-12f)
            return null;
        direction = Vector3.Normalize(direction);

        int x = (int)MathF.Floor(origin.X), y = (int)MathF.Floor(origin.Y), z = (int)MathF.Floor(origin.Z);
        int stepX = Math.Sign(direction.X), stepY = Math.Sign(direction.Y), stepZ = Math.Sign(direction.Z);

        float tDeltaX = stepX == 0 ? float.PositiveInfinity : MathF.Abs(1f / direction.X);
        float tDeltaY = stepY == 0 ? float.PositiveInfinity : MathF.Abs(1f / direction.Y);
        float tDeltaZ = stepZ == 0 ? float.PositiveInfinity : MathF.Abs(1f / direction.Z);

        float tMaxX = Boundary(origin.X, x, stepX, tDeltaX);
        float tMaxY = Boundary(origin.Y, y, stepY, tDeltaY);
        float tMaxZ = Boundary(origin.Z, z, stepZ, tDeltaZ);

        var face = new BlockPos(0, 0, 0);
        float t = 0;
        while (t <= maxDistance)
        {
            var pos = new BlockPos(x, y, z);
            if (isSolid(pos))
                return new VoxelHit(pos, face, t, origin + direction * t);

            if (tMaxX < tMaxY && tMaxX < tMaxZ)
            {
                x += stepX; t = tMaxX; tMaxX += tDeltaX; face = new BlockPos(-stepX, 0, 0);
            }
            else if (tMaxY < tMaxZ)
            {
                y += stepY; t = tMaxY; tMaxY += tDeltaY; face = new BlockPos(0, -stepY, 0);
            }
            else
            {
                z += stepZ; t = tMaxZ; tMaxZ += tDeltaZ; face = new BlockPos(0, 0, -stepZ);
            }
        }
        return null;
    }

    private static float Boundary(float origin, int cell, int step, float tDelta) => step switch
    {
        > 0 => (cell + 1 - origin) * tDelta,
        < 0 => (origin - cell) * tDelta,
        _ => float.PositiveInfinity,
    };
}
