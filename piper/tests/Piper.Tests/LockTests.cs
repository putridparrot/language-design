using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Piper.Plugins;
using Piper.Runtime;
using Piper.Text;

namespace Piper.Tests;

/// <summary>
/// Distributed locks (Piper.Runtime's <c>IDistributedLocks</c>): one holder of a name at a time, renewed while held, let
/// go when disposed or when the holder stops renewing, each taking with a larger token; locally in memory, and in a
/// database the processes share (the data plugin's).
/// </summary>
public class LockTests
{
    /// <summary>Locks whose renewals fail (the store unreachable) or are refused (the lease taken by another).</summary>
    private sealed class Faulty(IDistributedLocks inner) : IDistributedLocks
    {
        public bool Unreachable { get; set; }
        public bool Refused { get; set; }

        public Task<long?> AcquireAsync(string name, string holder, TimeSpan lease) => inner.AcquireAsync(name, holder, lease);

        public Task<bool> RenewAsync(string name, string holder, long token, TimeSpan lease) =>
            Unreachable ? throw new IOException("unreachable") : Refused ? Task.FromResult(false) : inner.RenewAsync(name, holder, token, lease);

        public Task ReleaseAsync(string name, string holder, long token) => inner.ReleaseAsync(name, holder, token);
    }

    private static T Simulated<T>(Func<PiperSimulation, Task<T>> body) => PiperSimulation.Run(1, body);

    [Fact]
    public void A_lock_has_one_holder_is_renewed_while_held_and_is_let_go_when_disposed()
    {
        var lines = Simulated(async simulation =>
        {
            IDistributedLocks locks = new MemoryDistributedLocks();
            var lines = new List<string>();
            var first = await locks.TryLock("report", TimeSpan.FromSeconds(30));
            lines.Add($"{first?.Token} {(await locks.TryLock("report", TimeSpan.FromSeconds(30))) is null}");
            // Renewed every ten seconds, so still held after two minutes.
            await PiperRuntime.Current.Delay(TimeSpan.FromMinutes(2));
            lines.Add($"{first!.IsHeld} {(await locks.TryLock("report", TimeSpan.FromSeconds(30))) is null}");
            await first.DisposeAsync();
            await using var second = await locks.TryLock("report", TimeSpan.FromSeconds(30));
            lines.Add($"{first.IsHeld} {second?.Token} {(await locks.TryLock("other", TimeSpan.FromSeconds(30)))?.Token}");
            return lines;
        });
        Assert.Equal(["1 True", "True True", "False 2 1"], lines);
    }

