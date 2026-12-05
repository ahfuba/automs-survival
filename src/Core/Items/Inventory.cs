using Automs.Core.Content;

namespace Automs.Core.Items;

/// <summary>Everything a player can do to their inventory. The server applies these; the client predicts them.</summary>
public enum InventoryActionKind : byte
{
    /// <summary>Click a slot. Arg: 0 = left (take/put/swap all), 1 = right (half/one).</summary>
    Click,
    /// <summary>Shift-click: send a stack between hotbar and main inventory.</summary>
    QuickMove,
    /// <summary>Number key over a slot. Arg: hotbar index.</summary>
    SwapHotbar,
    /// <summary>Double-click: gather that item onto the cursor.</summary>
    CollectAll,
    /// <summary>Drag across slots while holding a stack. Arg: 0 = split evenly, 1 = one each.</summary>
    Distribute,
    /// <summary>Throw from a slot. Arg: 1 = whole stack, 0 = one.</summary>
    Drop,
    /// <summary>Throw what the cursor holds. Arg: 1 = all, 0 = one.</summary>
    DropCursor,
    /// <summary>Put the cursor's stack back into the inventory (closing the screen). Leftovers are thrown.</summary>
    ReturnCursor,
    /// <summary>Sort the main inventory (not the hotbar or locked slots).</summary>
    Sort,
    /// <summary>Lock or unlock a slot. Locked slots never receive pickups and are skipped by sorting and shift-click.</summary>
    ToggleLock,
    /// <summary>Creative only: take an item from the palette. Arg: item; Slot: 0 = full stack, 1 = one.</summary>
    TakeCreative,
    /// <summary>Middle-click a block. Arg: item; Slot: selected hotbar slot.</summary>
    PickBlock,
    /// <summary>Open a crafting grid. Arg: 2 (inventory) or 3 (workbench; Slots holds its x, y, z for the server to check).</summary>
    OpenCrafting,
    /// <summary>Close the screen: the cursor and the crafting grid go back into the inventory (leftovers are thrown).</summary>
    CloseCrafting,
}

/// <summary>One inventory action. <see cref="Slots"/> is only used by <see cref="InventoryActionKind.Distribute"/>.</summary>
public readonly record struct InventoryAction(InventoryActionKind Kind, int Slot = 0, int Arg = 0, int[]? Slots = null);

/// <summary>
/// A player's inventory: 9 hotbar slots (0–8), 27 main slots (9–35), a crafting grid (36–44,
/// 3 × 3 row by row, of which the top-left 2 × 2 is used without a workbench), a crafting result
/// (45, computed, never stored), and the stack held on the mouse cursor.
/// </summary>
/// <remarks>
/// All changes go through <see cref="Apply"/> or <see cref="Insert"/>, which are deterministic,
/// so the client can predict an action and the server's answer will agree.
/// </remarks>
public sealed class Inventory
{
    public const int HotbarSize = 9;
    public const int MainSize = 27;
    public const int Size = HotbarSize + MainSize;
    public const int CraftStart = Size;
    public const int CraftCells = 9;
    public const int ResultSlot = CraftStart + CraftCells;
    public const int TotalSlots = CraftStart + CraftCells;

    private readonly ItemStack[] _slots = new ItemStack[TotalSlots];
    private readonly bool[] _locked = new bool[TotalSlots];

    public ItemStack this[int slot] => _slots[slot];
    public ItemStack Cursor { get; private set; }

    /// <summary>Goes up on every change, so screens know when to redraw.</summary>
    public int Version { get; private set; }

    public bool IsLocked(int slot) => _locked[slot];

    /// <summary>The crafting grid's width and height: 2 in the inventory, 3 at a workbench.</summary>
    public int CraftSize { get; private set; } = 2;

    /// <summary>A storage slot (hotbar or main).</summary>
    public static bool IsValidSlot(int slot) => (uint)slot < Size;

    /// <summary>A crafting cell within the current grid size.</summary>
    public bool IsCraftCell(int slot)
    {
        var i = slot - CraftStart;
        return (uint)i < CraftCells && i % 3 < CraftSize && i / 3 < CraftSize;
    }

