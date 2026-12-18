namespace Piper.Tests;

/// <summary>Spreads that change a field of a record within the record: <c>{ ...order, address.city: "Leeds" }</c>.</summary>
public class NestedSpreadTests
{
    private const string Records = """
        record Geo(lat: double, lon: double);
        record Address(street: string, city: string, geo: Geo);
        record Order(id: int, address: Address, note: string?, previous: Address?);
        record Box<T>(item: T);

        """;

    private static (string Output, string CSharp) Run(string main)
    {
        var result = Compilation.Compile(Records + main);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        return (run.Output.ReplaceLineEndings("\n"), result.CSharp!);
    }

    private static List<string> Codes(string main) => [.. Compilation.Compile(Records + main).Diagnostics.Select(d => d.Code)];

    [Fact]
    public void A_nested_field_is_changed_in_a_copy_of_each_record_on_its_path()
    {
        var (output, csharp) = Run("""
            fn Main() {
                let order = Order(1, Address("1 High St", "York", Geo(53.9, -1.1)), None, None);
                let moved = { ...order, address.city: "Leeds", address.geo.lat: 53.8, id: 2 };
                PrintLine(moved.address);
                PrintLine(moved.id);
                PrintLine(order.address.city);
            }
            """);
        Assert.Equal("Address { street = 1 High St, city = Leeds, geo = Geo { lat = 53.8, lon = -1.1 } }\n2\nYork\n", output);
        // Updates of one record share its copy.
        Assert.Contains("order with { address = order.address with { city = \"Leeds\", geo = order.address.geo with { lat = 53.8 } }, id = 2 }", csharp);
    }

    [Fact]
    public void A_source_that_is_not_a_variable_is_evaluated_once()
    {
        var (output, _) = Run("""
            fn Load() => Order {
                PrintLine("loading");
                Order(1, Address("1 High St", "York", Geo(53.9, -1.1)), None, None)
            }
            fn Main() {
                let spread = 5;
                let fresh = { ...Load(), address.street: "2 Low St", address.geo.lon: -1.5 };
                PrintLine(fresh.address);
                PrintLine(spread);
            }
            """);
        Assert.Equal("loading\nAddress { street = 2 Low St, city = York, geo = Geo { lat = 53.9, lon = -1.5 } }\n5\n", output);
    }

    [Fact]
    public void A_generic_record_on_the_path_is_updated_as_instantiated()
    {
        var (output, _) = Run("""
            fn Main() {
                let box = Box(Geo(1.0, 2.0));
                PrintLine({ ...box, item.lon: 3.5 }.item);
            }
            """);
        Assert.Equal("Geo { lat = 1, lon = 3.5 }\n", output);
    }

    [Theory]
    // A field set whole and through its path, or twice through its path.
    [InlineData("PIP0308", "fn F(o: Order) => Order = { ...o, address: o.address, address.city: \"x\" };")]
    [InlineData("PIP0308", "fn F(o: Order) => Order = { ...o, address.city: \"x\", address: o.address };")]
    [InlineData("PIP0308", "fn F(o: Order) => Order = { ...o, address.city: \"x\", address.city: \"y\" };")]
    // A path with no value; a field that isn't a record, or is optional; a field that doesn't exist.
    [InlineData("PIP0515", "fn F(o: Order, city: string) => Order = { ...o, address.city };")]
    [InlineData("PIP0516", "fn F(o: Order) => Order = { ...o, id.value: 1 };")]
    [InlineData("PIP0516", "fn F(o: Order) => Order = { ...o, previous.city: \"x\" };")]
    [InlineData("PIP0212", "fn F(o: Order) => Order = { ...o, address.town: \"x\" };")]
    [InlineData("PIP0212", "fn F(o: Order) => Order = { ...o, place.city: \"x\" };")]
    // A value of the wrong type, at the end of the path.
    [InlineData("PIP0202","fn F(o: Order) => Order = { ...o, address.geo.lat: \"north\" };")]
    public void Wrong_nested_updates_are_errors(string code, string program) => Assert.Equal([code], Codes(program));

