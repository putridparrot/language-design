namespace Piper.Tests;

/// <summary>
/// <c>requires</c> checked against what the code around a call knows (PIP0425, a warning): a call whose condition can't
/// hold on the path it's on, from conditions, early exits, patterns, the function's own <c>requires</c> and constants.
/// </summary>
public class ContractFlowTests
{
    private const string Declarations = """
        newtype Money = decimal requires value > 0m;
        fn Positive(n: int) => int requires n > 0 = n;
        fn Root(x: double) => double requires x >= 0.0 = System.Math.Sqrt(x);
        fn Need(o: int?) => int requires o != None = 1;
        enum Status { Open, Closed }
        fn Close(s: Status) => int requires s == Status.Open = 1;
        record Order(quantity: int);
        fn Flagged(on: bool) => int requires on = 1;
        fn Owe(amount: decimal) => int requires amount < 0m = 1;
        fn Negative(n: int) => int requires n < 0 = n;
        record Titled(title: string) requires title.Trim().Length > 0;
        record Percentage(value: int) requires value >= 0 && value <= 100;

        """;

    private static List<Piper.Diagnostics.Diagnostic> Refuted(string code)
    {
        var result = Compilation.Compile(Declarations + code + "\nfn Main() {}");
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        return [.. result.Diagnostics.Where(d => d.Code == "PIP0425")];
    }

    [Theory]
    [InlineData("fn F(amount: decimal) => Money { if amount <= 0m { return Money(amount); } Money(1m) }", "amount <= 0 here")]
    [InlineData("fn F(x: double) => double = if x < 0.0 { Root(x) } else { 0.0 };", "x < 0 here")]
    [InlineData("fn F(n: int) => int { if n > 0 { return 0; } Positive(n) }", "n <= 0 here")]
    [InlineData("fn F(n: int) => int requires n < 0 = Positive(n);", "n <= -1 here")]
    [InlineData("fn F() => int { let x = -1; Positive(x) }", "x is -1 here")]
    [InlineData("fn F() { mut x = -5; while x < 0 { Positive(x); x += 1; } }", "x <= -1 here")]
    [InlineData("fn F(n: int) => int = match n { 0 => Positive(n), _ => 1 };", "n is 0 here")]
    [InlineData("fn F(n: int) => int = match n { < 0 => Positive(n), _ => 1 };", "n <= -1 here")]
    [InlineData("fn F(o: int?) => int = if o == None { Need(o) } else { 2 };", "o is None here")]
    [InlineData("fn F(o: int?) => int = match o { Some(_) => 1, None => Need(o) };", "o is None here")]
    [InlineData("fn F(s: Status) => int = match s { Status.Closed => Close(s), _ => 0 };", "s is Closed here")]
    [InlineData("fn F(order: Order) => int { if order.quantity <= 0 { return Positive(order.quantity); } 1 }", "order.quantity <= 0 here")]
    [InlineData("fn F(x: int) => bool = x < 0 && Positive(x) > 0;", "x <= -1 here")]
    [InlineData("fn F(on: bool) => int = if !on { Flagged(on) } else { 0 };", "on is false here")]
    [InlineData("fn F(n: int) => int { let Some(m) = Some(n) else { return 0; }; if n == 3 { Positive(n - 4) } else { 0 } }", "n is 3 here")]
    // Step 2: what a value's type says of it, pure string members, and a term plus or minus a constant.
    [InlineData("fn F(m: Money) => int = Owe(m.value);", "m.value > 0 here")]
    [InlineData("fn F(p: Percentage) => int = Positive(p.value - 101);", "p.value is from 0 to 100 here")]
    [InlineData("fn F(s: string) => int = Negative(s.Length);", "s.Length >= 0 here")]
    [InlineData("fn F(t: string) => Titled? { if t.Trim().Length == 0 { return Some(Titled(t)); } None }", "t.Trim().Length is 0 here")]
    [InlineData("fn F(n: int) => int { if n < 0 { return Positive(n + 1); } 0 }", "n <= -1 here")]
    [InlineData("fn F() => int { let m = Money(5m); Owe(m.value) }", "m.value > 0 here")]
    public void A_call_that_can_only_fail_is_warned_about(string code, string? facts)
    {
        var refuted = Refuted(code);
        if (facts is null)
        {
            Assert.Empty(refuted);
            return;
        }
        var warning = Assert.Single(refuted);
        Assert.Contains(facts, warning.Message);
        Assert.Contains("can't hold", warning.Message);
    }