    /// <summary>A slot that can be clicked right now (storage or an active crafting cell).</summary>
    public bool IsUsable(int slot) => IsValidSlot(slot) || IsCraftCell(slot);

    /// <summary>The slot index of crafting cell (x, y).</summary>
    public static int CraftSlot(int x, int y) => CraftStart + x + y * 3;

    /// <summary>The crafting grid as CraftSize × CraftSize stacks, row by row.</summary>
    public ItemStack[] CraftGrid()
    {
        var grid = new ItemStack[CraftSize * CraftSize];
        for (var y = 0; y < CraftSize; y++)
        for (var x = 0; x < CraftSize; x++)
            grid[x + y * CraftSize] = _slots[CraftSlot(x, y)];
        return grid;
    }

    /// <summary>What the crafting grid would make right now, or empty.</summary>
    public ItemStack CraftResult(GameContent content) =>
        content.MatchRecipe(CraftGrid(), CraftSize) is { } match ? match.Result : ItemStack.Empty;

    public void Set(int slot, ItemStack stack)
    {
        _slots[slot] = stack;
        Version++;
    }

    /// <summary>Sets the grid size without moving items (for loading a snapshot).</summary>
    public void SetCraftSize(int size)
    {
        CraftSize = size == 3 ? 3 : 2;
        Version++;
    }

    public void SetLocked(int slot, bool locked)
    {
        _locked[slot] = locked;
        Version++;
    }

    public void SetCursor(ItemStack stack)
    {
        Cursor = stack;
        Version++;
    }

    public void Clear()
    {
        Array.Clear(_slots);
        Array.Clear(_locked);
        Cursor = ItemStack.Empty;
        CraftSize = 2;
        Version++;
    }

    public void CopyFrom(Inventory other)
    {
        Array.Copy(other._slots, _slots, TotalSlots);
        Array.Copy(other._locked, _locked, TotalSlots);
        Cursor = other.Cursor;
        CraftSize = other.CraftSize;
        Version++;
    }

    /// <summary>Total count of an item across all slots.</summary>
    public int CountOf(int item) => _slots.Where(s => !s.IsEmpty && s.Item == item).Sum(s => s.Count);

    /// <summary>
    /// Adds a stack the way pickups do: first onto matching stacks (hotbar first), then into empty
    /// slots (hotbar first). Locked slots are skipped. Returns what did not fit.
    /// </summary>
    public ItemStack Insert(ItemStack stack, GameContent content)
    {
        var rest = MoveInto(stack, 0, Size, content);
        if (rest.Count != stack.Count)
            Version++;
        return rest;
    }

    /// <summary>Removes some of a slot's stack (for example when a block is placed).</summary>
    public void Take(int slot, int count) => Set(slot, _slots[slot].WithCount(_slots[slot].Count - count));

    /// <summary>
    /// Applies one action. Returns false if it changed nothing (or was invalid). Stacks thrown out of
    /// the inventory are added to <paramref name="drops"/> when given.
    /// </summary>
    public bool Apply(InventoryAction action, GameContent content, bool creative, List<ItemStack>? drops = null)
    {
        var changed = action.Kind switch
        {
            InventoryActionKind.Click when action.Slot == ResultSlot => TakeResult(content),
            InventoryActionKind.Click => IsUsable(action.Slot) && Click(action.Slot, action.Arg == 1, content),
            InventoryActionKind.QuickMove when action.Slot == ResultSlot => CraftAll(content),
            InventoryActionKind.QuickMove => IsUsable(action.Slot) && QuickMove(action.Slot, content),
            InventoryActionKind.SwapHotbar => IsUsable(action.Slot) && (uint)action.Arg < HotbarSize && Swap(action.Slot, action.Arg),
            InventoryActionKind.CollectAll => CollectAll(content),
            InventoryActionKind.Distribute => Distribute(action.Slots ?? [], action.Arg == 1, content),
            InventoryActionKind.Drop => IsUsable(action.Slot) && DropFrom(action.Slot, action.Arg == 1, drops, content),
            InventoryActionKind.DropCursor => DropCursor(action.Arg == 1, drops, content),
            InventoryActionKind.ReturnCursor => ReturnCursor(content, drops),
            InventoryActionKind.Sort => Sort(content),
            InventoryActionKind.ToggleLock => ToggleLock(action.Slot),
            InventoryActionKind.TakeCreative => creative && content.IsItem(action.Arg) && TakeCreative(action.Arg, action.Slot == 1, content),
            InventoryActionKind.PickBlock => (uint)action.Slot < HotbarSize && content.IsItem(action.Arg) && PickBlock(action.Arg, action.Slot, creative, content),
            InventoryActionKind.OpenCrafting => action.Arg is 2 or 3 && OpenCrafting(action.Arg, content, drops),
            InventoryActionKind.CloseCrafting => CloseCrafting(content, drops),
            _ => false,
        };
        if (changed)
            Version++;
        return changed;
    }