    [Fact]
    public void A_holder_that_stops_renewing_lets_go_when_its_lease_runs_out()
    {
        var lines = Simulated(async simulation =>
        {
            IDistributedLocks locks = new MemoryDistributedLocks();
            var lines = new List<string>();
            // A holder that crashed: it took the lock, and never renews it.
            lines.Add($"{await locks.AcquireAsync("report", "crashed", TimeSpan.FromSeconds(10))}");
            lines.Add($"{(await locks.TryLock("report", TimeSpan.FromSeconds(10))) is null}");
            var started = PiperRuntime.Current.UtcNow;
            await using var held = await locks.Lock("report", TimeSpan.FromSeconds(10));
            lines.Add($"{held.Token} after {(PiperRuntime.Current.UtcNow - started).TotalSeconds} s");
            try
            {
                await locks.Lock("report", TimeSpan.FromSeconds(10), within: TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException e)
            {
                lines.Add(e.Message);
            }
            return lines;
        });
        Assert.Equal(["1", "True", "2 after 10 s", "The lock 'report' was held by another for more than 5 s."], lines);
    }

    [Fact]
    public void A_lock_whose_renewal_is_refused_or_cant_be_made_for_a_lease_is_lost()
    {
        var lines = Simulated(async simulation =>
        {
            var locks = new Faulty(new MemoryDistributedLocks());
            var lines = new List<string>();
            var held = (await ((IDistributedLocks)locks).TryLock("report", TimeSpan.FromSeconds(30)))!;
            // Unreachable: still held until a whole lease has passed without a renewal.
            locks.Unreachable = true;
            await PiperRuntime.Current.Delay(TimeSpan.FromSeconds(25));
            lines.Add($"{held.IsHeld}");
            await PiperRuntime.Current.Delay(TimeSpan.FromSeconds(10));
            lines.Add($"{held.IsHeld} {held.Lost.IsCancellationRequested}");

            // Refused: lost at the next renewal.
            locks.Unreachable = false;
            var other = (await ((IDistributedLocks)locks).TryLock("other", TimeSpan.FromSeconds(30)))!;
            locks.Refused = true;
            await PiperRuntime.Current.Delay(TimeSpan.FromSeconds(11));
            lines.Add($"{other.IsHeld} {other.Token}");
            lines.Add(string.Join(", ", simulation.Timeline.Where(line => line.Contains("lock ")).Select(line => line[line.IndexOf("lock ", StringComparison.Ordinal)..])));
            return lines;
        });
        Assert.Equal(["True", "False True", "False 1", "lock report lost (token 1), lock other lost (token 1)"], lines);
    }

    /// <summary>A lock as a Piper program uses it: `TryLock` as an Option, held with `await using`, `Lock` waiting `within` a time.</summary>
    [Fact]
    public void A_program_takes_a_lock_or_leaves_the_work_to_its_holder()
    {
        var result = Compilation.Compile("""
            using System;
            using System.Threading.Tasks;
            using Piper.Runtime;

            async fn RunNightly(locks: IDistributedLocks, who: string) => Task<string> {
                if await locks.TryLock("nightly-report", 30s) is Some(held) {
                    await using let _ = held;
                    return $"{who} ran it with token {held.Token}";
                }
                $"{who} left it to another"
            }

            async fn Main() {
                let locks: IDistributedLocks = MemoryDistributedLocks();
                PrintLine(await RunNightly(locks, "a"));
                await using let migrating = await locks.Lock("migrate", 30s);
                PrintLine(await RunNightly(locks, "b"));
                try {
                    await locks.Lock("migrate", 30s, within: 1s);
                } catch (e: TimeoutException) {
                    PrintLine(e.Message);
                }
                {
                    await using let held = await locks.Lock("nightly-report", 30s);
                    PrintLine(await RunNightly(locks, "c"));
                }
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal(
            "a ran it with token 1\nb ran it with token 2\nThe lock 'migrate' was held by another for more than 1 s.\nc left it to another\n",
            run.Output.ReplaceLineEndings("\n"));
    }

    private static readonly Lazy<(ImmutableArray<IPiperPlugin> Plugins, ProgramReferences References)> Plugins = new(() =>
    {
        var (plugins, errors) = PluginLoader.Load(PluginsDirectory(),
            ["Piper.Plugins.Data/bin/plugin/Piper.Plugins.Data.dll", "Piper.Plugins.Hosting/bin/plugin/Piper.Plugins.Hosting.dll"]);
        Assert.Empty(errors);
        var packages = plugins.SelectMany(p => p.Packages).ToDictionary(p => p.Key, p => p.Value);
        packages["Microsoft.EntityFrameworkCore.Sqlite"] = "10.0.14";
        var (references, referenceErrors) = ProgramReferences.Resolve(
            Path.Combine(Path.GetTempPath(), "piper-lock-tests"), packages, [], [.. plugins.SelectMany(PluginLoader.References)]);
        Assert.Empty(referenceErrors);
        return (plugins, references);
    });

    private static string PluginsDirectory([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "plugins"));

    /// <summary>
    /// Two processes sharing a SQLite file, each with its own <c>DatabaseLocks</c> (a host's `provider` clause, chosen by
    /// `Locks:Provider`): one holds the lock while the other waits, then takes it with a larger token.
    /// </summary>
    [Fact]
    public void Processes_sharing_a_database_take_turns_with_a_lock()
    {
        var path = Path.Combine(Path.GetTempPath(), $"piper-locks-{Guid.NewGuid():N}.db");
        try
        {
            var result = Compilation.Compile([new SourceText($$"""
                using System;
                using System.Threading.Tasks;
                using Microsoft.Extensions.Configuration;
                using Microsoft.Extensions.DependencyInjection;
                using Piper.Runtime;

                fn Settings(configuration: IConfigurationBuilder, json: string) => IConfigurationBuilder =
                    configuration.AddJsonStream(System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(json)));

                host Node(json: string) {
                    logging off;
                    sources (configuration: IConfigurationBuilder) => Settings(configuration, json);
                    provider locks: IDistributedLocks from "Locks";
                }

                fn Locks(json: string) => IDistributedLocks = Node(json).Services.GetRequiredService<IDistributedLocks>();

                async fn Main() {
                    let file = "{ \"Locks\": { \"Provider\": \"sqlite\", \"Connection\": \"Data Source={{path.Replace("\\", "/")}};Pooling=False\" } }";
                    let (a, b) = (Locks(file), Locks(file));
                    {
                        await using let held = await a.Lock("nightly-report", TimeSpan.FromSeconds(30));
                        PrintLine($"a holds it: {held.Token}");
                        PrintLine($"b can't: {await b.TryLock("nightly-report", TimeSpan.FromSeconds(30)) is None}");
                        let waiting = b.Lock("nightly-report", TimeSpan.FromSeconds(30));
                        await Task.Delay(300);
                        PrintLine($"b waits: {!waiting.IsCompleted}");
                        held.Dispose();
                        await using let next = await waiting;
                        PrintLine($"b holds it: {next.Token}");
                    }
                    PrintLine(Locks("{}") is _: MemoryDistributedLocks);
                }
                """, "main.piper")],
                new CompilationOptions { Plugins = Plugins.Value.Plugins, References = Plugins.Value.References });
            Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
            var run = Runner.Run(result.Files, references: result.References);
            Assert.True(run.Success, string.Join("\n", run.Errors));
            Assert.Equal("a holds it: 1\nb can't: True\nb waits: True\nb holds it: 2\nTrue\n", run.Output.ReplaceLineEndings("\n"));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
