namespace Automs.Core.World;

/// <summary>
/// Fast reads of the world's cells for code that reads many near each other (collision, scans,
/// flood fills): it keeps the last chunk it looked in, so most reads skip the chunk lookup.
/// One per thread; cheap to make.
/// </summary>
/// <remarks>
/// With <c>generate</c> false, a chunk not in memory reads as <see cref="Missing"/> instead of
/// being generated on the spot (collision treats it as solid, so nothing falls through ground
/// that hasn't loaded yet).
/// </remarks>
public sealed class CellReader
{
    /// <summary>What a cell in a chunk not in memory reads as, when not generating.</summary>
    public const ushort Missing = ushort.MaxValue;

    private readonly VoxelWorld _world;
    private readonly bool _generate;
    private readonly int _size, _shift, _mask, _minY, _maxY;
    private readonly ushort _bedrock;
    private ChunkPos _lastPos;
    private Chunk? _last;
    private bool _hasLast, _lastMissing;

    public CellReader(VoxelWorld world, bool generate = true)
    {
        _world = world;
        _generate = generate;
        _size = world.ChunkSize;
        _shift = System.Numerics.BitOperations.Log2((uint)_size);
        _mask = _size - 1;
        _minY = world.Topology.Settings.MinY;
        _maxY = world.Topology.Settings.MaxY;
        _bedrock = world.GetBlock(new BlockPos(0, _minY - 1, 0));
    }

    public VoxelWorld World => _world;

    /// <summary>The block in a cell, like <see cref="VoxelWorld.GetBlock"/>.</summary>
    public ushort Get(int x, int y, int z)
    {
        if (y < _minY)
            return _bedrock;
        if (y >= _maxY)
            return Content.GameContent.Air;
        var chunk = ChunkAt(x, y, z, out var missing);
        if (chunk is null)
            return missing ? Missing : Content.GameContent.Air;
        return chunk.Get(x & _mask, y & _mask, z & _mask);
    }

    public ushort Get(BlockPos pos) => Get(pos.X, pos.Y, pos.Z);

    /// <summary>A cell's shape (branch thickness, see <see cref="Branches"/>), like <see cref="VoxelWorld.GetShape"/>.</summary>
    public byte GetShape(BlockPos pos)
    {
        if (pos.Y < _minY || pos.Y >= _maxY)
            return 0;
        return ChunkAt(pos.X, pos.Y, pos.Z, out _) is { } chunk ? chunk.GetShape(pos.X & _mask, pos.Y & _mask, pos.Z & _mask) : (byte)0;
    }

    /// <summary>Whether a player has dug or placed this cell, like <see cref="VoxelWorld.IsWorked"/>.</summary>
    public bool IsWorked(BlockPos pos)
    {
        if (pos.Y < _minY || pos.Y >= _maxY)
            return false;
        return ChunkAt(pos.X, pos.Y, pos.Z, out _) is { } chunk && chunk.IsWorked(pos.X & _mask, pos.Y & _mask, pos.Z & _mask);
    }

    /// <summary>
    /// The chunk a cell lies in, or null: outside the world (<paramref name="missing"/> false), or
    /// not in memory while not generating (<paramref name="missing"/> true).
    /// </summary>
    private Chunk? ChunkAt(int x, int y, int z, out bool missing)
    {
        var pos = new ChunkPos(x >> _shift, y >> _shift, z >> _shift);
        if (_hasLast && pos == _lastPos)
        {
            missing = _lastMissing;
            return _last;
        }
        var cell = new BlockPos(x, y, z);
        Chunk? chunk = null;
        missing = false;
        if (_world.Topology.Contains(cell))
        {
            var canonical = _world.Topology.ChunkOf(cell);
            if (_generate)
                chunk = _world.GetOrGenerate(canonical);
            else if (!_world.TryGetChunk(canonical, out chunk!))
            {
                chunk = null;
                missing = true;
            }
        }
        // Not chunks across the wrap seam, which would be cached under the wrong key.
        if (_world.Topology.ChunkOf(cell) == pos)
        {
            _hasLast = true;
            _lastPos = pos;
            _last = chunk;
            _lastMissing = missing;
        }
        return chunk;
    }

    /// <summary>
    /// Copies a box of cells (both corners inclusive) into <paramref name="into"/>, x fastest,
    /// then z, then y: index <c>x + sizeX * (z + sizeZ * y)</c>. Copies whole rows out of each
    /// chunk instead of reading cell by cell.
    /// </summary>
    public void ReadBox(BlockPos min, BlockPos max, Span<ushort> into)
    {
        var i = 0;
        for (var y = min.Y; y <= max.Y; y++)
        for (var z = min.Z; z <= max.Z; z++)
        {
            var x = min.X;
            while (x <= max.X)
            {
                // The run of this row inside one chunk.
                var end = Math.Min(max.X, (x | _mask));
                var run = end - x + 1;
                var row = into.Slice(i, run);
                if (y < _minY)
                    row.Fill(_bedrock);
                else if (y >= _maxY)
                    row.Fill(Content.GameContent.Air);
                else if (ChunkAt(x, y, z, out var missing) is not { } chunk)
                    row.Fill(missing ? Missing : Content.GameContent.Air);
                else if (chunk.Cells is not { } cells)
                    row.Fill(chunk.Uniform!.Value);
                else
                    cells.AsSpan(chunk.Index(x & _mask, y & _mask, z & _mask), run).CopyTo(row);
                i += run;
                x = end + 1;
            }
        }
    }
}
