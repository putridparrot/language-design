using Piper.Runtime;

namespace Piper.Tests;

/// <summary>
/// What a failed simulation did differently from the calmest run: each of its choices that wasn't the calmest, labelled
/// where it was drawn (<c>Chance</c>, <c>Between</c>, <c>Choosing</c>) or named by its kind, and its timeline's lines,
/// notable (<c>Log</c>) or routine (<c>Trace</c>). Recorded only by replaying a failure's shrunk run.
/// </summary>
public class SimulationChoiceTests
{
    private static SimulationFailedException Failed(Func<PiperSimulation, Task> body, SimulationOptions? options = null) =>
        Assert.Throws<SimulationFailedException>(() => PiperSimulation.Explore(100, body, seed: 1, options));

    /// <summary>A time in a failure says it in the largest of Piper's duration units it reaches, as the reports do.</summary>
    [Theory]
    [InlineData(0.5, "500 ms")]
    [InlineData(90, "1.5 min")]
    [InlineData(60, "1 min")]
    [InlineData(7200, "2 h")]
    [InlineData(86400, "1 day")]
    [InlineData(604800, "7 days")]
    public void A_run_past_its_time_says_how_long_it_had_in_duration_units(double seconds, string shown)
    {
        var limit = TimeSpan.FromSeconds(seconds);
        var failed = Failed(simulation => simulation.Delay(limit * 2), SimulationOptions.Default with { MaxTime = limit });
        Assert.Contains($"The run hadn't finished after {shown} of simulated time.", failed.Message);
    }

    [Fact]
    public void A_failure_is_shrunk_to_the_choice_it_needs_and_that_choice_says_what_it_decided()
    {
        var failed = Failed(simulation =>
        {
            for (var i = 0; i < 20; i++)
            {
                var n = i;
                if (simulation.Chance(0.5, () => $"lost: message {n}") && n == 7)
                    throw new InvalidOperationException("message 7 was lost");
            }
            return Task.CompletedTask;
        });
        var choice = Assert.Single(failed.Choices);
        Assert.Equal("lost: message 7", choice.Label);
        Assert.Equal(1, failed.Departures);
    }

    [Fact]
    public void A_run_that_passes_records_nothing()
    {
        var recorded = PiperSimulation.Run(1, simulation =>
        {
            for (var i = 0; i < 20; i++)
                simulation.Chance(0.5, () => throw new InvalidOperationException("a label made for a run that passes"));
            simulation.Between(TimeSpan.Zero, TimeSpan.FromSeconds(1));
            return Task.FromResult(simulation.Departures.Count);
        });
        Assert.Equal(0, recorded);
    }

    [Fact]
    public void A_time_chosen_says_what_it_was_and_what_the_calmest_would_have_been()
    {
        var failed = Failed(simulation =>
            simulation.Between(TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(100), () => "slow: a reply") > TimeSpan.FromMilliseconds(50)
                ? throw new TimeoutException("too slow")
                : Task.CompletedTask);
        var label = Assert.Single(failed.Choices).Label;
        Assert.StartsWith("slow: a reply: ", label);
        Assert.EndsWith(" ms, not 1 ms", label);
    }

    [Fact]
    public void A_choice_with_no_label_is_named_by_its_kind()
    {
        var failed = Failed(simulation =>
            simulation.Random.Next(10) == 3 ? throw new InvalidOperationException("three") : Task.CompletedTask);
        Assert.Equal("a random number the program drew", Assert.Single(failed.Choices).Label);
    }

    /// <summary>A decision of several draws (a fault, then which node) is one departure, labelled by what it decided.</summary>
    [Fact]
    public void A_decision_of_several_draws_is_one_choice()
    {
        var failed = Failed(simulation =>
        {
            var (fault, node) = simulation.Choosing(
                () => simulation.Random.Next(4) == 3 ? (true, simulation.Random.Next(1, 3)) : (false, 0),
                chosen => chosen.Item1 ? $"sim:{chosen.Item2} crashed" : null);
            return fault && node == 2 ? throw new InvalidOperationException("node 2 crashed") : Task.CompletedTask;
        });
        Assert.Equal("sim:2 crashed", Assert.Single(failed.Choices).Label);
    }

    /// <summary>
    /// A stream's choices are its own while a failure shrinks: calming the noise (which changes how many numbers the
    /// program draws after it) leaves the fault the fault, so every failing seed shrinks to just it, each needed.
    /// </summary>
    [Fact]
    public void Shrinking_one_streams_choice_leaves_anothers_as_it_was()
    {
        Task Body(PiperSimulation simulation)
        {
            var noisy = simulation.Chance(0.5, () => "noise", "noise");
            for (var i = 0; i < (noisy ? 3 : 0); i++)
                simulation.Random.Next(10);
            return simulation.Chance(0.5, () => "the fault", "faults") ? throw new InvalidOperationException("faulted") : Task.CompletedTask;
        }

        var failures = 0;
        for (var seed = 1; seed <= 20; seed++)
        {
            try
            {
                PiperSimulation.Run(seed, Body);
            }
            catch (SimulationFailedException failed)
            {
                failures++;
                Assert.Equal(["the fault"], failed.Choices.Select(c => c.Label));
                Assert.True(failed.AllNeeded);
            }
        }
        Assert.InRange(failures, 3, 20);
    }

