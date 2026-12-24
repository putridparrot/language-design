using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Piper.Binding;
using Piper.Text;

namespace Piper;

/// <summary>
/// <c>piper doc</c>'s API pages: a program's declarations, with their signatures and <c>///</c> comments, as Markdown.
/// <c>index.md</c> lists the namespaces and holds the global namespace's declarations; every other namespace has a page of
/// its own, <c>Geometry.Shapes.md</c>. A signature that names a documented type links to it.
/// </summary>
/// <remarks>
/// By default only what's <c>public</c> is documented: the API code using the library sees. <see cref="Options.All"/>
/// documents everything else as well (not tests, <c>Main</c> or what plugins generate), marking what's private.
/// </remarks>
public static partial class ApiDocs
{
    public sealed record Options(string Title)
    {
        /// <summary>Document every declaration, not only the public ones.</summary>
        public bool All { get; init; }

        /// <summary>Files whose declarations aren't this program's own (a shared project's), so aren't documented.</summary>
        public ImmutableHashSet<string> SkippedFiles { get; init; } = [];

        /// <summary>Write the API pages (<c>index.md</c> and the namespaces'); without them (<c>--ops</c>), only the operator pages.</summary>
        public bool Api { get; init; } = true;

        /// <summary>What the plugins wrote for the operator pages (<see cref="Plugins.OperatorPage"/>), each a page of its own.</summary>
        public IReadOnlyList<Plugins.OperatorSection> Operators { get; init; } = [];
    }

    /// <param name="Pages">Each page's Markdown, by its path relative to the output folder (<c>index.md</c>, <c>Geometry.md</c>).</param>
    /// <param name="Documented">How many declarations the API pages document (types, functions, constants and extensions).</param>
    public sealed record Result(ImmutableSortedDictionary<string, string> Pages, int Documented);

    /// <summary>Each operator page's file, title, and what it's about, in the order the index lists them.</summary>
    private static readonly (Plugins.OperatorPage Page, string Path, string Title, string About)[] OperatorPages =
    [
        (Plugins.OperatorPage.Configuration, "configuration.md", "Configuration",
            "The settings the program reads, from appsettings.json, environment variables (`Smtp__Host` for `Smtp:Host`) or the command line."),
        (Plugins.OperatorPage.Endpoints, "endpoints.md", "Endpoints", "What the program answers over HTTP."),
        (Plugins.OperatorPage.Messages, "messages.md", "Messages", "The messages the program sends and handles."),
    ];

    public static Result Write(BoundProgram program, Options options) => new Writer(program, options).Write();

    /// <summary>A namespace's page: its declarations, in the order they're written.</summary>
    private sealed class Page(NamespaceSymbol? @namespace)
    {
        public NamespaceSymbol? Namespace { get; } = @namespace;

        public string Path => Namespace is null ? "index.md" : $"{Namespace.FullName}.md";

        public string Name => Namespace?.FullName ?? "";

        public List<TypeSymbol> Types { get; } = [];

        public List<FunctionSymbol> Functions { get; } = [];

        public List<ConstantSymbol> Constants { get; } = [];

        public List<MethodSymbol> Extensions { get; } = [];

        public int Count => Types.Count + Functions.Count + Constants.Count + Extensions.Count;
    }

    private sealed class Writer(BoundProgram program, Options options)
    {
        private readonly Dictionary<string, Page> _pages = [];

        /// <summary>The documented types by name, with the page each is on, for linking.</summary>
        private readonly Dictionary<string, List<(TypeSymbol Type, Page Page)>> _types = [];

