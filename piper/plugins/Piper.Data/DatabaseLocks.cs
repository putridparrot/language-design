using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Piper.Runtime;

namespace Piper.Data;

/// <summary>
/// <see cref="IDistributedLocks"/> kept in a database the processes share: a row of the <c>PiperLocks</c> table for each
/// name (its holder, its token, and when its lease runs out), as cluster membership keeps its leases. Chosen by
/// configuration (<c>"Locks": { "Provider": "postgres", "Connection": "…" }</c>, or <c>sqlite</c>, <c>sqlserver</c>).
/// Each statement is one row's update, so two processes taking the same name at once can't both get it: the database
/// lets one update the row and the other finds it taken. A row stays once its lock is let go, keeping the token, so
/// the next holder's is larger. Leases are timed by the database's clock, the one the processes share; in a simulation,
/// by the simulated one.
/// </summary>
public sealed class DatabaseLocks : IDistributedLocks
{
    private readonly DbContextOptions _options;
    private readonly DatabaseClock _clock = new();

    private DatabaseLocks(DbContextOptions options) => _options = options;

    /// <summary>The locks kept in the database <paramref name="options"/> configure, with their table made if it isn't there.</summary>
    public static async Task<DatabaseLocks> OpenAsync(DbContextOptions options)
    {
        await using var db = new LocksDb(options);
        var creator = db.GetService<IRelationalDatabaseCreator>();
        await DatabaseEventStore.EnsureAsync(creator.ExistsAsync, () => creator.CreateAsync());
        await DatabaseEventStore.EnsureAsync(() => DatabaseEventStore.TableExists(db.Locks), () => creator.CreateTablesAsync());
        return new DatabaseLocks(options);
    }

    /// <summary>The same, made as a program starts (a provider chosen by configuration), not awaited.</summary>
    public static DatabaseLocks Open(DbContextOptions options) => OpenAsync(options).GetAwaiter().GetResult();

    /// <summary>Registers the event store's databases as providers of <see cref="IDistributedLocks"/> too, by the same names.</summary>
    public static void RegisterProviders()
    {
        foreach (var (name, package, extensions, method) in DatabaseEventStore.Databases)
            PiperProviders.Register<IDistributedLocks>(name, settings => Open(DatabaseEventStore.Options(name, package, extensions, method, settings)));
    }

    public async Task<long?> AcquireAsync(string name, string holder, TimeSpan lease)
    {
        var seconds = lease.TotalSeconds;
        var now = PiperRuntime.Current.UtcNow;
        await using var db = new LocksDb(_options);
        var row = db.Locks.Where(l => l.Name == name);
        // Free, or its lease run out: taken, with the next token.
        var taken = await OnClock(
            () => row.Where(l => l.Expires < DateTime.UtcNow)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.Holder, holder).SetProperty(l => l.Token, l => l.Token + 1)
                    .SetProperty(l => l.Expires, l => DateTime.UtcNow.AddSeconds(seconds))),
            () => row.Where(l => l.Expires < now)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.Holder, holder).SetProperty(l => l.Token, l => l.Token + 1)
                    .SetProperty(l => l.Expires, (now + lease)))) == 1;
        if (!taken)
        {
            if (await row.AnyAsync())
                return null;
            // Never taken before: its row, unless another process makes it first.
            db.Locks.Add(new LockRow { Name = name, Holder = holder, Token = 1, Expires = now + lease });
            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                return null;
            }
            await OnClock(
                () => row.Where(l => l.Holder == holder).ExecuteUpdateAsync(s => s.SetProperty(l => l.Expires, l => DateTime.UtcNow.AddSeconds(seconds))),
                () => Task.FromResult(0));
        }
        return await row.Where(l => l.Holder == holder).Select(l => (long?)l.Token).FirstOrDefaultAsync();
    }

    public async Task<bool> RenewAsync(string name, string holder, long token, TimeSpan lease)
    {
        var seconds = lease.TotalSeconds;
        var now = PiperRuntime.Current.UtcNow;
        await using var db = new LocksDb(_options);
        var mine = db.Locks.Where(l => l.Name == name && l.Holder == holder && l.Token == token);
        return await OnClock(
            () => mine.ExecuteUpdateAsync(s => s.SetProperty(l => l.Expires, l => DateTime.UtcNow.AddSeconds(seconds))),
            () => mine.ExecuteUpdateAsync(s => s.SetProperty(l => l.Expires, now + lease))) == 1;
    }

    public async Task ReleaseAsync(string name, string holder, long token)
    {
        await using var db = new LocksDb(_options);
        await db.Locks.Where(l => l.Name == name && l.Holder == holder && l.Token == token)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.Holder, (string?)null).SetProperty(l => l.Expires, DateTime.UnixEpoch));
    }

    /// <summary>The database's clock, or this process's if it can't be used; in a simulation, the simulated one.</summary>
    private Task<int> OnClock(Func<Task<int>> database, Func<Task<int>> local) =>
        PiperRuntime.Current.IsSimulated ? local() : _clock.Run(database, local);

    private sealed class LockRow
    {
        public string Name { get; set; } = "";
        public string? Holder { get; set; }
        public long Token { get; set; }
        public DateTime Expires { get; set; }
    }

    private sealed class LocksDb(DbContextOptions options) : DbContext(options)
    {
        public DbSet<LockRow> Locks => Set<LockRow>();

        protected override void OnModelCreating(ModelBuilder model)
        {
            var locks = model.Entity<LockRow>();
            locks.ToTable("PiperLocks");
            locks.HasKey(l => l.Name);
            locks.Property(l => l.Name).HasMaxLength(400);
            locks.Property(l => l.Holder).HasMaxLength(100);
        }
    }
}
