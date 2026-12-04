using System.Collections.Concurrent;
using Automs.Core.Content;
using Automs.Core.Saving;
using Automs.Core.World.Generation;

namespace Automs.Core.World;

/// <summary>
/// The terrain grid: chunks loaded from the save (if any) or generated from the seed, plus player edits.
/// Reads are safe from any thread; edits happen on the simulation (main) thread.
/// </summary>
public sealed class VoxelWorld
{
    private readonly ConcurrentDictionary<ChunkPos, Chunk> _chunks = new();
    private readonly ushort _bedrock;

    public VoxelWorld(WorldTopology topology, GameContent content, TerrainGenerator generator, IChunkStore? store = null)
    {
        Topology = topology;
        Content = content;
        Generator = generator;
        Store = store;
        _bedrock = content.BlockId(BaseBlocks.BedrockId);
    }

    public WorldTopology Topology { get; }
    public GameContent Content { get; }
    public TerrainGenerator Generator { get; }

    /// <summary>Saved chunks, if this world is backed by a save. Clients have none: the server holds the save.</summary>
    public IChunkStore? Store { get; }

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

    public Chunk GetOrGenerate(ChunkPos pos) => _chunks.GetOrAdd(pos, LoadOrGenerate);

    private Chunk LoadOrGenerate(ChunkPos pos) => Store?.TryLoad(pos) ?? Generator.Generate(pos);

    /// <summary>Chunks in memory with changes not yet written to disk.</summary>
    public List<Chunk> ChunksNeedingSave() => _chunks.Values.Where(c => c.NeedsSave).ToList();

    public bool TryGetChunk(ChunkPos pos, out Chunk chunk) => _chunks.TryGetValue(pos, out chunk!);

    /// <summary>Puts a chunk received from the server in place of whatever is in memory.</summary>
    public void Install(Chunk chunk) => _chunks[chunk.Pos] = chunk;

    /// <summary>Every chunk in memory that differs from the generator.</summary>
    public List<Chunk> ModifiedChunks() => _chunks.Values.Where(c => c.IsModified).ToList();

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

    /// <summary>How the block at a position is turned (<see cref="BlockRotations"/>); 0 for most.</summary>
    public byte GetRotation(BlockPos pos)
    {
        if (!Topology.Contains(pos))
            return 0;
        pos = Topology.Canonicalize(pos);
        var (x, y, z) = Topology.LocalInChunk(pos);
        return GetOrGenerate(Topology.ChunkOf(pos)).GetRotation(x, y, z);
    }

    /// <summary>Whether a player has dug or placed this cell (it is no longer as generated).</summary>
    public bool IsWorked(BlockPos pos)
    {
        if (!Topology.Contains(pos))
            return false;
        var (x, y, z) = Topology.LocalInChunk(pos);
        return GetOrGenerate(Topology.ChunkOf(pos)).IsWorked(x, y, z);
    }

    /// <summary>
    /// Sets a block. Returns false if the position is outside the world or nothing changed.
    /// <paramref name="worked"/>: a player's edit (drawn crisp, never felled as a tree); false for
    /// natural blocks, such as a tree grown by a tool. <paramref name="rotation"/>: how it's turned
    /// (<see cref="Content.BlockRotations"/>). Changing only the rotation counts as a change.
    /// </summary>
    public bool SetBlock(BlockPos pos, ushort id, bool worked = true, byte rotation = 0)
    {
        if (!Topology.Contains(pos))
            return false;
        pos = Topology.Canonicalize(pos);
        var chunk = GetOrGenerate(Topology.ChunkOf(pos));
        var (x, y, z) = Topology.LocalInChunk(pos);
        var old = chunk.Get(x, y, z);
        if (Content.RotationTable[id] == BlockRotation.None)
            rotation = 0;
        else
            rotation = (byte)(rotation % BlockRotations.Count(Content.RotationTable[id]));
        if (old == id && chunk.GetRotation(x, y, z) == rotation)
            return false;
        chunk.Set(x, y, z, id, worked, rotation);
        BlockChanged?.Invoke(pos, old, id);
        return true;
    }

    /// <summary>
    /// Drops a chunk from memory if it can be brought back exactly: unmodified chunks regenerate,
    /// and modified ones reload from the save once written. Unsaved changes always stay.
    /// </summary>
    public bool TryUnload(ChunkPos pos) =>
        _chunks.TryGetValue(pos, out var chunk) &&
        !chunk.NeedsSave && (!chunk.IsModified || Store is not null) &&
        _chunks.TryRemove(pos, out _);
}
