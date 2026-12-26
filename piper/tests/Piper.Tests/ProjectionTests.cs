using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Piper.Plugins;
using Piper.Text;

namespace Piper.Tests;

/// <summary>
/// Projections (Piper.Data's PiperProjection): a persisted actor's events applied to a view's tables, once each, in
/// order for each actor, rebuilt for a new version, through the memory store and a database's.
/// </summary>
[Collection("data plugin")]
public class ProjectionTests
{
    private static readonly Lazy<(ImmutableArray<IPiperPlugin> Plugins, ProgramReferences References)> Plugins = new(() =>
    {
        var (plugins, errors) = PluginLoader.Load(PluginsDirectory(),
            ["Piper.Plugins.Data/bin/plugin/Piper.Plugins.Data.dll", "Piper.Plugins.Actors/bin/plugin/Piper.Plugins.Actors.dll"]);
        Assert.Empty(errors);
        var packages = plugins.SelectMany(p => p.Packages).ToDictionary(p => p.Key, p => p.Value);
        packages["Microsoft.EntityFrameworkCore.Sqlite"] = "10.0.14";
        var (references, referenceErrors) = ProgramReferences.Resolve(
            Path.Combine(Path.GetTempPath(), "piper-projection-tests"), packages, [], [.. plugins.SelectMany(PluginLoader.References)]);
        Assert.Empty(referenceErrors);
        return (plugins, references);
    });

    private static readonly Lazy<(ImmutableArray<IPiperPlugin> Plugins, ProgramReferences References)> WithHosting = new(() =>
    {
        var (plugins, errors) = PluginLoader.Load(PluginsDirectory(),
            ["Piper.Plugins.Data/bin/plugin/Piper.Plugins.Data.dll", "Piper.Plugins.Actors/bin/plugin/Piper.Plugins.Actors.dll",
             "Piper.Plugins.Hosting/bin/plugin/Piper.Plugins.Hosting.dll"]);
        Assert.Empty(errors);
        var packages = plugins.SelectMany(p => p.Packages).ToDictionary(p => p.Key, p => p.Value);
        packages["Microsoft.EntityFrameworkCore.Sqlite"] = "10.0.14";
        var (references, referenceErrors) = ProgramReferences.Resolve(
            Path.Combine(Path.GetTempPath(), "piper-projection-host-tests"), packages, [], [.. plugins.SelectMany(PluginLoader.References)]);
        Assert.Empty(referenceErrors);
        return (plugins, references);
    });

    private static string PluginsDirectory([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "plugins"));

