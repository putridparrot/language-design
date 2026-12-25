using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Piper.Plugins;
using Piper.Text;

namespace Piper.Tests;

/// <summary>
/// The aspects plugin (plugins/Piper.Plugins.Aspects): the decorators [Trace], [Timed], [Retry], [Timeout] and
/// [CircuitBreaker]. The plugin is
/// loaded from its build output, as a program's piper.json would load it.
/// </summary>
public class AspectsPluginTests
{
    private static readonly Lazy<ImmutableArray<IPiperPlugin>> Aspects = new(() =>
    {
        var (plugins, errors) = PluginLoader.Load(PluginsDirectory(), ["Piper.Plugins.Aspects/bin/plugin/Piper.Plugins.Aspects.dll"]);
        Assert.Empty(errors);
        return plugins;
    });

    private static string PluginsDirectory([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "plugins"));

    private static CompilationResult Compile(string text) =>
        Compilation.Compile([new SourceText(text, "main.piper")], new CompilationOptions { Plugins = Aspects.Value });

    private static string Run(string text)
    {
        var result = Compile(text);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Empty(result.Diagnostics);
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        return run.Output.Replace("\r\n", "\n");
    }

    [Fact]
    public void Trace_writes_the_call_and_the_return()
    {
        var output = Run("""
            using System;

            [Trace(Console.Out)]
            fn Add(a: int, b: int) => int = a + b;

            [Trace(Console.Out)]
            fn Hello() { PrintLine("hello"); }

            fn Main() {
                PrintLine(Add(1, 2));
                Hello();
            }
            """);
        Assert.Equal("→ Add(a = 1, b = 2)\n← Add\n3\n→ Hello()\nhello\n← Hello\n", output);
    }

    [Fact]
    public void Trace_sees_every_return()
    {
        var output = Run("""
            using System;

            [Trace(Console.Out)]
            fn Sign(n: int) => string {
                if n < 0 { return "negative"; }
                "not negative"
            }

            fn Main() {
                PrintLine(Sign(-1));
                PrintLine(Sign(1));
            }
            """);
        Assert.Equal("→ Sign(n = -1)\n← Sign\nnegative\n→ Sign(n = 1)\n← Sign\nnot negative\n", output);
    }

    [Fact]
    public void Timed_writes_how_long_a_call_took()
    {
        var output = Run("""
            using System;

            [Timed(Console.Out)]
            fn Work() => int = 42;

            fn Main() { PrintLine(Work()); }
            """);
        Assert.Matches(@"^Work took \d+(\.|,)\d ms\n42\n$", output);
    }

    [Fact]
    public void Retry_runs_the_body_again_until_it_succeeds()
    {
        var output = Run("""
            using System;

            class State { public static mut calls = 0; }

            [Retry(3)]
            fn Flaky() => string {
                State.calls += 1;
                PrintLine($"attempt {State.calls}");
                if State.calls < 3 { throw InvalidOperationException("not yet"); }
                "done"
            }

            fn Main() { PrintLine(Flaky()); }
            """);
        Assert.Equal("attempt 1\nattempt 2\nattempt 3\ndone\n", output);
    }

    [Fact]
    public void Retry_lets_the_last_attempts_exception_escape()
    {
        var output = Run("""
            using System;

            [Retry(2, 1)]
            fn Fails() {
                PrintLine("trying");
                throw InvalidOperationException("broken");
            }

            fn Main() {
                try { Fails(); } catch (e: InvalidOperationException) { PrintLine($"gave up: {e.Message}"); }
            }
            """);
        Assert.Equal("trying\ntrying\ngave up: broken\n", output);
    }

    [Fact]
    public void Retry_checks_preconditions_once_before_any_attempt()
    {
        var output = Run("""
            using System;

            [Retry(3)]
            fn Half(n: int) => int requires n % 2 == 0 {
                PrintLine("attempt");
                n / 2
            }

            fn Main() {
                try { Half(int.Parse("3")); } catch (e: ArgumentException) { PrintLine("precondition"); }
                PrintLine(Half(4));
            }
            """);
        Assert.Equal("precondition\nattempt\n2\n", output);
    }

