using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.ChangeTracking.Internal;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update;
using Piper.Runtime;

namespace Piper.Data;

/// <summary>
/// What a <c>database</c>'s <c>TrySaveChanges</c> and <c>TrySaveChangesAsync</c> call: a save the database refuses for a
/// reason the declaration has (a <c>unique</c> or <c>key</c> taken, a <c>foreign key</c>'s row missing or in use, a row
/// gone, or changed since its <c>version</c> was read) is an <c>Err</c> of the program's own enum. Anything else still throws.
/// <para>
/// The program's function makes its error from the reason and a detail: <c>Taken Projects code</c>, <c>Taken Projects</c>
/// (its key), <c>Missing Issues projectId</c>, <c>InUse Projects</c> (and by which table), <c>Changed Projects</c> or <c>Gone Projects</c>; None for
/// one it doesn't declare, such as one of Piper's own tables'.
/// </para>
/// </summary>
public static class PiperRefusals
{
    public static Result<int, TError> TrySave<TError>(DbContext db, Func<string, string, Option<TError>> error) =>
        Save(db, error, async: false, default).GetAwaiter().GetResult();

    public static Task<Result<int, TError>> TrySaveAsync<TError>(DbContext db, Func<string, string, Option<TError>> error, CancellationToken cancellation) =>
        Save(db, error, async: true, cancellation);

    /// <summary>Saves, without waiting when <paramref name="async"/> is false, so the synchronous one can use the same code.</summary>
    private static async Task<Result<int, TError>> Save<TError>(DbContext db, Func<string, string, Option<TError>> error, bool async, CancellationToken cancellation)
    {
        // EF Core throws, asking no database, when a row being removed has rows it knows of still referring to it.
        if (TrackedUse(db) is { } known && Refused(known) is { IsSome: true } inUse)
            return Result<int, TError>.Err(inUse.Value);
        try
        {
            return Result<int, TError>.Ok(async ? await db.SaveChangesAsync(cancellation).ConfigureAwait(false) : db.SaveChanges());
        }
        catch (DbUpdateException ex)
        {
            if (await Reason(db, ex, async, cancellation).ConfigureAwait(false) is { } reason && Refused(reason) is { IsSome: true } refused)
                return Result<int, TError>.Err(refused.Value);
            throw;
        }

        Option<TError> Refused((string Reason, string Detail) reason) => error(reason.Reason, reason.Detail);
    }

    private static async Task<(string Reason, string Detail)?> Reason(DbContext db, DbUpdateException ex, bool async, CancellationToken cancellation)
    {
        if (ex is DbUpdateConcurrencyException)
        {
            if (ex.Entries is not [var entry, ..] || entry.Metadata.GetTableName() is not { } table)
                return null;
            var gone = ($"Gone {table}", table);
            // With a version, the row may be there, changed by someone else: only the database can say.
            if (entry.Metadata.FindAnnotation(PiperModel.VersionAnnotation) is not null)
            {
                var key = entry.Metadata.FindPrimaryKey()!.Properties;
                try
                {
                    return await Exists(db, [], entry.Metadata, key, Values(entry, key), async, cancellation).ConfigureAwait(false) ? ($"Changed {table}", "") : gone;
                }
                catch (DbException)
                {
                    return null;   // it can't be asked: the save's own exception says why
                }
            }
            // So it may with a concurrency token of a .NET type's own, which the declaration doesn't have.
            return entry.Metadata.GetProperties().Any(p => p.IsConcurrencyToken) ? null : gone;
        }
        if (ex.InnerException is not DbException cause)
            return null;
        var all = ForeignKeys(db.Model);
        switch (Kind(cause))
        {
            case Refusal.Taken:
                return Taken(db.Model, cause);
            case Refusal.ForeignKey:
                var suspects = all;
                // SQLite doesn't say which, but says which row; the others say which, but give every row sent with it.
                if (!IsSqlite(cause))
                {
                    if (Named(cause, all.Select(f => (f.Name, f))) is not { } named)
                        return null;
                    suspects = [named];
                }
                try
                {
                    return await Broken(db, ex.Entries, suspects, all, async, cancellation).ConfigureAwait(false);
                }
                catch (DbException)
                {
                    return null;   // it can't be asked (the connection has gone): the save's own exception says why
                }
            default:
                return null;
        }
    }

    private enum Refusal { Other, Taken, ForeignKey }

