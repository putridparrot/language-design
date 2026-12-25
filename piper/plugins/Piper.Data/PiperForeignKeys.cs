using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Internal;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update.Internal;
using Piper.Runtime;

namespace Piper.Data;

/// <summary>
/// A foreign key with an optional column (<c>parentId: IssueId?</c>), which EF Core's model can't have: it wants the
/// column's type to be the key's, and an Option isn't. So it's noted on the model, and <see cref="PiperModelDiffer"/>
/// adds it as the tables are made. EF Core doesn't know the tables are related, so it doesn't order a save by it.
/// (A migration's needs none of this: a shape's model has the types the columns are stored as.)
/// </summary>
internal sealed record PiperForeignKey(Type Row, Type Referenced, string[] Columns, DeleteBehavior OnDelete)
{
    private const string Annotation = "Piper:ForeignKeys";

    /// <summary>Whether any of <paramref name="columns"/> of <paramref name="row"/> is an Option.</summary>
    public static bool IsOptional(Type row, string[] columns) =>
        columns.Any(c => row.GetProperty(c)?.PropertyType is { IsGenericType: true } type && type.GetGenericTypeDefinition() == typeof(Option<>));

    public static IReadOnlyList<PiperForeignKey> Of(IReadOnlyModel model) =>
        model.FindAnnotation(Annotation)?.Value as List<PiperForeignKey> ?? [];

    public void AddTo(IMutableModel model)
    {
        if (model.FindAnnotation(Annotation)?.Value is not List<PiperForeignKey> keys)
            model.AddAnnotation(Annotation, keys = []);
        keys.Add(this);
    }

    /// <summary>
    /// An index on each one's columns, as EF Core adds for a foreign key it knows of, unless the key, an index or a
    /// longer foreign key starts with them.
    /// </summary>
    public static void AddIndexes(ModelBuilder model)
    {
        var keys = Of(model.Model);
        foreach (var foreign in keys.OrderByDescending(k => k.Columns.Length))
        {
            var row = model.Model.FindEntityType(foreign.Row)!;
            var covering = row.GetKeys().Select(k => k.Properties).Concat(row.GetIndexes().Select(i => i.Properties));
            if (!covering.Any(properties => properties.Take(foreign.Columns.Length).Select(p => p.Name).SequenceEqual(foreign.Columns)))
                model.Entity(foreign.Row).HasIndex(foreign.Columns);
        }
    }

    /// <summary>The operation adding it, named as EF Core names one: <c>FK_Issues_Issues_parentId</c>.</summary>
    public AddForeignKeyOperation Operation(IModel model)
    {
        var (row, referenced) = (model.FindEntityType(Row)!, model.FindEntityType(Referenced)!);
        var (table, principal) = (row.GetTableName()!, referenced.GetTableName()!);
        string[] columns = [.. Columns.Select(c => row.FindProperty(c)!.GetColumnName())];
        return new AddForeignKeyOperation
        {
            Name = Uniquifier.Truncate($"FK_{table}_{principal}_{string.Join("_", columns)}", model.GetMaxIdentifierLength()),
            Schema = row.GetSchema(),
            Table = table,
            Columns = columns,
            PrincipalSchema = referenced.GetSchema(),
            PrincipalTable = principal,
            PrincipalColumns = [.. referenced.FindPrimaryKey()!.Properties.Select(p => p.GetColumnName())],
            OnDelete = OnDelete switch
            {
                DeleteBehavior.Cascade => ReferentialAction.Cascade,
                DeleteBehavior.SetNull => ReferentialAction.SetNull,
                _ => ReferentialAction.Restrict,
            },
        };
    }
}

/// <summary>
/// EF Core's model differ, with the foreign keys its model can't have (see <see cref="PiperForeignKey"/>) added where it
/// makes a whole database, as <c>EnsureCreated</c> asks it to. It's internal to EF Core, so a later version may change
/// it: the plugin brings the version it's built for, and its tests make each kind.
/// </summary>
#pragma warning disable EF1001
internal sealed class PiperModelDiffer(
    IRelationalTypeMappingSource types, IMigrationsAnnotationProvider migrationsAnnotations, IRelationalAnnotationProvider annotations,
    IRowIdentityMapFactory rows, CommandBatchPreparerDependencies batches, ICurrentDbContext context)
    : MigrationsModelDiffer(types, migrationsAnnotations, annotations, rows, batches)
{
    public override IReadOnlyList<MigrationOperation> GetDifferences(IRelationalModel? source, IRelationalModel? target)
    {
        var operations = base.GetDifferences(source, target);
        if (source is not null || target is null || PiperForeignKey.Of(target.Model) is not { Count: > 0 } keys)
            return operations;
        var all = operations.ToList();
        // SQLite has a foreign key only as part of its table, which may name one not made yet; the others need it made.
        var inTable = context.Context.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite";
        foreach (var operation in keys.Select(key => key.Operation(target.Model)))
        {
            if (inTable && all.OfType<CreateTableOperation>().FirstOrDefault(t => t.Name == operation.Table) is { } table)
                table.ForeignKeys.Add(operation);
            else
                all.Add(operation);
        }
        return all;
    }
}
#pragma warning restore EF1001