    /// <summary>The first hotbar slot holding an item, or -1.</summary>
    public int FindInHotbar(int item)
    {
        for (var i = 0; i < HotbarSize; i++)
            if (!_slots[i].IsEmpty && _slots[i].Item == item)
                return i;
        return -1;
    }

    // ── Actions ─────────────────────────────────────────────────────────────

    private bool Click(int slot, bool right, GameContent content)
    {
        var s = _slots[slot];
        var cursor = Cursor;
        if (cursor.IsEmpty)
        {
            if (s.IsEmpty)
                return false;
            var take = right ? (s.Count + 1) / 2 : s.Count;
            Cursor = s.WithCount(take);
            _slots[slot] = s.WithCount(s.Count - take);
            return true;
        }
        if (s.IsEmpty)
        {
            var put = right ? Math.Min(cursor.Count, cursor.Unit(content)) : Math.Min(cursor.Count, cursor.MaxStack(content));
            _slots[slot] = cursor.WithCount(put);
            Cursor = cursor.WithCount(cursor.Count - put);
            return true;
        }
        if (s.CanStackWith(cursor))
        {
            var space = s.MaxStack(content) - s.Count;
            var move = Math.Min(space, right ? Math.Min(cursor.Count, cursor.Unit(content)) : cursor.Count);
            if (move <= 0)
                return false;
            _slots[slot] = s.WithCount(s.Count + move);
            Cursor = cursor.WithCount(cursor.Count - move);
            return true;
        }
        _slots[slot] = cursor;
        Cursor = s;
        return true;
    }

    private bool QuickMove(int slot, GameContent content)
    {
        var s = _slots[slot];
        if (s.IsEmpty || _locked[slot])
            return false;
        var rest = slot < HotbarSize ? MoveInto(s, HotbarSize, Size, content)
            : slot < Size ? MoveInto(s, 0, HotbarSize, content)
            : MoveInto(MoveInto(s, HotbarSize, Size, content), 0, HotbarSize, content); // crafting grid: main first
        if (rest.Count == s.Count)
            return false;
        _slots[slot] = rest;
        return true;
    }

    private bool Swap(int a, int b)
    {
        if (a == b || (_slots[a].IsEmpty && _slots[b].IsEmpty))
            return false;
        (_slots[a], _slots[b]) = (_slots[b], _slots[a]);
        return true;
    }

    private bool CollectAll(GameContent content)
    {
        var cursor = Cursor;
        if (cursor.IsEmpty)
            return false;
        var max = cursor.MaxStack(content);
        var count = cursor.Count;
        // Partial stacks first, so full ones stay whole where possible.
        for (var pass = 0; pass < 2 && count < max; pass++)
            for (var i = 0; i < Size && count < max; i++)
            {
                var s = _slots[i];
                if (_locked[i] || !s.CanStackWith(cursor) || (pass == 0 && s.Count >= max))
                    continue;
                var take = Math.Min(max - count, s.Count);
                count += take;
                _slots[i] = s.WithCount(s.Count - take);
            }
        if (count == cursor.Count)
            return false;
        Cursor = cursor.WithCount(count);
        return true;
    }

