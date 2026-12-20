using System.Diagnostics;

namespace Piper.Hosting;

/// <summary>
/// How a <c>server</c> or <c>host</c> is stopping, for a worker or hook to take as a parameter instead of a
/// <c>CancellationToken</c>, when it needs to tell "take no more work" from "time's up":
/// <code>
/// worker (jobs: Jobs, shutdown: Shutdown) =&gt; RunWorkers(jobs, shutdown.Requested, shutdown.Ending);
/// </code>
/// </summary>
public sealed class Shutdown : IDisposable
{
    private readonly CancellationTokenSource _requested = new();
    private readonly CancellationTokenSource _ending = new();
    private long _deadline;   // a Stopwatch timestamp; 0 until it's asked to stop, or with no time limit

    /// <summary>
    /// Cancelled when it's asked to stop, once any <c>drain</c> is over, before the <c>stopping</c> hooks run: take no
    /// more work, but finish what's in hand.
    /// </summary>
    public CancellationToken Requested => _requested.Token;

    /// <summary>
    /// Cancelled shortly before the time to stop runs out (<c>shutdown</c>'s <c>hand back</c>: 5 seconds before, or
    /// halfway through <c>shutdown</c> if that's sooner): give back what isn't finished, or save where it got to, and
    /// return.
    /// </summary>
    public CancellationToken Ending => _ending.Token;

    /// <summary>The time left to stop in; <see cref="Timeout.InfiniteTimeSpan"/> before it's asked to, or with no limit.</summary>
    public TimeSpan Remaining
    {
        get
        {
            var deadline = Interlocked.Read(ref _deadline);
            if (deadline == 0)
                return Timeout.InfiniteTimeSpan;
            var left = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), deadline);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    /// <summary>
    /// Asked to stop, with <paramref name="timeout"/> to do it in (.NET's <c>ShutdownTimeout</c>: the drain and
    /// <c>shutdown</c>), <see cref="Ending"/> cancelled <paramref name="handBack"/> before its end.
    /// </summary>
    internal void Begin(TimeSpan timeout, TimeSpan handBack)
    {
        if (timeout == Timeout.InfiniteTimeSpan)
            return;
        Interlocked.Exchange(ref _deadline, Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency));
        var until = timeout - handBack;
        if (until <= TimeSpan.Zero)
            _ending.Cancel();
        else
            _ending.CancelAfter(until);
    }

    /// <summary>The drain is over: <see cref="Requested"/>.</summary>
    internal void Request() => _requested.Cancel();

    public void Dispose()
    {
        _requested.Dispose();
        _ending.Dispose();
    }
}
