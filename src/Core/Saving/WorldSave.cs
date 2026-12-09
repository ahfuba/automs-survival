using System.Text.Json;
using System.Text.Json.Serialization;
using Automs.Core.Content;
using Automs.Core.World;
using Automs.Core.World.Generation;

namespace Automs.Core.Saving;

/// <summary>A player's saved state. Keyed by name until there are real accounts.</summary>
public sealed record PlayerRecord
{
    public required string Name { get; init; }
    public double X { get; init; }
    public double Y { get; init; }
    public double Z { get; init; }
    public float Yaw { get; init; }
    public float Pitch { get; init; }
    public bool Creative { get; init; }
    public List<SlotRecord>? Inventory { get; init; }

    /// <summary>What was held on the mouse cursor when saved.</summary>
    public StackRecord? Cursor { get; init; }
}

/// <summary>
/// One saved world on disk: a folder with <c>world.json</c> (settings and seed),
/// <c>players.json</c>, <c>items.json</c> (items and bodies lying around, and impact damage) and a <c>regions</c> folder of modified chunks.
/// </summary>
/// <remarks>
/// Every file carries a format version. When a format changes, a migration step will upgrade
/// old worlds when they are opened, so saves are never lost to an update.
/// </remarks>
public sealed class WorldSave
{
    /// <summary>3: 1 m blocks with grown trees (the quarter-metre grid of format 2 and older worlds are not read).</summary>
    public const int FormatVersion = 3;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Dictionary<string, PlayerRecord> _players = new(StringComparer.OrdinalIgnoreCase);

    private WorldSave(string directory, WorldSettings settings, GameContent content)
    {
        Directory = directory;
        Settings = settings;
        Chunks = new RegionStore(Path.Combine(directory, "regions"), content, settings.ChunkSize);
    }

    public string Directory { get; }
    public WorldSettings Settings { get; }
    public RegionStore Chunks { get; }

    /// <summary>True when the world was created by this call rather than loaded.</summary>
    public bool IsNew { get; private set; }

    /// <summary>
    /// Opens the world in <paramref name="directory"/>, or creates it with <paramref name="newSettings"/>
    /// if there is none. An existing world keeps its own settings (and seed).
    /// </summary>
    public static WorldSave OpenOrCreate(string directory, WorldSettings newSettings, GameContent content)
    {
        System.IO.Directory.CreateDirectory(directory);
        var metaPath = Path.Combine(directory, "world.json");
        if (!File.Exists(metaPath))
        {
            newSettings.Validate();
            var created = new WorldSave(directory, newSettings, content) { IsNew = true, GeneratorVersion = TerrainGenerator.Version };
            created.WriteMeta();
            return created;
        }

        var meta = JsonSerializer.Deserialize<WorldMeta>(File.ReadAllText(metaPath), Json)
            ?? throw new InvalidDataException($"{metaPath} is empty.");
        if (meta.FormatVersion > FormatVersion)
            throw new InvalidDataException(
                $"This world was saved by a newer version (format {meta.FormatVersion}); this build reads up to {FormatVersion}.");
        if (meta.FormatVersion < 3)
            throw new InvalidDataException(
                "This world was made by an older version (a different block grid); it can't be opened. Start a new world.");
        // Later formats would be migrated here.

        var save = new WorldSave(directory, meta.Settings, content) { GeneratorVersion = meta.Generator };
        save.ReadPlayers();
        save.ReadItems();
        return save;
    }

    /// <summary>The generation rules (<see cref="TerrainGenerator.Version"/>) the saved chunks were made with.</summary>
    public int GeneratorVersion { get; private set; }

