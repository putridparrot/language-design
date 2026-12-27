using Piper.Plugins;

namespace Piper.Plugins.OpenFeature;

/// <summary>
/// Feature flags from a flag service, through OpenFeature's .NET SDK (open source), whose providers there are for most of them. It
/// adds no syntax: a program names the provider it brings, <c>OpenFeatureFlags.Register("flagd", settings => FlagdProvider(…))</c>, and
/// configuration chooses it (<c>Features:Provider=flagd</c>). Code asks Piper's <c>IFeatureFlags</c> either way.
/// </summary>
public sealed class OpenFeaturePlugin : IPiperPlugin
{
    public string Name => "openfeature";

    public IReadOnlyDictionary<string, string> Packages { get; } = new Dictionary<string, string> { ["OpenFeature"] = "2.14.2" };

    /// <summary>Piper.OpenFeature: <c>IFeatureFlags</c> over an OpenFeature provider.</summary>
    public IReadOnlyList<string> References => ["Piper.OpenFeature.dll"];

    public IReadOnlyList<string> Providers => ["Piper.OpenFeature.OpenFeatureFlags.RegisterProviders"];

    public IReadOnlyList<PluginKeyword> Keywords => [];
}
