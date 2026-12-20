using Microsoft.EntityFrameworkCore;
using Piper.Runtime;

namespace Piper.Data;

/// <summary>A projection, in its database's <c>PiperProjections</c> table: its version, how far it has read, and who runs it.</summary>
public sealed class ProjectionRow
{
    public string Name { get; set; } = "";

    /// <summary>The version its tables were made by; a later one empties them and reads every event again.</summary>
    public int Version { get; set; }

    /// <summary>When the latest event it has applied was saved; null before it has applied any.</summary>
    public DateTime? ReadTo { get; set; }

    /// <summary>Whether it has caught up with the events since it was made, or last rebuilt.</summary>
    public bool CaughtUp { get; set; }

    /// <summary>The runner that holds it, until <see cref="LeaseUntil"/>, when another may take it.</summary>
    public string? Owner { get; set; }
    public DateTime? LeaseUntil { get; set; }
}

/// <summary>How many of a stream's events a projection has applied: a row of <c>PiperProjectionStreams</c>.</summary>
public sealed class ProjectionStreamRow
{
    public string Projection { get; set; } = "";
    public string Stream { get; set; } = "";
    public int Applied { get; set; }
}

/// <summary>How often a projection looks for new events, how far back, how many at a time, and how long a runner holds it.</summary>
public sealed record ProjectionOptions(TimeSpan? Every = null, TimeSpan? LookBack = null, int Batch = 500, TimeSpan? Lease = null)
{
    internal TimeSpan Poll => Every ?? TimeSpan.FromSeconds(1);
    internal TimeSpan Margin => LookBack ?? TimeSpan.FromMinutes(1);
    internal TimeSpan Held => Lease ?? TimeSpan.FromSeconds(30);
}

/// <summary>Piper's tables for projections, in a program's database (the data plugin's <c>projections;</c>).</summary>
public static class PiperProjections
{
    /// <summary>The tables in a database's model: what <c>projections;</c> adds to its <c>OnModelCreating</c>.</summary>
    public static void Configure(ModelBuilder model)
    {
        var projections = model.Entity<ProjectionRow>();
        projections.ToTable("PiperProjections");
        projections.HasKey(p => p.Name);
        projections.Property(p => p.Name).HasMaxLength(200);
        projections.Property(p => p.Owner).HasMaxLength(200);

        var streams = model.Entity<ProjectionStreamRow>();
        streams.ToTable("PiperProjectionStreams");
        streams.HasKey(s => new { s.Projection, s.Stream });
        streams.Property(s => s.Projection).HasMaxLength(200);
        streams.Property(s => s.Stream).HasMaxLength(400);
        // Two runners applying a stream's events at once: the second's save fails, having applied nothing.
        streams.Property(s => s.Applied).IsConcurrencyToken();
    }

    /// <summary>Deletes every row of a projection's table, for a rebuild: what a <c>projection</c>'s generated <c>Clear</c> calls for each of its tables.</summary>
    public static Task<int> ClearAsync<T>(IQueryable<T> rows) => rows.ExecuteDeleteAsync();
}

/// <summary>
/// A projection: an actor's events, read from its event store as they're saved, applied to tables of a database (the
/// view), which answer questions across every actor of its kind. What a <c>projection</c> declaration makes.
/// <list type="bullet">
/// <item><b>Exactly once, in order for each actor:</b> each batch's changes to the view, and how many of each stream's
/// events are applied (<c>PiperProjectionStreams</c>), are saved in one transaction, so a crash can't apply an event
/// twice or skip one. No order across actors is promised: their events are saved at once, on different nodes.</item>
/// <item><b>Finding new events:</b> by when they were saved, looking back a margin (a minute) for one whose save
/// committed late, or came from a node whose clock is behind; what's applied already is skipped. An event older than
/// that, still unapplied, is found through its stream when a later one of the stream is read.</item>
/// <item><b>Rebuilding:</b> a later <see cref="Version"/> than the database's empties the view (through
/// <c>clear</c>) and reads every event again; an earlier one (a release being replaced) applies nothing.</item>
/// </list>
/// The handler is given the view, the actor's key (its stream's name after <c>Actor/</c>) and the event. It may add,
/// change and remove rows; each event's changes are saved before the next is applied, so a handler's queries see the
/// earlier events', and the batch is committed together.
/// </summary>
public sealed class PiperProjection<TEvent, TDatabase> where TDatabase : DbContext
{
    private readonly string _actor;
    private readonly PiperEventFormat<TEvent> _format;
    private readonly Func<TDatabase, string, TEvent, Task> _apply;
    private readonly Func<TDatabase, Task> _clear;
    private readonly ProjectionOptions _options;

