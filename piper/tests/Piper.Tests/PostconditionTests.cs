namespace Piper.Tests;

/// <summary><c>ensures</c>: what a function promises about what it returns (<c>result</c>) and leaves behind, checked wherever it returns.</summary>
public class PostconditionTests
{
    private static string Run(string source)
    {
        var result = Compilation.Compile("using System.Collections.Generic;\nusing System.Linq;\n" + source);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Empty(result.Diagnostics);
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        return run.Output.ReplaceLineEndings("\n");
    }

    private const string Try = """

        fn Try(f: () => unit) {
            try { f(); } catch (e: System.InvalidOperationException) { PrintLine(e.Message); }
        }
        """;

    [Fact]
    public void Every_return_checks_the_result()
    {
        var output = Run("""
            fn Abs(x: int) => int ensures result >= 0 = if x < 0 { -x } else { x };

            fn Next(x: int) => int ensures result > x {
                if x > 10 { return x; }
                if x < 0 { return match x { -1 => 0, _ => x }; }
                x + 1
            }

            fn Parse(text: string) => Result<int, string> ensures result is Ok(n) && n > 0 {
                let n = int.Parse(text);
                if n < 0 { return Err("negative"); }
                Ok(n)
            }

            fn Twice(text: string) => Result<int, string> ensures result is Ok(_) {
                let n = Parse(text)?;
                Ok(n * 2)
            }

            fn Main() {
                PrintLine(Abs(-3));
                PrintLine(Next(1));
                Try(() => { Next(20); });
                Try(() => { Next(-5); });
                PrintLine(Next(-1));
                Try(() => { Parse("0"); });
                Try(() => { Twice("-1"); });
            }
            """ + Try);
        Assert.Equal("""
            3
            2
            Postcondition failed: result > x (result = 20, x = 20)
            Postcondition failed: result > x (result = -5, x = -5)
            0
            Postcondition failed: result is Ok(n) && n > 0 (result = Ok(0))
            Postcondition failed: result is Ok(n) && n > 0 (result = Err(negative))

            """, output);
    }

    [Fact]
    public void A_method_without_a_result_checks_the_state_it_leaves()
    {
        var output = Run("""
            class Counter() {
                public mut count = 0;
                fn Add(n: int) ensures count >= n {
                    if n == 0 { return; }
                    if n > 100 { count = 0; return; }
                    count = count + n;
                }
            }

            fn Main() {
                let c = Counter();
                c.Add(0);
                c.Add(2);
                PrintLine(c.count);
                Try(() => { c.Add(500); });
            }
            """ + Try);
        Assert.Equal("2\nPostcondition failed: count >= n (n = 500)\n", output);
    }

    [Fact]
    public void A_message_and_an_async_result()
    {
        var output = Run("""
            using System.Threading.Tasks;

            fn Pick(xs: List<int>) => int ensures xs.Contains(result) else $"{result} isn't one of them" = xs.Count;

            async fn Later(x: int) => Task<int> ensures result != 0 {
                await Task.Yield();
                x
            }

            fn Main() {
                Try(() => { Pick([5, 6]); });
                Try(() => { Later(0).GetAwaiter().GetResult(); });
                PrintLine(Later(3).Result);
            }
            """ + Try);
        Assert.Equal("2 isn't one of them\nPostcondition failed: result != 0 (result = 0)\n3\n", output);
    }

    [Fact]
    public void A_traits_promises_hold_for_every_implementation_which_may_promise_more()
    {
        var output = Run("""
            trait Source {
                fn Take(limit: int) => List<int> ensures result.Count <= limit;
            }

            record Greedy(n: int);
            extend Greedy: Source {
                fn Take(max: int) => List<int> ensures result.Count > 0 = [1, 2, 3];
            }

            fn Main() {
                let s: Source = Greedy(1);
                PrintLine(s.Take(5).Count);
                Try(() => { s.Take(2); });
                Try(() => { s.Take(0); });
            }
            """ + Try);
        Assert.Equal("3\nPostcondition failed: result.Count <= limit (limit = 2)\nPostcondition failed: result.Count <= limit (limit = 0)\n", output);
    }

    [Fact]
    public void A_lambdas_returns_are_its_own()
    {
        var output = Run("""
            fn Count(xs: List<int>) => int ensures result >= 0 {
                let negate = (x: int) => { return -x; };
                xs.Select(negate).Count()
            }

            fn Main() { PrintLine(Count([1, 2])); }
            """);
        Assert.Equal("2\n", output);
    }