        public Result Write()
        {
            var global = PageFor(null);
            foreach (var type in program.Types.Where(t => Shows(t) && !IsPatch(t)))
                Add(type, (page, t) => page.Types.Add(t));
            foreach (var function in program.Functions.Select(f => f.Symbol).Where(f => f is not MethodSymbol && f != program.Main && Shows(f)))
                Add(function, (page, f) => page.Functions.Add(f));
            foreach (var constant in program.Constants.Where(Shows))
                Add(constant, (page, c) => page.Constants.Add(c));
            // What extend blocks add to types that aren't the program's own: builtin, .NET and runtime ones.
            var own = program.Types.ToHashSet();
            foreach (var method in program.Methods.Select(m => m.Symbol).OfType<MethodSymbol>()
                         .Where(m => !own.Contains(m.ContainingType.OriginalDefinition) && !IsHiddenMember(m) && Shows(m)))
                Add(method, (page, m) => page.Extensions.Add(m));
            foreach (var page in _pages.Values)
                foreach (var type in page.Types)
                    (_types.TryGetValue(type.Name, out var list) ? list : _types[type.Name] = []).Add((type, page));

            var pages = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            var operators = OperatorPages.Where(o => options.Operators.Any(s => s.Page == o.Page)).ToList();
            foreach (var (page, path, title, about) in operators)
                pages[path] = Operator(page, title, about);
            if (!options.Api)
                return new Result(pages.ToImmutable(), 0);
            var namespaces = _pages.Values.Where(p => p.Namespace is not null && p.Count > 0).OrderBy(p => p.Name, StringComparer.Ordinal).ToList();
            pages[global.Path] = Index(global, namespaces, operators);
            foreach (var page in namespaces)
                pages[page.Path] = Render(page, $"# {page.Name}\n\n[{options.Title}](index.md) › {page.Name}\n");
            return new Result(pages.ToImmutable(), _pages.Values.Sum(p => p.Count));
        }

        private void Add<T>(T symbol, Action<Page, T> add) where T : Symbol
        {
            var @namespace = NamespaceOf(symbol);
            add(PageFor(@namespace is null or { IsGlobal: true } ? null : @namespace), symbol);
        }

        private Page PageFor(NamespaceSymbol? @namespace)
        {
            var key = @namespace?.FullName ?? "";
            return _pages.TryGetValue(key, out var page) ? page : _pages[key] = new Page(@namespace);
        }

        private NamespaceSymbol? NamespaceOf(Symbol symbol)
        {
            if (symbol.Namespace is { } @namespace)
                return @namespace;
            var index = symbol.DeclaringFile is { } file ? program.Files.IndexOf(file) : -1;
            return index >= 0 && index < program.FileNamespaces.Length ? program.FileNamespaces[index] : null;
        }

        /// <summary>Whether a top-level declaration (or an extension method) is documented.</summary>
        private bool Shows(Symbol symbol)
        {
            if (IsGenerated(symbol) || symbol.DeclaringFile is { } file && options.SkippedFiles.Contains(file.FileName))
                return false;
            return options.All || symbol.IsExported;
        }

        /// <summary>Whether a member of a documented type is: what code outside the type can use, or with --all, everything.</summary>
        private bool ShowsMember(Symbol member, bool isPublic, bool isProtected = false) =>
            !IsGenerated(member) && (options.All || isPublic || isProtected);

        private static bool IsGenerated(Symbol symbol) => symbol switch
        {
            RecordSymbol r => r.Declaration.IsGenerated,
            ClassSymbol c => c.Declaration.IsGenerated,
            EnumSymbol e => e.Declaration?.IsGenerated ?? true,
            TraitSymbol t => t.Declaration.IsGenerated,
            FunctionSymbol f => f.Declaration?.IsGenerated ?? true,
            ConstantSymbol c => c.Declaration.IsGenerated,
            _ => false,
        };

        /// <summary>The record the compiler writes for <c>Patch&lt;Issue&gt;</c>, which isn't declared.</summary>
        private static bool IsPatch(TypeSymbol type) => type is RecordSymbol { Declaration.PatchOf: not null };

        /// <summary>
        /// A method the type's own members stand for: a constructor, or an accessor (a class's properties and indexers are
        /// listed as themselves). A trait's or extend block's property is its getter, so it's kept.
        /// </summary>
        private static bool IsHiddenMember(MethodSymbol method) =>
            method.IsConstructor || method.IsAccessor && !(method is { IsIndexerAccessor: false } && method.Name.StartsWith("get_", StringComparison.Ordinal));

        // ---- Pages ----

