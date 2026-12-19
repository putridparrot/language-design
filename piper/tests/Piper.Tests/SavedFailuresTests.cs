namespace Piper.Tests;

/// <summary>
/// piper.failures.json: a property test's smallest failing case, and a simulated test's failing seed, saved so every
/// later run tries them first; kept once they pass, until <c>--prune</c> removes those no test can replay.
/// </summary>
public sealed class SavedFailuresTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("piper-failures-").FullName;

    private string FilePath => Path.Combine(_folder, PiperFailures.FileName);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>Runs a program's tests with the failures file, as <c>piper test</c> does, and writes it afterwards.</summary>
    private (TestRunResult Run, PiperFailures Failures) Run(string program, int? seed = null, bool prune = false)
    {
        var result = Compilation.Compile(program, "props.piper", new CompilationOptions(LineDirectives: true, IncludeTests: true));
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var failures = PiperFailures.Load(FilePath);
        var run = Runner.RunTests(result.Files, references: result.References, seed: seed, failures: failures);
        Assert.Empty(run.Errors);
        if (prune)
            failures.Prune();
        failures.Write();
        return (run, failures);
    }

    private static string Failure(TestRunResult run) =>
        Assert.Single(run.Results).Failure ?? throw new Xunit.Sdk.XunitException("The test passed.");

    private const string Fails = """
        test "under fifty" for (x: int in 0..1000) {
            Assert(x < 50);
        }
        """;

    private const string Fixed = """
        test "under fifty" for (x: int in 0..1000) {
            Assert(x < 5000);
        }
        """;

    [Fact]
    public void A_failing_property_tests_smallest_case_is_saved_and_tried_first_next_run()
    {
        var (run, failures) = Run(Fails);
        var failure = Failure(run);
        Assert.Contains("x = 50", failure);
        Assert.Contains("Saved in piper.failures.json, so every run tries it first.", failure);
        Assert.Equal(1, failures.Added);

        var json = File.ReadAllText(FilePath);
        Assert.Contains("\"under fifty\"", json);
        Assert.Contains("\"shape\": \"x: int in …\"", json);
        Assert.Contains("\"values\": \"x = 50\"", json);

        // The next run tries it before any new case, and has nothing new to save.
        (run, failures) = Run(Fails);
        failure = Failure(run);
        Assert.StartsWith("Falsified by a case saved from an earlier run:", failure);
        Assert.Contains("x = 50", failure);
        Assert.DoesNotContain("Saved in", failure);
        Assert.Equal(0, failures.Added);
        Assert.Equal(json, File.ReadAllText(FilePath));
    }

    [Fact]
    public void A_saved_case_that_passes_is_kept_as_a_check_that_the_bug_stays_fixed()
    {
        Run(Fails);
        var json = File.ReadAllText(FilePath);

        var (run, _) = Run(Fixed);
        Assert.True(run.Success);
        Assert.Equal(json, File.ReadAllText(FilePath));

        // And still kept by pruning: the test is there, of the same shape.
        (run, _) = Run(Fixed, prune: true);
        Assert.True(run.Success);
        Assert.Equal(json, File.ReadAllText(FilePath));
    }

    [Fact]
    public void A_case_saved_for_another_shape_is_skipped_and_pruned()
    {
        Run(Fails);
        const string Long = """
            test "under fifty" for (x: long in 0..1000) {
                Assert(x < 5000);
            }
            """;

        var (run, failures) = Run(Long);
        Assert.True(run.Success);
        Assert.True(File.Exists(FilePath));

        (run, failures) = Run(Long, prune: true);
        Assert.True(run.Success);
        Assert.False(File.Exists(FilePath), "Pruning its only case deletes the file.");
    }

    [Fact]
    public void Pruning_removes_a_gone_tests_cases_but_keeps_those_a_filter_left_out()
    {
        Run(Fails + "\n" + Fails.Replace("under fifty", "also under fifty"));
        var failures = PiperFailures.Load(FilePath);
        Assert.Equal(2, failures.For("under fifty", "x: int in …").Count + failures.For("also under fifty", "x: int in …").Count);

        // Filtered to one test, the other's case is kept.
        var result = Compilation.Compile(Fixed + "\n" + Fixed.Replace("under fifty", "also under fifty"), "props.piper",
            new CompilationOptions(LineDirectives: true, IncludeTests: true));
        failures = PiperFailures.Load(FilePath);
        var run = Runner.RunTests(result.Files, filter: "also", references: result.References, failures: failures);
        Assert.True(run.Success);
        Assert.Equal(0, failures.Prune());

        // Gone, its case is pruned.
        (run, failures) = Run(Fixed, prune: true);
        Assert.True(run.Success);
        var json = File.ReadAllText(FilePath);
        Assert.Contains("\"under fifty\"", json);
        Assert.DoesNotContain("also under fifty", json);
    }

    [Fact]
    public void A_seed_repeats_one_run_without_the_file()
    {
        var (run, failures) = Run(Fails, seed: 1234);
        Assert.DoesNotContain("Saved in", Failure(run));
        Assert.Equal(0, failures.Added);
        Assert.False(File.Exists(FilePath));

        Run(Fails);
        var (again, _) = Run(Fails, seed: 1234);
        Assert.StartsWith("Falsified after", Failure(again));
    }

    [Fact]
    public void A_simulated_tests_failing_seed_is_saved_and_tried_first()
    {
        const string Program = """
            using System;

            test "rarely three" simulate runs 500 {
                Assert(Random().Next(20) != 3);
            }
            """;
        var (run, failures) = Run(Program);
        var failure = Failure(run);
        Assert.Contains("Saved in piper.failures.json, so every run tries it first.", failure);
        Assert.Equal(1, failures.Added);
        var json = File.ReadAllText(FilePath);
        Assert.Contains("\"shape\": \"simulate\"", json);
        Assert.Contains("\"seed\":", json);

        (run, failures) = Run(Program);
        Assert.StartsWith("A seed saved in piper.failures.json by an earlier run:", Failure(run));
        Assert.Equal(0, failures.Added);
    }

    [Fact]
    public void A_file_piper_cant_read_says_so()
    {
        File.WriteAllText(FilePath, "{ not json");
        var ex = Assert.Throws<InvalidDataException>(() => PiperFailures.Load(FilePath));
        Assert.Contains("isn't a failures file Piper can read", ex.Message);
    }
}
