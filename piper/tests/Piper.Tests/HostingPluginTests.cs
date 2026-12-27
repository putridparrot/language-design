using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Piper.Plugins;
using Piper.Text;

namespace Piper.Tests;

/// <summary>
/// The hosting plugin (plugins/Piper.Plugins.Hosting): `host` declarations, a program without a web server over .NET's
/// generic host. The plugins are loaded from their build output; the host comes from ASP.NET Core's shared framework,
/// so these tests run offline without restoring the plugin's package.
/// </summary>
public class HostingPluginTests
{
    private static readonly Lazy<(ImmutableArray<IPiperPlugin> Plugins, ProgramReferences References)> Hosting = new(() =>
    {
        var (plugins, errors) = PluginLoader.Load(PluginsDirectory(),
            ["Piper.Plugins.Config/bin/plugin/Piper.Plugins.Config.dll", "Piper.Plugins.Hosting/bin/plugin/Piper.Plugins.Hosting.dll"]);
        Assert.Empty(errors);
        var (references, referenceErrors) = ProgramReferences.Resolve(
            Path.GetTempPath(), ImmutableDictionary<string, string>.Empty, ["Microsoft.AspNetCore.App"], [.. plugins.SelectMany(PluginLoader.References)]);
        Assert.Empty(referenceErrors);
        return (plugins, references);
    });

    private static string PluginsDirectory([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "plugins"));

    private static CompilationResult Compile(string text) =>
        Compilation.Compile([new SourceText(text, "main.piper")],
            new CompilationOptions { Plugins = Hosting.Value.Plugins, References = Hosting.Value.References });