    private static bool IsSqlite(DbException cause) => cause.GetType().Name == "SqliteException";

    /// <summary>What was refused, by the provider's own number for it, read without its package, which Piper.Data doesn't have.</summary>
    private static Refusal Kind(DbException cause) => cause.GetType().Name switch
    {
        "SqliteException" => Number(cause, "SqliteExtendedErrorCode") switch { 2067 or 1555 => Refusal.Taken, 787 or 1811 => Refusal.ForeignKey, _ => Refusal.Other },
        "PostgresException" => cause.SqlState switch { "23505" => Refusal.Taken, "23503" or "23001" => Refusal.ForeignKey, _ => Refusal.Other },
        // 547 is a check constraint's too, which no foreign key has the name of.
        "SqlException" => Number(cause, "Number") switch { 2601 or 2627 => Refusal.Taken, 547 => Refusal.ForeignKey, _ => Refusal.Other },
        _ => Refusal.Other,
    };

    private static object? Number(DbException cause, string property) => cause.GetType().GetProperty(property)?.GetValue(cause);

    /// <summary>The index or key refusing a row, by its name, or on SQLite its columns.</summary>
    private static (string Reason, string Detail)? Taken(IModel model, DbException cause)
    {
        var sqlite = IsSqlite(cause);
        var names = new List<(string Name, (string Reason, string Detail)? Reason)>();
        foreach (var entity in model.GetEntityTypes())
        {
            if (entity.GetTableName() is not { } table)
                continue;
            foreach (var key in entity.GetKeys())
                Add(key.GetName()!, key.Properties, key.IsPrimaryKey());
            foreach (var index in entity.GetIndexes().Where(i => i.IsUnique))
                Add(index.GetDatabaseName()!, index.Properties, false);

            void Add(string name, IReadOnlyList<IProperty> columns, bool key) => names.Add((
                sqlite ? string.Join(", ", columns.Select(c => $"{table}.{c.GetColumnName()}")) : name,
                ($"Taken {table}{(key ? "" : " " + Names(columns))}", "")));
        }
        return Named(cause, names);
    }

    private static string Names(IEnumerable<IReadOnlyProperty> columns) => string.Join(", ", columns.Select(c => c.Name));

    /// <summary>
    /// The one of <paramref name="names"/> an error's message has: the words round it are in the server's language, but it
    /// isn't. The first in it, as a value refused can follow it, and the longest there, as one can start with another.
    /// </summary>
    private static T? Named<T>(DbException cause, IEnumerable<(string Name, T Value)> names) =>
        names.Select(n => (At: cause.Message.IndexOf(n.Name, StringComparison.Ordinal), n.Name, n.Value))
            .Where(n => n.At >= 0).OrderBy(n => n.At).ThenByDescending(n => n.Name.Length).Select(n => n.Value).FirstOrDefault();

    /// <summary>A foreign key, whether EF Core's or one with an optional column, which only Piper.Data knows of.</summary>
    private sealed record Key(string Name, IEntityType Row, IReadOnlyList<IProperty> Columns, IEntityType Referenced, IReadOnlyList<IProperty> ReferencedKey, DeleteBehavior OnDelete, bool Optional)
    {
        public bool Refuses => OnDelete is not (DeleteBehavior.Cascade or DeleteBehavior.SetNull);
    }

    private static List<Key> ForeignKeys(IModel model)
    {
        var keys = model.GetEntityTypes().Where(t => t.GetTableName() is not null).SelectMany(t => t.GetForeignKeys())
            .Select(f => new Key(f.GetConstraintName() ?? "", f.DeclaringEntityType, f.Properties, f.PrincipalEntityType, f.PrincipalKey.Properties, f.DeleteBehavior, false))
            .Where(f => f.Name.Length > 0).ToList();
        foreach (var foreign in PiperForeignKey.Of(model))
        {
            var (row, referenced) = (model.FindEntityType(foreign.Row)!, model.FindEntityType(foreign.Referenced)!);
            keys.Add(new Key(foreign.Operation(model).Name, row, [.. foreign.Columns.Select(c => row.FindProperty(c)!)], referenced,
                referenced.FindPrimaryKey()!.Properties, foreign.OnDelete, true));
        }
        return keys;
    }