        /// <summary>An operator page: its sections, as the plugins wrote them, in the order they come in the program.</summary>
        private string Operator(Plugins.OperatorPage page, string title, string about)
        {
            var text = new StringBuilder($"# {title}\n\n");
            if (options.Api)
                text.Append($"[{options.Title}](index.md) › {title}\n\n");
            text.Append(about).Append('\n');
            foreach (var section in options.Operators.Where(s => s.Page == page))
                text.Append($"\n## {section.Heading}\n\n{section.Markdown.Trim()}\n");
            return text.ToString();
        }

        private string Index(Page global, List<Page> namespaces, List<(Plugins.OperatorPage Page, string Path, string Title, string About)> operators)
        {
            var text = new StringBuilder($"# {options.Title}\n");
            if (namespaces.Count > 0)
            {
                text.Append("\n## Namespaces\n\n");
                foreach (var page in namespaces)
                    text.Append($"- [{page.Name}]({page.Path}): {Counts(page)}\n");
            }
            if (operators.Count > 0)
            {
                text.Append("\n## Running it\n\n");
                foreach (var (_, path, title, about) in operators)
                    text.Append($"- [{title}]({path}): {about}\n");
            }
            if (global.Count == 0 && namespaces.Count == 0)
            {
                text.Append(options.All
                    ? "\nThe program declares nothing to document.\n"
                    : "\nThe program declares nothing public. Mark its API `public`, or document everything with `piper doc --all`.\n");
                return text.ToString();
            }
            return Render(global, text.ToString());
        }

        private static string Counts(Page page)
        {
            var parts = new List<string>();
            void Count(int n, string one, string many)
            {
                if (n > 0)
                    parts.Add($"{n} {(n == 1 ? one : many)}");
            }
            Count(page.Types.Count, "type", "types");
            Count(page.Functions.Count, "function", "functions");
            Count(page.Constants.Count, "constant", "constants");
            Count(page.Extensions.Count, "extension", "extensions");
            return string.Join(", ", parts);
        }

        private string Render(Page page, string heading)
        {
            var text = new StringBuilder(heading);
            if (page.Types.Count > 0)
            {
                text.Append("\n## Types\n");
                foreach (var type in page.Types)
                    Type(text, page, type);
            }
            if (page.Functions.Count > 0)
            {
                text.Append("\n## Functions\n");
                foreach (var function in page.Functions)
                {
                    text.Append($"\n### {function.Name}\n");
                    Entry(text, page, SymbolDisplay.Describe(function), function);
                }
            }
            if (page.Constants.Count > 0)
            {
                text.Append("\n## Constants\n");
                foreach (var constant in page.Constants)
                {
                    text.Append($"\n### {constant.Name}\n");
                    Entry(text, page, (constant.IsExported ? "public " : "") + SymbolDisplay.Describe(constant), constant);
                }
            }
            if (page.Extensions.Count > 0)
            {
                text.Append("\n## Extensions\n\nWhat the program adds to types it doesn't declare.\n");
                foreach (var extended in page.Extensions.GroupBy(m => m.ContainingType.ToString()))
                {
                    text.Append($"\n### {extended.Key}\n");
                    foreach (var method in extended)
                    {
                        text.Append($"\n#### {method.DisplayName}\n");
                        Entry(text, page, SymbolDisplay.DescribeMember(method), method);
                    }
                }
            }
            return text.ToString();
        }

