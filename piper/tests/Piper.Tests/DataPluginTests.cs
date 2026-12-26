using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Piper.Diagnostics;
using Piper.Plugins;
using Piper.Text;

namespace Piper.Tests;

/// <summary>
/// The data plugin (plugins/Piper.Plugins.Data): `database` declarations over EF Core, run against SQLite in memory.
/// EF Core and its SQLite provider are restored as a program's packages would be (from the NuGet cache when they're
/// there), with SQLite's native library loaded for the run.
/// </summary>
[Collection("data plugin")]
public class DataPluginTests
{
    private static readonly Lazy<(ImmutableArray<IPiperPlugin> Plugins, ProgramReferences References)> Data = new(() =>
    {
        var (plugins, errors) = PluginLoader.Load(PluginsDirectory(), ["Piper.Plugins.Data/bin/plugin/Piper.Plugins.Data.dll"]);
        Assert.Empty(errors);
        var packages = plugins.SelectMany(p => p.Packages).ToDictionary(p => p.Key, p => p.Value);
        packages["Microsoft.EntityFrameworkCore.Sqlite"] = "10.0.14";
        var (references, referenceErrors) = ProgramReferences.Resolve(
            Path.Combine(Path.GetTempPath(), "piper-data-tests"), packages, [], [.. plugins.SelectMany(PluginLoader.References)]);
        Assert.Empty(referenceErrors);
        return (plugins, references);
    });

    private static string PluginsDirectory([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "plugins"));

    internal static CompilationResult Compile(string text) =>
        Compilation.Compile([new SourceText(text, "main.piper")],
            new CompilationOptions { Plugins = Data.Value.Plugins, References = Data.Value.References });

    internal static string Run(string text)
    {
        var result = Compile(text);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Empty(result.Diagnostics);
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        return run.Output.Replace("\r\n", "\n");
    }

    internal const string Shop = """
        using System;
        using System.Linq;
        using System.Threading.Tasks;
        using Microsoft.EntityFrameworkCore;

        class Customer(id: int, name: string) {
            public let id = id;
            public mut name = name;
            public mut email: string? = None;
        }

        record Order(id: int, customerId: int, total: decimal, note: string?);

        database Shop {
            table Customers: Customer key id;
            table Orders: Order key id index customerId index (customerId, total);
        }

        async fn Open() => Task<Shop> {
            let shop = Shop(DbContextOptionsBuilder<Shop>().UseSqlite("Data Source=:memory:").Options);
            await shop.Database.OpenConnectionAsync();
            await shop.Database.EnsureCreatedAsync();
            let ada = Customer(1, "Ada");
            ada.email = Some("ada@example.com");
            shop.Customers.Add(ada);
            shop.Customers.Add(Customer(2, "Alan"));
            shop.Orders.Add(Order(1, 1, 150m, Some("gift")));
            shop.Orders.Add(Order(2, 2, 50m, None));
            await shop.SaveChangesAsync();
            shop.ChangeTracker.Clear();
            shop
        }

        """;

    [Fact]
    public void A_database_stores_and_queries_records_and_classes_in_SQL()
    {
        var output = Run(Shop + """
            async fn Main() {
                using let shop = await Open();
                let big = shop.Orders.Where(o => o.total > 100m).OrderBy(o => o.id);
                PrintLine(big.ToQueryString().Contains("WHERE"));
                for o in await big.ToListAsync() { PrintLine(o); }
                for o in await shop.Orders.OrderBy(o => o.id).ToListAsync() { PrintLine(o.note); }

                // A class is tracked: changing it and saving updates its row.
                let ada = await shop.Customers.SingleAsync(c => c.id == 1);
                ada.name = "Augusta";
                await shop.SaveChangesAsync();
                shop.ChangeTracker.Clear();
                PrintLine(await shop.Customers.Where(c => c.id == 1).Select(c => c.name).SingleAsync());

                shop.Orders.Remove(await shop.Orders.SingleAsync(o => o.id == 2));
                await shop.SaveChangesAsync();
                PrintLine(await shop.Orders.CountAsync());
            }
            """);
        Assert.Equal("""
            True
            Order { id = 1, customerId = 1, total = 150.0, note = Some(gift) }
            Some(gift)
            None
            Augusta
            1

            """, output);
    }

    [Fact]
    public void Options_are_nullable_columns_compared_as_SQL_does()
    {
        var output = Run(Shop + """
            async fn Main() {
                using let shop = await Open();
                let noEmail = shop.Customers.Where(c => c.email == None).Select(c => c.name);
                PrintLine(noEmail.ToQueryString().Contains("IS NULL"));
                PrintLine(string.Join(", ", await noEmail.ToListAsync()));
                PrintLine(string.Join(", ", await shop.Customers.Where(c => c.email != None).Select(c => c.name).ToListAsync()));
                PrintLine(string.Join(", ", await shop.Customers.Where(c => c.email == Some("ada@example.com")).Select(c => c.name).ToListAsync()));
                let wanted = "ada@example.com";
                PrintLine(string.Join(", ", await shop.Customers.Where(c => c.email == Some(wanted)).Select(c => c.name).ToListAsync()));
                PrintLine(shop.Database.GenerateCreateScript().Contains("\"email\" TEXT NULL"));
            }
            """);
        Assert.Equal("True\nAlan\nAda\nAda\nAda\nTrue\n", output);
    }

    /// <summary>A Piper enum without fields is a column holding the variant's name; a `let` field is a column too.</summary>
    [Fact]
    public void Enums_and_let_fields_are_columns()
    {
        var output = Run("""
            using System;
            using System.Linq;
            using System.Threading.Tasks;
            using Microsoft.EntityFrameworkCore;

            enum Priority { Low, High }

            class Task(id: int, created: DateTime, priority: Priority) {
                public let id = id;
                public let created = created;
                public mut priority = priority;
                public mut previous: Priority? = None;
                prop Age => TimeSpan = DateTime(2026, 1, 2) - created;     // computed: not a column
            }

            database Work {
                table Tasks: Task key id;
            }

            async fn Main() {
                using let work = Work(DbContextOptionsBuilder<Work>().UseSqlite("Data Source=:memory:").Options);
                await work.Database.OpenConnectionAsync();
                await work.Database.EnsureCreatedAsync();
                work.Tasks.Add(Task(1, DateTime(2026, 1, 1), Priority.High));
                work.Tasks.Add(Task(2, DateTime(2026, 1, 1), Priority.Low));
                await work.SaveChangesAsync();
                work.ChangeTracker.Clear();
                let high = await work.Tasks.Where(t => t.priority == Priority.High).SingleAsync();
                PrintLine($"{high.id} {high.created:yyyy-MM-dd} {high.priority} {high.previous} {high.Age.Days}");
                let script = work.Database.GenerateCreateScript();
                PrintLine($"{script.Contains("\"priority\" TEXT NOT NULL")} {script.Contains("\"previous\" TEXT NULL")} {script.Contains("Age")}");
            }
            """);
        Assert.Equal("1 2026-01-01 High None 1\nTrue True False\n", output);
    }

    [Fact]
    public void Newtypes_are_stored_as_their_values_and_keys_of_them_are_numbered()
    {
        var output = Run("""
            using System;
            using System.Linq;
            using System.Threading.Tasks;
            using Microsoft.EntityFrameworkCore;

            newtype ProjectId = int;
            newtype IssueId = long;
            newtype Email = string requires value.Contains("@");

            record Project(id: ProjectId, name: string);
            record Issue(id: IssueId, project: ProjectId, reporter: Email, watcher: Email?);

            database Work {
                table Projects: Project key id;
                table Issues: Issue key id index project;
            }

            async fn Main() {
                using let work = Work(DbContextOptionsBuilder<Work>().UseSqlite("Data Source=:memory:").Options);
                await work.Database.OpenConnectionAsync();
                await work.Database.EnsureCreatedAsync();
                let web = Project(ProjectId(0), "Website");          // 0: the database numbers it
                work.Projects.Add(web);
                await work.SaveChangesAsync();
                let first = Issue(IssueId(0), web.id, Email("ada@example.com"), None);
                let second = Issue(IssueId(0), web.id, Email("alan@example.com"), Some(Email("ada@example.com")));
                work.Issues.AddRange(first, second);
                await work.SaveChangesAsync();
                work.ChangeTracker.Clear();

                let wanted = ProjectId(1);
                let found = await work.Issues.Where(i => i.project == wanted).OrderBy(i => i.id).ToListAsync();
                PrintLine(string.Join(", ", found.Select(i => $"{i.id} {i.reporter} {i.watcher}")));
                let watched = await work.Issues.SingleAsync(i => i.watcher == Some(Email("ada@example.com")));
                PrintLine(watched.id);
                let script = work.Database.GenerateCreateScript();
                PrintLine($"{script.Contains("\"id\" INTEGER NOT NULL CONSTRAINT")} {script.Contains("\"reporter\" TEXT NOT NULL")} {script.Contains("\"watcher\" TEXT NULL")}");
            }
            """);
        Assert.Equal("1 ada@example.com None, 2 alan@example.com Some(ada@example.com)\n2\nTrue True True\n", output);
    }

