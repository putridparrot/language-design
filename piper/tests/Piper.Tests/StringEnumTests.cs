namespace Piper.Tests;

/// <summary>String enums: <c>enum Swap { InnerHtml = "innerHTML", None = "none" }</c>, whose variants are their text.</summary>
public class StringEnumTests
{
    private const string Swap = """
        using System.Text.Json;

        enum Swap { InnerHtml = "innerHTML", OuterHtml = "outerHTML", None = "none" }
        record Target(id: string, swap: Swap);

        """;

    private static string Run(string main)
    {
        var result = Compilation.Compile(Swap + main);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        return run.Output.ReplaceLineEndings("\n");
    }

    [Fact]
    public void A_variant_prints_parses_and_is_written_as_its_text()
    {
        var output = Run("""
            fn Main() {
                let s = Swap.OuterHtml;
                PrintLine($"hx-swap=\"{s}\", named {s.Name}");
                PrintLine(string.Join(", ", Swap.Values));
                PrintLine(Swap.Parse("innerHTML"));
                PrintLine(Swap.Parse("InnerHtml"));
                PrintLine(JsonSerializer.Serialize(Target("x", Swap.None)));
                PrintLine(JsonSerializer.Deserialize<Target>("{\"id\":\"y\",\"swap\":\"outerHTML\"}"));
            }
            """);
        Assert.Equal(
            "hx-swap=\"outerHTML\", named OuterHtml\ninnerHTML, outerHTML, none\nSome(innerHTML)\nNone\n" +
            "{\"id\":\"x\",\"swap\":\"none\"}\nSome(Target { id = y, swap = outerHTML })\n",
            output);
    }

    [Fact]
    public void It_is_matched_exhaustively_by_its_variants()
    {
        var result = Compilation.Compile(Swap + "fn F(s: Swap) => int = match s { Swap.InnerHtml => 1, Swap.None => 2 };");
        Assert.Equal(["PIP0230"], result.Diagnostics.Select(d => d.Code));
    }

    [Fact]
    public void Reading_text_that_names_no_variant_fails()
    {
        var output = Run("""
            fn Main() {
                try {
                    JsonSerializer.Deserialize<Target>("{\"id\":\"y\",\"swap\":\"OuterHtml\"}");
                } catch (e: JsonException) {
                    PrintLine(e.Message);
                }
            }
            """);
        Assert.StartsWith("'OuterHtml' isn't a variant of Swap", output);
    }

    [Theory]
    [InlineData("enum E { A = \"a\", B }", "'B' needs its text")]
    [InlineData("enum E { A = \"a\", B(x: int) = \"b\" }", "'B' has fields")]
    [InlineData("enum E<T> { A = \"a\", B = \"b\" }", "can't be generic")]
    [InlineData("enum E { A = \"a\", B = \"a\" }", "already has the text \"a\"")]
    [InlineData("enum E { A = \"\", B = \"b\" }", "can't be empty")]
    public void Wrong_string_enums_are_errors(string program, string message)
    {
        var diagnostic = Assert.Single(Compilation.Compile(program).Diagnostics);
        Assert.Equal("PIP0517", diagnostic.Code);
        Assert.Contains(message, diagnostic.Message);
    }
}