    /// <summary>
    /// Brings a world saved under older generation rules up to date: every saved chunk is made
    /// again from the seed under the rules of today, and only what players did to it (the cells
    /// they dug or placed, see <see cref="Chunk.IsWorked"/>) is laid back over it. Everything else
    /// a chunk was saved for (water that flowed, trees that fell, the old ground itself) follows
    /// the new rules, so no slab of old land is left standing beside new land; chunks no player
    /// touched leave the save. Builds keep their place (where the ground under one moved, the
    /// build stands as it was). Does nothing when the rules are the same.
    /// </summary>
    /// <returns>How many saved chunks were kept (with player work) and dropped.</returns>
    public (int Kept, int Dropped) UpgradeTerrain(TerrainGenerator generator)
    {
        if (GeneratorVersion == TerrainGenerator.Version)
            return (0, 0);
        var kept = new List<Chunk>();
        var dropped = new List<ChunkPos>();
        foreach (var pos in Chunks.AllSavedChunks())
        {
            var old = Chunks.TryLoad(pos);
            if (old is null || !old.HasWorkedCells)
            {
                dropped.Add(pos);
                continue;
            }
            var fresh = generator.Generate(pos);
            var size = old.Size;
            for (var z = 0; z < size; z++)
            for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
                if (old.IsWorked(x, y, z))
                {
                    fresh.Set(x, y, z, old.Get(x, y, z), worked: true, old.GetRotation(x, y, z), old.GetShape(x, y, z));
                    if (fresh.Fluids is not null)
                        fresh.SetFluid(fresh.Index(x, y, z), old.GetFluid(x, y, z));
                }
            kept.Add(fresh);
        }
        Chunks.Remove(dropped);
        Chunks.Save(kept);
        GeneratorVersion = TerrainGenerator.Version;
        WriteMeta();
        return (kept.Count, dropped.Count);
    }

    /// <summary>Items lying in the world. Set before <see cref="Save"/>; filled when a world is opened.</summary>
    public List<DroppedItemRecord> Items { get; set; } = [];

    /// <summary>Block bodies lying in the world (or still falling). Saved with the items.</summary>
    public List<BlockBodyRecord> Bodies { get; set; } = [];

    /// <summary>Impact damage in world cells. Set before <see cref="Save"/>; filled when a world is opened.</summary>
    public List<GroundDamageRecord> GroundDamage { get; set; } = [];

    public PlayerRecord? FindPlayer(string name) => _players.GetValueOrDefault(name);

    public void SetPlayer(PlayerRecord record) => _players[record.Name] = record;

    /// <summary>Writes unsaved chunks and all player records.</summary>
    public int Save(VoxelWorld world)
    {
        var dirty = world.ChunksNeedingSave();
        Chunks.Save(dirty);
        WriteAtomic(Path.Combine(Directory, "players.json"),
            JsonSerializer.Serialize(new PlayersFile { FormatVersion = FormatVersion, Players = [.. _players.Values] }, Json));
        WriteAtomic(Path.Combine(Directory, "items.json"),
            JsonSerializer.Serialize(new ItemsFile { FormatVersion = FormatVersion, Items = Items, Bodies = Bodies, GroundDamage = GroundDamage }, Json));
        return dirty.Count;
    }

    private void WriteMeta() =>
        WriteAtomic(Path.Combine(Directory, "world.json"),
            JsonSerializer.Serialize(new WorldMeta { FormatVersion = FormatVersion, Generator = GeneratorVersion, Settings = Settings }, Json));

    private void ReadPlayers()
    {
        var path = Path.Combine(Directory, "players.json");
        if (!File.Exists(path))
            return;
        var file = JsonSerializer.Deserialize<PlayersFile>(File.ReadAllText(path), Json);
        foreach (var record in file?.Players ?? [])
            _players[record.Name] = record;
    }

    private void ReadItems()
    {
        var path = Path.Combine(Directory, "items.json");
        if (!File.Exists(path))
            return;
        var file = JsonSerializer.Deserialize<ItemsFile>(File.ReadAllText(path), Json);
        Items = file?.Items ?? [];
        Bodies = file?.Bodies ?? [];
        GroundDamage = file?.GroundDamage ?? [];
    }

    private static void WriteAtomic(string path, string text)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, path, overwrite: true);
    }

    private sealed class WorldMeta
    {
        public int FormatVersion { get; init; }

        /// <summary>The generation rules the chunks were saved under; worlds from before this was kept are 1.</summary>
        public int Generator { get; init; } = 1;

        public required WorldSettings Settings { get; init; }
    }

    private sealed class ItemsFile
    {
        public int FormatVersion { get; init; }
        public List<DroppedItemRecord> Items { get; init; } = [];
        public List<BlockBodyRecord> Bodies { get; init; } = [];
        public List<GroundDamageRecord> GroundDamage { get; init; } = [];
    }

    private sealed class PlayersFile
    {
        public int FormatVersion { get; init; }
        public List<PlayerRecord> Players { get; init; } = [];
    }
}