    /// <summary>The actor, the view, and the projection, made by hand as the declaration (to come) would make it.</summary>
    private const string Stock = """
        using System;
        using System.Linq;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.EntityFrameworkCore;
        using Piper.Runtime;
        using Piper.Data;

        actor Product(sku: string) persisted by sku {
            mut onHand = 0;
            event Received(quantity: int) { onHand += quantity; }
            event Sold(quantity: int) { onHand -= quantity; }
            on Receive(quantity: int) => int { emit Received(quantity); onHand }
            on Sell(quantity: int) => int { emit Sold(quantity); onHand }
        }

        record Level(sku: string, onHand: int);

        database Views {
            table Levels: Level key sku;
            projections;
        }

        async fn Change(db: Views, sku: string, by: int) {
            let found = await db.Levels.Where(l => l.sku == sku).FirstOrDefaultAsync();
            if found is Some(level) {
                db.Entry(level).CurrentValues.SetValues(Level(sku, level.onHand + by));
            } else {
                db.Levels.Add(Level(sku, by));
            }
        }

        fn StockLevels(version: int) => PiperProjection<ProductEvent, Views> = PiperProjection<ProductEvent, Views>(
            "StockLevels", version, "Product", ProductEvent.Format(),
            async (db: Views, sku: string, e: ProductEvent) => {
                match e {
                    ProductEvent.Received(quantity) => await Change(db, sku, quantity),
                    ProductEvent.Sold(quantity) => await Change(db, sku, -quantity),
                }
            },
            async (db: Views) => { await db.Levels.ExecuteDeleteAsync(); });

        fn Levels(open: () => Views) => string {
            using let db = open();
            string.Join(", ", db.Levels.OrderBy(l => l.sku).ToList().Select(l => $"{l.sku} {l.onHand}"))
        }

        /// The memory store, but the first two events of Product/late seem saved an hour ago: before the look-back of
        /// a projection that has read later ones, as an event whose save committed very late would be.
        class Late(inner: MemoryEventStore): IEventStore {
            fn LoadAsync(stream: string) => Task<System.Collections.Generic.IReadOnlyList<string>> = inner.LoadAsync(stream);
            fn AppendAsync(stream: string, expected: int, events: System.Collections.Generic.IReadOnlyList<string>) => Task = inner.AppendAsync(stream, expected, events);
            async fn ReadAfterAsync(prefix: string, after: EventPosition, max: int) => Task<System.Collections.Generic.IReadOnlyList<StoredEventAt>> {
                let all = await inner.ReadAfterAsync(prefix, EventPosition.Before(DateTime.MinValue), 100000);
                let moved = all.Select(e => if e.Stream == "Product/late" && e.Version < 2 { StoredEventAt(e.Stream, e.Version, e.Json, e.Saved.AddHours(-1)) } else { e })
                    .OrderBy(e => e.Position).Where(e => e.Position.CompareTo(after) > 0).Take(max).ToList();
                moved
            }
        }

        async fn Scenario(store: IEventStore, open: () => Views) {
            let tea = Product.Spawn(store, "tea");
            let coffee = Product.Spawn(store, "coffee");
            await tea.Receive(10);
            await tea.Sell(3);
            await coffee.Receive(5);

            let v1 = StockLevels(1);
            PrintLine($"{await v1.CatchUpAsync(store, open)} {Levels(open)}");
            using let db = open();
            PrintLine(await v1.IsCaughtUpAsync(db));
            PrintLine($"{await v1.CatchUpAsync(store, open)} applied again");
            await tea.Sell(2);
            PrintLine($"{await v1.CatchUpAsync(store, open)} {Levels(open)}");

            // A new version empties the view and reads every event again; the old one then applies nothing.
            let v2 = StockLevels(2);
            PrintLine($"{await v2.CatchUpAsync(store, open)} {Levels(open)}");
            await coffee.Sell(1);
            PrintLine($"{await v1.CatchUpAsync(store, open)} {await v1.IsCaughtUpAsync(db)} {await v2.CatchUpAsync(store, open)} {Levels(open)}");
        }
        """;

    private static string Run(string main, string program = Stock, bool hosting = false)
    {
        var path = Path.Combine(Path.GetTempPath(), $"piper-projection-{Guid.NewGuid():N}.db");
        var (plugins, references) = hosting ? WithHosting.Value : Plugins.Value;
        try
        {
            var result = Compilation.Compile([new SourceText(program + main.Replace("$PATH", path.Replace("\\", "/")), "main.piper")],
                new CompilationOptions { Plugins = plugins, References = references });
            Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
            var run = Runner.Run(result.Files, references: result.References);
            Assert.True(run.Success, string.Join("\n", run.Errors));
            return run.Output.ReplaceLineEndings("\n");
        }
        finally
        {
            foreach (var file in new[] { path, path + "-events" })
            {
                if (File.Exists(file))
                    File.Delete(file);
            }
        }
    }

    private const string Expected =
        "3 coffee 5, tea 7\nTrue\n0 applied again\n1 coffee 5, tea 5\n4 coffee 5, tea 5\n0 False 1 coffee 4, tea 5\n";

    [Fact]
    public void A_projection_applies_each_event_once_and_rebuilds_for_a_new_version()
    {
        var output = Run("""

            async fn Main() {
                let options = DbContextOptionsBuilder<Views>().UseSqlite("Data Source=$PATH;Pooling=False").Options;
                fn Open() => Views = Views(options);
                using let db = Open();
                db.Database.EnsureCreated();
                await Scenario(MemoryEventStore(), Open);
            }
            """);
        Assert.Equal(Expected, output);
    }

    [Fact]
    public void A_projection_reads_a_database_event_store_the_same()
    {
        var output = Run("""

            async fn Main() {
                let options = DbContextOptionsBuilder<Views>().UseSqlite("Data Source=$PATH;Pooling=False").Options;
                fn Open() => Views = Views(options);
                using let db = Open();
                db.Database.EnsureCreated();
                let store = await DatabaseEventStore.OpenAsync(DbContextOptionsBuilder().UseSqlite("Data Source=$PATH-events;Pooling=False").Options);
                await Scenario(store, Open);
            }
            """);
        Assert.Equal(Expected, output);
    }

