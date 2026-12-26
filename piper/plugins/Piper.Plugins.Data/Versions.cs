using System.Text.Json.Nodes;
using Piper.Binding;
using Piper.Plugins;
using Piper.Syntax;

namespace Piper.Plugins.Data;

/// <summary>
/// A table's <c>version revision</c>: the field counting its row's changes, which Piper.Data raises as it saves one. A
/// change or removal is refused if the row has another version than the one read, as someone else has changed it since.
/// </summary>
internal sealed record RowVersion(Token Word, LiteralExpressionSyntax Column)
{
    public string Name => (string)Column.Value!;
}

/// <summary>The checks on a database's <c>version</c>s once types are known, and what adding or removing one does to the release running now.</summary>
internal static class VersionChecks
{
    /// <summary>
    /// The field must be an <c>int</c> or <c>long</c> of the row's own, and not its key. (One that isn't there is reported
    /// with the key's and indexes', by <see cref="DataPlugin.Analyze"/>.)
    /// </summary>
    public static void Check(PluginAnalysis analysis, PluginExpansion expansion, DataPlugin.DatabaseData database)
    {
        foreach (var table in database.Tables)
        {
            if (table.Version is not { Name.Length: > 0 } version)
                continue;
            void Error(string message) => analysis.ReportError(expansion.File, version.Column.Span, message);

            var type = ForeignKeyChecks.EntityOf(analysis.Program, table);
            // A .NET type's fields aren't seen here: EF Core checks those.
            if (ForeignKeyChecks.FieldsOf(type)?.ToList() is not { } fields)
                continue;
            if (ForeignKeyChecks.KeyOf(table, [.. fields.Select(f => f.Name)]).Contains(version.Name))
            {
                Error($"'{version.Name}' is in the key of table '{table.Table.Text}', which can't change, so it can't be its version: add a field for it.");
                continue;
            }
            if (fields.FirstOrDefault(f => f.Name == version.Name) is not { } field)
            {
                if (type is ClassSymbol @class && @class.Fields.Any(f => f.Name == version.Name && f.IsProperty))
                    Error($"'{version.Name}' is computed, so it can't be the version of table '{table.Table.Text}', which is stored: make it a field, `public let {version.Name} = 0;`.");
                continue;
            }
            if (field.Type != TypeSymbol.Int && field.Type != TypeSymbol.Long)
                Error($"'{version.Name}' counts the changes to a row of '{table.Table.Text}', so it must be an int or a long, not '{field.Type}'.");
            else if (type is ClassSymbol && field.IsMutable)
                analysis.ReportWarning(expansion.File, version.Column.Span,
                    $"'{version.Name}' is raised as a row is saved, and setting it yourself changes nothing, not even which version the save expects: make it `let`.");
        }
    }

    /// <summary>
    /// What a version added, removed or moved to another field does to the release running now, for a table it has: only
    /// one that raises the version keeps another's changes from being overwritten.
    /// </summary>
    public static string? Breaking(string table, JsonObject old, JsonObject now)
    {
        var (was, version) = ((string?)old["version"], (string?)now["version"]);
        if (was == version)
            return null;
        if (version is not null)
            return $"'{table}.{version}' is its row's version now, but the release running now changes rows without raising it, so a change it makes can be overwritten unseen";
        // A field gone with it is a breaking change of its own.
        return now["columns"]?[was!] is null
            ? null
            : $"'{table}.{was}' isn't its row's version now, but the release running now relies on it being raised, so it can overwrite a change unseen";
    }
}
