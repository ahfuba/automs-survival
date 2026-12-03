using System.Collections.Immutable;

namespace Automs.Core.Items;

/// <summary>
/// Extra data carried by an item stack: durability, a custom name, a stored fluid, or anything
/// a mod adds. Keys are namespaced IDs written as text; values are text (often JSON).
/// Immutable; two stacks only stack together when their components are equal.
/// </summary>
public sealed class ItemComponents : IEquatable<ItemComponents>
{
    public static readonly ItemComponents Empty = new(ImmutableSortedDictionary<string, string>.Empty);

    private readonly ImmutableSortedDictionary<string, string> _values;

    private ItemComponents(ImmutableSortedDictionary<string, string> values) => _values = values;

    public int Count => _values.Count;
    public bool IsEmpty => _values.Count == 0;
    public IEnumerable<KeyValuePair<string, string>> Entries => _values;

    public string? Get(string key) => _values.GetValueOrDefault(key);

    /// <summary>A copy with one value set, or removed when <paramref name="value"/> is null.</summary>
    public ItemComponents With(string key, string? value)
    {
        var values = value is null ? _values.Remove(key) : _values.SetItem(key, value);
        return values.Count == 0 ? Empty : new ItemComponents(values);
    }

    public static ItemComponents From(IEnumerable<KeyValuePair<string, string>>? entries)
    {
        var values = ImmutableSortedDictionary.CreateRange(StringComparer.Ordinal, entries ?? []);
        return values.Count == 0 ? Empty : new ItemComponents(values);
    }

    public bool Equals(ItemComponents? other)
    {
        if (ReferenceEquals(this, other))
            return true;
        if (other is null || other.Count != Count)
            return false;
        foreach (var (key, value) in _values)
            if (other.Get(key) != value)
                return false;
        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as ItemComponents);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var (key, value) in _values)
        {
            hash.Add(key);
            hash.Add(value);
        }
        return hash.ToHashCode();
    }
}
