using System.Collections.Immutable;
using Piper.Binding;
using Piper.Text;

namespace Piper.Tests;

/// <summary>
/// The compiler's model of sharing (<see cref="Sharing"/>): what's immutable, shareable between threads, or data to send
/// between processes, and the part named when something isn't. The plugins' checks ask it; their own tests cover what
/// they report.
/// </summary>
public class SharingTests
{
    private static readonly Lazy<ImmutableArray<TypeSymbol>> Types = new(() =>
    {
        var analysis = Compilation.Analyze([new SourceText("""
            using System.Collections.Generic;
            using System.Collections.Immutable;
            trait Shape { fn Area() => double; }
            record Point(x: int, y: int);
            record Order(id: int, lines: List<string>);
            record Tagged(at: System.DateTime, id: System.Guid, tags: ImmutableList<string>, maybe: int?);
            record Nested(order: Order);
            record Chain(value: int, next: Chain?);
            record Drawing(shape: Shape);
            record Many(points: Point[]);
            enum Message { Ping, Add(n: int), Bad(items: List<int>) }
            """, "main.piper")]);
        Assert.Empty(analysis.Diagnostics);
        return [.. analysis.Program.Types];
    });

    private static TypeSymbol Type(string name) => Types.Value.Single(t => t.Name == name);

    [Theory]
    [InlineData(SharingLevel.Immutable)]
    [InlineData(SharingLevel.Shareable)]
    [InlineData(SharingLevel.Data)]
    public void Builtins_records_enums_and_immutable_dotnet_types_are_every_level(SharingLevel level)
    {
        foreach (var type in new[] { TypeSymbol.Int, TypeSymbol.String, Type("Point"), Type("Tagged"), Type("Chain"),
                     ClrTypeSymbol.For(typeof(TimeSpan)), ClrTypeSymbol.For(typeof(DayOfWeek)) })
            Assert.Null(Sharing.Check(type, level));
    }

    [Theory]
    [InlineData("Order", "List<string>")]
    [InlineData("Nested", "List<string>")]
    [InlineData("Message", "List<int>")]
    [InlineData("Many", "Point[]")]
    public void The_part_that_can_change_is_named(string type, string part)
    {
        foreach (var level in Enum.GetValues<SharingLevel>())
            Assert.Equal(part, Sharing.Check(Type(type), level));
    }

    [Fact]
    public void A_trait_is_shareable_but_not_data()
    {
        Assert.True(Sharing.Is(Type("Drawing"), SharingLevel.Immutable));
        Assert.True(Sharing.Is(Type("Drawing"), SharingLevel.Shareable));
        Assert.Equal("Shape", Sharing.Check(Type("Drawing"), SharingLevel.Data));
    }

    [Fact]
    public void Types_known_shareable_here_count_as_shareable()
    {
        var order = Type("Order");
        Assert.NotNull(Sharing.Check(order, SharingLevel.Shareable));
        Assert.Null(Sharing.Check(Type("Nested"), SharingLevel.Shareable, new HashSet<TypeSymbol> { order }));
    }

    /// <summary>The types <paramref name="text"/> declares, by name, and what binding it reported.</summary>
    private static (Func<string, TypeSymbol> Type, ImmutableArray<Diagnostics.Diagnostic> Diagnostics) Bind(string text)
    {
        var analysis = Compilation.Analyze([new SourceText(text, "main.piper")]);
        return (name => analysis.Program.Types.Single(t => t.Name == name), analysis.Diagnostics);
    }

