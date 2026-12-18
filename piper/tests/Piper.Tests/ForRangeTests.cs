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

    [Theory]
    [InlineData("fn Main() { for c in 'a'..122 { } }")]
    [InlineData("fn Main() { for c in 97..'z' { } }")]
    public void Characters_count_only_to_characters(string source)
    {
        Assert.Contains("PIP0202", Compilation.Compile(source).Diagnostics.Select(d => d.Code));
    }
}
