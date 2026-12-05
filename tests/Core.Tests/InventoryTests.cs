using Automs.Core.Content;
using Automs.Core.Items;
using Automs.Core.Saving;

namespace Automs.Core.Tests;

public sealed class InventoryTests
{
    // Plain counted items (64 to a slot) for the stack rules; materials have their own tests below.
    private static readonly GameContent Content = CreateContent();
    private static readonly int Stone = Content.ItemId(new Ids.ResourceId("test", "pebble"));
    private static readonly int Dirt = Content.ItemId(new Ids.ResourceId("test", "clod"));

    private static GameContent CreateContent()
    {
        var content = new GameContent();
        BaseBlocks.Register(content);
        BaseItems.Register(content);
        content.Items.Register(new Ids.ResourceId("test", "clod"), new ItemType());
        content.Items.Register(new Ids.ResourceId("test", "pebble"), new ItemType());
        content.Freeze();
        return content;
    }

    private static ItemStack S(int item, int count) => new(item, count);

    private static void Act(Inventory inv, InventoryActionKind kind, int slot = 0, int arg = 0, int[]? slots = null, bool creative = false) =>
        inv.Apply(new InventoryAction(kind, slot, arg, slots), Content, creative);

    [Fact]
    public void Blocks_have_items_grass_drops_dirt_and_stone_drops_cobblestone()
    {
        var cobblestone = Content.ItemId(BaseBlocks.CobblestoneId);
        Assert.Equal(cobblestone, Content.DropOf(Content.BlockId(BaseBlocks.StoneId)));
        Assert.Equal(cobblestone, Content.DropOf(Content.BlockId(BaseBlocks.CobblestoneId)));
        Assert.Equal(Content.ItemId(BaseBlocks.DirtId), Content.DropOf(Content.BlockId(BaseBlocks.GrassId)));
        Assert.Equal(GameContent.NoItem, Content.DropOf(Content.BlockId(BaseBlocks.BedrockId)));
        Assert.Equal(Content.BlockId(BaseBlocks.StoneId), Content.BlockOf(Content.ItemId(BaseBlocks.StoneId)));
    }

    [Fact]
    public void Materials_are_counted_in_cells_and_moved_a_cubic_metre_at_a_time()
    {
        var sand = Content.ItemId(BaseBlocks.SandId);
        Assert.True(Content.Item(sand).Measured);
        Assert.Equal(64 * 64, Content.Item(sand).MaxStack); // 64 m³, 64,000 L

        var inv = new Inventory();
        inv.SetCursor(S(sand, 100));
        Act(inv, InventoryActionKind.Click, 3, 1); // right click: put one cubic metre
        Assert.Equal(64, inv[3].Count);
        Assert.Equal(36, inv.Cursor.Count);
        Act(inv, InventoryActionKind.Click, 3, 1); // only what is left
        Assert.Equal(100, inv[3].Count);

        var drops = new List<ItemStack>();
        inv.Apply(new InventoryAction(InventoryActionKind.Drop, 3, 0), Content, false, drops);
        Assert.Equal(64, drops.Single().Count);
    }

    [Fact]
    public void Pickups_fill_matching_stacks_then_hotbar_then_main()
    {
        var inv = new Inventory();
        inv.Set(12, S(Stone, 60));
        Assert.True(inv.Insert(S(Stone, 10), Content).IsEmpty);
        Assert.Equal(64, inv[12].Count);
        Assert.Equal(6, inv[0].Count); // the rest went to the first hotbar slot

        inv.SetLocked(1, true);
        inv.Insert(S(Dirt, 5), Content);
        Assert.True(inv[1].IsEmpty); // locked slots receive nothing
        Assert.Equal(Dirt, inv[2].Item);
    }

    [Fact]
    public void Full_inventory_returns_the_rest()
    {
        var inv = new Inventory();
        for (var i = 0; i < Inventory.Size; i++)
            inv.Set(i, S(Dirt, 64));
        inv.Set(5, S(Stone, 63));
        var rest = inv.Insert(S(Stone, 10), Content);
        Assert.Equal(9, rest.Count);
    }

    [Fact]
    public void Left_and_right_clicks_move_stacks_like_minecraft()
    {
        var inv = new Inventory();
        inv.Set(0, S(Stone, 9));
        Act(inv, InventoryActionKind.Click, 0, 1); // right: take half (rounded up)
        Assert.Equal(5, inv.Cursor.Count);
        Assert.Equal(4, inv[0].Count);

        Act(inv, InventoryActionKind.Click, 3, 1); // right on empty: place one
        Assert.Equal(1, inv[3].Count);
        Assert.Equal(4, inv.Cursor.Count);

        Act(inv, InventoryActionKind.Click, 0); // left on same item: merge all
        Assert.Equal(8, inv[0].Count);
        Assert.True(inv.Cursor.IsEmpty);

        inv.Set(4, S(Dirt, 2));
        Act(inv, InventoryActionKind.Click, 4); // pick up dirt
        Act(inv, InventoryActionKind.Click, 0); // left on stone: swap
        Assert.Equal(Dirt, inv[0].Item);
        Assert.Equal(Stone, inv.Cursor.Item);
    }

