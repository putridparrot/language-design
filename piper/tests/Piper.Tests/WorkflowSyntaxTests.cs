using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Piper.Plugins;
using Piper.Text;

namespace Piper.Tests;

/// <summary>
/// The workflows plugin's syntax: `workflow` with its `start` block, `activity` and `timer` steps, and what's reported
/// (PIP0513) where a workflow's code could do differently when it's replayed.
/// </summary>
public class WorkflowSyntaxTests
{
    private static readonly Lazy<(ImmutableArray<IPiperPlugin> Plugins, ProgramReferences References)> Plugins = new(() =>
    {
        var (plugins, errors) = PluginLoader.Load(PluginsDirectory(), ["Piper.Plugins.Workflows/bin/plugin/Piper.Plugins.Workflows.dll"]);
        Assert.Empty(errors);
        var (references, referenceErrors) = ProgramReferences.Resolve(
            Path.GetTempPath(), ImmutableDictionary<string, string>.Empty, [], [.. plugins.SelectMany(PluginLoader.References)]);
        Assert.Empty(referenceErrors);
        return (plugins, references);
    });

    private static string PluginsDirectory([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "plugins"));

    private static CompilationResult Compile(string program) =>
        Compilation.Compile([new SourceText(program, "main.piper")],
            new CompilationOptions { Plugins = Plugins.Value.Plugins, References = Plugins.Value.References });

    private const string Shop = """
        using System;
        using System.IO;
        using System.Linq;
        using System.Threading.Tasks;
        using Piper.Runtime;
        using Piper.Workflows;

        record Order(id: string, total: decimal);
        record Receipt(id: string, payment: string, shipped: bool);

        /// What the workflow's activities do, counting each time they really run.
        class Shop {
            public mut charged = 0;
            public mut shipped = 0;
            async fn Charge(order: Order) => Task<string> {
                charged += 1;
                $"pay-{order.id}"
            }
            fn Ship(id: string) => bool {
                shipped += 1;
                true
            }
        }

        """;

