using System.Collections.Immutable;
using Piper;
using Piper.Diagnostics;
using Piper.Plugins;
using Piper.Text;

/// <summary>
/// <c>piper doc &lt;folder&gt; [-o &lt;dir&gt;] [--all]</c>: the program's API as Markdown pages, from its declarations and
/// their <c>///</c> comments (see <see cref="ApiDocs"/>), written to <c>docs/api</c> in the folder unless <c>-o</c> says
/// where. Only what's <c>public</c>, unless <c>--all</c>.
/// </summary>
internal static class Doc
{
    public const string Usage = """
        Usage:
          piper doc <folder> [-o <dir>] [--all]
                       Write the program's API as Markdown, from its declarations and their /// comments: index.md,
                       and a page for each namespace, in <dir> (default: <folder>/docs/api). Only what's public,
                       unless --all, which documents everything but tests and Main.
        """;

    public static int Run(string[] arguments)
    {
        if (arguments is not [var folder, .. var options] || folder.StartsWith('-'))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }
        string? output = null;
        var all = false;
        for (int i = 0; i < options.Length; i++)
        {
            if (options[i] is "-o" or "--output" && i + 1 < options.Length)
                output = options[++i];
            else if (options[i] == "--all")
                all = true;
            else
            {
                Console.Error.WriteLine($"Unknown argument '{options[i]}'.");
                Console.Error.WriteLine(Usage);
                return 2;
            }
        }
        if (!Directory.Exists(folder))
        {
            Console.Error.WriteLine($"There's no folder {folder}.");
            return 2;
        }

        ImmutableArray<IPiperPlugin> plugins = [];
        var references = ProgramReferences.None;
        ImmutableArray<string> shared = [];
        string? name = null;
        if (File.Exists(Path.Combine(folder, PiperProject.FileName)))
        {
            var (loaded, errors) = LoadedProject.Load(folder);
            foreach (var error in errors)
                Console.Error.WriteLine(error.Format());
            if (loaded is null)
                return 2;
            (plugins, references, shared, name) = (loaded.Plugins, loaded.References, loaded.SharedFiles, loaded.Project.Name);
        }
        var paths = shared.Concat(LoadedProject.SourceFiles(folder)).ToList();
        if (paths.Count == shared.Length)
        {
            Console.Error.WriteLine($"{folder} has no .piper files.");
            return 2;
        }
        var sources = paths.Select(path => new SourceText(File.ReadAllText(path), Path.GetFullPath(path))).ToList();
        var sharedFiles = sources.Take(shared.Length).Select(s => s.FileName).ToImmutableHashSet();
        var analysis = Compilation.Analyze(sources, plugins, references, sharedFiles);
        var problems = analysis.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (problems.Count > 0)
        {
            foreach (var problem in problems)
                Console.Error.WriteLine(problem.Format());
            Console.Error.WriteLine("The program has errors, so its API can't be documented yet.");
            return 1;
        }

        var title = name ?? Path.GetFileName(Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var result = ApiDocs.Write(analysis.Program, new ApiDocs.Options($"{title} API") { All = all, SkippedFiles = sharedFiles });
        var directory = output ?? Path.Combine(folder, "docs", "api");
        Directory.CreateDirectory(directory);
        foreach (var (path, text) in result.Pages)
            File.WriteAllText(Path.Combine(directory, path), text);
        Console.WriteLine($"Wrote {result.Pages.Count} page{(result.Pages.Count == 1 ? "" : "s")} to {directory}, documenting {result.Documented} declaration{(result.Documented == 1 ? "" : "s")}.");
        if (result.Documented == 0 && !all)
            Console.WriteLine("Nothing is public: mark the API 'public', or document everything with --all.");
        return 0;
    }
}