    [Fact]
    public void A_class_of_let_fields_is_as_shareable_as_what_they_hold_but_never_data()
    {
        var (type, _) = Bind("""
            using System.Collections.Generic;
            using System.Collections.Concurrent;
            record Point(x: int, y: int);
            class Fixed(origin: Point) { let scale = 2; }
            class Tally { let counts = ConcurrentDictionary<string, int>(); }
            class Names { let names: List<string> = []; fn Add(name: string) { names.Add(name); } }
            class Counter { mut count = 0; fn Add() { count += 1; } }
            """);
        Assert.True(Sharing.Is(type("Fixed"), SharingLevel.Immutable));
        Assert.True(Sharing.Is(type("Fixed"), SharingLevel.Shareable));
        Assert.Equal("Fixed", Sharing.Check(type("Fixed"), SharingLevel.Data));
        // A concurrent collection is shareable, but it still changes.
        Assert.True(Sharing.Is(type("Tally"), SharingLevel.Shareable));
        Assert.Equal("ConcurrentDictionary<string, int>", Sharing.Check(type("Tally"), SharingLevel.Immutable));
        Assert.Equal("List<string>", Sharing.Check(type("Names"), SharingLevel.Shareable));
        Assert.Equal("Counter with a mut field 'count'", Sharing.Check(type("Counter"), SharingLevel.Shareable));
    }

    [Fact]
    public void A_field_used_only_inside_a_lock_is_shareable_but_not_immutable()
    {
        var (type, diagnostics) = Bind("""
            using System.Collections.Generic;
            using System.Threading;
            class Store {
                let gate = Lock();
                let names: List<string> = [];
                mut count = 0;
                Store(first: string) { names.Add(first); count = 1; }   // a constructor runs before anything shares it
                fn Add(name: string) { lock gate { names.Add(name); count += 1; } }
                fn Count() => int { lock gate { return count; } }
            }
            """);
        Assert.Empty(diagnostics);
        Assert.True(Sharing.Is(type("Store"), SharingLevel.Shareable));
        // Not immutable: its lock, and what it guards, change.
        Assert.Equal("Lock", Sharing.Check(type("Store"), SharingLevel.Immutable));
    }

    [Theory]
    [InlineData("fn Peek() => int = count;", "a use outside the lock")]
    [InlineData("fn Later() => () => int { lock gate { return () => count; } }", "a lambda made inside the lock, run after it")]
    public void A_field_used_outside_a_lock_isnt_guarded(string method, string why)
    {
        var (type, _) = Bind($$"""
            using System.Threading;
            class Store {
                let gate = Lock();
                mut count = 0;
                fn Add() { lock gate { count += 1; } }
                {{method}}
            }
            """);
        Assert.True(Sharing.Check(type("Store"), SharingLevel.Shareable) == "Store with a mut field 'count'", why);
    }

    [Fact]
    public void A_static_field_holding_what_isnt_shareable_is_warned_about()
    {
        var text = """
            using System.Collections.Generic;
            using System.Threading;
            class Registry {
                static let names: List<string> = [];
                static fn Name(name: string) { names.Add(name); }
                static mut issued = 0;
                static let gate = Lock();
                static let guarded: List<string> = [];
                static fn Add(name: string) { lock gate { guarded.Add(name); } }
            }
            """;
        var warning = Assert.Single(Bind(text).Diagnostics);
        Assert.Equal(("PIP0421", Diagnostics.DiagnosticSeverity.Warning), (warning.Code, warning.Severity));
        Assert.Equal(text.IndexOf("names", StringComparison.Ordinal), warning.Span.Start);
        Assert.Contains("'names' is static, so every thread shares the one value, but it holds a List<string>", warning.Message);
    }

    [Fact]
    public void A_static_mut_changed_on_several_threads_is_a_data_race()
    {
        var diagnostics = Bind("""
            using System.Threading.Tasks;
            class Hits {
                static mut count = 0;
                static fn Count(items: int[]) {
                    Parallel.ForEach(items, (item) => { count += item; });
                }
            }
            """).Diagnostics;
        Assert.Equal("PIP0387", Assert.Single(diagnostics).Code);
    }

    private const string Vouched = """
        using System.Threading;
        using Piper.Runtime;

        // Safe by Interlocked, which the compiler can't see: so it says so.
        [Shareable]
        class Hits {
            mut count = 0;
            fn Hit() => int = Interlocked.Increment(ref count);
            fn Count() => int = Interlocked.Add(ref count, 0);
        }

        // Derived from a class vouched for: its own fields are checked, the base's aren't.
        class Named(name: string): Hits {
            mut last = "";
            fn Note(text: string) { last = text; }
        }

        class Registry {
            static let hits = Hits();
        }
        """;