    [Fact]
    public void An_event_saved_before_the_look_back_is_found_through_its_stream()
    {
        var output = Run("""

            async fn Main() {
                let options = DbContextOptionsBuilder<Views>().UseSqlite("Data Source=$PATH;Pooling=False").Options;
                fn Open() => Views = Views(options);
                using let db = Open();
                db.Database.EnsureCreated();
                let store = Late(MemoryEventStore());
                let levels = StockLevels(1);
                await Product.Spawn(store, "tea").Receive(1);
                PrintLine($"{await levels.CatchUpAsync(store, Open)} {Levels(Open)}");
                let late = Product.Spawn(store, "late");
                await late.Receive(4);
                await late.Receive(1);
                await late.Sell(2);
                // Only the third of late's events is read (the first two seem an hour old); the first two come through its stream.
                PrintLine($"{await levels.CatchUpAsync(store, Open)} {Levels(Open)}");
            }
            """);
        Assert.Equal("1 tea 1\n3 late 3, tea 1\n", output);
    }

    /// <summary>The declaration: its handlers by event, `key` typed as the actor's identity, an event ignored.</summary>
    private const string Declared = """
        using System;
        using System.Linq;
        using System.Threading.Tasks;
        using Microsoft.EntityFrameworkCore;
        using Piper.Runtime;

        newtype Sku = string;

        actor Product(sku: Sku) persisted by sku {
            mut onHand = 0;
            mut counted = 0;
            event Received(quantity: int) { onHand += quantity; }
            event Sold(quantity: int, price: decimal) { onHand -= quantity; }
            event Counted() { counted += 1; }
            on Receive(quantity: int) => int { emit Received(quantity); onHand }
            on Sell(quantity: int) => int { emit Sold(quantity, 2.5m); onHand }
            on Count() => int { emit Counted(); counted }
        }

        record Level(sku: Sku, onHand: int);
        record Sale(id: int, sku: Sku, total: decimal);
        record Note(id: int, text: string);

        database Views {
            table Levels: Level key sku;
            table Sales: Sale key id;
            table Notes: Note key id;
            projections;
        }

        async fn Change(db: Views, sku: Sku, by: int) {
            let found = await db.Levels.Where(l => l.sku == sku).FirstOrDefaultAsync();
            if found is Some(level) {
                db.Entry(level).CurrentValues.SetValues(Level(sku, level.onHand + by));
            } else {
                db.Levels.Add(Level(sku, by));
            }
        }

        fn Levels(open: () => Views) => string {
            using let db = open();
            string.Join(", ", db.Levels.OrderBy(l => l.sku).ToList().Select(l => $"{l.sku} {l.onHand}"))
        }

        """;

    private const string Hosted = """
        using Microsoft.Extensions.Configuration;
        using Microsoft.Extensions.DependencyInjection;
        using Microsoft.Extensions.Hosting;

        """ + Declared;

    [Fact]
    public void A_projection_declaration_keeps_its_view()
    {
        var output = Run("""
            projection StockLevels from Product into Views(Levels, Sales) {
                on Received(quantity) { await Change(db, key, quantity); }
                on Sold(quantity, price) {
                    await Change(db, key, -quantity);
                    db.Sales.Add(Sale(0, key, price * quantity));
                }
                ignore Counted;
            }

            async fn Main() {
                let options = DbContextOptionsBuilder<Views>().UseSqlite("Data Source=$PATH;Pooling=False").Options;
                fn Open() => Views = Views(options);
                using let db = Open();
                db.Database.EnsureCreated();
                let store = MemoryEventStore();
                let tea = Product.Spawn(store, Sku("tea"));
                await tea.Receive(10);
                await tea.Sell(4);
                await tea.Count();
                await Product.Spawn(store, Sku("coffee")).Receive(3);
                PrintLine($"{await StockLevels.IsCaughtUp(db)} {await StockLevels.CatchUp(store, Open)} {await StockLevels.IsCaughtUp(db)}");
                PrintLine(Levels(Open));
                PrintLine(string.Join(", ", db.Sales.ToList().Select(s => $"{s.sku} {s.total}")));
            }
            """, Declared);
        Assert.Equal("False 4 True\ncoffee 3, tea 6\ntea 10.0\n", output);
    }

