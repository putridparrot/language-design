using Piper.Binding;
using Piper.Plugins;
using Piper.Syntax;
using Piper.Text;

namespace Piper.Plugins.Data;

/// <summary>
/// A <c>projection</c>: a persisted actor's events applied to tables of a database, the view, by Piper.Data's
/// <c>PiperProjection</c>.
/// <code>
/// projection StockLevels from Product into StockViews(Levels) version 1 {
///     on Received(quantity) { … }      // the event's fields by position; `key` (the actor's identity) and `db` (the view)
///     ignore Released;
/// }
/// </code>
/// </summary>
internal static class ProjectionSyntax
{
    /// <summary>A handler: the event it's for, the names its fields are given (null for <c>on Name { … }</c>), and its code.</summary>
    internal sealed record Handler(Token Event, List<Token>? Fields, BlockExpressionSyntax Body);

    /// <summary>What a projection noted as it was read, for the analysis.</summary>
    internal sealed record ProjectionData(Token Name, Token Actor, Token Database, List<Token> Tables, List<Handler> Handlers, List<Token> Ignored);

    public static readonly IReadOnlyDictionary<string, string> Words = new Dictionary<string, string>
    {
        ["from"] = "The persisted actor whose events it reads: `from Product` reads every product's.",
        ["into"] = "The database it keeps, and its tables there: `into StockViews(Levels)`. Its handlers use only these, which a rebuild empties.",
        ["version"] = "Which version of it this is (1 without it). A later one empties its tables and reads every event again.",
        ["on"] = "What it does with an event: `on Received(quantity) { … }`, the event's fields named by position, with `key` (the actor's identity) and `db` (the database).",
        ["ignore"] = "The actor's events it does nothing with: `ignore Released, Counted;`. Every event is handled or ignored.",
    };

