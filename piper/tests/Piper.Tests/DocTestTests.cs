using Piper.Text;

namespace Piper.Tests;

/// <summary>Doc tests: fenced examples in <c>///</c> comments are tests, checked by every build and run by piper test.</summary>
public class DocTestTests
{
    private const string Add = """
        /// Adds two numbers.
        ///
        /// ```
        /// Add(2, 3) // => 5
        /// AssertEqual(0, Add(-1, 1));
        /// ```
        ///
        /// ```text
        /// this isn't Piper, so it's left alone
        /// ```
        fn Add(a: int, b: int) => int = a + b;

        """;

    [Fact]
    public void An_example_is_a_test_named_after_what_it_documents()
    {
        var result = Compilation.Compile([new SourceText(Add + "fn Main() {}", "docs.piper")], new CompilationOptions(LineDirectives: true, IncludeTests: true));
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Contains("\"Add example (docs.piper:3)\"", result.CSharp);
    }

    [Fact]
    public void An_example_that_fails_reports_its_line_in_the_comment()
    {
        var program = """
            /// ```
            /// Half(10) // => 6
            /// ```
            fn Half(n: int) => int = n / 2;
            """;
        var result = Compilation.Compile([new SourceText(program, "docs.piper")], new CompilationOptions(LineDirectives: true, IncludeTests: true));
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.RunTests(result.Files, references: result.References);
        var failed = Assert.Single(run.Results);
        Assert.False(failed.Passed);
        Assert.StartsWith("Half example", failed.Name);
        Assert.Contains("Expected 6 but got 5", failed.Failure);
    }

    [Fact]
    public void An_error_in_an_example_points_into_the_comment()
    {
        var program = """
            /// ```
            /// Add(1, "two")
            /// ```
            fn Add(a: int, b: int) => int = a + b;
            """;
        var diagnostic = Assert.Single(Compilation.Compile(program).Diagnostics);
        Assert.Equal("PIP0202", diagnostic.Code);
        Assert.Equal("\"two\"", program.ReplaceLineEndings("\n")[diagnostic.Span.Start..diagnostic.Span.End]);
    }

    [Fact]
    public void Examples_are_left_out_of_ordinary_builds()
    {
        var result = Compilation.Compile(Add + "fn Main() {}");
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.DoesNotContain("Add example", result.CSharp);
    }

    [Fact]
    public void Comments_without_fences_and_unclosed_fences_add_nothing()
    {
        var result = Compilation.Compile("""
            /// Just words.
            /// ```
            /// not closed, so not an example
            fn F() => int = 1;
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
    }
}