    /// <summary>
    /// Which of <paramref name="suspects"/> refused <paramref name="entries"/>: a row saved whose parent isn't there, or one
    /// removed that another refers to, itself or by a row removed with it. If only one could have, it did; otherwise the
    /// database is asked. Null if it finds none, as when another request has put it right.
    /// </summary>
    private static async Task<(string Reason, string Detail)?> Broken(
        DbContext db, IReadOnlyList<EntityEntry> entries, List<Key> suspects, List<Key> all, bool async, CancellationToken cancellation)
    {
        var missing = entries.Where(e => e.State is EntityState.Added or EntityState.Modified)
            .SelectMany(e => suspects.Where(f => f.Row == e.Metadata && Values(e, f.Columns).All(v => v.Stored is not null)).Select(f => (Entry: e, Key: f))).ToList();
        var used = entries.Where(e => e.State == EntityState.Deleted)
            .SelectMany(e => Paths(e.Metadata, all).Where(p => suspects.Contains(p[^1])).Select(p => (Entry: e, Path: p))).ToList();

        if (used.Count == 0 && missing.Select(m => m.Key).Distinct().ToList() is [var only])
            return Missing(only);
        if (missing.Count == 0 && used.Select(u => u.Path[^1]).Distinct().ToList() is [var last])
            return InUse(last);
        foreach (var (entry, key) in missing)
        {
            if (!await Exists(db, [], key.Referenced, key.ReferencedKey, Values(entry, key.Columns), async, cancellation).ConfigureAwait(false))
                return Missing(key);
        }
        foreach (var (entry, path) in used)
        {
            if (await Exists(db, path[1..], path[0].Row, path[0].Columns, Values(entry, path[0].ReferencedKey), async, cancellation).ConfigureAwait(false))
                return InUse(path[^1]);
        }
        return null;
    }

    private static (string, string) Missing(Key key) => ($"Missing {key.Row.GetTableName()} {Names(key.Columns)}", key.Referenced.GetTableName()!);

    private static (string, string) InUse(Key key) => ($"InUse {key.Referenced.GetTableName()}", key.Row.GetTableName()!);

    /// <summary>
    /// The foreign keys refusing to have a row of <paramref name="removed"/> removed, each after those that would remove
    /// rows with it on the way there (<c>on delete cascade</c>).
    /// </summary>
    private static List<Key[]> Paths(IEntityType removed, List<Key> keys)
    {
        var found = new List<Key[]>();
        var waiting = new Queue<Key[]>(keys.Where(k => k.Referenced == removed).Select(k => new[] { k }));
        while (waiting.TryDequeue(out var path))
        {
            if (path[^1].Refuses)
                found.Add(path);
            else if (path[^1].OnDelete == DeleteBehavior.Cascade)
                foreach (var next in keys.Where(k => k.Referenced == path[^1].Row && !path.Contains(k)))
                    waiting.Enqueue([.. path, next]);
        }
        return found;
    }

    private static List<(IProperty Property, object? Value, object? Stored)> Values(EntityEntry entry, IReadOnlyList<IProperty> properties) =>
        [.. properties.Select(p =>
        {
            var value = entry.Property(p.Name).CurrentValue;
            var converter = p.GetRelationalTypeMapping().Converter;
            return (p, value, value is null || converter is null ? value : converter.ConvertToProvider(value));
        })];

    /// <summary>
    /// Whether <paramref name="table"/> has a row with <paramref name="values"/> in <paramref name="columns"/>, that a row
    /// refers to by each of <paramref name="path"/> in turn.
    /// </summary>
    private static async Task<bool> Exists(DbContext db, Key[] path, IEntityType table, IReadOnlyList<IProperty> columns,
        List<(IProperty Property, object? Value, object? Stored)> values, bool async, CancellationToken cancellation)
    {
        var sql = db.GetService<ISqlGenerationHelper>();
        string Table(IEntityType entity, int i) => $"{sql.DelimitIdentifier(entity.GetTableName()!, entity.GetSchema())} t{i}";
        string Column(IProperty column, int i) => $"t{i}.{sql.DelimitIdentifier(column.GetColumnName())}";
        string Pairs(IEnumerable<string> left, IEnumerable<string> right) => string.Join(" AND ", left.Zip(right, (l, r) => $"{l} = {r}"));

        if (async)
            await db.Database.OpenConnectionAsync(cancellation).ConfigureAwait(false);
        else
            db.Database.OpenConnection();
        try
        {
            using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            for (int i = 0; i < values.Count; i++)
                command.Parameters.Add(values[i].Property.GetRelationalTypeMapping().CreateParameter(command, $"@p{i}", values[i].Value));
            command.CommandText = $"SELECT COUNT(*) FROM {Table(table, 0)}" +
                string.Concat(path.Select((k, i) => $" JOIN {Table(k.Row, i + 1)} ON {Pairs(k.Columns.Select(c => Column(c, i + 1)), k.ReferencedKey.Select(c => Column(c, i)))}")) +
                $" WHERE {Pairs(columns.Select(c => Column(c, 0)), values.Select((_, i) => $"@p{i}"))}";
            return Convert.ToInt64(async ? await command.ExecuteScalarAsync(cancellation).ConfigureAwait(false) : command.ExecuteScalar()) > 0;
        }
        finally
        {
            db.Database.CloseConnection();
        }
    }

