namespace Piper.Tests;

/// <summary>Regex literals: <c>re"\d+"</c> is a checked <c>Regex</c>, and as a pattern binds its named groups.</summary>
public class RegexTests
{
    private static string Run(string program)
    {
        var result = Compilation.Compile(program);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        return run.Output.ReplaceLineEndings("\n");
    }

    [Fact]
    public void A_literal_is_a_regex_written_raw()
    {
        var output = Run("""
            fn Main() {
                let digits = re"\d+";
                PrintLine(digits.Matches("a1b22c333").Count);
                PrintLine(re"[aeiou]{1,2}".Replace("queue", "_"));
                PrintLine(re"say \"(\w+)\"".IsMatch("say \"hi\""));
            }
            """);
        Assert.Equal("3\nq__\nTrue\n", output);
    }

    [Fact]
    public void A_pattern_binds_its_named_groups_in_match_is_and_let_else()
    {
        var output = Run("""
            fn Describe(line: string) => string = match line {
                re"^(?<year>\d{4})-(?<month>\d\d)$"(year, month) => $"year {year}, month {month}",
                re"^\d+$" => "a number",
                _ => "something else",
            };

            fn Year(line: string) => int {
                let re"(?<y>\d{4})"(y) = line else { return 0; };
                return int.Parse(y);
            }

            fn Main() {
                PrintLine(Describe("2026-12"));
                PrintLine(Describe("42"));
                PrintLine(Describe("hello"));
                if "v1.2" is re"v(?<major>\d+)\.(?<minor>\d+)"(major, minor) {
                    PrintLine($"{major} and {minor}");
                }
                PrintLine(Year("in 1999"));
                PrintLine(Year("never"));
            }
            """);
        Assert.Equal("year 2026, month 12\na number\nsomething else\n1 and 2\n1999\n0\n", output);
    }

    [Fact]
    public void A_match_on_regexes_alone_needs_a_catch_all()
    {
        var result = Compilation.Compile("""fn F(s: string) => int = match s { re"a" => 1, re"b" => 2 };""");
        Assert.Equal(["PIP0230"], result.Diagnostics.Select(d => d.Code));
    }

    [Fact]
    public void An_arm_after_a_catch_all_is_unreachable()
    {
        var result = Compilation.Compile("""fn F(s: string) => int = match s { _ => 1, re"b" => 2 };""");
        Assert.Equal(["PIP0231"], result.Diagnostics.Select(d => d.Code));
    }

    [Theory]
    [InlineData("""fn F() { let r = re"(ab"; }""", "PIP0518", "Not enough )'s")]
    [InlineData("""fn F() { let r = re"a{2,1}"; }""", "PIP0518", "Illegal {x,y}")]
    [InlineData("""fn F(s: string) => bool = s is re"(?<a>x)"(b);""", "PIP0519", "no group named 'b' (it has 'a')")]
    [InlineData("""fn F(n: int) => bool = n is re"\d";""", "PIP0519", "matches a 'string', not a 'int'")]
    [InlineData("""fn F(p: (string, int)) => bool = p is (re"a", 1);""", "PIP0519", "must be the whole pattern")]
    [InlineData("""fn F(s: string) => bool = s is "a" | re"b";""", "PIP0519", "must be the whole pattern")]
    public void Wrong_regexes_are_errors(string program, string code, string message)
    {
        var diagnostic = Assert.Single(Compilation.Compile(program).Diagnostics);
        Assert.Equal(code, diagnostic.Code);
        Assert.Contains(message, diagnostic.Message);
    }

    [Fact]
    public void An_invalid_regex_is_reported_where_dotnet_found_it()
    {
        var diagnostic = Assert.Single(Compilation.Compile("""fn F() { let r = re"ab)c"; }""").Diagnostics);
        Assert.Equal("PIP0518", diagnostic.Code);
        Assert.Equal(")", diagnostic.Source!.ToString(diagnostic.Span));
    }

    [Fact]
    public void An_unterminated_literal_is_an_error()
    {
        Assert.Contains(Compilation.Compile("fn F() { let r = re\"abc\n; }").Diagnostics, d => d.Code == "PIP0002" || d.Message.Contains("nterminated"));
    }
}
