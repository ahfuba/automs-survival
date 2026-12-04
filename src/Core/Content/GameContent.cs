using Automs.Core.Crafting;
using Automs.Core.Ids;
using Automs.Core.Items;
using Automs.Core.Physics;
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
    private byte[] _meshGroup = [];
    private bool[] _cutout = [];
    private BlockRotation[] _rotation = [];
    private float[] _jaggedness = [];
    private int[] _blendPriority = [];
    private float[] _blendReach = [];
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
        Recipes = new Registry<Recipe>(ResourceId.Base("recipe"));
        Materials = new Registry<PhysicsMaterial>(ResourceId.Base("material"));
    }

    public Registry<BlockType> Blocks { get; }
    public TagSet<BlockType> BlockTags { get; }
    public Registry<ItemType> Items { get; }
    public TagSet<ItemType> ItemTags { get; }
    public Registry<Recipe> Recipes { get; }
    /// <summary>Physical materials (see <see cref="PhysicsMaterials"/>); blocks point at these.</summary>
    public Registry<PhysicsMaterial> Materials { get; }

    /// <summary>
    /// Tree shapes built and saved by players, which the world grows instead of the built-in ones.
    /// Set before creating a world: generation reads them once, and every player in a game needs
    /// the same ones (clients grow untouched trees themselves).
    /// </summary>
    public IReadOnlyList<World.Generation.TreeDesign> TreeDesigns { get; set; } = [];

    /// <summary>Air is always runtime ID 0, so a zero-filled chunk is empty.</summary>
    public const ushort Air = 0;

    public static GameContent CreateBase()
    {
        var content = new GameContent();
        PhysicsMaterials.Register(content);
        BaseBlocks.Register(content);
        BaseItems.Register(content);
        BaseRecipes.Register(content);
        content.Freeze();
        return content;
    }

    public void Freeze()
    {
        Blocks.Freeze();
        Items.Freeze();
        Recipes.Freeze();
        Materials.Freeze();
        var errors = BlockTags.Bind().Concat(ItemTags.Bind()).ToList();
        if (Blocks.Count > ushort.MaxValue)
            errors.Add("Too many block types.");
        if (Blocks.Count == 0 || Blocks.Get(Air).Id != BaseBlocks.AirId)
            errors.Add("base:air must be the first registered block.");

        _blocks = Blocks.Select(e => e.Value).ToArray();
        _items = Items.Select(e => e.Value).ToArray();
        _solid = _blocks.Select(b => b.IsSolid).ToArray();
        _smoothness = _blocks.Select(b => Math.Clamp(b.Smoothness, 0f, 1f)).ToArray();
        _meshGroup = _blocks.Select(b => (byte)Math.Clamp(b.MeshGroup, 0, 255)).ToArray();
        _cutout = _blocks.Select(b => b.IsSolid && b.Cutout).ToArray();
        _rotation = _blocks.Select(b => b.Rotation).ToArray();
        _jaggedness = _blocks.Select(b => Math.Clamp(b.Jaggedness, 0f, 1f)).ToArray();
        _blendPriority = _blocks.Select(b => b.IsSolid ? Math.Max(0, b.BlendPriority) : 0).ToArray();
        _blendReach = _blocks.Select(b => Math.Clamp(b.BlendReach, 0f, 1f)).ToArray();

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

        foreach (var recipe in Recipes)
            errors.AddRange(recipe.Value.Resolve(this).Select(e => $"Recipe {recipe.Id}: {e}."));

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

    /// <summary>The first recipe a crafting grid matches, and what it makes. Grid is size × size, row by row.</summary>
    public (Recipe Recipe, ItemStack Result)? MatchRecipe(ReadOnlySpan<ItemStack> grid, int size)
    {
        foreach (var entry in Recipes)
            if (entry.Value.Matches(grid, size))
                return (entry.Value, new ItemStack(entry.Value.ResultItem, entry.Value.ResultCount));
        return null;
    }

    /// <summary>A lookup table from runtime ID to solidity, for tight loops on worker threads.</summary>
    public ReadOnlySpan<bool> SolidTable => _solid;

    public ReadOnlySpan<float> SmoothnessTable => _smoothness;
    public ReadOnlySpan<byte> MeshGroupTable => _meshGroup;
    public ReadOnlySpan<bool> CutoutTable => _cutout;
    public ReadOnlySpan<BlockRotation> RotationTable => _rotation;
    public ReadOnlySpan<float> JaggednessTable => _jaggedness;
    public ReadOnlySpan<int> BlendPriorityTable => _blendPriority;
    public ReadOnlySpan<float> BlendReachTable => _blendReach;
}
