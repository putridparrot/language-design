using Piper.Binding;
using Piper.Plugins;
using Piper.Syntax;

namespace Piper.Plugins.Data;

/// <summary>
/// EF Core databases: <c>database Shop { table Orders: Order key id index customerId; }</c> becomes a class deriving from
/// <c>DbContext</c>, in ordinary Piper: a <c>DbSet&lt;Order&gt; Orders</c> property per table, with its keys and indexes
/// in <c>OnModelCreating</c>, and Options stored as nullable columns (through Piper.Data, which comes with the plugin).
/// Queries are LINQ over the sets, whose lambdas are expression trees, so EF Core translates them to SQL.
/// </summary>
public sealed class DataPlugin : IPiperPlugin
{
    private const string EF = "Microsoft.EntityFrameworkCore";

    public string Name => "data";

    /// <summary>EF Core's relational core; a program adds its database's provider, such as <c>Microsoft.EntityFrameworkCore.Sqlite</c>.</summary>
    public IReadOnlyDictionary<string, string> Packages { get; } = new Dictionary<string, string> { [EF + ".Relational"] = "10.0.14" };

    /// <summary>Piper.Data, storing Options as nullable columns.</summary>
    public IReadOnlyList<string> References => ["Piper.Data.dll"];

    /// <summary>
    /// Persisted actors' event stores, and clusters' memberships (leases in a shared table), in a database chosen by
    /// configuration: sqlite, sqlserver, postgres.
    /// </summary>
    public IReadOnlyList<string> Providers => ["Piper.Data.DatabaseEventStore.RegisterProviders", "Piper.Data.DatabaseClusterMembership.RegisterProviders", "Piper.Data.DatabaseLocks.RegisterProviders"];

    public IReadOnlyList<PluginKeyword> Keywords { get; } =
    [
        new DeclarationKeyword("database", Database)
        {
            Description = "Declares an EF Core database, as `class Name(options: DbContextOptions<Name>): DbContext(options)`, with a `DbSet` property per table. " +
                          "Make one with the options for your database's provider: `Name(DbContextOptionsBuilder<Name>().UseSqlite(\"Data Source=app.db\").Options)`.",
            Snippet = "database ${1:AppDb} {\n\ttable ${2:Items}: ${3:Item} key ${4:id};\n\t$0\n}",
            Words = new Dictionary<string, string>
            {
                ["table"] = "A table, and the type of its rows: a `DbSet` property of the database. A record or a class with public fields or properties.",
                ["foreign"] = "A foreign key: `foreign key projectId references Projects` says the field (or fields, in parentheses) holds a row of that table's key, so the database refuses one that isn't there.",
                ["references"] = "The table a foreign key's fields refer to, by its key.",
                ["on"] = "What removing the row referred to does. Without `on delete`, it's refused while others refer to it.",
                ["delete"] = "What removing the row referred to does. Without `on delete`, it's refused while others refer to it.",
                ["cascade"] = "Removing the row referred to removes these too.",
                ["set"] = "`on delete set null`: removing the row referred to leaves these, their column None. It must be optional.",
                ["key"] = "The field (or fields, in parentheses) identifying each row: `HasKey`. Without it, EF Core looks for one named `id` or `<type>Id`.",
                ["index"] = "An index on the field (or fields, in parentheses), for faster lookups: `HasIndex`.",
                ["unique"] = "No two rows have the same value in the field (or fields, in parentheses): the database refuses the second. It's an index too. Any number can have None.",
                ["version"] = "The field, an int or a long, counting a row's changes: Piper raises it as each is saved, and a change or removal is refused if someone else has changed the row since it was read.",
                ["outbox"] = "A table of messages saved with the changes they tell of (`PiperOutbox`), and an `Outbox` property: " +
                             "`bus.In(db.Outbox).Publish(…)` before `SaveChangesAsync()`, and a relay sends them once saved.",
                ["projections"] = "Tables where each projection into this database notes its version and how far it has read (`PiperProjections`, `PiperProjectionStreams`), saved with its changes to the view.",
                ["idempotency"] = "A table of idempotent requests' keys and responses (`PiperIdempotency`), shared by every pod: register it for a server's `idempotent` endpoints with `singleton IIdempotencyStore = DatabaseIdempotency.Store(() => Db(options));`.",
            },
        },
        new DeclarationKeyword("projection", ProjectionSyntax.Parse)
        {
            Description = "Applies a persisted actor's events to tables of a database (a view answering questions across every actor), each " +
                          "once, in order for each actor, rebuilt for a new version: `StockLevels.CatchUp(store, open)`, `StockLevels.Run(store, open, stop)`.",
            Snippet = "projection ${1:Levels} from ${2:Product} into ${3:Views}(${4:Table}) {\n\ton ${5:Event}(${6:field}) {\n\t\t$0\n\t}\n}",
            Words = ProjectionSyntax.Words,
        },
    ];

