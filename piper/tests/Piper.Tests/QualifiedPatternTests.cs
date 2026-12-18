using Piper.Binding;
using Piper.Text;

namespace Piper.Tests;

/// <summary>Patterns naming a variant, record or constant through its namespace: <c>Library.Loans.LoanError.UnknownBook(code)</c>.</summary>
public class QualifiedPatternTests
{
    private const string Loans = """
        namespace Library.Loans;
        enum LoanError { UnknownBook(code: string), AlreadyOut }
        record Loan(code: string, days: int);
        class Limits { public const MaxDays = 28; }
        """;

    private static CompilationResult Compile(string main) =>
        Compilation.Compile([new SourceText(Loans, "loans.piper"), new SourceText(main, "main.piper")]);

    private static List<string> Codes(string main) => [.. Compile(main).Diagnostics.Select(d => d.Code)];

    [Fact]
    public void Variants_records_and_constants_can_be_named_through_their_namespace()
    {
        var result = Compile("""
            fn Describe(e: Library.Loans.LoanError) => string = match e {
                Library.Loans.LoanError.UnknownBook(code) => $"no book {code}",
                Library.Loans.LoanError.AlreadyOut => "already out",
            };
            fn Days(loan: Library.Loans.Loan) => int = match loan { Library.Loans.Loan(_, days) => days };
            fn Short(loan: Library.Loans.Loan) => bool = loan is Library.Loans.Loan { days: < 7 };
            fn Limit(days: int) => string = match days { Library.Loans.Limits.MaxDays => "the limit", _ => "other" };
            fn Main() {
                PrintLine(Describe(Library.Loans.LoanError.UnknownBook("b-12")));
                PrintLine(Describe(Library.Loans.LoanError.AlreadyOut));
                PrintLine(Days(Library.Loans.Loan("b-3", 14)));
                PrintLine(Short(Library.Loans.Loan("b-3", 3)));
                PrintLine(Limit(28));
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("no book b-12\nalready out\n14\nTrue\nthe limit\n", run.Output.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void A_qualified_variant_still_counts_towards_exhaustiveness() =>
        Assert.Equal(["PIP0230"], Codes("""
            fn Describe(e: Library.Loans.LoanError) => string = match e { Library.Loans.LoanError.AlreadyOut => "out" };
            """));

    [Theory]
    [InlineData("Library.Lending.LoanError.AlreadyOut", "PIP0272")]   // no such namespace
    [InlineData("Library.Loans.Error.AlreadyOut", "PIP0272")]         // no such member of the namespace
    [InlineData("Library.Loans.LoanError.Lost", "PIP0235")]           // no such variant
    public void A_wrong_name_is_one_error(string pattern, string code) =>
        Assert.Equal([code], Codes($$"""
            fn Describe(e: Library.Loans.LoanError) => string = match e { {{pattern}} => "x", _ => "y" };
            """));

    [Fact]
    public void The_editor_knows_each_name_in_the_pattern()
    {
        var analysis = Compilation.Analyze(
            [new SourceText(Loans, "loans.piper"),
             new SourceText("fn F(e: Library.Loans.LoanError) => bool = e is Library.Loans.LoanError.AlreadyOut;", "main.piper")], []);
        var loanError = Assert.Single(analysis.Program.Types.OfType<EnumSymbol>(), e => e.Name == "LoanError");
        // Its declaration, the parameter's type and the pattern's qualifier.
        Assert.Equal(3, analysis.Semantic.ReferencesTo(loanError).Count());
    }
}