    [Fact]
    public void Retry_works_on_async_functions()
    {
        var output = Run("""
            using System;
            using System.Threading.Tasks;

            class State { public static mut calls = 0; }

            [Retry(3, 1)]
            async fn Fetch() => Task<int> {
                State.calls += 1;
                await Task.Yield();
                if State.calls < 2 { throw InvalidOperationException("not yet"); }
                State.calls
            }

            async fn Main() { PrintLine(await Fetch()); }
            """);
        Assert.Equal("2\n", output);
    }

    [Fact]
    public void Retry_works_on_async_functions_without_a_value()
    {
        var output = Run("""
            using System;
            using System.Threading.Tasks;

            class State { public static mut calls = 0; }

            [Retry(3)]
            async fn Ping() => Task {
                State.calls += 1;
                await Task.Yield();
                if State.calls < 2 { throw InvalidOperationException("not yet"); }
                PrintLine("pong");
            }

            async fn Main() { await Ping(); }
            """);
        Assert.Equal("pong\n", output);
    }

    [Fact]
    public void Decorators_nest_with_the_first_written_outermost()
    {
        var output = Run("""
            using System;

            class State { public static mut calls = 0; }

            [Trace(Console.Out)]
            [Retry(2)]
            fn Flaky() => int {
                State.calls += 1;
                if State.calls < 2 { throw InvalidOperationException("not yet"); }
                State.calls
            }

            fn Main() { PrintLine(Flaky()); }
            """);
        // Traced once: the retries are inside the trace.
        Assert.Equal("→ Flaky()\n← Flaky\n2\n", output);
    }

    [Fact]
    public void Methods_can_be_decorated()
    {
        var output = Run("""
            using System;

            class Counter(start: int) {
                mut n = start;

                [Trace(Console.Out)]
                fn Add(by: int) => int {
                    n += by;
                    n
                }
            }

            record Point(x: int, y: int);

            extend Point {
                [Trace(Console.Out)]
                fn Sum() => int = this.x + this.y;
            }

            extend int {
                [Trace(Console.Out)]
                fn Twice() => int = this * 2;
            }

            fn Main() {
                PrintLine(Counter(1).Add(2));
                PrintLine(Point(3, 4).Sum());
                PrintLine(5.Twice());
            }
            """);
        Assert.Equal("→ Add(by = 2)\n← Add\n3\n→ Sum()\n← Sum\n7\n→ Twice()\n← Twice\n10\n", output);
    }

    [Fact]
    public void Retry_on_an_iterator_is_an_error()
    {
        var result = Compile("""
            using System.Collections.Generic;

            [Retry(3)]
            fn Numbers() => IEnumerable<int> { yield return 1; }

            fn Main() { }
            """);
        var error = Assert.Single(result.Diagnostics);
        Assert.Equal("PIP0503", error.Code);
        Assert.Contains("iterator", error.Message);
    }

    [Fact]
    public void Trace_on_a_record_says_to_trace_its_methods()
    {
        var text = """
            [Trace]
            record Point(x: int);

            fn Main() { }
            """;
        var error = Assert.Single(Compile(text).Diagnostics);
        Assert.Equal("PIP0503", error.Code);
        Assert.Contains("extend blocks", error.Message);
    }