    /// <summary>
    /// A table, for the analysis: the columns its `key`, `index` and `unique` name (to check against its type), its key,
    /// indexes and uniques (for the database's shape), its foreign keys and its version. <see cref="Key"/> is null when it has no `key`, and EF Core finds one.
    /// </summary>
    internal sealed record TableColumns(Token Table, TypeSyntax Entity, List<LiteralExpressionSyntax> Columns, List<string>? Key, List<List<string>> Indexes, List<Unique> Uniques, List<ForeignKey> ForeignKeys, RowVersion? Version);

    /// <summary>A database, for the analysis: its tables, and whether it has Piper's own.</summary>
    internal sealed record DatabaseData(Token Name, List<TableColumns> Tables, bool Outbox, bool Idempotency, bool Projections = false);

    /// <summary>
    /// database = "database" IDENT "{" { table | "outbox" ";" | "idempotency" ";" | "projections" ";" } "}" ;
    /// table    = "table" IDENT ":" type { ( "key" | "index" | "unique" ) columns | "version" IDENT | foreignKey } ";" ;   (foreignKey: see ForeignKey)
    /// columns  = IDENT | "(" IDENT { "," IDENT } ")" ;
    /// </summary>
    private static IEnumerable<DeclarationSyntax> Database(PluginParser p)
    {
        var name = p.Expect(TokenKind.Identifier);
        p.Expect(TokenKind.OpenBrace);

        var properties = new List<string>();
        var holes = new List<(string, object)> { ("name", name) };
        var model = new List<StatementSyntax>();
        var tables = new List<TableColumns>();
        var seen = new HashSet<string>();
        var outbox = false;
        var idempotency = false;
        var projections = false;
        while (p.Current.Kind is not (TokenKind.CloseBrace or TokenKind.EndOfFile))
        {
            // `projections;`: where each projection into this database notes how far it has read (Piper.Data's PiperProjections).
            if (p.AtWord("projections"))
            {
                var word = p.ReadWord();
                p.Expect(TokenKind.Semicolon);
                if (projections)
                    p.Report(word.Span, "There are already projections' tables.");
                projections = true;
                continue;
            }
            // `outbox;`: a table of messages saved with the changes they tell of (Piper.Data's DatabaseOutbox).
            if (p.AtWord("outbox"))
            {
                var word = p.ReadWord();
                p.Expect(TokenKind.Semicolon);
                if (outbox)
                    p.Report(word.Span, "There's already an outbox.");
                outbox = true;
                continue;
            }
            // `idempotency;`: a table of idempotent requests' keys and responses (Piper.Data's DatabaseIdempotency).
            if (p.AtWord("idempotency"))
            {
                var word = p.ReadWord();
                p.Expect(TokenKind.Semicolon);
                if (idempotency)
                    p.Report(word.Span, "There's already an idempotency table.");
                idempotency = true;
                continue;
            }
            if (!p.AtWord("table"))
            {
                p.Report(p.Current.Span, "Expected 'table', such as table Orders: Order key id; or outbox; or idempotency; or projections;");
                while (p.Current.Kind is not (TokenKind.Semicolon or TokenKind.CloseBrace or TokenKind.EndOfFile))
                    p.NextToken();
                if (p.Current.Kind == TokenKind.Semicolon)
                    p.NextToken();
                continue;
            }
            p.ReadWord();
            var table = p.Expect(TokenKind.Identifier);
            p.Expect(TokenKind.Colon);
            var entity = p.ParseType();
            // A second table of a name is reported, and left out, as its property would clash with the first's.
            bool duplicate = !table.IsMissing && !seen.Add(table.Text);
            if (duplicate)
                p.Report(table.Span, $"There's already a table '{table.Text}'.");

            var columns = new List<LiteralExpressionSyntax>();
            List<string>? key = null;
            var indexes = new List<List<string>>();
            var uniques = new List<Unique>();
            var foreignKeys = new List<ForeignKey>();
            RowVersion? version = null;
            while (p.AtWord("key") || p.AtWord("index") || p.AtWord("unique") || p.AtWord("version") || p.AtWord("foreign"))
            {
                if (p.AtWord("foreign"))
                {
                    var foreign = ForeignKey.Parse(p, Columns);
                    columns.AddRange(foreign.Columns);
                    foreignKeys.Add(foreign);
                    continue;
                }
                var word = p.ReadWord();
                if (word.Text == "version")
                {
                    var column = Column(p.Expect(TokenKind.Identifier));
                    if (version is not null)
                    {
                        p.Report(word.Span, $"Table '{table.Text}' has a version already, '{version.Name}'.");
                        continue;
                    }
                    version = new RowVersion(word, column);
                    columns.Add(column);
                    model.Add(p.Template.Statement("Piper.Data.PiperModel.Version<$entity>(model, $column);", ("entity", entity), ("column", column)));
                    continue;
                }
                var named = Columns(p);
                columns.AddRange(named);
                if (word.Text == "unique")
                {
                    uniques.Add(new Unique(word, [.. named.Select(n => (string)n.Value!)]));
                    // Given the database, as SQL Server's index needs a filter to leave out rows with None.
                    model.Add(p.Template.Statement("Piper.Data.PiperModel.Unique<$entity>(model, this, $columns);",
                        ("entity", entity), ("columns", named.Cast<ExpressionSyntax>().ToList())));
                    continue;
                }
                if (word.Text == "key")
                    key = [.. named.Select(n => (string)n.Value!)];
                else
                    indexes.Add([.. named.Select(n => (string)n.Value!)]);
                model.Add(p.Template.Statement($"model.Entity<$entity>().{(word.Text == "key" ? "HasKey" : "HasIndex")}($columns);",
                    ("entity", entity), ("columns", named.Cast<ExpressionSyntax>().ToList())));
            }
            p.Expect(TokenKind.Semicolon);
            if (duplicate)
                continue;
            tables.Add(new TableColumns(table, entity, columns, key, indexes, uniques, foreignKeys, version));

            // `prop Orders => DbSet<Order> = Set<Order>();`
            int i = properties.Count;
            properties.Add($"prop $table{i} => {EF}.DbSet<$entity{i}> = Set<$entity{i}>();");
            holes.Add(($"table{i}", table));
            holes.Add(($"entity{i}", entity));
        }
        p.Expect(TokenKind.CloseBrace);
        // Foreign keys once every table's key is set, as one may refer to a table declared after it.
        foreach (var table in tables)
        {
            foreach (var foreign in table.ForeignKeys)
            {
                // A table that isn't there is reported once types are known, and nothing runs.
                if (tables.FirstOrDefault(t => t.Table.Text == foreign.References.Text) is not { } target)
                    continue;
                var only = table.ForeignKeys.Count(f => f.References.Text == foreign.References.Text) == 1;
                model.Add(p.Template.Statement($"Piper.Data.PiperModel.ForeignKey<$entity, $target>(model, \"{foreign.OnDelete}\", {(only ? "true" : "false")}, $columns);",
                    ("entity", table.Entity), ("target", target.Entity), ("columns", foreign.Columns.Cast<ExpressionSyntax>().ToList())));
            }
        }
        p.Data = new DatabaseData(name, tables, outbox, idempotency, projections);
        if (outbox)
        {
            // `prop Outbox => IOutbox`, which Piper.Messaging's `bus.In(db.Outbox)` adds messages to, and its table.
            properties.Add("prop Outbox => Piper.Runtime.IOutbox = Piper.Data.DatabaseOutbox.For(this);");
            model.Add(p.Template.Statement("Piper.Data.DatabaseOutbox.Configure(model);"));
        }
        if (idempotency)
            model.Add(p.Template.Statement("Piper.Data.DatabaseIdempotency.Configure(model);"));
        if (projections)
            model.Add(p.Template.Statement("Piper.Data.PiperProjections.Configure(model);"));
        holes.Add(("model", model));
        holes.Add(("migrations", Migrations(p, name)));
        var error = $"{name.Text}Refusal";
        var (refusals, arms) = Refusals.Of(p, error, tables);

        return p.Template.Declarations($$"""
            class $name(options: {{EF}}.DbContextOptions<$name>): {{EF}}.DbContext(options) {
                {{string.Join("\n    ", properties)}}

                override fn OnModelCreating(model: {{EF}}.ModelBuilder) {
                    $model;
                    Piper.Data.PiperModel.Configure(model);
                }

                override fn ConfigureConventions(configuration: {{EF}}.ModelConfigurationBuilder) {
                    Piper.Data.PiperModel.Conventions(configuration, this);
                }

                override fn OnConfiguring(builder: {{EF}}.DbContextOptionsBuilder) {
                    Piper.Data.PiperModel.Configuring(builder);
                }

                /// Saves as `SaveChanges` does, giving the number of rows written, or why the database refused.
                fn TrySaveChanges() => Result<int, {{error}}> =
                    Piper.Data.PiperRefusals.TrySave<{{error}}>(this, __Refused);

                /// Saves as `SaveChangesAsync` does, giving the number of rows written, or why the database refused.
                async fn TrySaveChangesAsync(cancellation: System.Threading.CancellationToken? = null) => System.Threading.Tasks.Task<Result<int, {{error}}>> =
                    await Piper.Data.PiperRefusals.TrySaveAsync<{{error}}>(this, __Refused, cancellation ?? System.Threading.CancellationToken.None);

                private static fn __Refused(reason: string, detail: string) => {{error}}? = match reason {
                    {{arms}}
                    _ => None,
                };

                /// The scripts `piper db migrate` wrote for this database, for each provider, in order.
                prop Migrations => System.Collections.Generic.List<Piper.Data.PiperMigration> = [$migrations];

                /// Applies the migrations not yet applied to this database (`piper db migrate` writes them), returning
                /// their names. A database made before there were migrations takes the first, the baseline, as applied.
                fn Migrate() => System.Collections.Generic.IReadOnlyList<string> = Piper.Data.PiperMigrations.Migrate(this, Migrations);

                /// Each migration for this database's provider, and whether it's applied.
                fn MigrationStatus() => System.Collections.Generic.IReadOnlyList<Piper.Data.PiperMigrationStatus> = Piper.Data.PiperMigrations.Status(this, Migrations);
            }

            /// Why `{{name.Text}}` refused a save.
            [Piper.Web.Status(409)]
            enum {{error}} {
                {{refusals}}
                /// A row updated or removed that isn't there.
                [Piper.Web.Status(404)] RowGone(table: string),
            }
            """, [.. holes]);
    }

