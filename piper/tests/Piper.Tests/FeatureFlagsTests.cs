using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Piper.Plugins;
using Piper.Text;

namespace Piper.Tests;

/// <summary>
/// Feature flags (Piper.Runtime's <c>IFeatureFlags</c>): read from configuration by the local provider, a key's answer
/// the same every time, in a simulation each flag one of the run's choices, and in a workflow recorded.
/// </summary>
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
