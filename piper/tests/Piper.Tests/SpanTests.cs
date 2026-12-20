using Piper.Diagnostics;

namespace Piper.Tests;

/// <summary>
/// <c>Span&lt;T&gt;</c>, <c>ReadOnlySpan&lt;T&gt;</c> and other ref structs: .NET's span APIs called from Piper, spans in
/// Piper's own functions, and C#'s rules for them reported as Piper errors (PIP0426).
/// </summary>
public class SpanTests
{
    private static string Run(string program)
    {
        var result = Compilation.Compile(program);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Empty(result.Diagnostics);
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        return run.Output.ReplaceLineEndings("\n");
    }

    private static string Error(string program)
    {
        var result = Compilation.Compile(program);
        var error = Assert.Single(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal("PIP0426", error.Code);
        return error.Message;
    }

    [Fact]
    public void Spans_are_made_indexed_sliced_looped_over_and_given_to_dotnet()
    {
        var output = Run("""
            using System;
            using System.Text;

            fn Main() {
                let text = "12,34";
                let comma = text.IndexOf(',');
                PrintLine(int.Parse(text.AsSpan()[..<comma]));      // a slice, no string copied
                PrintLine(text.AsSpan().StartsWith("12"));          // a string is a ReadOnlySpan<char>
                let bytes = Encoding.UTF8.GetBytes(text);
                let span = bytes.AsSpan();
                span[0] = 65;                                        // a Span's items can be written
                PrintLine(Encoding.UTF8.GetString(bytes));
                mut total = 0;
                for b in span[1..2] { total += b; }
                PrintLine(total);
                PrintLine(span.Length);
                let shown = $"{text.AsSpan()[3..]}";                // a span of chars can be in a hole
                PrintLine(shown);
                PrintLine(span.SequenceEqual(Encoding.UTF8.GetBytes("A2,34")));
            }
            """);
        Assert.Equal("12\nTrue\nA2,34\n94\n5\n34\nTrue\n", output);
    }

    [Fact]
    public void Piper_functions_take_and_return_spans_with_cs_conversions()
    {
        var output = Run("""
            using System;

            fn Sum(values: ReadOnlySpan<int>) => int {
                mut s = 0;
                for v in values { s += v; }
                s
            }

            fn FirstTwo(values: Span<int>) => Span<int> = values[..<2];

            fn Count(text: ReadOnlySpan<char>, c: char) => int {
                mut n = 0;
                for ch in text { if ch == c { n += 1; } }
                n
            }

            fn Main() {
                let numbers = [1, 2, 3].ToArray();
                PrintLine(Sum(numbers));               // an array is a span
                PrintLine(Sum(FirstTwo(numbers)));     // a Span<int> is a ReadOnlySpan<int>
                PrintLine(Count("banana", 'a'));       // a string is a ReadOnlySpan<char>
                let first = if numbers.Length > 0 { numbers.AsSpan()[0] } else { 0 };
                PrintLine(match numbers.AsSpan() { [a, b, ..._] => a + b, _ => 0 });
                PrintLine(first);
                let length = (s: ReadOnlySpan<int>) => s.Length;   // .NET's Func allows a ref struct
                PrintLine(length(numbers));
            }
            """);
        Assert.Equal("6\n3\n3\n3\n1\n3\n", output);
    }

    [Theory]
    [InlineData("fn F(xs: int[]) => int { let s = xs.AsSpan(); let f = () => s.Length; f() }", "which a lambda or local function can't use from outside it")]
    [InlineData("fn F(xs: int[]) => int { let s = xs.AsSpan(); fn Local() => int = s.Length; Local() }", "which a lambda or local function can't use from outside it")]
    [InlineData("fn F(xs: int[]) => int { let s = xs.AsSpan(); let l = [s]; l.Count }", "'List<Span<int>>' can't hold a Span<int>")]
    [InlineData("fn F(xs: int[]) => int { let s: Span<int>? = Some(xs.AsSpan()); 0 }", "'Span<int>?' can't hold a Span<int>")]
    [InlineData("fn F(xs: int[]) => int { let t = (xs.AsSpan(), 1); 0 }", "'(Span<int>, int)' can't hold a Span<int>")]
    [InlineData("fn F(xs: int[]) => int { PrintLine(xs.AsSpan()); 0 }", "PrintLine can't take a Span<int>")]
    [InlineData("fn F(xs: int[]) => string = $\"{xs.AsSpan()}\";", "can't be in a $\"…\" hole")]
    [InlineData("fn F(xs: int[]) => bool = xs.AsSpan() == xs.AsSpan();", "write 'a.SequenceEqual(b)'")]
    [InlineData("fn F(xs: int[]) => bool = xs.AsSpan() != xs.AsSpan();", "write '!a.SequenceEqual(b)'")]
    [InlineData("record R(s: Span<int>);", "'s' can't be a Span<int>: a ref struct lives only on the stack, so it can't be a field of a record; a Memory<int> can be")]
    [InlineData("class C(s: Span<int>) { }", "can't be a field of a class")]
    [InlineData("enum E { A(s: ReadOnlySpan<char>) }", "can't be a field of an enum variant; a ReadOnlyMemory<char> can be")]
    [InlineData("async fn F(xs: int[]) => Task<int> { let s = xs.AsSpan(); await Task.Delay(1); s.Length }", "can't be kept across an 'await'")]
    [InlineData("async fn F(xs: int[]) => Task<int> { let s = xs.AsSpan(); mut n = 0; while n < 2 { n += s.Length; await Task.Delay(1); } n }", "can't be kept across an 'await'")]
    [InlineData("async fn F(s: Span<int>) => Task<int> { await Task.Delay(1); 0 }", "which an async function can't take")]
    [InlineData("async fn F(xs: int[]) => Task<int> { mut n = 0; for x in xs.AsSpan() { await Task.Delay(1); n += x; } n }", "A 'for' over a Span<int> can't have an 'await' inside")]
    [InlineData("fn Id<T>(x: T) => T = x;\nfn F(xs: int[]) => int = Id(xs.AsSpan()).Length;", "'Id' can't take a Span<int> for a type parameter")]
    [InlineData("fn F(xs: int[]) => List<Span<int>> = [];", "'List<Span<int>>' can't hold a Span<int>")]
    [InlineData("fn F(xs: int[]) => object { let o: object = 1; Describe(xs.AsSpan()) }\nfn Describe(o: object) => object = o;", "so it can't be boxed to an object or an interface")]
    public void Where_a_ref_struct_cant_go_is_an_error(string declaration, string expected)
    {
        var message = Error($"using System;\nusing System.Collections.Generic;\nusing System.Threading.Tasks;\n{declaration}\nfn Main() {{}}");
        Assert.Contains(expected, message);
    }

    /// <summary>Every ref struct, not only spans: a <c>Utf8JsonReader</c> read in a loop.</summary>
    [Fact]
    public void Other_ref_structs_can_be_used_too()
    {
        var output = Run("""
            using System.Text;
            using System.Text.Json;

            fn CountNumbers(json: string) => int {
                mut reader = Utf8JsonReader(Encoding.UTF8.GetBytes(json));
                mut n = 0;
                while reader.Read() {
                    if reader.TokenType == JsonTokenType.Number { n += 1; }
                }
                n
            }

            fn Main() { PrintLine(CountNumbers("[1, 2, {\"a\": 3}]")); }
            """);
        Assert.Equal("3\n", output);
    }

    /// <summary>A <c>defer</c> is a finally block, not a lambda, so it can use a span; and a computed <c>prop</c> can make one.</summary>
    [Fact]
    public void A_defer_and_a_computed_prop_can_use_a_span()
    {
        var output = Run("""
            using System;

            class Pair(xs: int[]) { prop Total => int = xs.AsSpan()[0] + xs.AsSpan()[1]; }

            fn First(xs: int[]) => int {
                let s = xs.AsSpan();
                defer PrintLine(s.Length);
                s[0]
            }

            fn Main() {
                PrintLine(First([7].ToArray()));
                PrintLine(Pair([1, 2].ToArray()).Total);
            }
            """);
        Assert.Equal("1\n7\n3\n", output);
    }

    [Fact]
    public void A_stored_prop_cant_be_a_span()
    {
        var result = Compilation.Compile("using System;\nclass C() { prop S: Span<int> { get; set; } = Span<int>.Empty; }\nfn Main() {}");
        var error = Assert.Single(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal("PIP0426", error.Code);
        Assert.Contains("'S' can't be a Span<int>", error.Message);
    }

    [Fact]
    public void A_span_used_before_an_await_only_is_fine()
    {
        var output = Run("""
            using System;
            using System.Threading.Tasks;

            async fn Total(xs: int[]) => Task<int> {
                let s = xs.AsSpan();
                let n = s.Length;
                await Task.Delay(1);
                let again = xs.AsSpan();
                n + again[0]
            }

            async fn Main() { PrintLine(await Total([4, 5].ToArray())); }
            """);
        Assert.Equal("6\n", output);
    }
}