    [Fact]
    public void Generic_newtypes_are_stored_as_their_values_and_keys_of_them_are_numbered()
    {
        var output = Run("""
            using System;
            using System.Linq;
            using System.Threading.Tasks;
            using Microsoft.EntityFrameworkCore;

            newtype Id<T> = int;

            record Project(id: Id<Project>, name: string);
            record Issue(id: Id<Issue>, project: Id<Project>, parent: Id<Issue>?);

            database Work {
                table Projects: Project key id;
                table Issues: Issue key id index project;
            }

            async fn Main() {
                using let work = Work(DbContextOptionsBuilder<Work>().UseSqlite("Data Source=:memory:").Options);
                await work.Database.OpenConnectionAsync();
                await work.Database.EnsureCreatedAsync();
                let web = Project(Id<Project>(0), "Website");
                work.Projects.Add(web);
                await work.SaveChangesAsync();
                work.Issues.Add(Issue(Id<Issue>(0), web.id, None));
                await work.SaveChangesAsync();
                work.Issues.Add(Issue(Id<Issue>(0), web.id, Some(Id<Issue>(1))));
                await work.SaveChangesAsync();
                work.ChangeTracker.Clear();

                let wanted = Id<Project>(1);
                let found = await work.Issues.Where(i => i.project == wanted).OrderBy(i => i.id).ToListAsync();
                PrintLine(string.Join(", ", found.Select(i => $"{i.id} {i.parent}")));
            }
            """);
        Assert.Equal("1 None, 2 Some(1)\n", output);
    }

    [Fact]
    public void Ids_made_by_the_program_are_stored_as_they_were_made()
    {
        var output = Run("""
            using System;
            using System.Linq;
            using System.Threading.Tasks;
            using Microsoft.EntityFrameworkCore;

            newtype Id<T> = Guid;
            newtype LineRef = Guid;

            record Order(id: Id<Order>, customer: string);
            record Line(id: LineRef, order: Id<Order>, item: string);

            database Shop {
                table Orders: Order key id;
                table Lines: Line key id index order;
            }

            async fn Main() {
                using let shop = Shop(DbContextOptionsBuilder<Shop>().UseSqlite("Data Source=:memory:").Options);
                await shop.Database.OpenConnectionAsync();
                await shop.Database.EnsureCreatedAsync();
                let order = Order(Id<Order>.New(), "ada");      // made here, before it's stored
                let line = Line(LineRef.New(), order.id, "lamp");
                shop.Orders.Add(order);
                shop.Lines.Add(line);
                await shop.SaveChangesAsync();
                shop.ChangeTracker.Clear();

                let found = await shop.Orders.SingleAsync();
                let lines = await shop.Lines.Where(l => l.order == order.id).ToListAsync();
                PrintLine($"{found.id == order.id} {lines.Single().id == line.id}");
                PrintLine(shop.Model.FindEntityType(typeof(Order))?.FindPrimaryKey()?.Properties.Single().ValueGenerated);
            }
            """);
        Assert.Equal("True True\nSome(Never)\n", output);
    }

