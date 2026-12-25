using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Piper.Binding;
using Piper.Diagnostics;
using Piper.Formatting;
using Piper.LanguageServer;
using Piper.Plugins;
using Piper.Syntax;
using Piper.Text;

namespace Piper.Mcp;

/// <summary>Runs <c>piper</c> with these arguments in a folder, giving its exit code and what it wrote.</summary>
public delegate Task<(int ExitCode, string Output, string Error)> RunPiper(IReadOnlyList<string> arguments, string folder, CancellationToken cancellation);

/// <summary>
/// What an AI agent can ask the compiler. Each answer is worked out from the files as they are on disk now, since the
/// agent changes them with its own tools; nothing here changes a source file.
/// </summary>
/// <remarks>
/// Only programs in <paramref name="folder"/> are read. Unless it's <paramref name="trusted"/>, nothing that could run
/// its code is done: as in an editor, its own plugins, packages and assemblies aren't loaded, and its tests can't be run.
/// What does run its code runs in a process of its own (<paramref name="piper"/>), so it can be stopped, and what it
/// prints can't get into the protocol's stream.
/// </remarks>
public sealed class McpTools
{
    /// <summary>At most this many diagnostics, references or declarations in an answer, which says how many it left out.</summary>
    private const int Most = 100;

    private const int DefaultTimeout = 120, LongestTimeout = 1800;

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly string _folder;
    private readonly bool _trusted;
    private readonly RunPiper _piper;

    /// <summary>One at a time: the compiler's work is on the processor, and two test runs of a program would share its files.</summary>
    private readonly SemaphoreSlim _one = new(1, 1);

    public McpTools(string folder, bool trusted, RunPiper piper)
    {
        _folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        _trusted = trusted;
        _piper = piper;

        var program = new McpParameter("path", "string", "The program's folder (with a piper.json), or any .piper file in it; the server's own folder if left out.");
        var file = new McpParameter("path", "string", "The .piper file.", Required: true);
        McpParameter[] place =
        [
            file,
            new("symbol", "string", "The name to ask about: with 'line', as it's written there; without, as it's declared anywhere in the program ('Order', 'Order.total')."),
            new("line", "integer", "The line the name is on, from 1."),
            new("column", "integer", "The column, from 1: instead of 'symbol', or to pick between two of the same name on the line."),
        ];
        All =
        [
            new("diagnostics", "Check a program",
                "Type-check a program: its errors and warnings, each with its code, place and any quick fixes, as edits to make. Call it after changing a .piper file.",
                [program], Locked(Diagnostics)),
            new("describe", "Describe a name",
                "What a name in a program is: its signature with the types as Piper spells them, its documentation, where it's declared, what's known of it there, and for a function, what it calls.",
                place, Locked(DescribeSymbol)),
            new("references", "Find references",
                "Every use of a name in its program, by what it means rather than its text, each with its line and the function or type it's in: so, for a function, what calls it.",
                place, Locked(References)),
            new("symbols", "List declarations",
                "A program's declarations (types, functions, methods, fields, variants, constants) with their signatures and places.",
                [program, new("query", "string", "Only those whose name contains this.")], Locked(Symbols)),
            new("format", "Lay out a file",
                "The file as 'piper fmt' lays it out, or that it's laid out so already. It isn't changed.",
                [file], Locked(Format)),
            new("generated_csharp", "Show the generated C#",
                "The C# a file compiles to, to see what a piece of Piper really does. What only tests use is left out.",
                [file], Locked(CSharp)),
            new("program_docs", "Document a program",
                "The program documented as 'piper doc' does: its API, and its configuration keys, HTTP endpoints and messages. Without 'page', the index and the pages there are.",
                [program, new("page", "string", "A page, such as 'configuration.md', 'endpoints.md' or 'messages.md'.")], Locked(ProgramDocs)),
            new("reference", "Look up Piper",
                "Piper's own reference, for its syntax, types and plugins: a topic's section, the topics that mention some words, or with neither, the list of topics.",
                [
                    new("topic", "string", "A topic's name, or part of it, or a plugin's as piper.json has it: 'Pattern matching', 'Result', 'endpoints', 'remote-actors'."),
                    new("search", "string", "Words to find in the text, exactly as they're written."),
                    program with { Description = "The program it's for, as 'diagnostics' takes it: where plugins share a word, such as 'actor', the topic is its plugin's." },
                ], (arguments, _) => Task.FromResult(LookUp(arguments))),
            new("test", "Run tests",
                "Run a program's test blocks, and say which failed and why. This runs the program's code, and as 'piper test' does, records new shapes and compatible changes to them (the answer's 'recorded' lists them) and saves a property or simulated test's failing case beside the program.",
                [
                    program,
                    new("filter", "string", "Only the tests whose name contains this."),
                    new("seed", "integer", "Repeat a property or simulated test's failure, from the seed it showed."),
                    new("timeline", "boolean", "Show a failed simulated run's whole timeline, not only what led up to the failure."),
                    new("timeout", "integer", $"Seconds before the run is stopped ({DefaultTimeout} if left out, at most {LongestTimeout})."),
                ], LockedAsync(TestAsync)) { ReadOnly = false },
            new("check_shapes", "Check for breaking changes",
                "Compare the shapes the program records (APIs, messages, workflows, databases) with those on disk, or at a git tag or commit, saying what changed and what would break. Those on disk have what 'test' last recorded, so after running tests give 'since'.",
                [program, new("since", "string", "The git tag, branch or commit to compare with, such as 'HEAD'; the shapes on disk if left out.")], LockedAsync(CheckShapesAsync)) { ReadOnly = false },
        ];
    }

