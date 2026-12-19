using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Piper.Plugins;
using Piper.Text;

namespace Piper.Tests;

/// <summary>
/// The state machines plugin (plugins/Piper.Plugins.StateMachines): what `statemachine` declarations do and check. The
/// plugin is loaded from its build output, as a program's piper.json would load it.
/// </summary>
public class StateMachinePluginTests
{
    private static readonly Lazy<ImmutableArray<IPiperPlugin>> StateMachines = new(() =>
    {
        var (plugins, errors) = PluginLoader.Load(PluginsDirectory(), ["Piper.Plugins.StateMachines/bin/plugin/Piper.Plugins.StateMachines.dll"]);
        Assert.Empty(errors);
        return plugins;
    });

    private static string PluginsDirectory([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "plugins"));

    private static CompilationResult Compile(string text) =>
        Compilation.Compile([new SourceText(text, "main.piper")], new CompilationOptions { Plugins = StateMachines.Value });

    private static string Run(string text)
    {
        var result = Compile(text);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Empty(result.Diagnostics);
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        return run.Output.Replace("\r\n", "\n");
    }

    /// <summary>The one error <paramref name="text"/> has, which must be the plugin's, at <paramref name="at"/>.</summary>
    private static void AssertPluginError(string text, string at, string message)
    {
        var error = Assert.Single(Compile(text).Diagnostics);
        Assert.Equal("PIP0503", error.Code);
        Assert.Contains(message, error.Message);
        Assert.Equal(text.IndexOf(at, StringComparison.Ordinal), error.Span.Start);
    }

    private const string Door = """
        statemachine Door(name: string) {
            public mut opened = 0;

            initial state Closed {
                enter { PrintLine("enter Closed"); }
                exit { PrintLine("exit Closed"); }
                on Open() => Opened { opened += 1; PrintLine("action Open"); }
                on Lock(code: int) => Locked if code > 0;
                on Knock() => Closed { PrintLine("knock"); }
            }
            state Opened {
                enter { PrintLine("enter Opened"); }
                on Close() => Closed;
            }
            state Locked {
                on Unlock(code: int) => Closed if code == 42;
                on Unlock(code: int) => Locked { PrintLine($"wrong code {code}"); }
            }
        }

        """;

    /// <summary>A machine's own functions: what its transitions share, and (public ones) methods of the machine.</summary>
    [Fact]
    public void A_machine_can_have_functions_its_transitions_share()
    {
        var output = Run("""
            statemachine Account(limit: decimal) {
                public mut balance = 0m;
                mut moves = 0;

                private fn Move(amount: decimal) {
                    balance += amount;
                    moves += 1;
                }

                /// Public, as a class's methods are.
                fn Summary() => string = $"{balance} after {moves}";

                initial state Open {
                    on Pay(amount: decimal) => Open if Fits(-amount) { Move(-amount); }
                    on Pay(amount: decimal) => Frozen { Move(-amount); }
                    on Deposit(amount: decimal) => Open { Move(amount); }
                }
                state Frozen {
                    on Deposit(amount: decimal) => Open if balance + amount >= -limit { Move(amount); }
                }

                private fn Fits(change: decimal) => bool = balance + change >= -limit;
            }

            fn Main() {
                let account = Account(10m);
                account.Deposit(5m);
                account.Pay(12m);
                PrintLine($"{account.State}: {account.Summary()}");
                account.Pay(20m);
                PrintLine($"{account.State}: {account.Summary()}");
                account.Deposit(30m);
                PrintLine($"{account.State}: {account.Summary()}");
            }
            """);
        Assert.Equal("Open: -7 after 2\nFrozen: -27 after 3\nOpen: 3 after 4\n", output);
    }

    [Fact]
    public void A_machine_declares_functions_but_not_other_types()
    {
        AssertPluginError("""
            statemachine Light {
                record Colour(name: string);
                initial state Off;
            }
            fn Main() {}
            """, "record Colour", "A state machine can declare functions ('fn' or 'private fn'), but not other types.");
    }