        private void Type(StringBuilder text, Page page, TypeSymbol type)
        {
            text.Append($"\n### {type.Name}\n");
            switch (type)
            {
                case RecordSymbol record:
                    Entry(text, page, SymbolDisplay.Describe(record), record);
                    if (!record.IsNewtype && record.Fields.Any(f => f.Documentation is not null))
                        List(text, page, "Fields", record.Fields.Select(f => (FieldText(f), f.Documentation)));
                    break;
                case EnumSymbol @enum:
                    Entry(text, page, $"{(@enum.IsExported ? "public " : "")}enum {@enum.Name}{SymbolDisplay.TypeParameters(@enum.TypeParameters)}", @enum);
                    List(text, page, "Variants", @enum.Variants.Select(v =>
                        (v.Fields.IsEmpty ? v.Name : $"{v.Name}({string.Join(", ", v.Fields.Select(FieldText))})", Joined(v.Documentation, v.Fields))));
                    break;
                case TraitSymbol trait:
                    var parents = trait.Parents.IsEmpty ? "" : $": {string.Join(", ", trait.Parents)}";
                    Entry(text, page, $"{(trait.IsExported ? "public " : "")}trait {trait.Name}{SymbolDisplay.TypeParameters(trait.TypeParameters)}{parents}", trait);
                    Members(text, page, trait.Methods.Where(m => !IsHiddenMember(m) && ShowsMember(m, !m.IsPrivate)), m => m.IsAbstract ? "" : "*Has a default.*");
                    return;
                case ClassSymbol @class:
                    Entry(text, page, ClassSignature(@class), @class);
                    ClassMembers(text, page, @class);
                    break;
                default:
                    Entry(text, page, SymbolDisplay.Describe(type), type);
                    return;
            }

            var definition = (NamedTypeDefinition)type;
            var traits = definition.Traits;
            if (!traits.IsEmpty)
                text.Append($"\nImplements {string.Join(", ", traits.Select(t => Linked(t.ToString(), page, code: true)))}.\n");
            var constants = definition.Constants.Where(c => ShowsMember(c, c.IsPublic, c.IsProtected)).ToList();
            if (constants.Count > 0)
                List(text, page, "Constants", constants.Select(c => (SymbolDisplay.Describe(c), c.Documentation)));
            // A class's own members are listed with it; these are what extend blocks add (and, for a class, its methods).
            Members(text, page, definition.Methods.Where(m => !IsHiddenMember(m) && !(type is ClassSymbol && m.IsAccessor) && ShowsMember(m, !m.IsPrivate && !m.IsProtected, m.IsProtected)));
        }

        private void ClassMembers(StringBuilder text, Page page, ClassSymbol @class)
        {
            var constructors = @class.Constructors.Select(c => c.Method).Where(m => ShowsMember(m, !m.IsPrivate && !m.IsProtected, m.IsProtected)).ToList();
            if (constructors.Count > 0)
                List(text, page, "Constructors", constructors.Select(m => (SymbolDisplay.Describe(m), m.Documentation)));
            var properties = @class.StaticFields.Concat(@class.Fields).Where(f => ShowsMember(f, f.IsPublic, f.IsProtected)).ToList();
            if (properties.Count > 0)
                List(text, page, "Fields and properties", properties.Select(f => (SymbolDisplay.Describe(f), f.Documentation)));
            var indexers = @class.Indexers.Where(i => ShowsMember(i, i.IsPublic, i.IsProtected)).ToList();
            if (indexers.Count > 0)
                List(text, page, "Indexers", indexers.Select(i => (SymbolDisplay.Describe(i), i.Getter.Documentation)));
            if (!@class.Events.IsEmpty)
                List(text, page, "Events", @class.Events.Select(e => ($"event {e.Name}: {e.Type}", e.Documentation)));
        }

        private static string ClassSignature(ClassSymbol @class)
        {
            var modifiers = (@class.IsExported ? "public " : "") + (@class.IsAbstract ? "abstract " : "") + (@class.IsSealed ? "sealed " : "");
            var parameters = @class.Parameters.IsEmpty ? "" : $"({string.Join(", ", @class.Parameters.Select(p => $"{p.Name}: {p.Type}"))})";
            var bases = (@class.Base is { } b ? [b] : Enumerable.Empty<TypeSymbol>()).Concat(@class.Interfaces).ToList();
            var requires = string.Concat(@class.Invariants.Select(c => $"\n    requires {c.Text}"));
            return $"{modifiers}class {@class.Name}{SymbolDisplay.TypeParameters(@class.TypeParameters)}{parameters}" +
                   $"{(bases.Count == 0 ? "" : $": {string.Join(", ", bases)}")}{requires}";
        }

        /// <summary>Methods under a type, each with a heading of its own (overloads share one).</summary>
        private void Members(StringBuilder text, Page page, IEnumerable<MethodSymbol> methods, Func<MethodSymbol, string>? note = null)
        {
            var list = methods.ToList();
            if (list.Count == 0)
                return;
            text.Append("\n#### Members\n");
            foreach (var overloads in list.GroupBy(m => m.DisplayName))
            {
                text.Append($"\n##### {overloads.Key}\n");
                foreach (var method in overloads)
                    Entry(text, page, SymbolDisplay.DescribeMember(method), method, note?.Invoke(method));
            }
        }

