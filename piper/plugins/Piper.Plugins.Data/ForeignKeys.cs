using Piper.Binding;
using Piper.Plugins;
using Piper.Syntax;

namespace Piper.Plugins.Data;

/// <summary>
/// A table's <c>foreign key projectId references Projects on delete cascade</c>: its columns, the table they refer to
/// (by its key, in the key's order), and what removing a row there does (<see cref="OnDelete"/>): it's <c>refuse</c>d, or
/// removes the rows here (<c>cascade</c>), or clears their columns (<c>set null</c>). As the recorded shape says it.
/// </summary>
internal sealed record ForeignKey(Token Word, List<LiteralExpressionSyntax> Columns, Token References, string OnDelete)
{
    public string[] Names { get; } = [.. Columns.Select(c => (string)c.Value!)];

    /// <summary>
    /// foreignKey = "foreign" "key" columns "references" IDENT [ "on" "delete" ( "cascade" | "set" "null" ) ] ;
    /// </summary>
    public static ForeignKey Parse(PluginParser p, Func<PluginParser, List<LiteralExpressionSyntax>> columns)
    {
        var word = p.ReadWord();
        p.ExpectWord("key");
        var named = columns(p);
        p.ExpectWord("references");
        var table = p.Expect(TokenKind.Identifier);
        var onDelete = "refuse";
        if (p.AtWord("on"))
        {
            p.ReadWord();
            p.ExpectWord("delete");
            if (p.AtWord("cascade"))
            {
                p.ReadWord();
                onDelete = "cascade";
            }
            else if (p.AtWord("set") && p.Peek(1).Kind == TokenKind.NullKeyword)
            {
                p.ReadWord();
                p.ReadWord();
                onDelete = "set null";
            }
            else
            {
                p.Report(p.Current.Span, "Expected 'cascade', which removes these rows with the one they refer to, or 'set null', which clears their column. Without 'on delete', removing a row others refer to is refused.");
                while (p.Current.Kind is not (TokenKind.Semicolon or TokenKind.CloseBrace or TokenKind.EndOfFile))
                    p.NextToken();
            }
        }
        return new ForeignKey(word, named, table, onDelete);
    }
}

/// <summary>
/// The checks on a database's foreign keys once types are known, which EF Core or the database would only make as the
/// program runs: the table referred to is there and has a key, and each column has its key column's type.
/// </summary>
internal static class ForeignKeyChecks
{
    /// <summary>
    /// The columns identifying <paramref name="table"/>'s rows: its <c>key</c>, or, without one, the one EF Core finds:
    /// a field named <c>id</c>, or the type's name and <c>Id</c>, in any case.
    /// </summary>
    public static List<string> KeyOf(DataPlugin.TableColumns table, IReadOnlyCollection<string> columns)
    {
        if (table.Key is not null)
            return table.Key;
        var entity = (table.Entity as NamedTypeSyntax)?.Name.Text;
        var found = columns.FirstOrDefault(c => c.Equals("id", StringComparison.OrdinalIgnoreCase))
            ?? columns.FirstOrDefault(c => c.Equals(entity + "Id", StringComparison.OrdinalIgnoreCase));
        return found is null ? [] : [found];
    }

    /// <summary>The type of a table's rows, if it's the program's own.</summary>
    public static TypeSymbol? EntityOf(BoundProgram program, DataPlugin.TableColumns table) =>
        table.Entity is NamedTypeSyntax { Name.Text: var name } ? program.Types.FirstOrDefault(t => t.Name == name) : null;

    /// <summary>The fields a row's type is stored by: a record's, or a class's public fields and stored properties; null for a .NET type.</summary>
    public static IEnumerable<FieldSymbol>? FieldsOf(TypeSymbol? type) => type switch
    {
        RecordSymbol record => record.Fields,
        ClassSymbol @class => @class.Fields.Where(f => !f.IsStatic && (f.IsProperty ? f.IsAutomatic : f.IsPublic)),
        _ => null,
    };

