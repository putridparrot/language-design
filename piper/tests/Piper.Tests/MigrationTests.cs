using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Piper.Plugins;
using Piper.Text;

namespace Piper.Tests;

/// <summary>
/// A database's shape (<c>Shop.schema.json</c>, recorded as the program builds, its breaking changes errors) and its
/// migrations: <c>piper db migrate</c>'s SQL scripts, written from the change between shapes, and applied by the
/// program (<c>db.Migrate()</c>, or a host's <c>database … migrate;</c>), once each.
/// </summary>
[Collection("data plugin")]
public class MigrationTests
{
    private static readonly Lazy<(ImmutableArray<IPiperPlugin> Plugins, ProgramReferences References)> Plugins = new(() =>
    {
        var (plugins, errors) = PluginLoader.Load(PluginsDirectory(),
            ["Piper.Plugins.Data/bin/plugin/Piper.Plugins.Data.dll", "Piper.Plugins.Hosting/bin/plugin/Piper.Plugins.Hosting.dll"]);
        Assert.Empty(errors);
        var packages = plugins.SelectMany(p => p.Packages).ToDictionary(p => p.Key, p => p.Value);
        packages["Microsoft.EntityFrameworkCore.Sqlite"] = "10.0.14";
        var (references, referenceErrors) = ProgramReferences.Resolve(
            Path.Combine(Path.GetTempPath(), "piper-migration-tests"), packages,
            [.. plugins.SelectMany(p => p.Frameworks).Distinct()], [.. plugins.SelectMany(PluginLoader.References)]);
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

        public string File(string name) => System.IO.Path.Combine(Path, name);

        public JsonObject Schema => (JsonObject)JsonNode.Parse(System.IO.File.ReadAllText(File("Shop.schema.json")))!;

        public DeclaredDatabase Database => new("Shop", File("Shop.schema.json"));

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Writes <paramref name="source"/> as shop.piper in <paramref name="folder"/> and compiles it, as <c>piper build</c> would.</summary>
    private static CompilationResult Compile(Folder folder, string source, WireShapeMode mode = WireShapeMode.Record)
    {
        var path = folder.File("shop.piper");
        File.WriteAllText(path, source);
        return Compilation.Compile([new SourceText(source, path)],
            new CompilationOptions { Plugins = Plugins.Value.Plugins, References = Plugins.Value.References, WireShapes = mode });
    }

    private static string Run(CompilationResult result)
    {
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors) + "\n" + run.Output);
        return run.Output.ReplaceLineEndings("\n");
    }

    private const string Usings = """
        using System;
        using System.Linq;
        using Microsoft.EntityFrameworkCore;

        """;

    private const string Types = """
        newtype OrderId = int;
        enum Status { Placed, Shipped }

        """;

    private static string Shop(string order, string tables = "table Orders: Order key id index customer;", string main = "fn Main() { }") =>
        Usings + Types + $"record Order({order});\n\ndatabase Shop {{\n    {tables}\n}}\n\n{main}\n";

    private const string Order = "id: OrderId, customer: string, total: decimal, status: Status, note: string?, placed: DateTime";