    /// <summary>
    /// Every way a query compares an optional column with an optional value, and joins by one, the same on every database
    /// (DatabaseServerTests runs it too, with an <c>Open()</c> of its own).
    /// </summary>
    internal const string Optionals = """
        newtype PersonId = int;
        enum Priority { Low, High }
        record Person(id: PersonId, name: string);
        record Issue(id: int, who: string?, points: int?, ownerId: PersonId?, priority: Priority?, due: DateTime?);
        record Wanted(who: string?, ownerId: PersonId? = null);
        record Row(id: int, person: Person?, name: string?, owner: PersonId?);
        record Read(id: int, who: string?, length: int);

        database Tracker {
            table Issues: Issue key id;
            table People: Person key id;
        }

        fn Ids(query: IQueryable<Issue>) => string = string.Join(",", query.OrderBy(i => i.id).Select(i => i.id).ToList());

        fn Named(name: string) => string? = if name == "" { None } else { Some(name) };

        fn By(db: Tracker, who: string?) => IQueryable<Issue> = db.Issues.Where(i => i.who == who);

        fn Try(what: string, answer: () => string) {
            try { PrintLine($"{what}: {answer()}"); } catch (e: Exception) { PrintLine($"{what}: {e.GetType().Name} {e.Message}"); }
        }

        async fn Main() => Task {
            using let db = Open();
            for name in ["ada", "bob"] {
                db.People.Add(Person(PersonId(0), name));
                let _ = await db.SaveChangesAsync();
            }
            let ada = db.People.AsNoTracking().Single(p => p.name == "ada").id;
            let bob = db.People.AsNoTracking().Single(p => p.name == "bob").id;
            let day = DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
            for issue in [
                Issue(0, Some("ada"), Some(7), Some(ada), Some(Priority.High), Some(day)),
                Issue(0, Some("bob"), None, Some(bob), None, None),
                Issue(0, None, Some(7), None, Some(Priority.Low), Some(day)),
                Issue(0, Some("ada"), Some(9), Some(ada), Some(Priority.High), None),
            ] {
                db.Issues.Add(issue);
                let _ = await db.SaveChangesAsync();
            }
            db.ChangeTracker.Clear();

            // The same query each time, so one made for a value is asked for None, and back.
            for who in [Some("ada"), None, Some("ada"), Some("eve")] {
                Try($"{who}", () => $"{Ids(db.Issues.Where(i => i.who == who))} not {Ids(db.Issues.Where(i => i.who != who))} other way {Ids(db.Issues.Where(i => who == i.who))}");
            }
            for points in [Some(7), None] {
                Try($"points {points}", () => $"{Ids(db.Issues.Where(i => i.points == points))} not {Ids(db.Issues.Where(i => i.points != points))}");
            }
            for owner in [Some(ada), None] {
                Try($"a newtype, {owner is Some(_)}", () => $"{Ids(db.Issues.Where(i => i.ownerId == owner))} not {Ids(db.Issues.Where(i => i.ownerId != owner))}");
            }
            for priority in [Some(Priority.High), None] {
                Try($"an enum, {priority}", () => $"{Ids(db.Issues.Where(i => i.priority == priority))} not {Ids(db.Issues.Where(i => i.priority != priority))}");
            }
            for due in [Some(day), None] {
                Try($"a date, {due is Some(_)}", () => Ids(db.Issues.Where(i => i.due == due)));
            }

            let nobody: string? = None;
            let someone: string? = Some("ada");
            let wanted = Wanted(None, Some(bob));
            Try("a field", () => $"{Ids(db.Issues.Where(i => i.who == wanted.who))} {Ids(db.Issues.Where(i => i.ownerId == wanted.ownerId))}");
            Try("a function's", () => $"{Ids(db.Issues.Where(i => i.who == Named("")))} {Ids(db.Issues.Where(i => i.who == Named("bob")))}");
            Try("written out", () => $"{Ids(db.Issues.Where(i => i.who == None))} {Ids(db.Issues.Where(i => i.who == Some("bob")))}");
            Try("a group's key", () => string.Join(" ", [None, someone].Select(who => db.Issues.GroupBy(i => i.who).Where(g => g.Key == who).Select(g => g.Count()).Single())));
            Try("a selected column", () => $"{db.Issues.Select(i => i.who).Count(w => w == nobody)} {db.Issues.Select(i => i.who).Count(w => w == None)} {db.Issues.Select(i => i.ownerId).Count(o => o != wanted.ownerId)}");
            Try("None for any", () => string.Join(" ", [nobody, someone].Select(who => Ids(db.Issues.Where(i => who == None || i.who == who)))));
            Try("with others", () => Ids(db.Issues.Where(i => i.who == someone && !(i.points == Some(9)) || i.who == nobody)));
            Try("two columns", () => Ids(db.Issues.Where(i => db.Issues.Any(j => j.id != i.id && j.who == i.who))));
            Try("in a select", () => string.Join(",", db.Issues.OrderBy(i => i.id).Select(i => i.who == nobody).ToList()));
            Try("counted", () => $"{db.Issues.Count(i => i.who == nobody)} {db.Issues.Any(i => i.who == someone)}");
            PrintLine($"async: {await db.Issues.CountAsync(i => i.who == nobody)}");
            Try("a row's value", () => string.Join(",", db.People.Where(p => wanted.ownerId == Some(p.id)).Select(p => p.name).ToList()));

            // A query in another, asked for None and for a value.
            for who in [nobody, someone] {
                let theirs = db.Issues.Where(i => i.who == who);
                Try($"a query in another, {who}", () => $"{Ids(db.Issues.Where(i => theirs.Any(t => t.points == i.points)))} {Ids(db.Issues.Where(i => By(db, who).Any(t => t.id == i.id)))} {Ids(theirs.Concat(theirs))}");
            }

            // One of several, with None among them and not.
            let withNone: List<string?> = [Some("bob"), None];
            let without: List<string?> = [Some("bob")];
            let onlyNone: List<string?> = [None];
            let empty: List<string?> = [];
            for names in [withNone, without, onlyNone, empty] {
                Try($"in {names.Count}", () => $"{Ids(db.Issues.Where(i => names.Contains(i.who)))} not {Ids(db.Issues.Where(i => !names.Contains(i.who)))} any {Ids(db.Issues.Where(i => names.Any(n => n == i.who)))} all {Ids(db.Issues.Where(i => names.All(n => i.who != n)))}");
            }
            let array: string?[] = [Some("bob"), None];
            let names = HashSet<string?>(withNone);
            let sequence: IEnumerable<string?> = withNone;
            Try("in others", () => $"{Ids(db.Issues.Where(i => array.Contains(i.who)))} {Ids(db.Issues.Where(i => names.Contains(i.who)))} {Ids(db.Issues.Where(i => sequence.Contains(i.who)))}");
            let owners: List<PersonId?> = [Some(bob), None];
            let points: List<int?> = [Some(9), None];
            let priorities: List<Priority?> = [Some(Priority.High), None];
            Try("in other types", () => $"{Ids(db.Issues.Where(i => owners.Contains(i.ownerId)))} {Ids(db.Issues.Where(i => points.Contains(i.points)))} {Ids(db.Issues.Where(i => priorities.Contains(i.priority)))}");
            Try("a row's value in", () => string.Join(",", db.People.Where(p => owners.Contains(Some(p.id))).Select(p => p.name).ToList()));
            Try("in one written out", () => $"{Ids(db.Issues.Where(i => [Some("bob"), None].Contains(i.who)))} {Ids(db.Issues.Where(i => [nobody, Some("bob")].Contains(i.who)))} {Ids(db.Issues.Where(i => ![i.who, Some("bob")].Contains(nobody)))}");
            Try("a group's key in", () => string.Join(",", db.Issues.GroupBy(i => i.who).Where(g => withNone.Contains(g.Key)).Select(g => g.Count()).ToList()));
            Try("in a query", () => $"{db.Issues.Select(i => i.who).Contains(nobody)} {db.Issues.Select(i => i.who).Contains(someone)} {db.Issues.Select(i => i.who).Contains(Some("eve"))} {db.Issues.Where(i => i.who != None).Select(i => i.who).Contains(None)}");

            // Read with `??` and `?.`.
            let all = db.Issues.OrderBy(i => i.id);
            Try("or else", () => $"{string.Join(",", all.Select(i => i.who ?? "-").ToList())} {string.Join(",", all.Select(i => i.points ?? 0).ToList())} {string.Join(",", all.Select(i => i.ownerId ?? bob).ToList().Select(o => o == bob))} {string.Join(",", all.Select(i => i.priority ?? Priority.Low).ToList())} {string.Join(",", all.Select(i => (i.due ?? day).Year).ToList())}");
            Try("read", () => string.Join(",", all.Select(i => Read(i.id, i.who?.ToUpper(), i.who?.Trim().Length ?? 0)).ToList()));
            Try("or another", () => string.Join(",", all.Select(i => i.who ?? Named("") ?? (if i.id > 9 { None } else { Some("three") }) ?? "none").ToList()));
            Try("where", () => $"{Ids(db.Issues.Where(i => (i.points ?? 8) > 7))} {Ids(db.Issues.Where(i => (i.ownerId ?? bob) == bob))} {Ids(db.Issues.Where(i => (i.priority ?? Priority.High) == Priority.High))} {Ids(db.Issues.Where(i => i.who?.StartsWith("a") ?? false))} {Ids(db.Issues.Where(i => (i.who ?? "bob") == "bob"))}");
            for who in [someone, nobody] {
                Try($"read as {who}", () => $"{Ids(db.Issues.Where(i => i.who?.Trim() == who))} not {Ids(db.Issues.Where(i => i.who?.Trim() != who))} in {Ids(db.Issues.Where(i => [who, Some("bob")].Contains(i.who?.Trim())))}");
            }
            Try("read as", () => $"{Ids(db.Issues.Where(i => i.who?.ToUpper() == Some("ADA")))} {Ids(db.Issues.Where(i => i.who?.Length == 3))} {Ids(db.Issues.Where(i => i.who?.Length == None))}");
            Try("grouped", () => string.Join(",", db.Issues.GroupBy(i => i.who ?? "-").Select(g => g.Key + g.Count().ToString()).ToList().Order()));
            Try("a group's key, or else", () => string.Join(",", db.Issues.GroupBy(i => i.who).Select(g => g.Key ?? "-").ToList().Order()));
            Try("ordered", () => string.Join(",", db.Issues.OrderBy(i => i.who ?? "zz").ThenBy(i => i.id).Select(i => i.id).ToList()));
            Try("summed", () => $"{db.Issues.Sum(i => i.points ?? 1)} {db.Issues.Max(i => i.points ?? 0)}");
            Try("first or none", () => $"{string.Join(",", all.Select(i => db.People.FirstOrDefault(p => Some(p.id) == i.ownerId)?.name ?? "-").ToList())} {string.Join(",", all.Select(i => db.People.Where(p => Some(p.id) == i.ownerId).Select(p => p.name).FirstOrDefault() ?? "-").ToList())} {string.Join(",", all.Select(i => db.People.FirstOrDefault(p => Some(p.id) == i.ownerId)?.name).ToList())}");

            Try("a join", () => string.Join(",", db.Issues.Join(db.People, i => i.ownerId, p => Some(p.id), (i, p) => i.id.ToString() + p.name).ToList().Order()));
            Try("a left join", () => string.Join(",", db.Issues.LeftJoin(db.People, i => i.ownerId, p => Some(p.id), (i, p) => i.id.ToString() + (p?.name ?? "")).ToList().Order()));
            Try("a left join, filtered", () => string.Join(",", db.Issues.Where(i => i.who != someone).LeftJoin(db.People.Where(p => p.name != "ada"), i => i.ownerId, p => Some(p.id), (i, p) => i.id.ToString() + (p?.name ?? "")).ToList().Order()));
            Try("a group join", () => string.Join(",", db.People.GroupJoin(db.Issues, p => Some(p.id), i => i.ownerId, (p, issues) => p.name + issues.Count(i => i.who == someone).ToString()).ToList().Order()));
            // Rows with None aren't matched with each other, as NULLs aren't in SQL.
            Try("joined to itself", () => string.Join(",", db.Issues.LeftJoin(db.Issues, i => i.who, j => j.who, (i, j) => i.id.ToString() + "-" + (j?.id.ToString() ?? "")).ToList().Order()));
            Try("a group join to itself", () => string.Join(",", db.Issues.OrderBy(i => i.id).GroupJoin(db.Issues, i => i.who, j => j.who, (i, js) => js.Count()).ToList()));
            Try("a group join, listed", () => string.Join(";", db.People.OrderBy(p => p.name).GroupJoin(db.Issues, p => Some(p.id), i => i.ownerId, (p, issues) => issues.OrderBy(i => i.id).Select(i => i.id).ToList()).ToList().Select(l => string.Join(",", l))));

            // The row that may be missing is an optional.
            let rows = db.Issues.LeftJoin(db.People, i => i.ownerId, p => Some(p.id), (i, p) => Row(i.id, p, p?.name, p?.id)).ToList();
            Try("a missing row", () => string.Join(",", rows.OrderBy(r => r.id).Select(r => $"{r.id}{r.person?.name}{r.name}{r.owner == Some(bob)}")));
            Try("missing", () => string.Join(",", db.Issues.LeftJoin(db.People, i => i.ownerId, p => Some(p.id), (i, p) => p == None).ToList().Order()));
            Try("not missing", () => string.Join(",", db.Issues.LeftJoin(db.People, i => i.ownerId, p => Some(p.id), (i, p) => p != None).ToList().Order()));
            for who in [someone, nobody] {
                Try($"missing, or {who}", () => string.Join(",", db.Issues.LeftJoin(db.People, i => i.ownerId, p => Some(p.id), (i, p) => p?.name == who).ToList().Order()));
            }
            Try("a missing row alone", () => db.Issues.LeftJoin(db.People, i => i.ownerId, p => Some(p.id), (i, p) => p).ToList().Count(p => p == None).ToString());
            Try("a missing row's optional", () => string.Join(",", db.People.LeftJoin(db.Issues.Where(i => i.id == 2 || i.id == 9), p => Some(p.id), i => i.ownerId, (p, i) => p.name + (i?.who ?? "-") + (i?.points ?? 0).ToString()).ToList().Order()));
            Try("a missing row, by a plain key", () => string.Join(",", db.Issues.LeftJoin(db.People, i => i.who ?? "", p => p.name, (i, p) => i.id.ToString() + (p?.name ?? "-")).ToList().Order()));
            Try("a missing row, sorted and grouped", () => string.Join(",", db.Issues.LeftJoin(db.People, i => i.ownerId, p => Some(p.id), (i, p) => p?.name ?? "-").Where(n => n != "bob").GroupBy(n => n).Select(g => g.Key + g.Count().ToString()).ToList().Order()));
            Try("a right join", () => string.Join(",", db.People.Where(p => p.name != "bob").RightJoin(db.Issues, p => Some(p.id), i => i.ownerId, (p, i) => i.id.ToString() + (p?.name ?? "-")).ToList().Order()));
            Try("a right join, by a plain key", () => string.Join(",", db.People.RightJoin(db.Issues, p => p.name, i => i.who ?? "", (p, i) => i.id.ToString() + (p?.name ?? "-")).ToList().Order()));

            Try("changed", () => $"{db.Issues.Where(i => i.who == nobody).ExecuteUpdate(s => s.SetProperty(i => i.who, Some("new")))} {db.Issues.Where(i => i.who == someone).ExecuteUpdate(s => s.SetProperty(i => i.who, nobody))} {Ids(db.Issues.Where(i => i.who == nobody))}");
            Try("removed", () => $"{db.Issues.Where(i => i.who == nobody).ExecuteDelete()} {db.Issues.Count()}");
        }
        """;