    /// <summary>
    /// The table whose rows a class's field holds, a list of them (<c>orders: List&lt;Order&gt;</c>) or one, which EF Core
    /// fills from a relationship rather than a column; null for any other field.
    /// </summary>
    public static (DataPlugin.TableColumns Table, bool Many)? Related(BoundProgram program, DataPlugin.DatabaseData database, FieldSymbol field)
    {
        if (field.Type.IsOption)
            return null;
        var many = field.Type is ClrTypeSymbol { TypeArguments: [_] };
        var row = many ? field.Type.TypeArguments[0] : field.Type;
        return row is RecordSymbol or ClassSymbol && database.Tables.FirstOrDefault(t => EntityOf(program, t) == row) is { } table ? (table, many) : null;
    }

    /// <summary>
    /// Whether one foreign key, and only one, relates <paramref name="field"/>'s rows to <paramref name="table"/>'s, so it's
    /// the one the field is filled from, as Piper.Data's <c>PiperModel.ForeignKey</c> decides it.
    /// </summary>
    public static bool IsDeclared(BoundProgram program, DataPlugin.DatabaseData database, DataPlugin.TableColumns table, DataPlugin.TableColumns related, bool many)
    {
        var (from, to) = many ? (related, table) : (table, related);
        return from.ForeignKeys.Where(f => f.References.Text == to.Table.Text).ToList() is [var foreign] && !IsOptional(program, from, foreign);
    }

    /// <summary>Whether any of a foreign key's columns is optional, which EF Core can't fill a class's list from.</summary>
    private static bool IsOptional(BoundProgram program, DataPlugin.TableColumns table, ForeignKey foreign) =>
        FieldsOf(EntityOf(program, table))?.Any(f => f.Type.IsOption && foreign.Names.Contains(f.Name)) ?? false;

    public static void Check(PluginAnalysis analysis, PluginExpansion expansion, DataPlugin.DatabaseData database)
    {
        foreach (var table in database.Tables)
        {
            var fields = FieldsOf(EntityOf(analysis.Program, table))?.ToDictionary(f => f.Name);
            var seen = new HashSet<string>();
            foreach (var foreign in table.ForeignKeys)
            {
                void Error(Piper.Text.TextSpan span, string message) => analysis.ReportError(expansion.File, span, message);

                if (!seen.Add(string.Join(",", foreign.Names)))
                    Error(foreign.Word.Span, $"There's already a foreign key on '{string.Join(", ", foreign.Names)}' in table '{table.Table.Text}'.");
                if (foreign.References.IsMissing)
                    continue;
                if (database.Tables.FirstOrDefault(t => t.Table.Text == foreign.References.Text) is not { } target)
                {
                    Error(foreign.References.Span, $"{database.Name.Text} has no table '{foreign.References.Text}'.");
                    continue;
                }
                // A .NET type's fields aren't seen here: EF Core checks those.
                if (fields is null || FieldsOf(EntityOf(analysis.Program, target))?.ToDictionary(f => f.Name) is not { } targetFields)
                    continue;
                var key = KeyOf(target, targetFields.Keys);
                if (key.Count == 0)
                {
                    Error(foreign.References.Span, $"'{target.Table.Text}' has no key to refer to: say which of its fields it is, `table {target.Table.Text}: {target.Entity} key …`.");
                    continue;
                }
                if (key.Count != foreign.Columns.Count)
                {
                    Error(foreign.References.Span,
                        $"'{target.Table.Text}' is identified by ({string.Join(", ", key)}), so a foreign key to it needs {key.Count} column{(key.Count == 1 ? "" : "s")}, not {foreign.Columns.Count}.");
                    continue;
                }
                foreach (var (column, keyName) in foreign.Columns.Zip(key))
                {
                    // One that isn't there is reported with the key's and indexes' (DataPlugin.Analyze).
                    if (!fields.TryGetValue((string)column.Value!, out var field) || !targetFields.TryGetValue(keyName, out var keyField))
                        continue;
                    var type = field.Type.IsOption ? field.Type.TypeArguments[0] : field.Type;
                    if (foreign.OnDelete == "set null" && !field.Type.IsOption)
                        Error(column.Span, $"'{field.Name}' isn't optional, so 'on delete set null' can't clear it: make it `{field.Type}?`, or write 'on delete cascade', or neither.");
                    else if (type != keyField.Type)
                        Error(column.Span, $"'{field.Name}' is {Article(field.Type)}, but '{target.Table.Text}' is identified by '{keyName}', {Article(keyField.Type)}, so it can't refer to one.");
                }
            }
        }
        CheckCascades(analysis, expansion, database);
        CheckLists(analysis, expansion, database);
    }