    [Fact]
    public void A_transition_runs_exit_then_its_action_then_enter_but_only_when_the_state_changes()
    {
        var output = Run(Door + """
            fn Main() {
                let door = Door("front");
                PrintLine(door.State);
                door.Knock();
                door.Open();
                PrintLine(door.State);
                door.Close();
                PrintLine($"{door.State}, opened {door.opened}");
            }
            """);
        Assert.Equal("Closed\nknock\nexit Closed\naction Open\nenter Opened\nOpened\nenter Closed\nClosed, opened 1\n", output);
    }

    [Fact]
    public void Guards_choose_between_transitions_and_an_event_with_none_throws()
    {
        var output = Run(Door + """
            fn Main() {
                let door = Door("front");
                PrintLine($"{door.CanLock(0)} {door.CanLock(1)} {string.Join(",", door.Events)}");
                door.Lock(1);
                door.Unlock(7);
                PrintLine($"{door.State} {door.CanUnlock(7)} {door.CanOpen()}");
                try {
                    door.Open();
                } catch (e: System.InvalidOperationException) {
                    PrintLine(e.Message);
                }
                door.Unlock(42);
                PrintLine(door.State);
            }
            """);
        Assert.Equal("False True Open,Lock,Knock\nexit Closed\nwrong code 7\nLocked True False\nDoor can't Open while Locked\nenter Closed\nClosed\n", output);
    }

    [Fact]
    public void Events_are_data_that_can_be_replayed_and_a_state_without_transitions_is_final()
    {
        var output = Run("""
            statemachine Job {
                initial state Queued { on Start(worker: string) => Running; }
                state Running { on Finish() => Done; on Fail(reason: string) => Queued; }
                state Done;
            }
            fn Main() {
                let job = Job();
                for event in [JobEvent.Start("a"), JobEvent.Fail("crash"), JobEvent.Start("b"), JobEvent.Finish] {
                    job.Fire(event);
                }
                PrintLine($"{job.State} {job.IsFinal} {job.Events.Count}");
            }
            """);
        Assert.Equal("Done True 0\n", output);
    }

    /// <summary>A machine starts in the state marked `initial`, wherever it's written; states are reached from there.</summary>
    [Fact]
    public void A_machine_starts_in_its_initial_state_wherever_it_is_written()
    {
        var output = Run("""
            statemachine Kettle {
                state Boiling { on Boiled() => Off; }
                initial state Off { on Switch() => Boiling; }
            }
            fn Main() {
                let kettle = Kettle();
                PrintLine($"{kettle.State} {kettle.CanSwitch()} {kettle.CanBoiled()}");
                kettle.Switch();
                PrintLine(kettle.State);
            }
            """);
        Assert.Equal("Off True False\nBoiling\n", output);
    }

    /// <summary>
    /// A machine saved earlier (its state in a database, say) resumes in that state without running `enter`; an event
    /// given as data can be checked before firing it, and named.
    /// </summary>
    [Fact]
    public void A_machine_resumes_in_a_saved_state_and_events_can_be_checked_and_named()
    {
        var output = Run("""
            statemachine Job(name: string) {
                initial state Queued { on Start(worker: string) => Running; }
                state Running {
                    enter { PrintLine("entered Running"); }
                    on Finish() => Done;
                }
                state Done;
            }
            fn Main() {
                let job = Job.Resume(JobState.Running, "build");
                PrintLine(job.State);
                PrintLine($"{job.CanFire(JobEvent.Start("a"))} {job.CanFire(JobEvent.Finish)}");
                PrintLine($"{JobEvent.Start("a").Name} {JobEvent.Finish.Name}");
                job.Fire(JobEvent.Finish);
                PrintLine(job.IsFinal);
            }
            """);
        Assert.Equal("Running\nFalse True\nStart Finish\nTrue\n", output);
    }