    /// <summary>
    /// A host reads its config, registers its services, runs a worker for its life (its token cancelled as it stops,
    /// and waited for) and one each period, and runs its stopping hook before its workers stop.
    /// </summary>
    [Fact]
    public void A_host_runs_its_workers_and_stops_them()
    {
        var result = Compilation.Compile([new SourceText(""""
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Microsoft.Extensions.DependencyInjection;
            using Microsoft.Extensions.Hosting;

            config Settings from "PiperHostTest" {
                name: string = "grid";
            }

            // Singletons the workers share, so their state is only touched inside a lock.
            class Log {
                let gate = Lock();
                let lines: List<string> = [];
                fn Add(line: string) { lock gate { lines.Add(line); } }
                fn Lines() => List<string> { lock gate { return List<string>(lines); } }
            }
            class Ticks {
                let gate = Lock();
                mut count = 0;
                fn Tick() { lock gate { count += 1; } }
                prop Count => int { get { lock gate { return count; } } }
            }

            host Worker(log: Log) {
                config settings: Settings;
                logging off;
                singleton Log = log;
                singleton Ticks;
                worker async (log: Log, settings: Settings, stopping: CancellationToken) => {
                    log.Add($"{settings.name} working");
                    try {
                        await Task.Delay(Timeout.Infinite, stopping);
                    } catch (_: OperationCanceledException) {
                        log.Add("finished");
                    }
                };
                worker every 10 milliseconds (ticks: Ticks) => {
                    ticks.Tick();
                };
                stopping (log: Log) => log.Add("stopping");
                shutdown 5 seconds;
            }

            fn Main() {}

            async test "a host runs its workers, and stops them" {
                let log = Log();
                using let host = Worker(log);
                await host.StartAsync();
                let ticks = host.Services.GetRequiredService<Ticks>();
                // The worker too: .NET starts each on the thread pool, so a busy machine can start this one last.
                for attempt in 1..3000 {
                    if ticks.Count >= 3 && log.Lines().Count >= 1 { break; }
                    await Task.Delay(10);
                }
                Assert(ticks.Count >= 3, $"ticked {ticks.Count} times");
                await host.StopAsync();
                AssertEqual(["grid working", "stopping", "finished"], log.Lines());
            }
            """", "main.piper")],
            new CompilationOptions(LineDirectives: true, IncludeTests: true) { Plugins = Hosting.Value.Plugins, References = Hosting.Value.References });
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Empty(result.Diagnostics);
        var run = Runner.RunTests(result.Files, references: result.References);
        Assert.Empty(run.Errors);
        Assert.True(run.Results.All(r => r.Passed), string.Join("\n", run.Results.Select(r => $"{r.Name}: {r.Failure}")));
        Assert.Single(run.Results);
    }

    /// <summary>
    /// A config is read again when appsettings.json is saved: by a monitor, and by each new scope's snapshot, but not the
    /// record itself. A change that isn't one tells nobody, and a mistake is logged and leaves the settings as they were.
    /// </summary>
    [Fact]
    public void A_config_is_read_again_when_its_file_changes()
    {
        var result = Compilation.Compile([new SourceText(""""
            using System;
            using System.Collections.Generic;
            using System.Diagnostics;
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using Microsoft.Extensions.Configuration;
            using Microsoft.Extensions.DependencyInjection;
            using Microsoft.Extensions.Hosting;
            using Microsoft.Extensions.Logging;
            using Microsoft.Extensions.Options;

            config Tls { on: bool = false; }
            config Settings {
                name: string;
                limit: int = 5 requires limit > 0;
                secret key: string?;
                tags: List<string>;
                tls: Tls;
            }

            class Lines {
                let gate = Lock();
                let lines: List<string> = [];
                fn Add(line: string) { lock gate { lines.Add(line); } }
                fn All() => string { lock gate { return string.Join("|", lines); } }
            }
            class Listener(lines: Lines): TraceListener() {
                override fn Write(message: string) { lines.Add(message); }
                override fn WriteLine(message: string) { lines.Add(message); }
            }
            class Uses(settings: IOptionsMonitor<Settings>) { fn Limit() => int = settings.CurrentValue.limit; }

            host App(file: string, log: Lines) {
                sources (configuration: IConfigurationBuilder) => configuration.AddJsonFile(file, optional: false, reloadOnChange: true);
                config Settings;
                logging off;
                configure { builder.Logging.AddTraceSource(SourceSwitch("all", "Error"), Listener(log)); }
                singleton Uses;
            }

            async fn Until(what: string, done: Func<bool>) => Task {
                for attempt in 1..1000 {
                    if done() { return; }
                    await Task.Delay(10);
                }
                Assert(false, $"never {what}");
            }

            fn Main() {}

            async test "a config is read again" {
                let file = Path.Combine(Path.GetTempPath(), $"piper-{Guid.NewGuid()}.json");
                fn Save(settings: string) { File.WriteAllText(file, "{ \"Settings\": " + settings + " }"); }
                Save("""{ "name": "a", "key": "k", "tags": ["x", "y"], "tls": { "on": true } }""");
                let log = Lines();
                let heard = Lines();
                using let app = App(file, log);
                let monitor = app.Services.GetRequiredService<IOptionsMonitor<Settings>>();
                using let listening = monitor.OnChange((now, _) => { heard.Add($"{now.name} {now.limit} {string.Join(",", now.tags)}"); throw Exception("a listener's"); });
                using let before = app.Services.CreateScope();
                let snapshot = before.ServiceProvider.GetRequiredService<IOptionsSnapshot<Settings>>();

                // As a save that changes nothing does.
                if app.Services.GetRequiredService<IConfiguration>() is root: IConfigurationRoot { root.Reload(); } else { Assert(false, "not a root"); }
                AssertEqual("", heard.All());

                Save("""{ "name": "a", "limit": 7, "key": "k", "tags": ["x", "y"], "tls": { "on": true } }""");
                await Until("read again", () => heard.All() != "");
                AssertEqual("a 7 x,y", heard.All());
                AssertEqual(7, app.Services.GetRequiredService<Uses>().Limit());
                AssertEqual(5, snapshot.Value.limit);
                using let after = app.Services.CreateScope();
                AssertEqual(7, after.ServiceProvider.GetRequiredService<IOptionsSnapshot<Settings>>().Value.limit);
                AssertEqual(5, app.Services.GetRequiredService<Settings>().limit);
                AssertEqual(5, app.Services.GetRequiredService<IOptions<Settings>>().Value.limit);

                Save("""{ "limit": "many" }""");
                await Until("logged", () => log.All().Contains("isn't a valid int"));
                Assert(log.All().Contains("Settings:name is missing"), log.All());
                AssertEqual(7, monitor.CurrentValue.limit);
                Save("""{ "name": "a", "limit": -1 }""");
                await Until("logged", () => log.All().Contains("limit > 0"));
                AssertEqual(7, monitor.CurrentValue.limit);

                // A secret, and a list, are compared by what they hold.
                Save("""{ "name": "a", "limit": 7, "key": "other", "tags": ["x", "y"], "tls": { "on": true } }""");
                await Until("told of the secret", () => heard.All() == "a 7 x,y|a 7 x,y");
                Save("""{ "name": "a", "limit": 7, "key": "other", "tags": ["x", "z"], "tls": { "on": true } }""");
                await Until("told of the list", () => heard.All() == "a 7 x,y|a 7 x,y|a 7 x,z");
                File.Delete(file);
            }
            """", "main.piper")],
            new CompilationOptions(LineDirectives: true, IncludeTests: true) { Plugins = Hosting.Value.Plugins, References = Hosting.Value.References });
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Empty(result.Diagnostics);
        var run = Runner.RunTests(result.Files, references: result.References);
        Assert.Empty(run.Errors);
        Assert.True(run.Results.All(r => r.Passed), string.Join("\n", run.Results.Select(r => $"{r.Name}: {r.Failure}")));
        Assert.Single(run.Results);
    }

    [Fact]
    public void A_singleton_cant_take_a_snapshot_of_a_config()
    {
        var result = Compile("""
            using Microsoft.Extensions.Options;
            config Settings { limit: int = 5; }
            class Uses(settings: IOptionsSnapshot<Settings>) { fn Limit() => int = settings.Value.limit; }
            host App { config Settings; singleton Uses; }
            host Fine { config Settings; scoped Uses; }
            fn Main() {}
            """);
        Assert.Contains("Uses is a singleton, but takes an IOptionsSnapshot<Settings>, which is scoped: it would keep the first request's for every other. Take an IOptionsMonitor<Settings>, whose CurrentValue is always the latest.",
            Assert.Single(result.Diagnostics).Message);
    }

    /// <summary>
    /// A <c>starting</c> hook that throws stops the host, with exit code 1, and its workers never run: they'd see what
    /// the hook was preparing half done.
    /// </summary>
    [Fact]
    public void A_failing_starting_hook_stops_the_host()
    {
        var result = Compilation.Compile([new SourceText(""""
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Microsoft.Extensions.DependencyInjection;
            using Microsoft.Extensions.Hosting;
            using Piper.Hosting;

            class Log {
                let gate = Lock();
                let lines: List<string> = [];
                fn Add(line: string) { lock gate { lines.Add(line); } }
                fn Lines() => List<string> { lock gate { return List<string>(lines); } }
            }

            host Worker(log: Log) {
                logging off;
                singleton Log = log;
                starting (log: Log) => log.Add("migrating");
                starting (log: Log) => { log.Add("failing"); int.Parse("not a number") };
                worker (log: Log) => log.Add("worker");
                stopping (log: Log) => log.Add("stopping");
            }

            fn Main() {}

            async test "a failing starting hook stops the host" {
                let log = Log();
                using let host = Worker(log);
                let lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
                mut told = false;
                let _ = lifetime.ApplicationStopping.Register(() => { told = PiperHost.WhenStarted(host.Services).IsCompleted; });
                await host.StartAsync();
                mut failed = false;
                try {
                    await PiperHost.WhenStarted(host.Services);
                } catch (_: InvalidOperationException) {
                    failed = true;
                }
                Assert(failed, "WhenStarted should throw");
                Assert(lifetime.ApplicationStopping.IsCancellationRequested, "it should be stopping");
                Assert(!told, "it should be stopping before WhenStarted says so");
                AssertEqual(1, Environment.ExitCode);
                Environment.ExitCode = 0;
                await host.StopAsync();
                AssertEqual(["migrating", "failing", "stopping"], log.Lines());
            }
            """", "main.piper")],
            new CompilationOptions(LineDirectives: true, IncludeTests: true) { Plugins = Hosting.Value.Plugins, References = Hosting.Value.References });
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.RunTests(result.Files, references: result.References);
        Assert.Empty(run.Errors);
        Assert.True(run.Results.All(r => r.Passed), string.Join("\n", run.Results.Select(r => $"{r.Name}: {r.Failure}")));
        Assert.Single(run.Results);
    }

    /// <summary>
    /// A worker taking a <c>Shutdown</c>: <c>Requested</c> is cancelled only once the drain is over, and <c>Ending</c>
    /// its <c>hand back</c> before the time to stop (the drain and <c>shutdown</c>) runs out, with <c>Remaining</c>
    /// counting down to it.
    /// </summary>
    [Fact]
    public void A_shutdown_says_when_to_stop_taking_work_and_when_to_give_it_back()
    {
        var result = Compilation.Compile([new SourceText(""""
            using System;
            using System.Diagnostics;
            using System.Threading;
            using System.Threading.Tasks;
            using Piper.Hosting;

            class Times {
                let gate = Lock();
                public let started = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                mut requested = -1L;
                mut ending = -1L;
                mut remaining = TimeSpan.Zero;
                mut requestedFirst = false;
                fn Requested(at: long) { lock gate { requested = at; } }
                fn Ending(at: long, left: TimeSpan) { lock gate { ending = at; remaining = left; } }
                fn Stopping(asked: bool) { lock gate { requestedFirst = asked; } }
                fn Read() => (long, long, TimeSpan, bool) { lock gate { return (requested, ending, remaining, requestedFirst); } }
            }

            host Worker(times: Times, clock: Stopwatch) {
                logging off;
                singleton Times = times;
                worker async (shutdown: Shutdown, times: Times) => {
                    AssertEqual(Timeout.InfiniteTimeSpan, shutdown.Remaining);
                    times.started.SetResult();
                    try { await Task.Delay(Timeout.Infinite, shutdown.Requested); } catch (_: OperationCanceledException) {}
                    times.Requested(clock.ElapsedMilliseconds);
                    try { await Task.Delay(Timeout.Infinite, shutdown.Ending); } catch (_: OperationCanceledException) {}
                    times.Ending(clock.ElapsedMilliseconds, shutdown.Remaining);
                };
                stopping (shutdown: Shutdown, times: Times) => times.Stopping(shutdown.Requested.IsCancellationRequested);
                drain 300 milliseconds;
                shutdown 20 seconds hand back 19 seconds;
            }

            fn Main() {}

            async test "requested after the drain, ending when there's the hand back left" {
                let times = Times();
                let clock = Stopwatch();
                using let host = Worker(times, clock);
                await host.StartAsync();
                // Not a delay: .NET starts a worker on the thread pool, and one a busy machine hasn't started by the time
                // the drain is over never runs, so there'd be nothing to read.
                await times.started.Task;
                clock.Start();
                await host.StopAsync();
                let (requested, ending, remaining, requestedFirst) = times.Read();
                Assert(requested >= 250L, $"requested at {requested} ms, not after the 300 ms drain");
                // By the hooks, not the clock: a machine that stalls for a second reaches both times at once.
                Assert(requestedFirst, "not requested before the stopping hooks ran");
                // The time to stop is 20.3 seconds (the drain and shutdown); ending 19 seconds before that, not the 5 it
                // would be without a hand back. A slow machine can be late, so what's left is checked against when it ended.
                Assert(ending >= 1_200L && ending < 10_000L, $"ending at {ending} ms, not about 1.3 seconds in");
                let expected = 20_300.0 - ending;
                Assert(remaining.TotalMilliseconds > expected - 5_000.0 && remaining.TotalMilliseconds < expected + 5_000.0, $"{remaining} left at {ending} ms, not about {expected} ms");
            }
            """", "main.piper")],
            new CompilationOptions(LineDirectives: true, IncludeTests: true) { Plugins = Hosting.Value.Plugins, References = Hosting.Value.References });
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        // A Shutdown is given to a worker without being registered: the only warning is the host's drain.
        Assert.Contains("Worker drains, but a host has no readiness probe", Assert.Single(result.Diagnostics).Message);
        var run = Runner.RunTests(result.Files, references: result.References);
        Assert.Empty(run.Errors);
        Assert.True(run.Results.All(r => r.Passed), string.Join("\n", run.Results.Select(r => $"{r.Name}: {r.Failure}")));
        Assert.Single(run.Results);
    }

    [Fact]
    public void A_hosts_drain_is_a_warning_as_it_has_no_readiness()
    {
        var result = Compile("fn Main() {}\nhost H { drain 3 seconds; }");
        var warning = Assert.Single(result.Diagnostics);
        Assert.Contains("H drains, but a host has no readiness probe to turn off", warning.Message);
    }

    [Theory]
    [InlineData("host H { drain 1 second; drain 2 seconds; }", "drain 2", "'drain' is already given for H")]
    [InlineData("host H { shutdown 5 seconds hand back 5 seconds; }", "hand", "'hand back' must be shorter than 'shutdown'")]
    [InlineData("host H { starting (db) => {}; }", "db", "Give 'db' a type")]
    [InlineData("host H { worker () => {}; urls \"x\"; }", "urls", "'urls' isn't a host clause")]
    [InlineData("host H { shutdown 1 second; shutdown 2 seconds; }", "shutdown 2", "'shutdown' is already given for H")]
    [InlineData("host H { worker (store) => {}; }", "store", "Give 'store' a type")]
    [InlineData("host H(port) { }", "port", "Give 'port' a type")]
    [InlineData("host H { worker every 2 fortnights () => {}; }", "fortnights", "Expected the unit")]
    public void Mistakes_in_a_host_are_reported(string host, string at, string message)
    {
        var text = "fn Main() {}\n" + host;
        var error = Assert.Single(Compile(text).Diagnostics, d => d.Message.Contains(message));
        Assert.Equal("PIP0503", error.Code);
        Assert.Equal(text.LastIndexOf(at, StringComparison.Ordinal), error.Span.Start);
    }

    private const string Services = """
        fn Main() {}
        trait Clock { fn Now() => string; }
        record FixedClock();
        extend FixedClock: Clock { fn Now() => string = "noon"; }
        class Store() { }
        class Session() { }
        class Cache(session: Session) { }
        class Orders(billing: Billing) { }
        class Billing(orders: Orders) { }
        class LoggingClock(clock: Clock) : Clock { fn Now() => string = "at " + clock.Now(); }
        class FixedClock2() : Clock { fn Now() => string = "noon"; }
        class Keyed([Microsoft.Extensions.DependencyInjection.FromKeyedServices("a")] clock: Clock) { }
        class Dated(store: Store) : Clock { fn Now() => string = "dated"; }
        class Timed(session: Session) : Clock { fn Now() => string = "timed"; }
        class Bus(clocks: System.Collections.Generic.IEnumerable<Clock>) { }
        class Top(left: Left, right: Right) { }
        class Left(store: Store) { }
        class Right(store: Store) { }
        """;

    /// <summary>
    /// A host's workers and stopping hooks take services, which it's checked registers, as a server is: one nothing
    /// registers, and a singleton DI makes needing a scoped service (a captive dependency), or one that needs itself (a cycle), are errors where they're
    /// written; registered ones are fine, and so is .NET's own (a CancellationToken).
    /// </summary>
    [Theory]
    [InlineData("host H { singleton Store; worker (store: Store, stopping: System.Threading.CancellationToken) => {}; stopping (store: Store) => {}; }", null, null)]
    [InlineData("host H { worker (store: Store) => {}; }", "store:", "H registers no Store, but it's given to this")]
    [InlineData("host H { singleton Store; stopping (clock: Clock) => {}; }", "clock:", "H registers no Clock, but it's given to this")]
    [InlineData("host H { singleton Clock => FixedClock; worker every 1 minute (clock: Clock) => {}; }", null, null)]
    [InlineData("host H { scoped Session; singleton Cache; worker (cache: Cache) => {}; }", "H {", "Cache is a singleton, but takes Session, which is scoped")]
    [InlineData("host H { singleton Cache; worker (cache: Cache) => {}; }", "H {", "Cache (registered for Cache) takes a Session, which H doesn't register")]
    [InlineData("host H { singleton Orders; singleton Billing; worker (orders: Orders) => {}; }", "H {", "Billing can't be made, as it needs itself: Billing → Orders → Billing. Take one of them out")]
    [InlineData("host H { singleton Clock => LoggingClock; worker (clock: Clock) => {}; }", "H {", "Clock can't be made, as it needs itself: Clock (LoggingClock) → Clock (LoggingClock).")]
    [InlineData("host H { singleton Clock => LoggingClock; configure { Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<Clock>(builder.Services, provider => FixedClock()); } worker (clock: Clock) => {}; }", null, null)]
    [InlineData("host H { singleton Top; singleton Left; singleton Right; singleton Store; worker (top: Top) => {}; }", null, null)]
    [InlineData("class Repo<T>() {} class Uses<T>(repo: Repo<T>) {} host H { singleton Repo<int>; singleton Uses<int>; worker (uses: Uses<int>) => {}; }", null, null)]
    [InlineData("class Loop<T>(back: Back<T>) {} class Back<T>(loop: Loop<T>) {} host H { singleton Loop<int>; singleton Back<int>; }", "H {", "Back<int> can't be made, as it needs itself: Back<int> → Loop<int> → Back<int>.")]
    [InlineData("host H { singleton many Clock => FixedClock2; singleton many Clock => Dated; singleton Store; singleton Bus; worker (bus: Bus, clocks: System.Collections.Generic.IEnumerable<Clock>) => {}; }", null, null)]
    [InlineData("host H { singleton many Clock => FixedClock2; worker (clock: Clock) => {}; }", "clock:", "Clock is registered with 'many', so there can be several: take an IEnumerable<Clock>.")]
    [InlineData("host H { singleton many Clock => Dated; singleton Bus; }", "H {", "Dated (registered for Clock) takes a Store, which H doesn't register.")]
    [InlineData("host H { singleton Clock => FixedClock2; singleton Store; singleton Clock => Dated; }", "Clock => Dated", "'Clock' is already registered (as singleton); a later registration would replace it.")]
    [InlineData("host H { singleton Clock => FixedClock2; singleton many Clock => FixedClock2; }", "Clock => FixedClock2", "'Clock' is registered both with 'many' and without")]
    [InlineData("host H { scoped Session; singleton Bus; configure { Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<Clock, Timed>(builder.Services); } }", "H {", "Bus is a singleton, but takes every Clock, and Timed is scoped: it would keep the first request's")]
    [InlineData("host H { singleton Clock[\"a\"] => FixedClock2; singleton Keyed; worker ([Microsoft.Extensions.DependencyInjection.FromKeyedServices(\"a\")] clock: Clock, keyed: Keyed) => {}; }", null, null)]
    [InlineData("host H { singleton Clock[\"a\"] => FixedClock2; worker ([Microsoft.Extensions.DependencyInjection.FromKeyedServices(\"b\")] clock: Clock) => {}; }", "clock:", "No Clock is registered as \"b\"; there is \"a\".")]
    [InlineData("host H { singleton Clock[\"a\"] => FixedClock2; worker (clock: Clock) => {}; }", "clock:", "Clock is registered only with a key, \"a\": say which, with [FromKeyedServices(\"a\")].")]
    [InlineData("host H { singleton Clock[\"b\"] => FixedClock2; singleton Keyed; }", "H {", "Keyed (registered for Keyed) takes a Clock[\"a\"], which H doesn't register. No Clock is registered as \"a\"; there is \"b\".")]
    [InlineData("host H { singleton Clock[\"b\"] => FixedClock2; singleton Clock[\"b\"] => FixedClock2; }", "singleton Clock", "'Clock[\"b\"]' is already registered")]
    [InlineData("host H { singleton Keyed; configure { let key = System.Guid.NewGuid().ToString(); Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddKeyedSingleton<Clock, FixedClock2>(builder.Services, key); } }", null, null)]
    [InlineData("trait Repo<T> {} class Sql<T>(store: Store): Repo<T> {} host H { singleton Repo<> => Sql<>; singleton Store; worker (repo: Repo<int>) => {}; }", null, null)]
    [InlineData("trait Repo<T> {} class Sql<T>(store: Store): Repo<T> {} host H { singleton Repo<> => Sql<>; worker (repo: Repo<int>) => {}; worker (other: Repo<string>) => {}; }", "H {", "Sql<T> (registered for Repo<T>) takes a Store, which H doesn't register.")]
    [InlineData("trait Repo<T> {} class Sql<T>(): Repo<T> {} host H { configure { Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped(builder.Services, typeof(Repo<>), typeof(Sql<>)); } worker (repo: Repo<int>, store: Store) => {}; }", "store:", "H registers no Store")]
    [InlineData("trait Repo<T> {} class Grow<T>(more: Repo<System.Collections.Generic.List<T>>): Repo<T> {} host H { scoped Repo<> => Grow<>; worker (repo: Repo<int>) => {}; }", null, null)]
    public void A_hosts_handlers_need_services_it_registers(string host, string? at, string? message)
    {
        var text = Services + host;
        var result = Compile(text);
        if (message is null)
        {
            Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
            Assert.Empty(result.Diagnostics);
            return;
        }
        var error = Assert.Single(result.Diagnostics, d => d.Message.Contains(message));
        Assert.Equal("PIP0503", error.Code);
        Assert.Equal(text.LastIndexOf(at!, StringComparison.Ordinal), error.Span.Start);
    }
}
