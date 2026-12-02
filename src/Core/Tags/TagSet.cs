using Automs.Core.Ids;
using Automs.Core.Registries;

namespace Automs.Core.Tags;

/// <summary>The name of a tag, written <c>#namespace:path</c>.</summary>
public readonly record struct TagKey(ResourceId Id)
{
    public static TagKey Parse(string text) =>
        new(ResourceId.Parse(text.StartsWith('#') ? text[1..] : text));

    public override string ToString() => "#" + Id;
}

/// <summary>
/// One line of a tag definition: either a single entry (<c>base:oak_log</c>) or another
/// tag (<c>#base:logs</c>). Optional entries are skipped silently when missing, so a tag
/// can mention content from a mod that may not be installed.
/// </summary>
public readonly record struct TagEntry(ResourceId Id, bool IsTag, bool Required = true)
{
    public static TagEntry Parse(string text, bool required = true) =>
        text.StartsWith('#')
            ? new TagEntry(ResourceId.Parse(text[1..]), IsTag: true, required)
            : new TagEntry(ResourceId.Parse(text), IsTag: false, required);

    public override string ToString() => (IsTag ? "#" : "") + Id + (Required ? "" : "?");
}

/// <summary>
/// The tags for one registry. Game code asks "is this in <c>#base:logs</c>?" instead of
/// checking specific blocks, so new content joins existing behavior by joining tags.
/// </summary>
/// <remarks>
/// Definitions from several content packs are merged (later packs add entries, or replace
/// the whole tag). <see cref="Bind"/> then resolves nested tags once the registry is frozen.
/// </remarks>
public sealed class TagSet<T> where T : class
{
    private readonly Registry<T> _registry;
    private readonly Dictionary<TagKey, List<TagEntry>> _definitions = [];
    private Dictionary<TagKey, HashSet<RegistryEntry<T>>> _resolved = [];

    public TagSet(Registry<T> registry) => _registry = registry;

    public bool IsBound { get; private set; }

    /// <summary>Adds entries to a tag, or replaces everything defined so far when <paramref name="replace"/> is set.</summary>
    public void Define(TagKey key, IEnumerable<TagEntry> entries, bool replace = false)
    {
        if (IsBound)
            throw new InvalidOperationException("Tags are already bound.");
        if (replace || !_definitions.TryGetValue(key, out var list))
            _definitions[key] = list = [];
        list.AddRange(entries);
    }

    /// <summary>
    /// Resolves every tag against the frozen registry. Returns a list of problems (missing
    /// required entries, unknown tags, cycles); tags with problems resolve as far as possible.
    /// </summary>
    public IReadOnlyList<string> Bind()
    {
        if (!_registry.IsFrozen)
            throw new InvalidOperationException("Freeze the registry before binding its tags.");

        var errors = new List<string>();
        var resolved = new Dictionary<TagKey, HashSet<RegistryEntry<T>>>();
        var inProgress = new HashSet<TagKey>();

        foreach (var key in _definitions.Keys)
            Resolve(key, resolved, inProgress, errors);

        _resolved = resolved;
        IsBound = true;
        return errors;
    }

    private HashSet<RegistryEntry<T>> Resolve(
        TagKey key,
        Dictionary<TagKey, HashSet<RegistryEntry<T>>> resolved,
        HashSet<TagKey> inProgress,
        List<string> errors)
    {
        if (resolved.TryGetValue(key, out var done))
            return done;
        if (!inProgress.Add(key))
        {
            errors.Add($"Tag {key} includes itself (cycle).");
            return [];
        }

        var result = new HashSet<RegistryEntry<T>>();
        foreach (var entry in _definitions[key])
        {
            if (entry.IsTag)
            {
                var nested = new TagKey(entry.Id);
                if (_definitions.ContainsKey(nested))
                    result.UnionWith(Resolve(nested, resolved, inProgress, errors));
                else if (entry.Required)
                    errors.Add($"Tag {key} refers to unknown tag {nested}.");
            }
            else if (_registry.TryGet(entry.Id, out var registered))
            {
                result.Add(registered);
            }
            else if (entry.Required)
            {
                errors.Add($"Tag {key} refers to {entry.Id}, which is not registered in {_registry.Key}.");
            }
        }

        inProgress.Remove(key);
        resolved[key] = result;
        return result;
    }

    public bool Contains(TagKey key, RegistryEntry<T> entry)
    {
        EnsureBound();
        return _resolved.TryGetValue(key, out var set) && set.Contains(entry);
    }

    public IReadOnlyCollection<RegistryEntry<T>> Get(TagKey key)
    {
        EnsureBound();
        return _resolved.TryGetValue(key, out var set) ? set : [];
    }

    public IEnumerable<TagKey> Keys => _definitions.Keys;

    private void EnsureBound()
    {
        if (!IsBound)
            throw new InvalidOperationException("Tags are not bound yet.");
    }
}