    private bool Distribute(int[] slots, bool oneEach, GameContent content)
    {
        var cursor = Cursor;
        if (cursor.IsEmpty || slots.Length > Size)
            return false;
        var max = cursor.MaxStack(content);
        var targets = slots.Distinct()
            .Where(i => IsUsable(i) && (_slots[i].IsEmpty || (_slots[i].CanStackWith(cursor) && _slots[i].Count < max)))
            .ToList();
        if (targets.Count == 0)
            return false;

        var unit = cursor.Unit(content);
        var each = oneEach ? unit : Math.Max(unit, cursor.Count / targets.Count / unit * unit);
        var left = cursor.Count;
        foreach (var i in targets)
        {
            if (left == 0)
                break;
            var s = _slots[i];
            var have = s.IsEmpty ? 0 : s.Count;
            var put = Math.Min(Math.Min(each, left), max - have);
            _slots[i] = cursor.WithCount(have + put);
            left -= put;
        }
        if (left == cursor.Count)
            return false;
        Cursor = cursor.WithCount(left);
        return true;
    }

    private bool DropFrom(int slot, bool all, List<ItemStack>? drops, GameContent content)
    {
        var s = _slots[slot];
        if (s.IsEmpty)
            return false;
        var n = all ? s.Count : Math.Min(s.Count, s.Unit(content));
        drops?.Add(s.WithCount(n));
        _slots[slot] = s.WithCount(s.Count - n);
        return true;
    }

    private bool DropCursor(bool all, List<ItemStack>? drops, GameContent content)
    {
        var cursor = Cursor;
        if (cursor.IsEmpty)
            return false;
        var n = all ? cursor.Count : Math.Min(cursor.Count, cursor.Unit(content));
        drops?.Add(cursor.WithCount(n));
        Cursor = cursor.WithCount(cursor.Count - n);
        return true;
    }

    private bool ReturnCursor(GameContent content, List<ItemStack>? drops)
    {
        if (Cursor.IsEmpty)
            return false;
        var rest = MoveInto(Cursor, 0, Size, content);
        if (!rest.IsEmpty)
            drops?.Add(rest);
        Cursor = ItemStack.Empty;
        return true;
    }

    private bool Sort(GameContent content)
    {
        var free = Enumerable.Range(HotbarSize, MainSize).Where(i => !_locked[i]).ToList();
        var before = free.Select(i => _slots[i]).ToArray();

        // Combine equal items into as few stacks as possible, then order by item.
        var merged = new List<ItemStack>();
        foreach (var s in before.Where(s => !s.IsEmpty))
        {
            var left = s.Count;
            var max = s.MaxStack(content);
            for (var j = 0; j < merged.Count && left > 0; j++)
            {
                if (!merged[j].CanStackWith(s) || merged[j].Count >= max)
                    continue;
                var move = Math.Min(left, max - merged[j].Count);
                merged[j] = merged[j].WithCount(merged[j].Count + move);
                left -= move;
            }
            if (left > 0)
                merged.Add(s.WithCount(left));
        }
        var sorted = merged
            .OrderBy(s => s.Item)
            .ThenBy(s => s.Components.Count)
            .ThenByDescending(s => s.Count)
            .ToList();

        for (var k = 0; k < free.Count; k++)
            _slots[free[k]] = k < sorted.Count ? sorted[k] : ItemStack.Empty;
        return !before.SequenceEqual(free.Select(i => _slots[i]));
    }

    private bool ToggleLock(int slot)
    {
        if (!IsValidSlot(slot))
            return false;
        _locked[slot] = !_locked[slot];
        return true;
    }

    private bool TakeCreative(int item, bool one, GameContent content)
    {
        var cursor = Cursor;
        // Clicking the palette with something else in hand throws it away (it is creative).
        if (!cursor.IsEmpty && (cursor.Item != item || !cursor.Components.IsEmpty))
        {
            Cursor = ItemStack.Empty;
            return true;
        }
        var max = content.Item(item).MaxStack;
        var count = one ? Math.Min(max, cursor.Count + 1) : max;
        if (count == cursor.Count)
            return false;
        Cursor = new ItemStack(item, count);
        return true;
    }

    private bool PickBlock(int item, int selected, bool creative, GameContent content)
    {
        if (FindInHotbar(item) >= 0)
            return false; // the client just selects that slot
        for (var i = HotbarSize; i < Size; i++)
            if (!_slots[i].IsEmpty && _slots[i].Item == item)
                return Swap(i, selected);
        if (!creative)
            return false;
        _slots[selected] = new ItemStack(item, content.Item(item).MaxStack);
        return true;
    }

