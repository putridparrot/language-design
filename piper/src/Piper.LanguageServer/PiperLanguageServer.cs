using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Piper.Binding;
using Piper.Diagnostics;
using Piper.Plugins;
using Piper.Syntax;
using Piper.Text;

namespace Piper.LanguageServer;

/// <summary>
/// A Language Server Protocol server for Piper: diagnostics as you type, hover, go to definition, find references,
/// rename, completion, signature help, inlay hints, semantic highlighting, quick fixes and an outline. Every edit re-analyzes the document's program (see <see cref="Workspace"/>) with the
/// compiler's parser and binder, which recover from errors, so incomplete code still gets answers.
/// </summary>
public sealed class PiperLanguageServer
{
    private readonly Workspace _workspace = new();
    private readonly Func<JsonObject, Task> _send;
    private readonly HashSet<string> _published = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private bool _shutdown;

    /// <param name="send">Writes a message (a notification such as published diagnostics) to the client.</param>
    public PiperLanguageServer(Func<JsonObject, Task> send) => _send = send;

    /// <summary>Serves LSP over the given streams (stdin and stdout for `piper lsp`) until the client exits.</summary>
    public static async Task<int> RunAsync(Stream input, Stream output)
    {
        var connection = new JsonRpcConnection(input, output);
        var server = new PiperLanguageServer(message => connection.WriteAsync(message));
        while (await connection.ReadAsync() is { } message)
        {
            var method = message["method"]?.GetValue<string>();
            // A response to a request of ours (see SendRequestAsync), which needs no answer.
            if (method is null && message["id"] is not null)
                continue;
            if (method == "exit")
                return server._shutdown ? 0 : 1;

            var id = message["id"]?.DeepClone();
            JsonObject? response = null;
            try
            {
                var result = await server.HandleAsync(method, message["params"] as JsonObject);
                if (id is not null)
                    response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
            }
            catch (Exception exception) when (id is not null)
            {
                response = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["error"] = new JsonObject { ["code"] = exception is MethodNotFoundException ? -32601 : -32603, ["message"] = exception.Message },
                };
            }
            catch (Exception)
            {
                // A failing notification has no one to answer; keep serving.
            }
            if (response is not null)
                await connection.WriteAsync(response);
        }
        return 0;
    }

    private sealed class MethodNotFoundException(string method) : Exception($"Unknown method '{method}'.");

    /// <summary>Handles one request or notification, returning the result for a request.</summary>
    public async Task<JsonNode?> HandleAsync(string? method, JsonObject? parameters)
    {
        switch (method)
        {
            case "initialize":
                ReadClientCapabilities(parameters);
                return Initialize();
            case "initialized":
                await WatchAddedPluginsAsync();
                return null;
            case "piper/trust":
                // The editor's user has trusted (or stopped trusting) the workspace, so load what piper.json lists, or not.
                _workspace.Trusted = parameters?["trusted"]?.GetValue<bool>() != false;
                await ReanalyzeOpenFilesAsync();
                return null;
            case "$/cancelRequest":
            case "$/setTrace":
            case "workspace/didChangeConfiguration":
                return null;
            case "shutdown":
                _shutdown = true;
                return null;
            case "textDocument/didOpen":
            {
                var document = parameters!["textDocument"]!;
                var path = PathOf(document["uri"]!.GetValue<string>());
                _workspace.Open(path, document["text"]!.GetValue<string>());
                await PublishAsync(path);
                return null;
            }
            case "textDocument/didChange":
            {
                // Full sync: the last change holds the whole text.
                var path = PathOf(parameters!["textDocument"]!["uri"]!.GetValue<string>());
                var changes = parameters["contentChanges"]!.AsArray();
                _workspace.Change(path, changes[^1]!["text"]!.GetValue<string>());
                await PublishAsync(path);
                return null;
            }
            case "textDocument/didSave":
                await PublishAsync(PathOf(parameters!["textDocument"]!["uri"]!.GetValue<string>()));
                return null;
            case "textDocument/didClose":
            {
                var path = PathOf(parameters!["textDocument"]!["uri"]!.GetValue<string>());
                _workspace.Close(path);
                // Its unsaved changes are gone, so the program on disk is what counts now.
                if (File.Exists(path))
                    await PublishAsync(path);
                else
                    await SendDiagnosticsAsync(path, []);
                return null;
            }
            case "workspace/didChangeWatchedFiles":
            {
                // piper.json isn't a document the client opens, so its changes arrive as file events, as do those to
                // the plugins added with `piper plugin add`.
                bool pluginsChanged = false;
                foreach (var change in parameters!["changes"]!.AsArray().OfType<JsonObject>())
                {
                    var path = PathOf(change["uri"]!.GetValue<string>());
                    if (IsInAddedPlugins(path))
                        pluginsChanged = true;
                    if (!string.Equals(Path.GetFileName(path), PiperProject.FileName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (change["type"]?.GetValue<int>() == 3)
                        await SendDiagnosticsAsync(path, []);
                    else
                        await PublishProjectAsync(Path.GetDirectoryName(path));
                }
                if (pluginsChanged)
                    await ReanalyzeOpenFilesAsync();
                return null;
            }
            case "textDocument/hover":
                return At(parameters!, Hover);
            case "textDocument/definition":
                return At(parameters!, Definition);
            case "textDocument/typeDefinition":
                return At(parameters!, TypeDefinition);
            case "textDocument/references":
                return At(parameters!, (analysis, source, position) =>
                    References(analysis, source, position, parameters!["context"]?["includeDeclaration"]?.GetValue<bool>() ?? true));
            case "textDocument/documentHighlight":
                return At(parameters!, Highlights);
            case "textDocument/prepareRename":
                return At(parameters!, PrepareRename);
            case "textDocument/rename":
                return At(parameters!, (analysis, source, position) => Rename(analysis, source, position, parameters!["newName"]!.GetValue<string>()));
            case "textDocument/completion":
                return At(parameters!, (analysis, source, position) => Completion.Items(analysis, source, position));
            case "piper/autoClose":
                // Asked by the VS Code extension when `>` is typed: the closing tag to insert after the cursor, if any.
                return At(parameters!, (_, source, position) =>
                    MarkupCompletion.AutoClose(source, position) is { } snippet ? new JsonObject { ["snippet"] = snippet } : null);
            case "textDocument/signatureHelp":
                return At(parameters!, SignatureHelp.Help);
            case "textDocument/inlayHint":
                return InDocument(parameters!, (analysis, source) => InlayHints.Hints(analysis, source, SpanOf(source, parameters!["range"]!)));
            case "textDocument/semanticTokens/full":
                return InDocument(parameters!, SemanticTokens.Tokens);
            case "textDocument/formatting":
                // `piper fmt`'s layout, as one edit of the whole document; none if it's laid out already, or doesn't lex.
                return InDocument(parameters!, (_, source) =>
                    Piper.Formatting.Formatter.Format(source).Text is { } formatted && formatted != source.Text
                        ? new JsonArray(new JsonObject { ["range"] = Range(source, new TextSpan(0, source.Length)), ["newText"] = formatted })
                        : new JsonArray());
            case "textDocument/codeAction":
                return InDocument(parameters!, (analysis, source) =>
                    CodeActions.Actions(analysis, source, SpanOf(source, parameters!["range"]!), parameters!["context"]?["diagnostics"] as JsonArray ?? []));
            case "textDocument/documentSymbol":
            {
                var path = PathOf(parameters!["textDocument"]!["uri"]!.GetValue<string>());
                var analysis = _workspace.AnalysisOf(path);
                var unit = analysis.Units.FirstOrDefault(u => Workspace.SourceOf(analysis, path) == u.Source);
                return unit is null ? new JsonArray() : DocumentSymbols(unit);
            }
            default:
                if (method is not null && method.StartsWith("$/", StringComparison.Ordinal))
                    return null;
                throw new MethodNotFoundException(method ?? "?");
        }
    }

    // Plugins added while the editor is open

    /// <summary>Whether the client can watch files outside the workspace for us, and refresh its semantic tokens when asked.</summary>
    private bool _canWatchOutsideWorkspace, _canRefreshTokens;

    private int _requests;

    private void ReadClientCapabilities(JsonObject? parameters)
    {
        var workspace = parameters?["capabilities"]?["workspace"];
        var watching = workspace?["didChangeWatchedFiles"];
        _canWatchOutsideWorkspace = watching?["dynamicRegistration"]?.GetValue<bool>() == true &&
                                    watching["relativePatternSupport"]?.GetValue<bool>() == true;
        _canRefreshTokens = workspace?["semanticTokens"]?["refreshSupport"]?.GetValue<bool>() == true;
        // An editor with workspace trust says whether this workspace is trusted; others don't, and are trusted.
        _workspace.Trusted = parameters?["initializationOptions"]?["trusted"]?.GetValue<bool>() != false;
    }

    /// <summary>
    /// Asks the client to tell us about changes in the folder of plugins added with `piper plugin add`, which is outside
    /// the workspace, so a plugin added while the editor is open is used at once. The folder is made if need be, since
    /// a client may not watch one that doesn't exist.
    /// </summary>
    private async Task WatchAddedPluginsAsync()
    {
        if (!_canWatchOutsideWorkspace)
            return;
        try
        {
            Directory.CreateDirectory(AddedPlugins.Directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return;
        }
        var watcher = new JsonObject
        {
            ["globPattern"] = new JsonObject { ["baseUri"] = new Uri(Path.GetFullPath(AddedPlugins.Directory)).AbsoluteUri, ["pattern"] = "**/*.dll" },
        };
        await SendRequestAsync("client/registerCapability", new JsonObject
        {
            ["registrations"] = new JsonArray(new JsonObject
            {
                ["id"] = "piper-added-plugins",
                ["method"] = "workspace/didChangeWatchedFiles",
                ["registerOptions"] = new JsonObject { ["watchers"] = new JsonArray(watcher) },
            }),
        });
    }

    private static bool IsInAddedPlugins(string path)
    {
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AddedPlugins.Directory)) + Path.DirectorySeparatorChar;
        return path.StartsWith(folder, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    /// <summary>Analyzes each open document again (its plugins may have changed), and has the client colour them again.</summary>
    private async Task ReanalyzeOpenFilesAsync()
    {
        foreach (var path in _workspace.OpenFiles)
        {
            // A piper.json may be open as a document too, but it isn't a program file.
            if (path.EndsWith(".piper", StringComparison.OrdinalIgnoreCase))
                await PublishAsync(path);
        }
        if (_canRefreshTokens)
            await SendRequestAsync("workspace/semanticTokens/refresh", null);
    }

    /// <summary>Sends the client a request; its response is ignored (<see cref="RunAsync"/> skips responses).</summary>
    private Task SendRequestAsync(string method, JsonObject? parameters) =>
        _send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = $"piper-{++_requests}", ["method"] = method, ["params"] = parameters });

    private static JsonObject Initialize() => new()
    {
        ["capabilities"] = new JsonObject
        {
            ["textDocumentSync"] = new JsonObject { ["openClose"] = true, ["change"] = 1, ["save"] = true },
            ["hoverProvider"] = true,
            ["definitionProvider"] = true,
            ["typeDefinitionProvider"] = true,
            ["referencesProvider"] = true,
            ["documentHighlightProvider"] = true,
            ["renameProvider"] = new JsonObject { ["prepareProvider"] = true },
            ["documentSymbolProvider"] = true,
            ["documentFormattingProvider"] = true,
            ["completionProvider"] = new JsonObject { ["triggerCharacters"] = new JsonArray(".") },
            ["signatureHelpProvider"] = new JsonObject { ["triggerCharacters"] = new JsonArray("(", ","), ["retriggerCharacters"] = new JsonArray(")") },
            ["inlayHintProvider"] = true,
            ["semanticTokensProvider"] = new JsonObject { ["legend"] = SemanticTokens.Legend(), ["full"] = true },
            ["codeActionProvider"] = new JsonObject { ["codeActionKinds"] = new JsonArray("quickfix") },
        },
        ["serverInfo"] = new JsonObject { ["name"] = "piper", ["version"] = PiperVersion.Current },
    };

    // Diagnostics

    /// <summary>Re-analyzes the document's program and publishes diagnostics for each of its files.</summary>
    private async Task PublishAsync(string path)
    {
        var analysis = _workspace.Analyze(path);
        var root = Workspace.ProgramRoot(path);
        var problem = ProjectProblem(root);
        foreach (var source in analysis.Sources)
        {
            // Other files of the program get diagnostics too, but only open ones keep them published.
            var diagnostics = analysis.Diagnostics.Where(d => d.Source == source).ToList();
            // A piper.json that couldn't be loaded whole explains errors here, so each file says so, where it's seen.
            if (problem is not null && root is not null && Workspace.Normalize(source.FileName).StartsWith(root, StringComparison.OrdinalIgnoreCase))
                diagnostics.Insert(0, new Diagnostic("PIP0408", DiagnosticSeverity.Warning, new TextSpan(0, 0), problem) { Source = source });
            if (_workspace.IsOpen(source.FileName) || diagnostics.Count > 0 || _published.Contains(source.FileName))
                await SendDiagnosticsAsync(source.FileName, diagnostics);
        }
        await PublishProjectAsync(Workspace.ProgramRoot(path));
    }

    /// <summary>
    /// What's wrong with the piper.json of the program in <paramref name="root"/>, said for its code's files: errors in
    /// it (a plugin this piper doesn't know, say) leave out what it couldn't load, so code needing that shows errors that
    /// aren't really its own. Null if nothing's wrong. A plugin it doesn't know is most often a newer one than the copy of
    /// piper running the editor has, which is worth saying.
    /// </summary>
    private string? ProjectProblem(string? root)
    {
        var errors = _workspace.ProjectOf(root).Errors.Where(e => e.Severity == DiagnosticSeverity.Error).ToList();
        if (errors.Count == 0)
            return null;
        var said = $"This program's piper.json has {(errors.Count == 1 ? "a problem" : $"{errors.Count} problems")}, so code needing what it " +
                   $"couldn't load shows errors here that aren't its own: {errors[0].Message}";
        if (errors.Any(e => e.Message.Contains("isn't one that comes with piper", StringComparison.Ordinal)))
        {
            said += $" The editor's language server is piper {PiperVersion.Current} ({Environment.ProcessPath}): if this program's plugins come " +
                    "with a newer piper, update the tool (dotnet tool update -g PiperLang, adding --add-source for a local pack; close the editor " +
                    "first, as its server holds the tool's files), or point the piper.server.path setting at the newer one.";
        }
        return said;
    }

    /// <summary>
    /// Publishes the errors in the piper.json of the program in <paramref name="root"/>, if it has one, including those
    /// loading its plugins.
    /// </summary>
    private async Task PublishProjectAsync(string? root)
    {
        if (root is null)
            return;
        var path = Path.Combine(root, PiperProject.FileName);
        if (!File.Exists(path))
            return;
        var errors = _workspace.ProjectOf(root).Errors;
        if (errors.Length > 0 || _published.Contains(path))
            await SendDiagnosticsAsync(path, errors);
    }

    private async Task SendDiagnosticsAsync(string path, IReadOnlyList<Diagnostic> diagnostics)
    {
        if (diagnostics.Count > 0)
            _published.Add(path);
        else
            _published.Remove(path);

        var source = diagnostics.FirstOrDefault()?.Source;
        var items = new JsonArray();
        foreach (var diagnostic in diagnostics)
        {
            items.Add(new JsonObject
            {
                ["range"] = Range(source!, diagnostic.Span),
                ["severity"] = diagnostic.Severity == DiagnosticSeverity.Error ? 1 : 2,
                ["code"] = diagnostic.Code,
                ["source"] = "piper",
                ["message"] = diagnostic.Message,
            });
        }
        await _send(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "textDocument/publishDiagnostics",
            ["params"] = new JsonObject { ["uri"] = UriOf(path), ["diagnostics"] = items },
        });
    }

    // Requests at a position

    private JsonNode? At(JsonObject parameters, Func<AnalysisResult, SourceText, int, JsonNode?> handler)
    {
        var path = PathOf(parameters["textDocument"]!["uri"]!.GetValue<string>());
        var analysis = _workspace.AnalysisOf(path);
        if (Workspace.SourceOf(analysis, path) is not { } source)
            return null;
        var position = parameters["position"]!;
        var offset = source.GetPosition(position["line"]!.GetValue<int>(), position["character"]!.GetValue<int>());
        return handler(analysis, source, offset);
    }

    private JsonNode? InDocument(JsonObject parameters, Func<AnalysisResult, SourceText, JsonNode?> handler)
    {
        var path = PathOf(parameters["textDocument"]!["uri"]!.GetValue<string>());
        var analysis = _workspace.AnalysisOf(path);
        return Workspace.SourceOf(analysis, path) is { } source ? handler(analysis, source) : null;
    }

    private static TextSpan SpanOf(SourceText source, JsonNode range)
    {
        int Offset(JsonNode position) => source.GetPosition(position["line"]!.GetValue<int>(), position["character"]!.GetValue<int>());
        return TextSpan.FromBounds(Offset(range["start"]!), Offset(range["end"]!));
    }

    private static JsonNode? Hover(AnalysisResult analysis, SourceText source, int position)
    {
        string text;
        string? documentation = null;
        TextSpan span;
        if (analysis.Semantic.PluginKeywords.FirstOrDefault(k => k.File == source && k.Span.Start <= position && position < k.Span.End) is { } word)
        {
            // A plugin's keyword, or a word special to its construct: what it means, from the plugin.
            var what = word.Text == word.Keyword.Text ? "keyword" : $"in '{word.Keyword.Text}'";
            return new JsonObject
            {
                ["contents"] = new JsonObject
                {
                    ["kind"] = "markdown",
                    ["value"] = $"**{word.Text}** ({what}, from the `{word.Plugin}` plugin)" + (word.Description is { } description ? $"\n\n{description}" : ""),
                },
                ["range"] = Range(source, word.Span),
            };
        }
        if (analysis.Semantic.OccurrenceAt(source, position) is { } occurrence)
        {
            text = SymbolDisplay.Describe(occurrence.Symbol);
            documentation = Known(analysis.Semantic, source, occurrence) is { } known
                ? occurrence.Symbol.Documentation is { } own ? $"{known}\n\n{own}" : known
                : occurrence.Symbol.Documentation;
            span = occurrence.Span;
        }
        else if (MarkupHover.At(source, position) is { } html)
        {
            // HTML's own element or attribute (a component is its function, above): what it's for, and where to read more.
            return new JsonObject
            {
                ["contents"] = new JsonObject { ["kind"] = "markdown", ["value"] = html.Markdown },
                ["range"] = Range(source, html.Span),
            };
        }
        else if (analysis.Semantic.ExpressionAt(source, position) is { Type: var type } expression && type != TypeSymbol.Error)
        {
            text = type.ToString();
            span = expression.Span;
        }
        else
        {
            return null;
        }
        return new JsonObject
        {
            ["contents"] = new JsonObject
            {
                ["kind"] = "markdown",
                ["value"] = $"```piper\n{text}\n```" + (documentation is null ? "" : $"\n\n{documentation}"),
            },
            ["range"] = Range(source, span),
        };
    }

    /// <summary>
    /// What the <c>requires</c> analysis knew at a name: for a variable's use, its facts (<c>Known here: amount &gt; 0m</c>)
    /// or that nothing reaches it; for a call with <c>requires</c>, each condition and whether it always holds there.
    /// </summary>
    private static string? Known(SemanticModel semantic, SourceText source, SymbolOccurrence occurrence)
    {
        if (occurrence.IsDeclaration)
            return null;
        if (occurrence.Symbol is VariableSymbol && semantic.KnownAt(source, occurrence.Span) is { } known)
        {
            return !known.Reached ? "Never reached here."
                : known.Facts.Count == 0 ? null
                : "Known here: " + string.Join(", ", known.Facts.Select(f => $"`{f}`"));
        }
        if (semantic.ContractsAt(source, occurrence.Span, occurrence.Symbol) is { } contracts)
            return string.Join("  \n", contracts.Conditions.Select(c => c.Split(": ", 2) is [var condition, var verdict] ? $"`{condition}`: {verdict}" : c));
        return null;
    }

    private static JsonNode? Definition(AnalysisResult analysis, SourceText source, int position) =>
        analysis.Semantic.OccurrenceAt(source, position) is { } occurrence &&
        analysis.Semantic.DeclarationOf(occurrence.Symbol) is { } declaration
            ? Location(declaration.File, declaration.Span)
            : null;

    /// <summary>
    /// Go to Type Definition: the declaration of the type of what's at <paramref name="position"/> (a variable, field,
    /// property, parameter or other expression; a function's result; a type itself). For a type made of others, the
    /// Piper types in it, outermost first: <c>List&lt;Point&gt;</c>, <c>Point?</c> and <c>(Point, Circle)</c> lead to Point
    /// (and Circle). .NET types have no source to go to.
    /// </summary>
    private static JsonNode? TypeDefinition(AnalysisResult analysis, SourceText source, int position)
    {
        var type = analysis.Semantic.OccurrenceAt(source, position)?.Symbol switch
        {
            VariableSymbol variable => variable.Type,
            ConstantSymbol constant => constant.Type,
            FieldSymbol field => field.Type,
            IndexerSymbol indexer => indexer.Type,
            FunctionSymbol function => function.ReturnType,
            TypeSymbol named => named,
            _ => analysis.Semantic.ExpressionAt(source, position)?.Type,
        };
        if (type is null)
            return null;

        var locations = new JsonArray();
        foreach (var declaration in PiperTypesIn(type).Distinct().Select(analysis.Semantic.DeclarationOf).OfType<SymbolOccurrence>())
            locations.Add(Location(declaration.File, declaration.Span));
        return locations.Count == 0 ? null : locations;
    }

    /// <summary>The type's definition, then those of the types it's made of: its type arguments, a tuple's elements.</summary>
    private static IEnumerable<TypeSymbol> PiperTypesIn(TypeSymbol type)
    {
        yield return type.OriginalDefinition;
        var parts = type is TupleTypeSymbol tuple ? tuple.ElementTypes : type.TypeArguments;
        foreach (var part in parts)
        {
            foreach (var inner in PiperTypesIn(part))
                yield return inner;
        }
    }

    private static JsonNode? References(AnalysisResult analysis, SourceText source, int position, bool includeDeclaration)
    {
        if (analysis.Semantic.OccurrenceAt(source, position) is not { } occurrence)
            return null;
        var locations = new JsonArray();
        foreach (var reference in analysis.Semantic.ReferencesTo(occurrence.Symbol).Where(r => includeDeclaration || !r.IsDeclaration))
            locations.Add(Location(reference.File, reference.Span));
        return locations;
    }

    private static JsonNode? Highlights(AnalysisResult analysis, SourceText source, int position)
    {
        if (analysis.Semantic.OccurrenceAt(source, position) is not { } occurrence)
            return null;
        var highlights = new JsonArray();
        foreach (var reference in analysis.Semantic.ReferencesTo(occurrence.Symbol).Where(r => r.File == source))
            highlights.Add(new JsonObject { ["range"] = Range(source, reference.Span), ["kind"] = reference.IsDeclaration ? 3 : 2 });
        return highlights;
    }

    /// <summary>Only symbols declared in the program can be renamed, not builtins or .NET members.</summary>
    private static JsonNode? PrepareRename(AnalysisResult analysis, SourceText source, int position) =>
        analysis.Semantic.OccurrenceAt(source, position) is { } occurrence && analysis.Semantic.DeclarationOf(occurrence.Symbol) is not null
            ? Range(source, occurrence.Span)
            : null;

    private static JsonNode? Rename(AnalysisResult analysis, SourceText source, int position, string newName)
    {
        if (analysis.Semantic.OccurrenceAt(source, position) is not { } occurrence || analysis.Semantic.DeclarationOf(occurrence.Symbol) is null)
            return null;
        var changes = new JsonObject();
        foreach (var file in analysis.Semantic.ReferencesTo(occurrence.Symbol).GroupBy(r => r.File))
        {
            var edits = new JsonArray();
            foreach (var reference in file)
                edits.Add(new JsonObject { ["range"] = Range(file.Key, reference.Span), ["newText"] = newName });
            changes[UriOf(file.Key.FileName)] = edits;
        }
        return new JsonObject { ["changes"] = changes };
    }

    // Outline

    private static JsonArray DocumentSymbols(CompilationUnitSyntax unit)
    {
        var symbols = new JsonArray();
        foreach (var declaration in unit.Declarations)
        {
            if (declaration.Name.IsMissing)
                continue;
            var (kind, children) = declaration switch
            {
                FunctionDeclarationSyntax or TestDeclarationSyntax => (12, []),
                ConstDeclarationSyntax => (14, []),
                RecordDeclarationSyntax r => (23, r.Fields.Select(f => (f.Name, f.Span, 8))),
                EnumDeclarationSyntax e => (10, e.Variants.Select(v => (v.Name, v.Span, 22))),
                TraitDeclarationSyntax t => (11, t.Methods.Select(m => (m.Name, m.Span, 6))),
                ExtendDeclarationSyntax x => (3, x.Methods.Select(m => (m.Name, m.Span, 6))),
                ClassDeclarationSyntax c => (5, c.Fields.Select(f => (f.Name, f.Span, f.IsProperty ? 7 : 8))
                    .Concat(c.Constants.Select(k => (k.Name, k.Span, 14)))
                    .Concat(c.Methods.Select(m => m.Constructor is { } constructor ? (constructor.ClassName, m.Span, 9) : (m.Name, m.Span, 6)))),
                _ => (13, Enumerable.Empty<(Token, TextSpan, int)>()),
            };
            var name = declaration switch
            {
                ExtendDeclarationSyntax => $"extend {declaration.Name.Text}",
                TestDeclarationSyntax test => $"test {declaration.Name.Text}",
                _ => declaration.Name.Text,
            };
            var symbol = DocumentSymbol(unit.Source, name, kind, declaration.Span, declaration.Name.Span);
            var childArray = new JsonArray();
            foreach (var (childName, childSpan, childKind) in children.Where(c => !c.Item1.IsMissing))
                childArray.Add(DocumentSymbol(unit.Source, childName.Kind == TokenKind.ThisKeyword ? "this[]" : childName.Text, childKind, childSpan, childName.Span));
            symbol["children"] = childArray;
            symbols.Add(symbol);
        }
        return symbols;
    }

    /// <summary>
    /// An outline entry. A plugin's declarations (an `args` record's fields, the `UseSecurity` a `policies` block makes,
    /// `[Notify]` properties) can have names whose spans are in the plugin's template, not this file; the editor
    /// refuses a whole outline with a name outside its symbol, so such a name is placed at its symbol's start.
    /// </summary>
    private static JsonObject DocumentSymbol(SourceText source, string name, int kind, TextSpan span, TextSpan selection) => new()
    {
        ["name"] = name,
        ["kind"] = kind,
        ["range"] = Range(source, span),
        ["selectionRange"] = Range(source, selection.Start >= span.Start && selection.End <= span.End ? selection : new TextSpan(span.Start, 0)),
    };

    // Positions and paths

    public static JsonObject Range(SourceText source, TextSpan span) => new()
    {
        ["start"] = Position(source, span.Start),
        ["end"] = Position(source, span.End),
    };

    private static JsonObject Position(SourceText source, int offset)
    {
        var (line, column) = source.GetLineColumn(Math.Min(offset, source.Length));
        return new JsonObject { ["line"] = line - 1, ["character"] = column - 1 };
    }

    private static JsonObject Location(SourceText source, TextSpan span) => new()
    {
        ["uri"] = UriOf(source.FileName),
        ["range"] = Range(source, span),
    };

    /// <summary>
    /// The file a <c>file:</c> URI names. VS Code escapes a Windows drive's colon (<c>file:///d%3A/src/app.piper</c>), which
    /// .NET's Uri then doesn't see as a drive, leaving <c>/d:/src/app.piper</c>; made absolute, that would become
    /// <c>D:\d:\src\app.piper</c>, so the slash before the drive is dropped.
    /// </summary>
    public static string PathOf(string uri)
    {
        var path = new Uri(uri).LocalPath;
        if (path.Length >= 3 && path[0] is '/' or '\\' && char.IsAsciiLetter(path[1]) && path[2] == ':')
            path = path[1..];
        return Workspace.Normalize(path);
    }

    public static string UriOf(string path) => new Uri(path).AbsoluteUri;
}
