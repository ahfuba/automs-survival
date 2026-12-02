using System.Collections.Concurrent;
using Automs.Core.Content;
using Automs.Core.World.Generation;

namespace Automs.Core.World;

/// <summary>
/// The terrain grid: chunks generated on demand from the seed, plus player edits.
/// Reads are safe from any thread; edits happen on the simulation (main) thread.
/// </summary>
public sealed class VoxelWorld
{
    private readonly ConcurrentDictionary<ChunkPos, Chunk> _chunks = new();
    private readonly ushort _bedrock;

    public VoxelWorld(WorldTopology topology, GameContent content, TerrainGenerator generator)
    {
        Topology = topology;
        Content = content;
        Generator = generator;
        _bedrock = content.BlockId(BaseBlocks.BedrockId);
    }

    public WorldTopology Topology { get; }
    public GameContent Content { get; }
    public TerrainGenerator Generator { get; }

    public int ChunkSize => Topology.Settings.ChunkSize;
    public int LoadedChunkCount => _chunks.Count;

    /// <summary>A snapshot of the positions of all chunks in memory.</summary>
    public ChunkPos[] LoadedPositions => _chunks.Keys.ToArray();

    /// <summary>Raised after a block changes: position, old ID, new ID.</summary>
    public event Action<BlockPos, ushort, ushort>? BlockChanged;

    /// <summary>Whether a chunk position lies inside the world's vertical and north–south bounds (and east–west unless wrapping).</summary>
    public bool ChunkExists(ChunkPos pos)
    {
        var s = ChunkSize;
        return Topology.Contains(new BlockPos(pos.X * s, pos.Y * s, pos.Z * s));
    }

    public Chunk GetOrGenerate(ChunkPos pos) => _chunks.GetOrAdd(pos, Generator.Generate);

    public bool TryGetChunk(ChunkPos pos, out Chunk chunk) => _chunks.TryGetValue(pos, out chunk!);

    /// <summary>
    /// The block at a position. Below the world is treated as bedrock (so no surface is drawn
    /// there); outside the world otherwise is air.
    /// </summary>
    public ushort GetBlock(BlockPos pos)
    {
        if (pos.Y < Topology.Settings.MinY)
            return _bedrock;
        if (!Topology.Contains(pos))
            return GameContent.Air;
        var (x, y, z) = Topology.LocalInChunk(pos);
        return GetOrGenerate(Topology.ChunkOf(pos)).Get(x, y, z);
    }

    public bool IsSolid(BlockPos pos) => Content.IsSolid(GetBlock(pos));

    /// <summary>Sets a block. Returns false if the position is outside the world or nothing changed.</summary>
    public bool SetBlock(BlockPos pos, ushort id)
    {
        if (!Topology.Contains(pos))
            return false;
        pos = Topology.Canonicalize(pos);
        var chunk = GetOrGenerate(Topology.ChunkOf(pos));
        var (x, y, z) = Topology.LocalInChunk(pos);
        var old = chunk.Get(x, y, z);
        if (old == id)
            return false;
        chunk.Set(x, y, z, id);
        BlockChanged?.Invoke(pos, old, id);
        return true;
    }

    /// <summary>Drops an unmodified chunk from memory; it regenerates identically when needed.</summary>
    public bool TryUnload(ChunkPos pos) =>
        _chunks.TryGetValue(pos, out var chunk) && !chunk.IsModified && _chunks.TryRemove(pos, out _);
}
