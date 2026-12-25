using System.Runtime.CompilerServices;
using Piper.Text;

namespace Piper.Tests;

/// <summary>
/// The remote actors plugin (plugins/Piper.Plugins.Actors.Remote): what it checks, and actors talking over the network.
/// samples/remote-actors runs too. The plugin and its packages are loaded through that sample's piper.json, as the
/// CLI would load them.
/// </summary>
public class RemoteActorPluginTests
{
    private static readonly Lazy<LoadedProject> Project = new(() =>
    {
        var (project, errors) = LoadedProject.Load(SampleDirectory());
        Assert.True(errors.IsEmpty, string.Join("\n", errors.Select(e => e.Format())));
        return project!;
    });

    private static string SampleDirectory([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "samples", "remote-actors"));

    private static CompilationResult Compile(string text) =>
        Compilation.Compile([new SourceText(text, "main.piper")],
            new CompilationOptions { Plugins = Project.Value.Plugins, References = Project.Value.References });

    private const string Node = """
        using System.Threading.Tasks;
        using Piper.Actors.Remote;

        async fn StartNode() => Task<ActorSystem> {
            let system = await PiperNode.StartAsync("127.0.0.1", 0);
            system
        }

        """;

    [Fact]
    public void Actors_on_two_nodes_talk_over_the_network()
    {
        var result = Compile(Node + """
            actor Counter(start: int) {
                mut count = start;
                on Increment(by: int) { count += by; }
                on Reset() { count = 0; }
                on Get() => int { count }
                on Fail() => int { throw System.ArgumentException("no") }
            }
            async fn Main() {
                let host = await StartNode();
                let client = await StartNode();
                Counter.Spawn(host, "counter", 10);
                let counter = Counter.Connect(client, host.Address, "counter");
                counter.Increment(5);
                PrintLine(await counter.Get());
                counter.Reset();
                PrintLine(await counter.Get());
                try {
                    await counter.Fail();
                } catch (e: System.InvalidOperationException) {
                    PrintLine($"fault: {e.Message}");
                }
                await counter.Stop();
                await client.StopAsync();
                await host.StopAsync();
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Empty(result.Diagnostics);
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("15\n0\nfault: no\n", run.Output.Replace("\r\n", "\n"));
    }

    /// <summary>
    /// A node stopping just as its connection to another fails, which is no error. The gap is too short to meet by chance:
    /// .NET says an exception is on its way (FirstChanceException) before it looks for a catch, so the node is stopped
    /// there, once the failure has reached the loop that sends (PumpAsync).
    /// </summary>
    [Fact]
    public void A_node_stopping_as_a_connection_fails_stops_without_an_error()
    {
        var result = Compile("using System;\nusing System.Runtime.ExceptionServices;\n" + Node + """
            actor Echo() {
                on Hear(text: string) { PrintLine(text); }
            }

            async fn Main() {
                let node = await StartNode();
                let stopping = TaskCompletionSource<Task>();
                let failing: EventHandler<FirstChanceExceptionEventArgs> = (_, e) => {
                    // Port 1, where nothing listens: not another test's failure, as the event is the whole process's.
                    if e.Exception is _: System.Net.Http.HttpRequestException && e.Exception.Message.Contains("127.0.0.1:1)")
                        && Environment.StackTrace.Contains("PumpAsync") && !stopping.Task.IsCompleted {
                        stopping.SetResult(node.StopAsync());
                    }
                };
                AppDomain.CurrentDomain.FirstChanceException += failing;
                Echo.Connect(node, "127.0.0.1:1", "echo").Hear("hi");
                let stopped = await stopping.Task.WaitAsync(TimeSpan.FromSeconds(30));
                AppDomain.CurrentDomain.FirstChanceException -= failing;
                await stopped;
                PrintLine("stopped");
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("stopped\n", run.Output.Replace("\r\n", "\n"));
    }

    /// <summary>
    /// A cluster in one process (Piper.Actors.Remote's PiperCluster), with faults injected: a node cut off, two split
    /// from each other, messages dropped one way, a slow node, a stopped one, one added; and healed again. Each ask
    /// goes from one node to another's counter, in memory or over HTTP/2 on loopback ports; one that can't get through
    /// times out.
    /// </summary>
    [Theory]
    [InlineData("StartAsync")]
    [InlineData("StartOverNetworkAsync")]
    public void A_cluster_in_one_process_takes_injected_faults(string start)
    {
        var result = Compile($$"""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading.Tasks;
            using Piper.Actors.Remote;

            actor Counter(node: int) {
                mut count = 0;
                on Add() => string { count += 1; $"node {node}: {count}" }
            }

            /// Asks node `to`'s counter from node `from`. An ask the faults should stop waits a second; one that should get
            /// through waits ten, so a busy machine (a CI runner's) can't make it time out. Either way the output shows
            /// what happened.
            async fn Ask(cluster: PiperCluster, from: int, to: int, through: bool) => Task<string> {
                let wait = if through { TimeSpan.FromSeconds(10) } else { TimeSpan.FromSeconds(1) };
                try {
                    return await Counter.Connect(cluster[from], cluster.Addresses[to], "counter").WithTimeout(wait).Add();
                } catch (_: TimeoutException) {
                    return $"node {to}: timed out";
                }
            }

            async fn Line(cluster: PiperCluster, asks: List<(int, int, bool)>) => Task<string> {
                mut answers: List<string> = [];
                for (from, to, through) in asks {
                    answers.Add($"{from}->{await Ask(cluster, from, to, through)}");
                }
                string.Join(", ", answers)
            }

            async fn Main() {
                mut started = 0;
                // The faults are on plain asks, not the cluster's membership: a node isolated longer than the cluster's
                // one second (several timeouts, on a slow machine) would be found down, failing asks to it after it's
                // healed. So the cluster here finds no node down for a minute.
                let cluster = await PiperCluster.{{start}}(3, node => {
                    Counter.Spawn(node, "counter", started);
                    started += 1;
                }, ClusterOptions(TimeSpan.FromMilliseconds(100), TimeSpan.FromMinutes(1)));
                PrintLine(await Line(cluster, [(0, 1, true), (1, 2, true), (2, 0, true)]));
                cluster.Isolate(1);
                PrintLine(await Line(cluster, [(0, 1, false), (2, 1, false), (1, 0, false), (1, 1, true), (0, 2, true)]));
                cluster.Heal();
                cluster.Partition(0, 2);
                PrintLine(await Line(cluster, [(0, 2, false), (2, 0, false), (1, 2, true)]));
                cluster.Heal();
                cluster.Drop(0, 1);
                PrintLine(await Line(cluster, [(0, 1, false), (1, 0, true)]));
                cluster.Heal();
                cluster.Slow(2, TimeSpan.FromSeconds(2));       // longer than an ask waits
                PrintLine(await Line(cluster, [(0, 2, false)]));
                cluster.Heal();
                await cluster.StopAsync(2);
                let added = await cluster.AddNodeAsync();
                PrintLine(await Line(cluster, [(0, 2, false), (0, 3, true)]));
                PrintLine(cluster.Nodes.Count);
                await cluster.StopAsync();
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal(
            "0->node 1: 1, 1->node 2: 1, 2->node 0: 1\n" +
            "0->node 1: timed out, 2->node 1: timed out, 1->node 0: timed out, 1->node 1: 2, 0->node 2: 2\n" +
            "0->node 2: timed out, 2->node 0: timed out, 1->node 2: 3\n" +
            "0->node 1: timed out, 1->node 0: 2\n" +
            "0->node 2: timed out\n" +
            "0->node 2: timed out, 0->node 3: 1\n" +
            "4\n",
            run.Output.Replace("\r\n", "\n"));
    }

    /// <summary>
    /// A node is found down while others' asks are being sent and answered all the while: the ask waiting on it fails
    /// then, not at its timeout, and the finder's heartbeat goes on (stopping the cluster would throw what ended it).
    /// </summary>
    [Fact]
    public void An_ask_fails_as_its_node_is_found_down_however_busy_the_asker_is()
    {
        var result = Compile("""
            using System;
            using System.Linq;
            using System.Threading.Tasks;
            using Piper.Actors.Remote;

            record Ask(wait: bool);

            async fn Main() {
                let release = TaskCompletionSource();
                let cluster = await PiperCluster.StartAsync(3, node => {
                    node.Spawn<Ask>("echo", async context => {
                        if context.Message is ask: Ask && ask.wait { await release.Task; }
                        context.Respond<int>(1);
                    });
                });
                mut busy = true;
                let asking = Enumerable.Range(0, 32).Select(async _ => {
                    while busy {
                        try {
                            await cluster[0].RequestAsync<Ask, int>(ActorRef(cluster.Addresses[1], "echo"), Ask(false), TimeSpan.FromSeconds(5));
                        } catch (_: TimeoutException) {
                        }
                    }
                }).ToList();
                let waiting = cluster[0].RequestAsync<Ask, int>(ActorRef(cluster.Addresses[2], "echo"), Ask(true), TimeSpan.FromSeconds(30));
                await Task.Delay(200);
                cluster.Isolate(2);
                try {
                    PrintLine(await waiting);
                } catch (e: TimeoutException) {
                    PrintLine(e.GetType().Name);
                }
                // Waited for: with this one so busy, a slow machine can have a node seem down, or back, for a moment.
                let deadline = DateTime.UtcNow.AddSeconds(20);
                while cluster[0].Cluster.Members.Count != 2 && DateTime.UtcNow < deadline { await Task.Delay(20); }
                PrintLine(cluster[0].Cluster.Members.Count);
                busy = false;
                await Task.WhenAll(asking);
                release.SetResult();
                await cluster.StopAsync();
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("NodeDownException\n2\n", run.Output.Replace("\r\n", "\n"));
    }

    /// <summary>
    /// A heartbeat that fails is reported, and the next goes ahead: a node whose heartbeat ended would never find another
    /// down. Here a transport throws, which none should, as a node passes on tells it held for actors another now owns.
    /// </summary>
    [Fact]
    public void A_heartbeat_that_fails_doesnt_end_the_nodes_heartbeat()
    {
        var result = Compile("""
            using System;
            using System.Threading.Tasks;
            using Piper.Actors.Remote;

            record Note(n: int);

            /// In memory, but throwing while it's broken.
            class Breakable: IActorTransport {
                let inner = MemoryActorTransport();
                public mut broken = false;
                public mut threw = 0;
                public mut sent = 0;
                fn StartAsync(receive: Action<ReadOnlyMemory<byte>>) => Task<string> = inner.StartAsync(receive);
                fn Send(address: string, frame: ReadOnlyMemory<byte>) {
                    if broken { threw += 1; throw InvalidOperationException("the transport is broken"); }
                    sent += 1;
                    inner.Send(address, frame);
                }
                fn DisposeAsync() => ValueTask = inner.DisposeAsync();
            }

            async fn Until(holds: () => bool) => Task<bool> {
                let deadline = DateTime.UtcNow.AddSeconds(30);
                while !holds() && DateTime.UtcNow < deadline { await Task.Delay(20); }
                holds()
            }

            async fn Main() {
                let options = ClusterOptions(TimeSpan.FromMilliseconds(50), TimeSpan.FromMinutes(1));
                let transport = Breakable();
                let a = await ActorSystem.StartAsync(transport);
                await Cluster.JoinAsync(a, MemoryClusterMembership(), "heartbeat", options);
                // Held, as nothing here hosts them; about half are the other node's once it joins.
                for n in 0..<400 { a.Send(ActorRef.InCluster("Tally", $"{n}"), Note(n)); }
                transport.broken = true;
                let b = await PiperNode.StartInMemoryAsync();
                await Cluster.JoinAsync(b, MemoryClusterMembership(), "heartbeat", options);
                PrintLine(await Until(() => transport.threw > 20));
                transport.broken = false;
                await b.StopAsync();
                // Only its heartbeat has anything to send now: pings to the node that left, until it forgets it.
                let sent = transport.sent;
                PrintLine(await Until(() => transport.sent > sent + 3));
                await a.StopAsync();
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("True\nTrue\n", run.Output.Replace("\r\n", "\n"));
    }

    /// <summary>A remote actor's own functions, shared by its handlers, as a local actor's are.</summary>
    [Fact]
    public void A_remote_actor_can_have_functions_its_handlers_share()
    {
        var result = Compile(Node + """
            actor Ledger(limit: int) {
                mut balance = 0;
                fn Fits(amount: int) => bool = balance + amount <= limit;
                fn Move(amount: int) { balance += amount; }
                on Deposit(amount: int) => bool { if Fits(amount) { Move(amount); true } else { false } }
                on Balance() => int { balance }
            }
            async fn Main() {
                let host = await StartNode();
                let ledger = Ledger.Spawn(host, "ledger", 100);
                PrintLine(await ledger.Deposit(70));
                PrintLine(await ledger.Deposit(50));
                PrintLine(await ledger.Balance());
                await ledger.Stop();
                await host.StopAsync();
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Empty(result.Diagnostics);
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("True\nFalse\n70\n", run.Output.Replace("\r\n", "\n"));
    }

    [Fact]
    public void A_slow_ask_times_out_and_a_missing_actor_fails_at_once()
    {
        var result = Compile(Node + """
            actor Slow { on Get() => int { await Task.Delay(5000); 1 } }
            async fn Main() {
                let host = await StartNode();
                let client = await StartNode();
                Slow.Spawn(host, "slow");
                let slow = Slow.Connect(client, host.Address, "slow").WithTimeout(System.TimeSpan.FromMilliseconds(300));
                try {
                    await slow.Get();
                } catch (e: System.TimeoutException) {
                    PrintLine("timed out");
                }
                try {
                    await Slow.Connect(client, host.Address, "nobody").Get();
                } catch (e: DeadLetterException) {
                    PrintLine("no such actor");
                }
                await client.StopAsync();
                await host.StopAsync();
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("timed out\nno such actor\n", run.Output.Replace("\r\n", "\n"));
    }

    /// <summary>
    /// An ask's failure policies, on its handler: applied where it's asked, so a caller on another node retries, stops
    /// waiting, or is refused at once by an open circuit or a full bulkhead.
    /// </summary>
    [Fact]
    public void An_ask_takes_failure_policies_where_its_asked()
    {
        var result = Compile(Node + """
            actor Flaky {
                mut calls = 0;
                [Retry(3)] on Get() => int {
                    calls += 1;
                    if calls < 3 { throw System.ArgumentException("not yet"); }
                    calls
                }
                [Retry(2)] on Never() => int { throw System.ArgumentException("never") }
                [CircuitBreaker(2, 60s)] on Broken() => int { throw System.ArgumentException("broken") }
                [Bulkhead(1)] on Hold() => int { await Task.Delay(2000); 1 }
            }
            actor Slow { [Timeout(200ms)] on Get() => int { await Task.Delay(5000); 1 } }

            async fn Try(ask: () => Task<int>) => Task<string> {
                try {
                    return $"{await ask()}";
                } catch (e: System.Exception) {
                    return $"{e.GetType().Name}: {e.Message}";
                }
            }

            async fn Main() {
                let host = await StartNode();
                let client = await StartNode();
                Flaky.Spawn(host, "flaky");
                Slow.Spawn(host, "slow");
                let flaky = Flaky.Connect(client, host.Address, "flaky");
                PrintLine(await Try(() => flaky.Get()));
                PrintLine(await Try(() => flaky.Never()));
                PrintLine(await Try(() => flaky.Broken()));
                PrintLine(await Try(() => flaky.Broken()));
                PrintLine(await Try(() => flaky.Broken()));
                let both = await Task.WhenAll(Try(() => flaky.Hold()), Try(() => flaky.Hold()));
                PrintLine(string.Join(", ", both));
                PrintLine(await Try(() => Slow.Connect(client, host.Address, "slow").Get()));
                await client.StopAsync();
                await host.StopAsync();
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Empty(result.Diagnostics);
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal(
            "3\n" +
            "InvalidOperationException: never\n" +
            "InvalidOperationException: broken\n" +
            "InvalidOperationException: broken\n" +
            "CircuitOpenException: Flaky.Broken is failing, so it isn't being called for now; try again in … s.\n" +
            "1, BulkheadFullException: Flaky.Hold is full: 1 running, the most it allows.\n" +
            "TimeoutException: Slow.Get took more than 200 ms.\n",
            // However many of the 60 seconds are left by then.
            System.Text.RegularExpressions.Regex.Replace(run.Output.Replace("\r\n", "\n"), @"try again in \d+ s", "try again in … s"));
    }

    [Fact]
    public void An_asks_policies_are_checked()
    {
        var diagnostics = Compile("""
            actor A {
                [Retry(3)] on Note(text: string) { }
                [Cache] on Get() => int { 1 }
                [Timeout(1s)] [Timeout(2s)] on Twice() => int { 2 }
                [CircuitBreaker(5)] on Half() => int { 3 }
            }
            fn Main() {}
            """).Diagnostics.Select(d => d.Message).ToList();
        Assert.True(diagnostics.Count == 4, string.Join("\n", diagnostics));
        Assert.Collection(diagnostics,
            d => Assert.StartsWith("'Note' is a tell, which its sender doesn't wait for, so Retry has nothing to apply to.", d),
            d => Assert.StartsWith("A handler takes only failure policies, for its asks: Retry, Timeout, CircuitBreaker or Bulkhead, not 'Cache'.", d),
            d => Assert.StartsWith("'Twice' already has a Timeout.", d),
            d => Assert.StartsWith("CircuitBreaker on A.Half takes [CircuitBreaker(5, 30s)].", d));
    }

    [Fact]
    public void Spawns_own_parameter_names_are_reserved()
    {
        var text = "actor A(name: string) { on Get() => string { name } }\nfn Main() {}";
        var error = Assert.Single(Compile(text).Diagnostics);
        Assert.Equal("PIP0503", error.Code);
        Assert.Contains("'Spawn' takes 'name' itself", error.Message);
    }

    [Fact]
    public void Messages_that_cant_be_sent_as_data_are_errors()
    {
        var text = """
            using System.Collections.Generic;
            trait Shape { fn Area() => double; }
            record Point(x: int, y: int);
            actor Other { on Ping() { } }
            actor Mailbox {
                on Lines(items: List<string>) { }
                on Draw(shape: Shape) { }
                on Forward(to: Other) { }
                on Move(to: Point, at: System.DateTime) { }
            }
            fn Main() {}
            """;
        var result = Compile(text);
        Assert.False(result.Success);
        Assert.All(result.Diagnostics, d => Assert.Equal(("PIP0503", Diagnostics.DiagnosticSeverity.Error), (d.Code, d.Severity)));
        Assert.Contains("'items' holds a List<string>, which can't be sent to another process as data", result.Diagnostics[0].Message);
        Assert.Equal(
            [text.IndexOf("items:", StringComparison.Ordinal), text.IndexOf("shape:", StringComparison.Ordinal), text.IndexOf("to: Other", StringComparison.Ordinal)],
            result.Diagnostics.Select(d => d.Span.Start));
    }

    /// <summary>
    /// One request is one trace across nodes: the caller's trace context goes in each message's headers, and each
    /// handler runs in a span continuing it (kind Server for an ask, Consumer for a tell), so the client's request,
    /// Front on node A and Back on node B share a trace, each the parent of the next. Each handler is timed too.
    /// </summary>
    [Fact]
    public void A_request_through_actors_on_several_nodes_is_one_trace()
    {
        var spans = new System.Collections.Concurrent.ConcurrentQueue<System.Diagnostics.Activity>();
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name is "Piper.Actors" or "TraceTest",
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) => System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue,
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);
        var timed = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var meters = new System.Diagnostics.Metrics.MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == "Piper.Actors")
                    l.EnableMeasurementEvents(instrument);
            },
        };
        meters.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
            timed.Enqueue($"{instrument.Name} {tags.ToArray().FirstOrDefault(t => t.Key == "actor.name").Value}"));
        var depths = new System.Collections.Concurrent.ConcurrentDictionary<string, long>();
        meters.SetMeasurementEventCallback<long>((instrument, change, tags, _) =>
            depths.AddOrUpdate($"{instrument.Name} {tags.ToArray().FirstOrDefault(t => t.Key == "actor.name").Value}", change, (_, total) => total + change));
        meters.Start();

        var result = Compile(Node + """
            fn Trace() => string = match System.Diagnostics.Activity.Current {
                Some(span) => $"{span.TraceId} {span.ParentSpanId} {span.SpanId}",
                None => "none",
            };
            actor Back {
                on Where() => string { Trace() }
                on Note(text: string) { Noted.done.SetResult(); }
            }
            /// Set as the tell is handled, which nothing else waits for.
            class Noted { public static let done = TaskCompletionSource(); }
            actor Front(back: Back) {
                on Where() => string { back.Note("seen"); $"{Trace()}|{await back.Where()}" }
            }
            async fn Main() {
                let a = await StartNode();
                let b = await StartNode();
                let client = await StartNode();
                Back.Spawn(b, "back");
                Front.Spawn(a, "front", Back.Connect(a, b.Address, "back"));
                let front = Front.Connect(client, a.Address, "front");
                using let root = System.Diagnostics.ActivitySource("TraceTest").StartActivity("request");
                PrintLine($"{Trace()}|{await front.Where()}");
                // Within a trace an ask is sent with its headers, and still fails at once for an actor that isn't there.
                try {
                    await Back.Connect(client, b.Address, "nobody").Where();
                } catch (e: DeadLetterException) {
                    PrintLine("no such actor");
                }
                // Within a trace an ask is sent with its headers, and still fails at once for an actor that isn't there.
                try {
                    await Back.Connect(client, b.Address, "nobody").Where();
                } catch (e: DeadLetterException) {
                    PrintLine("no such actor");
                }
                await Noted.done.Task;
                await client.StopAsync();
                await a.StopAsync();
                await b.StopAsync();
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors));

        // "trace parent span" for the client, Front and Back, in that order.
        var lines = run.Output.Replace("\r\n", "\n").Trim().Split('\n');
        Assert.Equal("no such actor", lines[1]);
        var hops = lines[0].Split('|').Select(hop => hop.Split(' ')).ToArray();
        Assert.Equal(3, hops.Length);
        Assert.All(hops, hop => Assert.Equal(hops[0][0], hop[0]));

        // Each ask is a span of its own (Client) between the asker's and the handler's.
        var ours = spans.Where(s => s.TraceId.ToHexString() == hops[0][0] && s.Source.Name == "Piper.Actors").ToList();
        var askFront = Assert.Single(ours, s => s.DisplayName == "Front.Where ask");
        Assert.Equal(System.Diagnostics.ActivityKind.Client, askFront.Kind);
        Assert.Equal(hops[0][2], askFront.ParentSpanId.ToHexString());
        Assert.Equal(askFront.SpanId.ToHexString(), hops[1][1]);
        var askBack = Assert.Single(ours, s => s.DisplayName == "Back.Where ask" && s.Status != System.Diagnostics.ActivityStatusCode.Error);
        Assert.Equal(hops[1][2], askBack.ParentSpanId.ToHexString());
        Assert.Equal(askBack.SpanId.ToHexString(), hops[2][1]);

        Assert.Contains(ours, s => s.DisplayName == "Front.Where" && s.Kind == System.Diagnostics.ActivityKind.Server && (string?)s.GetTagItem("actor.name") == "Front");
        Assert.Contains(ours, s => s.DisplayName == "Back.Where" && s.Kind == System.Diagnostics.ActivityKind.Server);
        // A tell is sent in a Producer span, which its handler's (Consumer) continues.
        var send = Assert.Single(ours, s => s.DisplayName == "Back.Note send");
        Assert.Equal(System.Diagnostics.ActivityKind.Producer, send.Kind);
        Assert.Equal("back", (string?)send.GetTagItem("actor.id"));
        Assert.Contains(ours, s => s.DisplayName == "Back.Note" && s.Kind == System.Diagnostics.ActivityKind.Consumer && s.ParentSpanId == send.SpanId);
        // An ask of an actor that isn't there fails, and its span says so.
        Assert.Contains(ours, s => s.DisplayName == "Back.Where ask" && s.Status == System.Diagnostics.ActivityStatusCode.Error);
        Assert.Contains("piper.actor.handler.duration Front", timed);
        Assert.Contains("piper.actor.handler.duration Back", timed);
        // Every message put in a mailbox was taken out.
        Assert.Equal(0, depths["piper.actor.mailbox.depth Back"]);
        Assert.Equal(0, depths["piper.actor.mailbox.depth Front"]);
    }

    /// <summary>
    /// Failure policies across nodes: a remote actor with `rollback` changes nothing when a handler throws (its caller
    /// still gets the error); one with `stop` is stopped, so a later ask fails at once with a dead letter.
    /// </summary>
    [Fact]
    public void A_remote_actors_failure_policy_applies_across_nodes()
    {
        var result = Compile(Node + """
            actor Shelf {
                mut count = 0;
                on failure rollback;
                on Take(n: int) => int {
                    count -= n;
                    if count < 0 { throw System.InvalidOperationException("not enough"); }
                    count
                }
                on Put(n: int) => int { count += n; count }
            }
            actor Fuse {
                on failure stop;
                on Check(ok: bool) => string { if !ok { throw System.InvalidOperationException("blown"); } "fine" }
            }
            async fn Main() {
                let host = await StartNode();
                let client = await StartNode();
                Shelf.Spawn(host, "shelf");
                Fuse.Spawn(host, "fuse");
                let shelf = Shelf.Connect(client, host.Address, "shelf");
                PrintLine(await shelf.Put(3));
                try { await shelf.Take(5); } catch (e: System.InvalidOperationException) { PrintLine(e.Message); }
                PrintLine(await shelf.Take(1));

                let fuse = Fuse.Connect(client, host.Address, "fuse");
                PrintLine(await fuse.Check(true));
                try { await fuse.Check(false); } catch (e: System.InvalidOperationException) { PrintLine(e.Message); }
                // It stops just after it answers, so asks may still reach it for a moment.
                mut stopped = false;
                for _ in 0..<1000 {
                    if stopped { break; }
                    try { await fuse.Check(true); await Task.Delay(20); } catch (e: DeadLetterException) { stopped = true; }
                }
                PrintLine(if stopped { "stopped" } else { "still there" });
                await client.StopAsync();
                await host.StopAsync();
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Empty(result.Diagnostics);
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("3\nnot enough\n2\nfine\nblown\nstopped\n", run.Output.Replace("\r\n", "\n"));
    }

    /// <summary>
    /// A persisted remote actor keeps its state through its events: stopped on one node and spawned again on another
    /// (as a pod restarting does), it replays them as it starts and carries on where it was. A handler that
    /// throws saves none of its events.
    /// </summary>
    [Fact]
    public void A_persisted_remote_actor_comes_back_with_its_state()
    {
        var result = Compile(Node + """
            actor Tally(id: string) persisted by id {
                mut total = 0;
                event Added(amount: int) { total += amount; }
                on Add(amount: int) => int {
                    emit Added(amount);
                    if amount < 0 { throw System.InvalidOperationException("negative"); }
                    total
                }
                on Total() => int { total }
            }

            async fn Main() {
                let store = Piper.Runtime.MemoryEventStore();
                let first = await StartNode();
                let second = await StartNode();
                let client = await StartNode();

                let here = Tally.Spawn(first, "tally", store, "visits");
                let tally = Tally.Connect(client, first.Address, "tally");
                PrintLine(await tally.Add(3));
                PrintLine(await tally.Add(4));
                try { await tally.Add(-100); } catch (e: System.InvalidOperationException) { PrintLine(e.Message); }
                await here.Stop();

                Tally.Spawn(second, "tally", store, "visits");
                PrintLine(await Tally.Connect(client, second.Address, "tally").Total());
                await client.StopAsync();
                await first.StopAsync();
                await second.StopAsync();
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Empty(result.Diagnostics);
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("3\n7\nnegative\n7\n", run.Output.Replace("\r\n", "\n"));
    }

    /// <summary>
    /// The same versions and upgrades as in one process: an event saved as an older version is upgraded as a remote
    /// actor replays it, and its new events are saved with their version.
    /// </summary>
    [Fact]
    public void A_persisted_remote_actor_upgrades_events_saved_as_older_versions()
    {
        var result = Compile(Node + """
            actor Tally(id: string) persisted by id {
                mut total = 0;
                event Added version 2 (pence: int) { total += pence; }
                upgrade Added version 1 (pounds: int) => Added(pounds * 100);
                on Add(pence: int) => int { emit Added(pence); total }
            }

            async fn Main() {
                let store = Piper.Runtime.MemoryEventStore();
                await store.AppendAsync("Tally/visits", 0, ["{\"kind\":\"Added\",\"pounds\":2}"]);
                let node = await StartNode();
                Tally.Spawn(node, "tally", store, "visits");
                PrintLine(await Tally.Connect(node, node.Address, "tally").Add(5));
                PrintLine(System.Linq.Enumerable.Last(await store.LoadAsync("Tally/visits")));
                await node.StopAsync();
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Empty(result.Diagnostics);
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("205\n{\"kind\":\"Added\",\"pence\":5,\"$version\":2}\n", run.Output.Replace("\r\n", "\n"));
    }

    /// <summary>
    /// The proto-actor plugin's transport: the same actors, with Proto.Actor's remoting carrying their messages. Asks,
    /// faults and dead letters behave as on the built-in transport, and the plugin registers <c>proto</c> beside
    /// <c>http</c> and <c>memory</c>, so configuration can choose it.
    /// </summary>
    [Fact]
    public void Actors_can_talk_over_proto_actors_remoting_instead()
    {
        var folder = Directory.CreateTempSubdirectory("piper-proto-actor").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, PiperProject.FileName), """{ "plugins": ["remote-actors", "proto-actor"] }""");
            var (project, errors) = LoadedProject.Load(folder);
            Assert.True(errors.IsEmpty, string.Join("\n", errors.Select(e => e.Format())));
            var result = Compilation.Compile([new SourceText("""
                using System.Threading.Tasks;
                using Piper.Actors.Remote;
                using Piper.Actors.Proto;
                using Piper.Runtime;

                actor Counter(start: int) {
                    mut count = start;
                    on Increment(by: int) { count += by; }
                    on Get() => int { count }
                    on Fail() => Result<int, string> { throw System.ArgumentException("no") }
                }
                async fn Main() {
                    let host = await PiperNode.StartAsync(ProtoActorTransport("127.0.0.1", 0));
                    let client = await PiperNode.StartAsync(ProtoActorTransport("127.0.0.1", 0));
                    Counter.Spawn(host, "counter", 10);
                    let counter = Counter.Connect(client, host.Address, "counter");
                    counter.Increment(5);
                    PrintLine(await counter.Get());
                    try { await counter.Fail(); } catch (e: System.InvalidOperationException) { PrintLine($"fault: {e.Message}"); }
                    try { await Counter.Connect(client, host.Address, "nobody").Get(); } catch (e: DeadLetterException) { PrintLine("no such actor"); }
                    PrintLine(string.Join(", ", PiperProviders.Names<IActorTransport>()));
                    await client.StopAsync();
                    await host.StopAsync();
                }
                """, "main.piper")], new CompilationOptions { Plugins = project!.Plugins, References = project.References });
            Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
            var run = Runner.Run(result.Files, references: result.References);
            Assert.True(run.Success, string.Join("\n", run.Errors));
            Assert.Equal("15\nfault: no\nno such actor\nhttp, memory, proto\n", run.Output.Replace("\r\n", "\n"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
    /// Replies of every kind cross the network as their declared types: Option, Result (both ways), enums, records with
    /// immutable collections, and tuples.
    /// </summary>
    [Fact]
    public void Answers_of_every_kind_cross_the_network()
    {
        var result = Compile(Node + """
            record Line(sku: string, quantity: int);
            enum Refusal { TooMany(asked: int), Unknown }
            actor Shop {
                on Find(sku: string) => string? { if sku == "tea" { Some("Earl Grey") } else { None } }
                on Reserve(quantity: int) => Result<Line, Refusal> { if quantity > 3 { Err(Refusal.TooMany(quantity)) } else { Ok(Line("tea", quantity)) } }
                on Lines() => System.Collections.Immutable.ImmutableList<Line> { System.Collections.Immutable.ImmutableList.Create(Line("tea", 1), Line("cake", 2)) }
                on Pair() => (string, int) { ("tea", 2) }
                on Status(open: bool) => Refusal { if open { Refusal.Unknown } else { Refusal.TooMany(0) } }
            }
            async fn Main() {
                let host = await StartNode();
                let client = await StartNode();
                Shop.Spawn(host, "shop");
                let shop = Shop.Connect(client, host.Address, "shop");
                PrintLine(await shop.Find("tea"));
                PrintLine(await shop.Find("cheese"));
                PrintLine(await shop.Reserve(2));
                PrintLine(await shop.Reserve(9));
                PrintLine(string.Join(", ", await shop.Lines()));
                PrintLine(await shop.Pair());
                PrintLine(await shop.Status(true));
                PrintLine(await shop.Status(false));
                await client.StopAsync();
                await host.StopAsync();
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal(
            "Some(Earl Grey)\nNone\nOk(Line { sku = tea, quantity = 2 })\nErr(TooMany { asked = 9 })\n" +
            "Line { sku = tea, quantity = 1 }, Line { sku = cake, quantity = 2 }\n(tea, 2)\nUnknown\nTooMany { asked = 0 }\n",
            run.Output.Replace("\r\n", "\n"));
    }

    private const string Tallies = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading.Tasks;
        using Piper.Actors.Remote;
        using Piper.Runtime;

        actor Tally(id: string) persisted by id {
            mut total = 0;
            event Added(amount: int) { total += amount; }
            on Add(amount: int) => int { emit Added(amount); total }
        }

        """;

    /// <summary>
    /// Actors in a cluster: asked from any node, each runs once, on the owner every node agrees on, and the actors are
    /// shared out. A node leaving hands its actors over; one crashing is found down and its actors start elsewhere; one
    /// joining takes its share. Persisted, they carry on from their events wherever they start. Simulated, over twenty
    /// seeds (twenty orders of messages, pings and timeouts), so it doesn't depend on how busy the machine is, and a
    /// failure names the seed that repeats it.
    /// </summary>
    [Fact]
    public void Actors_in_a_cluster_run_once_and_move_as_nodes_come_and_go()
    {
        var result = Compile(Tallies + """
            /// The nodes of a simulated cluster running `key`'s tally.
            fn Running(cluster: SimulatedCluster, key: string) => List<int> =
                [...Enumerable.Range(0, cluster.Count).Where(i => cluster.IsUp(i) && cluster[i].Cluster.Hosted("Tally").Contains(key))];

            async fn AddToAll(cluster: SimulatedCluster, from: int, keys: List<string>) => Task<List<int>> =
                [...await Task.WhenAll(keys.Select(key => Tally.InCluster(cluster[from], key).Add(1)))];

            fn Check(what: string, holds: bool) {
                if !holds { throw InvalidOperationException($"Not so: {what}"); }
            }

            async fn ComeAndGo(sim: PiperSimulation) {
                let store = MemoryEventStore();
                let cluster = await SimulatedCluster.StartAsync(sim, 3, node => {
                    Tally.HostInCluster(node.Cluster, (n, name, key) => Tally.Spawn(n, name, store, key));
                }, NetworkFaults.None);
                Check("the nodes agree", await cluster.SettleAsync());
                let keys = [...Enumerable.Range(0, 30).Select(i => $"key-{i}")];
                for from in 0..<3 {
                    await AddToAll(cluster, from, keys);
                }
                Check("each runs once", keys.All(key => Running(cluster, key).Count == 1));
                Check("every node picks the same owner",
                    keys.All(key => Enumerable.Range(0, 3).Select(i => cluster[i].Cluster.OwnerOf($"Tally/{key}")).Distinct().Count() == 1));
                Check("each runs on its owner", keys.All(key => cluster.Addresses[Running(cluster, key)[0]] == cluster[0].Cluster.OwnerOf($"Tally/{key}")));
                Check("they're shared out", Enumerable.Range(0, 3).All(i => cluster[i].Cluster.Hosted("Tally").Count > 0));

                // Node 1 leaves: its tallies stop, and start again on the others, from their events.
                await cluster.StopAsync(1);
                Check("the others see it gone", await cluster.SettleAsync());
                Check("they carry on from their events", (await AddToAll(cluster, 0, keys)).All(total => total == 4));
                Check("none is left on node 1", keys.All(key => Running(cluster, key).Count == 1 && Running(cluster, key)[0] != 1));

                // Node 2 crashes: once it's found down, its tallies start again on node 0.
                await cluster.CrashAsync(2);
                Check("node 0 finds it down", await cluster.WaitForMembersAsync(0, 1));
                Check("they carry on on node 0", (await AddToAll(cluster, 0, keys)).All(total => total == 5));

                // A node joins and takes its share.
                let joined = await cluster.AddNodeAsync();
                Check("it joins", await cluster.SettleAsync());
                Check("they carry on there too", (await AddToAll(cluster, joined, keys)).All(total => total == 6));
                Check("it takes its share", cluster[joined].Cluster.Hosted("Tally").Count > 0);
            }

            fn Main() {
                PiperSimulation.Explore(20, ComeAndGo, 1);
                PrintLine("held");
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("held\n", run.Output.Replace("\r\n", "\n"));
    }

    /// <summary>
    /// Tells sent while actors move (a node leaving, a node joining) aren't lost: one reaching a node that no longer owns
    /// its actor is passed on, one whose actor can't start yet is held until it can, and those left in a moving actor's
    /// mailbox go with it. Every tell is counted once. Simulated, over twenty seeds.
    /// </summary>
    [Fact]
    public void Tells_to_actors_that_are_moving_arent_lost()
    {
        var result = Compile("""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Collections.Concurrent;
            using System.Threading.Tasks;
            using Piper.Actors.Remote;
            using Piper.Runtime;

            /// What every copy of every counter has been told, wherever it ran.
            class Counts {
                let totals = ConcurrentDictionary<string, int>();
                fn Add(id: string, amount: int) { totals.AddOrUpdate(id, amount, (_, total) => total + amount); }
                fn Of(id: string) => int = totals.GetValueOrDefault(id);
            }

            /// Slow, so tells wait in its mailbox as it moves.
            actor Counter(id: string, counts: Counts) {
                on Note(amount: int) {
                    await Task.Delay(TimeSpan.FromMilliseconds(40));
                    counts.Add(id, amount);
                }
            }

            fn Check(what: string, holds: bool) {
                if !holds { throw InvalidOperationException($"Not so: {what}"); }
            }

            /// Tells each key twice a round from `from`, a few milliseconds apart, so tells are always on their way, and
            /// waiting in mailboxes, as actors move.
            async fn NoteAll(cluster: SimulatedCluster, sim: PiperSimulation, from: int, keys: List<string>, rounds: int) {
                for _ in 0..<rounds {
                    for key in keys {
                        Counter.InCluster(cluster[from], key).Note(1);
                        Counter.InCluster(cluster[from], key).Note(1);
                        await sim.Delay(TimeSpan.FromMilliseconds(5));
                    }
                }
            }

            async fn Moving(sim: PiperSimulation) {
                let counts = Counts();
                let cluster = await SimulatedCluster.StartAsync(sim, 3, node => {
                    Counter.HostInCluster(node.Cluster, (n, name, key) => Counter.Spawn(n, name, key, counts));
                }, NetworkFaults.None);
                Check("the nodes agree", await cluster.SettleAsync());
                let keys = [...Enumerable.Range(0, 20).Select(i => $"key-{i}")];

                // Node 1 leaves while node 0 tells every counter.
                mut telling = NoteAll(cluster, sim, 0, keys, 8);
                await sim.Delay(TimeSpan.FromMilliseconds(400));
                await cluster.StopAsync(1);
                await telling;
                Check("the others see it gone", await cluster.SettleAsync());

                // A node joins while node 2 tells them.
                telling = NoteAll(cluster, sim, 2, keys, 8);
                await sim.Delay(TimeSpan.FromMilliseconds(400));
                let joined = await cluster.AddNodeAsync();
                await telling;
                Check("it joins", await cluster.SettleAsync());

                // Held tells go at the next heartbeat at the latest, and each takes a moment to handle.
                await sim.Delay(TimeSpan.FromSeconds(10));
                let totals = [...keys.Select(key => counts.Of(key))];
                Check($"every tell counted once: {string.Join(", ", totals)}", totals.All(total => total == 32));
                Check("the joined node is up", cluster.IsUp(joined));
            }

            fn Main() {
                PiperSimulation.Explore(20, Moving, 1);
                PrintLine("held");
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("held\n", run.Output.Replace("\r\n", "\n"));
    }

    /// <summary>
    /// A singleton: started with no message sent, on one node, reached from any; handed over without overlapping when a
    /// node joins or leaves, even with a message still being handled; found elsewhere after a crash; and started again
    /// when it stops. Simulated, over thirty seeds.
    /// </summary>
    [Fact]
    public void A_singleton_runs_once_in_the_cluster_and_is_handed_over()
    {
        var result = Compile("""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading.Tasks;
            using Piper.Actors.Remote;
            using Piper.Runtime;

            class Seen { public mut working = 0; public mut overlapped = false; public mut started = 0; public mut moved = 0; }

            actor Scheduler(seen: Seen, at: string) {
                on Where() => string { at }
                on Work() {
                    seen.working += 1;
                    seen.started += 1;
                    await Task.Delay(TimeSpan.FromSeconds(3));
                    seen.working -= 1;
                }
            }

            fn Running(cluster: SimulatedCluster) => List<int> =
                [...Enumerable.Range(0, cluster.Count).Where(i => cluster.IsUp(i) && cluster[i].Cluster.Hosted("Scheduler").Count > 0)];

            fn Check(what: string, holds: bool) {
                if !holds { throw InvalidOperationException($"Not so: {what}"); }
            }

            async fn Settled(cluster: SimulatedCluster, sim: PiperSimulation, what: string) => Task {
                Check($"{what}: the nodes agree", await cluster.SettleAsync());
                await sim.Delay(TimeSpan.FromSeconds(6));
                let running = Running(cluster);
                Check($"{what}: one runs ({string.Join(",", running)})", running.Count == 1);
                let owner = cluster[running[0]].Cluster.OwnerOf("Scheduler/singleton");
                Check($"{what}: on its owner", cluster.Addresses[running[0]] == owner);
                for i in 0..<cluster.Count {
                    if cluster.IsUp(i) {
                        Check($"{what}: reached from {i}", await Scheduler.Singleton(cluster[i]).Where() == owner);
                    }
                }
            }

            async fn ComeAndGo(sim: PiperSimulation) => Task {
                let seen = Seen();
                let cluster = await SimulatedCluster.StartAsync(sim, 1, node => {
                    Scheduler.HostSingleton(node.Cluster, (n, name) => {
                        // A new one while the last is still handling a message would be two at once.
                        if seen.working > 0 { seen.overlapped = true; }
                        Scheduler.Spawn(n, name, seen, n.Address)
                    });
                }, NetworkFaults.None);
                await Settled(cluster, sim, "started");

                // Nodes join while it's handling a message, some becoming its owner.
                for i in 0..<5 {
                    let before = Running(cluster)[0];
                    Scheduler.Singleton(cluster[before]).Work();
                    await sim.Delay(TimeSpan.FromMilliseconds(300));
                    await cluster.AddNodeAsync();
                    await Settled(cluster, sim, $"joined {i}");
                    if Running(cluster)[0] != before { seen.moved += 1; }
                }

                // Its node leaves while it's handling a message.
                let leaving = Running(cluster)[0];
                Scheduler.Singleton(cluster[leaving]).Work();
                await sim.Delay(TimeSpan.FromMilliseconds(300));
                await cluster.StopAsync(leaving);
                await Settled(cluster, sim, "left");
                Check("it moved", seen.moved > 0);
                Check("never two at once", !seen.overlapped);
                Check($"messages were handled ({seen.started}, {seen.working} unfinished)", seen.started == 6 && seen.working == 0);

                // Its node crashes.
                await cluster.CrashAsync(Running(cluster)[0]);
                await Settled(cluster, sim, "crashed");

                // Stopped, it's started again.
                await Scheduler.Singleton(cluster[Running(cluster)[0]]).Stop();
                await Settled(cluster, sim, "stopped");
            }

            fn Main() {
                PiperSimulation.Explore(30, ComeAndGo, 1);
                PrintLine("held");
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("held\n", run.Output.Replace("\r\n", "\n"));
    }

    /// <summary>
    /// A split network: both sides think they own an actor. The majority's copy starts from the events and carries on;
    /// the cut-off node's copy is behind, so the store refuses its events and it stops. Healed, the actor is back on its
    /// owner, from everything that was saved. Simulated, so a slow machine can't have nodes seem down.
    /// </summary>
    [Fact]
    public void A_split_cluster_cant_write_an_actors_events_twice()
    {
        var result = Compile(Tallies + """
            async fn Split(sim: PiperSimulation) {
                let store = MemoryEventStore();
                let cluster = await SimulatedCluster.StartAsync(sim, 3, node => {
                    Tally.HostInCluster(node.Cluster, (n, name, key) => Tally.Spawn(n, name, store, key));
                }, NetworkFaults.None);
                await cluster.SettleAsync();
                let key = [...Enumerable.Range(0, 200).Select(i => $"key-{i}")].First(k => cluster[0].Cluster.OwnerOf($"Tally/{k}") == cluster.Addresses[2]);
                PrintLine(await Tally.InCluster(cluster[0], key).Add(1));

                cluster.Isolate(2);
                await cluster.WaitForMembersAsync(0, 2);
                await cluster.WaitForMembersAsync(2, 1);
                PrintLine(await Tally.InCluster(cluster[0], key).Add(10));
                try {
                    await Tally.InCluster(cluster[2], key).Add(100);
                } catch (e: InvalidOperationException) {
                    PrintLine(if e.Message.StartsWith("The events of") { "refused" } else { e.Message });
                }

                cluster.Heal();
                await cluster.WaitForMembersAsync(0, 3);
                await cluster.WaitForMembersAsync(2, 3);
                PrintLine(await Tally.InCluster(cluster[2], key).Add(1));
                PrintLine(Enumerable.Range(0, 3).Where(i => cluster[i].Cluster.Hosted("Tally").Contains(key)).SequenceEqual([2]));
            }

            fn Main() { PiperSimulation.Run(1, Split); }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("1\n11\nrefused\n12\nTrue\n", run.Output.Replace("\r\n", "\n"));
    }

    private const string Stock = """
        record Level(sku: string, onHand: int);
        enum Refusal { TooMany(asked: int), Unknown }
        actor Product(sku: string) {
            mut onHand = 0;
            on Receive(quantity: int) { onHand += quantity; }
            on Reserve(quantity: int) => Result<Level, Refusal> { if quantity > onHand { Err(Refusal.TooMany(quantity)) } else { onHand -= quantity; Ok(Level(sku, onHand)) } }
            on Count() => Level { Level(sku, onHand) }
        }
        fn Main() {}
        """;

    /// <summary>
    /// During a rolling update old and new nodes send each other messages, so an actor's messages are recorded in
    /// Name.shape.json beside it, and a change that breaks the nodes not yet updated is an error, as for an api.
    /// </summary>
    [Theory]
    [InlineData("on Receive(quantity: int) { onHand += quantity; }", "", "nothing answers Product.Receive any more")]
    [InlineData("on Receive(quantity: int)", "on Receive(quantity: int, from: string)", "Product.Receive now needs 'from' (string)")]
    [InlineData("on Count() => Level { Level(sku, onHand) }", "on Count() => int { onHand }", "Product.Count answers int, but callers built before read Level")]
    [InlineData("on Receive(quantity: int) { onHand += quantity; }", "on Receive(quantity: int) => int { onHand += quantity; onHand }",
        "Product.Receive answers int, but callers built before read nothing (a tell)")]
    [InlineData("record Level(sku: string, onHand: int);", "record Level(sku: string, count: int);", "Level's field 'onHand' is gone")]
    [InlineData("enum Refusal { TooMany(asked: int), Unknown }", "enum Refusal { TooMany(asked: int), Unknown, Frozen }", "Refusal has a new variant, Frozen")]
    public void A_breaking_change_to_an_actors_messages_is_an_error(string before, string after, string expected)
    {
        var folder = Directory.CreateTempSubdirectory("piper-actor-shape").FullName;
        try
        {
            CompilationResult CompileIn(string program, Plugins.WireShapeMode mode)
            {
                var path = Path.Combine(folder, "stock.piper");
                File.WriteAllText(path, program);
                return Compilation.Compile([new SourceText(program, path)],
                    new CompilationOptions { Plugins = Project.Value.Plugins, References = Project.Value.References, WireShapes = mode });
            }
            var shape = Path.Combine(folder, "Product.shape.json");
            var first = CompileIn(Stock, Plugins.WireShapeMode.Record);
            Assert.True(first.Success, string.Join("\n", first.FormattedDiagnostics));
            var recorded = File.ReadAllText(shape);
            Assert.Contains("\"Product.Reserve\"", recorded);
            Assert.Contains("\"output\": \"Result<Level, Refusal>\"", recorded);
            Assert.Contains("\"output\": \"nothing (a tell)\"", recorded);

            // A new handler, or a new optional value, is compatible.
            var grown = Stock.Replace("on Count()", "on Audit(note: string?) { }\n    on Count()");
            var compatible = CompileIn(grown, Plugins.WireShapeMode.Record);
            Assert.True(compatible.Success, string.Join("\n", compatible.FormattedDiagnostics));
            Assert.Contains("\"Product.Audit\"", File.ReadAllText(shape));
            File.WriteAllText(shape, recorded);

            var changed = Stock.Replace(before, after);
            Assert.NotEqual(Stock, changed);
            var result = CompileIn(changed, Plugins.WireShapeMode.Record);
            Assert.Contains(result.FormattedDiagnostics, d => d.Contains($"A breaking change to Product: {expected}"));
            Assert.Equal(recorded, File.ReadAllText(shape));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
