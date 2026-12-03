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
}

/// <summary>One inventory action. <see cref="Slots"/> is only used by <see cref="InventoryActionKind.Distribute"/>.</summary>
public readonly record struct InventoryAction(InventoryActionKind Kind, int Slot = 0, int Arg = 0, int[]? Slots = null);

/// <summary>
/// A player's inventory: 9 hotbar slots (0–8), 27 main slots (9–35), and the stack held on the
/// mouse cursor while the inventory screen is open.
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

    private readonly ItemStack[] _slots = new ItemStack[Size];
    private readonly bool[] _locked = new bool[Size];

    public ItemStack this[int slot] => _slots[slot];
    public ItemStack Cursor { get; private set; }

    /// <summary>Goes up on every change, so screens know when to redraw.</summary>
    public int Version { get; private set; }

    public bool IsLocked(int slot) => _locked[slot];

    public static bool IsValidSlot(int slot) => (uint)slot < Size;

    public void Set(int slot, ItemStack stack)
    {
        _slots[slot] = stack;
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
        Version++;
    }

    public void CopyFrom(Inventory other)
    {
        Array.Copy(other._slots, _slots, Size);
        Array.Copy(other._locked, _locked, Size);
        Cursor = other.Cursor;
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
            InventoryActionKind.Click => IsValidSlot(action.Slot) && Click(action.Slot, action.Arg == 1, content),
            InventoryActionKind.QuickMove => IsValidSlot(action.Slot) && QuickMove(action.Slot, content),
            InventoryActionKind.SwapHotbar => IsValidSlot(action.Slot) && (uint)action.Arg < HotbarSize && Swap(action.Slot, action.Arg),
            InventoryActionKind.CollectAll => CollectAll(content),
            InventoryActionKind.Distribute => Distribute(action.Slots ?? [], action.Arg == 1, content),
            InventoryActionKind.Drop => IsValidSlot(action.Slot) && DropFrom(action.Slot, action.Arg == 1, drops),
            InventoryActionKind.DropCursor => DropCursor(action.Arg == 1, drops),
            InventoryActionKind.ReturnCursor => ReturnCursor(content, drops),
            InventoryActionKind.Sort => Sort(content),
            InventoryActionKind.ToggleLock => IsValidSlot(action.Slot) && ToggleLock(action.Slot),
            InventoryActionKind.TakeCreative => creative && content.IsItem(action.Arg) && TakeCreative(action.Arg, action.Slot == 1, content),
            InventoryActionKind.PickBlock => (uint)action.Slot < HotbarSize && content.IsItem(action.Arg) && PickBlock(action.Arg, action.Slot, creative, content),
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
            var put = right ? 1 : Math.Min(cursor.Count, cursor.MaxStack(content));
            _slots[slot] = cursor.WithCount(put);
            Cursor = cursor.WithCount(cursor.Count - put);
            return true;
        }
        if (s.CanStackWith(cursor))
        {
            var space = s.MaxStack(content) - s.Count;
            var move = Math.Min(space, right ? 1 : cursor.Count);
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
        var rest = slot < HotbarSize
            ? MoveInto(s, HotbarSize, Size, content)
            : MoveInto(s, 0, HotbarSize, content);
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
            .Where(i => IsValidSlot(i) && (_slots[i].IsEmpty || (_slots[i].CanStackWith(cursor) && _slots[i].Count < max)))
            .ToList();
        if (targets.Count == 0)
            return false;

        var each = oneEach ? 1 : Math.Max(1, cursor.Count / targets.Count);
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

    private bool DropFrom(int slot, bool all, List<ItemStack>? drops)
    {
        var s = _slots[slot];
        if (s.IsEmpty)
            return false;
        var n = all ? s.Count : 1;
        drops?.Add(s.WithCount(n));
        _slots[slot] = s.WithCount(s.Count - n);
        return true;
    }

    private bool DropCursor(bool all, List<ItemStack>? drops)
    {
        var cursor = Cursor;
        if (cursor.IsEmpty)
            return false;
        var n = all ? cursor.Count : 1;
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
