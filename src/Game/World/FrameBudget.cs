using System.Diagnostics;
using Godot;

namespace Automs.Game.World;

/// <summary>
/// One time budget per frame for all main-thread work that can wait (uploading chunk meshes,
/// putting ground in place for bodies): systems share it, so two of them can't each spend a
/// budget of their own in the same frame. Work beyond it waits for the next frame.
/// </summary>
/// <example>
/// <code>
/// while (FrameBudget.HasTime &amp;&amp; queue.TryDequeue(out var job))
///     using (FrameBudget.Measure())
///         Apply(job);
/// </code>
/// </example>
public static class FrameBudget
{
    /// <summary>Milliseconds per frame.</summary>
    public static double BudgetMs { get; set; } = 4.0;

    private static ulong _frame = ulong.MaxValue;
    private static long _spent;

    /// <summary>Whether this frame's budget has time left. Always true until something has been spent, so work never starves.</summary>
    public static bool HasTime
    {
        get
        {
            Roll();
            return _spent == 0 || Stopwatch.GetElapsedTime(0, _spent).TotalMilliseconds < BudgetMs;
        }
    }

    /// <summary>Charges the time until the returned scope is disposed to this frame's budget.</summary>
    public static Scope Measure() => new(Stopwatch.GetTimestamp());

    private static void Roll()
    {
        var frame = Engine.GetProcessFrames();
        if (frame != _frame)
        {
            _frame = frame;
            _spent = 0;
        }
    }

    public readonly struct Scope(long start) : IDisposable
    {
        public void Dispose()
        {
            Roll();
            _spent += Stopwatch.GetTimestamp() - start;
        }
    }
}