    [Fact]
    public void A_declared_workflow_survives_a_restart_running_each_activity_once()
    {
        var result = Compile(Shop + """
            workflow Fulfil(shop: Shop) {
                start (order: Order, express: bool) => Receipt {
                    activity payment = shop.Charge(order);
                    let when = await flow.Now();
                    timer TimeSpan.FromDays(if express { 1 } else { 2 });
                    activity shipped = shop.Ship(order.id);
                    Receipt(order.id, payment, shipped)
                }
            }

            async fn Restarted(sim: PiperSimulation) => Task<string> {
                let store = MemoryEventStore();
                let shop = Shop();
                let first = WorkflowEngine(store);
                Fulfil(shop).Register(first);
                await Fulfil.Start(first, "o-1", Order("o-1", 10m), false);
                await sim.Delay(TimeSpan.FromDays(1));
                await first.DisposeAsync();

                let second = WorkflowEngine(store);
                Fulfil(shop).Register(second);
                await second.ResumeAsync();
                let receipt = await Fulfil.Outcome(second, "o-1");
                $"{receipt} | charged {shop.charged}, shipped {shop.shipped} | day {(int)sim.Elapsed.TotalDays}"
            }

            fn Main() {
                PrintLine(PiperSimulation.Run(1, Restarted));
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors) + "\n" + run.Output);
        Assert.Equal("Receipt { id = o-1, payment = pay-o-1, shipped = True } | charged 1, shipped 1 | day 2\n", run.Output.Replace("\r\n", "\n"));
    }

    /// <summary>
    /// A saga: a workflow waiting on a signal from outside (a payment) for up to a day, compensating if it doesn't come.
    /// The signal sent while no engine was running waits in the instance's inbox, and is taken as it resumes.
    /// </summary>
    [Fact]
    public void A_workflow_waits_for_a_signal_and_compensates_if_it_doesnt_come()
    {
        var result = Compile(Shop + """
            record Payment(amount: decimal);

            class Stock {
                public mut held = 0;
                fn Reserve(id: string) { held += 1; }
                fn Release(id: string) { held -= 1; }
            }

            workflow Checkout(shop: Shop, stock: Stock) {
                start (order: Order) => string {
                    activity stock.Reserve(order.id);
                    match await flow.Signal<Payment>("paid", TimeSpan.FromDays(1)) {
                        Some(payment) => {
                            activity shipped = shop.Ship(order.id);
                            $"shipped, paid {payment.amount}"
                        },
                        None => {
                            activity stock.Release(order.id);
                            "cancelled: not paid in time"
                        },
                    }
                }
            }

            async fn Saga(sim: PiperSimulation) => Task<string> {
                let store = MemoryEventStore();
                let shop = Shop();
                let stock = Stock();
                let first = WorkflowEngine(store);
                Checkout(shop, stock).Register(first);
                await Checkout.Start(first, "paid", Order("paid", 10m));
                await Checkout.Start(first, "unpaid", Order("unpaid", 20m));
                await sim.Delay(TimeSpan.FromHours(2));
                await first.DisposeAsync();                                  // nothing running now

                let second = WorkflowEngine(store);
                Checkout(shop, stock).Register(second);
                await Checkout.Signal(second, "paid", "paid", Payment(10m));   // kept in its inbox
                await second.ResumeAsync();
                let paid = await Checkout.Outcome(second, "paid");
                let unpaid = await Checkout.Outcome(second, "unpaid");
                $"{paid} | {unpaid} | held {stock.held}, shipped {shop.shipped} | after {(int)sim.Elapsed.TotalHours}h\n" +
                    string.Join("\n", await second.StepsAsync("Checkout", "unpaid"))
            }

            fn Main() {
                PrintLine(PiperSimulation.Run(1, Saga));
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors) + "\n" + run.Output);
        Assert.Equal(
            "shipped, paid 10 | cancelled: not paid in time | held 1, shipped 1 | after 24h\n" +
            "started Checkout with {\"order\":{\"id\":\"unpaid\",\"total\":20}}\n" +
            "1: stock.Reserve gave true\n" +
            "2: waiting for paid until 2030-01-02 00:00:00\n" +
            "2: paid didn't come in time\n" +
            "3: stock.Release gave true\n" +
            "completed with \"cancelled: not paid in time\"\n", run.Output.Replace("\r\n", "\n"));
    }

