namespace Piper.Tests;

/// <summary><c>retries: int? = 5</c>: a default .NET can't keep, which Piper gives in each call.</summary>
public class OptionalDefaultTests
{
    private static string[] Run(string program)
    {
        var result = Compilation.Compile("using System; using System.Text.Json; using System.Runtime.CompilerServices;\n" + program);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.Empty(run.Errors);
        return run.Output.Trim().ReplaceLineEndings("\n").Split('\n');
    }

    [Theory]
    [InlineData("F()", "1 5 x 9")]
    [InlineData("F(2)", "2 5 x 9")]
    [InlineData("F(2, null)", "2 -1 x 9")]
    [InlineData("F(label: null)", "1 5 none 9")]
    [InlineData("F(retries: 7, a: 3)", "3 7 x 9")]
    [InlineData("F(z: 0)", "1 5 x 0")]
    [InlineData("F(1, 2, \"q\", 4)", "1 2 q 4")]
    public void A_call_that_leaves_it_out_gives_it(string call, string expected) =>
        Assert.Equal([expected], Run($$"""
            fn F(a: int = 1, retries: int? = 5, label: string? = "x", z: int = 9) => string = $"{a} {retries ?? -1} {label ?? "none"} {z}";
            fn Main() { PrintLine({{call}}); }
            """));

    [Theory]
    [InlineData("bool? = true", "Some(True)")]
    [InlineData("char? = 'c'", "Some(c)")]
    [InlineData("long? = 5", "Some(5)")]
    [InlineData("double? = -1.5", "Some(-1.5)")]
    [InlineData("decimal? = 5.25m", "Some(5.25)")]
    [InlineData("DayOfWeek? = DayOfWeek.Friday", "Some(Friday)")]
    [InlineData("int? = Some(5)", "Some(5)")]
    [InlineData("int? = -N + 1", "Some(-4)")]
    [InlineData("int? = null", "None")]
    public void It_can_be_what_a_default_can(string field, string expected) =>
        Assert.Equal([$"R {{ x = {expected} }}"], Run($"const N = 5; record R(x: {field}); fn Main() {{ PrintLine(R()); }}"));

    [Fact]
    public void Methods_classes_and_traits_have_them()
    {
        Assert.Equal(["a 5 2", "a -1 2", "sub 5 2", "sub 5 4", "q", "5", "5", "6", "5", "5", "7", "50", "60", "8", "5 0", "1 2"], Run("""
            class Shop(name: string, retries: int? = 5, z: int = 2) { fn Say() => string = $"{name} {retries ?? -1} {z}"; }
            class Sub(): Shop("sub") { }
            class Named(): Shop(z: 4, name: "sub") { }
            class A(n: int? = 5) { A(x: string): this() { PrintLine(x); } A() { } fn Say() => int = n ?? -1; }
            trait T { fn S(a: int? = 5) => int; }
            class C(): T { fn S(a: int? = 6) => int = a ?? -1; }
            extend int: T { fn S(a: int? = 7) => int = a ?? -1; }
            fn G<X: T>(x: X) => int = x.S();
            class V() { virtual fn S(a: int? = 5) => int = a ?? -1; }
            class W(): V() { override fn S(a: int? = 6) => int = (a ?? -1) * 10; }
            fn P(a: int? = 5, params xs: int[]) => string = $"{a ?? -1} {xs.Length}";
            fn Main() {
                PrintLine(Shop("a").Say()); PrintLine(Shop("a", null).Say()); PrintLine(Sub().Say()); PrintLine(Named().Say());
                PrintLine(A("q").Say());
                let t: T = C();
                PrintLine(t.S()); PrintLine(C().S()); PrintLine(G(C())); PrintLine(G(1)); PrintLine(1.S());
                let v: V = W();
                PrintLine(v.S()); PrintLine(W().S());
                fn Local(a: int? = 8) => int = a ?? -1;
                PrintLine(Local());
                PrintLine(P()); PrintLine(P(1, 2, 3));
            }
            """));
    }

