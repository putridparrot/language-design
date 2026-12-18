using Piper.Diagnostics;

namespace Piper.Tests;

/// <summary>
/// Explicit attribute targets, <c>[return: NotNull]</c>, and <c>[Obsolete]</c> on an enum's variants.
/// </summary>
public class AttributeTargetTests
{
    private const string CodeAnalysis = "using System.Diagnostics.CodeAnalysis;\n";

    [Fact]
    public void A_return_target_puts_the_attribute_on_the_return_value()
    {
        var result = Compilation.Compile(CodeAnalysis + """
            [return: NotNullIfNotNull("text")]
            fn Trimmed(text: string) => string = text.Trim();
            fn Main() { PrintLine(Trimmed("  hi  ")); }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Contains("[return: global::System.Diagnostics.CodeAnalysis.NotNullIfNotNullAttribute(\"text\")]", result.CSharp);
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("hi\n", run.Output.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void A_target_applies_to_every_attribute_in_its_brackets()
    {
        var result = Compilation.Compile(CodeAnalysis + "[return: NotNull, MaybeNull] fn F() => string = \"x\";");
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Contains("[return: global::System.Diagnostics.CodeAnalysis.NotNullAttribute]", result.CSharp);
        Assert.Contains("[return: global::System.Diagnostics.CodeAnalysis.MaybeNullAttribute]", result.CSharp);
    }

    [Fact]
    public void A_record_field_can_name_its_parameter_property_or_field()
    {
        // StringSyntax is valid on all three; without a target a field's attribute goes on its property.
        var result = Compilation.Compile(CodeAnalysis + """
            record R(
                [param: StringSyntax("Regex")] a: string,
                [field: StringSyntax("Json")] b: string,
                [property: StringSyntax("Xml")] c: string,
                [StringSyntax("Uri")] d: string,
            );
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Contains("[global::System.Diagnostics.CodeAnalysis.StringSyntaxAttribute(\"Regex\")] string a", result.CSharp);
        Assert.Contains("[field: global::System.Diagnostics.CodeAnalysis.StringSyntaxAttribute(\"Json\")] string b", result.CSharp);
        Assert.Contains("[property: global::System.Diagnostics.CodeAnalysis.StringSyntaxAttribute(\"Xml\")] string c", result.CSharp);
        Assert.Contains("[property: global::System.Diagnostics.CodeAnalysis.StringSyntaxAttribute(\"Uri\")] string d", result.CSharp);
    }

    [Fact]
    public void The_same_attribute_can_go_on_a_function_and_its_return_value()
    {
        var result = Compilation.Compile("""
            [System.Obsolete("a")] [return: System.Diagnostics.CodeAnalysis.NotNull] [return: System.Diagnostics.CodeAnalysis.MaybeNull]
            fn F() => string = "x";
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
    }

    [Theory]
    // A target this declaration doesn't have.
    [InlineData("PIP0514", "[returns: System.Obsolete] fn F() { }")]
    [InlineData("PIP0514", "[param: System.Obsolete] fn F() { }")]
    [InlineData("PIP0514", "[return: System.Obsolete] record R(x: int);")]
    [InlineData("PIP0514", "fn F([return: System.Obsolete] x: int) { }")]
    // A target the attribute can't go on.
    [InlineData("PIP0331", "[return: System.Obsolete] fn F() { }")]
    [InlineData("PIP0331", "record R([param: System.Text.Json.Serialization.JsonPropertyName(\"x\")] x: int);")]
    // Once per target.
    [InlineData("PIP0332", "[return: System.Diagnostics.CodeAnalysis.NotNull] [return: System.Diagnostics.CodeAnalysis.NotNull] fn F() => string = \"x\";")]
    public void Wrong_targets_are_errors(string code, string program)
    {
        var result = Compilation.Compile(program);
        Assert.Equal([code], result.Diagnostics.Select(d => d.Code));
    }

    [Fact]
    public void The_error_lists_the_targets_the_declaration_has()
    {
        var diagnostic = Assert.Single(Compilation.Compile("[type: System.Obsolete] fn F() { }").Diagnostics);
        Assert.Equal("'type:' isn't an attribute target for a function; use 'method:' or 'return:'.", diagnostic.Message);
    }

    [Fact]
    public void Using_an_obsolete_variant_is_a_warning_where_it_is_used_only()
    {
        // Not at the enum itself, where its generated Name, Values and Parse name every variant.
        var result = Compilation.Compile("""
            enum Shape {
                Circle(r: double),
                [System.Obsolete("Use Circle")]
                Round(r: double),
            }
            enum Light { Red, [System.Obsolete] Amber, Green }
            fn Area(s: Shape) => double = match s {
                Shape.Circle(r) => r * r,
                Shape.Round(r) => r * r,
            };
            fn Main() {
                PrintLine(Area(Shape.Round(1.0)));
                PrintLine(Light.Parse("Red"));
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.All(result.Diagnostics, d => Assert.Equal(("PIP0333", DiagnosticSeverity.Warning), (d.Code, d.Severity)));
        Assert.Equal([9, 12], result.Diagnostics.Select(d => d.Source!.GetLineColumn(d.Span.Start).Item1));
        Assert.All(result.Diagnostics, d => Assert.Equal("'Round' is obsolete: Use Circle", d.Message));
    }
}
