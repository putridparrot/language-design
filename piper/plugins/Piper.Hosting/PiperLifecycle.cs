using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Piper.Hosting;

/// <summary>
/// The order a <c>server</c> or <c>host</c> starts and stops in, from its <c>starting</c>, <c>drain</c> and
/// <c>stopping</c> clauses:
/// <list type="number">
/// <item>Started (a server listening): the <c>starting</c> hooks run, in order. Until they've finished it isn't ready, and
/// its workers wait. One that throws stops it, with exit code 1.</item>
/// <item>Asked to stop (Ctrl+C, SIGTERM): it's no longer ready, but goes on serving for the <c>drain</c>; then the
/// <c>stopping</c> hooks run, in order; then its workers are asked to stop, and a server stops taking requests.</item>
/// </list>
/// Stopping is .NET's <see cref="IHostedLifecycleService.StoppingAsync"/>, which runs before any hosted service's
/// <c>StopAsync</c>, Kestrel's among them, so requests are still served while it drains.
/// </summary>
public sealed class PiperLifecycle : IHostedLifecycleService
{
    private readonly IServiceProvider _services;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly PiperHost.LifecycleSettings _settings;
    private readonly TaskCompletionSource<bool> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _stopping;
    private int _stoppedOnce;

    internal PiperLifecycle(IServiceProvider services, IHostApplicationLifetime lifetime, PiperHost.LifecycleSettings settings)
    {
        _services = services;
        _lifetime = lifetime;
        _settings = settings;
        if (settings.Starting.Count == 0)
            _started.SetResult(true);
    }

    /// <summary>True once the <c>starting</c> hooks have all run; false if one failed (and so it's stopping).</summary>
    internal Task<bool> WhenStarted => _started.Task;

    /// <summary>The exception a failed <c>starting</c> hook threw.</summary>
    internal Exception? StartingFailure { get; private set; }

    /// <summary>Whether it's ready for requests: started, and not asked to stop.</summary>
    public bool IsReady => _started.Task is { IsCompletedSuccessfully: true, Result: true } && !_stopping;

    /// <summary>Why it isn't ready, for a readiness check to say.</summary>
    public string? NotReadyBecause =>
        _stopping ? "stopping" :
        !_started.Task.IsCompleted ? "starting" :
        _started.Task.Result ? null : "a 'starting' hook failed";

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Started: the <c>starting</c> hooks run in the background, so a host's <c>StartAsync</c> (and <c>RunAsync</c>)
    /// isn't held up by them; <see cref="PiperHost.WhenStarted"/> waits for them.
    /// </summary>
    public Task StartedAsync(CancellationToken cancellationToken)
    {
        if (_settings.Starting.Count > 0)
            _ = Task.Run(RunStartingAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task RunStartingAsync()
    {
        try
        {
            foreach (var hook in _settings.Starting)
            {
                if (_stopping)
                    break;
                await PiperHost.Invoke(_services, hook, _lifetime.ApplicationStopping).ConfigureAwait(false);
            }
            _started.TrySetResult(!_stopping);
        }
        catch (Exception e)
        {
            StartingFailure = e;
            Console.Error.WriteLine($"A 'starting' hook failed, so it's stopping: {e}");
            Environment.ExitCode = 1;
            // Stopping before anyone waiting is told it failed, so none sees it failed and still running.
            _lifetime.StopApplication();
            _started.TrySetResult(false);
        }
    }

    /// <summary>Asked to stop: no longer ready, then the drain, then the <c>stopping</c> hooks.</summary>
    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        // Once: a host stopped again (a test's, disposed after it's stopped) has done all this, and its services may be gone.
        if (Interlocked.Exchange(ref _stoppedOnce, 1) == 1)
            return;
        _stopping = true;
        // Workers waiting for the starting hooks don't start now.
        _started.TrySetResult(false);
        var shutdown = _services.GetRequiredService<Shutdown>();
        var timeout = _services.GetService<IOptions<HostOptions>>()?.Value.ShutdownTimeout ?? TimeSpan.FromSeconds(30);
        shutdown.Begin(timeout, HandBack(timeout));
        if (_settings.Drain > TimeSpan.Zero)
        {
            try
            {
                await Task.Delay(_settings.Drain, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Out of time: on to the hooks, which are told so by the same token.
            }
        }
        shutdown.Request();
        foreach (var hook in _settings.Stopping)
        {
            try
            {
                await PiperHost.Invoke(_services, hook, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"A 'stopping' hook failed: {e}");
            }
        }
    }

    /// <summary>
    /// How long before the end of <paramref name="timeout"/> (the drain and <c>shutdown</c>) <see cref="Shutdown.Ending"/>
    /// is cancelled: what <c>hand back</c> says, or 5 seconds, or half of <c>shutdown</c> if that's less.
    /// </summary>
    private TimeSpan HandBack(TimeSpan timeout)
    {
        if (_settings.HandBack is { } handBack)
            return handBack;
        var shutdown = timeout - _settings.Drain;
        var half = shutdown / 2;
        return half < FiveSeconds ? half : FiveSeconds;
    }

    private static readonly TimeSpan FiveSeconds = TimeSpan.FromSeconds(5);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
