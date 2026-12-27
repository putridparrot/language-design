using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Piper.Hosting;

/// <summary>
/// What the code a <c>host</c> or a <c>server</c> declaration writes calls: its workers, the hooks run as it stops,
/// how long it has to stop, and its logging. A worker or a hook is a handler whose parameters are services, resolved
/// from a scope of their own (a <c>CancellationToken</c> is the one the host gives), which may return a value or a task.
/// </summary>
public static class PiperHost
{
    /// <summary>
    /// <c>provider IEventStore from "Events";</c>: the provider of <typeparamref name="T"/> the configuration's
    /// <paramref name="section"/> chooses (<c>Events:Provider</c>, the local one if none), made from its settings, and
    /// registered as a singleton. A provider that can't be made stops the program as it starts, saying why.
    /// </summary>
    public static T Provider<T>(IHostApplicationBuilder builder, string section) where T : class
    {
        var provider = Provider<T>(builder.Configuration, section);
        builder.Services.AddSingleton(provider);
        return provider;
    }

    /// <summary>The provider of <typeparamref name="T"/> that <paramref name="section"/> of any configuration chooses.</summary>
    public static T Provider<T>(Microsoft.Extensions.Configuration.IConfiguration configuration, string section) where T : class =>
        Piper.Runtime.PiperProviders.Create<T>(Settings(configuration, section));

    /// <summary>The settings in <paramref name="section"/> of the configuration, for a provider to read (a <c>database</c> clause's).</summary>
    public static Piper.Runtime.ProviderSettings Settings(Microsoft.Extensions.Configuration.IConfiguration configuration, string section) =>
        new(section, Values(configuration, section), changed =>
            ChangeToken.OnChange(configuration.GetReloadToken, () => changed(new(section, Values(configuration, section)))));

    private static IEnumerable<KeyValuePair<string, string?>> Values(Microsoft.Extensions.Configuration.IConfiguration configuration, string section) =>
        Microsoft.Extensions.Configuration.ConfigurationExtensions.AsEnumerable(configuration.GetSection(section), makePathsRelative: true);

    /// <summary><c>logging off;</c>: no logging providers, so the program writes nothing to the console.</summary>
    public static void LoggingOff(IHostApplicationBuilder builder) => builder.Logging.ClearProviders();

    /// <summary>
    /// What Piper.Runtime reports (a persisted actor's snapshot that wasn't kept) goes to the program's logger, under
    /// <c>Piper.Events</c>, rather than standard error: a server or host calls it once it's built.
    /// </summary>
    public static void UseLogging(IServiceProvider services)
    {
        if (services.GetService<ILoggerFactory>()?.CreateLogger(Piper.Runtime.PiperDiagnostics.Name) is not { } logger)
            return;
        Piper.Runtime.PiperDiagnostics.Log = (message, exception) =>
        {
            if (exception is null)
                logger.LogInformation("{Message}", message);
            else
                logger.LogWarning(exception, "{Message}", message);
        };
    }