    /// <summary>A signal sent at any moment, with the workflow restarted at any moment: it's taken once, and the order ships.</summary>
    [Fact]
    public void A_signal_is_taken_once_however_the_workflow_is_restarted()
    {
        var result = Compile(Shop + """
            record Payment(amount: decimal);

            workflow Pay(shop: Shop) {
                start (order: Order) => string {
                    let payment = await flow.Signal<Payment>("paid");
                    activity shipped = shop.Ship(order.id);
                    $"paid {payment.amount}, shipped {shipped}"
                }
            }

            async fn Restarts(sim: PiperSimulation) {
                let store = MemoryEventStore();
                let shop = Shop();
                mut engine = WorkflowEngine(store);
                Pay(shop).Register(engine);
                await Pay.Start(engine, "o", Order("o", 5m));
                let signalAt = sim.Random.Next(3);
                for round in 0..<3 {
                    if round == signalAt {
                        await Pay.Signal(engine, "o", "paid", Payment(5m));
                    }
                    await sim.Delay(TimeSpan.FromMinutes(sim.Random.Next(120)));
                    await engine.DisposeAsync();
                    engine = WorkflowEngine(store);
                    Pay(shop).Register(engine);
                    await engine.ResumeAsync();
                }
                let outcome = await Pay.Outcome(engine, "o");
                let steps = await engine.StepsAsync("Pay", "o");
                if outcome != "paid 5, shipped True" { throw InvalidOperationException(outcome); }
                if steps.Count(s => s.Contains("paid came")) != 1 { throw InvalidOperationException(string.Join(" / ", steps)); }
                await engine.DisposeAsync();
            }

            fn Main() {
                PiperSimulation.Explore(20, Restarts, 1);
                PrintLine("held");
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors) + "\n" + run.Output);
        Assert.Equal("held\n", run.Output.Replace("\r\n", "\n"));
    }

    /// <summary>
    /// A workflow's shape is recorded (Fulfil.shape.json): its input, its result and its steps in order. A change
    /// instances already running couldn't replay (a step inserted before others, or moved; a new input they weren't
    /// started with) is an error; a step added after the others, or an optional input, isn't.
    /// </summary>
    [Fact]
    public void A_change_running_instances_couldnt_replay_is_an_error()
    {
        var folder = Directory.CreateTempSubdirectory("piper-workflows").FullName;
        try
        {
            CompilationResult CompileIn(string text, Piper.Plugins.WireShapeMode mode)
            {
                var path = Path.Combine(folder, "orders.piper");
                File.WriteAllText(path, text);
                return Compilation.Compile([new SourceText(text, path)],
                    new CompilationOptions { Plugins = Plugins.Value.Plugins, References = Plugins.Value.References, WireShapes = mode });
            }
            const string Before = """
                using System;
                using System.Threading.Tasks;
                record Order(id: string);
                class Shop {
                    fn Charge(id: string) => string = $"pay-{id}";
                    fn Ship(id: string) => bool = true;
                }
                workflow Fulfil(shop: Shop) {
                    start (order: Order) => string {
                        activity payment = shop.Charge(order.id);
                        timer TimeSpan.FromDays(1);
                        activity shipped = shop.Ship(order.id);
                        payment
                    }
                }
                fn Main() {}
                """;
            Assert.True(CompileIn(Before, Piper.Plugins.WireShapeMode.Record).Success);
            var shape = File.ReadAllText(Path.Combine(folder, "Fulfil.shape.json"));
            Assert.Contains("\"1: activity shop.Charge\"", shape);
            Assert.Contains("\"2: timer\"", shape);
            Assert.Contains("\"3: activity shop.Ship\"", shape);

            // After the others, or optional: instances replay what they have, then go on.
            Assert.True(CompileIn(Before.Replace("        payment\n", "        activity shop.Ship(order.id);\n        payment\n"), Piper.Plugins.WireShapeMode.Check).Success);
            Assert.True(CompileIn(Before.Replace("(order: Order)", "(order: Order, note: string?)"), Piper.Plugins.WireShapeMode.Check).Success);

            // Before them: step 1 is now another.
            var inserted = CompileIn(Before.Replace("        activity payment = shop.Charge", "        activity checked = shop.Ship(order.id);\n        activity payment = shop.Charge"),
                Piper.Plugins.WireShapeMode.Check);
            Assert.Contains(inserted.FormattedDiagnostics, d => d.Contains(
                "A breaking change to Fulfil: step 1: activity shop.Charge is gone or has moved, but instances already running recorded it there, and would replay differently"));
            // A new input that instances weren't started with.
            Assert.Contains(CompileIn(Before.Replace("(order: Order)", "(order: Order, express: bool)"), Piper.Plugins.WireShapeMode.Check).FormattedDiagnostics,
                d => d.Contains("start Fulfil now needs 'express' (bool), which instances already running don't send"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private const string Versions = """
        /// The old code, kept for the instances started on it.
        workflow FulfilV1 as Fulfil version 1 (shop: Shop) {
            start (order: Order) => string {
                activity payment = shop.Charge(order);
                timer TimeSpan.FromDays(1);
                $"v1: {payment}"
            }
        }

        /// The new code: a step before the others, which instances started on version 1 couldn't replay.
        workflow Fulfil version 2 (shop: Shop) {
            start (order: Order) => string {
                activity shipped = shop.Ship(order.id);
                activity payment = shop.Charge(order);
                timer TimeSpan.FromDays(1);
                $"v2: {payment}, shipped {shipped}"
            }
        }

        """;

    /// <summary>
    /// Versions: an instance started on version 1 finishes on version 1's code, kept beside version 2, which new ones
    /// start on; an engine without the version an instance started on leaves it waiting, rather than failing it.
    /// </summary>
    [Fact]
    public void Instances_replay_on_the_version_they_started_on()
    {
        var result = Compile(Shop + Versions + """
            async fn Upgrade(sim: PiperSimulation) => Task<string> {
                let store = MemoryEventStore();
                let shop = Shop();
                // The program before: version 1 alone.
                let before = WorkflowEngine(store);
                FulfilV1(shop).Register(before);
                await Fulfil.Start(before, "old", Order("old", 10m));
                await sim.Delay(TimeSpan.FromHours(1));
                await before.DisposeAsync();

                // The program after: both versions.
                let after = WorkflowEngine(store);
                FulfilV1(shop).Register(after);
                Fulfil(shop).Register(after);
                await after.ResumeAsync();
                await Fulfil.Start(after, "new", Order("new", 20m));
                let old = await Fulfil.Outcome(after, "old");
                let fresh = await Fulfil.Outcome(after, "new");
                let started = (await after.StepsAsync("Fulfil", "new"))[0];
                await after.DisposeAsync();

                // Elsewhere, an instance started on version 1, then a program with version 2 alone: it's left as it was.
                let elsewhere = MemoryEventStore();
                let first = WorkflowEngine(elsewhere);
                FulfilV1(shop).Register(first);
                await Fulfil.Start(first, "stranded", Order("stranded", 5m));
                await sim.Delay(TimeSpan.FromHours(1));
                await first.DisposeAsync();
                let only = WorkflowEngine(elsewhere);
                Fulfil(shop).Register(only);
                await only.ResumeAsync();
                await sim.Delay(TimeSpan.FromDays(2));
                let stranded = await only.StatusAsync("Fulfil", "stranded");
                await only.DisposeAsync();
                $"{old} | {fresh} | {started} | {stranded}"
            }

            fn Main() {
                PrintLine(PiperSimulation.Run(1, Upgrade));
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors) + "\n" + run.Output);
        // "stranded" is left waiting by the engine without its version: Running, not Failed.
        Assert.Equal("v1: pay-old | v2: pay-new, shipped True | started Fulfil version 2 with {\"order\":{\"id\":\"new\",\"total\":20}} | Running\n",
            run.Output.Replace("\r\n", "\n"));
    }

