namespace Piper.Tests;

/// <summary>PIP0413: a disposable made here and never disposed.</summary>
public class UndisposedTests
{
    private const string Prelude = """
        using System.IO;
        using System.Threading;

        class Owner(reader: StreamReader) {}

        """;

    private static List<string> Warnings(string code)
    {
        var result = Compilation.Compile(Prelude + code);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        return [.. result.Diagnostics.Where(d => d.Code == "PIP0413").Select(d => d.Message)];
    }

    [Fact]
    public void A_variable_only_read_from_is_a_warning()
    {
        var message = Assert.Single(Warnings("fn F(p: string) => string { let reader = StreamReader(p); return reader.ReadToEnd(); }"));
        Assert.StartsWith("'reader' holds a StreamReader that's never disposed", message);
    }

    [Fact]
    public void A_construction_thrown_away_is_a_warning()
    {
        var message = Assert.Single(Warnings("fn F() { CancellationTokenSource(); }"));
        Assert.StartsWith("This CancellationTokenSource is made and dropped", message);
    }

    [Theory]
    [InlineData("fn F(p: string) => string { using let reader = StreamReader(p); return reader.ReadToEnd(); }")]
    [InlineData("fn F(p: string) => string { let reader = StreamReader(p); defer reader.Dispose(); return reader.ReadToEnd(); }")]
    [InlineData("fn F(p: string) { let reader = StreamReader(p); PrintLine(reader.ReadLine()); reader.Close(); }")]
    [InlineData("fn F(p: string) => StreamReader { let reader = StreamReader(p); return reader; }")]
    [InlineData("fn F(p: string) => Owner { let reader = StreamReader(p); return Owner(reader); }")]
    [InlineData("fn F(p: string) => () => string { let reader = StreamReader(p); return () => reader.ReadToEnd(); }")]
    [InlineData("fn F(p: string) { mut reader = StreamReader(p); PrintLine(reader.ReadLine()); }")]
    [InlineData("fn F() => int { let stream = MemoryStream(); return stream.Capacity; }")]
    [InlineData("fn F(p: string) => FileStream { return File.OpenRead(p); }")]
    public void A_value_disposed_handed_on_or_needing_no_disposal_is_not_a_warning(string code)
    {
        Assert.Empty(Warnings(code));
    }
}
