using System.Collections.Concurrent;
using OpenFeature;
using OpenFeature.Constant;
using OpenFeature.Model;
using Piper.Runtime;

namespace Piper.OpenFeature;

/// <summary>
/// Feature flags from a flag service, through OpenFeature's .NET SDK: any OpenFeature provider (flagd's, LaunchDarkly's, one of
/// your own) answers Piper's <see cref="IFeatureFlags"/>. The program brings the provider's package and names it, for
/// configuration to choose:
/// <code>
/// OpenFeatureFlags.Register("flagd", settings => FlagdProvider(Uri(settings.Required("Connection"))));
/// // appsettings.json: "Features": { "Provider": "flagd", "Connection": "http://localhost:8013" }
/// </code>
/// The key asked about is OpenFeature's targeting key. A flag is on if it's a boolean that's true, or a string that isn't empty or
/// <c>off</c>, which is its variant. One that isn't there, or that the service can't answer for, is off; the second is reported
/// (<see cref="PiperDiagnostics"/>), once until it changes. In a simulation, an answer is one of the run's choices, as the local provider's is.
/// Changes take effect as the service sends them, with nothing to restart.
/// </summary>
/// <remarks>
/// <see cref="IFeatureFlags"/> answers at once, and OpenFeature's client is asynchronous. Most providers keep the flags in memory and
/// have the answer already; with one that calls its service for each, the thread waits for it.
/// </remarks>
public sealed class OpenFeatureFlags : IFeatureFlags, IDisposable, IAsyncDisposable
{
    private readonly string? _domain;

    // What's been reported, by flag; the service's own, which every flag has, is under "".
    private readonly ConcurrentDictionary<string, ErrorType> _problems = new();

    /// <summary>Flags from <paramref name="client"/>, which the program has set up: <c>Api.Instance.GetClient()</c> has the default provider.</summary>
    public OpenFeatureFlags(IFeatureClient client) => Client = client;

    /// <summary>
    /// Flags from <paramref name="provider"/>, which is started, and stopped when this is disposed. It has <paramref name="within"/>
    /// (10 seconds) to be ready; if it isn't by then, the program goes on, with flags off until it is.
    /// </summary>
    public OpenFeatureFlags(FeatureProvider provider, TimeSpan? within = null)
    {
        // A domain of its own, so that two of these, or the program's own use of OpenFeature, don't replace each other's provider.
        // The hooks and context the program gives Api.Instance still apply.
        _domain = $"piper-{Guid.NewGuid():N}";
        Client = Api.Instance.GetClient(_domain);
        var name = provider.GetMetadata()?.Name ?? provider.GetType().Name;
        Exception? problem = null;
        var ready = false;
        try
        {
            ready = Task.Run(() => Api.Instance.SetProviderAsync(_domain, provider)).Wait(within ?? TimeSpan.FromSeconds(10)) && Client.ProviderStatus == ProviderStatus.Ready;
        }
        catch (AggregateException e)
        {
            problem = e.GetBaseException();
        }
        if (!ready)
            PiperDiagnostics.Log($"The feature flag provider {name} isn't ready, so flags are off until it is.", problem ?? new ProviderException($"It's {Client.ProviderStatus}."));
    }

    /// <summary>OpenFeature's own client, for what <see cref="IFeatureFlags"/> doesn't have: hooks, a context, other types of flag.</summary>
    public IFeatureClient Client { get; }

    /// <summary>
    /// Names an OpenFeature provider for configuration to choose, <c>Features:Provider</c>, made from the rest of the section. A
    /// program calls it before it builds its server or host.
    /// </summary>
    public static void Register(string name, Func<ProviderSettings, FeatureProvider> create) =>
        PiperProviders.Register<IFeatureFlags>(name, settings => new OpenFeatureFlags(create(settings)));

    /// <summary>Registers <c>openfeature</c>: whichever provider the program has given OpenFeature, with <c>Api.Instance.SetProviderAsync</c>.</summary>
    public static void RegisterProviders() =>
        PiperProviders.Register<IFeatureFlags>("openfeature", _ => new OpenFeatureFlags(Api.Instance.GetClient()));

    public bool IsOn(string flag) => FeatureFlagRuns.Answer(flag, null, Ask(flag, null) is not null, PiperRuntime.Current);

