using System.Collections.Concurrent;

namespace Automs.Game.World;

/// <summary>
/// The threads background work runs on (meshing chunks, ground for bodies, working out felled
/// trees). A few fewer than the CPU has, and at below-normal priority, so the main thread (and
/// the engine's own threads) always get a core when they need one.
/// </summary>
public static class Workers
{
    private static readonly BlockingCollection<Action> Jobs = new();

    /// <summary>How many worker threads there are.</summary>
    public static int Count { get; } = Math.Max(1, System.Environment.ProcessorCount - 4);

    static Workers()
    {
        for (var i = 0; i < Count; i++)
            new Thread(Work) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = $"Worker {i}" }.Start();
    }

    private static void Work()
    {
        foreach (var job in Jobs.GetConsumingEnumerable())
        {
            try
            {
                job();
            }
            catch (Exception e)
            {
                Godot.GD.PushError($"Background job failed: {e}");
            }
        }
    }

    /// <summary>Runs <paramref name="job"/> on a worker. It should catch its own errors (uncaught ones are only logged).</summary>
    public static void Run(Action job) => Jobs.Add(job);

    /// <summary>Runs <paramref name="job"/> on a worker; the task completes (or faults) with it.</summary>
    public static Task<T> Run<T>(Func<T> job)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Jobs.Add(() =>
        {
            try
            {
                done.SetResult(job());
            }
            catch (Exception e)
            {
                done.SetException(e);
            }
        });
        return done.Task;
    }
}