    /// <summary>
    /// A row being removed that one EF Core is tracking, and isn't removing, refers to, itself or by one that would be
    /// removed with it. Not by an optional column, which EF Core doesn't know of, so the database is asked.
    /// </summary>
    private static (string Reason, string Detail)? TrackedUse(DbContext db)
    {
        var entries = db.ChangeTracker.Entries().ToList();
        var removed = new Queue<EntityEntry>(entries.Where(e => e.State == EntityState.Deleted));
        if (removed.Count == 0)
            return null;
        var keys = ForeignKeys(db.Model).Where(k => !k.Optional).ToList();
        var seen = removed.Select(e => e.Entity).ToHashSet(ReferenceEqualityComparer.Instance);
        while (removed.TryDequeue(out var parent))
        {
            foreach (var key in keys.Where(k => k.Referenced == parent.Metadata))
            {
                var identity = Values(parent, key.ReferencedKey).Select(v => v.Stored).ToList();
                foreach (var row in entries.Where(e => e.Metadata == key.Row && !seen.Contains(e.Entity) && Values(e, key.Columns).Select(v => v.Stored).SequenceEqual(identity)))
                {
                    if (key.Refuses)
                        return InUse(key);
                    seen.Add(row.Entity);
                    removed.Enqueue(row);
                }
            }
        }
        return null;
    }
}

/// <summary>
/// EF Core's state manager, removing or refusing the rows it's tracking that refer to one removed when it saves, rather
/// than in <c>Remove</c>, which would throw before there's a save to answer. A context can only be told so once it's made,
/// and has nowhere of its own to be, so it's told here. Internal to EF Core, as <see cref="PiperModelDiffer"/>'s base is.
/// <para>
/// It also raises the <c>version</c> of each row changed, as it's saved. A save refused puts them back, as the rows in
/// memory would otherwise say a version nothing has. (EF Core doesn't tell an interceptor of a save refused by a version.)
/// </para>
/// </summary>
#pragma warning disable EF1001
internal sealed class PiperStateManager : StateManager
{
    public PiperStateManager(StateManagerDependencies dependencies) : base(dependencies) => CascadeDeleteTiming = CascadeTiming.OnSaveChanges;

    private readonly List<(InternalEntityEntry Row, IProperty Version)> _raised = [];

    public override IList<IUpdateEntry> GetEntriesToSave(bool cascadeChanges)
    {
        var entries = base.GetEntriesToSave(cascadeChanges);
        foreach (var entry in entries.OfType<InternalEntityEntry>().Where(e => e.EntityState == EntityState.Modified))
        {
            if (entry.EntityType.FindAnnotation(PiperModel.VersionAnnotation)?.Value is not string name || entry.EntityType.FindProperty(name) is not { } version)
                continue;
            // From the one read, so a save the connection's retries try again raises it once.
            entry[version] = entry.GetOriginalValue(version) switch { int read => read + 1, long read => read + 1, var other => other };
            _raised.Add((entry, version));
        }
        return entries;
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        _raised.Clear();
        try
        {
            return base.SaveChanges(acceptAllChangesOnSuccess);
        }
        catch
        {
            PutBack();
            throw;
        }
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        _raised.Clear();
        try
        {
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            PutBack();
            throw;
        }
    }

    private void PutBack()
    {
        foreach (var (row, version) in _raised.Where(r => r.Row.EntityState == EntityState.Modified))
            row[version] = row.GetOriginalValue(version);
        _raised.Clear();
    }
}
#pragma warning restore EF1001