    public bool IsOn(string flag, string key) => FeatureFlagRuns.Answer(flag, key, Ask(flag, key) is not null, PiperRuntime.Current);

    public string? Variant(string flag, string key) => FeatureFlagRuns.Answer(flag, key, Ask(flag, key), ["on"], PiperRuntime.Current);

    /// <summary>The variant given, <c>on</c> for a boolean, or null if it's off.</summary>
    private string? Ask(string flag, string? key)
    {
        var context = key is null ? EvaluationContext.Empty : EvaluationContext.Builder().SetTargetingKey(key).Build();
        var boolean = Wait(() => Client.GetBooleanDetailsAsync(flag, false, context));
        if (boolean.ErrorType != ErrorType.TypeMismatch)
        {
            Report(flag, boolean.ErrorType, boolean.ErrorMessage);
            return boolean.Value ? "on" : null;
        }
        var text = Wait(() => Client.GetStringDetailsAsync(flag, "", context));
        Report(flag, text.ErrorType, text.ErrorMessage);
        return string.IsNullOrEmpty(text.Value) || text.Value.Equals("off", StringComparison.OrdinalIgnoreCase) ? null : text.Value;
    }

    /// <summary>A flag that isn't there is off, and no problem. Any other is said once, until it's another or is over.</summary>
    private void Report(string flag, ErrorType error, string? message)
    {
        if (error is ErrorType.None or ErrorType.FlagNotFound)
        {
            if (!_problems.IsEmpty)
            {
                _problems.TryRemove(flag, out _);
                _problems.TryRemove("", out _);
            }
            return;
        }
        var isService = error is ErrorType.ProviderNotReady or ErrorType.ProviderFatal;
        var about = isService ? "" : flag;
        if (_problems.TryGetValue(about, out var last) && last == error)
            return;
        _problems[about] = error;
        PiperDiagnostics.Log(isService ? "Feature flags can't be read, so they're off until they can." : $"The feature flag {flag} couldn't be read, so it's off.", new ProviderException(string.IsNullOrEmpty(message) ? $"{error}." : $"{error}: {message}"));
    }

    /// <summary>Waits where nothing can be waiting for this thread: a scheduler or a context with only one would never go on.</summary>
    private static T Wait<T>(Func<Task<T>> ask) =>
        (SynchronizationContext.Current is null && TaskScheduler.Current == TaskScheduler.Default ? ask() : Task.Run(ask)).GetAwaiter().GetResult();

    /// <summary>Stops the provider it was given, which sends what it still has to. A client's is the program's own.</summary>
    public async ValueTask DisposeAsync()
    {
        // OpenFeature stops a provider when another takes its place.
        if (_domain is not null)
            await Api.Instance.SetProviderAsync(_domain, new Stopped()).ConfigureAwait(false);
    }

    public void Dispose() => Task.Run(async () => await DisposeAsync()).GetAwaiter().GetResult();

    private sealed class Stopped : FeatureProvider
    {
        public override Metadata GetMetadata() => new("stopped");

        private static Task<ResolutionDetails<T>> Default<T>(string flag, T value) => Task.FromResult(new ResolutionDetails<T>(flag, value));

        public override Task<ResolutionDetails<bool>> ResolveBooleanValueAsync(string flagKey, bool defaultValue, EvaluationContext? context = null, CancellationToken cancellationToken = default) => Default(flagKey, defaultValue);

        public override Task<ResolutionDetails<string>> ResolveStringValueAsync(string flagKey, string defaultValue, EvaluationContext? context = null, CancellationToken cancellationToken = default) => Default(flagKey, defaultValue);

        public override Task<ResolutionDetails<int>> ResolveIntegerValueAsync(string flagKey, int defaultValue, EvaluationContext? context = null, CancellationToken cancellationToken = default) => Default(flagKey, defaultValue);

        public override Task<ResolutionDetails<double>> ResolveDoubleValueAsync(string flagKey, double defaultValue, EvaluationContext? context = null, CancellationToken cancellationToken = default) => Default(flagKey, defaultValue);

        public override Task<ResolutionDetails<Value>> ResolveStructureValueAsync(string flagKey, Value defaultValue, EvaluationContext? context = null, CancellationToken cancellationToken = default) => Default(flagKey, defaultValue);
    }
}