    // ── Crafting ────────────────────────────────────────────────────────────

    /// <summary>Clicking the result: crafts once onto the cursor (or onto a matching stack already there).</summary>
    private bool TakeResult(GameContent content)
    {
        var result = CraftResult(content);
        if (result.IsEmpty)
            return false;
        var cursor = Cursor;
        if (!cursor.IsEmpty && (!cursor.CanStackWith(result) || cursor.Count + result.Count > cursor.MaxStack(content)))
            return false;
        Cursor = cursor.IsEmpty ? result : cursor.WithCount(cursor.Count + result.Count);
        UseIngredients(content);
        return true;
    }

    /// <summary>Shift-clicking the result: crafts as many as the ingredients and free space allow.</summary>
    private bool CraftAll(GameContent content)
    {
        var crafted = false;
        for (var i = 0; i < 64 * CraftCells; i++)
        {
            var result = CraftResult(content);
            if (result.IsEmpty || !CanFit(result, content))
                break;
            MoveInto(MoveInto(result, HotbarSize, Size, content), 0, HotbarSize, content);
            UseIngredients(content);
            crafted = true;
        }
        return crafted;
    }

    private void UseIngredients(GameContent content)
    {
        var grid = CraftGrid();
        if (content.MatchRecipe(grid, CraftSize) is not { } match)
            return;
        var uses = match.Recipe.Uses(grid, CraftSize);
        for (var y = 0; y < CraftSize; y++)
        for (var x = 0; x < CraftSize; x++)
        {
            var slot = CraftSlot(x, y);
            if (!_slots[slot].IsEmpty)
                _slots[slot] = _slots[slot].WithCount(_slots[slot].Count - uses[x + y * CraftSize]);
        }
    }

    /// <summary>Whether a whole stack fits in storage (unlocked slots).</summary>
    private bool CanFit(ItemStack stack, GameContent content)
    {
        var max = stack.MaxStack(content);
        var room = 0;
        for (var i = 0; i < Size && room < stack.Count; i++)
        {
            if (_locked[i])
                continue;
            if (_slots[i].IsEmpty)
                room += max;
            else if (_slots[i].CanStackWith(stack))
                room += Math.Max(0, max - _slots[i].Count);
        }
        return room >= stack.Count;
    }

    private bool OpenCrafting(int size, GameContent content, List<ItemStack>? drops)
    {
        var changed = ReturnGrid(content, drops) | size != CraftSize;
        CraftSize = size;
        return changed;
    }

    private bool CloseCrafting(GameContent content, List<ItemStack>? drops)
    {
        var changed = ReturnCursor(content, drops) | ReturnGrid(content, drops) | CraftSize != 2;
        CraftSize = 2;
        return changed;
    }

    /// <summary>Puts everything in the crafting grid back into storage; what doesn't fit is thrown.</summary>
    private bool ReturnGrid(GameContent content, List<ItemStack>? drops)
    {
        var changed = false;
        for (var slot = CraftStart; slot < CraftStart + CraftCells; slot++)
        {
            if (_slots[slot].IsEmpty)
                continue;
            var rest = MoveInto(_slots[slot], 0, Size, content);
            if (!rest.IsEmpty)
                drops?.Add(rest);
            _slots[slot] = ItemStack.Empty;
            changed = true;
        }
        return changed;
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    /// <summary>Moves a stack into slots [from, to): matching stacks first, then empty slots. Returns the rest.</summary>
    private ItemStack MoveInto(ItemStack stack, int from, int to, GameContent content)
    {
        if (stack.IsEmpty)
            return stack;
        var max = stack.MaxStack(content);
        var left = stack.Count;
        for (var i = from; i < to && left > 0; i++)
        {
            var s = _slots[i];
            if (_locked[i] || !s.CanStackWith(stack) || s.Count >= max)
                continue;
            var move = Math.Min(left, max - s.Count);
            _slots[i] = s.WithCount(s.Count + move);
            left -= move;
        }
        for (var i = from; i < to && left > 0; i++)
        {
            if (_locked[i] || !_slots[i].IsEmpty)
                continue;
            var move = Math.Min(left, max);
            _slots[i] = stack.WithCount(move);
            left -= move;
        }
        return stack.WithCount(left);
    }
}
