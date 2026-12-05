using Automs.Core.World;
using Godot;

namespace Automs.Game.World;

/// <summary>
/// The one place game code turns grid cells (<see cref="BlockPos"/>, quarter-metre) into metres
/// and back. Everything in the scene (positions, sizes, physics) is in metres.
/// </summary>
public static class Cells
{
    /// <summary>Edge length of a cell, in metres.</summary>
    public const float Size = Grid.CellSize;

    /// <summary>A cell's lowest corner, in metres.</summary>
    public static Vector3 Corner(BlockPos cell) => new Vector3(cell.X, cell.Y, cell.Z) * Size;

    /// <summary>A cell's centre, in metres.</summary>
    public static Vector3 Center(BlockPos cell) => (new Vector3(cell.X, cell.Y, cell.Z) + new Vector3(0.5f, 0.5f, 0.5f)) * Size;

    /// <summary>The centre of a box of cells (corners inclusive), in metres.</summary>
    public static Vector3 Center(BlockPos min, BlockPos max) => (Corner(min) + Corner(max) + Vector3.One * Size) * 0.5f;

    /// <summary>The size of a box of cells (corners inclusive), in metres.</summary>
    public static Vector3 Extent(BlockPos min, BlockPos max) => new Vector3(max.X - min.X + 1, max.Y - min.Y + 1, max.Z - min.Z + 1) * Size;

    /// <summary>The cell a point in metres is in.</summary>
    public static BlockPos At(Vector3 meters) => new(Grid.Cell(meters.X), Grid.Cell(meters.Y), Grid.Cell(meters.Z));

    /// <summary>A chunk's lowest corner, in metres.</summary>
    public static Vector3 ChunkCorner(ChunkPos chunk, int chunkSize) => new Vector3(chunk.X, chunk.Y, chunk.Z) * (chunkSize * Size);

    /// <summary>How many chunks cover a distance in metres.</summary>
    public static int Chunks(float meters, int chunkSize) => Math.Max(1, (int)MathF.Ceiling(meters / (chunkSize * Size)));

    /// <summary>The chunks whose mesh can show a change to the cells from <paramref name="min"/> to <paramref name="max"/> (their own, and neighbours that read them as border).</summary>
    public static IEnumerable<ChunkPos> ChunksAround(VoxelWorld world, BlockPos min, BlockPos max)
    {
        var low = world.Topology.ChunkOf(min.Offset(-1, -1, -1));
        var high = world.Topology.ChunkOf(max.Offset(1, 1, 1));
        for (var z = low.Z; z <= high.Z; z++)
        for (var y = low.Y; y <= high.Y; y++)
        for (var x = low.X; x <= high.X; x++)
        {
            var chunk = new ChunkPos(x, y, z);
            if (world.ChunkExists(chunk))
                yield return chunk;
        }
    }
}