    [Theory]
    [InlineData("PIP0200", "fn F(x: int) ensures result > 0 { }")]
    [InlineData("PIP0341", "fn F(result: int) => int ensures result > 0 = result;")]
    [InlineData("PIP0341", "fn F() => IEnumerable<int> ensures true { yield return 1; }")]
    [InlineData("PIP0210", "fn F() => int ensures result = 1;")]
    public void Invalid_postconditions_are_errors(string code, string program)
    {
        var result = Compilation.Compile("using System.Collections.Generic;\n" + program);
        var error = Assert.Single(result.Diagnostics, d => d.Severity == Piper.Diagnostics.DiagnosticSeverity.Error);
        Assert.Equal(code, error.Code);
    }

    [Fact]
    public void Old_is_the_value_when_the_function_started()
    {
        var output = Run("""
            class Counter {
                mut count: int = 0;
                fn Add(n: int) requires n >= 0 ensures count == old(count) + n { count += n; }
                fn Broken(n: int) ensures count == old(count) + n { count += n + 1; }
                fn Count() => int = count;
            }

            fn Push(xs: List<int>, x: int) ensures xs.Count == old(xs.Count) + 1, xs[xs.Count - 1] == x { xs.Add(x); }

            fn Main() {
                let c = Counter();
                c.Add(2);
                c.Add(3);
                PrintLine(c.Count());
                Try(() => { c.Broken(1); });
                // Its requires are checked first, so old(…) can rely on them.
                let minus = int.Parse("-1");
                try { c.Add(minus); } catch (e: System.ArgumentException) { PrintLine(e.Message.Split(" (Parameter")[0]); }
                let xs: List<int> = [1];
                Push(xs, 5);
                PrintLine(xs.Count);
            }
            """ + Try);
        Assert.Equal("""
            5
            Postcondition failed: count == old(count) + n (n = 1, old(count) = 5)
            Precondition failed: n >= 0 (n = -1)
            2

            """, output);
    }

    [Fact]
    public void Old_works_in_async_functions_and_trait_methods()
    {
        var output = Run("""
            using System.Threading.Tasks;

            trait Stack {
                fn Push(x: int) ensures Size() == old(Size()) + 1;
                fn Size() => int;
            }

            class Doubles : Stack {
                mut items: List<int> = [];
                fn Push(x: int) { items.Add(x); items.Add(x); }
                fn Size() => int = items.Count;
            }

            class Account {
                mut balance: int = 10;
                async fn Withdraw(n: int) => Task<int> ensures result == old(balance) - n {
                    await Task.Yield();
                    balance -= n;
                    balance
                }
            }

            async fn Main() {
                PrintLine(await Account().Withdraw(3));
                let s: Stack = Doubles();
                Try(() => { s.Push(1); });
            }
            """ + Try);
        Assert.Equal("""
            7
            Postcondition failed: Size() == old(Size()) + 1 (old(Size()) = 0)

            """, output);
    }

    [Theory]
    [InlineData("fn F(x: int) => int ensures result > old(result) = x;", "before there's a 'result'")]
    [InlineData("fn F(x: int) => int ensures old(old(x)) == x = x;", "can't hold another old")]
    [InlineData("fn F(x: int) => int requires old(x) > 0 = x;", "only be used in an 'ensures'")]
    [InlineData("fn F(x: int) => int = old(x);", "only be used in an 'ensures'")]
    [InlineData("fn F(x: int) => int ensures old(x, x) == 1 = x;", "takes one value")]
    public void Old_out_of_place_is_an_error(string program, string message)
    {
        var error = Assert.Single(Compilation.Compile(program).Diagnostics);
        Assert.Equal("PIP0341", error.Code);
        Assert.Contains(message, error.Message);
    }

    [Fact]
    public void Old_is_still_a_name_outside_ensures()
    {
        Assert.Equal("2\n", Run("fn old(x: int) => int = x - 1;\nfn Main() { PrintLine(old(3)); }"));
    }

    [Fact]
    public void Ensures_is_still_a_name_elsewhere()
    {
        Assert.Empty(Compilation.Compile("fn ensures(ensures: int) => int = ensures; fn Main() { let ensures = ensures(1); }").Diagnostics);
    }
}
