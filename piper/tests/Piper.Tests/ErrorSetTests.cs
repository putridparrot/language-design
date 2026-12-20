namespace Piper.Tests;

/// <summary>
/// Error sets: a Result's error as some of an enum's variants, written (<c>IssueError.Invalid | IssueError.NoIssue</c>)
/// or inferred from a function's body (<c>Result&lt;T, _&gt;</c>), so a match handles just the ways it can fail. Erased
/// to the enum in C#.
/// </summary>
public class ErrorSetTests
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

    private const string Issues = """
        enum IssueError { NoIssue(id: int), NoProject(id: int), Invalid(detail: string) }

        fn ParseStatus(text: string) => Result<int, _> = match text {
            "open" => Ok(1),
            "closed" => Ok(2),
            _ => Err(IssueError.Invalid($"no status '{text}'")),
        };

        fn Find(id: int) => Result<string, _> {
            if id == 1 { Ok("first") } else { Err(IssueError.NoIssue(id)) }
        }

        // Calls first, declared before what it calls: the order they're written in doesn't matter.
        fn Act(id: int, text: string) => Result<string, _> {
            let status = ParseStatus(text)?;
            let issue = Find(id)?;
            Ok($"{issue} is {status}")
        }

        """;

    [Fact]
    public void A_functions_errors_are_worked_out_from_its_body_and_a_match_handles_just_those()
    {
        var output = Run(Issues + """
            fn Describe(result: Result<string, IssueError.Invalid | IssueError.NoIssue>) => string = match result {
                Ok(text) => text,
                Err(Invalid(detail)) => detail,
                Err(NoIssue(id)) => $"no issue {id}",
            };

            fn Main() {
                match ParseStatus("x") {
                    Ok(status) => PrintLine(status),
                    Err(Invalid(detail)) => PrintLine(detail),
                }
                PrintLine(Describe(Act(1, "open")));
                PrintLine(Describe(Act(2, "open")));
                PrintLine(Describe(Act(1, "nope")));
                // A set is a Result of its enum wherever one is expected.
                let wide: Result<string, IssueError> = Act(1, "closed");
                match wide {
                    Ok(text) => PrintLine(text),
                    Err(_) => PrintLine("failed"),
                }
            }
            """);
        Assert.Equal("no status 'x'\nfirst is 1\nno issue 2\nno status 'nope'\nfirst is 2\n", output);
    }

    [Fact]
    public void Async_functions_and_methods_infer_their_errors_too()
    {
        var output = Run("""
            using System.Threading.Tasks;
            enum IssueError { NoIssue(id: int), NoProject(id: int), Invalid(detail: string) }

            async fn Load(id: int) => Task<Result<string, _>> {
                await Task.Yield();
                if id == 1 { Ok("first") } else { Err(IssueError.NoIssue(id)) }
            }

            record Store(name: string);
            extend Store {
                fn Check(text: string) => Result<int, _> = if text == "" { Err(IssueError.Invalid("empty")) } else { Ok(text.Length) };
            }

            async fn Main() {
                match await Load(2) {
                    Ok(text) => PrintLine(text),
                    Err(NoIssue(id)) => PrintLine($"no issue {id}"),
                }
                match Store("s").Check("") {
                    Ok(n) => PrintLine(n),
                    Err(Invalid(detail)) => PrintLine(detail),
                }
            }
            """);
        Assert.Equal("no issue 2\nempty\n", output);
    }

    [Fact]
    public void A_set_is_shown_as_its_variants()
    {
        var result = Compilation.Compile(Issues + "fn Main() { let n: int = Act(1, \"open\"); }");
        var error = Assert.Single(result.Diagnostics);
        Assert.Contains("'Result<string, IssueError.NoIssue | IssueError.Invalid>'", error.Message);
    }

    [Theory]
    [InlineData("fn Main() { match Act(1, \"open\") { Ok(_) => {}, Err(Invalid(_)) => {} } }", "PIP0230", "'Result.Err(IssueError.NoIssue(_))' is not covered")]
    [InlineData("fn Main() { match ParseStatus(\"x\") { Ok(_) => {}, Err(Invalid(_)) => {}, Err(NoIssue(_)) => {} } }", "PIP0424", "'IssueError.NoIssue' isn't one of the errors here (IssueError.Invalid)")]
    [InlineData("public fn Open(text: string) => Result<int, _> = ParseStatus(text);\nfn Main() {}", "PIP0422", "'Open' is public")]
    [InlineData("fn Twice(x: _) => int = 2;\nfn Main() {}", "PIP0422", "goes only in a Result's error")]
    [InlineData("fn Names() => System.Collections.Generic.List<IssueError.Invalid | IssueError.NoIssue> = [];\nfn Main() {}", "PIP0422", "goes only in a Result's error")]
    [InlineData("fn Down(n: int) => Result<int, _> = if n == 0 { Err(IssueError.NoIssue(0)) } else { Down(n - 1) };\nfn Main() {}", "PIP0422", "'Down' calls itself (Down → Down)")]
    [InlineData("fn Narrow() => Result<int, IssueError.Invalid> = Err(IssueError.NoIssue(1));\nfn Main() {}", "PIP0202", "to 'IssueError.Invalid'")]
    [InlineData("fn Main() { let checks: System.Collections.Generic.List<Result<int, IssueError>> = Checks(); }\nfn Checks() => System.Collections.Generic.List<Result<int, IssueError.Invalid>> = [];", "PIP0202", "to 'List<Result<int, IssueError>>'")]
    [InlineData("fn Main() { let r = Check(1); fn Check(id: int) => Result<int, _> = Err(IssueError.NoIssue(id)); }", "PIP0422", "'Check' is used before its errors are worked out")]
    [InlineData("fn Main() { fn Count(n: int) => Result<int, _> = if n == 0 { Err(IssueError.NoIssue(0)) } else { Count(n - 1) }; }", "PIP0422", "'Count' is used before its errors are worked out")]
    public void Mistakes_with_error_sets_are_reported(string code, string diagnostic, string message)
    {
        var result = Compilation.Compile(Issues + code);
        Assert.Contains(result.Diagnostics, d => d.Code.StartsWith(diagnostic) && d.Message.Contains(message));
        Assert.False(result.Success);
    }

    /// <summary>
    /// A local function's `_` is worked out where it's declared, so the calls after it see its set (and the aspects'
    /// decorators, which wrap a body in one, work on a function with `_`).
    /// </summary>
    [Fact]
    public void A_local_functions_errors_are_worked_out_where_its_declared()
    {
        var output = Run(Issues + """
            fn Main() {
                fn Status(text: string) => Result<int, _> {
                    let status = ParseStatus(text)?;
                    if status == 2 { Err(IssueError.NoProject(0)) } else { Ok(status) }
                }
                for text in ["open", "closed", "x"] {
                    match Status(text) {
                        Ok(status) => PrintLine(status),
                        Err(Invalid(detail)) => PrintLine(detail),
                        Err(NoProject(_)) => PrintLine("no project"),
                    }
                }
            }
            """);
        Assert.Equal("1\nno project\nno status 'x'\n", output);
    }

    /// <summary>A set widens inside a Task too (the same C# type), so an async function can move to `_`.</summary>
    [Fact]
    public void A_set_widens_inside_a_task()
    {
        var output = Run("using System.Threading.Tasks;\n" + Issues + """
            async fn Load(id: int) => Task<Result<string, _>> {
                await Task.Yield();
                Find(id)
            }

            async fn Report(work: Task<Result<string, IssueError>>) => Task<string> = match await work {
                Ok(text) => text,
                Err(error) => $"{error}",
            };

            async fn Main() {
                PrintLine(await Report(Load(1)));
                PrintLine(await Report(Load(2)));
            }
            """);
        Assert.Equal("first\nNoIssue { id = 2 }\n", output);
    }

    /// <summary>Step 1's gap: a variant given where a set of variants is written.</summary>
    [Fact]
    public void A_variant_is_given_where_a_written_set_is_expected()
    {
        var output = Run(Issues + """
            fn Check(text: string) => Result<int, IssueError.Invalid> =
                if text == "" { Err(IssueError.Invalid("empty")) } else { Ok(text.Length) };

            fn Main() {
                match Check("") {
                    Ok(n) => PrintLine(n),
                    Err(Invalid(detail)) => PrintLine(detail),
                }
            }
            """);
        Assert.Equal("empty\n", output);
    }

    private const string Shop = """
        enum StockError { OutOfStock(sku: string), Discontinued(sku: string) }
        enum PaymentError { Declined(reason: string), Timeout }

        fn Reserve(sku: string) => Result<int, _> =
            if sku == "gone" { Err(StockError.Discontinued(sku)) } else if sku == "none" { Err(StockError.OutOfStock(sku)) } else { Ok(5) };

        fn Charge(amount: int) => Result<string, _> =
            if amount > 100 { Err(PaymentError.Declined("too much")) } else { Ok($"paid {amount}") };

        // Errors of both: StockError | PaymentError.Declined.
        fn Order(sku: string, amount: int) => Result<string, _> {
            let count = Reserve(sku)?;
            let paid = Charge(amount * count)?;
            Ok($"{paid} for {count}")
        }

        """;

    [Fact]
    public void Errors_of_several_types_are_a_set_and_a_match_handles_each()
    {
        var output = Run(Shop + """
            fn Describe(result: Result<string, StockError | PaymentError.Declined>) => string = match result {
                Ok(text) => text,
                Err(OutOfStock(sku)) => $"no {sku}",
                Err(StockError.Discontinued(sku)) => $"{sku} is gone",
                Err(Declined(reason)) => $"declined: {reason}",
            };

            fn Main() {
                for (sku, amount) in [("pen", 2), ("none", 2), ("gone", 2), ("pen", 50)] {
                    PrintLine(Describe(Order(sku, amount)));
                }
                // By type: one arm for every StockError.
                match Order("gone", 1) {
                    Ok(text) => PrintLine(text),
                    Err(e: StockError) => PrintLine($"stock: {e}"),
                    Err(Declined(_)) => PrintLine("declined"),
                }
            }
            """);
        Assert.Equal("paid 10 for 5\nno none\ngone is gone\ndeclined: too much\nstock: Discontinued { sku = gone }\n", output);
    }

    [Fact]
    public void A_set_of_several_types_is_shown_and_must_be_handled_in_full()
    {
        var shown = Compilation.Compile(Shop + "fn Main() { let n: int = Order(\"pen\", 1); }");
        Assert.Contains(shown.Diagnostics, d => d.Message.Contains("'Result<string, PaymentError.Declined | StockError>'"));

        var missing = Compilation.Compile(Shop + """
            fn Main() {
                match Order("pen", 1) {
                    Ok(_) => {},
                    Err(e: StockError) => {},
                }
            }
            """);
        Assert.Contains(missing.Diagnostics, d => d.Code == "PIP0230" && d.Message.Contains("PaymentError.Declined"));
    }

    /// <summary>Members that share a trait are erased to it, so a set is the trait wherever one's expected, at no cost.</summary>
    [Fact]
    public void A_set_whose_members_share_a_trait_is_that_trait()
    {
        var output = Run("""
            trait Problem { fn Message() => string; }
            enum StockError { OutOfStock(sku: string) }
            record PaymentError(reason: string);
            extend StockError: Problem { fn Message() => string = match this { OutOfStock(sku) => $"no {sku}" }; }
            extend PaymentError: Problem { fn Message() => string = $"declined: {this.reason}"; }

            fn Pay(amount: int) => Result<int, _> = if amount > 10 { Err(PaymentError("too much")) } else { Ok(amount) };
            fn Take(sku: string, amount: int) => Result<int, _> {
                if sku == "" { return Err(StockError.OutOfStock("?")); }
                Pay(amount)
            }

            fn Report(result: Result<int, Problem>) => string = match result {
                Ok(n) => $"{n}",
                Err(problem) => problem.Message(),
            };

            fn Main() {
                PrintLine(Report(Take("", 1)));
                PrintLine(Report(Take("pen", 20)));
                PrintLine(Report(Take("pen", 3)));
                match Take("pen", 20) {
                    Ok(_) => {},
                    Err(PaymentError(reason)) => PrintLine(reason),
                    Err(OutOfStock(_)) => PrintLine("out"),
                }
            }
            """);
        Assert.Equal("no ?\ndeclined: too much\n3\ntoo much\n", output);
    }

    /// <summary>Members of no common trait are erased to object; a set written out takes a type that's a member, and `?` widens.</summary>
    [Fact]
    public void A_set_with_a_builtin_type_is_object_in_csharp()
    {
        var output = Run("""
            enum ParseError { Empty, TooLong(length: int) }

            fn Parse(text: string) => Result<int, ParseError | string> = match text {
                "" => Err(ParseError.Empty),
                "?" => Err("a question"),
                _ if text.Length > 3 => Err(ParseError.TooLong(text.Length)),
                _ => Ok(text.Length),
            };

            fn Twice(text: string) => Result<int, ParseError | string | System.TimeoutException> {
                let n = Parse(text)?;
                Ok(n * 2)
            }

            fn Main() {
                for text in ["ab", "", "?", "long text"] {
                    match Twice(text) {
                        Ok(n) => PrintLine(n),
                        Err(Empty) => PrintLine("empty"),
                        Err(TooLong(n)) => PrintLine($"{n} is too long"),
                        Err(message: string) => PrintLine(message),
                        Err(_: System.TimeoutException) => PrintLine("timed out"),
                    }
                }
                // A set converts to what every member converts to.
                let any: Result<int, object> = Parse("?");
                PrintLine(any);
            }
            """);
        Assert.Equal("4\nempty\na question\n9 is too long\nErr(a question)\n", output);
    }

    /// <summary>`not` a variant, on a set of several types, is also every other member's values.</summary>
    [Fact]
    public void Not_a_variant_of_one_member_covers_the_others()
    {
        var output = Run(Shop + """
            fn Main() {
                for sku in ["none", "gone", "pen"] {
                    match Order(sku, 200) {
                        Ok(text) => PrintLine(text),
                        Err(StockError.OutOfStock(_)) => PrintLine("out"),
                        Err(not StockError.OutOfStock(_)) => PrintLine("other"),
                    }
                }
            }
            """);
        Assert.Equal("out\nother\nother\n", output);
    }

    /// <summary>
    /// A function that isn't async, giving back another's Task as it is, takes its errors from that Task's Result; but
    /// Tasks of different errors can't make a set, as a Task can't be remade in C# to the set's erased type.
    /// </summary>
    [Fact]
    public void A_task_given_back_as_it_is_gives_its_errors()
    {
        const string Loads = """
            using System.Threading.Tasks;
            enum StockError { OutOfStock(sku: string) }
            async fn Inner(flag: bool) => Task<Result<int, StockError>> {
                await Task.Yield();
                if flag { Err(StockError.OutOfStock("pen")) } else { Ok(1) }
            }
            async fn Other() => Task<Result<int, string>> { await Task.Yield(); Err("text") }
            fn Load(flag: bool) => Task<Result<int, _>> = Inner(flag);

            """;
        var output = Run(Loads + """
            async fn Main() {
                match await Load(true) {
                    Ok(n) => PrintLine(n),
                    Err(OutOfStock(sku)) => PrintLine(sku),
                }
            }
            """);
        Assert.Equal("pen\n", output);

        var mixed = Compilation.Compile(Loads + "fn Either(flag: bool) => Task<Result<int, _>> = if flag { Inner(flag) } else { Other() };\nfn Main() {}");
        Assert.Contains(mixed.Diagnostics, d => d.Code == "PIP0422" && d.Message.Contains("a Task can't be remade"));
        Assert.False(mixed.Success);
    }

    [Theory]
    [InlineData("fn Main() { match Order(\"pen\", 1) { Ok(_) => {}, Err(StockError.OutOfStock(_)) => {}, Err(StockError.Discontinued(_)) => {}, Err(Declined(_)) => {}, Err(Timeout) => {} } }", "PIP0424", "'PaymentError.Timeout' isn't one of the errors here")]
    [InlineData("fn Main() { match Order(\"pen\", 1) { Ok(_) => {}, Err(n: int) => {}, Err(_) => {} } }", "PIP0", "'int' pattern")]
    [InlineData("fn Wrong() => Result<int, StockError | PaymentError> = Err(\"text\");\nfn Main() {}", "PIP0202", "to 'PaymentError | StockError'")]
    [InlineData("enum Other { Declined }\nfn Both(flag: bool) => Result<int, _> = if flag { Err(Other.Declined) } else { Err(PaymentError.Declined(\"x\")) };\nfn Main() { match Both(true) { Ok(_) => {}, Err(Declined) => {} } }", "PIP0422", "is a variant of")]
    [InlineData("fn Generic<T>(value: T) => Result<int, T | string> = Ok(1);\nfn Main() {}", "PIP0422", "depends on a type parameter")]
    public void Mistakes_with_sets_of_several_types_are_reported(string code, string diagnostic, string message)
    {
        var result = Compilation.Compile(Shop + code);
        Assert.Contains(result.Diagnostics, d => d.Code.StartsWith(diagnostic) && d.Message.Contains(message));
        Assert.False(result.Success);
    }

    [Fact]
    public void A_function_that_never_fails_is_warned_about()
    {
        var result = Compilation.Compile("fn Always() => Result<int, _> = Ok(1);\nfn Main() { match Always() { Ok(n) => PrintLine(n), Err(_) => {} } }");
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var warning = Assert.Single(result.Diagnostics);
        Assert.Equal("PIP0423", warning.Code);
    }
}
