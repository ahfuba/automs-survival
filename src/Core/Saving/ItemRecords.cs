using Automs.Core.Content;
using Automs.Core.Items;

namespace Automs.Core.Saving;

/// <summary>An item stack as saved: by item name, so content changes never mix items up.</summary>
public sealed record StackRecord
{
    public required string Item { get; init; }
    public int Count { get; init; }
    public Dictionary<string, string>? Components { get; init; }

    public static StackRecord? From(ItemStack stack, GameContent content) =>
        stack.IsEmpty
            ? null
            : new StackRecord
            {
                Item = content.Items.Get(stack.Item).Id.ToString(),
                Count = stack.Count,
                Components = stack.Components.IsEmpty ? null : stack.Components.Entries.ToDictionary(),
            };

    /// <summary>The stack, or empty if its item no longer exists (a removed mod).</summary>
    public ItemStack ToStack(GameContent content) =>
        Ids.ResourceId.TryParse(Item, out var id) && content.Items.TryGet(id, out var entry)
            ? new ItemStack(entry.RuntimeId, Count, ItemComponents.From(Components))
            : ItemStack.Empty;
}

/// <summary>One inventory slot as saved.</summary>
public sealed record SlotRecord
{
    public int Slot { get; init; }
    public StackRecord? Stack { get; init; }
    public bool Locked { get; init; }
}

/// <summary>An item lying in the world.</summary>
public sealed record DroppedItemRecord
{
    public required StackRecord Stack { get; init; }
    public double X { get; init; }
    public double Y { get; init; }
    public double Z { get; init; }

    /// <summary>Rotation as a quaternion.</summary>
    public float Qx { get; init; }
    public float Qy { get; init; }
    public float Qz { get; init; }
    public float Qw { get; init; } = 1;

    /// <summary>Seconds it has existed; items despawn after a while.</summary>
    public double Age { get; init; }
}

/// <summary>Converts inventories to save records and to compact network messages.</summary>
public static class InventoryCodec
{
    public static List<SlotRecord> ToRecords(Inventory inventory, GameContent content)
    {
        var result = new List<SlotRecord>();
        for (var i = 0; i < Inventory.TotalSlots; i++) // includes the crafting grid
        {
            var stack = StackRecord.From(inventory[i], content);
            if (stack is not null || inventory.IsLocked(i))
                result.Add(new SlotRecord { Slot = i, Stack = stack, Locked = inventory.IsLocked(i) });
        }
        return result;
    }

    public static void FromRecords(Inventory inventory, IEnumerable<SlotRecord>? records, StackRecord? cursor, GameContent content)
    {
        inventory.Clear();
        foreach (var record in records ?? [])
        {
            if ((uint)record.Slot >= Inventory.TotalSlots)
                continue;
            inventory.Set(record.Slot, record.Stack?.ToStack(content) ?? ItemStack.Empty);
            inventory.SetLocked(record.Slot, record.Locked);
        }
        inventory.SetCursor(cursor?.ToStack(content) ?? ItemStack.Empty);
        // Whatever was left in a crafting grid comes back into the inventory when loaded.
        inventory.Apply(new InventoryAction(InventoryActionKind.CloseCrafting), content, false);
    }

    /// <summary>
    /// Network form, using runtime IDs (both sides checked they have the same items when joining).
    /// </summary>
    public static byte[] Encode(Inventory inventory)
    {
        using var memory = new MemoryStream();
        using var writer = new BinaryWriter(memory);
        long locked = 0;
        for (var i = 0; i < Inventory.Size; i++)
            if (inventory.IsLocked(i))
                locked |= 1L << i;
        writer.Write(locked);
        writer.Write((byte)inventory.CraftSize);
        for (var i = 0; i < Inventory.TotalSlots; i++)
            WriteStack(writer, inventory[i]);
        WriteStack(writer, inventory.Cursor);
        writer.Flush();
        return memory.ToArray();
    }

    public static void Decode(byte[] data, Inventory inventory, GameContent content)
    {
        using var reader = new BinaryReader(new MemoryStream(data));
        var locked = reader.ReadInt64();
        inventory.SetCraftSize(reader.ReadByte());
        for (var i = 0; i < Inventory.TotalSlots; i++)
        {
            inventory.Set(i, ReadStack(reader, content));
            inventory.SetLocked(i, i < Inventory.Size && (locked & (1L << i)) != 0);
        }
        inventory.SetCursor(ReadStack(reader, content));
    }

    public static void WriteStack(BinaryWriter writer, ItemStack stack)
    {
        if (stack.IsEmpty)
        {
            writer.Write(-1);
            return;
        }
        writer.Write(stack.Item);
        writer.Write(stack.Count);
        writer.Write(stack.Components.Count);
        foreach (var (key, value) in stack.Components.Entries)
        {
            writer.Write(key);
            writer.Write(value);
        }
    }

    public static ItemStack ReadStack(BinaryReader reader, GameContent content)
    {
        var item = reader.ReadInt32();
        if (item < 0)
            return ItemStack.Empty;
        var count = reader.ReadInt32();
        var n = reader.ReadInt32();
        var entries = new List<KeyValuePair<string, string>>(n);
        for (var i = 0; i < n; i++)
            entries.Add(new(reader.ReadString(), reader.ReadString()));
        return content.IsItem(item) ? new ItemStack(item, count, ItemComponents.From(entries)) : ItemStack.Empty;
    }
}
