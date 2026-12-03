using Automs.Core.Ids;
using Automs.Core.Registries;
using Automs.Core.Tags;

namespace Automs.Core.Content;

/// <summary>
/// All registered content for a running game. Built once at startup, then frozen.
/// Block runtime IDs are <see cref="ushort"/> so a chunk cell takes two bytes.
/// </summary>
public sealed class GameContent
{
    /// <summary>Returned by lookups that find no item.</summary>
    public const int NoItem = -1;

    private bool[] _solid = [];
    private float[] _smoothness = [];
    private float[] _jaggedness = [];
    private BlockType[] _blocks = [];
    private ItemType[] _items = [];
    private int[] _blockDrops = [];
    private int[] _itemBlocks = [];

    public GameContent()
    {
        Blocks = new Registry<BlockType>(ResourceId.Base("block"));
        BlockTags = new TagSet<BlockType>(Blocks);
        Items = new Registry<ItemType>(ResourceId.Base("item"));
        ItemTags = new TagSet<ItemType>(Items);
    }

    public Registry<BlockType> Blocks { get; }
    public TagSet<BlockType> BlockTags { get; }
    public Registry<ItemType> Items { get; }
    public TagSet<ItemType> ItemTags { get; }

    /// <summary>Air is always runtime ID 0, so a zero-filled chunk is empty.</summary>
    public const ushort Air = 0;

    public static GameContent CreateBase()
    {
        var content = new GameContent();
        BaseBlocks.Register(content);
        BaseItems.Register(content);
        content.Freeze();
        return content;
    }

    public void Freeze()
    {
        Blocks.Freeze();
        Items.Freeze();
        var errors = BlockTags.Bind().Concat(ItemTags.Bind()).ToList();
        if (Blocks.Count > ushort.MaxValue)
            errors.Add("Too many block types.");
        if (Blocks.Count == 0 || Blocks.Get(Air).Id != BaseBlocks.AirId)
            errors.Add("base:air must be the first registered block.");

        _blocks = Blocks.Select(e => e.Value).ToArray();
        _items = Items.Select(e => e.Value).ToArray();
        _solid = _blocks.Select(b => b.IsSolid).ToArray();
        _smoothness = _blocks.Select(b => Math.Clamp(b.Smoothness, 0f, 1f)).ToArray();
        _jaggedness = _blocks.Select(b => Math.Clamp(b.Jaggedness, 0f, 1f)).ToArray();

        _blockDrops = Blocks.Select(e =>
        {
            if (!e.Value.DropsItem)
                return NoItem;
            var drop = e.Value.Drops ?? e.Id;
            if (Items.TryGet(drop, out var item))
                return item.RuntimeId;
            if (e.Value.Drops is not null)
                errors.Add($"Block {e.Id} drops {drop}, which is not a registered item.");
            return NoItem;
        }).ToArray();
        _itemBlocks = Items.Select(e =>
        {
            if (e.Value.PlacesBlock is not { } block)
                return -1;
            if (Blocks.TryGet(block, out var entry))
                return entry.RuntimeId;
            errors.Add($"Item {e.Id} places {block}, which is not a registered block.");
            return -1;
        }).ToArray();
        foreach (var entry in Items)
            if (entry.Value.MaxStack < 1)
                errors.Add($"Item {entry.Id} has a stack size below 1.");

        if (errors.Count > 0)
            throw new InvalidOperationException("Content errors:\n" + string.Join("\n", errors));
    }

    public ushort BlockId(ResourceId id) => (ushort)Blocks.Get(id).RuntimeId;

    public BlockType Block(ushort runtimeId) => _blocks[runtimeId];

    public bool IsSolid(ushort runtimeId) => _solid[runtimeId];

    public int ItemId(ResourceId id) => Items.Get(id).RuntimeId;

    public ItemType Item(int runtimeId) => _items[runtimeId];

    public bool IsItem(int runtimeId) => (uint)runtimeId < (uint)_items.Length;

    /// <summary>The item a block drops when broken, or <see cref="NoItem"/>.</summary>
    public int DropOf(ushort block) => _blockDrops[block];

    /// <summary>The block an item places, or -1 if it is not a block item.</summary>
    public int BlockOf(int item) => _itemBlocks[item];

    /// <summary>A lookup table from runtime ID to solidity, for tight loops on worker threads.</summary>
    public ReadOnlySpan<bool> SolidTable => _solid;

    public ReadOnlySpan<float> SmoothnessTable => _smoothness;
    public ReadOnlySpan<float> JaggednessTable => _jaggedness;
}
