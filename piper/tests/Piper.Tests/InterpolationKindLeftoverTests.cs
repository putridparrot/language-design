namespace Piper.Tests;

/// <summary>Enums in the holes of url$, shell$ and sql$, and an unclosed quote in a shell$ literal.</summary>
public class InterpolationKindLeftoverTests
{
    [Fact]
    public void A_fieldless_enum_goes_in_a_hole_as_its_text()
    {
        var result = Compilation.Compile("""
            using System;
            using Piper.Runtime;

            enum Status { Open, Closed }
            enum Swap { InnerHtml = "innerHTML", None = "none" }

            fn Main() {
                let s = Status.Open;
                let w = Swap.InnerHtml;
                PrintLine(url$"/issues?status={s}&swap={w}&day={DayOfWeek.Monday}");
                PrintLine(shell$"echo {s} {w}");
                let q = sql$"select * from issues where status = {s} and swap = {w}";
                PrintLine(string.Join(",", q.Parameters));
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("/issues?status=Open&swap=innerHTML&day=Monday\necho Open innerHTML\nOpen,innerHTML\n", run.Output.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void An_enum_with_fields_still_cant_go_in_a_hole()
    {
        var result = Compilation.Compile("""
            using Piper.Runtime;
            enum Shape { Circle(r: double), Empty }
            fn F(s: Shape) => Url = url$"/shapes/{s}";
            """);
        Assert.Equal(["PIP0402"], result.Diagnostics.Select(d => d.Code));
    }

    [Theory]
    [InlineData("fn F(m: string) => Shell = shell$\"git commit -m \\\"fix: {m}\";", '"')]
    [InlineData("fn F() => Shell = shell$\"echo 'unclosed\";", '\'')]
    public void An_unclosed_quote_in_a_shell_literal_is_an_error_at_the_quote(string code, char quote)
    {
        var program = "using Piper.Runtime;\n" + code;
        var diagnostic = Assert.Single(Compilation.Compile(program).Diagnostics);
        Assert.Equal("PIP0414", diagnostic.Code);
        Assert.Equal(quote.ToString(), program[diagnostic.Span.Start..diagnostic.Span.End]);
    }

    [Fact]
    public void Quotes_that_close_and_quotes_in_holes_are_fine()
    {
        var result = Compilation.Compile("""
            using Piper.Runtime;
            fn F(m: string) => Shell = shell$"git commit -m \"fix: {m}\" --author='{m}'";
            fn G() => Shell = shell$"echo {"\""}";
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
    }
}