    internal const string OptionalsAsked =
        "Some(ada): 1,4 not 2,3 other way 1,4\nNone: 3 not 1,2,4 other way 3\nSome(ada): 1,4 not 2,3 other way 1,4\nSome(eve):  not 1,2,3,4 other way \n" +
        "points Some(7): 1,3 not 2,4\npoints None: 2 not 1,3,4\na newtype, True: 1,4 not 2,3\na newtype, False: 3 not 1,2,4\n" +
        "an enum, Some(High): 1,4 not 2,3\nan enum, None: 2 not 1,3,4\na date, True: 1,3\na date, False: 2,4\n" +
        "a field: 3 2\na function's: 3 2\nwritten out: 3 2\na group's key: 1 2\na selected column: 1 1 3\nNone for any: 1,2,3,4 1,4\nwith others: 1,3\ntwo columns: 1,4\nin a select: False,False,True,False\n" +
        "counted: 1 True\nasync: 1\na row's value: bob\na query in another, None: 1,3 3 3,3\na query in another, Some(ada): 1,3,4 1,4 1,1,4,4\n" +
        "in 2: 2,3 not 1,4 any 2,3 all 1,4\nin 1: 2 not 1,3,4 any 2 all 1,3,4\nin 1: 3 not 1,2,4 any 3 all 1,2,4\nin 0:  not 1,2,3,4 any  all 1,2,3,4\n" +
        "in others: 2,3 2,3 2,3\nin other types: 2,3 2,4 1,2,4\na row's value in: bob\nin one written out: 2,3 2,3 1,2,4\na group's key in: 1,1\nin a query: True True False False\n" +
        "or else: ada,bob,-,ada 7,0,7,9 False,True,True,False High,Low,Low,High 2026,2026,2026,2026\n" +
        "read: Read { id = 1, who = Some(ADA), length = 3 },Read { id = 2, who = Some(BOB), length = 3 },Read { id = 3, who = None, length = 0 },Read { id = 4, who = Some(ADA), length = 3 }\n" +
        "or another: ada,bob,three,ada\nwhere: 2,4 2,3 1,2,4 1,4 2,3\n" +
        "read as Some(ada): 1,4 not 2,3 in 1,2,4\nread as None: 3 not 1,2,4 in 2,3\nread as: 1,4 1,2,4 3\n" +
        "grouped: -1,ada2,bob1\na group's key, or else: -,ada,bob\nordered: 1,4,2,3\nsummed: 24 9\n" +
        "first or none: ada,bob,-,ada ada,bob,-,ada Some(ada),Some(bob),None,Some(ada)\n" +
        "a join: 1ada,2bob,4ada\na left join: 1ada,2bob,3,4ada\na left join, filtered: 2bob,3\na group join: ada2,bob0\njoined to itself: 1-1,1-4,2-2,3-,4-1,4-4\na group join to itself: 2,1,0,2\na group join, listed: 1,4;2\n" +
        "a missing row: 1Some(ada)Some(ada)False,2Some(bob)Some(bob)True,3NoneNoneFalse,4Some(ada)Some(ada)False\nmissing: False,False,False,True\nnot missing: False,True,True,True\nmissing, or Some(ada): False,False,True,True\nmissing, or None: False,False,False,True\n" +
        "a missing row alone: 1\na missing row's optional: ada-0,bobbob0\na missing row, by a plain key: 1ada,2bob,3-,4ada\na missing row, sorted and grouped: -1,ada2\na right join: 1ada,2-,3-,4ada\na right join, by a plain key: 1ada,2bob,3-,4ada\nchanged: 1 2 1,4\nremoved: 2 2\n";

    [Fact]
    public void An_optional_column_is_compared_with_an_optional_value()
    {
        Assert.Equal(OptionalsAsked, Run("""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading.Tasks;
            using Microsoft.EntityFrameworkCore;

            fn Open() => Tracker {
                let db = Tracker(DbContextOptionsBuilder<Tracker>().UseSqlite("Data Source=:memory:").Options);
                db.Database.OpenConnection();
                let _ = db.Database.EnsureCreated();
                db
            }

            """ + Optionals));
    }

    /// <summary>The SQL is what would be written by hand, and a compiled query, given its value later, has it too.</summary>
    [Fact]
    public void An_optional_value_is_a_parameter_or_IS_NULL()
    {
        var output = Run(Shop + """
            async fn Main() {
                using let shop = await Open();
                for wanted in [Some("ada@example.com"), None] {
                    let sql = shop.Customers.Where(c => c.email == wanted).ToQueryString();
                    PrintLine(sql.Substring(sql.IndexOf("WHERE")));
                }
                let sql = shop.Customers.Where(c => (c.email ?? "none") == "none").OrderBy(c => c.email?.Length).Select(c => c.email ?? "-").ToQueryString();
                PrintLine(string.Join(" ", sql.Split("\n").Select(l => l.Trim())));
                let orElse = EF.CompileQuery<Shop, string?, int>((db, wanted) => db.Customers.Count(c => (c.email ?? "-") == (wanted ?? "-")));
                let compiled = EF.CompileQuery<Shop, string?, int>((db, wanted) => db.Customers.Count(c => c.email == wanted));
                let later = EF.CompileAsyncQuery<Shop, string?, int>((db, wanted) => db.Customers.Count(c => c.email != wanted));
                let among = EF.CompileQuery<Shop, System.Collections.Generic.List<string?>, int>((db, wanted) => db.Customers.Count(c => wanted.Contains(c.email)));
                let either = EF.CompileQuery<Shop, string?, int>((db, wanted) => db.Customers.Count(c => [wanted, Some("ada@example.com")].Contains(c.email)));
                let any = EF.CompileQuery<Shop, string?, int>((db, wanted) => db.Customers.Count(c => wanted == None || c.email == wanted));
                for wanted in [Some("ada@example.com"), None, Some("eve@example.com")] {
                    PrintLine($"{compiled(shop, wanted)} {await later(shop, wanted)} {any(shop, wanted)} {among(shop, [wanted])} {either(shop, wanted)} {orElse(shop, wanted)}");
                }
            }
            """);
        Assert.Equal("WHERE \"c\".\"email\" = @Nullable\nWHERE \"c\".\"email\" IS NULL\n" +
            "SELECT CASE WHEN \"c\".\"email\" IS NOT NULL THEN \"c\".\"email\" ELSE '-' END FROM \"Customers\" AS \"c\" WHERE CASE WHEN \"c\".\"email\" IS NOT NULL THEN \"c\".\"email\" ELSE 'none' END = 'none' ORDER BY CASE WHEN \"c\".\"email\" IS NOT NULL THEN length(\"c\".\"email\") END\n" +
            "1 1 1 1 1 1\n1 1 2 1 2 1\n0 2 0 0 1 0\n", output);
    }

    [Fact]
    public void A_key_or_index_naming_a_missing_field_is_an_error()
    {
        var text = """
            class Customer(id: int) { public let id = id; mut secret = 0; }
            record Order(id: int, total: decimal);

            database Shop {
                table Customers: Customer key secret;
                table Orders: Order key id index (id, totl);
            }

            fn Main() { }
            """;
        var errors = Compile(text).Diagnostics.OrderBy(d => d.Span.Start).ToList();
        Assert.Equal(
            [
                ("PIP0503", text.IndexOf("secret;", StringComparison.Ordinal)),
                ("PIP0503", text.IndexOf("totl", StringComparison.Ordinal)),
            ],
            errors.Select(e => (e.Code, e.Span.Start)));
        Assert.Contains("'Customer' has no public field or property 'secret'", errors[0].Message);
        Assert.Contains("'Order' has no field 'totl'", errors[1].Message);
    }

    /// <summary>Records and classes with newtype keys, the table referred to declared after the one referring to it.</summary>
    private const string Library = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading.Tasks;
        using Microsoft.EntityFrameworkCore;

        newtype AuthorId = int;
        class Author(id: AuthorId, name: string) {
            public let id = id;
            public mut name = name;
            public let books: List<Book> = [];
        }
        record Book(id: int, authorId: AuthorId, title: string);
        record Page(bookId: int, number: int);
        record Note(id: int, bookId: int, page: int, text: string);

        database Library {
            table Notes: Note key id foreign key (bookId, page) references Pages;
            table Pages: Page key (bookId, number) foreign key bookId references Books on delete cascade;
            table Books: Book key id foreign key authorId references Authors;
            table Authors: Author key id;
        }

