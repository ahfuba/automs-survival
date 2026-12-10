using System.Diagnostics;

namespace Automs.Game;

/// <summary>
/// Where a frame's main-thread time went, by named section (for <c>--debug-hitches</c>): each
/// slow frame's log line lists the sections that took longest. Off unless enabled; then a
/// section costs two timestamps.
/// </summary>
public static class FrameTimers
{
    public static bool Enabled { get; set; }

    private static readonly Dictionary<string, long> Spent = [];

    /// <summary>Times the rest of the enclosing scope as <paramref name="name"/>.</summary>
    public static Section Time(string name) => new(Enabled ? name : null, Enabled ? Stopwatch.GetTimestamp() : 0);

    /// <summary>The longest sections since the last call, as "name 3.2 ms, …", and starts afresh.</summary>
    public static string TakeTop(int count = 5)
    {
        var top = string.Join(", ", Spent.OrderByDescending(s => s.Value).Take(count)
            .Select(s => $"{s.Key} {Stopwatch.GetElapsedTime(0, s.Value).TotalMilliseconds:0.0} ms"));
        Spent.Clear();
        return top;
    }

    public static void Clear() => Spent.Clear();

    public readonly struct Section(string? name, long start) : IDisposable
    {
        public void Dispose()
        {
            if (name is not null)
                Spent[name] = Spent.GetValueOrDefault(name) + Stopwatch.GetTimestamp() - start;
        }
    }
}