    /// <summary>A failure's values are lowered only once no departure can go: shrinking ends settled, well within its runs.</summary>
    [Fact]
    public void Departures_go_before_values_are_lowered()
    {
        var failed = Failed(simulation =>
        {
            var slow = simulation.Between(TimeSpan.Zero, TimeSpan.FromSeconds(1), () => "slow", "latency");
            var other = simulation.Between(TimeSpan.Zero, TimeSpan.FromSeconds(1), () => "not needed", "other");
            return slow > TimeSpan.FromMilliseconds(100) && other >= TimeSpan.Zero ? throw new TimeoutException("too slow") : Task.CompletedTask;
        });
        var choice = Assert.Single(failed.Choices);
        Assert.StartsWith("slow: ", choice.Label);
        Assert.True(failed.AllNeeded);
    }

    /// <summary>A flag's answer, chosen by the run, says which flag and how it differs from its configuration.</summary>
    [Fact]
    public void A_flags_answer_says_what_it_was_and_what_was_configured()
    {
        var flags = new ConfiguredFeatureFlags([("new-checkout", "off")]);
        var failed = Failed(_ =>
            flags.IsOn("new-checkout", "ann") ? throw new InvalidOperationException("the new checkout broke") : Task.CompletedTask);
        Assert.Equal("flag new-checkout for ann: on, not off as configured", Assert.Single(failed.Choices).Label);
    }

    /// <summary>
    /// The report leads with what the run did differently, then what led up to the failure: the notable lines, each choice
    /// in its place (marked), and the last ten lines, with the routine lines between counted. The whole run shows all.
    /// </summary>
    [Fact]
    public void The_report_leads_with_the_choices_and_counts_the_routine_lines()
    {
        var failed = Failed(async simulation =>
        {
            simulation.Log("started");
            for (var i = 0; i < 30; i++)
                simulation.Trace($"message {i}");
            await simulation.Delay(TimeSpan.FromSeconds(1));
            if (simulation.Chance(0.9, () => "lost: the reply"))
            {
                simulation.Log("no reply");
                for (var i = 0; i < 12; i++)
                    simulation.Trace($"retry {i}");
                throw new TimeoutException("no reply");
            }
        });
        var expected = """
            What made it fail: 1 choice away from the calmest run, needed (shrinking couldn't do without it):
                   1.000s  lost: the reply
                             Without it, the run passes. They part at:
                               with it:     1.000s  no reply
                               without it:  (its timeline had ended)
            Leading up to it (simulated time):
                   0.000s  started
                           ... 30 routine lines
            >      1.000s  lost: the reply
                   1.000s  no reply
                           ... 2 routine lines
                   1.000s  retry 2
                   1.000s  retry 3
                   1.000s  retry 4
                   1.000s  retry 5
                   1.000s  retry 6
                   1.000s  retry 7
                   1.000s  retry 8
                   1.000s  retry 9
                   1.000s  retry 10
                   1.000s  retry 11
            """;
        Assert.Equal(expected.ReplaceLineEndings("\n"), failed.Report());
        var whole = failed.Report(whole: true).Split('\n');
        Assert.Equal("The whole run (simulated time):", whole[5]);
        Assert.Equal(2 + 3 + 1 + 1 + 30 + 1 + 1 + 12, whole.Length);
        Assert.StartsWith("The simulation with seed ", failed.Message);
        Assert.Contains("\nWhat made it fail: 1 choice away", failed.Message);
    }

    /// <summary>
    /// Each needed choice is run again without, which shows what it changed: without one, the run fails otherwise; without
    /// the other, it passes; and where each parts from the failed run.
    /// </summary>
    [Fact]
    public void Each_choice_says_how_the_run_goes_without_it()
    {
        Task Body(PiperSimulation simulation)
        {
            var a = simulation.Chance(0.5, () => "a", "a");
            simulation.Log($"a: {a}");
            var b = simulation.Chance(0.5, () => "b", "b");
            simulation.Log($"b: {b}");
            return a && b ? throw new InvalidOperationException("both")
                : b ? throw new ArgumentException("only b")
                : Task.CompletedTask;
        }

        var failed = Enumerable.Range(1, 100).Select(seed =>
        {
            try
            {
                PiperSimulation.Run(seed, Body);
                return null;
            }
            catch (SimulationFailedException e)
            {
                return e;
            }
        }).First(e => e?.InnerException?.Message == "both")!;

        var (a, b) = (failed.Differences[0], failed.Differences[1]);
        Assert.Equal(("a", "b"), (a.Choice.Label, b.Choice.Label));
        Assert.IsType<ArgumentException>(a.Failure);
        Assert.False(a.FailsTheSame);
        Assert.Equal(("a: True", "a: False"), (a.With?.Text, a.Without?.Text));
        Assert.Null(b.Failure);
        Assert.Equal(("b: True", "b: False"), (b.With?.Text, b.Without?.Text));
        Assert.Contains("Without it, the run fails otherwise: ArgumentException: only b They part at:", failed.Report());
        Assert.Contains("Without it, the run passes. They part at:", failed.Report());
    }