        fn Open() => Library {
            let db = Library(DbContextOptionsBuilder<Library>().UseSqlite("Data Source=:memory:").Options);
            db.Database.OpenConnection();
            let _ = db.Database.EnsureCreated();
            db
        }

        /// Whether the database takes the change, on a context that remembers nothing after it.
        fn Try(db: Library, what: string, change: Action<Library>) {
            change(db);
            try {
                let _ = db.SaveChanges();
                PrintLine($"{what}: saved");
            } catch (e: DbUpdateException) {
                PrintLine($"{what}: refused");
            }
            db.ChangeTracker.Clear();
        }

        """;

    [Fact]
    public void A_foreign_key_refuses_a_row_with_no_parent_and_removing_one_referred_to()
    {
        var output = Run(Library + """
            fn Main() {
                using let db = Open();
                Try(db, "a book by nobody", db => { db.Books.Add(Book(1, AuthorId(9), "Lost")); });
                Try(db, "an author, with a book in the list", db => {
                    let ann = Author(AuthorId(0), "Ann");
                    ann.books.Add(Book(1, AuthorId(0), "Tea"));
                    db.Authors.Add(ann);
                });
                // In the order that refers forwards: saved in the order the foreign keys need.
                Try(db, "a note, its page", db => { db.Notes.Add(Note(1, 1, 2, "!")); db.Pages.Add(Page(1, 2)); db.Pages.Add(Page(1, 3)); });
                Try(db, "a note on no page", db => { db.Notes.Add(Note(2, 1, 9, "?")); });
                Try(db, "remove an author with books", db => { db.Authors.Remove(db.Authors.Single()); });
                Try(db, "remove a book whose page has a note", db => { db.Books.Remove(db.Books.Single()); });
                PrintLine($"{db.Authors.Include(a => a.books).Single().books.Count} book, {db.Pages.Count()} pages");
                db.ChangeTracker.Clear();
                Try(db, "remove the note", db => { db.Notes.Remove(db.Notes.Single()); });
                Try(db, "then the book", db => { db.Books.Remove(db.Books.Single()); });
                PrintLine($"{db.Pages.Count()} pages");
            }
            """);
        Assert.Equal("a book by nobody: refused\nan author, with a book in the list: saved\na note, its page: saved\na note on no page: refused\n" +
                     "remove an author with books: refused\nremove a book whose page has a note: refused\n1 book, 2 pages\n" +
                     "remove the note: saved\nthen the book: saved\n0 pages\n", output);
    }

    /// <summary>
    /// Every kind of refusal, on a database <c>Open()</c> makes: DatabaseServerTests runs it on PostgreSQL and SQL Server,
    /// which say what they refused in ways of their own, and it answers the same.
    /// </summary>
    internal const string Refusals = """
        newtype ProjectId = int;
        newtype IssueId = int;
        record Project(id: ProjectId, code: string);
        record Issue(id: IssueId, projectId: ProjectId, title: string, parentId: IssueId?, badge: int?);
        record Comment(id: int, issueId: IssueId);
        record Seat(row: int, number: int);
        record Ticket(id: int, row: int, number: int);
        record Note(id: int, issueId: IssueId, text: string, revision: long);

        database Tracker {
            table Projects: Project key id unique code;
            table Issues: Issue key id unique (projectId, title) unique badge
                foreign key projectId references Projects on delete cascade
                foreign key parentId references Issues;
            table Comments: Comment key id foreign key issueId references Issues;
            table Seats: Seat key (row, number);
            table Tickets: Ticket foreign key (row, number) references Seats;
            table Notes: Note key id version revision foreign key issueId references Issues on delete cascade;
        }

        fn Explain(refusal: TrackerRefusal) => string = match refusal {
            ProjectsIdTaken => "project id taken",
            ProjectsCodeTaken => "code taken",
            IssuesIdTaken => "issue id taken",
            IssuesProjectIdTitleTaken => "title taken",
            IssuesBadgeTaken => "badge taken",
            IssuesProjectIdMissing => "no such project",
            IssuesParentIdMissing => "no such parent",
            IssuesInUse(by) => $"issue used by {by}",
            CommentsIdTaken => "comment id taken",
            CommentsIssueIdMissing => "no such issue",
            SeatsRowNumberTaken => "seat taken",
            SeatsInUse(by) => $"seat used by {by}",
            TicketsKeyTaken => "ticket id taken",
            TicketsRowNumberMissing => "no such seat",
            NotesIdTaken => "note id taken",
            NotesIssueIdMissing => "no such issue for a note",
            NotesChanged => "note changed by someone else",
            RowGone(table) => $"gone from {table}",
        };

        async fn Try(what: string, change: Action<Tracker>) => Task {
            using let db = Open();
            change(db);
            match await db.TrySaveChangesAsync() {
                Ok(rows) => PrintLine($"{what}: {rows}"),
                Err(refusal) => PrintLine($"{what}: {Explain(refusal)}"),
            }
        }

        fn NewIssue(project: int, title: string, parent: IssueId? = null, badge: int? = null) => Issue =
            Issue(IssueId(0), ProjectId(project), title, parent, badge);

        async fn Main() => Task {
            {
                using let db = Open();
                db.Projects.Add(Project(ProjectId(0), "WEB"));
                let _ = await db.SaveChangesAsync();
                db.Projects.Add(Project(ProjectId(0), "API"));
                let _ = await db.SaveChangesAsync();
                db.Issues.Add(NewIssue(1, "crash", null, Some(7)));
                let _ = await db.SaveChangesAsync();
                db.Comments.Add(Comment(0, IssueId(1)));
                db.Seats.Add(Seat(1, 1));
                db.Seats.Add(Seat(1, 2));
                db.Tickets.Add(Ticket(0, 1, 1));
                let _ = await db.SaveChangesAsync();
            }
            await Try("a taken code", db => { db.Projects.Add(Project(ProjectId(0), "WEB")); });
            await Try("one of several", db => { for n in 1..6 { db.Projects.Add(Project(ProjectId(0), $"P{n}")); } db.Projects.Add(Project(ProjectId(0), "API")); });
            await Try("a code naming another index", db => { db.Projects.Add(Project(ProjectId(0), "IX_Issues_projectId_title")); db.Projects.Add(Project(ProjectId(0), "IX_Issues_projectId_title")); });
            await Try("a taken title", db => { db.Issues.Add(NewIssue(1, "crash")); });
            await Try("a taken badge", db => { db.Issues.Add(NewIssue(2, "slow", null, Some(7))); });
            await Try("no badge, twice", db => { db.Issues.Add(NewIssue(2, "slow")); db.Issues.Add(NewIssue(2, "late")); });
            await Try("a taken seat", db => { db.Seats.Add(Seat(1, 1)); });
            await Try("no project", db => { db.Issues.Add(NewIssue(99, "lost")); });
            await Try("no project, one of several", db => { db.Issues.Add(NewIssue(1, "a")); db.Issues.Add(NewIssue(99, "b")); db.Issues.Add(NewIssue(1, "c")); });
            await Try("no parent", db => { db.Issues.Add(NewIssue(1, "lost", Some(IssueId(99)))); });
            await Try("no seat", db => { db.Tickets.Add(Ticket(0, 1, 9)); });
            await Try("a seat in use", db => { db.Seats.Remove(Seat(1, 1)); });
            await Try("an issue in use", db => { db.Issues.Remove(db.Issues.AsNoTracking().Single(i => i.id == IssueId(1))); });
            await Try("an issue in use, its comment loaded", db => { let _ = db.Comments.ToList(); db.Issues.Remove(db.Issues.Single(i => i.id == IssueId(1))); });
            await Try("a project whose issue is in use", db => { db.Projects.Remove(Project(ProjectId(1), "WEB")); });
            await Try("that, all loaded", db => { let _ = db.Comments.ToList(); let _ = db.Issues.ToList(); db.Projects.Remove(db.Projects.Single(p => p.id == ProjectId(1))); });
            await Try("a removal, and no project", db => { db.Seats.Remove(Seat(1, 2)); db.Issues.Add(NewIssue(99, "lost")); });
            await Try("an issue in use, and a good comment", db => { db.Issues.Remove(db.Issues.AsNoTracking().Single(i => i.id == IssueId(1))); db.Comments.Add(Comment(0, db.Issues.AsNoTracking().First(i => i.id != IssueId(1)).id)); });
            await Try("a change to nothing", db => { db.Projects.Update(Project(ProjectId(99), "GONE")); });
            await Try("a removal of nothing", db => { db.Seats.Remove(Seat(9, 9)); });
            {
                using let db = Open();
                for text in ["one", "two", "three"] {
                    db.Notes.Add(Note(0, IssueId(1), text, 0L));
                    let _ = await db.SaveChangesAsync();
                }
            }
            await Try("a note", db => { db.Notes.Update(Note(1, IssueId(1), "first", 0L)); });
            await Try("it, changed since", db => { db.Notes.Update(Note(1, IssueId(1), "late", 0L)); });
            await Try("it, read again", db => { db.Notes.Update(Note(1, IssueId(1), "second", 1L)); });
            await Try("removing it, changed since", db => { db.Notes.Remove(Note(1, IssueId(1), "first", 1L)); });
            await Try("one of several notes changed since", db => { for n in 1..3 { db.Notes.Update(Note(n, IssueId(1), "all", 0L)); } });
            await Try("a note that's gone", db => { db.Notes.Update(Note(99, IssueId(1), "none", 0L)); });
            await Try("removing a note that's gone", db => { db.Notes.Remove(Note(99, IssueId(1), "none", 0L)); });
            await Try("a note of no issue", db => { db.Notes.Update(Note(2, IssueId(99), "lost", 0L)); });
            {
                using let db = Open();
                using let transaction = await db.Database.BeginTransactionAsync();
                db.Notes.Update(Note(1, IssueId(1), "late", 0L));
                PrintLine($"a note in a transaction: {db.TrySaveChanges()}");
                db.ChangeTracker.Clear();
                db.Notes.Update(Note(1, IssueId(1), "third", 2L));
                PrintLine($"then: {db.TrySaveChanges()}");
                await transaction.CommitAsync();
                PrintLine(string.Join(", ", db.Notes.AsNoTracking().OrderBy(n => n.id).Select(n => n.text + " " + n.revision.ToString())));
            }
            {
                using let db = Open();
                using let transaction = await db.Database.BeginTransactionAsync();
                db.Issues.Add(NewIssue(99, "lost"));
                PrintLine($"in a transaction: {db.TrySaveChanges()}");
                db.ChangeTracker.Clear();
                db.Projects.Add(Project(ProjectId(0), "NEW"));
                PrintLine($"then: {db.TrySaveChanges()}");
                await transaction.CommitAsync();
                PrintLine(db.Projects.Count());
                db.Comments.Add(Comment(0, IssueId(1)));
                try { let _ = await db.TrySaveChangesAsync(System.Threading.CancellationToken(true)); } catch (e: OperationCanceledException) { PrintLine("cancelled"); }
            }
        }
        """;

    internal const string Refused =
        "a taken code: code taken\none of several: code taken\na code naming another index: code taken\na taken title: title taken\na taken badge: badge taken\n" +
        "no badge, twice: 2\na taken seat: seat taken\nno project: no such project\nno project, one of several: no such project\nno parent: no such parent\n" +
        "no seat: no such seat\na seat in use: seat used by Tickets\nan issue in use: issue used by Comments\nan issue in use, its comment loaded: issue used by Comments\n" +
        "a project whose issue is in use: issue used by Comments\nthat, all loaded: issue used by Comments\na removal, and no project: no such project\n" +
        "an issue in use, and a good comment: issue used by Comments\n" +
        "a change to nothing: gone from Projects\na removal of nothing: gone from Seats\n" +
        "a note: 1\nit, changed since: note changed by someone else\nit, read again: 1\nremoving it, changed since: note changed by someone else\n" +
        "one of several notes changed since: note changed by someone else\na note that's gone: gone from Notes\nremoving a note that's gone: gone from Notes\n" +
        "a note of no issue: no such issue for a note\na note in a transaction: Err(NotesChanged)\nthen: Ok(1)\nthird 3, two 0, three 0\n" +
        "in a transaction: Err(IssuesProjectIdMissing)\nthen: Ok(1)\n3\ncancelled\n";

    [Fact]
    public void A_refused_save_is_an_error_naming_what_refused_it()
    {
        var file = Path.Combine(Path.GetTempPath(), $"piper-refusals-{Guid.NewGuid():N}.db").Replace('\\', '/');
        try
        {
            Assert.Equal(Refused, Run("""
                using System;
                using System.Linq;
                using System.Threading.Tasks;
                using Microsoft.EntityFrameworkCore;

