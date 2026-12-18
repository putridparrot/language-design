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
    public void An_optional_enum_or_a_list_of_them_goes_in_a_hole_as_text()
    {
        var result = Compilation.Compile("""
            using Piper.Runtime;

            enum Status { Open, Closed }
            enum Swap { InnerHtml = "innerHTML", OuterHtml = "outerHTML" }

            fn Main() {
                let some: Option<Status> = Some(Status.Closed);
                let none: Option<Status> = None;
                let swaps = [Swap.InnerHtml, Swap.OuterHtml];
                let q = sql$"select * from t where a = {some} and b = {none} and c in ({swaps})";
                PrintLine(q.Text);
                PrintLine(string.Join(",", q.Parameters));
                PrintLine(url$"/x?s={some}&n={none}&w={swaps}");
                PrintLine(shell$"echo {some} {none} {swaps}");
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal(
            "select * from t where a = @p0 and b = @p1 and c in (@p2, @p3)\nClosed,,innerHTML,outerHTML\n" +
            "/x?s=Closed&w=innerHTML&w=outerHTML\necho Closed innerHTML outerHTML\n",
            run.Output.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void A_dotnet_enum_goes_in_a_sql_hole_as_its_number()
    {
        var result = Compilation.Compile("""
            using System;
            using Piper.Runtime;

            fn Main() {
                let maybe: Option<DayOfWeek> = Some(DayOfWeek.Monday);
                let days = [DayOfWeek.Sunday, DayOfWeek.Saturday];
                let q = sql$"select * from t where a = {DayOfWeek.Friday} and b = {maybe} and c in ({days})";
                PrintLine(q.Text);
                PrintLine(string.Join(",", q.Parameters));
                PrintLine(q.Parameters[0].GetType().Name);
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("select * from t where a = @p0 and b = @p1 and c in (@p2, @p3)\n5,1,0,6\nInt32\n", run.Output.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void An_optional_newtype_or_a_list_of_them_goes_in_a_hole_as_its_values()
    {
        var result = Compilation.Compile("""
            using Piper.Runtime;

            newtype UserId = int;
            newtype Title = string;

            fn Main() {
                let seller: Option<UserId> = Some(UserId(7));
                let nobody: Option<UserId> = None;
                let ids = [UserId(1), UserId(2)];
                let titles = [Title("lamp"), Title("chair")];
                let q = sql$"select * from lots where seller = {seller} and buyer = {nobody} and id in ({ids}) and title in ({titles})";
                PrintLine(q.Text);
                PrintLine(string.Join(",", q.Parameters));
                PrintLine(q.Parameters[0].GetType().Name);
                PrintLine(url$"/lots?seller={seller}&buyer={nobody}&title={titles}");
                PrintLine(shell$"echo {seller} {nobody} {titles}");
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal(
            "select * from lots where seller = @p0 and buyer = @p1 and id in (@p2, @p3) and title in (@p4, @p5)\n7,,1,2,lamp,chair\nInt32\n" +
            "/lots?seller=7&title=lamp&title=chair\necho 7 lamp chair\n",
            run.Output.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void An_optional_newtype_of_what_cant_go_in_a_hole_is_still_an_error()
    {
        var result = Compilation.Compile("""
            using Piper.Runtime;
            record Point(x: int, y: int);
            newtype Place = Point;
            fn F(p: Option<Place>) => Sql = sql$"select * from t where p = {p}";
            """);
        Assert.Equal(["PIP0402"], result.Diagnostics.Select(d => d.Code));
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
