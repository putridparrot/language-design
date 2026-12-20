namespace Piper.Runtime;

/// <summary>
/// Locks shared by every process using the same provider: at most one holder of a name at a time, held for a lease that
/// the holder renews while it runs, so a holder that crashes lets go when its lease runs out. A service chosen by
/// configuration as the others are (<c>provider locks: IDistributedLocks from "Locks";</c>): <c>memory</c>, the local
/// one, shared within the process; and, with the data plugin, <c>sqlite</c>, <c>postgres</c> and <c>sqlserver</c>,
/// leases in a database the processes share.
/// <code>
/// await using let held = await locks.Lock("nightly-report", 30s);
/// await Report(held.Lost);          // stops if the lease is lost
/// </code>
/// A provider implements the three lease operations; taking, waiting for and renewing a lock are written once, here.
/// Each time a name is taken it gets a larger <see cref="HeldLock.Token"/> (a fencing token), so what the holder writes
/// to can refuse a holder whose lease ran out while it was paused, as another may hold the lock by then.
/// </summary>
public interface IDistributedLocks
{
    /// <summary>
    /// Takes <paramref name="name"/> for <paramref name="holder"/> until <paramref name="lease"/> from now, if no one
    /// holds it (or a lease has run out): its new token, larger than any it had before; null if someone else holds it.
    /// </summary>
    Task<long?> AcquireAsync(string name, string holder, TimeSpan lease);

    /// <summary>Extends <paramref name="holder"/>'s lease on <paramref name="name"/>: false if it isn't held by them with <paramref name="token"/> any more.</summary>
    Task<bool> RenewAsync(string name, string holder, long token, TimeSpan lease);

    /// <summary>Lets go of <paramref name="name"/>, if <paramref name="holder"/> still holds it with <paramref name="token"/>.</summary>
    Task ReleaseAsync(string name, string holder, long token);

    /// <summary>
    /// <paramref name="name"/>, held for <paramref name="lease"/> and renewed every third of it until it's disposed; or
    /// None at once if another holds it.
    /// </summary>
    async Task<HeldLock?> TryLock(string name, TimeSpan lease)
    {
        HeldLock.Check(name, lease);
        var holder = Guid.NewGuid().ToString("N");
        return await AcquireAsync(name, holder, lease) is { } token ? HeldLock.Start(this, name, holder, token, lease) : null;
    }

    /// <summary>
    /// <paramref name="name"/>, held for <paramref name="lease"/> and renewed until it's disposed, waiting for it as long
    /// as it takes, or up to <paramref name="within"/> (then a TimeoutException). It's tried again every second, or
    /// every third of the lease if that's shorter, on the runtime's clock.
    /// </summary>
    async Task<HeldLock> Lock(string name, TimeSpan lease, TimeSpan? within = null, CancellationToken cancellation = default)
    {
        HeldLock.Check(name, lease);
        var runtime = PiperRuntime.Current;
        var until = within is { } limit ? runtime.UtcNow + limit : (DateTime?)null;
        var every = TimeSpan.FromTicks(Math.Min(TimeSpan.FromSeconds(1).Ticks, Math.Max(lease.Ticks / 3, 1)));
        while (true)
        {
            if (await TryLock(name, lease) is { } held)
                return held;
            if (until is { } end && runtime.UtcNow + every > end)
                throw new TimeoutException($"The lock '{name}' was held by another for more than {within!.Value.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)} s.");
            await runtime.Delay(every, cancellation);
        }
    }
}

/// <summary>
/// A lock taken from <see cref="IDistributedLocks"/>, renewed in the background every third of its lease until it's
/// disposed (<c>using</c> or <c>await using</c>), which lets go of it. If a renewal finds the lease gone (it ran out while
/// this process was paused or cut off, and another took it), or can't renew before it runs out, <see cref="Lost"/> is
/// cancelled: work done under the lock should stop, as it may no longer be the only one.
/// </summary>
public sealed class HeldLock : IAsyncDisposable, IDisposable
{
    private readonly IDistributedLocks _locks;
    private readonly string _holder;
    private readonly TimeSpan _lease;
    private readonly CancellationTokenSource _lost = new();
    private readonly CancellationTokenSource _stop = new();
    private Task _renewing = Task.CompletedTask;
    private int _released;

