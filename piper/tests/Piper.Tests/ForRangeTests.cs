namespace Piper.Tests;

/// <summary><c>for i in a..b</c> and <c>a..&lt;b</c>: counting over integers and characters.</summary>
public class ForRangeTests
{
    private static string Run(string source)
    {
        var result = Compilation.Compile("using System;\nusing System.Collections.Generic;\n" + source);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Empty(result.Diagnostics);
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        return run.Output.ReplaceLineEndings("\n");
    }

    [Fact]
    public void A_range_ending_at_the_largest_value_stops_there()
    {
        var output = Run("""
            fn Top() => int = int.MaxValue;

            fn Main() {
                mut count = 0;
                for i in (int.MaxValue - 1)..int.MaxValue { count += 1; if count > 4 { break; } }
                PrintLine(count);
                count = 0;
                for i in (long.MaxValue - 2)..long.MaxValue { count += 1; if count > 4 { break; } }
                PrintLine(count);
                count = 0;
                for c in ((char)65534)..char.MaxValue { count += 1; if count > 4 { break; } }
                PrintLine(count);
                // A `continue` still moves on, and a lambda still sees its own pass's value.
                count = 0;
                let seen = List<Func<int>>();
                for i in (Top() - 2)..Top() {
                    seen.Add(() => i);
                    if i == Top() - 1 { continue; }
                    count += 1;
                    if count > 4 { break; }
                }
                PrintLine($"{count} {seen.Count} {seen[2]() == Top()}");
            }
            """);
        Assert.Equal("2\n3\n2\n2 3 True\n", output);
    }

    [Fact]
    public void A_range_worked_out_at_run_time_counts_as_before()
    {
        var output = Run("""
            fn Main() {
                mut s = "";
                let n = 4;
                for i in 1..n { s += $"{i}"; }
                s += "|";
                let none = 0;
                for i in 1..none { s += $"{i}"; }
                for i in 0..<n { s += $"{i}"; }
                PrintLine(s);
            }
            """);
        Assert.Equal("1234|0123\n", output);
    }

    [Fact]
    public void A_range_of_characters_counts_characters()
    {
        var output = Run("""
            fn Main() {
                mut s = "";
                for c in 'a'..'e' { s += c.ToString(); }
                for c in 'x'..<'z' { s += c.ToString(); }
                let last = 'C';
                for c in 'A'..last { s += c.ToString(); }
                PrintLine(s);
            }
            """);
        Assert.Equal("abcdexyABC\n", output);
    }

    [Fact]
    public void A_surrogate_on_its_own_survives_into_the_CSharp()
    {
        var output = Run("""
            fn Main() {
                PrintLine((int)'\uD800');
                let s = "a\uDC00b\u0007";
                PrintLine($"{s.Length} {(int)s[1]} {(int)s[3]}");
                for c in '\uFFFE'..'\uFFFF' { PrintLine((int)c); }
            }
            """);
        Assert.Equal("55296\n4 56320 7\n65534\n65535\n", output);
    }

    [Fact]
    public void By_steps_up_or_down_and_never_passes_the_end()
    {
        var output = Run("""
            fn Line(xs: List<string>) => string = string.Join(" ", xs);

            fn Main() {
                mut xs = List<string>();
                for i in 0..<10 by 3 { xs.Add($"{i}"); }
                xs.Add("|");
                for i in 0..9 by 3 { xs.Add($"{i}"); }
                xs.Add("|");
                for i in 0..10 by 3 { xs.Add($"{i}"); }
                xs.Add("|");
                for i in 10..0 by -2 { xs.Add($"{i}"); }
                xs.Add("|");
                for i in 10..<0 by -3 { xs.Add($"{i}"); }
                xs.Add("|");
                for c in 'a'..'k' by 3 { xs.Add(c.ToString()); }
                xs.Add("|");
                for c in 'z'..'u' by -2 { xs.Add(c.ToString()); }
                PrintLine(Line(xs));
            }
            """);
        Assert.Equal("0 3 6 9 | 0 3 6 9 | 0 3 6 9 | 10 8 6 4 2 0 | 10 7 4 1 | a d g j | z x v\n", output);
    }

