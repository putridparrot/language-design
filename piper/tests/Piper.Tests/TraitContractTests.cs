using Piper.Diagnostics;

namespace Piper.Tests;

/// <summary>
/// <c>requires</c> on trait methods: checked however the method is called, by every implementation, which may not
/// demand more than the trait does.
/// </summary>
public class TraitContractTests
{
    private const string Shapes = """
        trait Shape {
            prop Size => double;
            fn Scale(k: double) => Shape requires k > 0.0;
            fn Label(width: int) => string requires width >= 3 else $"too narrow: {width}" = "shape".PadRight(width);
            fn Corner(i: int) => int requires i >= 0 && i < Size = i;
        }

        trait Fancy: Shape {
            fn Label(width: int) => string = $"*{width}*";
        }

        record Circle(r: double);
        extend Circle: Shape {
            prop Size => double = 0.0;
            fn Scale(factor: double) => Shape = Circle(this.r * factor);
        }

        class Board(side: double): Shape {
            prop Size => double = 4.0;
            fn Scale(k: double) => Shape = Board(side * k);
            fn Label(w: int) => string = "board".PadRight(w);
        }

        record Star(points: int);
        extend Star: Fancy {
            prop Size => double = (double)this.points;
            fn Scale(k: double) => Shape = this;
        }

        fn Try(f: () => unit) {
            try { f(); } catch (e) { PrintLine(e.Message); }
        }

        fn Num(x: double) => double = x;
        fn Whole(x: int) => int = x;

        """;

    private static (string Output, IReadOnlyList<Diagnostic> Diagnostics) Run(string source)
    {
        var result = Compilation.Compile(source);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        return (run.Output.ReplaceLineEndings("\n"), result.Diagnostics);
    }

    [Fact]
    public void Every_implementation_checks_the_traits_conditions_however_its_called()
    {
        var (output, diagnostics) = Run(Shapes + """
            fn Main() {
                let shapes: System.Collections.Generic.List<Shape> = [Circle(1.0), Board(2.0), Star(5)];
                for s in shapes {
                    Try(() => { s.Scale(Num(-1.0)); });
                    Try(() => { s.Label(Whole(1)); });
                    Try(() => { s.Corner(Whole(4)); });
                }
                Try(() => { Circle(1.0).Scale(Num(0.0)); });
                PrintLine(Board(1.0).Label(6) + "|");
            }
            """);
        Assert.Empty(diagnostics);
        Assert.Equal("""
            Precondition failed: k > 0.0 (k = -1) (Parameter 'factor')
            too narrow: 1
            Precondition failed: i >= 0 && i < Size (i = 4) (Parameter 'i')
            Precondition failed: k > 0.0 (k = -1) (Parameter 'k')
            too narrow: 1
            Precondition failed: i >= 0 && i < Size (i = 4) (Parameter 'i')
            Precondition failed: k > 0.0 (k = -1) (Parameter 'k')
            too narrow: 1
            Precondition failed: k > 0.0 (k = 0) (Parameter 'factor')
            board |

            """, output);
    }

    [Fact]
    public void A_static_trait_method_through_a_bound_checks_its_conditions()
    {
        var (output, _) = Run("""
            trait Sized { static fn Capacity(wanted: int) => int requires wanted > 0; }
            record Pair(a: int, b: int);
            extend Pair: Sized { static fn Capacity(wanted: int) => int = 2; }
            fn Cap<T: Sized>(n: int) => int = T.Capacity(n);
            fn Whole(x: int) => int = x;
            fn Main() {
                PrintLine(Cap<Pair>(Whole(3)));
                try { Cap<Pair>(Whole(0)); } catch (e) { PrintLine(e.Message); }
            }
            """);
        Assert.Equal("2\nPrecondition failed: wanted > 0 (wanted = 0) (Parameter 'wanted')\n", output);
    }

    [Theory]
    [InlineData("fn G(s: Shape) => Shape = s.Scale(0.0);")]
    [InlineData("fn G<T: Shape>(s: T) => Shape = s.Scale(-1.0);")]
    [InlineData("fn G() => Shape = Circle(1.0).Scale(0.0);")]
    [InlineData("fn G() => string = Star(1).Label(2);")]
    public void Constant_arguments_that_break_a_traits_condition_are_errors(string program)
    {
        var result = Compilation.Compile(Shapes + program);
        var error = Assert.Single(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal("PIP0340", error.Code);
    }

    [Theory]
    // A condition of its own, which the trait's method doesn't have.
    [InlineData("""
        trait T { fn F(n: int) => int; }
        record R(x: int);
        extend R: T { fn F(n: int) => int requires n > 0 = n; }
        """, "'F' implements T's, so code calling it through T may not know to meet this condition, which T's doesn't have.")]
    // A stronger one than the trait's.
    [InlineData("""
        trait T { fn F(n: int) => int requires n > 0; }
        record R(x: int);
        extend R: T { fn F(n: int) => int requires n > 10 = n; }
        """, "which isn't one of T's ('n > 0')")]
    // A child trait's override.
    [InlineData("""
        trait T { fn F(n: int) => int = n; }
        trait U: T { fn F(n: int) => int requires n != 3 = n; }
        """, "which T's doesn't have")]
    public void An_implementation_that_demands_more_than_its_trait_is_a_warning(string program, string message)
    {
        var result = Compilation.Compile(program);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var warning = Assert.Single(result.Diagnostics);
        Assert.Equal(("PIP0415", DiagnosticSeverity.Warning), (warning.Code, warning.Severity));
        Assert.Contains(message, warning.Message);
    }

    [Fact]
    public void Repeating_the_traits_condition_is_fine_under_any_parameter_name()
    {
        var result = Compilation.Compile("""
            trait T { fn F(n: int) => int requires n > 0; }
            record R(x: int);
            extend R: T { fn F(count: int) => int requires count > 0 = count; }
            fn Main() { }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Empty(result.Diagnostics);
        // Checked once, not twice.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(result.CSharp!, "Precondition|Require\\("));
    }
}