    [Fact]
    public void Shift_click_moves_between_hotbar_and_main()
    {
        var inv = new Inventory();
        inv.Set(0, S(Stone, 10));
        Act(inv, InventoryActionKind.QuickMove, 0);
        Assert.True(inv[0].IsEmpty);
        Assert.Equal(10, inv[9].Count);
        Act(inv, InventoryActionKind.QuickMove, 9);
        Assert.Equal(10, inv[0].Count);
    }

    [Fact]
    public void Dragging_splits_evenly_or_one_each()
    {
        var inv = new Inventory();
        inv.SetCursor(S(Stone, 10));
        Act(inv, InventoryActionKind.Distribute, arg: 0, slots: [9, 10, 11]);
        Assert.Equal(3, inv[9].Count);
        Assert.Equal(3, inv[11].Count);
        Assert.Equal(1, inv.Cursor.Count);

        inv.SetCursor(S(Dirt, 2));
        Act(inv, InventoryActionKind.Distribute, arg: 1, slots: [20, 21, 22]);
        Assert.Equal(1, inv[20].Count);
        Assert.Equal(1, inv[21].Count);
        Assert.True(inv[22].IsEmpty);
    }

    [Fact]
    public void Double_click_collects_partial_stacks_first()
    {
        var inv = new Inventory();
        inv.Set(9, S(Stone, 64));
        inv.Set(10, S(Stone, 5));
        inv.SetCursor(S(Stone, 1));
        Act(inv, InventoryActionKind.CollectAll);
        Assert.Equal(64, inv.Cursor.Count);
        Assert.True(inv[10].IsEmpty);
        Assert.Equal(6, inv[9].Count);
    }

    [Fact]
    public void Sort_merges_and_orders_main_but_leaves_hotbar_and_locked_slots()
    {
        var inv = new Inventory();
        inv.Set(0, S(Dirt, 1));
        inv.Set(30, S(Stone, 40));
        inv.Set(15, S(Dirt, 10));
        inv.Set(20, S(Stone, 40));
        inv.Set(9, S(Dirt, 3));
        inv.SetLocked(9, true);
        Act(inv, InventoryActionKind.Sort);

        Assert.Equal(1, inv[0].Count);
        Assert.Equal(3, inv[9].Count); // locked: untouched
        Assert.Equal(Dirt, inv[10].Item);
        Assert.Equal(10, inv[10].Count);
        Assert.Equal(64, inv[11].Count);
        Assert.Equal(16, inv[12].Count);
        Assert.True(inv[30].IsEmpty);
    }

    [Fact]
    public void Drops_leave_the_inventory()
    {
        var inv = new Inventory();
        inv.Set(2, S(Stone, 5));
        var drops = new List<ItemStack>();
        inv.Apply(new InventoryAction(InventoryActionKind.Drop, 2, 0), Content, false, drops);
        inv.Apply(new InventoryAction(InventoryActionKind.Drop, 2, 1), Content, false, drops);
        Assert.Equal([1, 4], drops.Select(d => d.Count));
        Assert.True(inv[2].IsEmpty);
    }

    [Fact]
    public void Creative_palette_only_works_in_creative()
    {
        var inv = new Inventory();
        Act(inv, InventoryActionKind.TakeCreative, arg: Stone);
        Assert.True(inv.Cursor.IsEmpty);
        Act(inv, InventoryActionKind.TakeCreative, arg: Stone, creative: true);
        Assert.Equal(64, inv.Cursor.Count);
    }

    [Fact]
    public void Components_keep_stacks_apart_and_survive_encoding()
    {
        var named = new ItemStack(Stone, 3, ItemComponents.Empty.With("base:name", "Lucky rock"));
        Assert.False(named.CanStackWith(S(Stone, 1)));

        var inv = new Inventory();
        inv.Set(4, named);
        inv.SetLocked(7, true);
        inv.SetCursor(S(Dirt, 2));

        var copy = new Inventory();
        InventoryCodec.Decode(InventoryCodec.Encode(inv), copy, Content);
        Assert.Equal(named, copy[4]);
        Assert.True(copy.IsLocked(7));
        Assert.Equal(2, copy.Cursor.Count);

        var saved = new Inventory();
        InventoryCodec.FromRecords(saved, InventoryCodec.ToRecords(inv, Content), StackRecord.From(inv.Cursor, Content), Content);
        Assert.Equal("Lucky rock", saved[4].Components.Get("base:name"));
        Assert.True(saved.IsLocked(7));
    }
}
