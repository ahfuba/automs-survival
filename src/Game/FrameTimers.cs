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

/// <summary>
/// With <c>--debug-hitches</c>: samples what the game allocates (the runtime reports one
/// allocation in about every 100 KB), so the log can say which types make the garbage that
/// makes the collector run.
/// </summary>
public sealed class AllocationSampler : System.Diagnostics.Tracing.EventListener
{
    private readonly Dictionary<string, long> _types = [];

    protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
            EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Verbose, (System.Diagnostics.Tracing.EventKeywords)0x1); // GC
    }

    protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
    {
        if (e.EventName != "GCAllocationTick_V4" || e.PayloadNames is null || e.Payload is null)
            return;
        var name = e.Payload[e.PayloadNames.IndexOf("TypeName")] as string ?? "?";
        lock (_types)
            _types[name] = _types.GetValueOrDefault(name) + 1;
    }

    /// <summary>The types allocated most since the last call (about 100 KB a sample), and starts afresh.</summary>
    public string TakeTop(int count = 6)
    {
        lock (_types)
        {
            var top = string.Join(", ", _types.OrderByDescending(t => t.Value).Take(count).Select(t => $"{t.Key} {t.Value / 10.0:0.0} MB"));
            _types.Clear();
            return top;
        }
    }
}
