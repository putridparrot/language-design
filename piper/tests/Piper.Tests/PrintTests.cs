namespace Piper.Tests;

/// <summary><c>Print</c> and <c>PrintLine</c>: C#'s <c>Console.Write</c> and <c>Console.WriteLine</c>.</summary>
public class PrintTests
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
    public void Print_writes_without_a_newline_and_PrintLine_ends_the_line()
    {
        var output = Run("""
            record Point(x: int, y: int);
            fn Main() {
                Print("Name: ");
                PrintLine("Ada");
                Print(1);
                Print(' ');
                Print(Point(1, 2));
                PrintLine();
                PrintLine(Some(3));
                for i in 1..3 { Print(i); }
                PrintLine();
                Some("piped") ?> Print;
                PrintLine();
            }
            """);
        Assert.Equal("Name: Ada\n1 Point { x = 1, y = 2 }\nSome(3)\n123\npiped\n", output);
    }

    [Theory]
    [InlineData("fn Main() { Print(); }")]
    [InlineData("fn Main() { Print(1, 2); }")]
    [InlineData("fn Main() { PrintLine(1, 2); }")]
    public void They_take_one_value(string program) =>
        Assert.Equal(["PIP0205"], Compilation.Compile(program).Diagnostics.Select(d => d.Code));
}
