namespace Automs.Core.World;

/// <summary>
/// The terrain grid's scale: one cell is one 1 m block. Everything outside the grid (players,
/// physics, items, reach) is in metres. Code still says "cells" and converts through here, so the
/// scale stays one number (a finer grid was tried and kept on the <c>fine-grid</c> branch).
/// </summary>
public static class Grid
{
    public const int CellsPerMeter = 1;
    public const float CellSize = 1f / CellsPerMeter;

    /// <summary>Cells along one side of a 1 m block.</summary>
    public const int BlockCells = CellsPerMeter;

    /// <summary>Cells in a 1 m block.</summary>
    public const int CellsPerBlock = BlockCells * BlockCells * BlockCells;

    /// <summary>The cell containing a coordinate in metres (floor, so negatives round down).</summary>
    public static int Cell(double meters) => (int)Math.Floor(meters * CellsPerMeter);

    /// <summary>A whole number of metres in cells.</summary>
    public static int Cells(int meters) => meters * CellsPerMeter;

    /// <summary>A cell coordinate in metres (its low corner).</summary>
    public static float Meters(int cell) => cell * CellSize;
}

/// <summary>A cell position in the terrain grid, in cells (a metre each, see <see cref="Grid"/>).</summary>
public readonly record struct BlockPos(int X, int Y, int Z)
{
    public BlockPos Offset(int dx, int dy, int dz) => new(X + dx, Y + dy, Z + dz);

    public override string ToString() => $"({X}, {Y}, {Z})";
}

/// <summary>A chunk position: which chunk-sized cube of the terrain grid.</summary>
public readonly record struct ChunkPos(int X, int Y, int Z)
{
    public override string ToString() => $"[{X}, {Y}, {Z}]";
}

/// <summary>
/// The shortest offset between two positions. With east–west wrapping on, this may cross the
/// world seam, so always use it instead of subtracting positions yourself.
/// </summary>
public readonly record struct BlockDelta(int X, int Y, int Z)
{
    public long LengthSquared => (long)X * X + (long)Y * Y + (long)Z * Z;
}