    public IReadOnlyList<McpTool> All { get; }

    private Func<McpArguments, CancellationToken, Task<string>> Locked(Func<McpArguments, string> run) =>
        LockedAsync((arguments, _) => Task.FromResult(run(arguments)));

    private Func<McpArguments, CancellationToken, Task<string>> LockedAsync(Func<McpArguments, CancellationToken, Task<string>> run) => async (arguments, cancellation) =>
    {
        await _one.WaitAsync(cancellation);
        try
        {
            return await run(arguments, cancellation);
        }
        finally
        {
            _one.Release();
        }
    };

    // Paths and programs

    /// <summary>A program to analyze: one of its files, and its folder (null for a file that's a program on its own).</summary>
    private sealed record Target(string File, string? Root);

    private string FullPath(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path, _folder));
        return IsInside(full) ? full : throw new ToolException($"'{path}' is outside {_folder}, the folder 'piper mcp' was started for.");
    }

    private bool IsInside(string full) =>
        full.Equals(_folder, PathComparison) || full.StartsWith(Path.TrimEndingDirectorySeparator(_folder) + Path.DirectorySeparatorChar, PathComparison) ||
        // A drive or `/` keeps its separator.
        (Path.EndsInDirectorySeparator(_folder) && full.StartsWith(_folder, PathComparison));

    /// <summary>A path as the agent would write it: relative to the server's folder, with '/'; whole, for a shared project outside it.</summary>
    private string Shown(string path)
    {
        var full = Path.GetFullPath(path);
        return IsInside(full) ? Path.GetRelativePath(_folder, full).Replace('\\', '/') : full;
    }

    private string SourceFile(McpArguments arguments)
    {
        var path = arguments.Text("path")!;
        var full = FullPath(path);
        if (!File.Exists(full))
            throw new ToolException(Directory.Exists(full) ? $"'{path}' is a folder; this takes a .piper file." : $"There's no file '{path}'.");
        if (!full.EndsWith(".piper", StringComparison.OrdinalIgnoreCase))
            throw new ToolException($"'{path}' isn't a .piper file.");
        RootOf(full);
        return full;
    }

    private string? RootOf(string file)
    {
        var root = Workspace.ProgramRoot(file);
        return root is null || IsInside(root) ? root
            : throw new ToolException($"This is part of the program in {root}, outside {_folder}; start 'piper mcp' for that folder.");
    }

    private Target Program(McpArguments arguments)
    {
        var path = arguments.Text("path") ?? ".";
        var full = FullPath(path);
        if (File.Exists(full))
        {
            if (full.EndsWith(".piper", StringComparison.OrdinalIgnoreCase))
                return new Target(full, RootOf(full));
            if (!Path.GetFileName(full).Equals(PiperProject.FileName, StringComparison.OrdinalIgnoreCase))
                throw new ToolException($"'{path}' isn't a .piper file or a program's folder.");
            full = Path.GetDirectoryName(full)!;
        }
        else if (!Directory.Exists(full))
        {
            throw new ToolException($"There's no file or folder '{path}'.");
        }

        var root = RootOf(Path.Combine(full, PiperProject.FileName));
        if (root is not null)
        {
            return LoadedProject.SourceFiles(root).FirstOrDefault() is { } first
                ? new Target(Workspace.Normalize(first), root)
                : throw new ToolException($"'{Shown(root)}' has no .piper files.");
        }
        // Without a piper.json each file is a program on its own, so a folder of them isn't one.
        var programs = Directory.EnumerateFiles(full, PiperProject.FileName, new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4 })
            .Select(p => Shown(Path.GetDirectoryName(p)!)).Order(StringComparer.Ordinal).Take(30).ToList();
        var files = Directory.EnumerateFiles(full, "*.piper").Select(Shown).Order(StringComparer.Ordinal).Take(30).ToList();
        throw new ToolException($"'{path}' isn't a program: it has no {PiperProject.FileName}." +
            (programs.Count > 0 ? $" Programs in it: {string.Join(", ", programs)}." : "") +
            (files.Count > 0 ? $" Files in it, each a program: {string.Join(", ", files)}." : ""));
    }

    private Workspace NewWorkspace() => new() { Trusted = _trusted };

    private (AnalysisResult Analysis, SourceText Source) Analyze(string file)
    {
        var analysis = NewWorkspace().Analyze(file);
        return (analysis, Workspace.SourceOf(analysis, file) ?? throw new ToolException($"'{Shown(file)}' couldn't be read."));
    }

    // Understanding

    private string Diagnostics(McpArguments arguments)
    {
        var target = Program(arguments);
        var workspace = NewWorkspace();
        var analysis = workspace.Analyze(target.File);
        var project = workspace.ProjectOf(target.Root).Errors;
        var all = project.Concat(analysis.Diagnostics)
            .OrderBy(d => d.Severity)
            .ThenBy(d => d.Source?.FileName, StringComparer.Ordinal)
            .ThenBy(d => d.Span.Start)
            .ToList();

        var items = new JsonArray();
        foreach (var diagnostic in all.Take(Most))
        {
            var item = new JsonObject
            {
                ["severity"] = diagnostic.Severity == DiagnosticSeverity.Error ? "error" : "warning",
                ["code"] = diagnostic.Code,
                ["message"] = diagnostic.Message,
            };
            if (diagnostic.Source is { } source)
            {
                AddPlace(item, source, diagnostic.Span);
                if (analysis.Sources.Contains(source) && Fixes(analysis, source, diagnostic) is { Count: > 0 } fixes)
                    item["fixes"] = fixes;
            }
            items.Add(item);
        }
        var result = new JsonObject
        {
            ["program"] = Shown(target.Root ?? target.File),
            ["files"] = analysis.Sources.Length,
            ["errors"] = all.Count(d => d.Severity == DiagnosticSeverity.Error),
            ["warnings"] = all.Count(d => d.Severity == DiagnosticSeverity.Warning),
        };
        if (all.Count > Most)
            result["leftOut"] = all.Count - Most;
        // Before the diagnostics, as it says how to read them.
        if (!project.IsEmpty)
        {
            result["note"] = !_trusted && project.Any(d => d.Code == "PIP0404")
                ? "What the program's piper.json lists wasn't all loaded, as this server wasn't started with --trust, so errors about names from it may not be real."
                : "What the program's piper.json lists wasn't all loaded, so errors about names from it may not be real; put that right first.";
        }
        result["diagnostics"] = items;
        return result.ToJsonString(Json);
    }

    /// <summary>The language server's quick fixes for a diagnostic, their edits given as places and text.</summary>
    private JsonArray Fixes(AnalysisResult analysis, SourceText source, Diagnostic diagnostic)
    {
        var fixes = new JsonArray();
        // As an editor gives it: some fixes are matched by the code, some by the place too.
        var asked = new JsonObject { ["code"] = diagnostic.Code, ["range"] = PiperLanguageServer.Range(source, diagnostic.Span) };
        foreach (var action in CodeActions.Actions(analysis, source, diagnostic.Span, [asked]).OfType<JsonObject>())
        {
            // An action says which of the diagnostics asked about it puts right.
            if (action["diagnostics"] is not JsonArray { Count: > 0 })
                continue;
            var edits = new JsonArray();
            foreach (var (uri, changes) in action["edit"]!["changes"]!.AsObject())
            {
                foreach (var change in changes!.AsArray())
                {
                    JsonNode start = change!["range"]!["start"]!, end = change["range"]!["end"]!;
                    edits.Add(new JsonObject
                    {
                        ["file"] = Shown(PiperLanguageServer.PathOf(uri)),
                        ["line"] = start["line"]!.GetValue<int>() + 1,
                        ["column"] = start["character"]!.GetValue<int>() + 1,
                        ["endLine"] = end["line"]!.GetValue<int>() + 1,
                        ["endColumn"] = end["character"]!.GetValue<int>() + 1,
                        ["newText"] = change["newText"]!.GetValue<string>(),
                    });
                }
            }
            fixes.Add(new JsonObject { ["title"] = action["title"]!.GetValue<string>(), ["edits"] = edits });
        }
        return fixes;
    }

    /// <summary>The position asked about: a name on a line, a line and column, or a name's declaration.</summary>
    private (SourceText Source, int Position) Locate(McpArguments arguments, AnalysisResult analysis, SourceText source)
    {
        var (symbol, line, column) = (arguments.Text("symbol"), arguments.Integer("line"), arguments.Integer("column"));
        if (line is null)
        {
            if (string.IsNullOrEmpty(symbol) || column is not null)
                throw new ToolException("Say what to ask about: 'symbol', with the 'line' it's on or alone for where it's declared, or 'line' and 'column'.");
            return Declaration(analysis, source, symbol);
        }
        if (line < 1 || line > source.LineCount)
            throw new ToolException($"{Shown(source.FileName)} has {source.LineCount} lines, so no line {line}.");
        if (symbol is null)
        {
            return column is >= 1 ? (source, source.GetPosition(line.Value - 1, column.Value - 1))
                : throw new ToolException("Say which name on the line, with 'symbol' (or 'column', from 1).");
        }

        // The name as written there; of a qualified one ('Order.total'), its last part.
        var name = symbol[(symbol.LastIndexOf('.') + 1)..];
        var text = LineText(source, line.Value);
        var places = new List<int>();
        for (int at = text.IndexOf(name, StringComparison.Ordinal); at >= 0 && name.Length > 0; at = text.IndexOf(name, at + 1, StringComparison.Ordinal))
        {
            bool Word(int index) => index >= 0 && index < text.Length && (char.IsLetterOrDigit(text[index]) || text[index] == '_');
            if (!(Word(at - 1) && Word(at)) && !(Word(at + name.Length - 1) && Word(at + name.Length)))
                places.Add(at);
        }
        if (places.Count == 0)
            throw new ToolException($"'{symbol}' isn't on line {line} of {Shown(source.FileName)}, which is: {text.Trim()}");
        var start = source.GetPosition(line.Value - 1, 0);
        // One the compiler knows, rather than the same word in a comment or a string.
        return (source, start + places
            .OrderBy(at => column is { } wanted ? Math.Abs(at + 1 - wanted) : 0)
            .ThenBy(at => analysis.Semantic.OccurrenceAt(source, start + at) is null ? 1 : 0)
            .First());
    }

    private (SourceText Source, int Position) Declaration(AnalysisResult analysis, SourceText source, string symbol)
    {
        var dot = symbol.LastIndexOf('.');
        var (container, name) = dot < 0 ? (null, symbol) : (symbol[..dot], symbol[(dot + 1)..]);
        var found = Declarations(analysis)
            .Where(d => d.File.ToString(d.Span) == name)
            .Where(d => container is null || Container(analysis, d) is { } inside && (inside == container || container.EndsWith("." + inside, StringComparison.Ordinal)))
            .ToList();
        // Its own file's first, if the name is declared in several.
        if (found.Count > 1 && found.Where(d => d.File == source).ToList() is [var own])
            found = [own];
        return found switch
        {
            [] => throw new ToolException($"The program declares no '{symbol}'. 'symbols' lists what it does; for a local or something from .NET, give a line it's used on."),
            [var one] => (one.File, one.Span.Start),
            _ => throw new ToolException($"'{symbol}' is declared more than once; give the file and line of one:\n" +
                string.Join('\n', found.Take(20).Select(d => $"- {SymbolDisplay.Describe(d.Symbol)} ({Shown(d.File.FileName)}:{d.File.GetLineColumn(d.Span.Start).Line})"))),
        };
    }

    /// <summary>What the program's files declare: not locals and parameters, nor what a plugin generates without a name in the file.</summary>
    private static IEnumerable<SymbolOccurrence> Declarations(AnalysisResult analysis) =>
        analysis.Semantic.Occurrences
            .Where(o => o.IsDeclaration && o.Symbol is not (VariableSymbol { Kind: not VariableKind.StaticField } or TypeParameterSymbol or NamespaceSymbol))
            .Where(o => analysis.Sources.Contains(o.File) && o.Span.End <= o.File.Length && IsWritten(o))
            .DistinctBy(o => (o.File, o.Span));

    /// <summary>
    /// Whether a declaration's name is what its file has there. A declaration a plugin generates can have a place in the
    /// plugin's template, which in this file is some other text.
    /// </summary>
    private static bool IsWritten(SymbolOccurrence declaration)
    {
        var text = declaration.File.ToString(declaration.Span);
        return declaration.Symbol switch
        {
            MethodSymbol { IsConstructor: true } constructor => text == constructor.ContainingType.Name || text == "this",
            MethodSymbol { IsAccessor: true } or IndexerSymbol => text == "this" || declaration.Symbol.Name.EndsWith(text, StringComparison.Ordinal),
            var symbol => text == symbol.Name,
        };
    }

    /// <summary>The top-level declaration a member is in: <c>Order</c>, for its field.</summary>
    private static string? Container(AnalysisResult analysis, SymbolOccurrence declaration) =>
        Enclosing(analysis, declaration.File, declaration.Span.Start) is { } outer && outer.Top.Name.Span != declaration.Span && !outer.Top.Name.IsMissing ? outer.Top.Name.Text : null;

    /// <summary>
    /// The top-level declaration around a position, the method in it if there's one, and what to call them: names the
    /// file has. A plugin's construct is several declarations in one place (an `actor Product` is a `Product`, and a
    /// `ProductEvent` nobody wrote), of which the one written is meant.
    /// </summary>
    private static (DeclarationSyntax Top, string Name, TextSpan Span)? Enclosing(AnalysisResult analysis, SourceText source, int position)
    {
        bool Around(TextSpan span) => span.Start <= position && position < span.End;
        bool IsNamed(Token name) => name.Span.End <= source.Length && source.ToString(name.Span) == name.Text;
        var unit = analysis.Units.FirstOrDefault(u => u.Source == source);
        if (unit?.Declarations.Where(d => Around(d.Span) && (d is TestDeclarationSyntax || IsNamed(d.Name))).MinBy(d => d.Span.Length) is not { } top)
            return null;
        if (top is TestDeclarationSyntax test)
            return (top, $"test \"{test.TestName}\"", top.Span);
        var methods = top switch
        {
            ExtendDeclarationSyntax extend => extend.Methods,
            ClassDeclarationSyntax type => type.Methods,
            TraitDeclarationSyntax trait => trait.Methods,
            _ => [],
        };
        return methods.Where(m => Around(m.Span) && IsNamed(m.Constructor?.ClassName ?? m.Name)).MinBy(m => m.Span.Length) is { } method
            ? (top, $"{top.Name.Text}.{method.Constructor?.ClassName.Text ?? method.Name.Text}", method.Span)
            : (top, top.Name.Text, top.Span);
    }

    private string DescribeSymbol(McpArguments arguments)
    {
        var (analysis, file) = Analyze(SourceFile(arguments));
        var (source, position) = Locate(arguments, analysis, file);
        var semantic = analysis.Semantic;
        if (semantic.PluginKeywords.FirstOrDefault(k => k.File == source && k.Span.Start <= position && position < k.Span.End) is { } word)
        {
            return new JsonObject
            {
                ["name"] = word.Text,
                ["kind"] = "keyword",
                ["plugin"] = word.Plugin,
                ["documentation"] = word.Description,
            }.ToJsonString(Json);
        }
        if (semantic.OccurrenceAt(source, position) is not { } occurrence)
        {
            if (semantic.ExpressionAt(source, position) is not { } expression || expression.Type == TypeSymbol.Error)
                throw new ToolException("The compiler has nothing to say about what's there: it isn't a name or an expression, or an error stops it being understood ('diagnostics' lists them).");
            var described = new JsonObject { ["kind"] = "expression", ["type"] = expression.Type.ToString() };
            AddPlace(described, source, expression.Span);
            return described.ToJsonString(Json);
        }

        var symbol = occurrence.Symbol;
        var result = new JsonObject { ["name"] = symbol.Name, ["kind"] = Kind(symbol), ["signature"] = SymbolDisplay.Describe(symbol) };
        if (symbol.Documentation is { } documentation)
            result["documentation"] = documentation;
        if (PiperLanguageServer.Known(semantic, source, occurrence) is { } known)
            result["known"] = known;
        if (semantic.DeclarationOf(symbol) is { } declaration)
        {
            result["declared"] = AddPlace([], declaration.File, declaration.Span);
            if (symbol is FunctionSymbol && Enclosing(analysis, declaration.File, declaration.Span.Start) is { } body)
            {
                var calls = semantic.Occurrences
                    .Where(o => o.File == declaration.File && !o.IsDeclaration && body.Span.Start <= o.Span.Start && o.Span.End <= body.Span.End)
                    .Select(o => o.Symbol).OfType<FunctionSymbol>().Distinct()
                    .Select(f => SymbolDisplay.Describe(f)).Distinct().Take(Most);
                result["calls"] = new JsonArray([.. calls.Select(c => (JsonNode)c)]);
            }
        }
        return result.ToJsonString(Json);
    }

    private string References(McpArguments arguments)
    {
        var (analysis, file) = Analyze(SourceFile(arguments));
        var (source, position) = Locate(arguments, analysis, file);
        if (analysis.Semantic.OccurrenceAt(source, position) is not { } occurrence)
            throw new ToolException("There's no name there that the compiler knows.");
        var all = analysis.Semantic.ReferencesTo(occurrence.Symbol)
            .OrderBy(r => r.File.FileName, StringComparer.Ordinal).ThenBy(r => r.Span.Start).ToList();
        var items = new JsonArray();
        foreach (var reference in all.Take(Most))
        {
            var (line, column) = reference.File.GetLineColumn(reference.Span.Start);
            var item = new JsonObject
            {
                ["file"] = Shown(reference.File.FileName),
                ["line"] = line,
                ["column"] = column,
                ["text"] = LineText(reference.File, line).Trim(),
            };
            if (reference.IsDeclaration)
                item["declaration"] = true;
            else if (Enclosing(analysis, reference.File, reference.Span.Start) is { } inside)
                item["in"] = inside.Name;
            items.Add(item);
        }
        var result = new JsonObject { ["signature"] = SymbolDisplay.Describe(occurrence.Symbol), ["count"] = all.Count, ["references"] = items };
        if (all.Count > Most)
            result["leftOut"] = all.Count - Most;
        return result.ToJsonString(Json);
    }

    private string Symbols(McpArguments arguments)
    {
        var analysis = NewWorkspace().Analyze(Program(arguments).File);
        var query = arguments.Text("query") ?? "";
        var all = Declarations(analysis)
            .Where(d => d.File.ToString(d.Span).Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderBy(d => d.File.FileName, StringComparer.Ordinal).ThenBy(d => d.Span.Start).ToList();
        var items = new JsonArray();
        foreach (var declaration in all.Take(Most))
        {
            var item = new JsonObject
            {
                ["name"] = declaration.File.ToString(declaration.Span),
                ["kind"] = Kind(declaration.Symbol),
                ["signature"] = SymbolDisplay.Describe(declaration.Symbol),
                ["file"] = Shown(declaration.File.FileName),
                ["line"] = declaration.File.GetLineColumn(declaration.Span.Start).Line,
            };
            if (Container(analysis, declaration) is { } container)
                item["in"] = container;
            items.Add(item);
        }
        var result = new JsonObject { ["count"] = all.Count, ["symbols"] = items };
        if (all.Count > Most)
            result["leftOut"] = all.Count - Most;
        return result.ToJsonString(Json);
    }

    private static string Kind(Symbol symbol) => symbol switch
    {
        ConstantSymbol => "constant",
        VariableSymbol { Kind: VariableKind.Parameter } => "parameter",
        VariableSymbol => "variable",
        MethodSymbol { IsConstructor: true } => "constructor",
        MethodSymbol { IsAccessor: true } => "property",
        MethodSymbol => "method",
        FunctionSymbol => "function",
        RecordSymbol { IsNewtype: true } => "newtype",
        RecordSymbol => "record",
        EnumSymbol => "enum",
        VariantSymbol => "variant",
        TraitSymbol => "trait",
        ClassSymbol => "class",
        TypeParameterSymbol => "type parameter",
        TypeSymbol => "type",
        FieldSymbol { IsProperty: true } or IndexerSymbol => "property",
        FieldSymbol => "field",
        EventSymbol => "event",
        NamespaceSymbol => "namespace",
        _ => "name",
    };

    private JsonObject AddPlace(JsonObject item, SourceText source, TextSpan span)
    {
        var (line, column) = source.GetLineColumn(Math.Min(span.Start, source.Length));
        var (endLine, endColumn) = source.GetLineColumn(Math.Min(span.End, source.Length));
        item["file"] = Shown(source.FileName);
        item["line"] = line;
        item["column"] = column;
        item["endLine"] = endLine;
        item["endColumn"] = endColumn;
        return item;
    }

    private static string LineText(SourceText source, int line)
    {
        var start = source.GetPosition(line - 1, 0);
        return source.ToString(TextSpan.FromBounds(start, source.GetPosition(line - 1, int.MaxValue / 2))).TrimEnd('\r', '\n');
    }

    // Layout, C# and documentation

    private string Format(McpArguments arguments)
    {
        var file = SourceFile(arguments);
        var source = new SourceText(File.ReadAllText(file), Shown(file));
        var (text, errors) = Formatter.Format(source);
        if (text is null)
            throw new ToolException("The file can't be laid out until these are put right:\n" + string.Join('\n', errors.Select(e => e.Format())));
        return text == source.Text ? "The file is laid out already." : text;
    }

    private string CSharp(McpArguments arguments)
    {
        var file = SourceFile(arguments);
        var result = NewWorkspace().Compile(file);
        if (!result.Success)
            throw new ToolException(Errors("The program has errors, so there's no C# yet", result.Diagnostics));
        var index = result.Sources.ToList().FindIndex(s => string.Equals(s.FileName, Workspace.Normalize(file), PathComparison));
        return result.Files[index].Text;
    }

    private string ProgramDocs(McpArguments arguments)
    {
        var target = Program(arguments);
        var workspace = NewWorkspace();
        var analysis = workspace.Analyze(target.File, document: true);
        if (analysis.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            throw new ToolException(Errors("The program has errors, so it can't be documented yet", analysis.Diagnostics));
        var name = Path.GetFileNameWithoutExtension(target.Root is null ? target.File : Path.GetFullPath(target.Root) + ".piper");
        var pages = ApiDocs.Write(analysis.Program, new ApiDocs.Options($"{name} API")
        {
            All = true,
            SkippedFiles = [.. workspace.SharedFiles(target.Root)],
            Operators = analysis.OperatorSections,
        }).Pages;
        var there = $"Pages: {string.Join(", ", pages.Keys)}";
        if (arguments.Text("page") is not { } page)
            return $"{there}\n\n{pages.GetValueOrDefault("index.md")}";
        return pages.FirstOrDefault(p => p.Key.Equals(page, StringComparison.OrdinalIgnoreCase)).Value
            ?? throw new ToolException($"There's no page '{page}'. {there}");
    }

    private string Errors(string why, IEnumerable<Diagnostic> diagnostics) =>
        $"{why}:\n" + string.Join('\n', diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(20).Select(d =>
            d.Source is { } source ? $"{Shown(source.FileName)}({source.GetLineColumn(d.Span.Start).Line},{source.GetLineColumn(d.Span.Start).Column}): {d.Code}: {d.Message}" : $"{d.Code}: {d.Message}"));

    private string LookUp(McpArguments arguments) => (arguments.Text("topic"), arguments.Text("search")) switch
    {
        ({ Length: > 0 }, { Length: > 0 }) => throw new ToolException("Give 'topic' or 'search', not both."),
        ({ Length: > 0 } topic, _) => Reference.Section(topic, PluginsOf(arguments)),
        (_, { Length: > 0 } search) => Reference.Search(search) ?? $"Nothing mentions '{search}'.",
        _ => Reference.Contents(),
    };

    /// <summary>The plugins the program asked about lists in its piper.json; none if the server's own folder, for want of a 'path', isn't one.</summary>
    private IReadOnlyCollection<string> PluginsOf(McpArguments arguments)
    {
        Target target;
        try
        {
            target = Program(arguments);
        }
        catch (ToolException) when (arguments.Text("path") is null)
        {
            return [];
        }
        var project = target.Root is null ? null : Path.Combine(target.Root, PiperProject.FileName);
        return project is not null && File.Exists(project) && PiperProject.Load(project).Project is { } loaded ? loaded.Plugins : [];
    }

    // Running

    private void NeedsTrust(string what)
    {
        if (!_trusted)
        {
            throw new ToolException($"{what} can run the program's code, so it needs this server to be started with 'piper mcp --trust'. " +
                "That's for the person whose machine this is to decide: ask them.");
        }
    }

    /// <summary>
    /// The program as `piper`, run in the server's folder, is given it, so the paths it writes are the agent's too: its
    /// folder or file, as a path that can't be taken for an option.
    /// </summary>
    private string Input(Target target) => Shown(target.Root ?? target.File) is var path && path == "." ? path : "./" + path;

    private async Task<string> TestAsync(McpArguments arguments, CancellationToken cancellation)
    {
        NeedsTrust("Running tests");
        var target = Program(arguments);
        var timeout = arguments.Integer("timeout") ?? DefaultTimeout;
        if (timeout is < 1 or > LongestTimeout)
            throw new ToolException($"'timeout' is from 1 to {LongestTimeout} seconds.");

        // The results come in a file, as what the tests print goes to the same output as `piper test`'s own.
        var results = Path.Combine(Path.GetTempPath(), $"piper-mcp-{Guid.NewGuid():N}.json");
        List<string> command = ["test", Input(target), "--results", results];
        if (arguments.Text("filter") is { Length: > 0 } filter)
            command.AddRange(["--filter", filter]);
        if (arguments.Integer("seed") is { } seed)
            command.AddRange(["--seed", seed.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        if (arguments.Flag("timeline"))
            command.Add("--timeline");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(timeout));
        try
        {
            var (_, output, error) = await _piper(command, _folder, limit.Token);
            if (File.Exists(results))
                return await File.ReadAllTextAsync(results, cancellation);
            throw new ToolException("The tests didn't run:\n" + Both(output, error));
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new ToolException($"The tests hadn't finished after {timeout} seconds, so they were stopped. Give a 'filter' for some of them, or a longer 'timeout'.");
        }
        finally
        {
            File.Delete(results);
        }
    }

    private async Task<string> CheckShapesAsync(McpArguments arguments, CancellationToken cancellation)
    {
        NeedsTrust("Checking shapes");
        var target = Program(arguments);
        if (target.Root is null || !File.Exists(Path.Combine(target.Root, PiperProject.FileName)))
            throw new ToolException($"Shapes are recorded by a program with a {PiperProject.FileName}, which this hasn't.");
        List<string> command = ["check", Input(target)];
        if (arguments.Text("since") is { Length: > 0 } since)
        {
            // It's given to git, which would take it for an option.
            if (since.StartsWith('-'))
                throw new ToolException($"'{since}' isn't a git tag, branch or commit.");
            command.AddRange(["--since", since]);
        }
        var (exitCode, output, error) = await _piper(command, _folder, cancellation);
        // The shapes are listed on its output whether or not any breaks; without them, something stopped it.
        if (output.Length == 0)
            throw new ToolException("The shapes couldn't be compared:\n" + error.Trim());
        var disk = arguments.Text("since") is { Length: > 0 } ? ""
            : "\n\nCompared with the shapes on disk, which building, running or testing the program brings up to date with compatible changes. " +
              "To see all that changed since a version, give it as 'since', such as 'HEAD'.";
        return $"{(exitCode == 0 ? "Nothing breaking." : "BREAKING changes.")}\n\n{Both(output, error)}{disk}";
    }

    private static string Both(string output, string error) => string.Join('\n', new[] { error.Trim(), output.Trim() }.Where(t => t.Length > 0));
}
