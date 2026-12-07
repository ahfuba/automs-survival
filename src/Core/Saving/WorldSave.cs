using System.Text.Json;
using System.Text.Json.Serialization;
using Automs.Core.Content;
using Automs.Core.World;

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
            var created = new WorldSave(directory, newSettings, content) { IsNew = true };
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

        var save = new WorldSave(directory, meta.Settings, content);
        save.ReadPlayers();
        save.ReadItems();
        return save;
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
            JsonSerializer.Serialize(new WorldMeta { FormatVersion = FormatVersion, Settings = Settings }, Json));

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
