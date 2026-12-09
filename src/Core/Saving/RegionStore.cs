using System.Collections.Concurrent;
using System.IO.Compression;
using Automs.Core.Content;
using Automs.Core.World;

namespace Automs.Core.Saving;

/// <summary>Where saved chunks come from and go to. The world asks it before generating a chunk.</summary>
public interface IChunkStore
{
    /// <summary>Loads a saved chunk, or returns null if it was never saved (so it should be generated).</summary>
    Chunk? TryLoad(ChunkPos pos);

    /// <summary>Writes chunks to disk and marks them saved.</summary>
    void Save(IReadOnlyCollection<Chunk> chunks);
}

/// <summary>
/// Stores player-modified chunks in region files, each covering 16 × 16 chunk columns
/// (256 × 256 m, full height). Untouched chunks are never saved; they regenerate from the seed.
/// </summary>
/// <remarks>
/// A region file is a Deflate-compressed list of encoded chunks. Regions are read once and
/// cached; saving rewrites only regions that changed, through a temporary file and a rename,
/// so a crash mid-save never leaves a half-written region. Thread-safe.
/// </remarks>
public sealed class RegionStore : IChunkStore
{
    public const int RegionChunks = 16;
    private const int Magic = 0x31525541; // "AUR1"
    private const int FormatVersion = 1;

    private readonly string _directory;
    private readonly GameContent _content;
    private readonly int _chunkSize;
    private readonly ConcurrentDictionary<(int X, int Z), Lazy<Region>> _regions = new();

    public RegionStore(string directory, GameContent content, int chunkSize)
    {
        _directory = directory;
        _content = content;
        _chunkSize = chunkSize;
        Directory.CreateDirectory(directory);
    }

    /// <summary>Blocks found in saves whose names are not registered any more; they were loaded as air.</summary>
    public int MissingBlocks => _missingBlocks;
    private int _missingBlocks;

    public Chunk? TryLoad(ChunkPos pos)
    {
        var region = GetRegion(pos);
        byte[]? data;
        lock (region)
            region.Chunks.TryGetValue(pos, out data);
        if (data is null)
            return null;
        var chunk = ChunkCodec.Decode(data, pos, _chunkSize, _content, out var missing);
        if (missing > 0)
            Interlocked.Add(ref _missingBlocks, missing);
        return chunk;
    }

    /// <summary>Positions of every chunk saved in this world (reads all region files once).</summary>
    public List<ChunkPos> AllSavedChunks()
    {
        foreach (var file in Directory.GetFiles(_directory, "r.*.region"))
        {
            var parts = Path.GetFileName(file).Split('.');
            if (parts.Length == 4 && int.TryParse(parts[1], out var x) && int.TryParse(parts[2], out var z))
                _regions.GetOrAdd((x, z), k => new Lazy<Region>(() => Read(k)));
        }
        var result = new List<ChunkPos>();
        foreach (var lazy in _regions.Values)
        {
            var region = lazy.Value;
            lock (region)
                result.AddRange(region.Chunks.Keys);
        }
        return result;
    }

    /// <summary>Takes chunks out of the save (they regenerate from the seed again).</summary>
    public void Remove(IEnumerable<ChunkPos> positions)
    {
        var touched = new HashSet<Region>();
        foreach (var pos in positions)
        {
            var region = GetRegion(pos);
            lock (region)
                if (region.Chunks.Remove(pos))
                    touched.Add(region);
        }
        foreach (var region in touched)
            Write(region);
    }

    public void Save(IReadOnlyCollection<Chunk> chunks)
    {
        var touched = new HashSet<Region>();
        foreach (var chunk in chunks)
        {
            var encoded = ChunkCodec.Encode(chunk, _content);
            var region = GetRegion(chunk.Pos);
            lock (region)
                region.Chunks[chunk.Pos] = encoded;
            touched.Add(region);
            chunk.MarkSaved();
        }
        foreach (var region in touched)
            Write(region);
    }

    private Region GetRegion(ChunkPos pos)
    {
        var key = (FloorDiv(pos.X, RegionChunks), FloorDiv(pos.Z, RegionChunks));
        return _regions.GetOrAdd(key, k => new Lazy<Region>(() => Read(k))).Value;
    }

    private string PathFor((int X, int Z) key) => Path.Combine(_directory, $"r.{key.X}.{key.Z}.region");

    private Region Read((int X, int Z) key)
    {
        var region = new Region(key);
        var path = PathFor(key);
        if (!File.Exists(path))
            return region;

        using var file = File.OpenRead(path);
        using var reader = new BinaryReader(file);
        if (reader.ReadInt32() != Magic)
            throw new InvalidDataException($"{path} is not a region file.");
        var version = reader.ReadInt32();
        if (version != FormatVersion)
            throw new InvalidDataException($"{path} has region format {version}; this build reads {FormatVersion}.");

        using var inflate = new DeflateStream(file, CompressionMode.Decompress);
        using var body = new BinaryReader(inflate);
        var count = body.ReadInt32();
        for (var i = 0; i < count; i++)
        {
            var pos = new ChunkPos(body.ReadInt32(), body.ReadInt32(), body.ReadInt32());
            var length = body.ReadInt32();
            region.Chunks[pos] = body.ReadBytes(length);
        }
        return region;
    }

    private void Write(Region region)
    {
        var path = PathFor(region.Key);
        var temp = path + ".tmp";
        lock (region)
        {
            using (var file = File.Create(temp))
            {
                using var writer = new BinaryWriter(file);
                writer.Write(Magic);
                writer.Write(FormatVersion);
                writer.Flush();
                using var deflate = new DeflateStream(file, CompressionLevel.Optimal);
                using var body = new BinaryWriter(deflate);
                body.Write(region.Chunks.Count);
                foreach (var (pos, data) in region.Chunks)
                {
                    body.Write(pos.X);
                    body.Write(pos.Y);
                    body.Write(pos.Z);
                    body.Write(data.Length);
                    body.Write(data);
                }
            }
            File.Move(temp, path, overwrite: true);
        }
    }

    private static int FloorDiv(int a, int b) => (int)Math.Floor((double)a / b);

    private sealed class Region((int X, int Z) key)
    {
        public (int X, int Z) Key { get; } = key;
        public Dictionary<ChunkPos, byte[]> Chunks { get; } = [];
    }
}
