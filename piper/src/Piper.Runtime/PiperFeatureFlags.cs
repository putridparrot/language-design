using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace Piper.Runtime;

/// <summary>
/// Feature flags: whether a feature is on, for everyone or for a key (a user, a tenant, an order), and which of a
/// flag's variants a key gets. A service, as every cloud-type service is: the local provider, <c>config</c>, reads
/// them from configuration (<see cref="ConfiguredFeatureFlags"/>); others, a flag service's, come with the <c>openfeature</c>
/// plugin, chosen by <c>Features:Provider</c>.
/// <code>
/// // appsettings.json: "Features": { "new-checkout": 10, "dark-mode": true, "banner": { "blue": 50, "green": 50 } }
/// provider flags: IFeatureFlags from "Features";       // in a server or host
/// if flags.IsOn("new-checkout", user.id) { … }
/// </code>
/// A flag that isn't set is off. In a simulation (a <c>simulate</c> test), each flag's answer for each key is one of
/// the run's choices, the configured answer or another, the same every time it's read in the run, so both sides of a
/// flag are tried and a failure shrinks to the flags that cause it. In a workflow, reading one is an error (PIP0513),
/// as its answer could change before a replay: <c>await flow.IsOn(flags, "new-checkout", key)</c> records it.
/// </summary>
public interface IFeatureFlags
{
    /// <summary>Whether <paramref name="flag"/> is on for everyone: a flag on for some keys only is off here.</summary>
    bool IsOn(string flag);

    /// <summary>Whether <paramref name="flag"/> is on for <paramref name="key"/>, the same each time it's asked.</summary>
    bool IsOn(string flag, string key);

    /// <summary>
    /// Which of <paramref name="flag"/>'s variants <paramref name="key"/> gets, the same each time it's asked; None if
    /// the flag is off for it. A flag that's only on or off gives <c>"on"</c> when it's on.
    /// </summary>
    string? Variant(string flag, string key);
}

/// <summary>
/// Flags from configuration, the local provider (<c>config</c>), each a value in the <c>Features</c> section:
/// <list type="bullet">
/// <item><c>true</c> or <c>"on"</c>, <c>false</c> or <c>"off"</c>: on or off for everyone;</item>
/// <item>a percentage, <c>10</c> or <c>"10%"</c>: on for that share of keys, chosen by hashing the flag and the key,
/// so a key's answer stays the same, on every node and after a restart, and raising the share only adds keys;</item>
/// <item>an object of variants and their shares, <c>{ "blue": 50, "green": 50 }</c>: each key gets one, or none
/// (off) for the share left over.</item>
/// </list>
/// A value it can't read, or shares adding up to more than 100, is a <see cref="ProviderException"/> as the program
/// starts. When the configuration changes (appsettings.json is saved), the flags are read again, all at once. A change to what
/// can't be read is reported (<see cref="PiperDiagnostics"/>), and the flags stay as they were.
/// </summary>
public sealed class ConfiguredFeatureFlags : IFeatureFlags
{
    private readonly Lock _reading = new();
    private readonly string? _provider;

    // Replaced as a whole, so an answer is from one reading or the next, never some of each.
    private volatile Dictionary<string, (string Variant, double Share)[]> _flags;
    private string? _problem;

    public ConfiguredFeatureFlags(ProviderSettings settings)
    {
        _provider = settings["Provider"];
        _flags = Read(settings);
        settings.OnChange(Changed);
    }

    private void Changed(ProviderSettings settings)
    {
        lock (_reading)
        {
            try
            {
                if (!string.Equals(settings["Provider"], _provider, StringComparison.OrdinalIgnoreCase))
                    throw new ProviderException($"{settings.Section}:Provider was changed, which takes a restart.");
                var flags = Read(settings);
                _problem = null;
                if (flags.Count == _flags.Count && flags.All(f => _flags.TryGetValue(f.Key, out var was) && was.SequenceEqual(f.Value)))
                    return;
                _flags = flags;
            }
            catch (ProviderException e)
            {
                // One change is often said more than once.
                if (_problem != e.Message)
                    PiperDiagnostics.Log($"{settings.Section} was changed, but not to feature flags that can be used, so they're still what they were.", e);
                _problem = e.Message;
                return;
            }
        }
        PiperDiagnostics.Log($"{settings.Section} was changed, and its feature flags read again.", null);
    }

