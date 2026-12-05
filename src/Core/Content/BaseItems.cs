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
    public static readonly ResourceId ChiselId = ResourceId.Base("chisel");
    public static readonly ResourceId WoodenPickaxeId = ResourceId.Base("wooden_pickaxe");
    public static readonly ResourceId StonePickaxeId = ResourceId.Base("stone_pickaxe");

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

        content.Items.Register(StickId, new ItemType { Color = (0.45f, 0.32f, 0.18f) });
        // The fine tool: breaks and places one quarter-metre cell at a time.
        content.Items.Register(ChiselId, new ItemType { Tool = new ToolInfo(1, null, 1f), MaxStack = 1, Color = (0.62f, 0.64f, 0.70f) });
        content.Items.Register(WoodenPickaxeId, new ItemType { Tool = new ToolInfo(Grid.BlockCells, BaseBlocks.MineablePickaxe, 2f), MaxStack = 1, Color = (0.55f, 0.40f, 0.24f) });
        content.Items.Register(StonePickaxeId, new ItemType { Tool = new ToolInfo(Grid.BlockCells, BaseBlocks.MineablePickaxe, 4f), MaxStack = 1, Color = (0.48f, 0.48f, 0.50f) });

        // Item tags mirror the block tags, so recipes can ask for "any logs" or "any planks".
        content.ItemTags.Define(BaseBlocks.Logs, [TagEntry.Parse("base:oak_log"), TagEntry.Parse("base:pine_log")]);
        content.ItemTags.Define(BaseBlocks.Planks, [TagEntry.Parse("base:oak_planks"), TagEntry.Parse("base:pine_planks")]);
    }
}