    private HeldLock(IDistributedLocks locks, string name, string holder, long token, TimeSpan lease)
    {
        _locks = locks;
        Name = name;
        _holder = holder;
        Token = token;
        _lease = lease;
    }

    /// <summary>The lock's name.</summary>
    public string Name { get; }

    /// <summary>
    /// Larger each time the name is taken (a fencing token): pass it with writes made under the lock, so what's written
    /// to can refuse one carrying a smaller token than it has seen, from a holder that lost the lock without knowing.
    /// </summary>
    public long Token { get; }

    /// <summary>Cancelled once the lease is lost; never, while it's held.</summary>
    public CancellationToken Lost => _lost.Token;

    /// <summary>Whether it's still held: not lost, and not let go.</summary>
    public bool IsHeld => !_lost.IsCancellationRequested && Volatile.Read(ref _released) == 0;

    internal static void Check(string name, TimeSpan lease)
    {
        if (string.IsNullOrEmpty(name))
            throw new ArgumentException("A lock needs a name.", nameof(name));
        if (lease <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(lease), lease, "A lock's lease must last some time.");
    }

    internal static HeldLock Start(IDistributedLocks locks, string name, string holder, long token, TimeSpan lease)
    {
        var held = new HeldLock(locks, name, holder, token, lease);
        held._renewing = PiperRuntime.Current.Start(held.RenewAsync);
        return held;
    }

    /// <summary>Renews every third of the lease; once a renewal is refused, or none has worked for a whole lease, it's lost.</summary>
    private async Task RenewAsync()
    {
        var runtime = PiperRuntime.Current;
        var renewed = runtime.UtcNow;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await runtime.Delay(_lease / 3, _stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            bool kept;
            try
            {
                kept = await _locks.RenewAsync(Name, _holder, Token, _lease);
            }
            catch (Exception) when (!_stop.IsCancellationRequested)
            {
                // The store couldn't be reached: still held until the lease would run out.
                kept = runtime.UtcNow - renewed < _lease;
                if (kept)
                    continue;
            }
            if (!kept)
            {
                if (runtime is PiperSimulation simulation)
                    simulation.Log($"lock {Name} lost (token {Token})");
                // Cancel, not CancelAsync, whose callbacks run on the thread pool, outside a simulation.
                _lost.Cancel();
                return;
            }
            renewed = runtime.UtcNow;
        }
    }

    /// <summary>Stops renewing and lets go of the lock, so another can take it at once rather than when the lease runs out.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _released, 1) == 1)
            return;
        _stop.Cancel();
        await _renewing;
        if (!_lost.IsCancellationRequested)
        {
            try
            {
                await _locks.ReleaseAsync(Name, _holder, Token);
            }
            catch (Exception)
            {
                // Unreachable: the lease runs out by itself.
            }
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}

/// <summary>
/// The local <see cref="IDistributedLocks"/>: leases kept in this process, on the runtime's clock (so a simulation's
/// leases run out in simulated time). Shared by whatever is given the same instance: the nodes of a cluster in one
/// process, or a program on its own.
/// </summary>
public sealed class MemoryDistributedLocks : IDistributedLocks
{
    private readonly Dictionary<string, (string? Holder, long Token, DateTime Expires)> _locks = [];

    public Task<long?> AcquireAsync(string name, string holder, TimeSpan lease)
    {
        var now = PiperRuntime.Current.UtcNow;
        lock (_locks)
        {
            _locks.TryGetValue(name, out var current);
            if (current.Holder is not null && current.Expires > now)
                return Task.FromResult<long?>(null);
            var token = current.Token + 1;
            _locks[name] = (holder, token, now + lease);
            return Task.FromResult<long?>(token);
        }
    }

    public Task<bool> RenewAsync(string name, string holder, long token, TimeSpan lease)
    {
        var now = PiperRuntime.Current.UtcNow;
        lock (_locks)
        {
            if (!_locks.TryGetValue(name, out var current) || current.Holder != holder || current.Token != token)
                return Task.FromResult(false);
            _locks[name] = (holder, token, now + lease);
            return Task.FromResult(true);
        }
    }

    public Task ReleaseAsync(string name, string holder, long token)
    {
        lock (_locks)
        {
            // The token stays, so the next holder's is larger.
            if (_locks.TryGetValue(name, out var current) && current.Holder == holder && current.Token == token)
                _locks[name] = (null, token, DateTime.MinValue);
        }
        return Task.CompletedTask;
    }
}