                fn Open() => Tracker {
                    let db = Tracker(DbContextOptionsBuilder<Tracker>().UseSqlite("Data Source=$FILE;Pooling=False").Options);
                    let _ = db.Database.EnsureCreated();
                    db
                }

                """.Replace("$FILE", file) + Refusals));
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>What the declaration doesn't say, such as a column of SQL's own or Piper's tables, still throws.</summary>
    [Fact]
    public void A_save_refused_by_something_undeclared_still_throws()
    {
        var output = Run("""
            using System;
            using System.Linq;
            using Microsoft.EntityFrameworkCore;

            record Item(id: int, code: string, shelf: int);
            database Shop { table Items: Item key id unique code; outbox; }

            fn Main() {
                using let db = Shop(DbContextOptionsBuilder<Shop>().UseSqlite("Data Source=:memory:").Options);
                db.Database.OpenConnection();
                let _ = db.Database.EnsureCreated();
                let _ = db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX Mine ON Items (shelf); CREATE TRIGGER Full BEFORE INSERT ON Items WHEN NEW.id > 5 BEGIN SELECT RAISE(ABORT, 'full'); END");
                db.Items.Add(Item(1, "tea", 1));
                PrintLine(db.TrySaveChanges());
                for item in [Item(2, "jam", 1), Item(6, "oats", 2)] {
                    db.ChangeTracker.Clear();
                    db.Items.Add(item);
                    try { PrintLine(db.TrySaveChanges()); } catch (e: DbUpdateException) { PrintLine(e.InnerException?.Message ?? ""); }
                }
            }
            """);
        Assert.Equal("Ok(1)\nSQLite Error 19: 'UNIQUE constraint failed: Items.shelf'.\nSQLite Error 19: 'full'.\n", output);
    }

    [Fact]
    public void Two_refusals_of_one_name_are_an_error()
    {
        var error = Assert.Single(Compile("record Item(id: int, a: int, bC: int, aB: int, c: int);\ndatabase Shop { table Items: Item key id unique (a, bC) unique (aB, c); }\nfn Main() { }\n").Diagnostics);
        Assert.StartsWith("'ShopRefusal.ItemsABCTaken' would be both table Items's unique (a, bC) and table Items's unique (aB, c): rename a table or a column.", error.Message);
    }

    /// <summary>No two rows have the same values, but any number have None in one of the columns.</summary>
    [Fact]
    public void A_unique_column_refuses_a_second_row_with_its_value()
    {
        var output = Run("""
            using System;
            using System.Linq;
            using Microsoft.EntityFrameworkCore;

            newtype ItemId = int;
            record Item(id: ItemId, code: string, shelf: int, place: int?);
            database Shop { table Items: Item key id unique code unique (shelf, place) index shelf; }

            fn Try(db: Shop, code: string, shelf: int, place: int?) {
                db.Items.Add(Item(ItemId(0), code, shelf, place));
                try { let _ = db.SaveChanges(); PrintLine($"{code}: saved"); } catch (e: DbUpdateException) { PrintLine($"{code}: refused"); }
                db.ChangeTracker.Clear();
            }

            fn Main() {
                using let db = Shop(DbContextOptionsBuilder<Shop>().UseSqlite("Data Source=:memory:").Options);
                db.Database.OpenConnection();
                let _ = db.Database.EnsureCreated();
                Try(db, "tea", 1, Some(1));
                Try(db, "tea", 2, Some(1));
                Try(db, "jam", 1, Some(1));
                Try(db, "rice", 1, Some(2));
                Try(db, "salt", 1, None);
                Try(db, "oats", 1, None);
            }
            """);
        Assert.Equal("tea: saved\ntea: refused\njam: refused\nrice: saved\nsalt: saved\noats: saved\n", output);
    }

    [Theory]
    [InlineData("unique code index code", "'unique' makes an index on 'code' in table 'Items' too: leave out the 'index'.")]
    [InlineData("unique code unique code", "'code' is unique already in table 'Items': leave this one out.")]
    [InlineData("unique id", "'id' is the key of table 'Items', which is unique already: leave out the 'unique'.")]
    [InlineData("unique (code, shelf) index code", null)]
    [InlineData("unique cod", "'Item' has no field 'cod', which table 'Items' names.")]
    public void A_unique_that_adds_nothing_is_a_warning_and_one_that_cant_be_an_error(string clause, string? message)
    {
        var diagnostics = Compile($"record Item(id: int, code: string, shelf: int);\ndatabase Shop {{ table Items: Item key id {clause}; }}\nfn Main() {{ }}\n").Diagnostics;
        if (message is null)
            Assert.Empty(diagnostics);
        else
            Assert.StartsWith(message, Assert.Single(diagnostics).Message);
    }

    /// <summary>A row changed or removed since it was read is refused, a class's or a record's, and its version counts the changes saved.</summary>
    [Fact]
    public void A_version_refuses_a_change_to_a_row_someone_else_has_changed()
    {
        var output = Run("""
            using System;
            using System.Linq;
            using System.Threading.Tasks;
            using Microsoft.EntityFrameworkCore;

            newtype IssueId = int;
            class Issue(id: IssueId, title: string) {
                public let id = id;
                public mut title = title;
                public let revision = 0;
            }
            record Label(id: int, text: string, changes: long);
            record Plain(id: int, text: string);
            database Shop {
                table Issues: Issue key id version revision;
                table Labels: Label key id version changes;
                table Plains: Plain key id;
            }

