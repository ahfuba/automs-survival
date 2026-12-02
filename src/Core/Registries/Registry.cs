using System.Collections;
using Automs.Core.Ids;

namespace Automs.Core.Registries;

/// <summary>One registered piece of content.</summary>
public sealed class RegistryEntry<T> where T : class
{
    internal RegistryEntry(ResourceId id, int runtimeId, T value)
    {
        Id = id;
        RuntimeId = runtimeId;
        Value = value;
    }

    /// <summary>The permanent, saved identity of this entry.</summary>
    public ResourceId Id { get; }

    /// <summary>
    /// A compact number valid only for this run of the game. Never save it or send it
    /// over the network without a mapping back to <see cref="Id"/>.
    /// </summary>
    public int RuntimeId { get; }

    public T Value { get; }

    public override string ToString() => Id.ToString();
}

/// <summary>
/// Holds every entry of one kind of content (blocks, items, fluids...). Content is
/// registered during loading, then the registry is frozen and becomes read-only.
/// </summary>
public sealed class Registry<T> : IReadOnlyCollection<RegistryEntry<T>> where T : class
{
    private readonly List<RegistryEntry<T>> _entries = [];
    private readonly Dictionary<ResourceId, RegistryEntry<T>> _byId = [];
    private readonly Dictionary<T, RegistryEntry<T>> _byValue = new(ReferenceEqualityComparer.Instance);

    public Registry(ResourceId key) => Key = key;

    /// <summary>Which registry this is, for example <c>base:block</c>.</summary>
    public ResourceId Key { get; }

    public bool IsFrozen { get; private set; }

    public int Count => _entries.Count;

    public RegistryEntry<T> Register(ResourceId id, T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (id.IsEmpty)
            throw new ArgumentException("Cannot register an empty ID.", nameof(id));
        if (IsFrozen)
            throw new InvalidOperationException($"Registry {Key} is frozen; cannot register {id}.");
        if (_byId.ContainsKey(id))
            throw new InvalidOperationException($"Duplicate ID {id} in registry {Key}.");
        if (_byValue.ContainsKey(value))
            throw new InvalidOperationException($"The same object is already registered in {Key}.");

        var entry = new RegistryEntry<T>(id, _entries.Count, value);
        _entries.Add(entry);
        _byId.Add(id, entry);
        _byValue.Add(value, entry);
        return entry;
    }

    /// <summary>Ends registration. Lookups are valid before and after; registering is not.</summary>
    public void Freeze() => IsFrozen = true;

    public bool Contains(ResourceId id) => _byId.ContainsKey(id);

    public bool TryGet(ResourceId id, out RegistryEntry<T> entry) => _byId.TryGetValue(id, out entry!);

    public RegistryEntry<T> Get(ResourceId id) =>
        _byId.TryGetValue(id, out var entry)
            ? entry
            : throw new KeyNotFoundException($"{id} is not registered in {Key}.");

    public RegistryEntry<T> Get(int runtimeId) =>
        (uint)runtimeId < (uint)_entries.Count
            ? _entries[runtimeId]
            : throw new ArgumentOutOfRangeException(nameof(runtimeId), runtimeId, $"No entry in {Key}.");

    public bool TryGetEntry(T value, out RegistryEntry<T> entry) => _byValue.TryGetValue(value, out entry!);

    public IEnumerator<RegistryEntry<T>> GetEnumerator() => _entries.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