    /// <summary>JSON makes a record with its defaults, then sets what's sent: null is None, and isn't left out.</summary>
    [Theory]
    [InlineData("")]
    [InlineData(" requires a > 0")]
    public void Json_that_leaves_one_out_has_the_default(string requires)
    {
        Assert.Equal(["""{"a":1,"n":5,"d":1.5}""", "R { a = 2, n = Some(5), d = Some(1.5) }", "R { a = 2, n = None, d = Some(1.5) }", "R { a = 2, n = Some(8), d = Some(1.5) }", "S { n = Some(3) }"], Run($$""""
            record R(a: int, n: int? = 5, d: decimal? = 1.5m){{requires}};
            record struct S(n: int? = 3);
            fn Read(text: string) { PrintLine(JsonSerializer.Deserialize<R>(text) ?? R(9)); }
            fn Main() {
                PrintLine(JsonSerializer.Serialize(R(1)));
                Read("""{"a":2}"""); Read("""{"a":2,"n":null}"""); Read("""{"a":2,"n":8}""");
                PrintLine(JsonSerializer.Deserialize<S>("{}"));
            }
            """"));
    }

    /// <summary>A variant's too: one with invariants is checked with what's sent, not with its defaults.</summary>
    [Fact]
    public void An_enum_variants_field_has_one()
    {
        Assert.Equal(["Wait { a = 1, days = Some(7), rate = Some(1.5) }", "Wait { a = 2, days = None, rate = Some(1.5) }", "Only { n = Some(3) }", "Pick { x = 4, size = Some(5) }",
            """{"kind":"Wait","a":1,"days":7,"rate":1.5}""",
            "Wait { a = 1, days = Some(7), rate = Some(1.5) }", "Wait { a = 6, days = None, rate = Some(1.5) }", "Only { n = Some(3) }",
            "Range { low = 1, high = Some(9) }", "Range { low = 1, high = None }", "Range { low = 1, high = Some(2) }", "bad", "bad",
            "Low { x = 3, y = Some(4) }"], Run(""""
            enum E { Wait(a: int = 1, days: int? = 7, rate: decimal? = 1.5m), Only(n: int? = 3), None2, Range(low: int, high: int? = 9) requires low > 0 requires (high ?? 100) > low }
            enum G<T> { Pick(x: T, size: int? = 5), Low(x: T, y: int? = 4) requires (y ?? 0) > 0 }
            fn Read(text: string) {
                try { PrintLine(JsonSerializer.Deserialize<E>(text) ?? E.None2); } catch (e: JsonException) { PrintLine("bad"); }
            }
            fn Main() {
                PrintLine(E.Wait()); PrintLine(E.Wait(days: null, a: 2)); PrintLine(E.Only()); PrintLine(G.Pick(4));
                PrintLine(JsonSerializer.Serialize<E>(E.Wait()));
                Read("""{"kind":"Wait"}"""); Read("""{"kind":"Wait","a":6,"days":null}"""); Read("""{"kind":"Only"}""");
                Read("""{"kind":"Range","low":1}"""); Read("""{"kind":"Range","low":1,"high":null}"""); Read("""{"kind":"Range","low":1,"high":2}""");
                Read("""{"kind":"Range","low":10}"""); Read("""{"kind":"Range"}""");
                PrintLine(JsonSerializer.Deserialize<G<int>>("""{"kind":"Low","x":3}""") ?? G.Pick(0));
            }
            """"));
    }

    /// <summary>C# has to give it, rather than have a null it wasn't told of; a class has a constructor without it.</summary>
    [Fact]
    public void CSharp_isnt_given_null_for_it()
    {
        var result = Compilation.Compile("fn F(a: int = 1, n: int? = 5, z: int = 9) => string = $\"{a} {n ?? -1} {z}\"; class A(n: int? = 5, z: int = 2) { fn Say() => string = $\"{n ?? -1} {z}\"; }", "lib.piper");
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        CSharpBuildResult With(string csharp) => Runner.Build([.. result.Files, new GeneratedFile("Use.cs", $"static class Use {{ static string X() => {csharp}; }}")]);
        Assert.Empty(With("Lib.F(1, Piper.Runtime.Option<int>.Some(2))").Errors);
        Assert.Empty(With("new A().Say()").Errors);
        Assert.Contains("CS7036", Assert.Single(With("Lib.F()").Errors));
    }

    [Theory]
    [InlineData("fn F(o: object? = \"x\") { }", "PIP0345", "Write 'o: object? = null'")]
    [InlineData("fn F(o: int? = \"x\") { }", "PIP0202", "")]
    [InlineData("fn G() => int = 1; fn F(o: int? = G()) { }", "PIP0345", "must be a constant")]
    [InlineData("fn F([System.Runtime.CompilerServices.CallerLineNumber] line: int = 0, a: int? = 5) { }", "PIP0331", "it has to come after any optional whose default isn't null")]
    public void What_it_cant_be_is_an_error(string program, string code, string message)
    {
        var error = Assert.Single(Compilation.Compile(program + " fn Main() { }").Diagnostics);
        Assert.Equal(code, error.Code);
        Assert.Contains(message, error.Message);
    }
}
