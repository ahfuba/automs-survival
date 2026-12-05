namespace Automs.Core.World;

/// <summary>
/// The terrain grid's scale. The grid is made of cells a quarter of a metre across; a "block"
/// (what the hand breaks or places) is 4 × 4 × 4 cells, 1 m, and can sit at any cell offset.
/// Everything outside the grid (players, physics, items, reach) is in metres.
/// </summary>
public static class Grid
{
    public const int CellsPerMeter = 4;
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

    /// <summary>
    /// Where a block starts against the metre grid: its corner cell's position within a metre on
    /// each axis (0–3), packed into 6 bits (x, then y, then z). Every cell of a block stores it, so
    /// its texture starts at the block's own corner instead of being cut by the world's metre
    /// lines. 0 for a block that lines up with them (all natural ground).
    /// </summary>
    public static byte Phase(BlockPos corner) =>
        (byte)((corner.X & (BlockCells - 1)) | (corner.Y & (BlockCells - 1)) << 2 | (corner.Z & (BlockCells - 1)) << 4);

    /// <summary>A <see cref="Phase"/> back as cells per axis.</summary>
    public static (int X, int Y, int Z) PhaseCells(byte phase) => (phase & 3, phase >> 2 & 3, phase >> 4 & 3);
}

/// <summary>A cell position in the terrain grid, in cells (a quarter metre each, see <see cref="Grid"/>).</summary>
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