    /// <summary>A host's `projections` clause runs each projection while it runs, into the database its clause makes.</summary>
    [Fact]
    public void A_host_runs_its_projections()
    {
        var output = Run("""
            projection StockLevels from Product into Views(Levels) {
                on Received(quantity) { await Change(db, key, quantity); }
                on Sold(quantity, _) { await Change(db, key, -quantity); }
                ignore Counted;
            }

            fn Settings(configuration: IConfigurationBuilder) => IConfigurationBuilder =
                configuration.AddJsonStream(System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(
                    "{ \"Database\": { \"Provider\": \"sqlite\", \"Connection\": \"Data Source=$PATH;Pooling=False\" } }")));

            host Node {
                logging off;
                sources (configuration: IConfigurationBuilder) => Settings(configuration);
                provider store: IEventStore from "Events";
                database views: Views from "Database";
                projections StockLevels from store into views every 20 milliseconds;
            }

            async fn Main() {
                let options = DbContextOptionsBuilder<Views>().UseSqlite("Data Source=$PATH;Pooling=False").Options;
                fn Open() => Views = Views(options);
                {
                    using let db = Open();
                    db.Database.EnsureCreated();
                }
                let node = Node();
                await node.StartAsync();
                let tea = Product.Spawn(node.Services.GetRequiredService<IEventStore>(), Sku("tea"));
                await tea.Receive(10);
                await tea.Sell(3);
                mut waited = 0;
                while Levels(Open) != "tea 7" && waited < 1500 {
                    await Task.Delay(20);
                    waited += 1;
                }
                await node.StopAsync();
                PrintLine(Levels(Open));
            }
            """, Hosted, hosting: true);
        Assert.Equal("tea 7\n", output);
    }

    /// <summary>A handler taking a lock (here through a function it calls) would hold up the events after it, for nothing.</summary>
    [Fact]
    public void A_projection_handler_taking_a_lock_is_an_error()
    {
        var program = Declared + """
            async fn Guard(sku: Sku) => Task<bool> {
                let locks: IDistributedLocks = MemoryDistributedLocks();
                await locks.TryLock($"{sku}", 30s) is Some(_)
            }

            projection StockLevels from Product into Views(Levels) {
                on Received(quantity) { if await Guard(key) { await Change(db, key, quantity); } }
                ignore Sold, Counted;
            }

            fn Main() {}
            """;
        var result = Compilation.Compile([new SourceText(program, "main.piper")],
            new CompilationOptions { Plugins = Plugins.Value.Plugins, References = Plugins.Value.References });
        var error = Assert.Single(result.Diagnostics, d => d.Code == "PIP0513");
        Assert.StartsWith("locks.TryLock(", program[error.Span.Start..]);
        Assert.Contains("taking a lock waits on other processes", error.Message);
    }

    /// <summary>A view's row can be there before the one it refers to, whichever end of the foreign key the projection writes.</summary>
    [Theory]
    [InlineData("Levels")]
    [InlineData("Shelves")]
    public void A_table_a_projection_writes_cant_be_in_a_foreign_key(string table)
    {
        var program = Declared.Replace("table Levels: Level key sku;", "table Levels: Level key sku foreign key sku references Shelves;\n    table Shelves: Shelf key sku;") + $$"""
            record Shelf(sku: string);
            projection Stocked from Product into Views({{table}}) { ignore Received, Sold, Counted; }
            fn Main() {}
            """;
        var result = Compilation.Compile([new SourceText(program, "main.piper")],
            new CompilationOptions { Plugins = Plugins.Value.Plugins, References = Plugins.Value.References });
        Assert.Contains(result.Diagnostics, d => d.Message.Contains($"Stocked writes {table}, which can't be in a foreign key ('Levels' refers to 'Shelves')"));
    }

    /// <summary>One actor can take what another gave up, and have its events applied first.</summary>
    [Fact]
    public void A_table_a_projection_writes_cant_have_a_unique()
    {
        var program = Declared.Replace("table Levels: Level key sku;", "table Levels: Level key sku unique quantity;") + """
            projection Stocked from Product into Views(Levels) { ignore Received, Sold, Counted; }
            fn Main() {}
            """;
        var result = Compilation.Compile([new SourceText(program, "main.piper")],
            new CompilationOptions { Plugins = Plugins.Value.Plugins, References = Plugins.Value.References });
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Stocked writes Levels, which can't have a 'unique' ('quantity')"));
    }