        /// <summary>A signature, then what's private about it (with --all), then its doc comment.</summary>
        private void Entry(StringBuilder text, Page page, string signature, Symbol symbol, string? note = null)
        {
            text.Append($"\n<pre>{Linked(signature, page, code: false, self: symbol as TypeSymbol)}</pre>\n");
            if (note is { Length: > 0 })
                text.Append($"\n{note.Trim()}\n");
            if (options.All && symbol.IsPrivate && symbol.DeclaringFile is { } file)
                text.Append($"\n*Private to `{System.IO.Path.GetFileName(file.FileName)}`.*\n");
            if (Documentation(symbol.Documentation) is { } documentation)
                text.Append($"\n{documentation}\n");
        }

        /// <summary>A bulleted list under a bold title: each item's signature, and its doc comment after a dash.</summary>
        private void List(StringBuilder text, Page page, string title, IEnumerable<(string Text, string? Documentation)> items)
        {
            text.Append($"\n**{title}**\n\n");
            foreach (var (item, documentation) in items)
            {
                var about = Documentation(documentation) is { } d ? $": {d.ReplaceLineEndings(" ")}" : "";
                text.Append($"- <code>{Linked(item, page, code: false)}</code>{about}\n");
            }
        }

        private static string FieldText(FieldSymbol field) => $"{field.Name}: {field.Type}{(field.Default is { } d ? $" = {d.Text}" : "")}";

        /// <summary>A variant's doc comment, followed by its fields' (<c>radius</c>: how far it reaches).</summary>
        private static string? Joined(string? documentation, ImmutableArray<FieldSymbol> fields)
        {
            var parts = fields.Where(f => f.Documentation is not null).Select(f => $"`{f.Name}`, {f.Documentation!.Trim()}").ToList();
            if (parts.Count == 0)
                return documentation;
            return $"{documentation?.Trim()}{(documentation is null ? "" : " ")}({string.Join("; ", parts)})";
        }

        /// <summary>A doc comment as Markdown: a code fence that names no language is Piper.</summary>
        private static string? Documentation(string? documentation)
        {
            if (string.IsNullOrWhiteSpace(documentation))
                return null;
            var lines = documentation.Trim().ReplaceLineEndings("\n").Split('\n');
            var inFence = false;
            for (int i = 0; i < lines.Length; i++)
            {
                var trimmed = lines[i].TrimStart();
                if (!trimmed.StartsWith("```", StringComparison.Ordinal))
                    continue;
                if (!inFence && trimmed == "```")
                    lines[i] = lines[i][..(lines[i].Length - trimmed.Length)] + "```piper";
                inFence = !inFence;
            }
            return string.Join("\n", lines);
        }

        /// <summary>
        /// HTML-escaped text with each name of a documented type linked to it (on this page if it's declared here, or the one
        /// it's on). In a <c>&lt;pre&gt;</c> or <c>&lt;code&gt;</c>, unless <paramref name="code"/> puts it in one itself.
        /// </summary>
        private string Linked(string text, Page page, bool code, TypeSymbol? self = null)
        {
            var linked = NameOrString().Replace(text, match =>
            {
                var escaped = WebUtility.HtmlEncode(match.Value);
                if (match.Value.StartsWith('"') || match.Value == self?.Name || !_types.TryGetValue(match.Value, out var candidates))
                    return escaped;
                var (_, target) = candidates.FirstOrDefault(c => c.Page == page);
                target ??= candidates.Count == 1 ? candidates[0].Page : null;
                if (target is null)
                    return escaped;
                var anchor = match.Value.ToLowerInvariant();
                return $"<a href=\"{(target == page ? "" : target.Path)}#{anchor}\">{escaped}</a>";
            });
            return code ? $"<code>{linked}</code>" : linked;
        }
    }

    /// <summary>Every piece of a signature, so each is escaped: a string literal, a name, or what's between them.</summary>
    [GeneratedRegex("""
        "(?:\\.|[^"\\])*"|[A-Za-z_][A-Za-z0-9_]*|[^"A-Za-z_]+|"
        """)]
    private static partial Regex NameOrString();
}