    [Theory]
    [InlineData("fn F(n: int) => int = if n > 0 { Positive(n) } else { 0 };")]                     // proven: nothing to say
    [InlineData("fn F(n: int) => int = Positive(n);")]                                               // unknown
    [InlineData("fn F() => int { mut x = -1; x = 5; Positive(x) }")]                                 // replaced
    [InlineData("fn F(n: int) => int { mut x = n; if x < 0 { x = 1; } Positive(x) }")]              // one path assigns
    [InlineData("fn F() => int { mut x = -1; let f = () => { x = 5; }; f(); Positive(x) }")]        // a lambda assigns it
    [InlineData("fn F() => int { mut x = -1; while x < 0 { x += 1; } Positive(x + 1) }")]           // not a term
    [InlineData("fn F(x: int) => int { if x > 0 { if x < 0 { return Positive(x); } } 0 }")]         // can't be reached
    [InlineData("fn F(x: double) => double { if x < 0.0 { return 0.0; } Root(x) }")]                // NaN: nothing learnt, and it holds anyway
    [InlineData("fn F(n: int) => int { for i in 0..<3 { Positive(i + 1); } 0 }")]
    [InlineData("fn F(n: int) => int { for i in 1..3 { Positive(i); } 0 }")]
    [InlineData("fn F(o: int?) => int = match o { Some(5) => 1, _ => Need(o) };")]                   // not Some(5) isn't None
    [InlineData("fn F(n: int) => int { try { if n < 0 { throw System.Exception(); } } catch (_) { return 0; } Positive(n) }")]
    [InlineData("fn F(t: string) => Titled? = if t.Trim().Length > 0 { Some(Titled(t)) } else { None };")]   // proven
    [InlineData("fn F(m: Money) => int = if m.value <= 0m { Owe(m.value) } else { 0 };")]                 // can't be reached: a Money is > 0m
    [InlineData("fn F(n: int) => int = if n > 0 { Positive(n + 1) } else { 0 };")]                         // n + 1 could overflow: not followed
    [InlineData("fn F(n: int) => int = Positive(n + 1);")]
    [InlineData("fn F(x: double) => double = if x < 0.5 { Root(x - 1.0) } else { 0.0 };")]              // floating sums round: not followed
    [InlineData("fn F(t: string) => int = if t.Length > 3 { Positive(t.Trim().Length) } else { 0 };")]  // Trim() can shorten it
    public void A_call_that_might_hold_isnt_reported(string code) => Assert.Empty(Refuted(code));

    [Fact]
    public void A_counted_loops_variable_is_known_inside()
    {
        var refuted = Refuted("fn F() { for i in -3..<0 { Positive(i); } }");
        Assert.Contains("i is from -3 to -1 here", Assert.Single(refuted).Message);
    }

    /// <summary>Constants alone breaking a condition stay PIP0340's error, not reported twice.</summary>
    [Fact]
    public void Constant_arguments_are_still_an_error_and_only_that()
    {
        var result = Compilation.Compile(Declarations + "fn Main() { Positive(-1); }");
        Assert.Contains(result.Diagnostics, d => d.Code == "PIP0340");
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == "PIP0425");
    }

    /// <summary>The condition is quoted as written, for the developer, even when it has a message for a person.</summary>
    [Fact]
    public void The_condition_is_quoted_as_written()
    {
        var result = Compilation.Compile("""
            newtype Money = decimal requires value > 0m else "It must be more than nothing.";
            fn Main() { let amount = 0m; let m = Money(amount); }
            """);
        var warning = Assert.Single(result.Diagnostics, d => d.Code == "PIP0425");
        Assert.Contains("Money's invariant 'value > 0m' can't hold", warning.Message);
        Assert.Contains("amount is 0 here", warning.Message);
    }
}
