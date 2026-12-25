using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Piper.Mcp;

namespace Piper.Tests;

/// <summary>`piper mcp`: the protocol, and what each tool answers.</summary>
public sealed class McpTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("piper-mcp-").FullName;
    private readonly List<IReadOnlyList<string>> _runs = [];
    private RunPiper _piper;

    public McpTests() => _piper = (arguments, _, _) =>
    {
        _runs.Add(arguments);
        return Task.FromResult((0, "ran", ""));
    };

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private const string Program = """
        enum Shape { Circle(r: double), Square(side: double) }

        /// The area of a shape.
        fn Area(shape: Shape) => double = match shape {
            Circle(r) => Pi(r),
            Square(side) => side * side,
        };

        fn Pi(r: double) => double = r * 3.0;

        record Order(id: int, total: double);

        fn Main() {
            let order = Order(1, Area(Shape.Circle(2.0)));
            PrintLine(order.total); // order
        }
        """;

    private void Write(string path, string text)
    {
        var full = Path.Combine(_directory, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private void WriteApp(string text = Program)
    {
        Write("app/piper.json", """{ "name": "app" }""");
        Write("app/main.piper", text);
    }

    private PiperMcpServer Server(bool trusted = false) => new(new McpTools(_directory, trusted, (a, f, c) => _piper(a, f, c)));

    private static JsonObject Request(string method, JsonObject? parameters = null) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = parameters };

    private async Task<(string Text, bool IsError)> CallAsync(string tool, JsonObject arguments, bool trusted = false, CancellationToken cancellation = default)
    {
        var response = await Server(trusted).HandleAsync(Request("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments }), cancellation);
        var result = response!["result"]!;
        return (Assert.Single(result["content"]!.AsArray())!["text"]!.GetValue<string>(), result["isError"]!.GetValue<bool>());
    }

    private async Task<JsonNode> AskAsync(string tool, JsonObject arguments, bool trusted = false)
    {
        var (text, isError) = await CallAsync(tool, arguments, trusted);
        Assert.False(isError, text);
        return JsonNode.Parse(text)!;
    }

    private async Task<string> RefusedAsync(string tool, JsonObject arguments, bool trusted = false)
    {
        var (text, isError) = await CallAsync(tool, arguments, trusted);
        Assert.True(isError, text);
        return text;
    }

    private static JsonObject Meta(string version) => new()
    {
        ["_meta"] = new JsonObject { ["io.modelcontextprotocol/protocolVersion"] = version, ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject() },
    };

    // The protocol

    [Theory]
    [InlineData("2025-06-18", "2025-06-18")]
    [InlineData("1999-01-01", "2025-11-25")]
    public async Task A_client_that_shakes_hands_gets_its_version_or_the_newest(string asked, string given)
    {
        var response = await Server().HandleAsync(Request("initialize", new JsonObject { ["protocolVersion"] = asked }));
        Assert.Equal(given, response!["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.NotNull(response["result"]!["capabilities"]!["tools"]);
        Assert.Equal("piper", response["result"]!["serverInfo"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_client_that_does_not_shake_hands_discovers_the_server()
    {
        var found = (await Server().HandleAsync(Request("server/discover", Meta(PiperMcpServer.Current))))!["result"]!;
        Assert.Equal("complete", found["resultType"]!.GetValue<string>());
        Assert.Equal(PiperMcpServer.Current, Assert.Single(found["supportedVersions"]!.AsArray())!.GetValue<string>());

        var tools = (await Server().HandleAsync(Request("tools/list", Meta(PiperMcpServer.Current))))!["result"]!;
        Assert.Equal("complete", tools["resultType"]!.GetValue<string>());
        Assert.True(tools["ttlMs"]!.GetValue<int>() > 0);
        Assert.Contains(tools["tools"]!.AsArray(), t => t!["name"]!.GetValue<string>() == "diagnostics");
    }

    [Fact]
    public async Task Protocol_errors_have_their_codes()
    {
        async Task<JsonNode> Error(JsonObject request) => (await Server().HandleAsync(request))!["error"]!;

        var version = await Error(Request("tools/list", Meta("2099-01-01")));
        Assert.Equal(-32022, version["code"]!.GetValue<int>());
        Assert.Equal("2099-01-01", version["data"]!["requested"]!.GetValue<string>());
        Assert.Equal(-32602, (await Error(Request("server/discover")))["code"]!.GetValue<int>());
        Assert.Equal(-32602, (await Error(Request("tools/call", new JsonObject { ["name"] = "nope" })))["code"]!.GetValue<int>());
        Assert.Equal(-32601, (await Error(Request("resources/list")))["code"]!.GetValue<int>());
    }

    // Understanding

    [Fact]
    public async Task Diagnostics_have_places_and_fixes_as_edits()
    {
        WriteApp("enum Colour { Red, Green }\n\nfn Name(c: Colour) => string = match c {\n    Red => \"red\",\n};\n");
        var answer = await AskAsync("diagnostics", new JsonObject { ["path"] = "app" });
        Assert.Equal(1, answer["errors"]!.GetValue<int>());
        var diagnostic = Assert.Single(answer["diagnostics"]!.AsArray())!;
        Assert.Equal("PIP0230", diagnostic["code"]!.GetValue<string>());
        Assert.Equal("app/main.piper", diagnostic["file"]!.GetValue<string>());
        Assert.Equal(3, diagnostic["line"]!.GetValue<int>());
        var edit = Assert.Single(Assert.Single(diagnostic["fixes"]!.AsArray())!["edits"]!.AsArray())!;
        Assert.Equal("app/main.piper", edit["file"]!.GetValue<string>());
        Assert.Contains("Green =>", edit["newText"]!.GetValue<string>());
    }

    /// <summary>A fix for one place (a spread's dots) is given with that place's error only.</summary>
    [Fact]
    public async Task Each_diagnostic_has_its_own_fix()
    {
        WriteApp("fn F(xs: int[]) => int[] = [0, ..xs];\nfn G(xs: int[]) => int[] = [0, ..xs];\n");
        var diagnostics = (await AskAsync("diagnostics", new JsonObject { ["path"] = "app" }))["diagnostics"]!.AsArray();
        Assert.Equal(2, diagnostics.Count);
        Assert.All(diagnostics, d =>
        {
            var edit = Assert.Single(Assert.Single(d!["fixes"]!.AsArray())!["edits"]!.AsArray())!;
            Assert.Equal("...", edit["newText"]!.GetValue<string>());
            Assert.Equal(d["line"]!.GetValue<int>(), edit["line"]!.GetValue<int>());
        });
    }

    [Fact]
    public async Task Each_answer_is_from_the_files_as_they_are_now()
    {
        WriteApp("fn Main() { PrintLine(nope); }");
        var server = Server();
        async Task<int> Errors() => JsonNode.Parse((await server.HandleAsync(Request("tools/call", new JsonObject { ["name"] = "diagnostics", ["arguments"] = new JsonObject { ["path"] = "app" } })))!
            ["result"]!["content"]![0]!["text"]!.GetValue<string>())!["errors"]!.GetValue<int>();
        Assert.Equal(1, await Errors());
        WriteApp("fn Main() { PrintLine(1); }");
        Assert.Equal(0, await Errors());
    }

    [Fact]
    public async Task A_function_is_described_with_what_it_calls_and_its_uses_with_what_calls_it()
    {
        WriteApp();
        var area = await AskAsync("describe", new JsonObject { ["path"] = "app/main.piper", ["symbol"] = "Area" });
        Assert.Equal("fn Area(shape: Shape) => double", area["signature"]!.GetValue<string>());
        Assert.Equal("The area of a shape.", area["documentation"]!.GetValue<string>());
        Assert.Contains(area["calls"]!.AsArray(), c => c!.GetValue<string>() == "fn Pi(r: double) => double");

        var uses = await AskAsync("references", new JsonObject { ["path"] = "app/main.piper", ["symbol"] = "Pi" });
        Assert.Equal(2, uses["count"]!.GetValue<int>());
        Assert.Contains(uses["references"]!.AsArray(), r => r!["in"]?.GetValue<string>() == "Area");
    }

    [Fact]
    public async Task A_name_is_found_on_its_line_or_by_what_it_is_in()
    {
        WriteApp();
        var line = Program.Split('\n').ToList().FindIndex(l => l.Contains("// order")) + 1;
        // Not the word in the comment.
        var local = await AskAsync("describe", new JsonObject { ["path"] = "app/main.piper", ["symbol"] = "order", ["line"] = line });
        Assert.Equal("let order: Order", local["signature"]!.GetValue<string>());
        var field = await AskAsync("describe", new JsonObject { ["path"] = "app/main.piper", ["symbol"] = "Order.total" });
        Assert.Equal("total: double", field["signature"]!.GetValue<string>());
        Assert.Contains("isn't on line 1", await RefusedAsync("describe", new JsonObject { ["path"] = "app/main.piper", ["symbol"] = "Order", ["line"] = 1 }));
        Assert.Contains("declares no 'Nope'", await RefusedAsync("describe", new JsonObject { ["path"] = "app/main.piper", ["symbol"] = "Nope" }));
    }

    [Fact]
    public async Task Symbols_are_the_programs_own_and_can_be_searched()
    {
        WriteApp();
        var all = (await AskAsync("symbols", new JsonObject { ["path"] = "app" }))["symbols"]!.AsArray().Select(s => s!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(["Shape", "Circle", "Square", "Area", "Pi", "Order", "id", "total", "Main"], all.Where(n => n is not ("r" or "side")));
        var found = Assert.Single((await AskAsync("symbols", new JsonObject { ["path"] = "app", ["query"] = "TOT" }))["symbols"]!.AsArray())!;
        Assert.Equal("Order", found["in"]!.GetValue<string>());
    }

    /// <summary>What a plugin generates has places in the plugin's template, which are other text in the program's file.</summary>
    [Fact]
    public async Task Symbols_leave_out_what_plugins_generate()
    {
        Write("app/piper.json", """{ "plugins": ["config"] }""");
        Write("app/main.piper", "/// The settings of this program, with enough text here for places in a template to land in.\nconfig Settings { size: int = 3; }\n");
        var symbols = (await AskAsync("symbols", new JsonObject { ["path"] = "app" }))["symbols"]!.AsArray();
        Assert.Contains(symbols, s => s!["name"]!.GetValue<string>() == "Settings");
        Assert.All(symbols, s => Assert.Matches(@"^\w+$", s!["name"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Layout_and_csharp_are_shown_without_changing_or_writing_files()
    {
        WriteApp("fn Main() {\nPrintLine(1);\n}\n");
        var before = Directory.GetFiles(_directory, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllText);
        Assert.Contains("\n    PrintLine(1);", (await CallAsync("format", new JsonObject { ["path"] = "app/main.piper" })).Text);
        Assert.Contains("auto-generated", (await CallAsync("generated_csharp", new JsonObject { ["path"] = "app/main.piper" })).Text);
        Assert.StartsWith("Pages: index.md", (await CallAsync("program_docs", new JsonObject { ["path"] = "app" })).Text);
        Assert.Equal(before, Directory.GetFiles(_directory, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllText));
    }

    [Fact]
    public async Task The_reference_is_found_by_topic_or_words()
    {
        Assert.Contains("- Pattern matching", (await CallAsync("reference", [])).Text);
        Assert.StartsWith("### Labelled loops", (await CallAsync("reference", new JsonObject { ["topic"] = "labelled" })).Text);
        Assert.StartsWith("Several topics", (await CallAsync("reference", new JsonObject { ["topic"] = "error" })).Text);
        Assert.Contains("Labelled loops", (await CallAsync("reference", new JsonObject { ["search"] = "continue outer" })).Text);
        Assert.Contains("No topic's name", await RefusedAsync("reference", new JsonObject { ["topic"] = "zzzz" }));
    }

    /// <summary>Two plugins have `actor`: the one meant is the one the program uses.</summary>
    [Theory]
    [InlineData("actors", "### `actor` (the actor model)")]
    [InlineData("remote-actors", "### `actor` across processes and machines")]
    public async Task A_word_plugins_share_is_looked_up_for_the_programs_own(string plugin, string heading)
    {
        Write("app/piper.json", $$"""{ "plugins": ["{{plugin}}"] }""");
        Write("app/main.piper", "fn Main() { }");
        var (text, _) = await CallAsync("reference", new JsonObject { ["topic"] = "actor", ["path"] = "app" });
        Assert.StartsWith(heading, text);
        Assert.Contains("Other topics whose names have 'actor'", text);
        // Without a program there's no telling, but the plugin's own name says which.
        Assert.StartsWith("Several topics", (await CallAsync("reference", new JsonObject { ["topic"] = "actor" })).Text);
        Assert.StartsWith(heading, (await CallAsync("reference", new JsonObject { ["topic"] = heading[4..] })).Text);
        if (plugin == "remote-actors")
            Assert.StartsWith(heading, (await CallAsync("reference", new JsonObject { ["topic"] = plugin })).Text);
        // Topics of the language's aren't passed over for a plugin's.
        Assert.StartsWith("Several topics", (await CallAsync("reference", new JsonObject { ["topic"] = "error", ["path"] = "app" })).Text);
        Assert.Contains("There's no file or folder", await RefusedAsync("reference", new JsonObject { ["topic"] = "actor", ["path"] = "nope" }));
    }

    /// <summary>The documents are wrapped, so a line is half a sentence, and words can be on two.</summary>
    [Fact]
    public async Task Words_are_found_in_whole_paragraphs()
    {
        var (text, _) = await CallAsync("reference", new JsonObject { ["search"] = "messages are recorded in" });
        Assert.Contains("the records and enums they carry. `piper build`", text);
        Assert.All(text.Split('\n'), line => Assert.True(line.Length < 700, line));
    }

    /// <summary>An actor is also declarations nobody wrote, such as its events' type, in the same place.</summary>
    [Fact]
    public async Task A_use_in_a_plugins_construct_is_in_what_the_file_declares()
    {
        Write("app/piper.json", """{ "plugins": ["remote-actors"] }""");
        Write("app/main.piper", """
            using Piper.Runtime;
            using Piper.Actors.Remote;

            record Level(sku: string, onHand: int);

            actor Product(sku: string) persisted by sku {
                mut onHand = 0;
                event Received(quantity: int) { onHand += quantity; }
                on Receive(quantity: int) => Level { emit Received(quantity); Level(sku, onHand) }
                on Show() => Level { Level(sku, onHand) }
            }
            """);
        var answer = await AskAsync("references", new JsonObject { ["path"] = "app/main.piper", ["symbol"] = "Level" });
        var uses = answer["references"]!.AsArray().Where(r => r!["declaration"] is null).ToList();
        Assert.Equal(4, uses.Count);
        Assert.All(uses, use => Assert.Matches(@"^Product(\.(Receive|Show))?$", use!["in"]!.GetValue<string>()));
        var symbols = (await AskAsync("symbols", new JsonObject { ["path"] = "app" }))["symbols"]!.AsArray();
        Assert.All(symbols, s => Assert.Contains(s!["in"]?.GetValue<string>(), new[] { null, "Level", "Product" }));
    }

    // What it refuses

    [Fact]
    public async Task Only_programs_in_its_folder_are_read()
    {
        WriteApp();
        Assert.Contains("is outside", await RefusedAsync("diagnostics", new JsonObject { ["path"] = ".." }));
        Assert.Contains("is outside", await RefusedAsync("format", new JsonObject { ["path"] = _directory + "-other/main.piper" }));
        // A folder of programs isn't one, and says which are in it.
        Assert.Contains("Programs in it: app.", await RefusedAsync("diagnostics", []));
        // Started inside a program, whose piper.json is above.
        Write("app/inner/more.piper", "fn More() => int = 1;");
        var inner = new PiperMcpServer(new McpTools(Path.Combine(_directory, "app", "inner"), false, _piper));
        var response = await inner.HandleAsync(Request("tools/call", new JsonObject { ["name"] = "diagnostics", ["arguments"] = new JsonObject { ["path"] = "more.piper" } }));
        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Arguments_are_checked()
    {
        WriteApp();
        Assert.Contains("no argument 'file'", await RefusedAsync("diagnostics", new JsonObject { ["file"] = "app" }));
        Assert.Contains("needs 'path'", await RefusedAsync("format", []));
        Assert.Contains("whole number", await RefusedAsync("test", new JsonObject { ["path"] = "app", ["seed"] = "1" }, trusted: true));
        Assert.Contains("isn't a git", await RefusedAsync("check_shapes", new JsonObject { ["path"] = "app", ["since"] = "--output=x" }, trusted: true));
        Assert.Empty(_runs);
    }

    [Fact]
    public async Task What_runs_a_programs_code_needs_trust()
    {
        WriteApp();
        Assert.Contains("--trust", await RefusedAsync("test", new JsonObject { ["path"] = "app" }));
        Assert.Contains("--trust", await RefusedAsync("check_shapes", new JsonObject { ["path"] = "app" }));
        Assert.Empty(_runs);
        // Its packages aren't restored either, and the answer says so before the errors that causes.
        Write("app/piper.json", """{ "packages": { "Humanizer.Core": "2.14.1" } }""");
        var (text, _) = await CallAsync("diagnostics", new JsonObject { ["path"] = "app" });
        Assert.InRange(text.IndexOf("--trust", StringComparison.Ordinal), 0, text.IndexOf("\"diagnostics\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Tests_that_take_too_long_are_stopped()
    {
        WriteApp();
        _piper = async (_, _, cancellation) =>
        {
            await Task.Delay(Timeout.Infinite, cancellation);
            return (0, "", "");
        };
        Assert.Contains("hadn't finished after 1 seconds", await RefusedAsync("test", new JsonObject { ["path"] = "app", ["timeout"] = 1 }, trusted: true));
    }

    // As an agent runs it

    private static string PiperDll([CallerFilePath] string thisFile = "")
    {
        // …/bin/Release/net10.0/, as the tests' own.
        var output = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        return Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "src", "Piper.Cli", "bin", output.Parent!.Name, output.Name, "piper.dll");
    }

    /// <summary>Tests record compatible changes to shapes, which then no longer show as changes: so the answer says what they were.</summary>
    [Fact]
    public async Task Tests_say_which_shapes_they_recorded()
    {
        void App(string more) => Write("app/main.piper", $$"""
            using Piper.Runtime;
            using Piper.Actors.Remote;

            actor Counter(id: string) {
                mut total = 0;
                on Add(amount: int) => int { total += amount; total }
                {{more}}
            }

            test "adds" { AssertEqual(2, 1 + 1); }
            """);
        Write("app/piper.json", """{ "plugins": ["remote-actors"] }""");
        _piper = async (arguments, folder, cancellation) =>
        {
            _runs.Add(arguments);
            var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = folder };
            foreach (var argument in arguments.Prepend(PiperDll()))
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var (output, error) = (process.StandardOutput.ReadToEndAsync(cancellation), process.StandardError.ReadToEndAsync(cancellation));
            await process.WaitForExitAsync(cancellation);
            return (process.ExitCode, await output, await error);
        };

        App("");
        var first = Assert.Single((await AskAsync("test", new JsonObject { ["path"] = "app" }, trusted: true))["recorded"]!.AsArray())!;
        Assert.Equal("app/Counter.shape.json", first["file"]!.GetValue<string>());
        Assert.True(first["new"]!.GetValue<bool>());

        App("on Total() => int { total }");
        var second = Assert.Single((await AskAsync("test", new JsonObject { ["path"] = "app" }, trusted: true))["recorded"]!.AsArray())!;
        Assert.Contains("added: Counter.Total", second["changes"]!.AsArray().Select(c => c!.GetValue<string>()));

        Assert.Null((await AskAsync("test", new JsonObject { ["path"] = "app" }, trusted: true))["recorded"]);
        var (shapes, _) = await CallAsync("check_shapes", new JsonObject { ["path"] = "app" }, trusted: true);
        Assert.StartsWith("Nothing breaking.", shapes);
        Assert.Contains("give it as 'since'", shapes);
    }

    [Fact]
    public async Task An_agent_runs_tests_over_stdin_and_stdout_and_can_cancel_them()
    {
        Write("tests.piper", "using System;\ntest \"adds\" { PrintLine(\"noise\"); AssertEqual(2, 1 + 1); }\ntest \"no input\" { AssertEqual(true, Console.ReadLine() == null); }\ntest \"wrong é\" { AssertEqual(3, 1 + 1); }\n");
        Write("broken.piper", "test \"é\" { AssertEqual(nopé, 1); }\n");
        Write("slow.piper", "using System.Threading;\ntest \"slow\" { Thread.Sleep(120000); }\n");
        var start = new ProcessStartInfo("dotnet") 
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = _directory,
        };
        foreach (var argument in new[] { PiperDll(), "mcp", "--trust" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try
        {
            async Task Send(string line)
            {
                await process.StandardInput.WriteLineAsync(line);
                await process.StandardInput.FlushAsync();
            }
            async Task<JsonNode> Read() => JsonNode.Parse((await process.StandardOutput.ReadLineAsync(limit.Token))!)!;

            await Send("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"test","arguments":{"path":"tests.piper"}}}""");
            var answer = await Read();
            var results = JsonNode.Parse(answer["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
            Assert.Equal(2, results["passed"]!.GetValue<int>());
            Assert.Equal(1, results["failed"]!.GetValue<int>());
            Assert.Contains("Expected 3 but got 2", results["tests"]!.AsArray().Single(t => t!["name"]!.GetValue<string>() == "wrong é")!["failure"]!.GetValue<string>());

            await Send("""{"jsonrpc":"2.0","id":"broken","method":"tools/call","params":{"name":"test","arguments":{"path":"broken.piper"}}}""");
            Assert.Contains("Unexpected character 'é'", (await Read())["result"]!["content"]![0]!["text"]!.GetValue<string>());

            // A cancelled request gets no answer, and what comes after it does, long before the slow test would end.
            await Send("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"test","arguments":{"path":"slow.piper"}}}""");
            await Send("""{"jsonrpc":"2.0","id":"three","method":"ping"}""");
            Assert.Equal("three", (await Read())["id"]!.GetValue<string>());
            await Send("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":2}}""");
            await Send("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"diagnostics","arguments":{"path":"slow.piper"}}}""");
            Assert.Equal(4, (await Read())["id"]!.GetValue<int>());

            process.StandardInput.Close();
            await process.WaitForExitAsync(limit.Token);
            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }
}
