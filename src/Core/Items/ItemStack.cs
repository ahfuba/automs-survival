using Automs.Core.Content;

namespace Automs.Core.Items;

/// <summary>Some number of one item, with its components. A count of zero or less is an empty stack.</summary>
public readonly struct ItemStack : IEquatable<ItemStack>
{
    private readonly ItemComponents? _components;

    public ItemStack(int item, int count, ItemComponents? components = null)
    {
        Item = count > 0 ? item : -1;
        Count = Math.Max(0, count);
        _components = count > 0 && components is { IsEmpty: false } ? components : null;
    }

    public static ItemStack Empty => default;

    /// <summary>The item's runtime ID (meaningless when empty).</summary>
    public int Item { get; }
    public int Count { get; }
    public ItemComponents Components => _components ?? ItemComponents.Empty;
    public bool IsEmpty => Count <= 0;

    public ItemStack WithCount(int count) => new(Item, count, _components);

    /// <summary>Same item and same components: these can share a slot.</summary>
    public bool CanStackWith(ItemStack other) =>
        !IsEmpty && !other.IsEmpty && Item == other.Item && Components.Equals(other.Components);

    public int MaxStack(GameContent content) => IsEmpty ? 0 : content.Item(Item).MaxStack;

    /// <summary>How much "one" of it is (a right click, dropping one): a cubic metre of a material, else one item.</summary>
    public int Unit(GameContent content) => IsEmpty ? 1 : content.Item(Item).Unit;

    public bool Equals(ItemStack other) =>
        (IsEmpty && other.IsEmpty) || (Count == other.Count && CanStackWith(other));

    public override bool Equals(object? obj) => obj is ItemStack other && Equals(other);
    public override int GetHashCode() => IsEmpty ? 0 : HashCode.Combine(Item, Count, Components);
    public static bool operator ==(ItemStack a, ItemStack b) => a.Equals(b);
    public static bool operator !=(ItemStack a, ItemStack b) => !a.Equals(b);
    public override string ToString() => IsEmpty ? "empty" : $"{Count} × #{Item}";
}
