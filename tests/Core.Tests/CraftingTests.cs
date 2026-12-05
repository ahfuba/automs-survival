using Automs.Core.Content;
using Automs.Core.Crafting;
using Automs.Core.Items;
using Automs.Core.Saving;

namespace Automs.Core.Tests;

public sealed class CraftingTests
{
    private static readonly GameContent Content = GameContent.CreateBase();
    private static readonly int OakLog = Content.ItemId(BaseBlocks.OakLogId);
    private static readonly int PineLog = Content.ItemId(BaseBlocks.PineLogId);
    private static readonly int OakPlanks = Content.ItemId(BaseBlocks.OakPlanksId);
    private static readonly int PinePlanks = Content.ItemId(BaseBlocks.PinePlanksId);
    private static readonly int Stick = Content.ItemId(BaseItems.StickId);
    private static readonly int Workbench = Content.ItemId(BaseBlocks.WorkbenchId);
    private const int M3 = Automs.Core.World.Grid.CellsPerBlock; // 1000 L

    [Fact]
    public void Tools_are_made_from_a_cubic_metre_per_slot()
    {
        var inv = new Inventory();
        Act(inv, InventoryActionKind.OpenCrafting, arg: 3);
        for (var x = 0; x < 3; x++)
            inv.Set(Inventory.CraftSlot(x, 0), new ItemStack(Content.ItemId(BaseBlocks.CobblestoneId), M3));
        inv.Set(Inventory.CraftSlot(1, 1), new ItemStack(Stick, 1));
        inv.Set(Inventory.CraftSlot(1, 2), new ItemStack(Stick, 1));
        Assert.Equal(Content.ItemId(BaseItems.StonePickaxeId), inv.CraftResult(Content).Item);
        Assert.True(Act(inv, InventoryActionKind.Click, Inventory.ResultSlot));
        Assert.True(inv[Inventory.CraftSlot(0, 0)].IsEmpty);
        Assert.Equal(4f, Content.Item(Content.ItemId(BaseItems.StonePickaxeId)).Tool!.Speed);
    }

    private static bool Act(Inventory inv, InventoryActionKind kind, int slot = 0, int arg = 0, List<ItemStack>? drops = null) =>
        inv.Apply(new InventoryAction(kind, slot, arg), Content, false, drops);

    [Fact]
    public void A_log_anywhere_in_the_grid_makes_planks()
    {
        // 3000 L of log; each craft saws 1000 L into 4000 L of planks.
        var inv = new Inventory();
        inv.Set(Inventory.CraftSlot(1, 1), new ItemStack(OakLog, 3 * M3));
        Assert.Equal(new ItemStack(OakPlanks, 4 * M3), inv.CraftResult(Content));

        Assert.True(Act(inv, InventoryActionKind.Click, Inventory.ResultSlot));
        Assert.Equal(4 * M3, inv.Cursor.Count);
        Assert.Equal(2 * M3, inv[Inventory.CraftSlot(1, 1)].Count);

        Act(inv, InventoryActionKind.Click, Inventory.ResultSlot); // more onto the same cursor stack
        Assert.Equal(8 * M3, inv.Cursor.Count);

        // Less than 1000 L isn't enough.
        var little = new Inventory();
        little.Set(Inventory.CraftSlot(0, 0), new ItemStack(OakLog, M3 - 1));
        Assert.True(little.CraftResult(Content).IsEmpty);
    }

