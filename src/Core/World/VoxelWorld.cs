using System.Collections.Concurrent;
using Automs.Core.Content;
using Automs.Core.Fluids;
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
        _loadOrGenerate = LoadOrGenerate;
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

    /// <summary>
    /// Raised once after an edit: the box the changed cells lie in (both corners inclusive). One
    /// event per edit, however many cells it changed (a 1 m break changes 64).
    /// </summary>
    public event Action<BlockPos, BlockPos>? RegionChanged;

    /// <summary>Raised after fluids changed (a flow step, a bucket): the cells that changed.</summary>
    public event Action<IReadOnlyCollection<BlockPos>>? FluidsChanged;

    /// <summary>
    /// Raised when a solid block was put where there was fluid: the cell and the fluid it pushed
    /// out (which the fluid simulation puts somewhere else, so none is lost).
    /// </summary>
    public event Action<BlockPos, Fluid>? FluidDisplaced;

    /// <summary>The fluid in a cell (none outside the world).</summary>
    /// <summary>The fluid in a cell if its chunk is loaded; none otherwise (never generates).</summary>
    public Fluid PeekFluid(BlockPos pos)
    {
        if (!Topology.Contains(pos))
            return Fluid.None;
        pos = Topology.Canonicalize(pos);
        if (!_chunks.TryGetValue(Topology.ChunkOf(pos), out var chunk))
            return Fluid.None;
        var (x, y, z) = Topology.LocalInChunk(pos);
        return chunk.GetFluid(x, y, z);
    }

    public Fluid GetFluid(BlockPos pos)
    {
        if (!Topology.Contains(pos))
            return Fluid.None;
        pos = Topology.Canonicalize(pos);
        var (x, y, z) = Topology.LocalInChunk(pos);
        return GetOrGenerate(Topology.ChunkOf(pos)).GetFluid(x, y, z);
    }

    /// <summary>
    /// Sets the fluid in a cell without raising <see cref="FluidsChanged"/> (raise it once for a
    /// batch with <see cref="RaiseFluids"/>). No fluid goes into solid cells. Returns whether it changed.
    /// </summary>
    public bool WriteFluid(BlockPos pos, Fluid fluid)
    {
        if (!Topology.Contains(pos))
            return false;
        pos = Topology.Canonicalize(pos);
        var chunk = GetOrGenerate(Topology.ChunkOf(pos));
        var (x, y, z) = Topology.LocalInChunk(pos);
        if (!fluid.IsEmpty && Content.IsSolid(chunk.Get(x, y, z)))
            return false;
        return chunk.SetFluid(chunk.Index(x, y, z), fluid);
    }

    /// <summary>Sets the fluid in one cell and raises <see cref="FluidsChanged"/>.</summary>
    public bool SetFluid(BlockPos pos, Fluid fluid)
    {
        if (!WriteFluid(pos, fluid))
            return false;
        FluidsChanged?.Invoke([Topology.Canonicalize(pos)]);
        return true;
    }

    public void RaiseFluids(IReadOnlyCollection<BlockPos> changed)
    {
        if (changed.Count > 0)
            FluidsChanged?.Invoke(changed);
    }

    /// <summary>Whether a chunk position lies inside the world's vertical and north–south bounds (and east–west unless wrapping).</summary>
    public bool ChunkExists(ChunkPos pos)
    {
        var s = ChunkSize;
        return Topology.Contains(new BlockPos(pos.X * s, pos.Y * s, pos.Z * s));
    }

    public Chunk GetOrGenerate(ChunkPos pos)
    {
        if (_chunks.TryGetValue(pos, out var chunk))
            return chunk;
        var made = _loadOrGenerate(pos);
        var stored = _chunks.GetOrAdd(pos, made);
        if (ReferenceEquals(stored, made))
            ChunkAdded?.Invoke(pos);
        return stored;
    }

    /// <summary>
    /// A chunk as it is, to read: the one in memory, else loaded from the save or generated
    /// without keeping it. Don't change what this returns.
    /// </summary>
    public Chunk Peek(ChunkPos pos) => _chunks.TryGetValue(pos, out var chunk) ? chunk : LoadOrGenerate(pos);

    /// <summary>Raised when a chunk comes into memory (loaded or generated). May be raised on any thread.</summary>
    public event Action<ChunkPos>? ChunkAdded;

    /// <summary>Raised when a chunk leaves memory. May be raised on any thread.</summary>
    public event Action<ChunkPos>? ChunkRemoved;

    /// <summary><see cref="LoadOrGenerate"/> as a delegate made once (a method group allocates one per call).</summary>
    private readonly Func<ChunkPos, Chunk> _loadOrGenerate;

    private Chunk LoadOrGenerate(ChunkPos pos) => Store?.TryLoad(pos) ?? Generator.Generate(pos);

    /// <summary>Chunks in memory with changes not yet written to disk.</summary>
    public List<Chunk> ChunksNeedingSave() => _chunks.Values.Where(c => c.NeedsSave).ToList();

    public bool TryGetChunk(ChunkPos pos, out Chunk chunk) => _chunks.TryGetValue(pos, out chunk!);

    /// <summary>Puts a chunk received from the server in place of whatever is in memory.</summary>
    public void Install(Chunk chunk)
    {
        _chunks[chunk.Pos] = chunk;
        ChunkAdded?.Invoke(chunk.Pos);
    }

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

    /// <summary>A cell's shape: how thick a branch is (<see cref="Branches"/>); 0 for a whole block.</summary>
    public byte GetShape(BlockPos pos)
    {
        if (!Topology.Contains(pos))
            return 0;
        pos = Topology.Canonicalize(pos);
        var (x, y, z) = Topology.LocalInChunk(pos);
        return GetOrGenerate(Topology.ChunkOf(pos)).GetShape(x, y, z);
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
    /// Sets one cell. Returns false if the position is outside the world or nothing changed.
    /// <paramref name="worked"/>: a player's edit (never felled as a tree); false for natural
    /// blocks, such as a tree grown by a tool. <paramref name="rotation"/>: how it's turned
    /// (<see cref="Content.BlockRotations"/>). <paramref name="shape"/>: branch thickness
    /// (<see cref="Branches"/>). Changing only the rotation or shape counts as a change.
    /// </summary>
    public bool SetBlock(BlockPos pos, ushort id, bool worked = true, byte rotation = 0, byte shape = 0)
    {
        if (!Write(pos, id, worked, rotation, shape))
            return false;
        RegionChanged?.Invoke(pos, pos);
        return true;
    }

    /// <summary>
    /// Sets many cells to one block as a single edit (one <see cref="RegionChanged"/>). Returns
    /// the cells that changed.
    /// </summary>
    public List<BlockPos> SetCells(IEnumerable<BlockPos> cells, ushort id, bool worked = true, byte rotation = 0, byte shape = 0)
    {
        var changed = new List<BlockPos>();
        Chunk? chunk = null;
        var chunkPos = default(ChunkPos);
        foreach (var cell in cells)
        {
            if (!Topology.Contains(cell))
                continue;
            var pos = Topology.Canonicalize(cell);
            // Consecutive cells are mostly in the same chunk: look it up only when that changes.
            var at = Topology.ChunkOf(pos);
            if (chunk is null || at != chunkPos)
            {
                chunk = GetOrGenerate(at);
                chunkPos = at;
            }
            if (WriteIn(chunk, pos, id, worked, rotation, shape))
                changed.Add(pos);
        }
        RaiseFor(changed);
        return changed;
    }

    /// <summary>
    /// Raises <see cref="RegionChanged"/> around cells that were changed without it (e.g. by
    /// <see cref="Write"/>): once per chunk they're in, around the ones in it. One box around all
    /// of a felled tree's cells spanned dozens of chunks it never touched, and every one of them
    /// was remeshed.
    /// </summary>
    public void RaiseFor(IReadOnlyCollection<BlockPos> changed)
    {
        if (changed.Count == 0)
            return;
        var boxes = new Dictionary<ChunkPos, (BlockPos Min, BlockPos Max)>();
        foreach (var p in changed)
        {
            var chunk = Topology.ChunkOf(p);
            boxes[chunk] = boxes.TryGetValue(chunk, out var box)
                ? (new BlockPos(Math.Min(box.Min.X, p.X), Math.Min(box.Min.Y, p.Y), Math.Min(box.Min.Z, p.Z)),
                    new BlockPos(Math.Max(box.Max.X, p.X), Math.Max(box.Max.Y, p.Y), Math.Max(box.Max.Z, p.Z)))
                : (p, p);
        }
        foreach (var (min, max) in boxes.Values)
            RegionChanged?.Invoke(min, max);
    }

    /// <summary>Sets one cell without raising <see cref="RegionChanged"/> (batch edits raise it once with <see cref="RaiseFor"/>).</summary>
    public bool Write(BlockPos pos, ushort id, bool worked = true, byte rotation = 0, byte shape = 0)
    {
        if (!Topology.Contains(pos))
            return false;
        pos = Topology.Canonicalize(pos);
        return WriteIn(GetOrGenerate(Topology.ChunkOf(pos)), pos, id, worked, rotation, shape);
    }

    /// <summary><see cref="Write"/> into the chunk <paramref name="pos"/> (inside the world, canonical) lies in.</summary>
    private bool WriteIn(Chunk chunk, BlockPos pos, ushort id, bool worked, byte rotation, byte shape)
    {
        if (!Content.BranchTable[id] || shape >= Branches.FullWidth)
            shape = 0; // only branches take shapes
        var (x, y, z) = Topology.LocalInChunk(pos);
        var old = chunk.Get(x, y, z);
        if (Content.RotationTable[id] == BlockRotation.None)
            rotation = 0;
        else
            rotation = (byte)(rotation % BlockRotations.Count(Content.RotationTable[id]));
        if (old == id && chunk.GetRotation(x, y, z) == rotation && chunk.GetShape(x, y, z) == shape)
            return false;
        chunk.Set(x, y, z, id, worked, rotation, shape);
        if (Content.IsSolid(id) && chunk.GetFluid(x, y, z) is { IsEmpty: false } fluid)
        {
            // A block put into water pushes it out.
            chunk.SetFluid(chunk.Index(x, y, z), Fluid.None);
            FluidDisplaced?.Invoke(pos, fluid);
            FluidsChanged?.Invoke([pos]);
        }
        return true;
    }

    /// <summary>Every cell of a box, corners inclusive, lowest layer first.</summary>
    public static IEnumerable<BlockPos> Box(BlockPos min, BlockPos max)
    {
        for (var y = min.Y; y <= max.Y; y++)
        for (var z = min.Z; z <= max.Z; z++)
        for (var x = min.X; x <= max.X; x++)
            yield return new BlockPos(x, y, z);
    }

    /// <summary>
    /// Drops a chunk from memory if it can be brought back exactly: unmodified chunks regenerate,
    /// and modified ones reload from the save once written. Unsaved changes always stay.
    /// </summary>
    public bool TryUnload(ChunkPos pos)
    {
        if (!_chunks.TryGetValue(pos, out var chunk) || chunk.NeedsSave || (chunk.IsModified && Store is null) || !_chunks.TryRemove(pos, out _))
            return false;
        ChunkRemoved?.Invoke(pos);
        return true;
    }
}
