using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Piper.Plugins;
using Piper.Text;
using Xunit.Abstractions;

namespace Piper.Tests;

/// <summary>
/// PostgreSQL (postgres:17-alpine) and SQL Server (mcr.microsoft.com/mssql/server:2022-latest) for the tests, each in a
/// container on a free port, started when a test first asks for it and removed when they're done. With no Docker (or
/// no image), a server's connection is null and its tests say they didn't run. <c>PIPER_POSTGRES</c> and
/// <c>PIPER_SQLSERVER</c> name servers to use instead (a connection string without a database, which the tests add).
/// </summary>
public sealed class DatabaseServers : IDisposable
{
    private const string SqlServerPassword = "Piper_tests_1";
    private readonly List<string> _containers = [];
    private readonly Lazy<string?> _postgres;
    private readonly Lazy<string?> _sqlServer;

    public DatabaseServers()
    {
        _postgres = new(() => Environment.GetEnvironmentVariable("PIPER_POSTGRES") is { Length: > 0 } given ? given : Start(
            "-e POSTGRES_PASSWORD=piper postgres:17-alpine", 5432,
            id => Docker($"exec {id} pg_isready -h 127.0.0.1 -U postgres").Ok,
            port => $"Host=127.0.0.1;Port={port};Username=postgres;Password=piper;Pooling=false"));
        _sqlServer = new(() => Environment.GetEnvironmentVariable("PIPER_SQLSERVER") is { Length: > 0 } given ? given : Start(
            $"-e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD={SqlServerPassword} mcr.microsoft.com/mssql/server:2022-latest", 1433,
            id => Docker($"exec {id} /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -P {SqlServerPassword} -Q \"SELECT 1\"").Ok,
            port => $"Server=127.0.0.1,{port};User Id=sa;Password={SqlServerPassword};TrustServerCertificate=True;Encrypt=False;Pooling=false"));
    }

    /// <summary>A connection string for <paramref name="provider"/>'s server (postgres or sqlserver), without a database; null if there's none.</summary>
    public string? Server(string provider) => provider == "postgres" ? _postgres.Value : _sqlServer.Value;

