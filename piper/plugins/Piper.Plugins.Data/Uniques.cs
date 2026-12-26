using System.Text.Json.Nodes;
using Piper.Plugins;
using Piper.Syntax;

namespace Piper.Plugins.Data;

/// <summary>
/// A table's <c>unique code</c>, or <c>unique (projectId, title)</c>: no two of its rows have the same values there. It's
/// an index too. A row with None in one of the columns is never the same as another.
/// </summary>
internal sealed record Unique(Token Word, List<string> Columns);

/// <summary>The checks on a database's <c>unique</c>s once types are known, and what adding one does to the release running now.</summary>
internal static class UniqueChecks
{
    /// <summary>
    /// Warns of what adds nothing: a <c>unique</c> on the key, one written twice, and an <c>index</c> on the same columns.
    /// (Columns that aren't there are reported with the key's and indexes', by <see cref="DataPlugin.Analyze"/>.)
    /// </summary>
    public static void Check(PluginAnalysis analysis, PluginExpansion expansion, DataPlugin.DatabaseData database)
    {
        foreach (var table in database.Tables)
        {
            var fields = ForeignKeyChecks.FieldsOf(ForeignKeyChecks.EntityOf(analysis.Program, table))?.Select(f => f.Name).ToList() ?? [];
            var key = ForeignKeyChecks.KeyOf(table, fields);
            var seen = new HashSet<string>();
            foreach (var unique in table.Uniques)
            {
                var names = string.Join(", ", unique.Columns);
                if (!seen.Add(names))
                    analysis.ReportWarning(expansion.File, unique.Word.Span, $"'{names}' is unique already in table '{table.Table.Text}': leave this one out.");
                else if (unique.Columns.SequenceEqual(key))
                    analysis.ReportWarning(expansion.File, unique.Word.Span, $"'{names}' is the key of table '{table.Table.Text}', which is unique already: leave out the 'unique'.");
                else if (table.Indexes.Any(i => i.SequenceEqual(unique.Columns)))
                    analysis.ReportWarning(expansion.File, unique.Word.Span, $"'unique' makes an index on '{names}' in table '{table.Table.Text}' too: leave out the 'index'.");
            }
        }
    }

    /// <summary>
    /// The <c>unique</c>s of <paramref name="table"/> as it's now recorded that the release running now, whose shape of it is
    /// <paramref name="old"/>, may break: those it could save a duplicate in. It can't in a column it doesn't have, which it
    /// leaves empty, nor where its own key, or a <c>unique</c> of its own, covers some of the columns already.
    /// </summary>
    public static IEnumerable<string[]> Added(JsonObject old, JsonObject table)
    {
        var columns = old["columns"] as JsonObject ?? [];
        var covered = Recorded(old).Append(Names(old["key"])).Where(c => c.Length > 0).ToList();
        return Recorded(table).Where(unique => unique.All(columns.ContainsKey) && !covered.Any(c => c.All(unique.Contains)));
    }

    private static IEnumerable<string[]> Recorded(JsonObject table) => (table["unique"] as JsonArray ?? []).Select(Names);

    private static string[] Names(JsonNode? columns) => [.. (columns as JsonArray ?? []).Select(c => (string)c!)];
}