    /// <summary>Only the projection changes its rows, and a rebuild makes them again.</summary>
    [Fact]
    public void A_table_a_projection_writes_cant_have_a_version()
    {
        var program = Declared.Replace("table Levels: Level key sku;", "table Levels: Level key sku version quantity;") + """
            projection Stocked from Product into Views(Levels) { ignore Received, Sold, Counted; }
            fn Main() {}
            """;
        var result = Compilation.Compile([new SourceText(program, "main.piper")],
            new CompilationOptions { Plugins = Plugins.Value.Plugins, References = Plugins.Value.References });
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("Stocked writes Levels, which can't have a 'version' ('quantity')"));
    }

    [Fact]
    public void A_projection_is_checked_against_its_actor_and_database()
    {
        var program = Declared.Replace("projections;", "") + """
            actor Clock(id: string) { on Tick() { } }

            projection Careless from Product into Views(Levels, Missing) {
                on Received(quantity) {
                    await Change(db, key, quantity);
                    db.Notes.Add(Note(0, $"{DateTime.UtcNow}"));
                }
                on Returned(quantity) { }
                ignore Gone;
            }

            projection Timeless from Clock into Views(Notes) {
                ignore Tick;
            }

            fn Main() {}
            """;
        var result = Compilation.Compile([new SourceText(program, "main.piper")],
            new CompilationOptions { Plugins = Plugins.Value.Plugins, References = Plugins.Value.References });
        var messages = result.Diagnostics.Select(d => $"{d.Code} {d.Message}").ToList();
        string Find(string text) => Assert.Single(messages, m => m.Contains(text));

        Find("Careless doesn't say what it does with Product's events Sold and Counted: handle each (`on Sold(…) { … }`), or name it in `ignore Sold;`");
        Find("Product has no event Returned: its events are Received, Sold, Counted.");
        Find("Product has no event Gone");
        Find("Views has no table Missing.");
        Find("Careless keeps how far it has read in Views, which needs Piper's tables for it: add `projections;` to `database Views`.");
        Find("Careless uses only its own tables (Levels, Missing): a rebuild empties and makes those again, but Notes would keep");
        Assert.StartsWith("PIP0513 Careless must do the same every time its view is rebuilt, but it reads the clock", Find("reads the clock"));
        Find("Timeless reads Clock's events, but Clock isn't a persisted actor");
    }

    [Fact]
    public void Runners_on_several_nodes_apply_each_event_once()
    {
        var output = Run("""

            async fn Main() {
                let options = DbContextOptionsBuilder<Views>().UseSqlite("Data Source=$PATH;Pooling=False").Options;
                fn Open() => Views = Views(options);
                using let db = Open();
                db.Database.EnsureCreated();
                let store = MemoryEventStore();
                let fast = ProjectionOptions(Every: TimeSpan.FromMilliseconds(20));
                fn Runner() => PiperProjection<ProductEvent, Views> = PiperProjection<ProductEvent, Views>(
                    "StockLevels", 1, "Product", ProductEvent.Format(),
                    async (db: Views, sku: string, e: ProductEvent) => {
                        match e {
                            ProductEvent.Received(quantity) => await Change(db, sku, quantity),
                            ProductEvent.Sold(quantity) => await Change(db, sku, -quantity),
                        }
                    },
                    async (db: Views) => { await db.Levels.ExecuteDeleteAsync(); }, fast);
                using let stop = CancellationTokenSource();
                let first = Runner().RunAsync(store, Open, stop.Token);
                let second = Runner().RunAsync(store, Open, stop.Token);
                let tea = Product.Spawn(store, "tea");
                for i in 0..<20 {
                    await tea.Receive(1);
                }
                mut waited = 0;
                while Levels(Open) != "tea 20" && waited < 1200 {
                    await Task.Delay(25);
                    waited += 1;
                }
                await Task.Delay(200);
                stop.Cancel();
                await Task.WhenAll(first, second);
                PrintLine(Levels(Open));
            }
            """);
        Assert.Equal("tea 20\n", output);
    }
}
