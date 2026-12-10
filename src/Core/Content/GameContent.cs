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
    private bool[] _cutout = [];
    private ushort[] _lightEmit = [];
    private ushort[] _lightCost = [];
    private bool[] _falls = [];
    private bool[] _branches = [];
    private BlockRotation[] _rotation = [];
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
        Fluids = new Registry<Fluids.FluidType>(ResourceId.Base("fluid"));
        Biomes = new Registry<BiomeType>(ResourceId.Base("biome"));
    }

    public Registry<BlockType> Blocks { get; }
    public TagSet<BlockType> BlockTags { get; }
    public Registry<ItemType> Items { get; }
    public TagSet<ItemType> ItemTags { get; }
    public Registry<Recipe> Recipes { get; }
    /// <summary>Physical materials (see <see cref="PhysicsMaterials"/>); blocks point at these.</summary>
    public Registry<PhysicsMaterial> Materials { get; }

    /// <summary>Liquids (see <see cref="Fluids.BaseFluids"/>). A fluid's type number in a cell is its runtime ID + 1.</summary>
    public Registry<Fluids.FluidType> Fluids { get; }

    /// <summary>Kinds of land (see <see cref="BaseBiomes"/>), in registration order.</summary>
    public Registry<BiomeType> Biomes { get; }

    /// <summary>Air is always runtime ID 0, so a zero-filled chunk is empty.</summary>
    public const ushort Air = 0;

    public static GameContent CreateBase()
    {
        var content = new GameContent();
        PhysicsMaterials.Register(content);
        BaseBlocks.Register(content);
        Automs.Core.Fluids.BaseFluids.Register(content);
        BaseItems.Register(content);
        BaseRecipes.Register(content);
        BaseBiomes.Register(content);
        content.Freeze();
        return content;
    }

    public void Freeze()
    {
        Blocks.Freeze();
        Items.Freeze();
        Recipes.Freeze();
        Materials.Freeze();
        Fluids.Freeze();
        Biomes.Freeze();
        var errors = BlockTags.Bind().Concat(ItemTags.Bind()).ToList();
        if (Blocks.Count > ushort.MaxValue)
            errors.Add("Too many block types.");
        if (Blocks.Count == 0 || Blocks.Get(Air).Id != BaseBlocks.AirId)
            errors.Add("base:air must be the first registered block.");

        _blocks = Blocks.Select(e => e.Value).ToArray();
        _items = Items.Select(e => e.Value).ToArray();
        _solid = _blocks.Select(b => b.IsSolid).ToArray();
        _cutout = _blocks.Select(b => b.IsSolid && b.Cutout).ToArray();
        _lightEmit = _blocks.Select(b => Lighting.LightLevels.Pack(0, b.Light.R, b.Light.G, b.Light.B)).ToArray();
        _lightCost = _blocks.Select(b =>
        {
            var filter = b.LightFilter ?? (!b.IsSolid ? ((byte)0, (byte)0, (byte)0) : b.Cutout ? ((byte)1, (byte)1, (byte)1) : ((byte)15, (byte)15, (byte)15));
            // The sky channel: what the colour channels lose at the least (sunlight through red glass is dimmed red light,
            // the shader colours sky by the day, so the sky channel takes the clearest colour).
            var sky = Math.Min(filter.Item1, Math.Min(filter.Item2, filter.Item3));
            return Lighting.LightLevels.Pack(sky, filter.Item1, filter.Item2, filter.Item3);
        }).ToArray();
        _falls = _blocks.Select(b => b.IsSolid && b.Falls).ToArray();
        _branches = _blocks.Select(b => b.IsSolid && b.Branches).ToArray();
        _rotation = _blocks.Select(b => b.Rotation).ToArray();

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

        if (Fluids.Count > Automs.Core.Fluids.Fluid.MaxTypes)
            errors.Add("Too many fluids.");
        _fluids = [null!, .. Fluids.Select(e => e.Value)];
        _fluidReactions = new (byte, ushort, ushort)[_fluids.Length];
        foreach (var entry in Fluids)
            if (entry.Value.Reacts is { } reacts)
            {
                if (!Fluids.TryGet(reacts.Other, out var other) || !Blocks.TryGet(reacts.BecomesWhenFull, out var full) || !Blocks.TryGet(reacts.BecomesWhenShallow, out var shallow))
                    errors.Add($"Fluid {entry.Id} reacts with something not registered.");
                else
                    _fluidReactions[entry.RuntimeId + 1] = ((byte)(other.RuntimeId + 1), (ushort)full.RuntimeId, (ushort)shallow.RuntimeId);
            }

        if (errors.Count > 0)
            throw new InvalidOperationException("Content errors:\n" + string.Join("\n", errors));
    }

    public ushort BlockId(ResourceId id) => (ushort)Blocks.Get(id).RuntimeId;

    /// <summary>A fluid's type number as cells store it (runtime ID + 1; 0 is no fluid).</summary>
    public byte FluidId(ResourceId id) => (byte)(Fluids.Get(id).RuntimeId + 1);

    /// <summary>A fluid by its type number (1 and up).</summary>
    public Fluids.FluidType FluidType(byte type) => _fluids[type];

    /// <summary>
    /// What a fluid does where it meets another: the other fluid's type number (0 for none) and the
    /// block a full or a shallow cell of it becomes.
    /// </summary>
    public (byte Other, ushort Full, ushort Shallow) FluidReaction(byte type) => _fluidReactions[type];

    private Fluids.FluidType[] _fluids = [];
    private (byte Other, ushort Full, ushort Shallow)[] _fluidReactions = [];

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

    public ReadOnlySpan<bool> CutoutTable => _cutout;

    /// <summary>Light each block gives off, packed as <see cref="Lighting.LightLevels"/> (sky channel 0).</summary>
    public ReadOnlySpan<ushort> LightEmitTable => _lightEmit;

    /// <summary>What light loses through each block beyond the step's own level, packed per channel (15: stops it).</summary>
    public ReadOnlySpan<ushort> LightCostTable => _lightCost;
    public ReadOnlySpan<bool> FallsTable => _falls;

    /// <summary>Blocks that grow as branches (see <see cref="World.Branches"/>).</summary>
    public ReadOnlySpan<bool> BranchTable => _branches;
    public ReadOnlySpan<BlockRotation> RotationTable => _rotation;
}
