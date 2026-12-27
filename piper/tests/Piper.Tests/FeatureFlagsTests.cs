using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Piper.Plugins;
using Piper.Text;

namespace Piper.Tests;

/// <summary>
/// Feature flags (Piper.Runtime's <c>IFeatureFlags</c>): read from configuration by the local provider, a key's answer
/// the same every time, in a simulation each flag one of the run's choices, and in a workflow recorded.
/// </summary>
// Not beside other tests: some of these replace the process's PiperDiagnostics.Log, which any host built meanwhile takes back.
[Collection(nameof(SnapshotDiagnosticsTests))]
public class FeatureFlagsTests
{
    private static readonly Lazy<(ImmutableArray<IPiperPlugin> Plugins, ProgramReferences References)> Hosting = new(() =>
    {
        var (plugins, errors) = PluginLoader.Load(PluginsDirectory(), ["Piper.Plugins.Hosting/bin/plugin/Piper.Plugins.Hosting.dll"]);
        Assert.Empty(errors);
        var (references, referenceErrors) = ProgramReferences.Resolve(
            Path.Combine(Path.GetTempPath(), "piper-flags-tests"), plugins.SelectMany(p => p.Packages).ToDictionary(p => p.Key, p => p.Value),
            [], [.. plugins.SelectMany(PluginLoader.References)]);
        Assert.Empty(referenceErrors);
        return (plugins, references);
    });

    private static string PluginsDirectory([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "plugins"));

    private static string Run(string source)
    {
        var result = Compilation.Compile(source);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        return run.Output.ReplaceLineEndings("\n");
    }

    [Fact]
    public void Flags_are_on_for_everyone_or_a_share_of_keys_the_same_each_time()
    {
        var output = Run("""
            using System.Linq;
            using Piper.Runtime;

            fn Main() {
                let flags = ConfiguredFeatureFlags([("dark-mode", "on"), ("old-menu", "false"), ("new-checkout", "30"),
                    ("wider", "60%"), ("banner:blue", "50"), ("banner:green", "25")]);
                let users = Enumerable.Range(0, 1000).Select(i => $"user-{i}").ToList();

                PrintLine($"{flags.IsOn("dark-mode")} {flags.IsOn("dark-mode", "ada")} {flags.IsOn("old-menu", "ada")} {flags.IsOn("missing", "ada")}");
                PrintLine($"{flags.IsOn("new-checkout")} {flags.Variant("dark-mode", "ada")} {flags.Variant("old-menu", "ada")}");

                let on = users.Where(u => flags.IsOn("new-checkout", u)).ToList();
                PrintLine(on.Count > 250 && on.Count < 350);
                PrintLine(users.All(u => flags.IsOn("new-checkout", u) == flags.IsOn("new-checkout", u)));
                // Raising a share only adds keys: everyone at 30% is still on at 60% (hashed with the flag's name, so
                // compared through a flag of each share with one name).
                let more = ConfiguredFeatureFlags([("new-checkout", "60")]);
                PrintLine(on.All(u => more.IsOn("new-checkout", u)));

                let blue = users.Count(u => flags.Variant("banner", u) == Some("blue"));
                let green = users.Count(u => flags.Variant("banner", u) == Some("green"));
                let none = users.Count(u => flags.Variant("banner", u) == None);
                PrintLine($"{blue > 430 && blue < 570} {green > 180 && green < 320} {none > 180 && none < 320}");
            }
            """);
        Assert.Equal("True True False False\nFalse Some(on) None\nTrue\nTrue\nTrue\nTrue True True\n", output);
    }