            fn Open() => Shop {
                let db = Shop(DbContextOptionsBuilder<Shop>().UseSqlite("Data Source=versions;Mode=Memory;Cache=Shared").Options);
                db.Database.OpenConnection();
                db
            }

            async fn Try(what: string, db: Shop) => Task {
                try { PrintLine($"{what}: saved {await db.SaveChangesAsync()}"); } catch (e: DbUpdateConcurrencyException) { PrintLine($"{what}: refused"); }
            }

            async fn Main() {
                using let mine = Open();
                using let theirs = Open();
                let _ = mine.Database.EnsureCreated();
                let added = Issue(IssueId(0), "new");
                mine.Issues.Add(added);
                mine.Labels.Add(Label(1, "red", 0L));
                mine.Plains.Add(Plain(1, "plain"));
                await Try("added", mine);

                let issue = theirs.Issues.Single();
                added.title = "mine";
                issue.title = "theirs";
                await Try("the first", mine);
                await Try("the second", theirs);
                PrintLine($"in memory: {added.revision} and {issue.revision}");
                await Try("the second again", theirs);
                try { let _ = theirs.SaveChanges(); } catch (e: DbUpdateConcurrencyException) { PrintLine($"not async: refused, still {issue.revision}"); }
                await theirs.Entry(issue).ReloadAsync();
                PrintLine($"read again: {issue.title} {issue.revision}");
                issue.title = "theirs";
                await Try("the second, read again", theirs);

                added.title = "mine";
                await Try("changed to what it was", mine);
                mine.Issues.Remove(added);
                await Try("removing one changed", mine);
                mine.ChangeTracker.Clear();
                PrintLine(string.Join(", ", mine.Issues.AsNoTracking().Select(i => i.title + " " + i.revision.ToString())));

                mine.Labels.Update(Label(1, "blue", 0L));
                await Try("a record sent back", mine);
                mine.ChangeTracker.Clear();
                mine.Labels.Update(Label(1, "green", 0L));
                mine.Plains.Update(Plain(1, "changed with it"));
                await Try("one sent back late", mine);
                mine.ChangeTracker.Clear();
                PrintLine($"{mine.Labels.AsNoTracking().Single()} {mine.Plains.AsNoTracking().Single()}");
                mine.Plains.Update(Plain(1, "with no version"));
                await Try("a table without one", mine);
            }
            """);
        Assert.Equal("""
            added: saved 3
            the first: saved 1
            the second: refused
            in memory: 1 and 0
            the second again: refused
            not async: refused, still 0
            read again: mine 1
            the second, read again: saved 1
            changed to what it was: saved 0
            removing one changed: refused
            theirs 2
            a record sent back: saved 1
            one sent back late: refused
            Label { id = 1, text = blue, changes = 1 } Plain { id = 1, text = plain }
            a table without one: saved 1

            """.ReplaceLineEndings("\n"), output);
    }

    [Theory]
    [InlineData("version revision", null)]
    [InlineData("version changes", null)]
    [InlineData("version revison", "'Item' has no public field or property 'revison', which table 'Items' names.")]
    [InlineData("version id", "'id' is in the key of table 'Items', which can't change, so it can't be its version: add a field for it.")]
    [InlineData("version title", "'title' counts the changes to a row of 'Items', so it must be an int or a long, not 'string'.")]
    [InlineData("version maybe", "'maybe' counts the changes to a row of 'Items', so it must be an int or a long, not 'int?'.")]
    [InlineData("version total", "'total' is computed, so it can't be the version of table 'Items', which is stored: make it a field, `public let total = 0;`.")]
    [InlineData("version loose", "'loose' is raised as a row is saved, and setting it yourself changes nothing, not even which version the save expects: make it `let`.")]
    [InlineData("version revision version changes", "Table 'Items' has a version already, 'revision'.")]
    public void A_version_is_a_number_of_the_rows_own(string clause, string? message)
    {
        var diagnostics = Compile($$"""
            class Item(id: int, title: string) {
                public let id = id;
                public let title = title;
                public let revision = 0;
                public let changes = 0L;
                public let maybe: int? = None;
                public mut loose = 0;
                prop total => int = 1;
            }
            database Shop { table Items: Item key id {{clause}}; }
            fn Main() { }
            """).Diagnostics;
        if (message is null)
            Assert.Empty(diagnostics);
        else
            Assert.StartsWith(message, Assert.Single(diagnostics).Message);
    }

    [Theory]
    [InlineData("foreign key ownerId references Peeple", "Peeple", "Shop has no table 'Peeple'.")]
    [InlineData("foreign key owner references People", "owner ", "'Item' has no field 'owner'")]
    [InlineData("foreign key shopId references People", "shopId ", "'shopId' is a ShopId, but 'People' is identified by 'id', a PersonId, so it can't refer to one.")]
    [InlineData("foreign key giverId references Shops", "giverId ", "'giverId' is a PersonId?, but 'Shops' is identified by 'id', a ShopId, so it can't refer to one.")]
    [InlineData("foreign key (ownerId, shopId) references People", "People;", "'People' is identified by (id), so a foreign key to it needs 1 column, not 2.")]
    [InlineData("foreign key ownerId references Keyless", "Keyless;", "'Keyless' has no key to refer to")]
    [InlineData("foreign key ownerId references People foreign key ownerId references People", "foreign key ownerId references People;", "There's already a foreign key on 'ownerId' in table 'Items'.")]
    [InlineData("foreign key ownerId references People on delete set null", "ownerId ", "'ownerId' isn't optional, so 'on delete set null' can't clear it: make it `PersonId?`")]
    [InlineData("foreign key ownerId references People on delete nothing", "nothing", "Expected 'cascade'")]
    public void A_foreign_key_that_cant_be_is_an_error(string clause, string at, string message)
    {
        var text = $$"""
            newtype PersonId = int;
            newtype ShopId = int;
            record Item(id: int, ownerId: PersonId, shopId: ShopId, giverId: PersonId?);
            record Person(id: PersonId);
            record Store(id: ShopId);
            record Nameless(name: string);

            database Shop {
                table Items: Item key id {{clause}};
                table People: Person key id;
                table Shops: Store key id;
                table Keyless: Nameless;
            }

            fn Main() { }
            """;
        var error = Assert.Single(Compile(text).Diagnostics);
        Assert.Equal(("PIP0503", text.IndexOf(at, text.IndexOf("table Items", StringComparison.Ordinal), StringComparison.Ordinal)), (error.Code, error.Span.Start));
        Assert.Contains(message, error.Message);
    }

    /// <summary>
    /// Optional columns: None refers to nothing, and a row referred to is refused, cleared or removed as it says. Then
    /// joins by one, with newtype, int and string keys: a None joins nothing.
    /// </summary>
    [Fact]
    public void A_foreign_keys_column_can_be_optional()
    {
        var output = Run("""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using Microsoft.EntityFrameworkCore;

            newtype PersonId = int;
            record Person(id: PersonId, name: string);
            record Label(id: string);
            record Issue(id: int, ownerId: PersonId?, parentId: int?, labelId: string?);

            database Tracker {
                table Issues: Issue key id
                    foreign key ownerId references People on delete set null
                    foreign key parentId references Issues
                    foreign key labelId references Labels on delete cascade;
                table People: Person key id;
                table Labels: Label key id;
            }

            fn Try(db: Tracker, what: string, change: Action<Tracker>) {
                change(db);
                try { let _ = db.SaveChanges(); PrintLine($"{what}: saved"); } catch (e: DbUpdateException) { PrintLine($"{what}: refused"); }
                db.ChangeTracker.Clear();
            }

            fn Main() {
                using let db = Tracker(DbContextOptionsBuilder<Tracker>().UseSqlite("Data Source=:memory:").Options);
                PrintLine(db.Database.GenerateCreateScript().Split("CREATE INDEX").Length - 1);
                db.Database.OpenConnection();
                let _ = db.Database.EnsureCreated();
                Try(db, "people and labels", db => { db.People.Add(Person(PersonId(0), "Ann")); db.People.Add(Person(PersonId(0), "Bob")); db.Labels.Add(Label("bug")); });
                Try(db, "issues", db => {
                    db.Issues.Add(Issue(1, Some(PersonId(1)), None, None));
                    db.Issues.Add(Issue(2, Some(PersonId(2)), Some(1), None));
                    db.Issues.Add(Issue(3, None, None, Some("bug")));
                });
                Try(db, "owned by nobody there", db => { db.Issues.Add(Issue(4, Some(PersonId(9)), None, None)); });

                PrintLine(string.Join(", ", db.Issues.Join(db.People, i => i.ownerId, p => Some(p.id), (i, p) => p.name).ToList().Order()));
                PrintLine(string.Join(", ", db.Issues.Join(db.Issues, i => i.parentId, p => Some(p.id), (i, p) => i.id).ToList()));
                PrintLine(string.Join(", ", db.Labels.Join(db.Issues, l => Some(l.id), i => i.labelId, (l, i) => i.id).ToList()));
                PrintLine(string.Join(", ", db.People.Where(p => db.Issues.Any(i => i.ownerId == Some(p.id) && i.parentId != None)).Select(p => p.name).ToList()));
                PrintLine(string.Join(", ", db.Issues.Where(i => i.ownerId == Some(PersonId(1))).Select(i => i.id).ToList()));

                Try(db, "remove a parent", db => { db.Issues.Remove(db.Issues.Single(i => i.id == 1)); });
                Try(db, "remove an owner", db => { db.People.Remove(db.People.Single(p => p.name == "Bob")); });
                Try(db, "remove a label", db => { db.Labels.Remove(db.Labels.Single()); });
                PrintLine(string.Join(", ", db.Issues.OrderBy(i => i.id).ToList().Select(i => $"{i.id} {i.ownerId != None}")));
            }
            """);
        Assert.Equal("3\npeople and labels: saved\nissues: saved\nowned by nobody there: refused\nAnn, Bob\n2\n3\nBob\n1\n" +
                     "remove a parent: refused\nremove an owner: saved\nremove a label: saved\n1 True, 2 False\n", output);
    }

    /// <summary>A class's list can't be filled from an optional column, and makes no column of EF Core's own.</summary>
    [Fact]
    public void A_list_by_an_optional_foreign_key_is_left_empty()
    {
        var result = Compile("""
            using System.Collections.Generic;
            using System.Linq;
            using Microsoft.EntityFrameworkCore;

