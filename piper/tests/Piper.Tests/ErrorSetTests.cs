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
    [InlineData("fn Mixed(flag: bool) => Result<int, _> { if flag { Err(\"text\") } else { Err(IssueError.NoIssue(1)) } }\nfn Main() {}", "PIP0422", "several types (IssueError, string)")]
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

    [Fact]
    public void A_function_that_never_fails_is_warned_about()
    {
        var result = Compilation.Compile("fn Always() => Result<int, _> = Ok(1);\nfn Main() { match Always() { Ok(n) => PrintLine(n), Err(_) => {} } }");
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var warning = Assert.Single(result.Diagnostics);
        Assert.Equal("PIP0423", warning.Code);
    }
}
