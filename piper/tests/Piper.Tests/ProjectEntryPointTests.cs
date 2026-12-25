using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Piper.Text;

namespace Piper.Tests;

/// <summary>
/// A .NET project (Piper.Build) that builds an executable, whose C# compiler looks for the entry point: a Piper Main is
/// one, not two, and the project's own C# can still be the entry point, and call Piper's Main.
/// </summary>
public class ProjectEntryPointTests
{
    /// <summary>The errors compiling the Piper program with the project's C#, and the type C# starts from.</summary>
    private static (string[] Errors, string? Entry) Build(string piper, string? csharp = null)
    {
        var result = Compilation.Compile([new SourceText(piper, "main.piper")], new CompilationOptions { ProjectExecutable = true });
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var trees = result.Files.Select(f => CSharpSyntaxTree.ParseText(f.Text)).ToList();
        if (csharp is not null)
            trees.Add(CSharpSyntaxTree.ParseText("using System;\n" + csharp));
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(File.Exists).Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("app", trees, references, new CSharpCompilationOptions(OutputKind.ConsoleApplication));
        var errors = compilation.GetDiagnostics().Where(d => d.Severity >= DiagnosticSeverity.Warning).Select(d => d.Id).ToArray();
        return (errors, compilation.GetEntryPoint(default)?.ContainingType.Name);
    }

    [Theory]
    [InlineData("fn Main() { PrintLine(1); }")]
    [InlineData("fn Main(args: string[]) { PrintLine(args.Length); }")]
    [InlineData("fn Main(params args: string[]) { PrintLine(args.Length); }")]
    [InlineData("using System.Threading.Tasks;\nasync fn Main() { await Task.Delay(1); }")]
    [InlineData("using System.Threading.Tasks;\nasync fn Main(args: string[]) { await Task.Delay(args.Length); }")]
    // Main called, and as a value: still an Action.
    [InlineData("using System;\nfn Again(run: Action) { run(); }\nfn Main() { Again(Main); Main(); }")]
    [InlineData("using System;\nfn Again(run: Action<string[]>) { run([]); }\nfn Main(args: string[]) { Again(Main); }")]
    public void A_piper_main_is_the_one_entry_point(string piper)
    {
        var (errors, entry) = Build(piper);
        Assert.Empty(errors);
        Assert.Equal("PiperEntryPoint", entry);
    }

    [Fact]
    public void Top_level_statements_are_the_entry_point_and_can_call_pipers_main()
    {
        var (errors, entry) = Build("fn Main() { PrintLine(1); }", "MainModule.Main();");
        Assert.Empty(errors);
        Assert.Equal("Program", entry);
    }

    [Fact]
    public void A_main_in_each_language_is_left_to_the_project_to_choose()
    {
        var (errors, _) = Build("fn Main() { PrintLine(1); }", "static class App { static void Main() => MainModule.Main(); }");
        Assert.Equal(["CS0017"], errors);
    }

    /// <summary>The package's own targets, with this build's compiler, in a project `dotnet build` builds.</summary>
    [Fact]
    public void A_project_with_its_main_in_piper_builds_and_runs()
    {
        var folder = Directory.CreateTempSubdirectory("piper-project-").FullName;
        try
        {
            // Built with the tests, in the same configuration: src/Piper.Cli/bin/<configuration>/<framework>.
            var bin = AppContext.BaseDirectory;
            var built = new DirectoryInfo(bin.TrimEnd(Path.DirectorySeparatorChar));
            var compiler = Path.Combine(Repository(), "src", "Piper.Cli", "bin", built.Parent!.Name, built.Name, "piper.dll");
            File.WriteAllText(Path.Combine(folder, "app.csproj"), $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <PiperCompilerPath>{compiler}</PiperCompilerPath>
                  </PropertyGroup>
                  <ItemGroup><Reference Include="{Path.Combine(bin, "Piper.Runtime.dll")}" /></ItemGroup>
                  <Import Project="{Path.Combine(Repository(), "src", "Piper.Build", "build", "Piper.Build.targets")}" />
                </Project>
                """);
            File.WriteAllText(Path.Combine(folder, "main.piper"), "fn Main(args: string[]) { PrintLine($\"{args[0]} {1.5}\"); }\n");

            var (code, output) = Dotnet(folder, "build", "-o", "out", "--nologo", "-nodeReuse:false");
            Assert.True(code == 0, output);
            Assert.Equal((0, "hello 1.5"), Dotnet(folder, Path.Combine("out", "app.dll"), "hello"));
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string Repository([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    private static (int Code, string Output) Dotnet(string folder, params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet", arguments) { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, (output + error.Result).Trim());
    }
}