    /// <summary>
    /// SQL Server refuses to make a table that removing one row could reach twice: by a cycle (a table's own rows
    /// included) or by two paths. Clearing a row reaches it, but goes no further. SQLite and PostgreSQL allow it, so it's
    /// a warning, at the foreign key completing it.
    /// </summary>
    private static void CheckCascades(PluginAnalysis analysis, PluginExpansion expansion, DataPlugin.DatabaseData database)
    {
        var reported = new HashSet<ForeignKey>();
        foreach (var start in database.Tables)
        {
            var reached = new HashSet<string> { start.Table.Text };
            var waiting = new Queue<string>(reached);
            while (waiting.TryDequeue(out var from))
            {
                foreach (var table in database.Tables)
                {
                    foreach (var foreign in table.ForeignKeys.Where(f => f.OnDelete != "refuse" && f.References.Text == from))
                    {
                        if (reached.Add(table.Table.Text))
                        {
                            if (foreign.OnDelete == "cascade")
                                waiting.Enqueue(table.Table.Text);
                        }
                        else if (reported.Add(foreign))
                        {
                            analysis.ReportWarning(expansion.File, foreign.Word.Span,
                                $"Removing a row of '{start.Table.Text}' would reach '{table.Table.Text}' {(table == start ? "again, in a cycle" : "by two paths")}, " +
                                "which SQL Server refuses to make (SQLite and PostgreSQL allow it): leave out one 'on delete', and remove or clear those rows first.");
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// A class's list of another table's rows (or one row) makes EF Core relate the tables by its own conventions, with a
    /// foreign key that cascades. Unless one is declared for it, nothing says so and migrations don't have it.
    /// </summary>
    private static void CheckLists(PluginAnalysis analysis, PluginExpansion expansion, DataPlugin.DatabaseData database)
    {
        foreach (var table in database.Tables)
        {
            if (EntityOf(analysis.Program, table) is not ClassSymbol type)
                continue;
            foreach (var field in FieldsOf(type)!)
            {
                if (Related(analysis.Program, database, field) is not var (related, many) || IsDeclared(analysis.Program, database, table, related, many))
                    continue;
                var (from, to) = many ? (related, table) : (table, related);
                var declared = from.ForeignKeys.Count(f => f.References.Text == to.Table.Text);
                analysis.ReportWarning(expansion.File, table.Table.Span, declared == 1
                    ? $"'{type.Name}.{field.Name}' is by a foreign key with an optional column, which EF Core can't fill it from, so it's left empty: query '{related.Table.Text}' instead."
                    : declared > 1
                    ? $"'{type.Name}.{field.Name}' could be by any of the foreign keys from '{from.Table.Text}' to '{to.Table.Text}', so it's left empty: query '{related.Table.Text}' by the one meant."
                    : $"'{type.Name}.{field.Name}' relates '{from.Table.Text}' to '{to.Table.Text}' by EF Core's conventions, with a foreign key that removes rows with the one they refer to, " +
                      $"and that migrations leave out: declare it, `foreign key … references {to.Table.Text}` on table '{from.Table.Text}'.");
            }
        }
    }

    private static string Article(TypeSymbol type) =>
        type.ToString() is var name && name.Length > 0 && "AEIOUaeiou".Contains(name[0]) ? $"an {name}" : $"a {name}";
}