    [Fact]
    public void Shaped_recipes_work_shifted_and_mixed_through_tags()
    {
        // Workbench: planks on top, logs below. Any wood, in a 3×3 grid, moved to the right.
        var inv = new Inventory();
        Act(inv, InventoryActionKind.OpenCrafting, arg: 3);
        inv.Set(Inventory.CraftSlot(1, 1), new ItemStack(OakPlanks, M3));
        inv.Set(Inventory.CraftSlot(2, 1), new ItemStack(PinePlanks, M3));
        inv.Set(Inventory.CraftSlot(1, 2), new ItemStack(PineLog, M3));
        inv.Set(Inventory.CraftSlot(2, 2), new ItemStack(OakLog, M3));
        Assert.Equal(Workbench, inv.CraftResult(Content).Item);

        // Upside down is a different shape: no match.
        var flipped = new Inventory();
        flipped.Set(Inventory.CraftSlot(0, 0), new ItemStack(OakLog, M3));
        flipped.Set(Inventory.CraftSlot(1, 0), new ItemStack(OakLog, M3));
        flipped.Set(Inventory.CraftSlot(0, 1), new ItemStack(OakPlanks, M3));
        flipped.Set(Inventory.CraftSlot(1, 1), new ItemStack(OakPlanks, M3));
        Assert.True(flipped.CraftResult(Content).IsEmpty);
    }

    [Fact]
    public void Extra_items_in_the_grid_spoil_the_recipe()
    {
        var inv = new Inventory();
        inv.Set(Inventory.CraftSlot(0, 0), new ItemStack(OakPlanks, M3));
        inv.Set(Inventory.CraftSlot(0, 1), new ItemStack(OakPlanks, M3));
        Assert.Equal(new ItemStack(Stick, 4), inv.CraftResult(Content));
        inv.Set(Inventory.CraftSlot(1, 1), new ItemStack(OakLog, M3));
        Assert.True(inv.CraftResult(Content).IsEmpty);
    }

    [Fact]
    public void Shift_click_crafts_everything_into_the_inventory()
    {
        var inv = new Inventory();
        inv.Set(Inventory.CraftSlot(0, 0), new ItemStack(OakLog, 20 * M3));
        Assert.True(Act(inv, InventoryActionKind.QuickMove, Inventory.ResultSlot));
        Assert.True(inv[Inventory.CraftSlot(0, 0)].IsEmpty);
        Assert.Equal(80 * M3, inv.CountOf(OakPlanks));
        Assert.Equal(64 * M3, inv[Inventory.HotbarSize].Count); // main inventory first, 64 m³ to a slot
    }

    [Fact]
    public void Cells_outside_a_2x2_grid_cannot_be_used()
    {
        var inv = new Inventory();
        inv.SetCursor(new ItemStack(OakLog, 1));
        Assert.False(Act(inv, InventoryActionKind.Click, Inventory.CraftSlot(2, 0)));
        Assert.True(Act(inv, InventoryActionKind.Click, Inventory.CraftSlot(1, 0)));
    }

    [Fact]
    public void Closing_returns_the_grid_and_cursor_to_the_inventory()
    {
        var inv = new Inventory();
        Act(inv, InventoryActionKind.OpenCrafting, arg: 3);
        inv.Set(Inventory.CraftSlot(2, 2), new ItemStack(OakLog, 5));
        inv.SetCursor(new ItemStack(Stick, 3));
        Act(inv, InventoryActionKind.CloseCrafting);
        Assert.Equal(2, inv.CraftSize);
        Assert.Equal(5, inv.CountOf(OakLog));
        Assert.Equal(3, inv.CountOf(Stick));
        Assert.True(inv.Cursor.IsEmpty);
    }

    [Fact]
    public void Crafting_grid_travels_over_the_network()
    {
        var inv = new Inventory();
        Act(inv, InventoryActionKind.OpenCrafting, arg: 3);
        inv.Set(Inventory.CraftSlot(2, 2), new ItemStack(OakLog, 5));
        var copy = new Inventory();
        InventoryCodec.Decode(InventoryCodec.Encode(inv), copy, Content);
        Assert.Equal(3, copy.CraftSize);
        Assert.Equal(5, copy[Inventory.CraftSlot(2, 2)].Count);
    }

    [Fact]
    public void Broken_recipes_are_reported_when_content_freezes()
    {
        var content = new GameContent();
        BaseBlocks.Register(content);
        BaseItems.Register(content);
        content.Recipes.Register(Ids.ResourceId.Base("bad"), Recipe.ShapelessFrom(["base:nothing"], "base:stick"));
        var error = Assert.Throws<InvalidOperationException>(content.Freeze);
        Assert.Contains("base:nothing", error.Message);
    }
}