    [Fact]
    public void A_host_reads_its_flags_from_configuration()
    {
        var result = Compilation.Compile([new SourceText("""
            using Microsoft.Extensions.Configuration;
            using Microsoft.Extensions.DependencyInjection;
            using Piper.Runtime;

            fn Settings(configuration: IConfigurationBuilder, json: string) => IConfigurationBuilder =
                configuration.AddJsonStream(System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(json)));

            host Node(json: string) {
                logging off;
                sources (configuration: IConfigurationBuilder) => Settings(configuration, json);
                provider flags: IFeatureFlags from "Features";
            }

            fn Flags(json: string) => IFeatureFlags = Node(json).Services.GetRequiredService<IFeatureFlags>();

            fn Main() {
                let flags = Flags("{ \"Features\": { \"dark-mode\": true, \"everyone\": 100, \"banner\": { \"blue\": 100 } } }");
                PrintLine($"{flags.IsOn("dark-mode")} {flags.IsOn("everyone", "ada")} {flags.Variant("banner", "ada")} {flags.IsOn("other", "ada")}");
                PrintLine(Flags("{}").IsOn("dark-mode"));
                for json in ["{ \"Features\": { \"dark-mode\": \"maybe\" } }", "{ \"Features\": { \"banner\": { \"blue\": 70, \"green\": 40 } } }"] {
                    try {
                        Flags(json);
                    } catch (e: ProviderException) {
                        PrintLine(e.Message);
                    }
                }
            }
            """, "main.piper")],
            new CompilationOptions { Plugins = Hosting.Value.Plugins, References = Hosting.Value.References });
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal(
            "True True Some(blue) False\nFalse\n" +
            "Features:dark-mode is 'maybe', which isn't on, off, or a share of keys from 0 to 100.\n" +
            "Features:banner's variants add up to 110%, more than 100%.\n",
            run.Output.ReplaceLineEndings("\n"));
    }

    /// <summary>A flag changes as appsettings.json does, all of a change at once; one it can't use is said, once, and changes nothing.</summary>
    [Fact]
    public void Flags_change_with_the_configuration()
    {
        var result = Compilation.Compile([new SourceText("""
            using System;
            using System.Collections.Generic;
            using System.IO;
            using System.Threading.Tasks;
            using Microsoft.Extensions.Configuration;
            using Microsoft.Extensions.DependencyInjection;
            using Piper.Runtime;

            host Node(path: string) {
                logging off;
                sources (configuration: IConfigurationBuilder) => configuration.AddJsonFile(path, optional: false, reloadOnChange: true);
                provider flags: IFeatureFlags from "Features";
            }

            async fn Until(what: string, isSo: () => bool) => Task {
                for _ in 0..<200 {
                    if isSo() { return; }
                    await Task.Delay(50);
                }
                PrintLine($"never {what}");
            }

            async fn Main() {
                let path = Path.Combine(Path.GetTempPath(), $"piper-flags-{Guid.NewGuid()}.json");
                fn Save(flags: string) { File.WriteAllText(path, "{ \"Features\": " + flags + " }"); }
                Save("{ \"new-menu\": false, \"old-menu\": true, \"banner\": { \"blue\": 100 } }");
                let node = Node(path);
                let said = System.Collections.Concurrent.ConcurrentQueue<string>();
                PiperDiagnostics.Log = (message: string, exception: Exception) => { if exception is e: ProviderException { said.Enqueue($"{message} {e.Message}"); } else { said.Enqueue(message); } };
                let flags = node.Services.GetRequiredService<IFeatureFlags>();
                fn Show() { PrintLine($"{flags.IsOn("new-menu")} {flags.IsOn("old-menu")} {flags.Variant("banner", "ada")}"); }
                Show();
                Save("{ \"new-menu\": true, \"banner\": { \"green\": 100 } }");
                await Until("on", () => flags.IsOn("new-menu"));
                Show();
                Save("{ \"new-menu\": \"maybe\", \"old-menu\": true }");
                await Until("refused", () => said.Count > 1);
                Show();
                Save("{ \"Provider\": \"other\", \"Connection\": \"http://flags\" }");
                await Until("another provider", () => said.Count > 2);
                Show();
                Save("{ \"old-menu\": true }");
                await Until("off", () => !flags.IsOn("new-menu"));
                await Until("said", () => said.Count > 3);
                Show();
                for line in said { PrintLine(line); }
                node.Dispose();
                File.Delete(path);
            }
            """, "main.piper")],
            new CompilationOptions { Plugins = Hosting.Value.Plugins, References = Hosting.Value.References });
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("""
            False True Some(blue)
            True False Some(green)
            True False Some(green)
            True False Some(green)
            False True None
            Features was changed, and its feature flags read again.
            Features was changed, but not to feature flags that can be used, so they're still what they were. Features:new-menu is 'maybe', which isn't on, off, or a share of keys from 0 to 100.
            Features was changed, but not to feature flags that can be used, so they're still what they were. Features:Provider was changed, which takes a restart.
            Features was changed, and its feature flags read again.

            """.ReplaceLineEndings("\n"), run.Output.ReplaceLineEndings("\n"));
    }