    /// <summary>
    /// Past where the runs first part (the choice's own doing: the reply lost rather than delivered), their notable lines
    /// part where what came of it shows: the retry, which the run without it never makes.
    /// </summary>
    [Fact]
    public void Past_the_first_parting_the_notable_lines_show_what_came_of_the_choice()
    {
        var failed = Failed(simulation =>
        {
            simulation.Log("started");
            var lost = simulation.Chance(0.9, () => "lost: the reply", "network");
            simulation.Log(lost ? "the reply LOST" : "the reply delivered");
            for (var i = 0; i < 5; i++)
                simulation.Trace($"waiting {i}");
            if (!lost)
                return Task.CompletedTask;
            simulation.Log("retrying");
            throw new TimeoutException("gave up");
        });
        var difference = Assert.Single(failed.Differences);
        Assert.Equal(("the reply LOST", "the reply delivered"), (difference.With?.Text, difference.Without?.Text));
        Assert.Equal("retrying", difference.NotableWith?.Text);
        Assert.Null(difference.NotableWithout);
        Assert.Contains("""
                             Then their notable lines part at:
                               with it:     0.000s  retrying
                               without it:  (its timeline had ended)
            """.ReplaceLineEndings("\n"), failed.Report() + "\n");
    }

    /// <summary>
    /// The run without the choice's notable line is shown as what it did instead only near the parting: one a while
    /// after, when nothing went wrong, is named as next, not shown as the counterpart. How near is
    /// <c>SimulationOptions.NearParting</c>, a second by default.
    /// </summary>
    [Theory]
    [InlineData(500, null, "without it:  1.500s  all well")]
    [InlineData(5000, null, "without it:  nothing notable within 1 s (next: 6.000s  all well)")]
    [InlineData(5000, 10.0, "without it:  6.000s  all well")]
    [InlineData(500, 0.25, "without it:  nothing notable within 250 ms (next: 1.500s  all well)")]
    public void The_run_withouts_notable_line_is_its_counterpart_only_near_the_parting(int laterMs, double? nearSeconds, string expected)
    {
        var options = nearSeconds is { } near ? SimulationOptions.Default with { NearParting = TimeSpan.FromSeconds(near) } : null;
        var failed = Failed(async simulation =>
        {
            var lost = simulation.Chance(0.9, () => "lost: the reply", "network");
            simulation.Log(lost ? "the reply LOST" : "the reply delivered");
            await simulation.Delay(TimeSpan.FromSeconds(1));
            if (lost)
            {
                simulation.Log("retrying");
                throw new TimeoutException("gave up");
            }
            await simulation.Delay(TimeSpan.FromMilliseconds(laterMs));
            simulation.Log("all well");
        }, options);
        Assert.Contains("""
                             Then their notable lines part at:
                               with it:     1.000s  retrying

            """.ReplaceLineEndings("\n") + new string(' ', 19) + expected + "\n", failed.Report() + "\n");
    }

    [Fact]
    public void A_run_failing_with_no_departure_says_so()
    {
        var failed = Failed(_ => throw new InvalidOperationException("always"));
        Assert.StartsWith("What made it fail: nothing out of the ordinary.", failed.Report());
    }

    /// <summary>Each choice is placed after the timeline line before it, and lines are notable or routine.</summary>
    [Fact]
    public void Choices_are_placed_in_the_timeline_whose_lines_are_notable_or_routine()
    {
        var failed = Failed(async simulation =>
        {
            simulation.Log("started");
            simulation.Trace("a message delivered");
            await simulation.Delay(TimeSpan.FromSeconds(1));
            if (simulation.Chance(0.9, () => "lost: the reply"))
                throw new InvalidOperationException("no reply");
        });
        Assert.Equal([("started", true), ("a message delivered", false)], failed.Lines.Select(l => (l.Text, l.Notable)));
        var choice = Assert.Single(failed.Choices);
        Assert.Equal(2, choice.AfterLine);
        Assert.Equal(TimeSpan.FromSeconds(1), choice.At);
        Assert.Equal("     1.000s  lost: the reply", choice.ToString());
    }
}
