namespace Piper.Tests;

/// <summary>`requires` on an enum's variants: <c>Circle(radius: double) requires radius &gt; 0.0</c>.</summary>
public class VariantInvariantTests
{
    private const string Shapes = """
        using System;
        using System.Text.Json;

        enum Shape {
            Circle(radius: double) requires radius > 0.0,
            Rect(width: double, height: double) requires width > 0.0 requires height > 0.0 else $"height {height} must be positive",
            Empty,
        }

        """;

    private static string Run(string main)
    {
        var result = Compilation.Compile(Shapes + main);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        return run.Output.ReplaceLineEndings("\n");
    }

    private static List<string> Codes(string main) => [.. Compilation.Compile(Shapes + main).Diagnostics.Select(d => d.Code)];

    [Fact]
    public void A_variant_breaking_its_invariant_throws_when_made()
    {
        var output = Run("""
            fn Make(text: string) => string {
                try {
                    let r = double.Parse(text);
                    return $"{Shape.Circle(r)}";
                } catch (e: ArgumentException) {
                    return e.Message;
                }
            }

            fn Main() {
                PrintLine(Make("2"));
                PrintLine(Make("-1"));
                PrintLine(Shape.Empty);
            }
            """);
        Assert.Equal("Circle { radius = 2 }\nInvariant failed: radius > 0.0 (radius = -1)\nEmpty\n", output);
    }

    [Fact]
    public void Each_requires_is_checked_in_order_with_its_own_message()
    {
        var output = Run("""
            fn Make(w: string, h: string) => string {
                try {
                    return $"{Shape.Rect(double.Parse(w), double.Parse(h))}";
                } catch (e: ArgumentException) {
                    return e.Message;
                }
            }

            fn Main() {
                PrintLine(Make("2", "3"));
                PrintLine(Make("-2", "3"));
                PrintLine(Make("2", "-3"));
            }
            """);
        Assert.Equal("Rect { width = 2, height = 3 }\nInvariant failed: width > 0.0 (width = -2)\nheight -3 must be positive\n", output);
    }

    [Fact]
    public void JSON_breaking_a_variant_invariant_is_a_JsonException()
    {
        var output = Run("""
            fn Main() {
                PrintLine(JsonSerializer.Deserialize<Shape>("{\"kind\":\"Circle\",\"radius\":1.5}"));
                try {
                    PrintLine(JsonSerializer.Deserialize<Shape>("{\"kind\":\"Circle\",\"radius\":-1}"));
                } catch (e: JsonException) {
                    PrintLine(e.Message);
                }
            }
            """);
        Assert.Equal("Some(Circle { radius = 1.5 })\nInvariant failed: radius > 0.0 (radius = -1)\n", output);
    }

    [Fact]
    public void A_constant_variant_breaking_its_invariant_is_an_error()
    {
        Assert.Equal(["PIP0340"], Codes("""
            fn Main() {
                let c = Shape.Circle(-1.0);
            }
            """));
        Assert.Equal(["PIP0340"], Codes("""
            fn Main() {
                let r = Shape.Rect(2.0, 0.0);
            }
            """));
        Assert.Empty(Codes("""
            fn Main() {
                let r = Shape.Rect(2.0, 3.0);
            }
            """));
    }

    [Fact]
    public void A_variant_without_fields_cannot_require_anything()
    {
        var result = Compilation.Compile("""
            enum Light {
                On requires true,
                Off,
            }
            """);
        Assert.Equal(["PIP0341"], result.Diagnostics.Select(d => d.Code));
    }

    [Fact]
    public void A_generic_variant_requires_over_its_fields()
    {
        var result = Compilation.Compile("""
            enum Span<T> {
                Between(low: T, high: T, size: int) requires size >= 0,
                Nothing,
            }

            fn Main() {
                PrintLine(Span<string>.Between("a", "b", 1));
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("Between { low = a, high = b, size = 1 }\n", run.Output.ReplaceLineEndings("\n"));
    }
}