    [Fact]
    public void A_class_marked_shareable_is_taken_on_trust_but_isnt_immutable()
    {
        var (type, diagnostics) = Bind(Vouched);
        Assert.Empty(diagnostics);   // the static field holding a Hits isn't reported
        Assert.True(Sharing.Is(type("Hits"), SharingLevel.Shareable));
        Assert.Equal("Hits with a mut field 'count'", Sharing.Check(type("Hits"), SharingLevel.Immutable));
        Assert.Equal("Hits", Sharing.Check(type("Hits"), SharingLevel.Data));
        Assert.Equal("Named with a mut field 'last'", Sharing.Check(type("Named"), SharingLevel.Shareable));
        Assert.Equal("[Shareable] Hits (safe on several threads, taken on trust)", LanguageServer.SymbolDisplay.Describe(type("Hits")));
    }

    [Fact]
    public void A_class_marked_shareable_compiles_and_runs()
    {
        var result = Compilation.Compile("using System.Threading.Tasks;\n" + Vouched + """

            fn Main() {
                let hits = Hits();
                Parallel.For(0, 1000, (i) => { hits.Hit(); });
                PrintLine(hits.Count());
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Empty(result.Diagnostics);
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("1000", run.Output.Trim());
    }

    private const string Changing = """
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Piper.Runtime;

        class Cart {
            mut total = 0;
            let items: List<string> = [];
            fn Add(item: string) { items.Add(item); }
            fn Count(n: int) { total += n; }
            fn AddTwice(item: string) { Add(item); Add(item); }   // changes it through another method
            fn Total() => int = total;
            fn Fill() { Parallel.For(0, 10, (i) => { Count(i); }); }
        }
        class Safe { let gate = Lock(); mut total = 0; fn Count(n: int) { lock gate { total += n; } } }
        [Shareable]
        class Hits { mut count = 0; fn Hit() { Interlocked.Increment(ref count); } }

        """;

    /// <summary>The data-race check knows which of a Piper class's methods change it, from what they do.</summary>
    [Theory]
    [InlineData("let cart = Cart(); Parallel.For(0, 10, (i) => { cart.Add($\"{i}\"); });", "'cart' is a Cart, whose Add changes its 'items'")]
    [InlineData("let cart = Cart(); Parallel.For(0, 10, (i) => { cart.Count(i); });", "'cart' is a Cart, whose Count changes its 'total'")]
    [InlineData("let cart = Cart(); Parallel.For(0, 10, (i) => { cart.AddTwice(\"x\"); });", "'cart' is a Cart, whose AddTwice changes its 'items'")]
    [InlineData("let cart = Cart(); Parallel.For(0, 10, (i) => { PrintLine(cart.Total()); });", null)]
    [InlineData("let cart = Cart(); let gate = Lock(); Parallel.For(0, 10, (i) => { lock gate { cart.Count(i); } });", null)]
    [InlineData("let safe = Safe(); Parallel.For(0, 10, (i) => { safe.Count(i); });", null)]
    [InlineData("let hits = Hits(); Parallel.For(0, 10, (i) => { hits.Hit(); });", null)]
    [InlineData("Parallel.For(0, 10, (i) => { let mine = Cart(); mine.Count(i); });", null)]
    public void Calling_a_method_that_changes_a_shared_object_on_several_threads_is_a_data_race(string body, string? warning)
    {
        var diagnostics = Bind(Changing + $"fn Main() {{ {body} }}").Diagnostics.Where(d => !d.Message.Contains("'this'")).ToList();
        if (warning is null)
        {
            Assert.Empty(diagnostics);
            return;
        }
        var race = Assert.Single(diagnostics);
        Assert.Equal(("PIP0387", Diagnostics.DiagnosticSeverity.Warning), (race.Code, race.Severity));
        Assert.Contains(warning, race.Message);
    }

    [Fact]
    public void A_method_changing_its_own_object_on_several_threads_is_a_data_race()
    {
        var race = Assert.Single(Bind(Changing).Diagnostics);
        Assert.Equal("PIP0387", race.Code);
        Assert.Contains("'this' is a Cart, whose Count changes its 'total'", race.Message);
    }
}