    [Fact]
    public void An_optional_field_is_reported_as_such()
    {
        var diagnostic = Assert.Single(Compilation.Compile(Records + "fn F(o: Order) => Order = { ...o, previous.city: \"x\" };").Diagnostics);
        Assert.StartsWith("'previous' is optional ('Address?')", diagnostic.Message);
    }

    private const string Board = """
        record Cell(state: string, worker: string, attempts: int);
        record View(current: int, done: int);
        record Board(job: int, cells: System.Collections.Immutable.ImmutableList<Cell>, workers: System.Collections.Immutable.ImmutableDictionary<string, View>,
            grid: System.Collections.Immutable.ImmutableList<System.Collections.Immutable.ImmutableList<int>>, plain: System.Collections.Generic.List<Cell>);
        record Site(name: string, board: Board);

        fn Start() => Board = Board(1,
            System.Collections.Immutable.ImmutableList.Create(Cell("idle", "", 0), Cell("idle", "", 0), Cell("idle", "", 0)),
            System.Collections.Immutable.ImmutableDictionary.Create<string, View>().Add("a", View(-1, 0)),
            System.Collections.Immutable.ImmutableList.Create(System.Collections.Immutable.ImmutableList.Create(1, 2), System.Collections.Immutable.ImmutableList.Create(3, 4)),
            []);

        """;

    [Fact]
    public void An_item_of_an_immutable_collection_is_changed_in_a_copy()
    {
        var (output, csharp) = Run(Board + """
            fn Key(k: string) => string { PrintLine($"key {k}"); k }

            fn Main() {
                let board = Start();
                let next = { ...board,
                    cells[1].state: "running", cells[1].worker: "a",
                    cells[2]: Cell("done", "b", 3),
                    workers[Key("a")].current: 1,
                    grid[1][0]: 30,
                    job: 2 };
                PrintLine(next.cells[1]);
                PrintLine(next.cells[2]);
                PrintLine(next.workers["a"]);
                PrintLine($"{next.grid[1][0]} {next.grid[1][1]} {next.job}");
                // The original is as it was, and so is an item not named.
                PrintLine($"{board.cells[1].state} {board.workers["a"].current} {board.grid[1][0]} {next.cells[0].state}");
                // Through a record, and from a source that isn't a variable.
                let site = { ...Site("x", board), board.cells[0].attempts: 9 };
                PrintLine(site.board.cells[0]);
            }
            """);
        Assert.Equal("""
            key a
            Cell { state = running, worker = a, attempts = 0 }
            Cell { state = done, worker = b, attempts = 3 }
            View { current = 1, done = 0 }
            30 4 2
            idle -1 3 idle
            Cell { state = idle, worker = , attempts = 9 }

            """, output);
        // Updates of one item share its copy, and of one collection a SetItem each.
        Assert.Contains(".SetItem(", csharp);
        Assert.Contains("with { state = \"running\", worker = \"a\" }", csharp);
    }

    [Theory]
    [InlineData("{ ...b, plain[0].state: \"x\" }", "PIP0420")]           // a List changes in place, so has no changed copy
    [InlineData("{ ...b, job[0]: 1 }", "PIP0420")]
    [InlineData("{ ...b, cells[0]: Cell(\"b\", \"\", 2), cells[0].state: \"c\" }", "PIP0308")]
    [InlineData("{ ...b, cells: b.cells, cells[0].state: \"c\" }", "PIP0308")]
    [InlineData("{ ...b, cells[0] }", "PIP0515")]
    [InlineData("{ ...b, cells[0].nope: 1 }", "PIP0212")]
    public void An_item_that_cant_be_updated_is_an_error(string spread, string code)
    {
        Assert.Contains(code, Codes(Board + $"fn F(b: Board) => Board = {spread};"));
    }
}
