using Automs.Core.World.Generation;

namespace Automs.Core.World;

/// <summary>
/// How falling material behaves (<see cref="Content.BlockType.Falls"/>): a cell of sand with
/// nothing solid directly under it falls, and a cell resting on the edge of a drop slides off,
/// so sand heaps up at about 45° (in quarter-metre steps) instead of standing in columns.
/// </summary>
public static class LooseSoil
{
    /// <summary>How far a falling cell looks down for somewhere to land, in cells (64 m).</summary>
    public const int MaxFall = 64 * Grid.CellsPerMeter;

    /// <summary>Whether a cell falls: falling material with nothing solid directly under it.</summary>
    public static bool ShouldFall(VoxelWorld world, BlockPos pos)
    {
        if (!Falls(world, pos))
            return false;
        var below = pos.Offset(0, -1, 0);
        return below.Y >= world.Topology.Settings.MinY && !world.IsSolid(below);
    }

    /// <summary>Whether a cell is falling material.</summary>
    public static bool Falls(VoxelWorld world, BlockPos pos) => world.Content.FallsTable[world.GetBlock(pos)];

    /// <summary>
    /// Where a falling cell resting at <paramref name="pos"/> slides to: a side cell that is empty
    /// with nothing under it either, so it tips off the edge and falls on. Null if it stays.
    /// Sides are tried from a position-picked start, so heaps grow evenly.
    /// </summary>
    public static BlockPos? Slide(VoxelWorld world, BlockPos pos)
    {
        ReadOnlySpan<(int X, int Z)> sideways = [(1, 0), (0, 1), (-1, 0), (0, -1)];
        var start = (int)(Hashing.Random01(0, pos.X, pos.Y, pos.Z, 0x5A2D) * 4);
        for (var k = 0; k < 4; k++)
        {
            var (dx, dz) = sideways[(start + k) % 4];
            var side = pos.Offset(dx, 0, dz);
            if (world.Topology.Contains(side) && !world.IsSolid(side) && !world.IsSolid(side.Offset(0, -1, 0)))
                return side;
        }
        return null;
    }

    /// <summary>
    /// The cell a cell falling from <paramref name="from"/> comes to rest in: the lowest of the
    /// empty cells straight under it. Null if it would fall out of the world.
    /// </summary>
    public static BlockPos? Rest(VoxelWorld world, BlockPos from)
    {
        var at = from;
        for (var i = 0; i < MaxFall; i++)
        {
            var below = at.Offset(0, -1, 0);
            if (below.Y < world.Topology.Settings.MinY)
                return null;
            if (world.IsSolid(below))
                return at;
            at = below;
        }
        return null;
    }

    /// <summary>
    /// Lands a falling cell at <paramref name="rest"/>, or the first free cell above it if
    /// something got there first. Returns where it landed, or null if there was no room.
    /// </summary>
    public static BlockPos? Land(VoxelWorld world, BlockPos rest, ushort id)
    {
        var at = rest;
        for (var i = 0; i < 8; i++, at = at.Offset(0, 1, 0))
        {
            if (!world.Topology.Contains(at))
                return null;
            if (world.IsSolid(at))
                continue; // stack above it
            world.SetBlock(at, id);
            return at;
        }
        return null;
    }
}
