using System.Text.Json.Serialization;

namespace Automs.Core.World;

/// <summary>
/// Shape and size of a world. These are per-world settings, never constants in code,
/// so they can change between versions or worlds without rewriting systems.
/// </summary>
public sealed record WorldSettings
{
    /// <summary>Edge length of a cubic chunk, in cells (16 m). Must be a power of two.</summary>
    public int ChunkSize { get; init; } = 16;

    /// <summary>Lowest cell layer (bedrock floor), inclusive: −256 m.</summary>
    public int MinY { get; init; } = -256 * Grid.CellsPerMeter;

    /// <summary>Top of the world (end of the thin-air layer), exclusive: 640 m.</summary>
    public int MaxY { get; init; } = 640 * Grid.CellsPerMeter;

    /// <summary>Sea level, in cells.</summary>
    public int SeaLevel { get; init; } = 0;

    /// <summary>World size east–west, in chunks. 1024 chunks × 16 m = 16 km.</summary>
    public int WidthChunks { get; init; } = 1024;

    /// <summary>World size north–south, in chunks. North and south are hard edges (future polar caps).</summary>
    public int DepthChunks { get; init; } = 1024;

    /// <summary>When on, walking off the east edge brings you back in the west. Off for now.</summary>
    public bool WrapEastWest { get; init; }

    public long Seed { get; init; }

    [JsonIgnore]
    public int WidthBlocks => WidthChunks * ChunkSize;
    [JsonIgnore]
    public int DepthBlocks => DepthChunks * ChunkSize;

    /// <summary>Lowest X inside the world. The world is centered on X = 0, Z = 0.</summary>
    [JsonIgnore]
    public int MinX => -WidthBlocks / 2;
    [JsonIgnore]
    public int MinZ => -DepthBlocks / 2;

    public void Validate()
    {
        if (ChunkSize < 4 || (ChunkSize & (ChunkSize - 1)) != 0)
            throw new InvalidOperationException($"ChunkSize must be a power of two ≥ 4, not {ChunkSize}.");
        if (MinY >= MaxY)
            throw new InvalidOperationException("MinY must be below MaxY.");
        if (MinY % ChunkSize != 0 || MaxY % ChunkSize != 0)
            throw new InvalidOperationException("MinY and MaxY must be multiples of ChunkSize.");
        if (WidthChunks <= 0 || DepthChunks <= 0 || WidthChunks % 2 != 0 || DepthChunks % 2 != 0)
            throw new InvalidOperationException("World width and depth must be positive, even chunk counts.");
    }
}
