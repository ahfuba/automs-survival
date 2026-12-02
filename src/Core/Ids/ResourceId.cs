namespace Automs.Core.Ids;

/// <summary>
/// A namespaced identifier such as <c>base:oak_log</c> or <c>somemod:copper_gear</c>.
/// Every piece of content is identified by one of these, never by a number, so adding or
/// removing content can never shift IDs and corrupt saved worlds.
/// </summary>
/// <remarks>
/// Namespace: <c>[a-z0-9_.-]+</c>. Path: <c>[a-z0-9_.-]</c> segments separated by single <c>/</c>.
/// </remarks>
public readonly struct ResourceId : IEquatable<ResourceId>, IComparable<ResourceId>
{
    /// <summary>The namespace of the base game, which is itself loaded like a mod.</summary>
    public const string BaseNamespace = "base";

    public string Namespace { get; }
    public string Path { get; }

    public ResourceId(string @namespace, string path)
    {
        if (!IsValidNamespace(@namespace))
            throw new ArgumentException($"Invalid namespace '{@namespace}'.", nameof(@namespace));
        if (!IsValidPath(path))
            throw new ArgumentException($"Invalid path '{path}'.", nameof(path));
        Namespace = @namespace;
        Path = path;
    }

    /// <summary>True for <c>default(ResourceId)</c>, which is never a valid ID.</summary>
    public bool IsEmpty => Namespace is null;

    /// <summary>Creates an ID in the base game's namespace.</summary>
    public static ResourceId Base(string path) => new(BaseNamespace, path);

    /// <summary>Parses <c>namespace:path</c>. Text without a namespace is in <see cref="BaseNamespace"/>.</summary>
    public static ResourceId Parse(string text) =>
        TryParse(text, out var id) ? id : throw new FormatException($"Invalid resource ID '{text}'.");

    public static bool TryParse(string? text, out ResourceId id)
    {
        id = default;
        if (string.IsNullOrEmpty(text))
            return false;

        var colon = text.IndexOf(':');
        var ns = colon < 0 ? BaseNamespace : text[..colon];
        var path = colon < 0 ? text : text[(colon + 1)..];
        if (!IsValidNamespace(ns) || !IsValidPath(path))
            return false;

        id = new ResourceId(ns, path);
        return true;
    }

    public static bool IsValidNamespace(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return false;
        foreach (var c in value)
            if (!IsNameChar(c))
                return false;
        return true;
    }

    public static bool IsValidPath(string? value)
    {
        if (string.IsNullOrEmpty(value) || value[0] == '/' || value[^1] == '/')
            return false;
        var previousSlash = false;
        foreach (var c in value)
        {
            if (c == '/')
            {
                if (previousSlash)
                    return false;
                previousSlash = true;
                continue;
            }
            if (!IsNameChar(c))
                return false;
            previousSlash = false;
        }
        return true;
    }

    private static bool IsNameChar(char c) =>
        c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '.' or '-';

    public bool Equals(ResourceId other) =>
        string.Equals(Namespace, other.Namespace, StringComparison.Ordinal) &&
        string.Equals(Path, other.Path, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is ResourceId other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Namespace, Path);

    public int CompareTo(ResourceId other)
    {
        var byNamespace = string.CompareOrdinal(Namespace, other.Namespace);
        return byNamespace != 0 ? byNamespace : string.CompareOrdinal(Path, other.Path);
    }

    public override string ToString() => IsEmpty ? "<empty>" : $"{Namespace}:{Path}";

    public static bool operator ==(ResourceId left, ResourceId right) => left.Equals(right);
    public static bool operator !=(ResourceId left, ResourceId right) => !left.Equals(right);
}