    [Fact]
    public void Building_records_a_databases_shape_as_its_columns_are_stored()
    {
        using var folder = new Folder();
        var result = Compile(folder, Shop(Order, "table Orders: Order key id index customer;\n    outbox;"));
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));

        var orders = folder.Schema["tables"]!["Orders"]!;
        Assert.Equal("""["id"]""", orders["key"]!.ToJsonString());
        Assert.True((bool)orders["generated"]!);
        var columns = (JsonObject)orders["columns"]!;
        Assert.Equal(["id", "customer", "total", "status", "note", "placed"], columns.Select(c => c.Key));
        Assert.Equal("""{"type":"OrderId","stored":"int","newtype":true}""", columns["id"]!.ToJsonString());
        Assert.Equal("""{"type":"Status","stored":"string"}""", columns["status"]!.ToJsonString());
        Assert.Equal("""{"type":"string?","stored":"string","optional":true}""", columns["note"]!.ToJsonString());
        Assert.Equal("""{"type":"DateTime","stored":"DateTime"}""", columns["placed"]!.ToJsonString());
        Assert.Equal("""[["customer"]]""", orders["indexes"]!.ToJsonString());
        Assert.Equal("""["outbox"]""", folder.Schema["piper"]!.ToJsonString());
    }

    [Fact]
    public void Without_a_key_the_shape_has_the_one_EF_Core_finds()
    {
        using var folder = new Folder();
        Assert.True(Compile(folder, Shop("orderId: Guid, customer: string", "table Orders: Order;")).Success);
        var orders = folder.Schema["tables"]!["Orders"]!;
        Assert.Equal("""["orderId"]""", orders["key"]!.ToJsonString());
        Assert.Null(orders["generated"]);
    }

    [Fact]
    public void A_column_added_as_an_option_is_compatible_and_recorded()
    {
        using var folder = new Folder();
        Assert.True(Compile(folder, Shop(Order)).Success);
        var result = Compile(folder, Shop(Order + ", region: string?"));
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.NotNull(folder.Schema["tables"]!["Orders"]!["columns"]!["region"]);
    }

    [Theory]
    [InlineData("id: OrderId, customer: string, total: decimal, status: Status, placed: DateTime", "table Orders: Order key id;",
        "column 'Orders.note' is gone, which the release running now still reads and writes")]
    [InlineData(Order + ", region: string", "table Orders: Order key id;",
        "column 'Orders.region' is new and required, but the rows the release running now adds won't have it (add it as an Option, `string?`, first")]
    [InlineData("id: OrderId, customer: string, total: double, status: Status, note: string?, placed: DateTime", "table Orders: Order key id;",
        "column 'Orders.total' is stored as double now, not decimal")]
    [InlineData("id: OrderId, customer: string, total: decimal, status: Status, note: string, placed: DateTime", "table Orders: Order key id;",
        "column 'Orders.note' is required now, but the release running now leaves it empty")]
    [InlineData(Order, "table Sales: Order key id;", "table 'Orders' is gone")]
    [InlineData(Order, "table Orders: Order key (id, customer);", "table 'Orders''s key changed from (id) to (id, customer)")]
    public void Breaking_changes_to_a_database_are_errors_unless_accepted(string order, string tables, string message)
    {
        using var folder = new Folder();
        Assert.True(Compile(folder, Shop(Order, "table Orders: Order key id;")).Success);

        var result = Compile(folder, Shop(order, tables));
        Assert.False(result.Success);
        var error = Assert.Single(result.FormattedDiagnostics, d => d.Contains("PIP0503"));
        Assert.Contains($"A breaking change to Shop: {message}", error);
        Assert.Contains("build with --accept-breaking", error);

        Assert.True(Compile(folder, Shop(order, tables), WireShapeMode.AcceptBreaking).Success);
        Assert.True(Compile(folder, Shop(order, tables)).Success);
    }

    [Fact]
    public void A_column_migrations_cant_store_is_a_warning()
    {
        using var folder = new Folder();
        var result = Compile(folder, "using System.Collections.Generic;\n" + Shop("id: int, tags: List<string>", "table Orders: Order;"));
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Contains(result.FormattedDiagnostics,
            d => d.Contains("warning") && d.Contains("'Order.tags' is a List<string>, which migrations don't know how to store, so they leave it out of table 'Orders'."));
    }

    /// <summary>
    /// A program comparing the schema of a database migrated with one EnsureCreated made: each table's columns (type, NOT
    /// NULL, place in the key) and whether its key is AUTOINCREMENT, and each index's columns. Not the tables' SQL, which
    /// SQLite rewrites as columns are added, but an index's, which it doesn't, saying if it's unique.
    /// </summary>
    private const string CompareSchemas = """
        fn Open(name: string) => Shop {
            let db = Shop(DbContextOptionsBuilder<Shop>().UseSqlite($"Data Source={name};Mode=Memory;Cache=Shared").Options);
            db.Database.OpenConnection();
            db
        }

        fn Schema(db: Shop) => string {
            let tables = "m.type = 'table' AND m.name NOT LIKE 'sqlite%' AND m.name <> 'PiperMigrations'";
            let columns = db.Database.SqlQueryRaw<string>(
                $"SELECT m.name || '.' || c.name || ' ' || c.type || ' ' || c.\"notnull\" || ' ' || c.pk || ' ' || (m.sql LIKE '%AUTOINCREMENT%') AS Value FROM sqlite_master m JOIN pragma_table_info(m.name) c WHERE {tables} ORDER BY m.name, c.name").ToList();
            let indexes = db.Database.SqlQueryRaw<string>(
                "SELECT i.name || ' ' || i.tbl_name || ' ' || c.seqno || ' ' || c.name || ' ' || i.sql AS Value FROM sqlite_master i JOIN pragma_index_info(i.name) c WHERE i.type = 'index' AND i.name NOT LIKE 'sqlite%' ORDER BY i.name, c.seqno").ToList();
            let foreignKeys = db.Database.SqlQueryRaw<string>(
                "SELECT m.name || ' ' || f.seq || ' ' || f.\"from\" || ' ' || f.\"table\" || '.' || f.\"to\" || ' ' || f.on_delete AS Value FROM sqlite_master m JOIN pragma_foreign_key_list(m.name) f WHERE m.type = 'table' ORDER BY m.name, f.\"from\", f.seq").ToList();
            string.Join("\n", columns.Concat(indexes).Concat(foreignKeys))
        }

        fn Main() {
            using let migrated = Open("migrated");
            PrintLine(string.Join(", ", migrated.Migrate()));
            PrintLine(migrated.Migrate().Count);
            using let created = Open("created");
            created.Database.EnsureCreated();
            PrintLine(Schema(migrated) == Schema(created));
            PrintLine(Schema(migrated).Contains("Orders.id INTEGER 1 1 0"));
            for status in migrated.MigrationStatus() {
                PrintLine($"{status.Id} {status.Applied is Some(_)}");
            }
        }
        """;

    [Fact]
    public void Migrations_make_the_schema_EnsureCreated_does()
    {
        using var folder = new Folder();
        Assert.True(Compile(folder, Shop(Order, "table Orders: Order key id index customer;\n    outbox;\n    idempotency;")).Success);
        var written = DatabaseMigrations.Write(Plugins.Value.References, folder.Database);
        Assert.Equal(["0001-baseline.json", "0001-baseline.sql"], written.Files.Select(Path.GetFileName));
        Assert.Empty(written.Warnings);
        var script = File.ReadAllText(folder.File("Shop.migrations/sqlite/0001-baseline.sql"));
        Assert.StartsWith("-- Shop migration 0001-baseline, for sqlite: written by `piper db migrate` from Shop.migrations/0001-baseline.json.", script);

        // Its scripts are compiled into the database's class.
        var output = Run(Compile(folder, Shop(Order, "table Orders: Order key id index customer;\n    outbox;\n    idempotency;", CompareSchemas)));
        Assert.Equal("0001-baseline\n0\nTrue\nTrue\n0001-baseline True\n", output);
    }

    /// <summary>
    /// Piper's own tables have versions: a migration records the version of each it makes, and when a later Piper.Data
    /// makes another, the next migration is the change, applied as any other. Piper.Data's test table, <c>probe</c>, has
    /// two: a database whose last migration made version 1 (named as a list, as migrations were before versions were
    /// recorded) gets version 2's column and index. A shape of a version this Piper.Data doesn't have is an error.
    /// </summary>
    [Fact]
    public void A_later_version_of_one_of_Pipers_tables_is_the_next_migration()
    {
        using var folder = new Folder();
        File.WriteAllText(folder.File("Shop.schema.json"), """{ "name": "Shop", "tables": {}, "piper": ["probe"] }""");
        Directory.CreateDirectory(folder.File("Shop.migrations"));
        File.WriteAllText(folder.File("Shop.migrations/0001-baseline.json"), """{ "name": "Shop", "tables": {}, "piper": ["probe"] }""");

        Assert.True(folder.Database.Changed(Plugins.Value.References));
        var written = DatabaseMigrations.Write(Plugins.Value.References, folder.Database);
        Assert.Equal(["0002-piper-probe-2.json", "0001-baseline.sql", "0002-piper-probe-2.sql"], written.Files.Select(Path.GetFileName));
        Assert.Contains("\"probe\": 2", File.ReadAllText(folder.File("Shop.migrations/0002-piper-probe-2.json")));
        var baseline = File.ReadAllText(folder.File("Shop.migrations/sqlite/0001-baseline.sql"));
        Assert.Contains("CREATE TABLE \"PiperProbe\"", baseline);
        Assert.DoesNotContain("Note", baseline);
        var upgrade = File.ReadAllText(folder.File("Shop.migrations/sqlite/0002-piper-probe-2.sql"));
        Assert.Contains("ALTER TABLE \"PiperProbe\" ADD \"Note\" TEXT NULL;", upgrade);
        Assert.Contains("CREATE INDEX \"IX_PiperProbe_Note\" ON \"PiperProbe\" (\"Note\");", upgrade);

        Assert.Empty(DatabaseMigrations.Write(Plugins.Value.References, folder.Database).Files);
        Assert.False(folder.Database.Changed(Plugins.Value.References));
        var applied = DatabaseMigrations.Apply(Plugins.Value.References, folder.Database, "sqlite", $"Data Source={folder.File("shop.db")}");
        Assert.Contains(applied, line => line.Contains("0002-piper-probe-2"));

        File.WriteAllText(folder.File("Shop.migrations/0003-later.json"), """{ "name": "Shop", "tables": {}, "piper": { "probe": 3 } }""");
        var error = Assert.Throws<InvalidOperationException>(() => DatabaseMigrations.Write(Plugins.Value.References, folder.Database));
        Assert.Contains("Piper's probe table at version 3, but this Piper.Data has versions 1 to 2", error.Message);
    }

    /// <summary>
    /// A migration recorded before Piper's tables had versions names them as a list: that's version 1 of each, what
    /// they all are now, so it needs no migration; one written now records their versions.
    /// </summary>
    [Fact]
    public void Pipers_tables_named_as_a_list_are_version_1()
    {
        using var folder = new Folder();
        File.WriteAllText(folder.File("Shop.schema.json"), """{ "name": "Shop", "tables": {}, "piper": ["outbox", "idempotency"] }""");
        var written = DatabaseMigrations.Write(Plugins.Value.References, folder.Database);
        var recorded = (JsonObject)JsonNode.Parse(File.ReadAllText(written.Files[0]))!;
        Assert.Equal(1, (int)recorded["piper"]!["outbox"]!);
        Assert.Equal(1, (int)recorded["piper"]!["idempotency"]!);

        File.WriteAllText(written.Files[0], """{ "name": "Shop", "tables": {}, "piper": ["outbox", "idempotency"] }""");
        Assert.False(folder.Database.Changed(Plugins.Value.References));
        Assert.Empty(DatabaseMigrations.Write(Plugins.Value.References, folder.Database).Files);
    }

    [Fact]
    public void A_change_to_the_shape_is_the_next_migration_and_an_unchanged_one_writes_nothing()
    {
        using var folder = new Folder();
        Assert.True(Compile(folder, Shop(Order)).Success);
        DatabaseMigrations.Write(Plugins.Value.References, folder.Database);
        Assert.Empty(DatabaseMigrations.Write(Plugins.Value.References, folder.Database).Files);
        Assert.False(folder.Database.Changed(Plugins.Value.References));

        Assert.True(Compile(folder, Shop(Order + ", region: string?", "table Orders: Order key id index customer index region;")).Success);
        Assert.True(folder.Database.Changed(Plugins.Value.References));
        var written = DatabaseMigrations.Write(Plugins.Value.References, folder.Database);
        Assert.Equal(["0002-orders-region-and-more.json", "0002-orders-region-and-more.sql"], written.Files.Select(Path.GetFileName));
        var script = File.ReadAllText(folder.File("Shop.migrations/sqlite/0002-orders-region-and-more.sql"));
        Assert.Contains("ALTER TABLE \"Orders\" ADD \"region\" TEXT NULL;\nGO", script);
        Assert.Contains("CREATE INDEX \"IX_Orders_region\" ON \"Orders\" (\"region\");\nGO", script);

        // Named as asked.
        Assert.True(Compile(folder, Shop(Order + ", region: string?, channel: string?", "table Orders: Order key id index customer index region;")).Success);
        Assert.Equal("0003-sales-channel.json", Path.GetFileName(DatabaseMigrations.Write(Plugins.Value.References, folder.Database, "Sales channel").Files[0]));

        // Each migration applies in turn, to a database that had the ones before.
        var output = Run(Compile(folder, Shop(Order + ", region: string?, channel: string?", "table Orders: Order key id index customer index region;", CompareSchemas)));
        Assert.Equal("0001-baseline, 0002-orders-region-and-more, 0003-sales-channel\n0\nTrue\nTrue\n" +
                     "0001-baseline True\n0002-orders-region-and-more True\n0003-sales-channel True\n", output);
    }

    private const string Related = "record Customer(id: int, name: string);\nrecord Order(id: OrderId, customerId: int);\nrecord Line(orderId: OrderId, number: int);\n";

    private static string RelatedShop(string orders, string lines, string main = "fn Main() { }") =>
        Usings + Types + Related + $"database Shop {{\n    table Customers: Customer key id;\n    table Orders: Order key id{orders};\n    table Lines: Line key (orderId, number){lines};\n}}\n\n{main}\n";

    private const string ToCustomers = " foreign key customerId references Customers", ToOrders = " foreign key orderId references Orders on delete cascade";

    /// <summary>Foreign keys in a new database, and added to one there already, are those EnsureCreated makes.</summary>
    [Fact]
    public void Foreign_keys_are_in_the_shape_and_its_migrations()
    {
        using var folder = new Folder();
        Assert.True(Compile(folder, RelatedShop(ToCustomers, "")).Success);
        Assert.Equal("""{"customerId":{"references":"Customers","onDelete":"refuse"}}""", folder.Schema["tables"]!["Orders"]!["foreignKeys"]!.ToJsonString());
        DatabaseMigrations.Write(Plugins.Value.References, folder.Database);

        Assert.True(Compile(folder, RelatedShop(ToCustomers, ToOrders), WireShapeMode.AcceptBreaking).Success);
        var written = DatabaseMigrations.Write(Plugins.Value.References, folder.Database);
        Assert.Equal(["0002-lines-foreign-keys.json", "0002-lines-foreign-keys.sql"], written.Files.Select(Path.GetFileName));

        var main = CompareSchemas.Replace("Orders.id INTEGER 1 1 0", "Lines 0 orderId Orders.id CASCADE\\nOrders 0 customerId Customers.id RESTRICT");
        Assert.Equal("0001-baseline, 0002-lines-foreign-keys\n0\nTrue\nTrue\n0001-baseline True\n0002-lines-foreign-keys True\n",
            Run(Compile(folder, RelatedShop(ToCustomers, ToOrders, main))));
    }

    /// <summary>
    /// Optional columns' are too, though EnsureCreated makes those Piper's way: on a new table, and on columns added to
    /// one there already, which isn't a breaking change, as the release running now leaves them empty.
    /// </summary>
    [Fact]
    public void Optional_foreign_keys_are_in_the_shape_and_its_migrations()
    {
        static string Program(string columns, string keys, string main = "fn Main() { }") => Usings + Types + $$"""
            newtype CustomerId = int;
            record Customer(id: CustomerId, name: string);
            record Order(id: OrderId, customerId: CustomerId?{{columns}});
            database Shop {
                table Orders: Order key id foreign key customerId references Customers on delete set null{{keys}};
                table Customers: Customer key id;
            }

            {{main}}
            """;
        const string columns = ", againId: OrderId?, payerId: CustomerId?", keys = " foreign key againId references Orders foreign key payerId references Customers on delete cascade";
        using var folder = new Folder();
        Assert.True(Compile(folder, Program("", "")).Success);
        Assert.Equal("""{"customerId":{"references":"Customers","onDelete":"set null"}}""", folder.Schema["tables"]!["Orders"]!["foreignKeys"]!.ToJsonString());
        DatabaseMigrations.Write(Plugins.Value.References, folder.Database);
        var added = Compile(folder, Program(columns, keys));
        Assert.True(added.Success, string.Join("\n", added.FormattedDiagnostics));
        DatabaseMigrations.Write(Plugins.Value.References, folder.Database);

        var main = CompareSchemas.Replace("Orders.id INTEGER 1 1 0", "Orders 0 againId Orders.id RESTRICT\\nOrders 0 customerId Customers.id SET NULL\\nOrders 0 payerId Customers.id CASCADE");
        Assert.Equal("0001-baseline, 0002-orders-again-id-and-more\n0\nTrue\nTrue\n0001-baseline True\n0002-orders-again-id-and-more True\n",
            Run(Compile(folder, Program(columns, keys, main))));
    }

    [Theory]
    [InlineData("", "", ToCustomers, "", "'Orders.customerId' refers to 'Customers' now, but the release running now may save a row whose Customers isn't there")]
    [InlineData("", ToOrders, "", " foreign key orderId references Orders", "removing a row of 'Orders' is refused now while 'Lines' refers to it")]
    [InlineData(ToCustomers, "", ToCustomers + " on delete cascade", "", "removing a row of 'Customers' removes its rows of 'Orders' now")]
    [InlineData(ToCustomers, ToOrders, "", "", null)]
    public void A_foreign_key_the_running_release_doesnt_know_of_is_a_breaking_change(string orders, string lines, string newOrders, string newLines, string? message)
    {
        using var folder = new Folder();
        Assert.True(Compile(folder, RelatedShop(orders, lines)).Success);
        var result = Compile(folder, RelatedShop(newOrders, newLines));
        Assert.Equal(message is null, result.Success);
        if (message is not null)
            Assert.Contains($"A breaking change to Shop: {message}", Assert.Single(result.FormattedDiagnostics));
    }

    private static string UniqueShop(string clauses, string columns = "", string main = "fn Main() { }") =>
        Shop(Order + columns, $"table Orders: Order key id{clauses};", main);

    /// <summary>An index made unique, and one in a new database, are those EnsureCreated makes.</summary>
    [Fact]
    public void Uniques_are_in_the_shape_and_its_migrations()
    {
        using var folder = new Folder();
        Assert.True(Compile(folder, UniqueShop(" index customer unique (status, note)")).Success);
        Assert.Equal("""[["status","note"]]""", folder.Schema["tables"]!["Orders"]!["unique"]!.ToJsonString());
        DatabaseMigrations.Write(Plugins.Value.References, folder.Database);
        const string now = " unique customer unique (status, note)";
        Assert.True(Compile(folder, UniqueShop(now), WireShapeMode.AcceptBreaking).Success);
        var written = DatabaseMigrations.Write(Plugins.Value.References, folder.Database);
        Assert.Equal(["0002-orders-unique.json", "0002-orders-unique.sql"], written.Files.Select(Path.GetFileName));

        var main = CompareSchemas.Replace("Orders.id INTEGER 1 1 0", "CREATE UNIQUE INDEX \\\"IX_Orders_customer\\\"");
        Assert.Equal("0001-baseline, 0002-orders-unique\n0\nTrue\nTrue\n0001-baseline True\n0002-orders-unique True\n",
            Run(Compile(folder, UniqueShop(now, main: main))));
    }

    [Theory]
    [InlineData("", " unique customer", "", "'Orders.customer' is unique now, but the release running now may save a row whose customer another has")]
    [InlineData(" index customer", " unique customer", "", "'Orders.customer' is unique now")]
    [InlineData("", " unique (customer, placed)", "", "(customer, placed) is unique in 'Orders' now, but the release running now may save a row whose values there another has")]
    [InlineData(" unique (customer, placed)", " unique customer", "", "'Orders.customer' is unique now")]
    [InlineData("", " unique (customer, region)", ", region: string?", null)]        // the old release leaves region empty
    [InlineData(" unique customer", " unique (customer, placed)", "", null)]          // looser than it was
    [InlineData("", " unique (id, customer)", "", null)]                              // no looser than the key
    [InlineData(" unique customer", " index customer", "", null)]
    public void A_unique_the_running_release_may_break_is_a_breaking_change(string before, string now, string columns, string? message)
    {
        using var folder = new Folder();
        Assert.True(Compile(folder, UniqueShop(before)).Success);
        var result = Compile(folder, UniqueShop(now, columns));
        Assert.Equal(message is null, result.Success);
        if (message is not null)
            Assert.Contains($"A breaking change to Shop: {message}", Assert.Single(result.FormattedDiagnostics));
    }

    /// <summary>
    /// A version added to a table with rows starts at 0 for each, and for one the release still running adds without it.
    /// The table is the one EnsureCreated makes.
    /// </summary>
    [Fact]
    public void A_version_is_in_the_shape_and_its_migrations()
    {
        using var folder = new Folder();
        Assert.True(Compile(folder, UniqueShop("")).Success);
        DatabaseMigrations.Write(Plugins.Value.References, folder.Database);
        const string now = " version revision", field = ", revision: int";
        Assert.True(Compile(folder, UniqueShop(now, field), WireShapeMode.AcceptBreaking).Success);
        Assert.Equal("revision", (string?)folder.Schema["tables"]!["Orders"]!["version"]);
        var written = DatabaseMigrations.Write(Plugins.Value.References, folder.Database);
        Assert.Equal(["0002-orders-revision.json", "0002-orders-revision.sql"], written.Files.Select(Path.GetFileName));

        var main = CompareSchemas.Replace("Orders.id INTEGER 1 1 0", "Orders.revision INTEGER 1 0 0");
        Assert.Equal("0001-baseline, 0002-orders-revision\n0\nTrue\nTrue\n0001-baseline True\n0002-orders-revision True\n",
            Run(Compile(folder, UniqueShop(now, field, main))));
        Assert.Equal("0002-orders-revision\n0, 0\n1, 0\n", Run(Compile(folder, UniqueShop(now, field, """
            fn Main() {
                using let db = Shop(DbContextOptionsBuilder<Shop>().UseSqlite("Data Source=:memory:").Options);
                db.Database.OpenConnection();
                let _ = Piper.Data.PiperMigrations.Migrate(db, db.Migrations.Where(m => m.Number == 1));
                let old = "INSERT INTO Orders (customer, total, status, placed) VALUES ('ann', '1', 'Placed', '2026-01-01')";
                let _ = db.Database.ExecuteSqlRaw(old);
                PrintLine(string.Join(", ", db.Migrate()));
                let _ = db.Database.ExecuteSqlRaw(old);
                PrintLine(string.Join(", ", db.Orders.OrderBy(o => o.id).Select(o => o.revision)));
                db.Orders.Update({ ...db.Orders.AsNoTracking().OrderBy(o => o.id).First(), customer: "bob" });
                let _ = db.SaveChanges();
                PrintLine(string.Join(", ", db.Orders.AsNoTracking().OrderBy(o => o.id).Select(o => o.revision)));
            }
            """))));
    }

    /// <summary>One on a column there already changes no table, but is recorded, as the next change is made from it.</summary>
    [Fact]
    public void A_version_on_a_column_already_there_is_a_migration_with_nothing_to_run()
    {
        using var folder = new Folder();
        Assert.True(Compile(folder, UniqueShop("", ", revision: int")).Success);
        DatabaseMigrations.Write(Plugins.Value.References, folder.Database);
        Assert.True(Compile(folder, UniqueShop(" version revision", ", revision: int"), WireShapeMode.AcceptBreaking).Success);
        Assert.Equal(["0002-orders-version.json", "0002-orders-version.sql"], DatabaseMigrations.Write(Plugins.Value.References, folder.Database).Files.Select(Path.GetFileName));
        var main = CompareSchemas.Replace("Orders.id INTEGER 1 1 0", "Orders.revision INTEGER 1 0 0");
        Assert.Equal("0001-baseline, 0002-orders-version\n0\nTrue\nTrue\n0001-baseline True\n0002-orders-version True\n",
            Run(Compile(folder, UniqueShop(" version revision", ", revision: int", main))));
    }

    [Theory]
    [InlineData("", "", " version revision", ", revision: int", "'Orders.revision' is its row's version now, but the release running now changes rows without raising it, so a change it makes can be overwritten unseen")]
    [InlineData("", ", revision: int", " version revision", ", revision: int", "'Orders.revision' is its row's version now")]
    [InlineData(" version revision", ", revision: int", "", ", revision: int", "'Orders.revision' isn't its row's version now, but the release running now relies on it being raised, so it can overwrite a change unseen")]
    [InlineData(" version revision", ", revision: int", "", "", "column 'Orders.revision' is gone")]
    [InlineData(" version revision", ", revision: int, other: int", " version other", ", revision: int, other: int", "'Orders.other' is its row's version now")]
    [InlineData(" version revision", ", revision: int", " version revision index customer", ", revision: int", null)]
    public void A_version_the_running_release_doesnt_raise_is_a_breaking_change(string before, string columns, string now, string newColumns, string? message)
    {
        using var folder = new Folder();
        Assert.True(Compile(folder, UniqueShop(before, columns)).Success);
        var result = Compile(folder, UniqueShop(now, newColumns));
        Assert.Equal(message is null, result.Success);
        if (message is not null)
            Assert.Contains($"A breaking change to Shop: {message}", Assert.Single(result.FormattedDiagnostics));
    }

    /// <summary>Rows already the same stop the migration, which says which table and gives a query that finds them.</summary>
    [Fact]
    public void Duplicates_stop_a_migration_adding_a_unique()
    {
        using var folder = new Folder();
        Assert.True(Compile(folder, UniqueShop("")).Success);
        DatabaseMigrations.Write(Plugins.Value.References, folder.Database);
        Assert.True(Compile(folder, UniqueShop(" unique (customer, note)"), WireShapeMode.AcceptBreaking).Success);
        DatabaseMigrations.Write(Plugins.Value.References, folder.Database);
        var output = Run(Compile(folder, UniqueShop(" unique (customer, note)", main: """
            fn Main() {
                using let db = Shop(DbContextOptionsBuilder<Shop>().UseSqlite("Data Source=:memory:").Options);
                db.Database.OpenConnection();
                let _ = Piper.Data.PiperMigrations.Migrate(db, db.Migrations.Where(m => m.Number == 1));
                for note in ["'a'", "'a'", "NULL", "NULL"] {
                    let _ = db.Database.ExecuteSqlRaw("INSERT INTO Orders (customer, total, status, note, placed) VALUES ('ann', '1', 'Placed', " + note + ", '2026-01-01')");
                }
                try { PrintLine(string.Join(", ", db.Migrate())); } catch (e: InvalidOperationException) {
                    PrintLine(e.Message);
                    let query = e.Message.Substring(e.Message.IndexOf("SELECT")).Split(". Change")[0];
                    PrintLine(db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM (" + query + ")").Single());
                }
                let _ = db.Database.ExecuteSqlRaw("DELETE FROM Orders WHERE id = 2");
                PrintLine($"{string.Join(", ", db.Migrate())}: {db.Orders.Count()}");
            }
            """)));
        Assert.Equal("Migration 0002-orders-unique failed, and was rolled back: SQLite Error 19: 'UNIQUE constraint failed: Orders.customer, Orders.note'. " +
                     "'Orders' has rows with the same (customer, note), which is unique now. This finds them: SELECT \"customer\", \"note\", COUNT(*) FROM \"Orders\" " +
                     "WHERE \"customer\" IS NOT NULL AND \"note\" IS NOT NULL GROUP BY \"customer\", \"note\" HAVING COUNT(*) > 1. Change or remove them, and migrate again.\n" +
                     "1\n0002-orders-unique: 3\n", output);
    }

    /// <summary>A new table's foreign keys aren't: the release running now has no rows in it.</summary>
    [Fact]
    public void A_new_table_with_a_foreign_key_isnt_a_breaking_change()
    {
        using var folder = new Folder();
        const string orders = "table Orders: Order key id;";
        Assert.True(Compile(folder, Shop(Order, orders) + "record Line(orderId: OrderId, number: int);").Success);
        Assert.True(Compile(folder, Shop(Order, orders + "\n    table Lines: Line key (orderId, number)" + ToOrders + ";") + "record Line(orderId: OrderId, number: int);").Success);
    }

    /// <summary>Two tables changed at once, the second with a row referring to nothing: neither is, and it says which.</summary>
    [Fact]
    public void Rows_referring_to_nothing_stop_a_migration_adding_a_foreign_key()
    {
        using var folder = new Folder();
        Assert.True(Compile(folder, RelatedShop("", "")).Success);
        DatabaseMigrations.Write(Plugins.Value.References, folder.Database);
        Assert.True(Compile(folder, RelatedShop(ToCustomers, ToOrders), WireShapeMode.AcceptBreaking).Success);
        DatabaseMigrations.Write(Plugins.Value.References, folder.Database);

        foreach (var (table, orphan) in new[] { ("Orders", "INSERT INTO Orders VALUES (5, 9)"), ("Lines", "INSERT INTO Lines VALUES (9, 1)") })
        {
            var output = Run(Compile(folder, RelatedShop(ToCustomers, ToOrders, $$"""
                fn Main() {
                    using let db = Shop(DbContextOptionsBuilder<Shop>().UseSqlite("Data Source=:memory:").Options);
                    db.Database.OpenConnection();
                    let _ = Piper.Data.PiperMigrations.Migrate(db, db.Migrations.Where(m => m.Number == 1));
                    let _ = db.Database.ExecuteSqlRaw("INSERT INTO Customers VALUES (1, 'ann'); INSERT INTO Orders VALUES (1, 1); INSERT INTO Lines VALUES (1, 1)");
                    let _ = db.Database.ExecuteSqlRaw("{{orphan}}");
                    try { PrintLine(string.Join(", ", db.Migrate())); } catch (e: InvalidOperationException) { PrintLine(e.Message); }
                    let _ = db.Database.ExecuteSqlRaw("DELETE FROM Orders WHERE id = 5; DELETE FROM Lines WHERE orderId = 9");
                    PrintLine($"{string.Join(", ", db.Migrate())}: {db.Orders.Count()}, {db.Lines.Count()}");
                }
                """)));
            Assert.Equal("Migration 0002-orders-foreign-keys-and-more failed, and was rolled back: SQLite Error 19: 'FOREIGN KEY constraint failed'. " +
                         $"'{table}' has rows referring to ones that aren't there: remove them, or add what they refer to, and migrate again.\n" +
                         "0002-orders-foreign-keys-and-more: 1, 1\n", output);
        }
    }

    [Fact]
    public void The_baseline_on_a_database_made_before_migrations_makes_only_whats_missing()
    {
        using var folder = new Folder();
        const string tables = "table Orders: Order key id;\n    outbox;";
        Assert.True(Compile(folder, Shop(Order, tables)).Success);
        DatabaseMigrations.Write(Plugins.Value.References, folder.Database);

        // A database EnsureCreated made, without the outbox, as one made before the outbox was added would be.
        var output = Run(Compile(folder, Shop(Order, tables, """
            fn Main() {
                let options = DbContextOptionsBuilder<Shop>().UseSqlite("Data Source=existing;Mode=Memory;Cache=Shared").Options;
                using let db = Shop(options);
                db.Database.OpenConnection();
                db.Database.EnsureCreated();
                db.Orders.Add(Order(OrderId(0), "ann", 12.5m, Status.Placed, None, DateTime.UtcNow));
                db.SaveChanges();
                db.Database.ExecuteSqlRaw("DROP TABLE PiperOutbox");
                PrintLine(string.Join(", ", db.Migrate()));
                PrintLine(db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type = 'table' AND name = 'PiperOutbox'").ToList().Count);
                PrintLine(db.Orders.Count());
            }
            """)));
        Assert.Equal("0001-baseline\n1\n1\n", output);
    }

    [Fact]
    public void A_migration_changed_after_it_was_applied_is_an_error()
    {
        using var folder = new Folder();
        Assert.True(Compile(folder, Shop(Order)).Success);
        DatabaseMigrations.Write(Plugins.Value.References, folder.Database);
        var database = folder.File("shop.db").Replace('\\', '/');
        var main = $$"""
            fn Main() {
                using let db = Shop(DbContextOptionsBuilder<Shop>().UseSqlite("Data Source={{database}};Pooling=False").Options);
                try {
                    PrintLine(string.Join(", ", db.Migrate()));
                } catch (e: InvalidOperationException) {
                    PrintLine(e.Message);
                }
            }
            """;
        Assert.Equal("0001-baseline\n", Run(Compile(folder, Shop(Order, main: main))));

        File.AppendAllText(folder.File("Shop.migrations/sqlite/0001-baseline.sql"), "-- edited\n");
        Assert.Equal("Migration 0001-baseline has changed since it was applied. A script applied to a database mustn't change: " +
                     "put it back as it was, and make the change in a new one (`piper db migrate`).\n", Run(Compile(folder, Shop(Order, main: main))));

        // And the CLI's way, from the folder: the same check.
        var error = Assert.Throws<InvalidOperationException>(() =>
            DatabaseMigrations.Apply(Plugins.Value.References, folder.Database, "sqlite", $"Data Source={database};Pooling=False"));
        Assert.StartsWith("Migration 0001-baseline has changed since it was applied.", error.Message);
    }

    [Fact]
    public void Applying_from_the_folder_applies_whats_waiting_and_says_so()
    {
        using var folder = new Folder();
        Assert.True(Compile(folder, Shop(Order)).Success);
        DatabaseMigrations.Write(Plugins.Value.References, folder.Database);
        var connection = $"Data Source={folder.File("cli.db")};Pooling=False";

        Assert.Equal(["  0001-baseline                            waiting"],
            DatabaseMigrations.Status(Plugins.Value.References, folder.Database, "sqlite", connection));
        Assert.Equal(["Applied 0001-baseline"], DatabaseMigrations.Apply(Plugins.Value.References, folder.Database, "sqlite", connection));
        Assert.Equal(["Nothing to apply: the database is up to date."], DatabaseMigrations.Apply(Plugins.Value.References, folder.Database, "sqlite", connection));
        Assert.StartsWith("  0001-baseline                            applied ",
            Assert.Single(DatabaseMigrations.Status(Plugins.Value.References, folder.Database, "sqlite", connection)));

        var error = Assert.Throws<InvalidOperationException>(() =>
            DatabaseMigrations.Apply(Plugins.Value.References, folder.Database, "postgres", "Host=localhost"));
        Assert.StartsWith("There are no postgres migrations", error.Message);
    }

    [Fact]
    public void A_database_without_migrations_says_how_to_write_them()
    {
        using var folder = new Folder();
        var output = Run(Compile(folder, Shop(Order, main: """
            fn Main() {
                using let db = Shop(DbContextOptionsBuilder<Shop>().UseSqlite("Data Source=:memory:").Options);
                try {
                    db.Migrate();
                } catch (e: InvalidOperationException) {
                    PrintLine(e.Message);
                }
            }
            """)));
        Assert.Equal("Shop has no migrations yet: `piper db migrate <folder>` writes them.\n", output);
    }

    [Fact]
    public void A_hosts_database_clause_can_migrate_as_it_starts()
    {
        using var folder = new Folder();
        Assert.True(Compile(folder, Shop(Order)).Success);
        DatabaseMigrations.Write(Plugins.Value.References, folder.Database);
        var database = folder.File("hosted.db").Replace('\\', '/');
        var output = Run(Compile(folder, "using Microsoft.Extensions.DependencyInjection;\nusing Microsoft.Extensions.Hosting;\n" + Shop(Order, main: $$"""
            host App(connection: string) {
                logging off;
                database Shop("sqlite", connection) migrate;
            }

            fn Main() {
                using let app = App("Data Source={{database}};Pooling=False");
                using let scope = app.Services.CreateScope();
                let shop = scope.ServiceProvider.GetRequiredService<Shop>();
                PrintLine(shop.Orders.Count());
                PrintLine(string.Join(", ", shop.MigrationStatus().Select(s => s.Id)));
            }
            """)));
        Assert.Equal("0\n0001-baseline\n", output);
    }

    [Fact]
    public void A_provider_added_later_gets_scripts_for_every_migration_in_its_own_sql()
    {
        using var folder = new Folder();
        Assert.True(Compile(folder, Shop(Order)).Success);
        DatabaseMigrations.Write(Plugins.Value.References, folder.Database);
        Assert.True(Compile(folder, Shop(Order + ", region: string?")).Success);
        DatabaseMigrations.Write(Plugins.Value.References, folder.Database);

        // The program now has SQL Server's package too.
        var packages = Plugins.Value.Plugins.SelectMany(p => p.Packages).ToDictionary(p => p.Key, p => p.Value);
        packages["Microsoft.EntityFrameworkCore.Sqlite"] = "10.0.14";
        packages["Microsoft.EntityFrameworkCore.SqlServer"] = "10.0.14";
        var (references, errors) = ProgramReferences.Resolve(
            Path.Combine(Path.GetTempPath(), "piper-migration-tests-sqlserver"), packages, [], [.. Plugins.Value.Plugins.SelectMany(PluginLoader.References)]);
        Assert.Empty(errors);
        Assert.Equal(["sqlite", "sqlserver"], DatabaseMigrations.Providers(references));

        var written = DatabaseMigrations.Write(references, folder.Database);
        Assert.Equal(["0001-baseline.sql", "0002-orders-region.sql"], written.Files.Select(Path.GetFileName));
        Assert.All(written.Files, f => Assert.Equal("sqlserver", Path.GetFileName(Path.GetDirectoryName(f))));
        var baseline = File.ReadAllText(written.Files[0]);
        Assert.Contains("CREATE TABLE [Orders] (\n    [id] int NOT NULL IDENTITY,\n    [customer] nvarchar(450) NOT NULL,", baseline.ReplaceLineEndings("\n"));
        Assert.Contains("ALTER TABLE [Orders] ADD [region] nvarchar(max) NULL;", File.ReadAllText(written.Files[1]));
    }

    [Fact]
    public void Migrations_are_named_after_their_first_change()
    {
        static JsonObject Shape(string tables, string? piper = null) =>
            (JsonObject)JsonNode.Parse($$"""{ "tables": { {{tables}} } {{(piper is null ? "" : $", \"piper\": [\"{piper}\"]")}} }""")!;
        const string orders = "\"Orders\": { \"columns\": { \"id\": {}, \"customerId\": {} } }";

        Assert.Equal("orders", DatabaseMigrations.Describe(Shape(""), Shape(orders)));
        Assert.Equal("orders-region", DatabaseMigrations.Describe(Shape(orders), Shape("\"Orders\": { \"columns\": { \"id\": {}, \"customerId\": {}, \"region\": {} } }")));
        Assert.Equal("drop-orders-customer-id", DatabaseMigrations.Describe(Shape(orders), Shape("\"Orders\": { \"columns\": { \"id\": {} } }")));
        Assert.Equal("drop-orders", DatabaseMigrations.Describe(Shape(orders), Shape("")));
        Assert.Equal("idempotency", DatabaseMigrations.Describe(Shape(orders), Shape(orders, "idempotency")));
        Assert.Equal("changes", DatabaseMigrations.Describe(Shape(orders), Shape(orders)));
    }
}