            class Person(id: int) { public let id = id; public mut items: List<Item> = []; }
            class Item(id: int, personId: int?) { public let id = id; public let personId = personId; }
            database Shop {
                table People: Person key id;
                table Items: Item key id index (personId, id) foreign key personId references People on delete set null;
            }
            fn Main() {
                using let db = Shop(DbContextOptionsBuilder<Shop>().UseSqlite("Data Source=:memory:").Options);
                PrintLine(db.Database.GenerateCreateScript().Replace("\r\n", "\n"));
            }
            """);
        Assert.Contains("'Person.items' is by a foreign key with an optional column, which EF Core can't fill it from, so it's left empty: query 'Items' instead.",
            Assert.Single(result.Diagnostics).Message);
        var script = Runner.Run(result.Files, references: result.References).Output;
        Assert.Contains("CONSTRAINT \"FK_Items_People_personId\" FOREIGN KEY (\"personId\") REFERENCES \"People\" (\"id\") ON DELETE SET NULL", script);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(script, "FOREIGN KEY"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(script, "CREATE INDEX"));
        Assert.DoesNotContain("PersonId", script);
    }

    /// <summary>Clearing a row reaches its table, but what refers to it isn't reached: as SQL Server decides it (tried).</summary>
    [Theory]
    [InlineData("table Bs: B key id foreign key aId references As on delete set null; table Cs: C key id foreign key bId references Bs on delete cascade foreign key aId references As on delete cascade;", false)]
    [InlineData("table Bs: B key id foreign key aId references As on delete cascade; table Cs: C key id foreign key bId references Bs on delete cascade foreign key aId references As on delete set null;", true)]
    [InlineData("table Bs: B key id foreign key selfId references Bs on delete set null; table Cs: C key id;", true)]
    public void Clearing_a_row_goes_no_further(string tables, bool warned)
    {
        var diagnostics = Compile($$"""
            record A(id: int);
            record B(id: int, aId: int?, selfId: int?);
            record C(id: int, bId: int, aId: int?);
            database Shop { table As: A key id; {{tables}} }
            fn Main() { }
            """).Diagnostics;
        Assert.Equal(warned ? 1 : 0, diagnostics.Count(d => d.Message.Contains("which SQL Server refuses to make")));
        Assert.Equal(warned ? 1 : 0, diagnostics.Length);
    }

    /// <summary>What SQL Server won't make: rows removed through a cycle, or by two paths. Refusing keys don't count.</summary>
    [Theory]
    [InlineData("", "", "", null)]
    [InlineData(" on delete cascade", "", " on delete cascade", null)]
    [InlineData(" on delete cascade", " on delete cascade", " on delete cascade", "Removing a row of 'Projects' would reach 'Notes' by two paths")]
    public void Cascades_reaching_a_table_twice_are_a_warning(string issues, string notes, string projects, string? message)
    {
        var diagnostics = Compile($$"""
            record Project(id: int);
            record Issue(id: int, projectId: int);
            record Note(id: int, issueId: int, projectId: int);
            database Tracker {
                table Projects: Project key id;
                table Issues: Issue key id foreign key projectId references Projects{{issues}};
                table Notes: Note key id foreign key issueId references Issues{{notes}} foreign key projectId references Projects{{projects}};
            }
            fn Main() { }
            """).Diagnostics;
        if (message is null)
            Assert.Empty(diagnostics);
        else
            Assert.Contains(message, Assert.Single(diagnostics).Message);
    }

    [Fact]
    public void A_cascade_to_the_same_table_is_a_warning()
    {
        var warning = Assert.Single(Compile("""
            record Folder(id: int, parentId: int);
            database Files { table Folders: Folder key id foreign key parentId references Folders on delete cascade; }
            fn Main() { }
            """).Diagnostics);
        Assert.Contains("Removing a row of 'Folders' would reach 'Folders' again, in a cycle, which SQL Server refuses to make", warning.Message);
    }

    /// <summary>EF Core relates the tables by the list alone, with a cascade nothing in the program says: declare it.</summary>
    [Theory]
    [InlineData("", "'Person.items' relates 'Items' to 'People' by EF Core's conventions")]
    [InlineData("foreign key ownerId references People foreign key makerId references People", "'Person.items' could be by any of the foreign keys from 'Items' to 'People', so it's left empty")]
    [InlineData("foreign key ownerId references People", null)]
    public void A_list_of_another_tables_rows_needs_one_foreign_key(string clause, string? message)
    {
        var text = $$"""
            using System.Collections.Generic;
            using System.Linq;
            using Microsoft.EntityFrameworkCore;

            class Person(id: int) { public let id = id; public mut items: List<Item> = []; }
            record Item(id: int, ownerId: int, makerId: int);
            database Shop {
                table People: Person key id;
                table Items: Item key id {{clause}};
            }
            fn Main() {
                using let db = Shop(DbContextOptionsBuilder<Shop>().UseSqlite("Data Source=:memory:").Options);
                PrintLine(db.Database.GenerateCreateScript().Split("REFERENCES").Length - 1);
            }
            """;
        var result = Compile(text);
        if (message is null)
            Assert.Empty(result.Diagnostics);
        else
            Assert.Contains(message, Assert.Single(result.Diagnostics).Message);
        if (clause.Length > 0)
        {
            var run = Runner.Run(result.Files, references: result.References);
            Assert.Equal((clause.Split("references").Length - 1).ToString(), run.Output.Trim());
        }
    }

    [Fact]
    public void A_table_declared_twice_is_an_error()
    {
        var text = """
            record Order(id: int);
            database Shop {
                table Orders: Order;
                table Orders: Order;
            }
            fn Main() { }
            """;
        var error = Assert.Single(Compile(text).Diagnostics);
        Assert.Contains("There's already a table 'Orders'", error.Message);
    }
}

// In the same collection as DataPluginTests, so the two don't run SQLite programs at once.
[Collection("data plugin")]
public class DataPluginSqlTests
{
    [Fact]
    public void Raw_sql_takes_its_holes_as_parameters()
    {
        var output = DataPluginTests.Run(DataPluginTests.Shop + """
            async fn Main() {
                using let shop = await Open();
                let customer = 1;
                let name = "Ada' or '1'='1";
                for o in await shop.Orders.Query(sql$"select * from Orders where customerId = {customer}").ToListAsync() { PrintLine(o.id); }
                // EF Core's own FromSql($"…"), whose holes are parameters too.
                PrintLine(await shop.Customers.FromSql($"select * from Customers where name = {name}").CountAsync());
                let ids = [1, 2];
                let none: string? = None;
                PrintLine(await shop.Orders.Query(sql$"select * from Orders where id in ({ids}) and note is not {none}").CountAsync());
                PrintLine(await shop.Query<string>(sql$"select name as Value from Customers where id = {2}").SingleAsync());
                PrintLine(await shop.ExecuteAsync(sql$"update Customers set name = {"Grace"} where id = {1}"));
                PrintLine(await shop.Customers.Where(c => c.id == 1).Select(c => c.name).SingleAsync());
            }
            """);
        Assert.Equal("1\n0\n1\nAlan\n1\nGrace\n", output);
    }

    [Theory]
    [InlineData("shop.Orders.FromSqlRaw($\"select * from Orders where id = {id}\")")]
    [InlineData("shop.Database.ExecuteSqlRaw($\"delete from Orders where id = {id}\")")]
    public void An_interpolated_string_given_to_a_raw_sql_method_is_a_warning(string call)
    {
        var result = DataPluginTests.Compile(DataPluginTests.Shop + $$"""
            async fn Main() {
                using let shop = await Open();
                let id = 1;
                let q = {{call}};
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        var warning = Assert.Single(result.Diagnostics);
        Assert.Equal(("PIP0405", DiagnosticSeverity.Warning), (warning.Code, warning.Severity));
    }
}
