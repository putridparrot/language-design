using Piper.Runtime;

namespace Piper.Tests;

/// <summary>
/// What a failed simulation did differently from the calmest run: each of its choices that wasn't the calmest, labelled
/// where it was drawn (<c>Chance</c>, <c>Between</c>, <c>Choosing</c>) or named by its kind, and its timeline's lines,
/// notable (<c>Log</c>) or routine (<c>Trace</c>). Recorded only by replaying a failure's shrunk run.
/// </summary>
public class SimulationChoiceTests
{
    private static SimulationFailedException Failed(Func<PiperSimulation, Task> body) =>
        Assert.Throws<SimulationFailedException>(() => PiperSimulation.Explore(100, body, seed: 1));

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

    /// <summary>A flag's answer, chosen by the run, says which flag and how it differs from its configuration.</summary>
    [Fact]
    public void A_flags_answer_says_what_it_was_and_what_was_configured()
    {
        var flags = new ConfiguredFeatureFlags([("new-checkout", "off")]);
        var failed = Failed(_ =>
            flags.IsOn("new-checkout", "ann") ? throw new InvalidOperationException("the new checkout broke") : Task.CompletedTask);
        Assert.Equal("flag new-checkout for ann: on, not off as configured", Assert.Single(failed.Choices).Label);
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
