using Piper.Plugins;
using Piper.Syntax;
using Piper.Text;

namespace Piper.Plugins.Data;

/// <summary>
/// The enum of a database's refusals, <c>TrackerDbRefusal</c>, that its <c>TrySaveChanges</c> gives: a variant for each
/// <c>key</c> and <c>unique</c> (<c>ProjectsCodeTaken</c>), each <c>foreign key</c> (<c>IssuesProjectIdMissing</c>), each
/// table a row can't be removed from while others refer to it (<c>ProjectsInUse</c>), each table with a <c>version</c>
/// (<c>IssuesChanged</c>), and <c>RowGone</c>. So a <c>match</c>
/// is checked against the declaration, and renaming a column shows at each arm that names it.
/// </summary>
internal static class Refusals
{
    /// <summary>
    /// The enum's variants, and the arms of the <c>match</c> making them from what Piper.Data's <c>PiperRefusals</c> found.
    /// Two of one name are reported at the later one, and it's left out.
    /// </summary>
    public static (string Variants, string Arms) Of(PluginParser p, string error, List<DataPlugin.TableColumns> tables)
    {
        var variants = new List<string>();
        var arms = new List<string>();
        var made = new Dictionary<string, (string Reason, string Clause)>();
        foreach (var table in tables.Where(t => !t.Table.IsMissing))
        {
            var name = table.Table.Text;
            if (table.Key is { } key)
                Add(table.Table.Span, $"{Pascal([name, .. key])}Taken", $"Taken {name}", $"table {name}'s key");
            else
                Add(table.Table.Span, $"{Pascal([name])}KeyTaken", $"Taken {name}", $"table {name}'s key");
            foreach (var unique in table.Uniques.Where(u => !(table.Key?.SequenceEqual(u.Columns) ?? false)))
                Add(unique.Word.Span, $"{Pascal([name, .. unique.Columns])}Taken", $"Taken {name} {string.Join(", ", unique.Columns)}", $"table {name}'s unique {Clause(unique.Columns)}");
            foreach (var foreign in table.ForeignKeys)
                Add(foreign.Word.Span, $"{Pascal([name, .. foreign.Names])}Missing", $"Missing {name} {string.Join(", ", foreign.Names)}", $"table {name}'s foreign key {Clause(foreign.Names)}");
            if (tables.Any(t => t.ForeignKeys.Any(f => f.OnDelete == "refuse" && f.References.Text == name)))
                Add(table.Table.Span, $"{Pascal([name])}InUse", $"InUse {name}", $"removing a row of table {name}", "by");
            if (table.Version is { } version)
                Add(version.Word.Span, $"{Pascal([name])}Changed", $"Changed {name}", $"table {name}'s version");
            arms.Add($"\"Gone {name}\" => Some({error}.RowGone(detail)),");
        }
        return (string.Join("\n    ", variants), string.Join("\n            ", arms));

        void Add(TextSpan span, string variant, string reason, string clause, string? detail = null)
        {
            if (made.TryGetValue(variant, out var other))
            {
                // The same clause twice is reported where it's checked.
                if (other.Reason != reason)
                    p.Report(span, $"'{error}.{variant}' would be both {other.Clause} and {clause}: rename a table or a column.");
                return;
            }
            made.Add(variant, (reason, clause));
            variants.Add(detail is null ? $"{variant}," : $"{variant}({detail}: string),");
            arms.Add($"\"{reason}\" => Some({error}.{variant}{(detail is null ? "" : "(detail)")}),");
        }
    }

    private static string Clause(IReadOnlyList<string> columns) => columns is [var one] ? one : $"({string.Join(", ", columns)})";

    private static string Pascal(IEnumerable<string> names) => string.Concat(names.Where(n => n.Length > 0).Select(n => char.ToUpperInvariant(n[0]) + n[1..]));
}
