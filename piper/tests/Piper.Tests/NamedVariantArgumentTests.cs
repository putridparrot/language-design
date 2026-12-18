namespace Piper.Tests;

/// <summary>Enum variants made with named arguments and defaults, as records are: <c>Shape.Rect(height: 3.0, width: 2.0)</c>.</summary>
public class NamedVariantArgumentTests
{
    private const string Shapes = """
        enum Shape {
            Circle(radius: double) requires radius > 0.0,
            Rect(width: double, height: double = 1.0) requires height > 0.0,
            Label(text: string, size: int = 12, bold: bool = false),
            Empty,
        }

        fn Trace(name: string, value: double) => double {
            PrintLine($"eval {name}");
            value
        }

        """;

    private static (string Output, string CSharp) Run(string main)
    {
        var result = Compilation.Compile(Shapes + main);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        return (run.Output.ReplaceLineEndings("\n"), result.CSharp!);
    }

    private static List<string> Codes(string main) => [.. Compilation.Compile(Shapes + main).Diagnostics.Select(d => d.Code)];

    [Fact]
    public void Named_arguments_go_to_their_fields_evaluated_in_the_order_written()
    {
        var (output, csharp) = Run("""
            fn Main() {
                PrintLine(Shape.Rect(height: Trace("height", 3.0), width: Trace("width", 2.0)));
                PrintLine(Shape.Circle(radius: 2.0));
            }
            """);
        Assert.Equal("eval height\neval width\nRect { width = 2, height = 3 }\nCircle { radius = 2 }\n", output);
        Assert.Contains("new Shape.Rect(height: Trace(\"height\", 3.0), width: Trace(\"width\", 2.0))", csharp);
    }

    [Fact]
    public void Fields_with_defaults_can_be_left_out()
    {
        var (output, _) = Run("""
            fn Main() {
                PrintLine(Shape.Rect(2.0));
                PrintLine(Shape.Rect(width: 5.0));
                PrintLine(Shape.Label("hi", bold: true));
                PrintLine(Shape.Label("big", 20));
            }
            """);
        Assert.Equal(
            "Rect { width = 2, height = 1 }\nRect { width = 5, height = 1 }\nLabel { text = hi, size = 12, bold = True }\nLabel { text = big, size = 20, bold = False }\n",
            output);
    }

    [Fact]
    public void Option_and_Result_variants_take_their_field_by_name()
    {
        var (output, _) = Run("""
            fn Main() {
                let some: int? = Some(value: 3);
                let ok: Result<int, string> = Ok(value: 1);
                let err: Result<int, string> = Err(error: "no");
                PrintLine($"{some} {ok} {err}");
            }
            """);
        Assert.Equal("Some(3) Ok(1) Err(no)\n", output);
    }

    [Fact]
    public void A_named_constant_breaking_an_invariant_is_an_error_whatever_the_order()
    {
        Assert.Equal(["PIP0340"], Codes("""
            fn Main() {
                let r = Shape.Rect(height: 0.0, width: 2.0);
            }
            """));
        Assert.Empty(Codes("""
            fn Main() {
                let r = Shape.Rect(height: 3.0, width: 2.0);
            }
            """));
    }

    [Fact]
    public void Wrong_names_are_reported_as_for_records()
    {
        Assert.Equal(["PIP0346"], Codes("""
            fn Main() {
                let r = Shape.Rect(width: 1.0, depth: 2.0);
            }
            """));
        Assert.Equal(["PIP0346"], Codes("""
            fn Main() {
                let r = Shape.Rect(width: 1.0, width: 2.0);
            }
            """));
        Assert.Equal(["PIP0346"], Codes("""
            fn Main() {
                let r = Shape.Rect(height: 1.0);
            }
            """));
        Assert.Equal(["PIP0346"], Codes("""
            fn Main() {
                let r = Shape.Label(size: 1, "x");
            }
            """));
    }
}