    private static readonly Lazy<(ImmutableArray<IPiperPlugin> Plugins, ProgramReferences References)> OpenFeature = new(() =>
    {
        var (plugins, errors) = PluginLoader.Load(PluginsDirectory(),
            ["Piper.Plugins.Hosting/bin/plugin/Piper.Plugins.Hosting.dll", "Piper.Plugins.OpenFeature/bin/plugin/Piper.Plugins.OpenFeature.dll"]);
        Assert.Empty(errors);
        var (references, referenceErrors) = ProgramReferences.Resolve(
            Path.Combine(Path.GetTempPath(), "piper-openfeature-tests"), plugins.SelectMany(p => p.Packages).ToDictionary(p => p.Key, p => p.Value),
            [], [.. plugins.SelectMany(PluginLoader.References)]);
        Assert.Empty(referenceErrors);
        return (plugins, references);
    });

    /// <summary>
    /// The openfeature plugin: a provider the program names is chosen by configuration, and code asks the same IFeatureFlags. OpenFeature's
    /// own in-memory provider stands in for a service's; it can be changed as it runs, and one that never starts leaves flags off.
    /// </summary>
    [Fact]
    public void Flags_come_from_an_OpenFeature_provider()
    {
        var result = Compilation.Compile([new SourceText("""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            using Microsoft.Extensions.Configuration;
            using Microsoft.Extensions.DependencyInjection;
            using OpenFeature;
            using OpenFeature.Model;
            using OpenFeature.Providers.Memory;
            using Piper.OpenFeature;
            using Piper.Runtime;

            fn Settings(configuration: IConfigurationBuilder, provider: string) => IConfigurationBuilder =
                configuration.AddJsonStream(System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes("{ \"Features\": { \"Name\": \"shop\", \"Provider\": \"" + provider + "\" } }")));

            host Node(provider: string) {
                logging off;
                sources (configuration: IConfigurationBuilder) => Settings(configuration, provider);
                provider flags: IFeatureFlags from "Features";
            }

            fn Bool(on: bool) => Flag = Flag<bool>(["yes": true, "no": false], if on { "yes" } else { "no" });

            // One variant for each user, by the key asked about.
            fn Banner() => Flag = Flag<string>(["b": "blue", "g": "green", "none": "off"], "none",
                (context: EvaluationContext) => match context.TargetingKey { Some("ada") => "b", Some("bob") => "g", _ => "none" });

            fn Flags(newMenu: bool) => Dictionary<string, Flag> = ["new-menu": Bool(newMenu), "old-menu": Bool(false), "banner": Banner()];

            class Down(): InMemoryProvider() {
                override fn InitializeAsync(context: EvaluationContext, cancellationToken: CancellationToken) => Task = Task.FromException(InvalidOperationException("no service"));
            }

            class Stopping(): InMemoryProvider(Flags(true)) {
                override fn ShutdownAsync(cancellationToken: CancellationToken) => Task { PrintLine("stopped"); return Task.CompletedTask; }
            }

            async fn Main() {
                let memory = InMemoryProvider(Flags(false));
                OpenFeatureFlags.Register("shop-flags", settings => {
                    PrintLine($"made for {settings.Required("Name")}");
                    memory
                });
                OpenFeatureFlags.Register("down", _ => Down());

                let flags = Node("shop-flags").Services.GetRequiredService<IFeatureFlags>();
                fn Show() { PrintLine($"{flags.IsOn("new-menu")} {flags.IsOn("new-menu", "ada")} {flags.Variant("new-menu", "ada")} {flags.IsOn("old-menu")} {flags.IsOn("missing", "ada")}"); }
                Show();
                await memory.UpdateFlagsAsync(Flags(true));
                Show();
                PrintLine($"{flags.Variant("banner", "ada")} {flags.Variant("banner", "bob")} {flags.Variant("banner", "cat")} {flags.IsOn("banner", "ada")} {flags.IsOn("banner", "cat")} {flags.IsOn("banner")}");

                // Each its own provider. Building the first set where reports go.
                PiperDiagnostics.Log = (message: string, exception: Exception) => { if exception is e: ProviderException { PrintLine($"{message} {e.Message}"); } else { PrintLine(message); } };
                let down = Node("down").Services.GetRequiredService<IFeatureFlags>();
                PrintLine($"{down.IsOn("new-menu")} {flags.IsOn("new-menu")}");

                // The one the program gave OpenFeature itself.
                let own = Node("openfeature").Services.GetRequiredService<IFeatureFlags>();
                await Api.Instance.SetProviderAsync(InMemoryProvider(Flags(true)));
                PrintLine(own.IsOn("new-menu"));

                let stopping = OpenFeatureFlags(Stopping());
                PrintLine(stopping.IsOn("new-menu"));
                stopping.Dispose();
                PrintLine(stopping.IsOn("new-menu"));

                let runs = Enumerable.Range(1, 20).Select(seed => PiperSimulation.Run(seed, (s: PiperSimulation) => Task.FromResult(flags.IsOn("new-menu", "ada")))).ToList();
                PrintLine($"{runs.Any(r => r)} {runs.Any(r => !r)}");
                try {
                    Node("shop-flag");
                } catch (e: ProviderException) {
                    PrintLine(e.Message);
                }
            }
            """, "main.piper")],
            new CompilationOptions { Plugins = OpenFeature.Value.Plugins, References = OpenFeature.Value.References });
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors) + "\n" + run.Output);
        Assert.Equal("""
            made for shop
            False False None False False
            True True Some(on) False False
            Some(blue) Some(green) None True False False
            The feature flag provider InMemory isn't ready, so flags are off until it is. It's Error.
            False True
            True
            True
            stopped
            False
            True True
            Features:Provider is 'shop-flag', which isn't a provider of IFeatureFlags: it can be config, down, openfeature, shop-flags. A provider comes with the plugin that brings it, in piper.json.

            """.ReplaceLineEndings("\n"), run.Output.ReplaceLineEndings("\n"));
    }

    /// <summary>
    /// In a simulation each flag's answer for each key is one of the run's choices, kept for the run: so runs try both
    /// sides, a seed repeats its answers, and the timeline says which a run took.
    /// </summary>
    [Fact]
    public void In_a_simulation_each_flags_answer_is_one_of_the_runs_choices()
    {
        var result = Compilation.Compile("""
            using System.Linq;
            using System.Threading.Tasks;
            using Piper.Runtime;

            fn Answers(flags: IFeatureFlags) => string =
                $"{flags.IsOn("new-checkout", "ada")} {flags.IsOn("new-checkout", "ada")} {flags.Variant("banner", "ada")}";

            test "flags are the run's choices" {
                let flags = ConfiguredFeatureFlags([("new-checkout", "off"), ("banner:blue", "100")]);
                let runs = Enumerable.Range(1, 20).Select(seed => PiperSimulation.Run(seed, (s: PiperSimulation) => Task.FromResult(Answers(flags)))).ToList();
                Assert(runs.All(r => r.StartsWith("True True") || r.StartsWith("False False")), string.Join("; ", runs));
                Assert(runs.Any(r => r.StartsWith("True")) && runs.Any(r => r.StartsWith("False")));
                Assert(runs.Any(r => r.EndsWith("Some(blue)")) && runs.Any(r => r.EndsWith("None")));
                AssertEqual(runs[3], PiperSimulation.Run(4, (s: PiperSimulation) => Task.FromResult(Answers(flags))));
                AssertEqual("False False Some(blue)", Answers(flags));

                let timeline = PiperSimulation.Run(1, (s: PiperSimulation) => {
                    Answers(flags);
                    Task.FromResult(string.Join("\n", s.Timeline))
                });
                Assert(timeline.Contains("flag new-checkout for ada: "), timeline);
            }
            """, "flags.piper", new CompilationOptions(IncludeTests: true));
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.RunTests(result.Files, references: result.References);
        Assert.Empty(run.Errors);
        Assert.All(run.Results, r => Assert.True(r.Failure is null, $"{r.Name}: {r.Failure}"));
        Assert.Single(run.Results);
    }
}