    /// <summary>
    /// Typestate: each state is a class with only its events, each returning the state it ends in, or an enum of those
    /// it can (the same enum for the same states, from any event); a refused event leaves the machine where it was.
    /// </summary>
    [Fact]
    public void Each_state_is_a_type_whose_events_return_the_state_they_end_in()
    {
        var output = Run(Door + """
            fn Main() {
                let closed = Door.New("front");
                let opened = closed.Open();
                let again = opened.Close();
                PrintLine($"{again.CanLock(0)} {again.CanLock(1)}");
                match again.Lock(1) {
                    DoorClosedOrLocked.Locked(locked) => match locked.Unlock(7) {
                        DoorClosedOrLocked.Locked(still) => PrintLine($"still {still.Machine.State}"),
                        DoorClosedOrLocked.Closed(_) => PrintLine("unlocked"),
                    },
                    DoorClosedOrLocked.Closed(_) => PrintLine("refused"),
                }
                match Door.New("back").Lock(0) {
                    DoorClosedOrLocked.Locked(_) => PrintLine("locked"),
                    DoorClosedOrLocked.Closed(back) => PrintLine($"refused, {back.Machine.State}"),
                }
                PrintLine(opened.Machine.opened);
            }
            """);
        Assert.Equal(
            "exit Closed\naction Open\nenter Opened\nenter Closed\nFalse True\nexit Closed\nwrong code 7\nstill Locked\n" +
            "refused, Closed\n1\n", output);
    }

    [Fact]
    public void A_view_kept_after_its_machine_moved_on_throws_and_Now_gives_the_current_one()
    {
        // Through a function, which the warning for an out-of-date view doesn't follow.
        var output = Run(Door + """
            fn Knock(view: DoorClosed) { let _ = view.Knock(); }
            fn Main() {
                let closed = Door.New("front");
                let _ = closed.Open();
                try {
                    Knock(closed);
                } catch (e: System.InvalidOperationException) {
                    PrintLine(e.Message);
                }
                let door = Door.Resume(DoorState.Locked, "back");
                match door.Now {
                    DoorNow.Locked(locked) => match locked.Unlock(42) {
                        DoorClosedOrLocked.Closed(_) => PrintLine("unlocked"),
                        DoorClosedOrLocked.Locked(_) => PrintLine("still locked"),
                    },
                    _ => PrintLine("not locked"),
                }
                PrintLine(door.State);
            }
            """);
        Assert.Equal(
            "exit Closed\naction Open\nenter Opened\nThis DoorClosed is out of date: the Door is Opened now\nenter Closed\nunlocked\nClosed\n",
            output);
    }

    /// <summary>
    /// A view an event was called on is out of date: another event on it is a warning, followed by flow, so one on
    /// another branch, after a `return`, or on a view made again isn't.
    /// </summary>
    [Theory]
    [InlineData("let c = Door.New(\"a\"); let _ = c.Open(); let _ = c.Knock();", "c.Knock()")]
    [InlineData("let c = Door.New(\"a\"); if flag { let _ = c.Open(); } let _ = c.Knock();", "c.Knock()")]
    [InlineData("let c = Door.New(\"a\"); for i in 0..<2 { let _ = c.Knock(); }", "c.Knock()")]
    [InlineData("let c = Door.New(\"a\"); while flag { if flag { let _ = c.Open(); break; } } let _ = c.Knock();", "c.Knock()")]
    [InlineData("let c = Door.New(\"a\"); if flag { let _ = c.Open(); } else { let _ = c.Knock(); }", null)]
    [InlineData("let c = Door.New(\"a\"); if flag { let _ = c.Open(); return; } let _ = c.Knock();", null)]
    [InlineData("mut c = Door.New(\"a\"); c = c.Knock(); c = c.Knock();", null)]
    [InlineData("for i in 0..<2 { let d = Door.New(\"a\"); let _ = d.Open(); }", null)]
    [InlineData("let c = Door.New(\"a\"); let _ = c.Open(); PrintLine($\"{c.Machine.State} {c.CanLock(1)}\");", null)]
    [InlineData("""
        match Door.New("a").Lock(1) {
            DoorClosedOrLocked.Locked(l) => { let _ = l.Unlock(42); },
            DoorClosedOrLocked.Closed(x) => { let _ = x.Open(); },
        }
        """, null)]
    public void An_event_on_a_view_an_earlier_event_moved_on_is_a_warning(string body, string? at)
    {
        var text = Door + $$"""
            fn Use(flag: bool) {
                {{body}}
            }
            fn Main() { Use(false); }
            """;
        var result = Compile(text);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var stale = result.Diagnostics.Where(d => d.Message.Contains("out of date")).ToList();
        if (at is null)
        {
            Assert.Empty(stale);
            return;
        }
        var warning = Assert.Single(stale);
        Assert.Equal("PIP0505", warning.Code);
        Assert.Equal(text.IndexOf(at, StringComparison.Ordinal), warning.Span.Start);
        Assert.Contains("which moves the Door on, so this throws", warning.Message);
    }