    private string? Start(string arguments, int port, Func<string, bool> ready, Func<int, string> connection)
    {
        try
        {
            var (started, id) = Docker($"run -d --rm -p 127.0.0.1::{port} {arguments}");
            if (!started)
                return null;
            var container = id.Trim();
            lock (_containers)
                _containers.Add(container);
            var (_, mapping) = Docker($"port {container} {port}");
            var mapped = int.Parse(mapping.Trim().Split('\n')[0].Split(':')[^1]);
            var deadline = DateTime.UtcNow.AddSeconds(120);
            while (!ready(container))
            {
                if (DateTime.UtcNow > deadline)
                    return null;
                Thread.Sleep(1000);
            }
            return connection(mapped);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static (bool Ok, string Output) Docker(string arguments)
    {
        var start = new ProcessStartInfo("docker", arguments) { RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode == 0, output);
    }

    public void Dispose()
    {
        foreach (var container in _containers)
            Docker($"rm -f {container}");
    }
}

[CollectionDefinition("database servers")]
public sealed class DatabaseServersCollection : ICollectionFixture<DatabaseServers>;

/// <summary>
/// Migrations on PostgreSQL and SQL Server, as <see cref="MigrationTests"/> checks them on SQLite: each provider's
/// scripts, applied in turn, make the schema EnsureCreated does; the baseline on a database EnsureCreated made makes
/// only what's missing; and programs migrating at once (pods starting together) apply each migration once, under the
/// database's lock.
/// </summary>
[Collection("database servers")]
public class DatabaseServerTests(DatabaseServers servers, ITestOutputHelper output)
{
    private static readonly Lazy<(ImmutableArray<IPiperPlugin> Plugins, ProgramReferences References)> Plugins = new(() =>
    {
        var (plugins, errors) = PluginLoader.Load(PluginsDirectory(), ["Piper.Plugins.Data/bin/plugin/Piper.Plugins.Data.dll"]);
        Assert.Empty(errors);
        var packages = plugins.SelectMany(p => p.Packages).ToDictionary(p => p.Key, p => p.Value);
        // SQLite's too, though these tests don't use it: a program registers its databases as providers by name, in
        // Piper.Runtime's one registry, which the tests' programs share as they run in one process. Without it, a
        // test asking for "sqlite" just after one of these registered would get theirs, which can't find SQLite.
        packages["Microsoft.EntityFrameworkCore.Sqlite"] = "10.0.14";
        packages["Microsoft.EntityFrameworkCore.SqlServer"] = "10.0.14";
        packages["Npgsql.EntityFrameworkCore.PostgreSQL"] = "10.0.3";
        var (references, referenceErrors) = ProgramReferences.Resolve(
            Path.Combine(Path.GetTempPath(), "piper-database-server-tests"), packages, [], [.. plugins.SelectMany(PluginLoader.References)]);
        Assert.Empty(referenceErrors);
        return (plugins, references);
    });

    private static string PluginsDirectory([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "plugins"));

    /// <summary>A folder of its own for a test's program, its shape and its migrations.</summary>
    private sealed class Folder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "piper-migrations", Guid.NewGuid().ToString("N"));

        public Folder() => Directory.CreateDirectory(Path);

        public DeclaredDatabase Database => new("Shop", System.IO.Path.Combine(Path, "Shop.schema.json"));

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static CompilationResult Compile(Folder folder, string source)
    {
        var path = System.IO.Path.Combine(folder.Path, "shop.piper");
        File.WriteAllText(path, source);
        var result = Compilation.Compile([new SourceText(source, path)],
            new CompilationOptions { Plugins = Plugins.Value.Plugins, References = Plugins.Value.References, WireShapes = WireShapeMode.Record });
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        return result;
    }

    /// <summary>Compiles the program's shape and writes its next migration, for every provider.</summary>
    private static void Migration(Folder folder, string source)
    {
        Compile(folder, source);
        var written = DatabaseMigrations.Write(Plugins.Value.References, folder.Database);
        Assert.Contains(written.Files, f => f.EndsWith(".sql") && f.Contains("postgres"));
        Assert.Contains(written.Files, f => f.EndsWith(".sql") && f.Contains("sqlserver"));
    }

    private static string Run(CompilationResult result)
    {
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors) + "\n" + run.Output);
        return run.Output.ReplaceLineEndings("\n");
    }

    /// <summary>The server for <paramref name="provider"/>, or null (and why the test didn't run) if there isn't one.</summary>
    private string? Server(string provider)
    {
        var server = servers.Server(provider);
        if (server is null)
            output.WriteLine($"Not run: no {provider} server (no Docker, or no image; or set PIPER_{provider.ToUpperInvariant()}).");
        return server;
    }

    private static string Database() => $"piper_{Guid.NewGuid():N}"[..20];

    private const string Prelude = """
        using System;
        using System.Linq;
        using System.Threading.Tasks;
        using Microsoft.EntityFrameworkCore;

        newtype OrderId = int;
        enum Status { Placed, Shipped }

        """;

    private const string Order = "id: OrderId, customer: string, total: decimal, status: Status, note: string?, placed: DateTime";

    private static string Shop(string order, string tables, string main = "fn Main() { }") =>
        Prelude + $"record Order({order});\nrecord Customer(id: int, name: string, email: string?);\n\ndatabase Shop {{\n    {tables}\n}}\n\n{main}\n";

    /// <summary>Each table's columns (type, length, nullable, identity) and each index's columns, whether it's unique and its filter, as the server describes them, outside PiperMigrations.</summary>
    private static string SchemaQuery(string provider) => provider == "postgres"
        ? """
          "SELECT c.table_name || '.' || c.column_name || ' ' || c.data_type || ' ' || coalesce(c.character_maximum_length::text, '') || ' ' || c.is_nullable || ' ' || c.is_identity AS \"Value\" FROM information_schema.columns c WHERE c.table_schema = current_schema() AND c.table_name <> 'PiperMigrations' UNION ALL SELECT tablename || ' ' || indexdef FROM pg_indexes WHERE schemaname = current_schema() AND tablename <> 'PiperMigrations' ORDER BY 1"
          """
        : """
          "SELECT t.name + '.' + c.name + ' ' + ty.name + ' ' + CAST(c.max_length AS varchar) + ' ' + CAST(c.is_nullable AS varchar) + ' ' + CAST(c.is_identity AS varchar) AS Value FROM sys.columns c JOIN sys.tables t ON c.object_id = t.object_id JOIN sys.types ty ON c.user_type_id = ty.user_type_id WHERE t.name <> 'PiperMigrations' UNION ALL SELECT t.name + '.' + i.name + ' ' + STRING_AGG(col.name, ',') WITHIN GROUP (ORDER BY ic.key_ordinal) + ' ' + CAST(i.is_unique AS varchar) + ' ' + COALESCE(i.filter_definition, '') COLLATE DATABASE_DEFAULT FROM sys.indexes i JOIN sys.tables t ON i.object_id = t.object_id JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id JOIN sys.columns col ON col.object_id = ic.object_id AND col.column_id = ic.column_id WHERE i.name IS NOT NULL AND t.name <> 'PiperMigrations' GROUP BY t.name, i.name, i.is_unique, i.filter_definition ORDER BY 1"
          """;

    private static string Open(string provider, string server) => $$"""
        fn Open(database: string) => Shop = Piper.Data.PiperDatabase.Factory<Shop>("{{provider}}", "{{server}};Database=" + database)();

        fn Schema(db: Shop) => string = string.Join("\n", db.Database.SqlQueryRaw<string>({{SchemaQuery(provider)}}).ToList());

        """;

    [Fact]
    public void A_packages_assembly_for_this_platform_is_the_one_referenced()
    {
        // SqlClient's lib/ assembly only throws PlatformNotSupportedException; runtimes/win (or unix)/lib has the real one.
        var sqlClient = Assert.Single(Plugins.Value.References.Assemblies, a => Path.GetFileName(a) == "Microsoft.Data.SqlClient.dll");
        var os = OperatingSystem.IsWindows() ? "win" : "unix";
        Assert.Contains($"{Path.DirectorySeparatorChar}runtimes{Path.DirectorySeparatorChar}{os}{Path.DirectorySeparatorChar}lib{Path.DirectorySeparatorChar}", sqlClient);
    }

    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public void Every_migration_in_turn_makes_the_schema_EnsureCreated_does(string provider)
    {
        if (Server(provider) is not { } server)
            return;
        using var folder = new Folder();
        var migrated = Database();
        const string first = "table Orders: Order key id index customer;\n    outbox;";
        Migration(folder, Shop(Order, first));
        // The first applied the CLI's way, before the others were written, as a deploy would.
        Assert.Equal(["Applied 0001-baseline"],
            DatabaseMigrations.Apply(Plugins.Value.References, folder.Database, provider, $"{server};Database={migrated}"));

        Migration(folder, Shop(Order + ", region: string?", "table Orders: Order key id index customer index region;\n    outbox;"));
        const string tables = "table Orders: Order key id index customer index region;\n    table Customers: Customer key id index email;\n    outbox;\n    idempotency;";
        Migration(folder, Shop(Order + ", region: string?", tables));

        var result = Compile(folder, Shop(Order + ", region: string?", tables, Open(provider, server) + $$"""
            fn Main() {
                using let migrated = Open("{{migrated}}");
                PrintLine(string.Join(", ", migrated.Migrate()));
                PrintLine(migrated.Migrate().Count);
                using let created = Open("{{Database()}}");
                created.Database.EnsureCreated();
                PrintLine(Schema(migrated) == Schema(created));
                if Schema(migrated) != Schema(created) {
                    PrintLine(Schema(migrated));
                    PrintLine("----");
                    PrintLine(Schema(created));
                }
                PrintLine(Schema(migrated).Contains("Orders.region"));
                migrated.Orders.Add(Order(OrderId(0), "ann", 12.5m, Status.Placed, None, DateTime.UtcNow, Some("eu")));
                migrated.SaveChanges();
                PrintLine(migrated.Orders.Single().id);
            }
            """));
        Assert.Equal("0002-orders-region-and-more, 0003-customers-and-more\n0\nTrue\nTrue\n1\n", Run(result));
    }

    private static string ForeignKeysQuery(string provider) => provider == "postgres"
        ? "SELECT conrelid::regclass::text || ' ' || conname || ' ' || pg_get_constraintdef(oid) AS \\\"Value\\\" FROM pg_constraint WHERE contype = 'f' ORDER BY 1"
        : "SELECT OBJECT_NAME(parent_object_id) + ' ' + name + ' ' + OBJECT_NAME(referenced_object_id) + ' ' + delete_referential_action_desc COLLATE DATABASE_DEFAULT AS Value FROM sys.foreign_keys ORDER BY 1";

    /// <summary>
    /// Foreign keys, one made with its table and one added to a table there already (refused while a row refers to
    /// nothing, and the migration rolled back), are those EnsureCreated makes, and refuse and remove rows as they say.
    /// </summary>
    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public void Foreign_keys_are_the_servers_own(string provider)
    {
        if (Server(provider) is not { } server)
            return;
        using var folder = new Folder();
        static string Program(string orders, string main = "fn Main() { }") => Prelude + $$"""
            record Customer(id: string, name: string);
            record Order(id: OrderId, customerId: string);
            record Line(orderId: OrderId, number: int);
            database Shop {
                table Customers: Customer key id;
                table Orders: Order key id{{orders}};
                table Lines: Line key (orderId, number) foreign key orderId references Orders on delete cascade;
            }

            {{main}}
            """;
        const string toCustomers = " foreign key customerId references Customers";
        Migration(folder, Program(""));
        var path = System.IO.Path.Combine(folder.Path, "shop.piper");
        var accepted = Compilation.Compile([new SourceText(Program(toCustomers), path)],
            new CompilationOptions { Plugins = Plugins.Value.Plugins, References = Plugins.Value.References, WireShapes = WireShapeMode.AcceptBreaking });
        Assert.True(accepted.Success, string.Join("\n", accepted.FormattedDiagnostics));
        Migration(folder, Program(toCustomers));

        var result = Compile(folder, Program(toCustomers, Open(provider, server) + $$"""
            fn ForeignKeys(db: Shop) => string = string.Join("\n", db.Database.SqlQueryRaw<string>("{{ForeignKeysQuery(provider)}}").ToList());

            fn Try(db: Shop, what: string, change: Action<Shop>) {
                change(db);
                try { let _ = db.SaveChanges(); PrintLine($"{what}: saved"); } catch (e: DbUpdateException) { PrintLine($"{what}: refused"); }
                db.ChangeTracker.Clear();
            }

            fn Main() {
                using let db = Open("{{Database()}}");
                PrintLine(string.Join(", ", Piper.Data.PiperMigrations.Migrate(db, db.Migrations.Where(m => m.Number == 1))));
                let _ = db.Database.ExecuteSqlRaw("INSERT INTO \"Orders\" (\"customerId\") VALUES ('nobody')");
                try { PrintLine(string.Join(", ", db.Migrate())); } catch (e: InvalidOperationException) { PrintLine($"rolled back: {e.Message.Contains("FK_Orders_Customers_customerId")}"); }
                let _ = db.Database.ExecuteSqlRaw("DELETE FROM \"Orders\"");
                PrintLine(string.Join(", ", db.Migrate()));

                using let created = Open("{{Database()}}");
                let _ = created.Database.EnsureCreated();
                PrintLine(ForeignKeys(db) == ForeignKeys(created) && Schema(db) == Schema(created));
                PrintLine(ForeignKeys(db).Split("\n").Length);

                Try(db, "an order by nobody", db => { db.Orders.Add(Order(OrderId(0), "nobody")); });
                Try(db, "an order and its customer", db => { db.Orders.Add(Order(OrderId(0), "ann")); db.Customers.Add(Customer("ann", "Ann")); });
                let id = db.Orders.Single().id;
                Try(db, "its line", db => { db.Lines.Add(Line(id, 1)); });
                Try(db, "remove the customer", db => { db.Customers.Remove(db.Customers.Single()); });
                Try(db, "remove the order", db => { db.Orders.Remove(db.Orders.Single()); });
                PrintLine(db.Lines.Count());
            }
            """));
        Assert.Equal("0001-baseline\nrolled back: True\n0002-orders-foreign-keys\nTrue\n2\nan order by nobody: refused\nan order and its customer: saved\n" +
                     "its line: saved\nremove the customer: refused\nremove the order: saved\n0\n", Run(result));
    }

    /// <summary>
    /// Optional foreign keys, which Piper.Data adds as EnsureCreated makes the tables: migrated to and created alike, one
    /// declared before the table it refers to, one with a name too long for PostgreSQL; and joined by in a query.
    /// </summary>
    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public void Optional_foreign_keys_are_the_servers_own(string provider)
    {
        if (Server(provider) is not { } server)
            return;
        using var folder = new Folder();
        static string Program(string main = "fn Main() { }") => Prelude + $$"""
            newtype CustomerId = int;
            record Customer(id: CustomerId, name: string);
            record Order(id: OrderId, customerId: CustomerId?, replacesId: OrderId?, theCustomerWhoRecommendedThisOrderToItsCustomerId: CustomerId?);
            database Shop {
                table Orders: Order key id foreign key customerId references Customers on delete set null
                    foreign key replacesId references Orders
                    foreign key theCustomerWhoRecommendedThisOrderToItsCustomerId references Customers;
                table Customers: Customer key id;
            }

            {{main}}
            """;
        Migration(folder, Program());
        var result = Compile(folder, Program(Open(provider, server) + $$"""
            fn ForeignKeys(db: Shop) => string = string.Join("\n", db.Database.SqlQueryRaw<string>("{{ForeignKeysQuery(provider)}}").ToList());

            fn Main() {
                using let db = Open("{{Database()}}");
                PrintLine(string.Join(", ", db.Migrate()));
                using let created = Open("{{Database()}}");
                let _ = created.Database.EnsureCreated();
                PrintLine(ForeignKeys(db) == ForeignKeys(created) && Schema(db) == Schema(created));
                PrintLine(ForeignKeys(created).Split("\n").Length);

                created.Customers.Add(Customer(CustomerId(0), "ann"));
                let _ = created.SaveChanges();
                created.Orders.Add(Order(OrderId(0), Some(CustomerId(1)), None, None));
                created.Orders.Add(Order(OrderId(0), None, None, None));
                let _ = created.SaveChanges();
                PrintLine(created.Orders.Join(created.Customers, o => o.customerId, c => Some(c.id), (o, c) => c.name).Single());
                created.Orders.Add(Order(OrderId(0), Some(CustomerId(9)), None, None));
                try { let _ = created.SaveChanges(); PrintLine("saved"); } catch (e: DbUpdateException) { PrintLine("refused"); }
                created.ChangeTracker.Clear();
                created.Customers.Remove(created.Customers.Single());
                let _ = created.SaveChanges();
                created.ChangeTracker.Clear();
                PrintLine(created.Orders.Count(o => o.customerId == None));
            }
            """));
        Assert.Equal("0001-baseline\nTrue\n3\nann\nrefused\n2\n", Run(result));
    }

    /// <summary>
    /// Uniques, one made with its table and one added (refused while two rows are the same, and the migration rolled
    /// back), are those EnsureCreated makes, SQL Server's filter included, and let any number of rows have None.
    /// </summary>
    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public void Uniques_are_the_servers_own(string provider)
    {
        if (Server(provider) is not { } server)
            return;
        using var folder = new Folder();
        static string Program(string code, string main = "fn Main() { }") => Prelude + $$"""
            newtype Badge = int;
            record Item(id: OrderId, code: string, badge: Badge?, shelf: int, note: string?);
            database Shop { table Items: Item key id {{code}} code unique badge unique (shelf, note); }

            {{main}}
            """;
        Migration(folder, Program("index"));
        var path = System.IO.Path.Combine(folder.Path, "shop.piper");
        var accepted = Compilation.Compile([new SourceText(Program("unique"), path)],
            new CompilationOptions { Plugins = Plugins.Value.Plugins, References = Plugins.Value.References, WireShapes = WireShapeMode.AcceptBreaking });
        Assert.True(accepted.Success, string.Join("\n", accepted.FormattedDiagnostics));
        Migration(folder, Program("unique"));

        var result = Compile(folder, Program("unique", Open(provider, server) + $$"""
            fn Try(db: Shop, what: string, item: Item) {
                db.Items.Add(item);
                try { let _ = db.SaveChanges(); PrintLine($"{what}: saved"); } catch (e: DbUpdateException) { PrintLine($"{what}: refused"); }
                db.ChangeTracker.Clear();
            }

            fn Main() {
                using let db = Open("{{Database()}}");
                PrintLine(string.Join(", ", Piper.Data.PiperMigrations.Migrate(db, db.Migrations.Where(m => m.Number == 1))));
                let _ = db.Database.ExecuteSqlRaw("INSERT INTO \"Items\" (\"code\", \"shelf\") VALUES ('tea', 1), ('tea', 1)");
                try { PrintLine(string.Join(", ", db.Migrate())); } catch (e: InvalidOperationException) {
                    PrintLine(e.Message.Contains("'Items' has rows with the same (code), which is unique now."));
                    let query = e.Message.Substring(e.Message.IndexOf("SELECT")).Split(". Change")[0].Replace("COUNT(*) FROM", "COUNT(*) AS n FROM");
                    PrintLine(db.Database.SqlQueryRaw<int>("SELECT CAST(COUNT(*) AS int) AS \"Value\" FROM (" + query + ") AS same").Single());
                }
                let _ = db.Database.ExecuteSqlRaw("DELETE FROM \"Items\"");
                PrintLine(string.Join(", ", db.Migrate()));

                using let created = Open("{{Database()}}");
                let _ = created.Database.EnsureCreated();
                PrintLine(Schema(db) == Schema(created));
                if Schema(db) != Schema(created) {
                    PrintLine(Schema(db));
                    PrintLine("----");
                    PrintLine(Schema(created));
                }
                for each in [db, created] {
                    Try(each, "tea", Item(OrderId(0), "tea", None, 1, None));
                    Try(each, "tea again", Item(OrderId(0), "tea", None, 2, None));
                    Try(each, "no badge or note either", Item(OrderId(0), "jam", None, 1, None));
                    Try(each, "a badge", Item(OrderId(0), "rice", Some(Badge(7)), 1, Some("top")));
                    Try(each, "the same badge", Item(OrderId(0), "salt", Some(Badge(7)), 2, None));
                    Try(each, "the same shelf and note", Item(OrderId(0), "oats", None, 1, Some("top")));
                }
            }
            """));
        const string tried = "tea: saved\ntea again: refused\nno badge or note either: saved\na badge: saved\nthe same badge: refused\nthe same shelf and note: refused\n";
        Assert.Equal("0001-baseline\nTrue\n1\n0002-items-unique\nTrue\n" + tried + tried, Run(result));
    }

    /// <summary>
    /// A version added to a table with rows starts at 0, for one the old release adds afterwards too, and of many writers
    /// changing a row at once, each trying again when refused, none loses another's change.
    /// </summary>
    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public void A_version_keeps_every_change_made_at_once(string provider)
    {
        if (Server(provider) is not { } server)
            return;
        using var folder = new Folder();
        static string Program(string field, string clause, string main = "fn Main() { }") => Prelude + $$"""
            record Item(id: OrderId, count: int{{field}});
            database Shop { table Items: Item key id{{clause}}; }

            {{main}}
            """;
        const string field = ", revision: int", clause = " version revision";
        Migration(folder, Program("", ""));
        var path = System.IO.Path.Combine(folder.Path, "shop.piper");
        var accepted = Compilation.Compile([new SourceText(Program(field, clause), path)],
            new CompilationOptions { Plugins = Plugins.Value.Plugins, References = Plugins.Value.References, WireShapes = WireShapeMode.AcceptBreaking });
        Assert.True(accepted.Success, string.Join("\n", accepted.FormattedDiagnostics));
        Migration(folder, Program(field, clause));

        var name = Database();
        var result = Compile(folder, Program(field, clause, Open(provider, server) + $$"""
            async fn Raise(times: int) => System.Threading.Tasks.Task {
                mut done = 0;
                while done < times {
                    using let db = Open("{{name}}");
                    let item = await db.Items.AsNoTracking().OrderBy(i => i.id).FirstAsync();
                    db.Items.Update({ ...item, count: item.count + 1 });
                    try { let _ = await db.SaveChangesAsync(); done += 1; } catch (e: DbUpdateConcurrencyException) { }
                }
            }

            async fn Main() {
                using let db = Open("{{name}}");
                let _ = Piper.Data.PiperMigrations.Migrate(db, db.Migrations.Where(m => m.Number == 1));
                let old = "INSERT INTO \"Items\" (\"count\") VALUES (0)";
                let _ = db.Database.ExecuteSqlRaw(old);
                PrintLine(string.Join(", ", db.Migrate()));
                let _ = db.Database.ExecuteSqlRaw(old);
                PrintLine(string.Join(", ", db.Items.AsNoTracking().Select(i => i.revision)));

                using let created = Open("{{Database()}}");
                let _ = created.Database.EnsureCreated();
                PrintLine(Schema(db) == Schema(created));

                await System.Threading.Tasks.Task.WhenAll([Raise(10), Raise(10), Raise(10), Raise(10)]);
                let item = db.Items.AsNoTracking().OrderBy(i => i.id).First();
                PrintLine($"{item.count} {item.revision}");
            }
            """));
        Assert.Equal("0002-items-revision\n0, 0\nTrue\n40 40\n", Run(result));
    }

    /// <summary>Each kind of refusal is the same error as on SQLite, on SQL Server whatever language it answers in.</summary>
    [Theory]
    [InlineData("postgres", "")]
    [InlineData("sqlserver", "")]
    [InlineData("sqlserver", ";Current Language=German")]
    public void A_refused_save_is_the_same_error_on_every_server(string provider, string options)
    {
        if (Server(provider) is not { } server)
            return;
        using var folder = new Folder();
        var result = Compile(folder, $$"""
            using System;
            using System.Linq;
            using System.Threading.Tasks;
            using Microsoft.EntityFrameworkCore;

            fn Open() => Tracker {
                let db = Piper.Data.PiperDatabase.Factory<Tracker>("{{provider}}", "{{server}};Database={{Database()}}{{options}}")();
                let _ = db.Database.EnsureCreated();
                db
            }

            """ + DataPluginTests.Refusals);
        Assert.Equal(DataPluginTests.Refused, Run(result));
    }

    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public void An_optional_column_is_compared_with_an_optional_value_on_every_server(string provider)
    {
        if (Server(provider) is not { } server)
            return;
        using var folder = new Folder();
        var result = Compile(folder, $$"""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading.Tasks;
            using Microsoft.EntityFrameworkCore;

            fn Open() => Tracker {
                let db = Piper.Data.PiperDatabase.Factory<Tracker>("{{provider}}", "{{server}};Database={{Database()}}")();
                let _ = db.Database.EnsureCreated();
                db
            }

            """ + DataPluginTests.Optionals);
        Assert.Equal(DataPluginTests.OptionalsAsked, Run(result));
    }

    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public void The_baseline_on_a_database_EnsureCreated_made_makes_only_whats_missing(string provider)
    {
        if (Server(provider) is not { } server)
            return;
        using var folder = new Folder();
        const string tables = "table Orders: Order key id;\n    outbox;";
        Migration(folder, Shop(Order, tables));
        var result = Compile(folder, Shop(Order, tables, Open(provider, server) + $$"""
            fn Main() {
                using let db = Open("{{Database()}}");
                db.Database.EnsureCreated();
                db.Orders.Add(Order(OrderId(0), "ann", 12.5m, Status.Placed, None, DateTime.UtcNow));
                db.SaveChanges();
                db.Database.ExecuteSqlRaw("DROP TABLE \"PiperOutbox\"");
                PrintLine(string.Join(", ", db.Migrate()));
                PrintLine(Schema(db).Contains("PiperOutbox.Destination"));
                PrintLine(db.Orders.Count());
            }
            """));
        Assert.Equal("0001-baseline\nTrue\n1\n", Run(result));
    }

    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public void Programs_migrating_at_once_apply_each_migration_once(string provider)
    {
        if (Server(provider) is not { } server)
            return;
        using var folder = new Folder();
        Migration(folder, Shop(Order, "table Orders: Order key id;"));
        Migration(folder, Shop(Order + ", region: string?", "table Orders: Order key id;\n    table Customers: Customer key id;"));
        Migration(folder, Shop(Order + ", region: string?", "table Orders: Order key id index region;\n    table Customers: Customer key id;"));

        // Eight at once, each with its own connection, on a database made empty first (by a database without tables).
        var result = Compile(folder, Shop(Order + ", region: string?", "table Orders: Order key id index region;\n    table Customers: Customer key id;",
            Open(provider, server) + $$"""
            database Empty { }

            async fn Main() {
                let name = "{{Database()}}";
                using let empty = Piper.Data.PiperDatabase.Factory<Empty>("{{provider}}", "{{server}};Database=" + name)();
                empty.Database.EnsureCreated();
                let runs = Enumerable.Range(0, 8).Select(_ => Task.Run(() => {
                    using let db = Open(name);
                    db.Migrate()
                })).ToList();
                let applied = await Task.WhenAll(runs);
                PrintLine(string.Join(", ", applied.SelectMany(a => a).Order()));
                using let db = Open(name);
                PrintLine(string.Join(", ", db.MigrationStatus().Select(s => $"{s.Id} {s.Applied is Some(_)}")));
            }
            """));
        Assert.Equal("0001-baseline, 0002-orders-region-and-more, 0003-orders-indexes\n" +
                     "0001-baseline True, 0002-orders-region-and-more True, 0003-orders-indexes True\n", Run(result));
    }
}