    public PiperProjection(string name, int version, string actor, PiperEventFormat<TEvent> format,
        Func<TDatabase, string, TEvent, Task> apply, Func<TDatabase, Task> clear, ProjectionOptions? options = null)
    {
        Name = name;
        Version = version;
        _actor = actor;
        _format = format;
        _apply = apply;
        _clear = clear;
        _options = options ?? new ProjectionOptions();
    }

    public string Name { get; }
    public int Version { get; }

    private string Prefix => _actor + "/";

    /// <summary>
    /// Applies every event saved so far that isn't applied yet, each database made by <paramref name="open"/> (a new
    /// one each time); how many it applied. For a test, after sending the actors their messages; a runner does the same
    /// every so often.
    /// </summary>
    public async Task<int> CatchUpAsync(IEventStore store, Func<TDatabase> open, CancellationToken cancel = default)
    {
        if (await StartAsync(open) is not { } readTo)
            return 0;
        var position = EventPosition.Before(readTo == DateTime.MinValue ? DateTime.MinValue : readTo - _options.Margin);
        var applied = 0;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            var batch = await store.ReadAfterAsync(Prefix, position, _options.Batch);
            if (batch.Count == 0)
                break;
            if (await ApplyAsync(store, open, batch) is not { } count)
                return applied;
            applied += count;
            position = batch[^1].Position;
            if (batch.Count < _options.Batch)
                break;
        }
        await using (var db = open())
        {
            await db.Set<ProjectionRow>().Where(p => p.Name == Name && p.Version == Version && !p.CaughtUp)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.CaughtUp, true), cancel);
        }
        return applied;
    }

    /// <summary>
    /// The projection's row, made if it's new and emptied for a new version: when its latest applied event was saved
    /// (MinValue for none), or null if a later version runs it now.
    /// </summary>
    private async Task<DateTime?> StartAsync(Func<TDatabase> open)
    {
        await using var db = open();
        var row = await Row(db);
        if (row.Version > Version)
            return null;
        if (row.Version < Version)
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await _clear(db);
            await db.Set<ProjectionStreamRow>().Where(s => s.Projection == Name).ExecuteDeleteAsync();
            (row.Version, row.ReadTo, row.CaughtUp) = (Version, null, false);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        return row.ReadTo ?? DateTime.MinValue;
    }

    /// <summary>The projection's row in <paramref name="db"/>, added if it isn't there (by another runner, if it adds it first).</summary>
    private async Task<ProjectionRow> Row(TDatabase db)
    {
        if (await db.Set<ProjectionRow>().FindAsync(Name) is { } row)
            return row;
        // Version 0: made by none yet, so the first run empties the tables, which also clears rows left from before.
        row = new ProjectionRow { Name = Name, Version = 0 };
        db.Add(row);
        try
        {
            await db.SaveChangesAsync();
            return row;
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return await db.Set<ProjectionRow>().FindAsync(Name) ?? throw new InvalidOperationException($"The projection {Name}'s row couldn't be made.");
        }
    }

    /// <summary>
    /// Applies <paramref name="batch"/>'s events not yet applied, in one transaction: how many, or null if a later
    /// version runs the projection now. Tried again if another runner applied some of them at once.
    /// </summary>
    private async Task<int?> ApplyAsync(IEventStore store, Func<TDatabase> open, IReadOnlyList<StoredEventAt> batch)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await TryApplyAsync(store, open, batch);
            }
            catch (DbUpdateException) when (attempt < 3)
            {
                // Another runner applied some of these first (its lease ran out as it worked): look again.
            }
        }
    }

    private async Task<int?> TryApplyAsync(IEventStore store, Func<TDatabase> open, IReadOnlyList<StoredEventAt> batch)
    {
        await using var db = open();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var row = await db.Set<ProjectionRow>().FindAsync(Name);
        if (row is null || row.Version != Version)
            return null;
        var names = batch.Select(e => e.Stream).Distinct().ToList();
        var streams = await db.Set<ProjectionStreamRow>().Where(s => s.Projection == Name && names.Contains(s.Stream)).ToDictionaryAsync(s => s.Stream);
        var count = 0;
        var latest = row.ReadTo ?? DateTime.MinValue;
        foreach (var saved in batch)
        {
            var done = streams.TryGetValue(saved.Stream, out var stream) ? stream.Applied : 0;
            if (saved.Version >= done)
            {
                // Usually just this event; if earlier ones of its stream aren't applied (saved before the look-back),
                // they're read from the stream, so none is skipped.
                IReadOnlyList<string> events = saved.Version == done
                    ? [saved.Json]
                    : [.. (await store.LoadAsync(saved.Stream, done)).Take(saved.Version - done + 1)];
                var key = saved.Stream[Prefix.Length..];
                foreach (var json in events)
                {
                    await _apply(db, key, _format.Read(json, saved.Stream));
                    await db.SaveChangesAsync();
                    count++;
                }
                if (stream is null)
                {
                    stream = new ProjectionStreamRow { Projection = Name, Stream = saved.Stream };
                    db.Add(stream);
                    streams[saved.Stream] = stream;
                }
                stream.Applied = done + events.Count;
            }
            if (saved.Saved > latest)
                latest = saved.Saved;
        }
        row.ReadTo = latest;
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return count;
    }

    /// <summary>Whether the view has caught up with the events since it was made, or last rebuilt: a readiness check can wait for it.</summary>
    public async Task<bool> IsCaughtUpAsync(TDatabase db) =>
        await db.Set<ProjectionRow>().AsNoTracking().AnyAsync(p => p.Name == Name && p.Version == Version && p.CaughtUp);

    /// <summary>
    /// Runs the projection until <paramref name="stop"/>: every so often (a second), catching up, while this runner
    /// holds its lease, so with several nodes one applies the events at a time. A failure is reported and tried again.
    /// </summary>
    public async Task RunAsync(IEventStore store, Func<TDatabase> open, CancellationToken stop)
    {
        var owner = $"{Environment.MachineName}/{PiperRouting.NewGuid():N}";
        var failing = false;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                if (await HoldAsync(open, owner))
                    await CatchUpAsync(store, open, stop);
                if (failing)
                    PiperDiagnostics.ProjectionRecovered(Name);
                failing = false;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                PiperDiagnostics.ProjectionFailed(Name, error, log: !failing);
                failing = true;
            }
            try
            {
                await PiperRuntime.Current.Delay(_options.Poll, stop);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        // Let another runner take it at once, rather than when the lease runs out.
        try
        {
            await using var db = open();
            await db.Set<ProjectionRow>().Where(p => p.Name == Name && p.Owner == owner)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Owner, (string?)null).SetProperty(p => p.LeaseUntil, (DateTime?)null));
        }
        catch (Exception)
        {
            // The lease runs out on its own.
        }
    }

    /// <summary>Takes or renews the lease, unless another runner holds it: whether this one holds it now.</summary>
    private async Task<bool> HoldAsync(Func<TDatabase> open, string owner)
    {
        await using var db = open();
        await Row(db);
        var now = PiperRuntime.Current.UtcNow;
        var until = now + _options.Held;
        return await db.Set<ProjectionRow>()
            .Where(p => p.Name == Name && (p.Owner == null || p.Owner == owner || p.LeaseUntil == null || p.LeaseUntil < now))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Owner, owner).SetProperty(p => p.LeaseUntil, until)) == 1;
    }
}