    [Fact]
    public void An_event_its_state_has_not_got_is_a_compile_error()
    {
        var text = Door + """
            fn Main() {
                let opened = Door.New("front").Open();
                let _ = opened.Lock(1);
            }
            """;
        var result = Compile(text);
        Assert.False(result.Success);
        var error = Assert.Single(result.Diagnostics, d => d.Severity == Piper.Diagnostics.DiagnosticSeverity.Error);
        Assert.Contains("Lock", error.Message);
        Assert.Contains("DoorOpened", error.Message);
    }

    [Fact]
    public void An_error_in_a_guard_is_reported_at_the_users_code()
    {
        var text = """
            statemachine S {
                initial state A { on Go(n: int) => B if n + "x"; }
                state B;
            }
            fn Main() {}
            """;
        var errors = Compile(text).Diagnostics.Where(d => d.Severity == Piper.Diagnostics.DiagnosticSeverity.Error).ToList();
        var error = Assert.Single(errors);
        Assert.InRange(error.Span.Start, text.IndexOf("n + \"x\"", StringComparison.Ordinal), text.IndexOf("; }", StringComparison.Ordinal));
    }

    [Fact]
    public void A_state_nothing_reaches_is_warned_about()
    {
        var text = """
            statemachine S {
                initial state A { on Go() => B; }
                state B;
                state Orphan { on Go() => A; }
            }
            fn Main() {}
            """;
        var result = Compile(text);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var warning = Assert.Single(result.Diagnostics);
        Assert.Equal("PIP0505", warning.Code);
        Assert.Contains("'Orphan'", warning.Message);
        Assert.Equal(text.IndexOf("Orphan", StringComparison.Ordinal), warning.Span.Start);
    }

    [Theory]
    [InlineData("initial state A { on Go() => Nowhere; }", "Nowhere", "isn't one of S's states")]
    [InlineData("initial state A { on Go() => A; } state A {}", "A {}", "already has a state called 'A'")]
    [InlineData("initial state A { on Go(n: int) => A; on Stop() => B; } state B { on Go(n: string) => A; }", "Go(n: string)", "Every 'Go' needs the same parameters, as the first does: (n: int)")]
    [InlineData("initial state A { on Go() => B; on Go() => A; } state B;", "Go() => A", "is never taken")]
    [InlineData("initial state A { on Fire() => A; }", "Fire", "the name of a member every state machine has")]
    [InlineData("initial state A { on New() => A; }", "New", "the name of a member every state machine has")]
    [InlineData("state State; initial state A { on Go() => State; }", "State;", "would be the class 'SState', which every state machine already has")]
    [InlineData("initial state A { on Go() => A; on CanGo() => A; }", "CanGo", "says whether 'Go' can happen")]
    [InlineData("initial state A { on Go(n) => A; }", "n)", "Give 'n' a type")]
    [InlineData("initial state A { enter { } enter { } on Go() => A; }", "enter { } on", "already has an 'enter' block")]
    [InlineData("", "S", "has no states")]
    [InlineData("state A { on Go() => B; } state B;", "S", "doesn't say which state it starts in: mark one 'initial', such as 'initial state A { … }'")]
    [InlineData("initial state A { on Go() => B; } initial state B;", "initial state B", "already starts in 'A': only one state is 'initial'")]
    public void Mistakes_in_its_shape_are_reported(string body, string at, string message)
    {
        var text = $"statemachine S {{ {body} }}\nfn Main() {{}}";
        AssertPluginError(text, at, message);
    }
}