    [Fact]
    public void The_decorator_doesnt_reach_the_csharp()
    {
        var result = Compile("""
            using System;

            [Trace]
            [Obsolete("old")]
            fn Old() { }

            fn Main() { }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var csharp = string.Concat(result.Files.Select(f => f.Text));
        Assert.DoesNotContain("[Trace", csharp);
        Assert.Contains("Obsolete", csharp);
        Assert.Contains("Console.Error.WriteLine", csharp);
    }

    [Fact]
    public void Trace_on_a_class_traces_its_methods()
    {
        var output = Run("""
            using System;

            [Trace(Console.Out)]
            class Calculator {
                prop Name: string { get; } = "calc";
                fn Add(a: int, b: int) => int = a + b;
                static fn Zero() => int = 0;
            }

            fn Main() {
                let c = Calculator();
                PrintLine(c.Add(1, Calculator.Zero()));
                PrintLine(c.Name);
            }
            """);
        Assert.Equal("→ Zero()\n← Zero\n→ Add(a = 1, b = 0)\n← Add\n1\ncalc\n", output);
    }

    /// <summary>A program whose Main watches a [Notify] class's PropertyChanged, printing each property named.</summary>
    private const string Watch = """
        p.PropertyChanged += (sender, e) => PrintLine($"changed {e.PropertyName ?? ""}");
        """;

    [Fact]
    public void Notify_raises_PropertyChanged_when_a_property_changes()
    {
        var output = Run($$"""
            using System;

            [Notify]
            class Person(first: string) {
                prop First: string { get; set; } = first;
                prop Age: int { get; private set; } = 0;
                public mut nickname: string = "";
                prop Untouched: string { get; init; } = "fixed";

                fn Birthday() { Age += 1; }
            }

            fn Main() {
                let p = Person("Ada");
                {{Watch}}
                p.First = "Augusta";
                p.First = "Augusta";      // the same value: nothing raised
                p.Birthday();
                p.nickname = "Countess";
                PrintLine($"{p.First} {p.Age} {p.nickname} {p.Untouched}");
            }
            """);
        Assert.Equal("changed First\nchanged Age\nchanged nickname\nAugusta 1 Countess fixed\n", output);
    }

    [Fact]
    public void Notify_raises_the_computed_properties_that_use_a_property()
    {
        var output = Run($$"""
            using System;

            [Notify]
            class Person(first: string, last: string) {
                prop First: string { get; set; } = first;
                prop Last: string { get; set; } = last;
                prop FullName => string = $"{First} {this.Last}";
                prop Greeting => string = $"Hello, {FullName}";
                prop Initial => char = First[0];
            }

            fn Main() {
                let p = Person("Ada", "Byron");
                {{Watch}}
                p.Last = "King";
                PrintLine(p.Greeting);
            }
            """);
        Assert.Equal("changed Last\nchanged FullName\nchanged Greeting\nHello, Ada King\n", output);
    }

    [Fact]
    public void Notify_uses_what_the_class_already_has()
    {
        var result = Compile("""
            using System.ComponentModel;

            [Notify]
            class Person: INotifyPropertyChanged {
                event PropertyChanged: PropertyChangedEventHandler;
                prop Name: string { get; set; } = "";

                protected fn OnPropertyChanged(name: string) {
                    PropertyChanged(this, PropertyChangedEventArgs(name));
                }
            }

            fn Main() { }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void Notify_needs_a_property_to_have_a_type()
    {
        var text = """
            [Notify]
            class Counter {
                prop Count { get; set; } = 0;
            }

            fn Main() { }
            """;
        var error = Assert.Single(Compile(text).Diagnostics);
        Assert.Equal("PIP0503", error.Code);
        Assert.Contains("to have a type", error.Message);
        Assert.Equal(text.IndexOf("Count {", StringComparison.Ordinal), error.Span.Start);
    }

    [Fact]
    public void Notify_on_a_record_is_an_error()
    {
        var error = Assert.Single(Compile("[Notify]\nrecord Point(x: int);\nfn Main() { }").Diagnostics);
        Assert.Equal("PIP0503", error.Code);
        Assert.Contains("a record can't change", error.Message);
    }

    [Fact]
    public void Notify_on_a_function_is_an_error()
    {
        var error = Assert.Single(Compile("[Notify]\nfn F() { }\nfn Main() { }").Diagnostics);
        Assert.Equal("PIP0507", error.Code);
    }

    [Fact]
    public void A_command_runs_its_method_when_CanX_allows()
    {
        var output = Run("""
            using System;
            using System.Threading.Tasks;

            [Notify]
            class Editor {
                prop Name: string { get; set; } = "";
                prop IsValid => bool = Name.Length > 0;

                [Command]
                fn Save() { PrintLine($"saved {Name}"); }
                fn CanSave() => bool = IsValid;

                [Command]
                async fn LoadAsync() => Task { PrintLine("loading"); await Task.Yield(); }
            }

            fn Main() {
                let e = Editor();
                e.SaveCommand.CanExecuteChanged += (sender, args) => PrintLine("can save changed");
                PrintLine(e.SaveCommand.CanExecute(None));
                e.Name = "Widget";          // CanSave reads IsValid, which reads Name
                PrintLine(e.SaveCommand.CanExecute(None));
                e.SaveCommand.Execute(None);
                PrintLine(e.LoadCommand.CanExecute(None));
                e.LoadCommand.Execute(None);
            }
            """);
        Assert.Equal("False\ncan save changed\nTrue\nsaved Widget\nTrue\nloading\n", output);
    }

    [Fact]
    public void A_commands_CanX_can_be_a_property()
    {
        var output = Run("""
            [Notify]
            class Counter {
                prop Count: int { get; set; } = 0;
                prop CanReset => bool = Count > 0;

                [Command]
                fn Reset() { Count = 0; }
            }

            fn Main() {
                let c = Counter();
                c.ResetCommand.CanExecuteChanged += (sender, args) => PrintLine("changed");
                c.Count = 3;
                c.ResetCommand.Execute(None);
                PrintLine($"{c.Count} {c.ResetCommand.CanExecute(None)}");
            }
            """);
        Assert.Equal("changed\nchanged\n0 False\n", output);
    }

    [Fact]
    public void NotifyIgnore_and_AlsoNotify_adjust_what_is_raised()
    {
        var output = Run($$"""
            using System;

            [Notify]
            class Order {
                [AlsoNotify("Summary")]
                prop Quantity: int { get; set; } = 1;
                [NotifyIgnore]
                prop Note: string { get; set; } = "";

                fn Summary() => string = $"{Quantity} ordered";
            }

            fn Main() {
                let p = Order();
                {{Watch}}
                p.Quantity = 2;
                p.Note = "fragile";
                PrintLine(p.Summary());
            }
            """);
        Assert.Equal("changed Quantity\nchanged Summary\n2 ordered\n", output);
    }

    [Fact]
    public void A_marker_without_its_type_decorator_is_an_error()
    {
        var result = Compile("""
            class Plain {
                [Command]
                fn Save() { }
                [NotifyIgnore]
                prop Name: string { get; set; } = "";
            }

            [Command]
            fn Top() { }

            fn Main() { }
            """);
        Assert.Equal(["PIP0508", "PIP0508", "PIP0508"], result.Diagnostics.Select(d => d.Code));
        Assert.Contains("only means something on a member of a class with [Notify]", result.Diagnostics[0].Message);
    }

    [Fact]
    public void A_command_needs_a_public_method_without_parameters()
    {
        var error = Assert.Single(Compile("""
            [Notify]
            class Editor {
                [Command]
                fn Open(path: string) { }
            }

            fn Main() { }
            """).Diagnostics);
        Assert.Equal("PIP0503", error.Code);
        Assert.Contains("taking no parameters", error.Message);
    }

    [Fact]
    public void A_failing_command_is_reported_to_OnCommandFailed()
    {
        var output = Run("""
            using System;
            using System.Threading.Tasks;

            [Notify]
            class Editor {
                [Command]
                fn Save() { throw InvalidOperationException("disk full"); }

                [Command]
                async fn LoadAsync() => Task { await Task.Yield(); throw InvalidOperationException("not found"); }

                public let failed = TaskCompletionSource();

                fn OnCommandFailed(command: string, error: Exception) {
                    PrintLine($"{command} failed: {error.Message}");
                    if command == "Load" { failed.SetResult(); }
                }
            }

            async fn Main() {
                let e = Editor();
                e.SaveCommand.Execute(None);
                e.LoadCommand.Execute(None);
                await e.failed.Task;
            }
            """);
        Assert.Equal("Save failed: disk full\nLoad failed: not found\n", output);
    }

    /// <summary>Without OnCommandFailed, an async command's exception is posted to where it started, as async void's is.</summary>
    [Fact]
    public void An_async_commands_unhandled_failure_is_thrown_where_it_started()
    {
        var output = Run("""
            using System;
            using System.Collections.Generic;
            using System.Threading;

            /// A synchronization context keeping what's posted to it, as a UI thread's queue would.
            class Queue: SynchronizationContext {
                public let posted: List<SendOrPostCallback> = [];
                override fn Post(d: SendOrPostCallback, state: object) { posted.Add(d); }
            }

            [Notify]
            class Editor {
                [Command]
                async fn LoadAsync() => System.Threading.Tasks.Task {
                    await System.Threading.Tasks.Task.CompletedTask;
                    throw InvalidOperationException("not found");
                }
            }

            fn Main() {
                let queue = Queue();
                SynchronizationContext.SetSynchronizationContext(queue);
                defer SynchronizationContext.SetSynchronizationContext(None);
                Editor().LoadCommand.Execute(None);
                PrintLine(queue.posted.Count);
                try {
                    queue.posted[0](None);
                } catch (e: InvalidOperationException) {
                    PrintLine($"thrown: {e.Message}");
                }
            }
            """);
        Assert.Equal("1\nthrown: not found\n", output);
    }

    [Fact]
    public void OnCommandFailed_cant_be_private()
    {
        var error = Assert.Single(Compile("""
            using System;

            [Notify]
            class Editor {
                [Command]
                fn Save() { }
                private fn OnCommandFailed(command: string, error: Exception) { }
            }

            fn Main() { }
            """).Diagnostics);
        Assert.Contains("not private", error.Message);
    }

    [Fact]
    public void Timeout_stops_waiting_for_a_slow_async_function()
    {
        var output = Run("""
            using System;
            using System.Threading.Tasks;

            [Timeout(50)]
            async fn Slow() => Task<int> {
                await Task.Delay(60_000);
                1
            }

            [Timeout(60_000)]
            async fn Quick() => Task<int> {
                await Task.Yield();
                2
            }

            [Timeout(50)]
            async fn Nothing() => Task {
                await Task.Delay(60_000);
            }

            async fn Main() {
                PrintLine(await Quick());
                try {
                    await Slow();
                } catch (e: TimeoutException) {
                    PrintLine(e.Message);
                }
                try {
                    await Nothing();
                } catch (e: TimeoutException) {
                    PrintLine(e.Message);
                }
            }
            """);
        Assert.Equal("2\nSlow took more than 50 ms.\nNothing took more than 50 ms.\n", output);
    }

    /// <summary>
    /// [Retry] on a function returning a Result tries again on a transient Err, as on a throw; another Err is given back
    /// at once; and after the last attempt its Err is the result.
    /// </summary>
    [Fact]
    public void Retry_tries_again_on_a_transient_err_only()
    {
        var output = Run("""
            using System.Collections.Generic;
            using System.Threading.Tasks;

            enum FetchError { [Transient] Timeout, [Transient] Unavailable, NotFound }

            class State { public static mut calls = 0; }

            fn Answer(errors: List<FetchError>) => Result<string, FetchError> {
                State.calls += 1;
                if State.calls <= errors.Count { Err(errors[State.calls - 1]) } else { Ok($"after {State.calls}") }
            }

            [Retry(3)]
            fn Fetch(errors: List<FetchError>) => Result<string, FetchError> = Answer(errors);

            [Retry(3, 1ms)]
            async fn FetchAsync(errors: List<FetchError>) => Task<Result<string, FetchError>> {
                await Task.Yield();
                Answer(errors)
            }

            async fn Main() {
                for errors in [[FetchError.Timeout], [FetchError.Unavailable, FetchError.Timeout], [FetchError.NotFound],
                               [FetchError.Timeout, FetchError.NotFound], [FetchError.Timeout, FetchError.Timeout, FetchError.Unavailable]] {
                    State.calls = 0;
                    let sync = Fetch(errors);
                    State.calls = 0;
                    PrintLine($"{sync} / {await FetchAsync(errors)} in {State.calls}");
                }
            }
            """);
        Assert.Equal(
            "Ok(after 2) / Ok(after 2) in 2\n" +
            "Ok(after 3) / Ok(after 3) in 3\n" +
            "Err(NotFound) / Err(NotFound) in 1\n" +
            "Err(NotFound) / Err(NotFound) in 2\n" +
            "Err(Unavailable) / Err(Unavailable) in 3\n",
            output);
    }

    /// <summary>
    /// An inferred set (`_`) keeps its errors' marks: a transient failure deep down is retried by a caller that passes
    /// it on with `?`, and [Retry] warns only when none of the set's own errors can be transient.
    /// </summary>
    [Fact]
    public void Retry_works_through_inferred_error_sets()
    {
        const string Program = """
            using System.Collections.Generic;

            enum FetchError { [Transient] Unavailable, NotFound, Invalid }

            class State { public static mut calls = 0; }

            fn Download(errors: List<FetchError>) => Result<string, _> {
                State.calls += 1;
                if State.calls <= errors.Count {
                    return match errors[State.calls - 1] {
                        Unavailable => Err(FetchError.Unavailable),
                        _ => Err(FetchError.NotFound),
                    };
                }
                Ok("page")
            }

            [Retry(3)]
            fn Fetch(errors: List<FetchError>) => Result<string, _> {
                let page = Download(errors)?;
                Ok($"{page} after {State.calls}")
            }

            [Retry(3)]
            fn Parse(text: string) => Result<int, _> = if text == "" { Err(FetchError.Invalid) } else { Ok(text.Length) };

            fn Main() {
                for errors in [[FetchError.Unavailable], [FetchError.NotFound]] {
                    State.calls = 0;
                    match Fetch(errors) {
                        Ok(text) => PrintLine(text),
                        Err(Unavailable) => PrintLine("unavailable"),
                        Err(NotFound) => PrintLine($"not found after {State.calls}"),
                    }
                }
                PrintLine(Parse("abc"));
            }
            """;
        var result = Compile(Program);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var warning = Assert.Single(result.Diagnostics);
        Assert.Contains("None of 'FetchError.Invalid''s errors are [Transient]", warning.Message);
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("page after 2\nnot found after 1\nOk(3)\n", run.Output.Replace("\r\n", "\n"));
    }

    /// <summary>[Transient] on a whole enum (or record) marks every error of it.</summary>
    [Fact]
    public void Transient_on_a_type_marks_all_its_errors()
    {
        var output = Run("""
            [Transient] enum Network { Reset, Refused(port: int) }
            [Transient] record Throttled(seconds: int);

            class State { public static mut calls = 0; }

            [Retry(2)]
            fn Connect() => Result<int, Network> { State.calls += 1; Err(Network.Refused(80)) }

            [Retry(2)]
            fn Call() => Result<int, Throttled> { State.calls += 1; Err(Throttled(1)) }

            fn Main() {
                PrintLine($"{Connect()} in {State.calls}");
                State.calls = 0;
                PrintLine($"{Call()} in {State.calls}");
            }
            """);
        Assert.Equal("Err(Refused { port = 80 }) in 2\nErr(Throttled { seconds = 1 }) in 2\n", output);
    }

    /// <summary>
    /// A circuit counts transient Errs as failures, as throws; another Err (not found) means what's called answered, so
    /// it doesn't count, and resets the count as a success does.
    /// </summary>
    [Fact]
    public void A_circuit_opens_on_transient_errs_only()
    {
        var output = Run("""
            enum FetchError { [Transient] Unavailable, NotFound }

            [CircuitBreaker(2, 1min)]
            fn Lookup(error: FetchError) => Result<int, FetchError> = Err(error);

            fn Try(error: FetchError) => string {
                try { return $"{Lookup(error)}"; } catch (_: Piper.Runtime.CircuitOpenException) { return "open"; }
            }

            fn Main() {
                PrintLine(Try(FetchError.Unavailable));
                PrintLine(Try(FetchError.NotFound));        // resets the count
                PrintLine(Try(FetchError.Unavailable));
                PrintLine(Try(FetchError.NotFound));
                PrintLine(Try(FetchError.NotFound));
                PrintLine(Try(FetchError.Unavailable));
                PrintLine(Try(FetchError.Unavailable));     // the second in a row: it opens
                PrintLine(Try(FetchError.NotFound));
            }
            """);
        Assert.Equal("Err(Unavailable)\nErr(NotFound)\nErr(Unavailable)\nErr(NotFound)\nErr(NotFound)\nErr(Unavailable)\nErr(Unavailable)\nopen\n", output);
    }

    [Theory]
    [InlineData("enum E { A, B }", "Result<int, E>", true)]
    [InlineData("enum E { A, [Transient] B }", "Result<int, E>", false)]
    [InlineData("[Transient] enum E { A, B }", "Result<int, E>", false)]
    [InlineData("record E(code: int);", "Result<int, E>", true)]
    [InlineData("[Transient] record E(code: int);", "Result<int, E>", false)]
    [InlineData("", "Result<int, string>", true)]
    [InlineData("", "Result<int, System.Exception>", false)]   // a subclass could be
    [InlineData("trait E {}", "Result<int, E>", false)]          // an implementation could be
    [InlineData("enum E { A }", "int", false)]                   // not a Result: only throws to retry
    [InlineData("enum E { A, [Transient] B }", "Result<int, E.A>", true)]    // a set: only its own variants count
    [InlineData("enum E { A, [Transient] B }", "Result<int, E.A | E.B>", false)]
    [InlineData("[Transient] enum E { A, B }", "Result<int, E.A>", false)]
    public void Retry_warns_when_no_err_can_be_transient(string declarations, string returns, bool warns)
    {
        var result = Compile($$"""
            {{declarations}}
            [Retry(3)]
            fn F() => {{returns}} { throw System.Exception("x") }
            fn Main() {}
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var warnings = result.Diagnostics.Where(d => d.Message.Contains("[Transient]")).ToList();
        Assert.Equal(warns, warnings.Count == 1);
        Assert.True(warnings.Count <= 1);
    }

    /// <summary>The policies take durations (`50ms`, `1min`) as well as milliseconds.</summary>
    [Fact]
    public void Policies_take_durations()
    {
        var output = Run("""
            using System;
            using System.Threading.Tasks;

            class State { public static mut tries = 0; }

            [Timeout(50ms)]
            async fn Slow() => Task<int> {
                await Task.Delay(1min);
                1
            }

            [Retry(3, 1ms)]
            fn Flaky() => int {
                State.tries += 1;
                if State.tries < 3 { throw InvalidOperationException("not yet"); }
                State.tries
            }

            [CircuitBreaker(1, 1min)]
            fn Broken() => int { throw InvalidOperationException("down"); }

            async fn Main() {
                try { await Slow(); } catch (e: TimeoutException) { PrintLine(e.Message); }
                PrintLine(Flaky());
                try { Broken(); } catch (e: InvalidOperationException) { PrintLine(e.Message); }
                try { Broken(); } catch (e: Piper.Runtime.CircuitOpenException) { PrintLine(e.RetryAfter <= 1min); }
            }
            """);
        Assert.Equal("Slow took more than 50 ms.\n3\ndown\nTrue\n", output);
    }

    [Theory]
    [InlineData("[Timeout(50)]\nfn Sync() => int = 1;", "Timeout needs an async function")]
    [InlineData("[Timeout]\nasync fn A() => System.Threading.Tasks.Task { }", "Timeout takes how long to wait")]
    [InlineData("[Bulkhead]\nfn A() => int = 1;", "Bulkhead takes the calls that can run at once")]
    [InlineData("[Bulkhead(\"a\")]\nfn A() => int = 1;", "Bulkhead takes the calls that can run at once")]
    [InlineData("[Bulkhead(1)]\nfn A() => System.Collections.Generic.IEnumerable<int> { yield return 1; }", "An iterator can't have a bulkhead")]
    [InlineData("[CircuitBreaker(5)]\nfn A() => int = 1;", "CircuitBreaker takes the failures in a row that open it")]
    public void Policies_are_given_what_they_need(string function, string message)
    {
        Assert.Single(Compile("fn Main() {}\n" + function).Diagnostics, d => d.Message.Contains(message));
    }

    /// <summary>
    /// A circuit opens after its failures in a row, refusing calls at once (not calling the function) until it's been
    /// open long enough; then one call tries, and a success closes it. A success before then resets the count. On a
    /// simulation's clock, so a slow machine can't have the circuit's time run out between two calls.
    /// </summary>
    [Fact]
    public void A_circuit_breaker_refuses_calls_while_what_they_call_is_failing()
    {
        var output = Run("""
            using System;
            using Piper.Runtime;

            class State { public static mut calls = 0; public static mut up = false; }

            [CircuitBreaker(2, 200)]
            fn Fetch() => string {
                State.calls += 1;
                if !State.up { throw InvalidOperationException("down"); }
                "ok"
            }

            fn Try() => string {
                try {
                    return Fetch();
                } catch (e: Piper.Runtime.CircuitOpenException) {
                    return "refused";
                } catch (e: InvalidOperationException) {
                    return e.Message;
                }
            }

            fn Main() {
                PiperSimulation.Run(1, async (sim: PiperSimulation) => {
                    PrintLine($"{Try()} {Try()} {Try()} calls={State.calls}");
                    await sim.Delay(300ms);
                    PrintLine($"{Try()} {Try()} calls={State.calls}");
                    await sim.Delay(300ms);
                    State.up = true;
                    PrintLine($"{Try()} {Try()} calls={State.calls}");
                });
            }
            """);
        // Two failures open it; the third is refused without a call. After the wait one call tries, fails, and opens it
        // again; once what it calls is up, the trial succeeds and the circuit closes.
        Assert.Equal("down down refused calls=2\ndown refused calls=3\nok ok calls=5\n", output);
    }

    /// <summary>One runs, one waits its turn, and the third is refused at once; with room again, calls run as before, and
    /// a call that throws gives its place back.</summary>
    [Fact]
    public void A_bulkhead_limits_the_calls_running_and_waiting()
    {
        var output = Run("""
            using System;
            using System.Threading.Tasks;
            using Piper.Runtime;

            class State { public static mut running = 0; public static mut most = 0; static prop Gate: TaskCompletionSource { get; } = TaskCompletionSource(); }

            [Bulkhead(1, 1)]
            async fn Work(n: int) => Task<int> {
                State.running += 1;
                State.most = Math.Max(State.most, State.running);
                await State.Gate.Task;
                State.running -= 1;
                if n == 2 { throw InvalidOperationException("broken"); }
                n
            }

            async fn Main() {
                let first = Work(1);
                let second = Work(2);
                try { await Work(3); } catch (e: BulkheadFullException) { PrintLine($"{e.Message} {PiperTransient.IsTransient(e)}"); }
                PrintLine($"{first.IsCompleted} {second.IsCompleted}");
                State.Gate.SetResult();
                PrintLine(await first);
                try { await second; } catch (e: InvalidOperationException) { PrintLine(e.Message); }
                PrintLine(await Work(4));
                PrintLine($"most {State.most}");
            }
            """);
        Assert.Equal("Work is full: 1 running and 1 waiting, the most it allows. True\nFalse False\n1\nbroken\n4\nmost 1\n", output);
    }

    /// <summary>Functions naming a bulkhead share it, synchronous or async, and must agree on its limits.</summary>
    [Fact]
    public void A_named_bulkhead_is_shared()
    {
        var output = Run("""
            using System;
            using System.Threading.Tasks;
            using Piper.Runtime;

            [Bulkhead("payments", 1)]
            async fn Charge(gate: Task) => Task { await gate; }

            [Bulkhead("payments", 1)]
            fn Refund() => string = "refunded";

            [Bulkhead("payments", 2)]
            fn Other() { PrintLine("other"); }

            [Bulkhead(1)]
            fn Alone() { PrintLine("alone"); }

            async fn Main() {
                let gate = TaskCompletionSource();
                let charge = Charge(gate.Task);
                try { PrintLine(Refund()); } catch (e: BulkheadFullException) { PrintLine(e.Message); }
                Alone();
                gate.SetResult();
                await charge;
                PrintLine(Refund());
                try { Other(); } catch (e: InvalidOperationException) { PrintLine(e.Message.StartsWith("The bulkhead 'payments' is given different limits")); }
            }
            """);
        Assert.Equal("payments is full: 1 running, the most it allows.\nalone\nrefunded\nTrue\n", output);
    }

    [Fact]
    public void A_circuit_breaker_works_on_async_functions_and_with_retry()
    {
        var output = Run("""
            using System;
            using System.Threading.Tasks;

            class State { public static mut calls = 0; }

            [Retry(3)]
            [CircuitBreaker(5, 60000)]
            async fn Ping() => Task<int> {
                State.calls += 1;
                await Task.Yield();
                if State.calls < 3 { throw InvalidOperationException("not yet"); }
                State.calls
            }

            async fn Main() { PrintLine(await Ping()); }
            """);
        Assert.Equal("3\n", output);
    }
}