    /// <summary>Each version has its own shape: version 1 kept unchanged still matches Fulfil.shape.json, and version 2 is new.</summary>
    [Fact]
    public void Each_version_has_its_own_shape()
    {
        var folder = Directory.CreateTempSubdirectory("piper-versions").FullName;
        try
        {
            CompilationResult CompileIn(string text)
            {
                var path = Path.Combine(folder, "orders.piper");
                File.WriteAllText(path, text);
                return Compilation.Compile([new SourceText(text, path)],
                    new CompilationOptions { Plugins = Plugins.Value.Plugins, References = Plugins.Value.References, WireShapes = Piper.Plugins.WireShapeMode.Record });
            }
            var version1 = Versions[..Versions.IndexOf("/// The new code", StringComparison.Ordinal)].Replace("workflow FulfilV1 as Fulfil version 1", "workflow Fulfil");
            Assert.True(CompileIn(Shop + version1 + "fn Main() {}").Success);
            Assert.True(File.Exists(Path.Combine(folder, "Fulfil.shape.json")));

            // The upgrade: the old code kept as version 1 (its shape unchanged), the new as version 2.
            var upgraded = CompileIn(Shop + Versions + "fn Main() {}");
            Assert.True(upgraded.Success, string.Join("\n", upgraded.FormattedDiagnostics));
            Assert.Contains("\"1: activity shop.Ship\"", File.ReadAllText(Path.Combine(folder, "Fulfil.v2.shape.json")));
            Assert.Contains("\"1: activity shop.Charge\"", File.ReadAllText(Path.Combine(folder, "Fulfil.shape.json")));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void What_could_differ_when_a_workflow_is_replayed_is_an_error_where_its_written()
    {
        var program = Shop + """
            /// Called from the workflow's code: it's checked too.
            fn Stamp() => string = File.ReadAllText("stamp.txt");

            /// Called from an activity: it isn't, as an activity runs once and is recorded.
            fn Fresh() => DateTime = DateTime.UtcNow;

            workflow Careless(shop: Shop) {
                start (order: Order) => string {
                    let now = DateTime.UtcNow;
                    await Task.Delay(1000);
                    let id = Guid.NewGuid();
                    let roll = Random.Shared.Next(6);
                    let stamp = Stamp();
                    activity fresh = Fresh();
                    activity payment = shop.Charge(order);
                    let recorded = await flow.Now();
                    $"{now} {id} {roll} {stamp} {fresh} {payment} {recorded}"
                }
            }

            fn Main() {}
            """;
        var errors = Compile(program).Diagnostics.Where(d => d.Code == "PIP0513").ToList();
        string At(string text) => program.Substring(errors.Single(e => program.Substring(e.Span.Start).StartsWith(text)).Span.Start, text.Length);
        Assert.Equal(5, errors.Count);
        Assert.Equal("DateTime.UtcNow", At("DateTime.UtcNow;"[..^1]));
        Assert.Contains(errors, e => e.Message.Contains("Careless must do the same every time it's replayed, but it reads the clock") && e.Message.Contains("flow.Now()"));
        Assert.Contains(errors, e => e.Message.Contains("this wait isn't durable") && e.Message.Contains("timer"));
        Assert.Contains(errors, e => e.Message.Contains("a new id differs") && e.Message.Contains("flow.NewGuid()"));
        Assert.Contains(errors, e => e.Message.Contains("random numbers differ"));
        Assert.Contains(errors, e => e.Message.Contains("(this is reached through Stamp)") && e.Message.Contains("it does I/O"));
    }

    [Fact]
    public void A_new_id_made_in_a_workflow_is_an_error_and_one_recorded_isnt()
    {
        var program = Shop + """
            newtype Ref = Guid;

            workflow Tagging(shop: Shop) {
                start (order: Order) => string {
                    let fresh = Ref.New();
                    let recorded = Ref(await flow.NewGuid());
                    $"{fresh} {recorded}"
                }
            }

            fn Main() {}
            """;
        var errors = Compile(program).Diagnostics.Where(d => d.Code == "PIP0513").ToList();
        var error = Assert.Single(errors);
        Assert.StartsWith("Ref.New()", program[error.Span.Start..]);
        Assert.Contains("a new id differs", error.Message);
    }

    /// <summary>A .NET `Try…` method is reported once, whether its `out` is written or left off for an optional.</summary>
    [Theory]
    [InlineData("System.Net.IPAddress.TryParse(\"::1\", out _)")]
    [InlineData("System.Net.IPAddress.TryParse(\"::1\")")]
    public void A_try_method_that_does_IO_in_a_workflow_is_an_error(string call)
    {
        var program = Shop + $$"""
            workflow Reading(shop: Shop) {
                start (order: Order) => string {
                    let found = {{call}};
                    $"{found}"
                }
            }

            fn Main() {}
            """;
        var errors = Compile(program).Diagnostics.Where(d => d.Code == "PIP0513" && program[d.Span.Start..].StartsWith("System.Net.IPAddress")).ToList();
        Assert.Contains("it does I/O", Assert.Single(errors).Message);
    }

    [Fact]
    public void A_feature_flag_read_in_a_workflow_is_an_error_and_one_recorded_isnt()
    {
        var program = Shop + """
            workflow Gated(shop: Shop, flags: Piper.Runtime.IFeatureFlags) {
                start (order: Order) => string {
                    let direct = flags.IsOn("fast-ship", order.id);
                    let recorded = await flow.IsOn(flags, "fast-ship", order.id);
                    let variant = await flow.Variant(flags, "banner", order.id);
                    $"{direct} {recorded} {variant}"
                }
            }

            fn Main() {}
            """;
        var result = Compile(program);
        var error = Assert.Single(result.Diagnostics, d => d.Code == "PIP0513");
        Assert.StartsWith("flags.IsOn(\"fast-ship\"", program[error.Span.Start..]);
        Assert.Contains("a feature flag can change", error.Message);
    }

    /// <summary>
    /// A .NET call that can answer null, made an Option (`Environment.GetEnvironmentVariable`), is found as any other:
    /// it was missed while the call itself had no place in the source.
    /// </summary>
    [Fact]
    public void A_call_answering_an_option_in_a_workflow_is_checked_too()
    {
        var program = Shop + """
            workflow Configured(shop: Shop) {
                start (order: Order) => string { Environment.GetEnvironmentVariable("REGION") ?? "none" }
            }

            fn Main() {}
            """;
        var error = Assert.Single(Compile(program).Diagnostics, d => d.Code == "PIP0513");
        Assert.StartsWith("Environment.GetEnvironmentVariable(", program[error.Span.Start..]);
        Assert.Contains("the environment can change between runs", error.Message);
    }

    /// <summary>Who gets a lock can differ on a replay, and a replay wouldn't hold it again: taken in an activity, it's fine.</summary>
    [Fact]
    public void A_lock_taken_in_a_workflow_is_an_error_and_one_taken_in_an_activity_isnt()
    {
        var program = Shop + """
            workflow Guarded(shop: Shop, locks: Piper.Runtime.IDistributedLocks) {
                start (order: Order) => string {
                    let direct = await locks.TryLock("shipping", 30s);
                    activity shipped = Ship(locks);
                    $"{direct} {shipped}"
                }
            }

            async fn Ship(locks: Piper.Runtime.IDistributedLocks) => Task<bool> {
                await using let held = await locks.Lock("shipping", 30s);
                true
            }

            fn Main() {}
            """;
        var error = Assert.Single(Compile(program).Diagnostics, d => d.Code == "PIP0513");
        Assert.StartsWith("locks.TryLock(\"shipping\"", program[error.Span.Start..]);
        Assert.Contains("who gets a lock can differ when the workflow is replayed", error.Message);
    }

    [Theory]
    [InlineData("async fn Main() { activity x = Charge(); }", "Charge()", "An activity is a step of a workflow")]
    [InlineData("async fn Main() { timer TimeSpan.FromDays(1); }", "TimeSpan.FromDays(1)", "A timer is a step of a workflow")]
    [InlineData("workflow W { start () => int { activity x = 1 + 2; x } }\nfn Main() {}", "1 + 2", "An activity is a call")]
    [InlineData("workflow W { }\nfn Main() {}", "}", "Expected the workflow's code")]
    public void Mistakes_in_a_workflow_are_reported(string program, string at, string message)
    {
        var text = "using System;\nfn Charge() => int = 1;\n" + program;
        var error = Assert.Single(Compile(text).Diagnostics, d => d.Message.Contains(message));
        Assert.Equal(text.IndexOf(at, text.IndexOf(program, StringComparison.Ordinal), StringComparison.Ordinal), error.Span.Start);
    }

    /// <summary>What a workflow's history saves and replays must be data: its input, its result, its activities' results, its signals.</summary>
    [Fact]
    public void What_a_workflow_saves_must_be_data()
    {
        var text = "using System.Collections.Generic;\n" + Shop + """
            class Lines {
                fn For(order: Order) => List<string> = [order.id];
            }

            workflow Pack(lines: Lines) {
                start (order: Order, tags: List<string>) => List<string> {
                    activity picked = lines.For(order);
                    let extra = await flow.Signal<List<string>>("extra");
                    picked
                }
            }

            fn Main() {}
            """;
        var errors = Compile(text).Diagnostics.Where(d => d.Severity == Diagnostics.DiagnosticSeverity.Error).OrderBy(d => d.Span.Start).ToList();
        Assert.All(errors, e => Assert.Equal("PIP0503", e.Code));
        Assert.Equal(
            [text.IndexOf("tags: List<string>", StringComparison.Ordinal), text.IndexOf("List<string> {", StringComparison.Ordinal),
             text.IndexOf("activity picked", StringComparison.Ordinal), text.IndexOf("flow.Signal", StringComparison.Ordinal)],
            errors.Select(e => e.Span.Start));
        Assert.StartsWith("Pack's input 'tags' holds a List<string>, which can't be saved with it and read back: it isn't data.", errors[0].Message);
        Assert.StartsWith("Pack's result holds a List<string>, which can't be saved and read back: it isn't data.", errors[1].Message);
        Assert.StartsWith("This activity's result holds a List<string>, which Pack's history can't save and replay: it isn't data.", errors[2].Message);
        Assert.StartsWith("This signal holds a List<string>, which Pack's history can't save and replay: it isn't data.", errors[3].Message);
    }
}