    private static Dictionary<string, (string Variant, double Share)[]> Read(ProviderSettings settings)
    {
        var flags = new Dictionary<string, (string Variant, double Share)[]>(StringComparer.OrdinalIgnoreCase);
        var variants = new Dictionary<string, List<(string, double)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in settings.All)
        {
            if (key.Equals("Provider", StringComparison.OrdinalIgnoreCase) || value is null)
                continue;
            var colon = key.IndexOf(':');
            if (colon < 0)
            {
                flags[key] = [("on", Share(settings.Section, key, value, onOff: true))];
                continue;
            }
            var flag = key[..colon];
            var variant = key[(colon + 1)..];
            if (variant.Contains(':'))
                throw new ProviderException($"{settings.Section}:{key} is nested too deeply: a flag's variants are its object's keys, each a share (\"{flag}\": {{ \"blue\": 50 }}).");
            (variants.TryGetValue(flag, out var list) ? list : variants[flag] = []).Add((variant, Share(settings.Section, key, value, onOff: false)));
        }
        foreach (var (flag, list) in variants)
        {
            if (list.Sum(v => v.Item2) > 100)
                throw new ProviderException($"{settings.Section}:{flag}'s variants add up to {list.Sum(v => v.Item2)}%, more than 100%.");
            flags[flag] = [.. list.OrderBy(v => v.Item1, StringComparer.Ordinal)];
        }
        return flags;
    }

    /// <summary>Flags given in code, for a test or a program that chooses them itself: <c>ConfiguredFeatureFlags([("dark-mode", "on")])</c>.</summary>
    public ConfiguredFeatureFlags(IEnumerable<(string Flag, string Value)> flags)
        : this(new ProviderSettings("Features", flags.Select(f => new KeyValuePair<string, string?>(f.Flag, f.Value))))
    {
    }

    private static double Share(string section, string key, string value, bool onOff)
    {
        var text = value.Trim();
        if (onOff && (text.Equals("true", StringComparison.OrdinalIgnoreCase) || text.Equals("on", StringComparison.OrdinalIgnoreCase)))
            return 100;
        if (onOff && (text.Equals("false", StringComparison.OrdinalIgnoreCase) || text.Equals("off", StringComparison.OrdinalIgnoreCase)))
            return 0;
        if (double.TryParse(text.TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var share) && share is >= 0 and <= 100)
            return share;
        throw new ProviderException(onOff
            ? $"{section}:{key} is '{value}', which isn't on, off, or a share of keys from 0 to 100."
            : $"{section}:{key} is '{value}', which isn't a share of keys from 0 to 100.");
    }

    public bool IsOn(string flag) =>
        FeatureFlagRuns.Answer(flag, null, Configured(flag, null) is not null, PiperRuntime.Current);

    public bool IsOn(string flag, string key) =>
        FeatureFlagRuns.Answer(flag, key, Configured(flag, key) is not null, PiperRuntime.Current);

    public string? Variant(string flag, string key) =>
        FeatureFlagRuns.Answer(flag, key, Configured(flag, key), Names(flag), PiperRuntime.Current);

    /// <summary>The variant <paramref name="key"/> gets as configured (for everyone, with no key), or null if off.</summary>
    private string? Configured(string flag, string? key)
    {
        if (!_flags.TryGetValue(flag, out var variants))
            return null;
        if (key is null)
            return variants is [(var only, >= 100)] ? only : null;
        var place = Bucket(flag, key);
        var upTo = 0.0;
        foreach (var (variant, share) in variants)
        {
            upTo += share;
            if (place < upTo)
                return variant;
        }
        return null;
    }

    private string[] Names(string flag) => _flags.TryGetValue(flag, out var variants) ? [.. variants.Select(v => v.Variant)] : ["on"];

    /// <summary>Where <paramref name="key"/> falls for <paramref name="flag"/>, from 0 up to 100: FNV-1a of both, the same on every machine.</summary>
    internal static double Bucket(string flag, string key)
    {
        var hash = 14695981039346656037UL;
        foreach (var b in Encoding.UTF8.GetBytes($"{flag}\n{key}"))
        {
            hash ^= b;
            hash *= 1099511628211UL;
        }
        return hash % 10000 / 100.0;
    }
}

/// <summary>
/// A flag's answers in a simulation: for each flag and key, one of the run's choices, made the first time it's asked
/// and kept for the rest of the run. Choice 0 is the configured answer, so shrinking a failing run puts back every flag
/// that doesn't matter to it. Outside a simulation, the configured answer. Other providers call these too.
/// </summary>
public static class FeatureFlagRuns
{
    private static readonly ConditionalWeakTable<PiperRuntime, Dictionary<(string, string?), object?>> Runs = new();

    /// <summary>Whether a flag is on, in a simulation one of the run's choices.</summary>
    public static bool Answer(string flag, string? key, bool configured, PiperRuntime runtime)
    {
        if (!runtime.IsSimulated)
            return configured;
        return (bool)Choose(flag, key, configured, [configured, !configured], runtime)!;
    }

    /// <summary>Which variant a key gets, in a simulation one of the run's choices among <paramref name="variants"/> and off.</summary>
    public static string? Answer(string flag, string key, string? configured, IReadOnlyList<string> variants, PiperRuntime runtime)
    {
        if (!runtime.IsSimulated)
            return configured;
        // The configured answer first, so it's choice 0; then the others, and off.
        List<string?> options = [configured, .. variants.Where(v => v != configured), .. configured is null ? Array.Empty<string?>() : [null]];
        return (string?)Choose(flag, key, configured, [.. options], runtime);
    }

    private static object? Choose(string flag, string? key, object? configured, object?[] options, PiperRuntime runtime)
    {
        var answers = Runs.GetOrCreateValue(runtime);
        lock (answers)
        {
            if (answers.TryGetValue((flag, key), out var kept))
                return kept;
            static string Text(object? value) => value switch { null => "off", true => "on", false => "off", _ => value.ToString()! };
            var who = key is null ? "" : $" for {key}";
            var simulation = runtime as PiperSimulation;
            var answer = simulation is null ? options[runtime.Random.Next(options.Length)]
                : simulation.Choosing(() => options[runtime.Random.Next(options.Length)],
                    chosen => $"flag {flag}{who}: {Text(chosen)}, not {Text(configured)} as configured", $"flag {flag}{who}",
                    $"flag {flag}{who}");
            answers[(flag, key)] = answer;
            simulation?.Log($"flag {flag}{who}: {Text(answer)}{(Equals(answer, configured) ? "" : $" (configured {Text(configured)})")}");
            return answer;
        }
    }
}
