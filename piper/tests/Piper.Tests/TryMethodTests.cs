using System.Text.Json.Nodes;
using Piper.LanguageServer;

namespace Piper.Tests;

/// <summary>
/// A .NET <c>Try…</c> method called without its final <c>out</c> argument gives an optional: <c>int.TryParse(text)</c> is
/// an <c>int?</c>. (Golden/try_methods.piper covers what it compiles to.)
/// </summary>
public class TryMethodTests
{
    private const string Usings = """
        using System;
        using System.Collections.Generic;
        using System.Collections.Concurrent;
        using System.IO;
        using System.Linq;
        using System.Linq.Expressions;
        using System.Threading;
        using System.Threading.Tasks;

        """;

    private static CompilationResult Compile(string body) => Compilation.Compile(Usings + "fn Main() {\n" + body + "\n}");

    private static string Run(string body)
    {
        var result = Compile(body);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors) + "\n\n" + result.CSharp);
        return run.Output.ReplaceLineEndings("\n").TrimEnd('\n');
    }

    [Theory]
    [InlineData("let n: int? = int.TryParse(\"42\"); PrintLine(n);", "Some(42)")]
    [InlineData("PrintLine(int.TryParse(\"\"));", "None")]
    [InlineData("let text: string? = None; PrintLine(int.TryParse(text));", "None")]
    [InlineData("PrintLine(\"5\" |> int.TryParse);", "Some(5)")]
    [InlineData("PrintLine(StringReader(\"7\\nx\").ReadLine() ?> int.TryParse ?? 0);", "7")]
    [InlineData("PrintLine(StringReader(\"\").ReadLine() ?> int.TryParse ?? 0);", "0")]
    [InlineData("PrintLine(DateOnly.TryParse(\"2026-12-29\")?.Year ?? 0);", "2026")]
    [InlineData("PrintLine(int.TryParse(s: \"3\"));", "Some(3)")]
    // An extension method, and an instance one beside extensions of other names.
    [InlineData("let xs = List<int>([1, 2, 3]); PrintLine(xs.TryGetNonEnumeratedCount());", "Some(3)")]
    [InlineData("let d = ConcurrentDictionary<string, int>(); d[\"a\"] = 1; PrintLine($\"{d.TryRemove(\"a\")} {d.TryRemove(\"a\")}\");", "Some(1) None")]
    [InlineData("let d = Dictionary<string, int>(); d[\"a\"] = 1; let r: IReadOnlyDictionary<string, int> = d; PrintLine(r.TryGetValue(\"a\"));", "Some(1)")]
    // One in another's argument, in a chain of conditions, and awaited arguments.
    [InlineData("let d = Dictionary<int, string>(); d[1] = \"one\"; PrintLine(d.TryGetValue(int.TryParse(\"1\") ?? 0) ?? \"none\");", "one")]
    [InlineData("let ok = int.TryParse(\"1\") == Some(1) && int.TryParse(\"x\") is None; PrintLine(ok);", "True")]
    public void Gives_an_optional(string body, string output) => Assert.Equal(output, Run(body));

    [Fact]
    public void An_awaited_argument_works()
    {
        var result = Compilation.Compile(Usings + "async fn Main() => Task { PrintLine(int.TryParse(await Task.FromResult(\"8\"))); }");
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Equal("Some(8)", Runner.Run(result.Files).Output.Trim());
    }

    /// <summary>It's called only where nothing takes the arguments as they're written, so other calls mean what they did.</summary>
    [Theory]
    [InlineData("let d = Dictionary<string, int>(); let added: bool = d.TryAdd(\"a\", 1); PrintLine(added);", "True")]
    [InlineData("let ok: bool = int.TryParse(\"4\", out let n); PrintLine($\"{ok} {n}\");", "True 4")]
    [InlineData("PrintLine(int.TryParse(\"4\", out _));", "True")]
    public void Other_calls_are_as_they_were(string body, string output) => Assert.Equal(output, Run(body));

    [Theory]
    // Neither form takes these: one error, about the call as it's written.
    [InlineData("PIP0274", "let n = int.TryParse(5);", "accepts arguments (int)")]
    [InlineData("PIP0274", "let n = int.TryParse();", "accepts arguments ()")]
    [InlineData("PIP0274", "let d = Dictionary<string, int>(); let n = d.TryGetValue(1);", "accepts arguments (int)")]
    // Only Try… methods: TryFormat's `out` isn't its last parameter, and DivRem's name doesn't say it can fail.
    [InlineData("PIP0274", "let r = Math.DivRem(7);", "Math.DivRem")]
    [InlineData("PIP0397", "let f: Expression<Func<string, int?>> = t => int.TryParse(t); PrintLine(f);", "'int.TryParse' without its 'out' argument")]
    public void Mistakes_are_reported_once(string code, string body, string message)
    {
        var diagnostic = Assert.Single(Compile(body).Diagnostics);
        Assert.Equal(code, diagnostic.Code);
        Assert.Contains(message, diagnostic.Message);
    }

    [Fact]
    public void It_isnt_a_bool() => Assert.False(Compile("if int.TryParse(\"1\") { PrintLine(1); }").Success);

    /// <summary>Checks that look for .NET calls see it: a queue changed from several threads is still a data race.</summary>
    [Fact]
    public void Data_races_are_still_found()
    {
        string[] Codes(string call) =>
            [.. Compile($"let q = Queue<int>([1]); Parallel.For(0, 10, i => {{ {call}; }});").Diagnostics.Select(d => d.Code)];
        var before = Codes("q.TryDequeue(out _)");
        Assert.NotEmpty(before);
        Assert.Equal(before, Codes("q.TryDequeue()"));
    }

    [Fact]
    public async Task Hover_shows_the_optional()
    {
        const string text = "fn Main() { let age = int.TryParse(\"1\"); PrintLine(age); }";
        var server = new PiperLanguageServer(_ => Task.CompletedTask);
        await server.HandleAsync("textDocument/didOpen", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = "file:///try.piper", ["languageId"] = "piper", ["version"] = 1, ["text"] = text },
        });
        var hover = await server.HandleAsync("textDocument/hover", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = "file:///try.piper" },
            ["position"] = new JsonObject { ["line"] = 0, ["character"] = text.IndexOf("age", StringComparison.Ordinal) },
        });
        Assert.Contains("age: int?", hover!["contents"]!["value"]!.GetValue<string>());
    }
}
