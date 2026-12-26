using Piper.Text;

namespace Piper.Tests;

/// <summary>What C# doesn't allow of an attribute, where Piper has no check of its own: reported at the attribute, not as a bug in Piper.</summary>
public class AttributeErrorTests
{
    private const string Usings = "using System; using System.Diagnostics.CodeAnalysis; using System.Runtime.CompilerServices; using System.Runtime.InteropServices;\n";

    private static CSharpBuildResult Build(string program)
    {
        var result = Compilation.Compile([new SourceText(Usings + program, "main.piper")], new CompilationOptions(LineDirectives: true));
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        return Runner.Build(result.Files);
    }

    [Theory]
    [InlineData("[ModuleInitializer] fn F(x: int) { }\nfn Main() { }", "2,2", "ModuleInitializer", "must have no parameters, and must return 'void' (CS8815).")]
    [InlineData("[DllImport(\"x\")] fn F() { }\nfn Main() { }", "2,2", "DllImport", "(CS0601).")]
    [InlineData("[Experimental(\"not ok\")] fn F() { }\nfn Main() { }", "2,2", "Experimental", "(CS9211).")]
    // Types and their members have no #line in the generated C#.
    [InlineData("class A {\n    [FieldOffset(0)] let x = 1;\n}\nfn Main() { }", "3,6", "FieldOffset", "(CS0636).")]
    [InlineData("class A { [IndexerName(\"Q\")] prop P => int = 1; }\nfn Main() { }", "2,12", "IndexerName", "The 'System.Runtime.CompilerServices.IndexerNameAttribute' attribute is valid only on an indexer")]
    [InlineData("[Guid(\"bad\")] newtype N = int;\nfn Main() { }", "2,2", "Guid", "(CS0591).")]
    [InlineData("enum E { [Guid(\"bad\")] A(x: int), B }\nfn Main() { }", "2,11", "Guid", "(CS0591).")]
    [InlineData("record R([field: FieldOffset(0)] x: int);\nfn Main() { }", "2,18", "FieldOffset", "(CS0636).")]
    [InlineData("fn Main() { let f = ([DefaultParameterValue(\"x\")] a: int) => a; PrintLine(f(1)); }", "2,23", "DefaultParameterValue", "(CS1908).")]
    // Reported once, though C# gives an error at the default as well, or two for what the type lacks.
    [InlineData("fn F([DefaultParameterValue(1)] a: int = 2) { }\nfn Main() { }", "2,7", "DefaultParameterValue", "(CS1745).")]
    [InlineData("[AsyncMethodBuilder(typeof(int))] async fn F() { await System.Threading.Tasks.Task.Yield(); }\nfn Main() { }", "2,2", "AsyncMethodBuilder", "(CS0656).")]
    // C#'s error isn't in the attribute, but is about it.
    [InlineData("[UnmanagedCallersOnly] fn F(x: string) { }\nfn Main() { }", "2,2", "UnmanagedCallersOnly", "(CS8894).")]
    [InlineData("[UnmanagedCallersOnly] fn F(x: int) { }\nfn Main() { F(1); }", "2,2", "UnmanagedCallersOnly", "cannot be called directly")]
    [InlineData("[StructLayout(LayoutKind.Explicit)] class A { let x = 1; }\nfn Main() { }", "2,2", "StructLayout", "(CS0625).")]
    public void What_csharp_doesnt_allow_is_reported_at_the_attribute(string program, string at, string attribute, string message)
    {
        var error = Assert.Single(Build(program).Errors);
        Assert.StartsWith($"main.piper({at}): error PIP0524: C# doesn't allow '{attribute}' as it's used here: ", error);
        Assert.Contains(message, error);
        Assert.DoesNotContain("internal compiler error", error);
        Assert.DoesNotContain("global::", error);
    }

    [Fact]
    public void Each_of_several_alike_is_reported_where_it_is()
    {
        var errors = Build("""
            [ModuleInitializer] fn A() { }
            [ModuleInitializer] fn B(x: int) { }
            [ModuleInitializer] fn C() { }
            [ModuleInitializer] fn D(x: int) { }
            fn Main() { }
            """).Errors;
        Assert.Equal(2, errors.Length);
        Assert.StartsWith("main.piper(3,2): ", errors[0]);
        Assert.Contains("'B'", errors[0]);
        Assert.StartsWith("main.piper(5,2): ", errors[1]);
        Assert.Contains("'D'", errors[1]);
    }

    /// <summary>A bug in Piper is still said to be one, beside an attribute of the program's, or in an attribute that isn't.</summary>
    [Theory]
    [InlineData("class C { [System.ObsoleteAttribute] int X() => \"text\"; }", "CS0029")]
    [InlineData("class C { [System.ObsoleteAttribute] void X() { } [System.FlagsAttribute] void Y() { } }", "CS0592")]
    [InlineData("class C { [System.ObsoleteAttribute] void X() { } int Obsolete() => Missing; }", "CS0103")]
    public void Other_csharp_errors_are_still_internal(string csharp, string code)
    {
        var source = new SourceText("[Obsolete] fn X() { }", "main.piper");
        var file = new GeneratedFile("main.cs", csharp) { Attributes = [new GeneratedAttribute("System.ObsoleteAttribute", source, new TextSpan(1, 8))] };
        var error = Assert.Single(Runner.Build([file]).Errors);
        Assert.Contains("internal compiler error", error);
        Assert.Contains(code, error);
    }
}