    /// <summary>
    /// projection = "projection" IDENT "from" IDENT "into" IDENT "(" IDENT { "," IDENT } ")" [ "version" INT ]
    ///              "{" { "on" IDENT [ "(" IDENT { "," IDENT } ")" ] block | "ignore" IDENT { "," IDENT } ";" } "}" ;
    /// </summary>
    public static IEnumerable<DeclarationSyntax> Parse(PluginParser p)
    {
        var name = p.Expect(TokenKind.Identifier);
        Word(p, "from", $"Expected the persisted actor whose events {name.Text} reads: projection {name.Text} from Product into Views(Table)");
        var actor = p.Expect(TokenKind.Identifier);
        Word(p, "into", $"Expected the database {name.Text} keeps, and its tables: into Views(Levels)");
        var database = p.Expect(TokenKind.Identifier);
        var tables = new List<Token>();
        p.Expect(TokenKind.OpenParen);
        tables.Add(p.Expect(TokenKind.Identifier));
        while (p.Current.Kind == TokenKind.Comma)
        {
            p.NextToken();
            tables.Add(p.Expect(TokenKind.Identifier));
        }
        p.Expect(TokenKind.CloseParen);
        var version = 1;
        if (p.AtWord("version"))
        {
            p.ReadWord();
            if (p.Current is { Kind: TokenKind.IntegerLiteral, Value: int number } && number >= 1)
            {
                version = number;
                p.NextToken();
            }
            else
                p.Report(p.Current.Span, "A projection's version is a whole number from 1: `version 2`.");
        }

        p.Expect(TokenKind.OpenBrace);
        var handlers = new List<Handler>();
        var ignored = new List<Token>();
        var said = new HashSet<string>();
        void Said(Token @event)
        {
            if (!@event.IsMissing && !said.Add(@event.Text))
                p.Report(@event.Span, $"{name.Text} already says what it does with {@event.Text}.");
        }
        while (p.Current.Kind is not (TokenKind.CloseBrace or TokenKind.EndOfFile))
        {
            if (p.AtWord("ignore"))
            {
                p.ReadWord();
                ignored.Add(p.Expect(TokenKind.Identifier));
                Said(ignored[^1]);
                while (p.Current.Kind == TokenKind.Comma)
                {
                    p.NextToken();
                    ignored.Add(p.Expect(TokenKind.Identifier));
                    Said(ignored[^1]);
                }
                p.Expect(TokenKind.Semicolon);
                continue;
            }
            if (!p.AtWord("on"))
            {
                p.Report(p.Current.Span, "Expected `on Event(fields) { … }` or `ignore Event;`.");
                while (p.Current.Kind is not (TokenKind.CloseBrace or TokenKind.EndOfFile) && !p.AtWord("on") && !p.AtWord("ignore"))
                    p.NextToken();
                continue;
            }
            p.ReadWord();
            var @event = p.Expect(TokenKind.Identifier);
            Said(@event);
            List<Token>? fields = null;
            if (p.Current.Kind == TokenKind.OpenParen)
            {
                p.NextToken();
                fields = [];
                if (p.Current.Kind != TokenKind.CloseParen)
                {
                    fields.Add(p.Expect(TokenKind.Identifier));
                    while (p.Current.Kind == TokenKind.Comma)
                    {
                        p.NextToken();
                        fields.Add(p.Expect(TokenKind.Identifier));
                    }
                }
                p.Expect(TokenKind.CloseParen);
                foreach (var field in fields.Where(f => f.Text is "db" or "key"))
                    p.Report(field.Span, $"`{field.Text}` is the handler's own ({(field.Text == "db" ? "the database" : "the actor's identity")}): give this field another name.");
            }
            handlers.Add(new Handler(@event, fields, p.ParseAsyncBlock()));
        }
        p.Expect(TokenKind.CloseBrace);
        p.Data = new ProjectionData(name, actor, database, tables, handlers, ignored);
        if (name.IsMissing || actor.IsMissing || database.IsMissing || tables.Any(t => t.IsMissing))
            return [];

        var holes = new Holes();
        var type = $"{actor.Text}Event";
        var tasks = "System.Threading.Tasks";
        var arms = handlers.Select(h =>
        {
            var pattern = h.Fields is null ? $"_: {type}.{h.Event.Text}" : $"{type}.{h.Event.Text}({string.Join(", ", h.Fields.Select(f => f.Text))})";
            // The body's statements, then its last expression as one more (the handler gives nothing back).
            var statements = new List<StatementSyntax>(h.Body.Statements);
            if (h.Body.Trailing is { } trailing)
                statements.Add(new ExpressionStatementSyntax(trailing.Span, trailing));
            return $"if __event is {pattern} {{ {holes[statements]}; }}";
        });
        var clears = string.Join("\n", tables.Select(t => $"        await Piper.Data.PiperProjections.ClearAsync(db.{t.Text});"));
        var view = holes[database];
        // Async only if a handler awaits: otherwise it's done when it returns.
        var awaits = handlers.Any(h => SyntaxWalker.DescendantsAndSelf(h.Body).OfType<AwaitExpressionSyntax>().Any());
        var apply = awaits
            ? $"static async fn Apply(db: {view}, __key: string, __event: {type}) {{"
            : $"static fn Apply(db: {view}, __key: string, __event: {type}) => {tasks}.Task {{";
        var done = awaits ? "" : $"{tasks}.Task.CompletedTask";
        return p.Template.Declarations($$"""
            /// The projection {{name.Text}}: {{actor.Text}}'s events, applied to {{database.Text}}'s {{string.Join(", ", tables.Select(t => t.Text))}}.
            class {{holes[name]}} {
                /// The runner: Piper.Data's PiperProjection, looking for new events `every` so often (a second without it).
                static fn Projection(every: System.TimeSpan? = None) => Piper.Data.PiperProjection<{{type}}, {{view}}> =
                    Piper.Data.PiperProjection<{{type}}, {{view}}>("{{name.Text}}", {{version}}, "{{actor.Text}}", {{type}}.Format(),
                        (db: {{view}}, key: string, e: {{type}}) => Apply(db, key, e),
                        (db: {{view}}) => Clear(db), Piper.Data.ProjectionOptions(every));

                /// Applies every event saved so far that isn't applied yet, each database made by `open`; how many.
                static fn CatchUp(store: Piper.Runtime.IEventStore, open: () => {{view}}) => {{tasks}}.Task<int> =
                    Projection().CatchUpAsync(store, open);

                /// Whether the view has caught up with the events since it was made, or last rebuilt.
                static fn IsCaughtUp(db: {{view}}) => {{tasks}}.Task<bool> = Projection().IsCaughtUpAsync(db);

                /// Runs the projection until `stop`, catching up every second (or `every`) while this runner holds its lease.
                static fn Run(store: Piper.Runtime.IEventStore, open: () => {{view}}, stop: System.Threading.CancellationToken, every: System.TimeSpan? = None) => {{tasks}}.Task =
                    Projection(every).RunAsync(store, open, stop);

                /// Empties the view's tables, for a rebuild.
                static async fn Clear(db: {{view}}) {
            {{clears}}
                }

                /// One event, applied to the view: run again on every event when it's rebuilt.
                [Piper.Runtime.PiperProjected]
                {{apply}}
                    let key = {{type}}.KeyOf(__key);
                    {{string.Join("\n        ", arms)}}
                    {{done}}
                }
            }
            """, holes.All);
    }

    private static void Word(PluginParser p, string word, string message)
    {
        if (p.AtWord(word))
            p.ReadWord();
        else
            p.Report(p.Current.Span, message);
    }

    /// <summary>
    /// Once types are known: the actor is persisted, the database has `projections;` and the tables named, every event
    /// is handled or ignored (and none named that the actor hasn't), and the handlers use only the projection's tables.
    /// </summary>
    public static void Analyze(PluginAnalysis analysis)
    {
        var databases = analysis.Expansions.Select(e => e.Data).OfType<DataPlugin.DatabaseData>()
            .GroupBy(d => d.Name.Text).ToDictionary(g => g.Key, g => g.First());
        foreach (var expansion in analysis.Expansions)
        {
            if (expansion.Data is not ProjectionData projection)
                continue;
            var file = expansion.File;
            var name = projection.Name.Text;
            var actor = projection.Actor.Text;

            if (analysis.Program.Types.OfType<EnumSymbol>().FirstOrDefault(t => t.Name == actor + "Event") is not { } events)
            {
                analysis.ReportError(file, projection.Actor.Span,
                    $"{name} reads {actor}'s events, but {actor} isn't a persisted actor: `actor {actor}(…) persisted by id {{ event … }}` keeps them.");
            }
            else
            {
                var said = projection.Handlers.Select(h => h.Event).Concat(projection.Ignored).ToList();
                foreach (var @event in said.Where(e => !e.IsMissing && events.FindVariant(e.Text) is null))
                {
                    analysis.ReportError(file, @event.Span,
                        $"{actor} has no event {@event.Text}: its events are {string.Join(", ", events.Variants.Select(v => v.Name))}.");
                }
                var missing = events.Variants.Select(v => v.Name).Where(v => said.All(e => e.Text != v)).ToList();
                if (missing.Count > 0)
                {
                    var first = missing[0];
                    analysis.ReportError(file, projection.Name.Span,
                        $"{name} doesn't say what it does with {actor}'s {Listed(missing)}: handle each (`on {first}(…) {{ … }}`), or name it in `ignore {first};`, " +
                        "so an event added to the actor is a decision for each of its projections.");
                }
            }

            if (!databases.TryGetValue(projection.Database.Text, out var database))
                continue;      // not a `database` of this program (it's reported if it isn't a type at all)
            if (!database.Projections)
            {
                analysis.ReportError(file, projection.Database.Span,
                    $"{name} keeps how far it has read in {database.Name.Text}, which needs Piper's tables for it: add `projections;` to `database {database.Name.Text}`.");
            }
            var tables = database.Tables.Select(t => t.Table.Text).ToHashSet();
            foreach (var table in projection.Tables.Where(t => !tables.Contains(t.Text)))
                analysis.ReportError(file, table.Span, $"{database.Name.Text} has no table {table.Text}.");

            // Events of different actors are applied in no promised order, and a rebuild empties the tables: a row can be
            // there before the one it refers to, or go while it's referred to.
            foreach (var table in projection.Tables)
            {
                var other = database.Tables.SelectMany(t => t.ForeignKeys.Select(f => (From: t.Table.Text, To: f.References.Text)))
                    .FirstOrDefault(f => f.From == table.Text || f.To == table.Text);
                if (other.From is not null)
                {
                    analysis.ReportError(file, table.Span,
                        $"{name} writes {table.Text}, which can't be in a foreign key ('{other.From}' refers to '{other.To}'): events of different actors are applied in no " +
                        "promised order, and a rebuild empties its tables, so a row can be there without the one it refers to.");
                }
                // Nor can its rows be unique: one actor can take what another gave up, and be applied first.
                if (database.Tables.FirstOrDefault(t => t.Table.Text == table.Text)?.Uniques.FirstOrDefault() is { } unique)
                {
                    analysis.ReportError(file, table.Span,
                        $"{name} writes {table.Text}, which can't have a 'unique' ('{string.Join(", ", unique.Columns)}'): events of different actors are applied in no " +
                        "promised order, so a row can be there before the one that had its value has given it up.");
                }
                // Nor is there anyone else to change its rows, and a rebuild makes them again, counted from the start.
                if (database.Tables.FirstOrDefault(t => t.Table.Text == table.Text)?.Version is { } version)
                {
                    analysis.ReportError(file, table.Span,
                        $"{name} writes {table.Text}, which can't have a 'version' ('{version.Name}'): only the projection changes its rows, and a rebuild makes them again.");
                }
            }

            // A handler uses only the projection's own tables: a rebuild empties those and makes them again, so any other
            // it changed would keep what it did before, and one it read could differ by the time it's rebuilt.
            var own = projection.Tables.Select(t => t.Text).ToHashSet();
            foreach (var handler in projection.Handlers)
            {
                foreach (var access in SyntaxWalker.DescendantsAndSelf(handler.Body).OfType<MemberAccessExpressionSyntax>())
                {
                    if (access is { Target: NameExpressionSyntax { Identifier.Text: "db" }, Member.Text: var member } &&
                        tables.Contains(member) && !own.Contains(member))
                    {
                        analysis.ReportError(file, access.Span,
                            $"{name} uses only its own tables ({string.Join(", ", projection.Tables.Select(t => t.Text))}): a rebuild empties and makes " +
                            $"those again, but {member} would keep what was done to it, and could hold something else by then. " +
                            $"Add it to `into {database.Name.Text}(…)` if it's {name}'s.");
                    }
                }
            }
        }
    }

    private static string Listed(List<string> events) =>
        events.Count == 1 ? $"event {events[0]}" : $"events {string.Join(", ", events[..^1])} and {events[^1]}";

    /// <summary>Holes for a template: each value given a name, written as <c>$h0</c>, <c>$h1</c>….</summary>
    private sealed class Holes
    {
        private readonly List<(string Name, object Value)> _holes = [];

        public string this[object value]
        {
            get
            {
                _holes.Add(($"h{_holes.Count}", value));
                return "$" + _holes[^1].Name;
            }
        }

        public (string Name, object Value)[] All => [.. _holes];
    }
}