    /// <summary>
    /// <c>shutdown 30 seconds;</c>: how long workers, <c>stopping</c> hooks and requests have to finish once it's asked
    /// to stop, after any <c>drain</c>.
    /// </summary>
    public static void ShutdownTimeout(IHostApplicationBuilder builder, TimeSpan timeout) =>
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = timeout);

    /// <summary>
    /// <c>shutdown 20 seconds hand back 8 seconds;</c>: how long before the time to stop runs out a
    /// <see cref="Shutdown"/>'s <c>Ending</c> is cancelled (5 seconds without it, or half of <c>shutdown</c> if that's less).
    /// </summary>
    public static void HandBack(IHostApplicationBuilder builder, TimeSpan handBack) => Lifecycle(builder.Services).HandBack = handBack;

    /// <summary>
    /// <c>drain 5 seconds;</c>: once asked to stop, it's no longer ready (a server's <c>ready</c> answers 503) but goes
    /// on serving for this long, so whatever routes requests to it (a Kubernetes Service, a load balancer) can catch up;
    /// then its <c>stopping</c> hooks run. The time comes on top of <c>shutdown</c>'s, so .NET's
    /// <c>ShutdownTimeout</c> is their sum.
    /// </summary>
    public static void Drain(IHostApplicationBuilder builder, TimeSpan drain)
    {
        Lifecycle(builder.Services).Drain = drain;
        builder.Services.PostConfigure<HostOptions>(options =>
        {
            if (options.ShutdownTimeout != Timeout.InfiniteTimeSpan)
                options.ShutdownTimeout += drain;
        });
    }

    /// <summary>
    /// <c>starting (db: Db) =&gt; await db.Migrate();</c>: run once it has started (a server is listening, so its
    /// liveness passes), in the order written, before it's ready and before its workers start. One that throws stops it,
    /// with exit code 1, as a failing worker does.
    /// </summary>
    public static void OnStarting(IHostApplicationBuilder builder, Delegate hook) => Lifecycle(builder.Services).Starting.Add(hook);

    /// <summary>
    /// <c>worker (jobs: Jobs, stopping: CancellationToken) =&gt; RunWorkers(jobs, stopping);</c>: run in the background
    /// as the host starts, for as long as it runs, with its services from one scope. A <c>CancellationToken</c>
    /// parameter is cancelled as the host stops, and the host waits for it to finish (up to <c>shutdown</c>'s time).
    /// If it throws, the host logs it and stops, as .NET's hosted services do, rather than carrying on without it.
    /// </summary>
    public static void Worker(IHostApplicationBuilder builder, Delegate worker)
    {
        Lifecycle(builder.Services);
        builder.Services.AddSingleton<IHostedService>(services => new HandlerWorker(services, worker, null));
    }

    /// <summary>
    /// <c>worker every 1 second (auction: Auctioneer) =&gt; auction.Tick(DateTime.UtcNow);</c>: run as the host starts,
    /// then once each period (a run taking longer than the period skips the ticks it missed), each run with services
    /// from a scope of its own. If a run throws, it's logged, and the next runs as usual.
    /// </summary>
    public static void Worker(IHostApplicationBuilder builder, TimeSpan every, Delegate worker)
    {
        Lifecycle(builder.Services);
        builder.Services.AddSingleton<IHostedService>(services => new HandlerWorker(services, worker, every));
    }

    /// <summary>
    /// <c>stopping (jobs: Jobs) =&gt; await jobs.Finish();</c>: run when the host is asked to stop (Ctrl+C, or SIGTERM
    /// from Kubernetes), after any <c>drain</c> and before its workers are asked to stop, and waited for. A
    /// <c>CancellationToken</c> is cancelled when the time to stop runs out.
    /// </summary>
    public static void OnStopping(IHostApplicationBuilder builder, Delegate hook) => Lifecycle(builder.Services).Stopping.Add(hook);

    /// <summary>
    /// Completes once the <c>starting</c> hooks have all run (at once if there are none), or throws if one failed: for
    /// a test, after <c>StartAsync</c>, to wait until the app is ready.
    /// </summary>
    public static async Task WhenStarted(IServiceProvider services)
    {
        if (services.GetService<PiperLifecycle>() is { } lifecycle && !await lifecycle.WhenStarted.ConfigureAwait(false) && lifecycle.StartingFailure is not null)
            throw new InvalidOperationException("A 'starting' hook failed, so it was stopped.", lifecycle.StartingFailure);
    }

    /// <summary>The program's one lifecycle, registered the first time a clause needs it.</summary>
    private static LifecycleSettings Lifecycle(IServiceCollection services)
    {
        if (services.FirstOrDefault(d => d.ServiceType == typeof(LifecycleSettings))?.ImplementationInstance is LifecycleSettings settings)
            return settings;
        settings = new LifecycleSettings();
        services.AddSingleton(settings);
        services.AddSingleton<Shutdown>();
        services.AddSingleton(provider => new PiperLifecycle(provider, provider.GetRequiredService<IHostApplicationLifetime>(), settings));
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<PiperLifecycle>());
        return settings;
    }

    /// <summary>
    /// What a handler's parameter is given: the service registered for its type, with the key its <c>[FromKeyedServices("fast")]</c>
    /// says, if it has one.
    /// </summary>
    private static object Service(IServiceProvider services, ParameterInfo parameter) =>
        parameter.GetCustomAttribute<FromKeyedServicesAttribute>() is { Key: { } key }
            ? services.GetRequiredKeyedService(parameter.ParameterType, key)
            : services.GetRequiredService(parameter.ParameterType);

    /// <summary>
    /// Calls <paramref name="handler"/> with its parameters from a new scope's services (a CancellationToken is
    /// <paramref name="cancellation"/>), awaiting it if it returns a task; what it returned, or null.
    /// </summary>
    public static async Task<object?> Invoke(IServiceProvider services, Delegate handler, CancellationToken cancellation)
    {
        await using var scope = services.CreateAsyncScope();
        var arguments = handler.Method.GetParameters()
            .Skip(handler.Target is not null && handler.Method.IsStatic ? 1 : 0)
            .Select(p => p.ParameterType == typeof(CancellationToken) ? cancellation : Service(scope.ServiceProvider, p))
            .ToArray();
        object? result;
        try
        {
            result = handler.DynamicInvoke(arguments);
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            throw e.InnerException;
        }
        switch (result)
        {
            case Task task:
                await task.ConfigureAwait(false);
                return task.GetType().IsGenericType ? task.GetType().GetProperty("Result")!.GetValue(task) : null;
            case ValueTask valueTask:
                await valueTask.ConfigureAwait(false);
                return null;
            default:
                // A ValueTask<T>: as a task, for its result.
                if (result?.GetType() is { IsGenericType: true } type && type.GetGenericTypeDefinition() == typeof(ValueTask<>))
                {
                    var asTask = (Task)type.GetMethod("AsTask")!.Invoke(result, null)!;
                    await asTask.ConfigureAwait(false);
                    return asTask.GetType().GetProperty("Result")!.GetValue(asTask);
                }
                return result;
        }
    }

    /// <summary>What the <c>starting</c>, <c>drain</c> and <c>stopping</c> clauses said, gathered as the host is built.</summary>
    internal sealed class LifecycleSettings
    {
        public List<Delegate> Starting { get; } = [];
        public List<Delegate> Stopping { get; } = [];
        public TimeSpan Drain { get; set; }
        public TimeSpan? HandBack { get; set; }
    }

    private sealed class HandlerWorker(IServiceProvider services, Delegate worker, TimeSpan? every) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stopping)
        {
            try
            {
                // After the `starting` hooks, so a worker never sees what they prepare (a migrated database) unready;
                // and not at all if one failed, as the host is stopping.
                if (services.GetService<PiperLifecycle>() is { } lifecycle && !await lifecycle.WhenStarted.WaitAsync(stopping))
                    return;
                if (every is not { } period)
                {
                    await Invoke(services, worker, stopping);
                    return;
                }
                using var timer = new PeriodicTimer(period);
                do
                {
                    try
                    {
                        await Invoke(services, worker, stopping);
                    }
                    catch (Exception e) when (!stopping.IsCancellationRequested)
                    {
                        services.GetService<ILoggerFactory>()?.CreateLogger("Piper.Hosting.Worker")
                            .LogError(e, "A worker's run failed; it runs again in {Period}.", period);
                    }
                }
                while (await timer.WaitForNextTickAsync(stopping));
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                // Stopping, as asked.
            }
        }
    }
}
