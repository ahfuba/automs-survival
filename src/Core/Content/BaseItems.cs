using Automs.Core.Ids;
using Automs.Core.Tags;
using Automs.Core.World;

namespace Automs.Core.Content;

/// <summary>
/// The base game's items. Every breakable terrain block gets an item of the same name: an amount
/// of that material, counted in cells and shown as 1 m blocks plus a part-block. Plus sticks and the first tools.
/// </summary>
public static class BaseItems
{
    public static readonly ResourceId StickId = ResourceId.Base("stick");
    public static readonly ResourceId WoodenPickaxeId = ResourceId.Base("wooden_pickaxe");
    public static readonly ResourceId StonePickaxeId = ResourceId.Base("stone_pickaxe");
    public static readonly ResourceId BucketId = ResourceId.Base("bucket");
    public static readonly ResourceId WaterBucketId = ResourceId.Base("water_bucket");
    public static readonly ResourceId LavaBucketId = ResourceId.Base("lava_bucket");
    public static readonly ResourceId OilBucketId = ResourceId.Base("crude_oil_bucket");
    public static readonly ResourceId HotWaterBucketId = ResourceId.Base("hot_spring_water_bucket");
    public static readonly ResourceId MudBucketId = ResourceId.Base("mud_bucket");
    public static readonly ResourceId BrineBucketId = ResourceId.Base("brine_bucket");
    public static readonly ResourceId PhysgunId = ResourceId.Base("physgun");

    /// <summary>A slot holds 64 m³ (64,000 L) of a material.</summary>
    public const int MaterialStack = 64 * Grid.CellsPerBlock;

    public static void Register(GameContent content)
    {
        foreach (var entry in content.Blocks)
        {
            var block = entry.Value;
            if (!block.IsSolid || !block.IsBreakable)
                continue;
            content.Items.Register(entry.Id, new ItemType { PlacesBlock = entry.Id, Measured = true, MaxStack = MaterialStack, Color = block.Color });
        }

        content.Items.Register(StickId, new ItemType { Buoyancy = 1.6f, Color = (0.45f, 0.32f, 0.18f) });
        content.Items.Register(WoodenPickaxeId, new ItemType { Buoyancy = 1.3f, Tool = new ToolInfo(Grid.BlockCells, BaseBlocks.MineablePickaxe, 2f), MaxStack = 1, Color = (0.55f, 0.40f, 0.24f) });
        content.Items.Register(StonePickaxeId, new ItemType { Tool = new ToolInfo(Grid.BlockCells, BaseBlocks.MineablePickaxe, 4f), MaxStack = 1, Color = (0.48f, 0.48f, 0.50f) });

        content.Items.Register(BucketId, new ItemType { Bucket = new BucketInfo(null), Buoyancy = 1.3f, MaxStack = 16, Color = (0.62f, 0.64f, 0.68f) });
        content.Items.Register(WaterBucketId, new ItemType { Bucket = new BucketInfo(Fluids.BaseFluids.WaterId), MaxStack = 1, Color = (0.25f, 0.45f, 0.75f) });
        content.Items.Register(LavaBucketId, new ItemType { Bucket = new BucketInfo(Fluids.BaseFluids.LavaId), MaxStack = 1, Color = (0.95f, 0.45f, 0.10f) });
        content.Items.Register(OilBucketId, new ItemType { Bucket = new BucketInfo(Fluids.BaseFluids.OilId), MaxStack = 1, Color = (0.10f, 0.09f, 0.08f) });
        content.Items.Register(HotWaterBucketId, new ItemType { Bucket = new BucketInfo(Fluids.BaseFluids.HotWaterId), MaxStack = 1, Color = (0.35f, 0.72f, 0.74f) });
        content.Items.Register(MudBucketId, new ItemType { Bucket = new BucketInfo(Fluids.BaseFluids.MudId), MaxStack = 1, Color = (0.38f, 0.28f, 0.18f) });
        content.Items.Register(BrineBucketId, new ItemType { Bucket = new BucketInfo(Fluids.BaseFluids.BrineId), MaxStack = 1, Color = (0.60f, 0.70f, 0.66f) });
        content.Items.Register(PhysgunId, new ItemType { Physgun = true, MaxStack = 1, Color = (0.30f, 0.80f, 1.00f) });

        // Item tags mirror the block tags, so recipes can ask for "any logs" or "any planks".
        content.ItemTags.Define(BaseBlocks.Logs, [TagEntry.Parse("base:oak_log"), TagEntry.Parse("base:pine_log")]);
        content.ItemTags.Define(BaseBlocks.Planks, [TagEntry.Parse("base:oak_planks"), TagEntry.Parse("base:pine_planks")]);
    }
}