    [Fact]
    public void A_step_worked_out_at_run_time_is_evaluated_once_after_the_ends()
    {
        var output = Run("""
            fn Say(label: string, value: int) => int { PrintLine(label); value }

            fn Main() {
                mut s = "";
                let k = -4;
                for i in 3..-9 by k { s += $"{i} "; }
                let up: long = 2000000000;
                for i in 0..5000000000L by up { s += $"{i} "; }
                let by = 5;
                for i in 0..10 by by { s += $"{i} "; }
                PrintLine(s.TrimEnd());
                for i in Say("start", 0)..Say("end", 4) by Say("step", 2) { PrintLine(i); }
                let zero = 0;
                try {
                    for i in 0..10 by zero { PrintLine("never"); }
                } catch (e: ArgumentOutOfRangeException) {
                    PrintLine("a zero step throws");
                }
            }
            """);
        Assert.Equal("""
            3 -1 -5 -9 0 2000000000 4000000000 0 5 10
            start
            end
            step
            0
            2
            4
            a zero step throws

            """, output);
    }

    [Fact]
    public void A_step_stops_at_the_types_limits_rather_than_wrapping()
    {
        var output = Run("""
            fn Main() {
                mut s = "";
                for i in (int.MaxValue - 5)..int.MaxValue by 2 { s += $"{i - int.MaxValue} "; }
                for i in (int.MinValue + 5)..int.MinValue by -2 { s += $"{i - int.MinValue} "; }
                for i in int.MinValue..int.MaxValue by int.MaxValue { s += $"{i} "; }
                for i in (long.MaxValue - 1)..long.MaxValue by long.MaxValue { s += $"{i == long.MaxValue - 1} "; }
                // A `continue` still steps, and a lambda sees its own pass's value.
                let seen = List<Func<int>>();
                for i in 0..<10 by 4 {
                    if i == 4 { continue; }
                    seen.Add(() => i);
                }
                PrintLine($"{s}| {seen[0]()} {seen[1]()}");
            }
            """);
        Assert.Equal("-5 -3 -1 5 3 1 -2147483648 -1 2147483646 True | 0 8\n", output);
    }

    [Theory]
    [InlineData("fn Main() { for i in 0..10 by 0 { } }", "PIP0418")]
    [InlineData("fn Main() { for i in 0..10 by 1 - 1 { } }", "PIP0418")]
    [InlineData("fn Main() { let xs: System.Collections.Generic.List<int> = [1]; for x in xs by 2 { } }", "PIP0417")]
    [InlineData("fn Main() { for i in ..10 by 2 { } }", "PIP0379")]
    [InlineData("fn Main() { for c in 'a'..'z' by 'b' { } }", "PIP0202")]
    [InlineData("fn Main() { for i in 0..10 by 2.5 { } }", "PIP0202")]
    public void A_step_that_cant_be_is_an_error(string source, string code)
    {
        Assert.Contains(code, Compilation.Compile(source).Diagnostics.Select(d => d.Code));
    }

    [Theory]
    [InlineData("fn Main() { for i in 5..1 { } }", true)]
    [InlineData("fn Main() { for i in 0..10 by -1 { } }", true)]
    [InlineData("fn Main() { for i in 10..0 by 2 { } }", true)]
    [InlineData("fn Main() { for i in 10..0 by -1 { } }", false)]
    [InlineData("fn Main() { for i in 3..<3 { } }", false)]
    [InlineData("fn Main() { let n = 0; for i in 5..n { } }", false)]
    public void A_constant_range_that_runs_no_times_is_a_warning(string source, bool warns)
    {
        var codes = Compilation.Compile(source).Diagnostics.Select(d => d.Code).ToList();
        Assert.Equal(warns, codes.Contains("PIP0419"));
    }

    [Theory]
    [InlineData("fn Main() { for c in 'a'..122 { } }")]
    [InlineData("fn Main() { for c in 97..'z' { } }")]
    public void Characters_count_only_to_characters(string source)
    {
        Assert.Contains("PIP0202", Compilation.Compile(source).Diagnostics.Select(d => d.Code));
    }
}
