using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Xml.Linq;
using Piper.Text;

namespace Piper.Tests;

/// <summary>
/// The PiperLang.Templates package's templates (src/Piper.Templates), which make .NET projects: their Piper compiles with
/// what a project gives it (its frameworks, and no plugins), and their tests pass.
/// </summary>
public class DotnetTemplatesTests
{
    private static string Template(string name, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "src", "Piper.Templates", "templates", name));

    [Theory]
    [InlineData("console")]
    [InlineData("web")]
    public void Their_programs_compile_without_warnings_and_their_tests_pass(string template)
    {
        var folder = Template(template);
        var references = ProgramReferences.None;
        if (File.Exists(Path.Combine(folder, PiperProject.FileName)))
        {
            var (project, errors) = LoadedProject.Load(folder);
            Assert.Empty(errors);
            // PiperLang.Build loads none, so a program using one would work in the editor and fail to build.
            Assert.Empty(project!.Plugins);
            references = project.References;
        }
        var file = Path.Combine(folder, "main.piper");
        SourceText[] sources = [new(File.ReadAllText(file), file)];

        var built = Compilation.Compile(sources, new CompilationOptions { References = references, ProjectExecutable = true });
        Assert.True(built.Success, string.Join("\n", built.FormattedDiagnostics));
        Assert.Empty(built.Diagnostics);

        var tested = Compilation.Compile(sources, new CompilationOptions(LineDirectives: true, IncludeTests: true) { References = references });
        Assert.True(tested.Success && tested.TestCount > 0, string.Join("\n", tested.FormattedDiagnostics));
        var tests = Runner.RunTests(tested.Files, references: tested.References);
        Assert.True(tests.Success, string.Join("\n", tests.Errors.Concat(tests.Results.Select(r => r.Failure))));
    }

    /// <summary>They have the .gitattributes `piper new` gives, which has GitHub colour their Piper.</summary>
    [Theory]
    [InlineData("console")]
    [InlineData("web")]
    public void Their_gitattributes_are_what_piper_new_makes(string template) =>
        Assert.Equal(
            ProjectTemplates.Files(template, "sample").Single(f => f.Path == ".gitattributes").Text,
            File.ReadAllText(Path.Combine(Template(template), ".gitattributes")));

    /// <summary>`dotnet new` renames what's called sourceName, and packing fills in the version of PiperLang.Build.</summary>
    [Theory]
    [InlineData("console")]
    [InlineData("web")]
    public void Their_projects_are_named_and_versioned_when_made(string template)
    {
        var folder = Template(template);
        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, ".template.config", "template.json")));
        var project = config.RootElement.GetProperty("sourceName").GetString() + ".csproj";
        Assert.Equal(project, config.RootElement.GetProperty("primaryOutputs")[0].GetProperty("path").GetString());

        var package = Assert.Single(XDocument.Load(Path.Combine(folder, project)).Descendants("PackageReference"));
        Assert.Equal("PiperLang.Build", package.Attribute("Include")!.Value);
        Assert.Equal("__PIPER_VERSION__", package.Attribute("Version")!.Value);
    }
}