    /// <summary>
    /// The scripts <c>piper db migrate</c> wrote beside the declaration, <c>TrackerDb.migrations/sqlite/0001-baseline.sql</c>,
    /// a folder per provider, as <c>Piper.Data.PiperMigration(provider, number, name, script)</c>s: compiled in, so the
    /// program carries its migrations wherever it's deployed.
    /// </summary>
    private static List<ExpressionSyntax> Migrations(PluginParser p, Token name)
    {
        var migrations = new List<ExpressionSyntax>();
        if (name.IsMissing || !File.Exists(p.File.FileName))
            return migrations;
        var folder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(p.File.FileName))!, $"{name.Text}.migrations");
        if (!Directory.Exists(folder))
            return migrations;
        foreach (var providerFolder in Directory.GetDirectories(folder).Order(StringComparer.Ordinal))
        {
            var provider = Path.GetFileName(providerFolder);
            foreach (var path in Directory.GetFiles(providerFolder, "*.sql").Order(StringComparer.Ordinal))
            {
                var file = Path.GetFileNameWithoutExtension(path);
                var dash = file.IndexOf('-');
                if (dash <= 0 || !int.TryParse(file[..dash], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number))
                    continue;
                migrations.Add(p.Template.Expression("Piper.Data.PiperMigration($provider, $number, $name, $script)",
                    ("provider", Text(p, provider)),
                    ("number", new LiteralExpressionSyntax(p.Span, new Token(TokenKind.IntegerLiteral, p.Span, number.ToString(System.Globalization.CultureInfo.InvariantCulture), number), number)),
                    ("name", Text(p, file[(dash + 1)..])),
                    ("script", Text(p, File.ReadAllText(path).ReplaceLineEndings("\n")))));
            }
        }
        return migrations;

        static LiteralExpressionSyntax Text(PluginParser p, string value) =>
            new(p.Span, new Token(TokenKind.StringLiteral, p.Span, $"\"{value}\"", value), value);
    }

    /// <summary>A field's name, <c>id</c>, or several in parentheses, <c>(customerId, placed)</c>, as strings for EF Core.</summary>
    private static List<LiteralExpressionSyntax> Columns(PluginParser p)
    {
        var names = new List<Token>();
        if (p.Current.Kind == TokenKind.OpenParen)
        {
            p.NextToken();
            names.Add(p.Expect(TokenKind.Identifier));
            while (p.Current.Kind == TokenKind.Comma)
            {
                p.NextToken();
                names.Add(p.Expect(TokenKind.Identifier));
            }
            p.Expect(TokenKind.CloseParen);
        }
        else
        {
            names.Add(p.Expect(TokenKind.Identifier));
        }
        return [.. names.Select(Column)];
    }

    private static LiteralExpressionSyntax Column(Token name) =>
        new(name.Span, new Token(TokenKind.StringLiteral, name.Span, $"\"{name.Text}\"", name.Text), name.Text);

    /// <summary>
    /// Checks each column a `key`, `index`, `unique`, `version` or `foreign key` names against its table's type, once types are known: EF Core would only
    /// find a missing one when the model is first built. A record's fields count, and a class's public fields and
    /// properties (its private ones are C# fields, which EF Core doesn't map).
    /// Then records each database's shape in <c>Name.schema.json</c> beside it, checked against the one recorded (see
    /// <see cref="DatabaseSchema"/>), as <c>piper db migrate</c> writes migrations from it.
    /// </summary>
    public void Analyze(PluginAnalysis analysis)
    {
        ProjectionSyntax.Analyze(analysis);
        var shapes = new List<(DatabaseData, System.Text.Json.Nodes.JsonObject)>();
        foreach (var expansion in analysis.Expansions)
        {
            if (expansion.Data is not DatabaseData database)
                continue;
            foreach (var table in database.Tables)
            {
                if (table.Entity is not NamedTypeSyntax { Name.Text: var entityName })
                    continue;
                var type = analysis.Program.Types.FirstOrDefault(t => t.Name == entityName);
                HashSet<string>? columns = type switch
                {
                    RecordSymbol record => [.. record.Fields.Select(f => f.Name)],
                    ClassSymbol @class => [.. @class.Declaration.Fields.Where(f => f.IsProperty || f.Public is not null).Select(f => f.Name.Text)],
                    _ => null,   // a .NET type: EF Core checks it
                };
                if (columns is null)
                    continue;
                foreach (var column in table.Columns)
                {
                    var name = (string)column.Value!;
                    if (!columns.Contains(name))
                        analysis.ReportError(expansion.File, column.Span,
                            $"'{entityName}' has no {(type is ClassSymbol ? "public field or property" : "field")} '{name}', which table '{table.Table.Text}' names.");
                }
            }

            ForeignKeyChecks.Check(analysis, expansion, database);
            UniqueChecks.Check(analysis, expansion, database);
            VersionChecks.Check(analysis, expansion, database);

            // Its shape, recorded in `Name.schema.json` beside it, and checked against the last recorded.
            if (database.Name.IsMissing)
                continue;
            var shape = DatabaseSchema.Describe(database, analysis.Program, (span, message) => analysis.ReportWarning(expansion.File, span, message));
            shapes.Add((database, shape));
            analysis.CheckRecordedShape(expansion.File, database.Name.Span, database.Name.Text, $"{database.Name.Text}.schema.json", shape,
                before => DatabaseSchema.Breaking(before, shape, database));
        }

        // The program's `sql$"…"` queries, checked against the databases they run on.
        SqlChecks.Check(analysis, shapes);
    }
}
