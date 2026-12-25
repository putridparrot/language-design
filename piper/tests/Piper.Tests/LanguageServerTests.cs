using System.Text;
using System.Text.Json.Nodes;
using Piper.LanguageServer;

namespace Piper.Tests;

public sealed class LanguageServerTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("piper-lsp-").FullName;
    private readonly List<JsonObject> _notifications = [];
    private readonly PiperLanguageServer _server;

    public LanguageServerTests()
    {
        _server = new PiperLanguageServer(message =>
        {
            _notifications.Add(message);
            return Task.CompletedTask;
        });
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private const string Program = """
        record Point(x: double, y: double);

        extend Point {
            fn length() => double = Math.Sqrt(this.x * this.x + this.y * this.y);
        }

        fn scale(p: Point, by: double) => Point = Point(p.x * by, p.y * by);

        fn Main() {
            let p = Point(3.0, 4.0);
            let q = scale(p, 2.0);
            PrintLine(q.length());
        }
        """;

    private async Task<string> OpenAsync(string text, string name = "main.piper")
    {
        var path = Path.Combine(_directory, name);
        await File.WriteAllTextAsync(path, text);
        var uri = PiperLanguageServer.UriOf(path);
        await _server.HandleAsync("textDocument/didOpen", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri, ["languageId"] = "piper", ["version"] = 1, ["text"] = text },
        });
        return uri;
    }

    private static JsonObject At(string uri, string text, string marker, int offset = 0)
    {
        var index = text.IndexOf(marker, StringComparison.Ordinal) + offset;
        var before = text[..index];
        var line = before.Count(c => c == '\n');
        var character = index - (before.LastIndexOf('\n') + 1);
        return new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri },
            ["position"] = new JsonObject { ["line"] = line, ["character"] = character },
        };
    }

    /// <summary>Format Document lays the file out as `piper fmt` does, as one edit; a file laid out already gets none.</summary>
    [Fact]
    public async Task Formatting_a_document_lays_it_out_as_fmt_does()
    {
        var uri = await OpenAsync("fn Main() {\nPrintLine(1);\n}\n");
        var edits = (JsonArray)(await _server.HandleAsync("textDocument/formatting", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri },
            ["options"] = new JsonObject { ["tabSize"] = 4, ["insertSpaces"] = true },
        }))!;
        var edit = Assert.Single(edits)!;
        Assert.Equal("fn Main() {\n    PrintLine(1);\n}\n", edit["newText"]!.GetValue<string>());
        Assert.Equal(0, edit["range"]!["start"]!["line"]!.GetValue<int>());

        var tidy = await OpenAsync("fn Main() {\n    PrintLine(1);\n}\n", "tidy.piper");
        Assert.Empty((JsonArray)(await _server.HandleAsync("textDocument/formatting", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = tidy } }))!);
    }

    [Fact]
    public async Task Publishes_diagnostics_as_documents_change()
    {
        var uri = await OpenAsync("fn Main() { let x: int = \"text\"; }");
        var published = Assert.Single(_notifications);
        Assert.Equal("textDocument/publishDiagnostics", published["method"]!.GetValue<string>());
        var diagnostic = Assert.Single(published["params"]!["diagnostics"]!.AsArray());
        Assert.StartsWith("PIP", diagnostic!["code"]!.GetValue<string>());
        Assert.Equal(1, diagnostic["severity"]!.GetValue<int>());

        await _server.HandleAsync("textDocument/didChange", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri, ["version"] = 2 },
            ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = "fn Main() { let x: int = 1; }" }),
        });
        Assert.Empty(_notifications[^1]["params"]!["diagnostics"]!.AsArray());
    }

    [Fact]
    public async Task Completion_on_an_optional_offers_its_value_s_members_and_ways_to_unwrap_it()
    {
        var text = "record User(name: string);\nfn F(u: User?, n: int?) {\n    PrintLine(u.);\n    PrintLine(n.);\n}";
        var uri = await OpenAsync(text);

        var items = ((JsonArray)(await _server.HandleAsync("textDocument/completion", At(uri, text, "u.)", 2)))!).OfType<JsonObject>().ToList();
        var name = items.Single(i => i["label"]!.GetValue<string>() == "name");
        Assert.Equal("?.", name["additionalTextEdits"]![0]!["newText"]!.GetValue<string>());
        // The edit replaces the `.` itself: column 15 of `    PrintLine(u.);`.
        var dot = name["additionalTextEdits"]![0]!["range"]!;
        Assert.Equal((2, 15, 16), (dot["start"]!["line"]!.GetValue<int>(), dot["start"]!["character"]!.GetValue<int>(), dot["end"]!["character"]!.GetValue<int>()));

        var match = items.Single(i => i["label"]!.GetValue<string>() == "match");
        Assert.StartsWith("match u {\n\tSome(${1:value}) => $2,", match["textEdit"]!["newText"]!.GetValue<string>());
        Assert.Equal("u.match", match["filterText"]!.GetValue<string>());
        Assert.Contains(items, i => i["label"]!.GetValue<string>() == "letElse");

        // An int?'s value is an int, so int's .NET members are offered too.
        var numbers = ((JsonArray)(await _server.HandleAsync("textDocument/completion", At(uri, text, "n.)", 2)))!).OfType<JsonObject>().ToList();
        Assert.Contains(numbers, i => i["label"]!.GetValue<string>() == "CompareTo" && i["additionalTextEdits"] is not null);
    }

    [Fact]
    public async Task Doc_comments_and_defaults_show_in_hover_completion_and_signature_help()
    {
        var text = "/// Connects to a server.\nfn Connect(\n    /// The host name.\n    host: string,\n    port: int = 443,\n) => int = port;\nfn Main() { PrintLine(Connect(\"x\")); }";
        var uri = await OpenAsync(text);

        var hover = await _server.HandleAsync("textDocument/hover", At(uri, text, "Connect(\"x\")"));
        var value = hover!["contents"]!["value"]!.GetValue<string>();
        Assert.Contains("fn Connect(host: string, port: int = 443) => int", value);
        Assert.EndsWith("\n\nConnects to a server.", value);

        var help = await _server.HandleAsync("textDocument/signatureHelp", At(uri, text, "\"x\")"));
        var signature = help!["signatures"]![0]!;
        Assert.Equal("Connects to a server.", signature["documentation"]!.GetValue<string>());
        Assert.Equal("The host name.", signature["parameters"]![0]!["documentation"]!.GetValue<string>());

        var completion = (JsonArray)(await _server.HandleAsync("textDocument/completion", At(uri, text, "Connect(\"x\")")))!;
        var item = completion.First(i => i!["label"]!.GetValue<string>() == "Connect")!;
        Assert.Equal("Connects to a server.", item["documentation"]!["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task Hover_shows_what_a_library_exports()
    {
        var text = "public record Point(x: int, y: int);\nrecord Cache(hits: int);\npublic fn Origin() => Point = Point(0, 0);\n" +
                   "fn Main() { let p: Point = Origin(); let c = Cache(1); }";
        var uri = await OpenAsync(text);

        string Hover(JsonNode? hover) => hover!["contents"]!["value"]!.GetValue<string>();
        Assert.Contains("public record Point(x: int, y: int)", Hover(await _server.HandleAsync("textDocument/hover", At(uri, text, "Point = Origin"))));
        Assert.Contains("public fn Origin() => Point", Hover(await _server.HandleAsync("textDocument/hover", At(uri, text, "Origin();"))));
        var cache = Hover(await _server.HandleAsync("textDocument/hover", At(uri, text, "Cache(1)")));
        Assert.Contains("record Cache(hits: int)", cache);
        Assert.DoesNotContain("public", cache);
    }

    [Fact]
    public async Task Class_properties_show_in_hover_completion_and_the_outline()
    {
        var text = "class Account {\n    mut balance = 0m;\n    prop Balance => decimal = balance;\n    prop Count: int { get; private set; } = 0;\n    static mut opened = 0;\n}\n" +
                   "fn Main() { let a = Account(); PrintLine(a.Balance); PrintLine(a.); }";
        var uri = await OpenAsync(text);

        var hover = await _server.HandleAsync("textDocument/hover", At(uri, text, "Balance);"));
        Assert.Contains("prop Balance => decimal { get; }", hover!["contents"]!["value"]!.GetValue<string>());

        var items = ((JsonArray)(await _server.HandleAsync("textDocument/completion", At(uri, text, "a.)", 2)))!).OfType<JsonObject>().ToList();
        var labels = items.Select(i => i["label"]!.GetValue<string>()).ToList();
        Assert.Contains("Balance", labels);
        Assert.Contains("Count", labels);
        Assert.DoesNotContain("balance", labels);      // private
        Assert.DoesNotContain("opened", labels);       // static
        Assert.DoesNotContain(labels, l => l.StartsWith("get_", StringComparison.Ordinal));
        Assert.Equal("prop Count: int { get; private set; }", items.Single(i => i["label"]!.GetValue<string>() == "Count")["detail"]!.GetValue<string>());

        var symbols = (JsonArray)(await _server.HandleAsync("textDocument/documentSymbol", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } }))!;
        var account = symbols.Single(s => s!["name"]!.GetValue<string>() == "Account")!;
        var members = account["children"]!.AsArray().Select(c => (c!["name"]!.GetValue<string>(), c["kind"]!.GetValue<int>())).ToList();
        Assert.Equal([("balance", 8), ("Balance", 7), ("Count", 7), ("opened", 8)], members);
    }

    private const string Types = """
        trait Shape { fn Area() => double; }
        record Point(x: double, y: double);
        extend Point { static fn Origin() => Point = Point(0.0, 0.0); }
        record Circle(r: double);
        extend Circle: Shape { fn Area() => double = this.r; }
        abstract class Animal { abstract fn Sound() => string; }
        class Dog: Animal { override fn Sound() => string = "woof"; }
        enum Colour { Red, Green }
        fn Far(p: Point) => Point = p;
        fn Main() {
            let p: Point = Point(1.0, 2.0);
            let ps: System.Collections.Generic.List<Point> = [];
            let s: Shape = Circle(1.0);
            let o = Point.Origin();
            let c = (Circle)s;
            let isCircle = s is k: Circle;
            let colour = Colour.Red;
            let d: Animal = Dog();
            let maybe: Point? = None;
            let pair = (p, Circle(2.0));
            let n = 42;
        }
        """;

    /// <summary>Go to Type Definition: from a variable, function or expression to the declaration of its type.</summary>
    [Theory]
    [InlineData("p: Point = Point(1", 0, new[] { "record Point" })]          // a variable with a written type
    [InlineData("o = Point.Origin", 0, new[] { "record Point" })]            // an inferred one
    [InlineData("d: Animal", 0, new[] { "abstract class Animal" })]
    [InlineData("colour =", 0, new[] { "enum Colour" })]
    [InlineData("ps: System", 0, new[] { "record Point" })]                  // List<Point>: the Piper type in it
    [InlineData("maybe:", 0, new[] { "record Point" })]                      // Point?
    [InlineData("pair =", 0, new[] { "record Point", "record Circle" })]     // a tuple's types
    [InlineData("fn Far", 3, new[] { "record Point" })]                      // a function: its result
    [InlineData("Circle(2.0)", 0, new[] { "record Circle" })]                // a type itself
    [InlineData("p, Circle(2.0)", 0, new[] { "record Point" })]              // a variable used
    public async Task Go_to_type_definition_finds_the_type_s_declaration(string marker, int offset, string[] declarations)
    {
        var uri = await OpenAsync(Types);
        var result = (JsonArray)(await _server.HandleAsync("textDocument/typeDefinition", At(uri, Types, marker, offset)))!;
        var lines = Types.Split('\n');
        var found = result.Select(l => lines[l!["range"]!["start"]!["line"]!.GetValue<int>()].TrimStart()).ToList();
        Assert.Equal(declarations.Length, found.Count);
        Assert.All(declarations.Zip(found), pair => Assert.StartsWith(pair.First, pair.Second));
    }

    /// <summary>VS Code writes a file URI's drive with its colon escaped and in lower case: <c>file:///d%3A/src/app.piper</c>.</summary>
    private static string VsCodeUri(string path) =>
        OperatingSystem.IsWindows()
            ? "file:///" + char.ToLowerInvariant(path[0]) + "%3A" + path[2..].Replace('\\', '/')
            : PiperLanguageServer.UriOf(path);

    [Fact]
    public void A_file_uri_with_an_escaped_drive_names_the_file()
    {
        var path = Path.Combine(_directory, "main.piper");
        Assert.Equal(Path.GetFullPath(path), PiperLanguageServer.PathOf(VsCodeUri(path)), ignoreCase: OperatingSystem.IsWindows());
    }

    [Fact]
    public async Task A_program_opened_as_VS_Code_names_it_is_analyzed_with_its_folder()
    {
        // main.piper calls a function in helpers.piper, which only works if the server finds the folder's piper.json.
        await File.WriteAllTextAsync(Path.Combine(_directory, "piper.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(_directory, "helpers.piper"), "fn Twice(n: int) => int = n * 2;");
        var path = Path.Combine(_directory, "main.piper");
        var text = "fn Main() { PrintLine(Twice(21)); }";
        await File.WriteAllTextAsync(path, text);
        await _server.HandleAsync("textDocument/didOpen", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = VsCodeUri(path), ["languageId"] = "piper", ["version"] = 1, ["text"] = text },
        });

        var published = _notifications.Where(n => n["method"]?.GetValue<string>() == "textDocument/publishDiagnostics").ToList();
        Assert.NotEmpty(published);
        foreach (var notification in published)
        {
            // Every file reported on is a real one, under the program's folder (not D:\d:\…).
            var file = PiperLanguageServer.PathOf(notification["params"]!["uri"]!.GetValue<string>());
            Assert.StartsWith(Path.GetFullPath(_directory), file, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(notification["params"]!["diagnostics"]!.AsArray());
        }
    }

    /// <summary>
    /// The code a plugin writes has the construct's span, but the editor shows only what's in the source: `services`
    /// and `endpoints` are keywords, the functions they declare are functions, and nothing the plugins generated (a
    /// namespace, a `__group_1` variable) is coloured or hinted there. Uses samples/todo-api, whose plugins this test
    /// project builds.
    /// </summary>
    [Fact]
    public async Task Plugin_constructs_are_coloured_as_written_without_what_the_plugin_generated()
    {
        var path = Path.GetFullPath(Path.Combine(SamplesDirectory(), "todo-api", "main.piper"));
        var text = await File.ReadAllTextAsync(path);
        var uri = PiperLanguageServer.UriOf(path);
        await _server.HandleAsync("textDocument/didOpen", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri, ["languageId"] = "piper", ["version"] = 1, ["text"] = text },
        });
        var lines = text.Split('\n');
        int servicesLine = Array.FindIndex(lines, l => l.StartsWith("services ")), endpointsLine = Array.FindIndex(lines, l => l.StartsWith("endpoints "));
        // The words special to a construct (`singleton`, `get`) are keywords too.
        int singletonLine = Array.FindIndex(lines, l => l.TrimStart().StartsWith("singleton ")), getLine = Array.FindIndex(lines, l => l.TrimStart().StartsWith("get "));

        var tokens = (await _server.HandleAsync("textDocument/semanticTokens/full", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } }))!["data"]!
            .AsArray().Select(n => n!.GetValue<int>()).ToArray();
        var onLines = new List<string>();
        var words = new List<string>();
        for (int i = 0, line = 0, column = 0; i < tokens.Length; i += 5)
        {
            line += tokens[i];
            column = tokens[i] == 0 ? column + tokens[i + 1] : tokens[i + 1];
            var token = $"{lines[line].Substring(column, tokens[i + 2])}:{SemanticTokens.TokenTypes[tokens[i + 3]]}";
            if (line == servicesLine || line == endpointsLine)
                onLines.Add(token);
            else if ((line == singletonLine || line == getLine) && token.EndsWith(":keyword"))
                words.Add(token);
        }
        Assert.Equal(["services:keyword", "AppServices:function", "endpoints:keyword", "TodoApi:function", "tags:keyword"], onLines);
        Assert.Equal(["singleton:keyword", "get:keyword"], words);

        var everything = new JsonObject { ["start"] = new JsonObject { ["line"] = 0, ["character"] = 0 }, ["end"] = new JsonObject { ["line"] = lines.Length, ["character"] = 0 } };
        var hints = (JsonArray)(await _server.HandleAsync("textDocument/inlayHint", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri }, ["range"] = everything }))!;
        Assert.DoesNotContain(hints, h => h!["position"]!["line"]!.GetValue<int>() is var line && (line == servicesLine || line == endpointsLine));
    }

    /// <summary>
    /// A plugin's keywords are described on hover, as are the words special to its construct, and completion offers
    /// them, with a snippet of the construct, where it can start.
    /// </summary>
    [Fact]
    public async Task Plugin_keywords_are_described_and_completed()
    {
        var path = Path.GetFullPath(Path.Combine(SamplesDirectory(), "state-machines", "main.piper"));
        var text = (await File.ReadAllTextAsync(path)).Replace("\r\n", "\n");
        var uri = PiperLanguageServer.UriOf(path);
        await _server.HandleAsync("textDocument/didOpen", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri, ["languageId"] = "piper", ["version"] = 1, ["text"] = text },
        });

        async Task<string> HoverAt(string marker) =>
            (await _server.HandleAsync("textDocument/hover", At(uri, text, marker)))!["contents"]!["value"]!.GetValue<string>();
        var keyword = await HoverAt("statemachine Order");
        Assert.StartsWith("**statemachine** (keyword, from the `state-machines` plugin)", keyword);
        Assert.Contains("moves between named states", keyword);
        var enter = await HoverAt("enter {");
        Assert.StartsWith("**enter** (in 'statemachine', from the `state-machines` plugin)", enter);
        Assert.Contains("moves into this state", enter);

        async Task<JsonArray> CompletionAt(string marker) =>
            (JsonArray)(await _server.HandleAsync("textDocument/completion", At(uri, text, marker)))!;
        var topLevel = (await CompletionAt("test \"a guard")).Single(i => i!["label"]!.GetValue<string>() == "statemachine")!;
        Assert.Equal(2, topLevel["insertTextFormat"]!.GetValue<int>());
        Assert.StartsWith("statemachine ${1:Order} {", topLevel["insertText"]!.GetValue<string>());
        Assert.DoesNotContain(await CompletionAt("let order = Order("), i => i!["label"]!.GetValue<string>() == "statemachine");
    }

    /// <summary>A persisted actor's words (`persisted`, `transient`, `snapshot`) are described on hover.</summary>
    [Theory]
    [InlineData("persisted by page", "**persisted** (in 'actor'", "keeps its state as events")]
    [InlineData("transient mut", "**transient** (in 'actor'", "isn't kept")]
    [InlineData("snapshot every", "**snapshot** (in 'actor'", "replays only the events since")]
    [InlineData("every 50;", "**every** (in 'actor'", "How many events between")]
    public async Task A_persisted_actors_words_are_described(string marker, string start, string part)
    {
        var path = Path.GetFullPath(Path.Combine(SamplesDirectory(), "actors", "main.piper"));
        var text = (await File.ReadAllTextAsync(path)).Replace("\r\n", "\n");
        var uri = PiperLanguageServer.UriOf(path);
        await _server.HandleAsync("textDocument/didOpen", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri, ["languageId"] = "piper", ["version"] = 1, ["text"] = text },
        });
        var hover = (await _server.HandleAsync("textDocument/hover", At(uri, text, marker)))!["contents"]!["value"]!.GetValue<string>();
        Assert.StartsWith(start, hover);
        Assert.Contains(part, hover);
    }

    private static string SamplesDirectory([System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
        Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "samples");

    [Fact]
    public async Task Go_to_type_definition_finds_nothing_for_a_dotnet_type()
    {
        var uri = await OpenAsync(Types);
        Assert.Null(await _server.HandleAsync("textDocument/typeDefinition", At(uri, Types, "n = 42")));
    }

    /// <summary>Ctrl+click on a type's name, wherever it's written, goes to the type.</summary>
    [Theory]
    [InlineData("Point = Point(1", 0, "record Point")]           // a type annotation
    [InlineData("Point(1.0, 2.0)", 0, "record Point")]           // a construction
    [InlineData("List<Point>", 5, "record Point")]               // a type argument
    [InlineData("Shape = Circle", 0, "trait Shape")]             // a trait as a type
    [InlineData("Circle(1.0)", 0, "record Circle")]
    [InlineData("Circle: Shape", 8, "trait Shape")]              // an extend's trait
    [InlineData("extend Circle", 7, "record Circle")]            // an extend's type
    [InlineData("Point.Origin()", 0, "record Point")]            // a static call's type
    [InlineData("(Circle)s", 1, "record Circle")]                // a cast
    [InlineData("k: Circle", 3, "record Circle")]                // a type pattern
    [InlineData("Colour.Red", 0, "enum Colour")]                 // an enum
    [InlineData("Far(p: Point)", 7, "record Point")]             // a parameter's type
    [InlineData(") => Point = p", 5, "record Point")]            // a return type
    [InlineData("Dog: Animal", 5, "abstract class Animal")]      // a base class
    [InlineData("Animal = Dog", 0, "abstract class Animal")]
    [InlineData("Dog();", 0, "class Dog")]                       // a class's construction
    public async Task Go_to_definition_finds_types(string marker, int offset, string declaration)
    {
        var uri = await OpenAsync(Types);
        var definition = await _server.HandleAsync("textDocument/definition", At(uri, Types, marker, offset));
        Assert.NotNull(definition);
        var line = definition!["range"]!["start"]!["line"]!.GetValue<int>();
        Assert.StartsWith(declaration, Types.Split('\n')[line].TrimStart());
    }

    [Fact]
    public async Task Hover_and_signature_help_show_preconditions()
    {
        var text = "fn Sqrt(x: double) => double requires x >= 0.0 = x;\nrecord Pct(v: int) requires v <= 100;\nfn Main() { PrintLine(Sqrt(4.0)); PrintLine(Pct(1)); }";
        var uri = await OpenAsync(text);

        var hover = await _server.HandleAsync("textDocument/hover", At(uri, text, "Sqrt(4.0)"));
        Assert.Contains("fn Sqrt(x: double) => double\n    requires x >= 0.0", hover!["contents"]!["value"]!.GetValue<string>());
        hover = await _server.HandleAsync("textDocument/hover", At(uri, text, "Pct(1)"));
        Assert.Contains("record Pct(v: int)\n    requires v <= 100", hover!["contents"]!["value"]!.GetValue<string>());

        var help = await _server.HandleAsync("textDocument/signatureHelp", At(uri, text, "4.0)"));
        Assert.Equal("requires x >= 0.0", help!["signatures"]![0]!["documentation"]!.GetValue<string>());
    }

    /// <summary>
    /// Hover says what the <c>requires</c> analysis knows: at a variable's use, what the code has taught of it (not what
    /// its type says of any value); at a call with <c>requires</c>, whether each condition always holds there.
    /// </summary>
    [Fact]
    public async Task Hover_shows_what_is_known_where_a_variable_is_used()
    {
        var text = """
            record Money(value: decimal) requires value > 0m;
            fn Refund(amount: decimal, note: string) => Money {
                if note.Trim().Length == 0 { return Money(1m); }
                if amount <= 0m {
                    return Money(amount);
                }
                PrintLine(note);
                Money(amount)
            }
            fn Odd(n: int) => int {
                if n > 5 {
                    if n < 3 { return n; }
                }
                0
            }
            fn Make(x: decimal) => Money = Money(x);
            fn Main() { PrintLine(Refund(1m, "x").value); PrintLine(Odd(1)); PrintLine(Make(2m).value); }
            """.ReplaceLineEndings("\n");
        var uri = await OpenAsync(text);
        async Task<string> HoverAt(string marker) =>
            (await _server.HandleAsync("textDocument/hover", At(uri, text, marker)))!["contents"]!["value"]!.GetValue<string>();

        var first = await HoverAt("note.Trim()");
        Assert.Contains("note: string", first);
        Assert.DoesNotContain("Known here", first);   // a string's Length >= 0 is its type's, not news

        Assert.Contains("Known here: `note.Trim().Length >= 1`", await HoverAt("note);"));
        Assert.Contains("`amount <= 0", await HoverAt("amount);"));
        Assert.Contains("`amount > 0", await HoverAt("amount)\n}"));
        Assert.Contains("Never reached here.", await HoverAt("n; }"));

        Assert.Contains("`requires value > 0m`: always fails here", await HoverAt("Money(amount);"));
        Assert.Contains("`requires value > 0m`: always holds here", await HoverAt("Money(amount)\n}"));
        Assert.Contains("`requires value > 0m`: always holds here", await HoverAt("Money(1m)"));
        Assert.Contains("`requires value > 0m`: checked when it runs", await HoverAt("Money(x)"));
    }

    [Fact]
    public async Task Hover_describes_symbols_and_expressions()
    {
        var uri = await OpenAsync(Program);
        var hover = await _server.HandleAsync("textDocument/hover", At(uri, Program, "q = scale"));
        Assert.Contains("let q: Point", hover!["contents"]!["value"]!.GetValue<string>());

        hover = await _server.HandleAsync("textDocument/hover", At(uri, Program, "scale(p, 2.0)"));
        Assert.Contains("fn scale(p: Point, by: double) => Point", hover!["contents"]!["value"]!.GetValue<string>());

        hover = await _server.HandleAsync("textDocument/hover", At(uri, Program, "length())"));
        Assert.Contains("fn Point.length() => double", hover!["contents"]!["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task Goes_to_definitions_and_finds_references()
    {
        var uri = await OpenAsync(Program);
        var definition = await _server.HandleAsync("textDocument/definition", At(uri, Program, "scale(p, 2.0)"));
        Assert.Equal(uri, definition!["uri"]!.GetValue<string>());
        Assert.Equal(6, definition["range"]!["start"]!["line"]!.GetValue<int>());

        var references = await _server.HandleAsync("textDocument/references", At(uri, Program, "p = Point"));
        Assert.Equal(2, references!.AsArray().Count);   // `let p` and `scale(p, …)`
    }

    [Fact]
    public async Task Renames_every_occurrence()
    {
        var uri = await OpenAsync(Program);
        var parameters = At(uri, Program, "Point(3.0");
        parameters["newName"] = "Vector";
        var edit = await _server.HandleAsync("textDocument/rename", parameters);
        var edits = edit!["changes"]![uri]!.AsArray();
        Assert.Equal(Program.Split("Point").Length - 1, edits.Count);
    }

    /// <summary>
    /// Typing `>` at the end of a start tag closes it (the VS Code extension asks, and inserts the snippet after the
    /// cursor), but not after a void element, a self-closing tag, in a hole's code, or where it's closed already.
    /// </summary>
    [Theory]
    [InlineData("fn F() => Html = <section><div>|</section>;", "$0</div>")]
    [InlineData("fn F() => Html = <div class=\"a\" hx-get={Url(\"x>y\")}>|", "$0</div>")]
    [InlineData("fn F() => Html = <Card title=\"Lots\" open>|</section>;", "$0</Card>")]
    [InlineData("fn F() => Html = <>|", "$0</>")]
    [InlineData("fn F() => Html = <p>Hi<br>|</p>;", null)]
    [InlineData("fn F() => Html = <p><input name=\"x\" />|</p>;", null)]
    [InlineData("fn F() => Html = <p>|</p>;", null)]
    [InlineData("fn F() => Html = <p>{if a > b { \"x\" }}</p>;", null)]
    [InlineData("fn F(a: int, b: int) => bool = a >|", null)]
    public async Task Typing_the_end_of_a_start_tag_closes_it(string written, string? snippet)
    {
        var position = written.IndexOf('|');
        if (position < 0)
            position = written.IndexOf("a > b", StringComparison.Ordinal) + 3;
        var text = written.Replace("|", "") + "\nfn Url(s: string) => string = s;\nfn Card(title: string, open: bool, children: Html) => Html = children;\nfn Main() {}\n";
        var uri = await OpenAsync(text);
        var result = await _server.HandleAsync("piper/autoClose", At(uri, text, text[..1], position));
        Assert.Equal(snippet, result?["snippet"]?.GetValue<string>());
    }

    /// <summary>
    /// Hover on HTML's own elements and attributes says what they're for, with a link; a component still hovers as its
    /// function, a hole as its code, and text as nothing of HTML's.
    /// </summary>
    [Fact]
    public async Task Hover_describes_html_elements_and_attributes()
    {
        const string program = """
            record NewLot(title: string);
            fn Card(title: string, children: Html) => Html = <section>{children}</section>;
            fn Page(count: int) => Html =
                <Card title="Lots">
                    <form for={NewLot} method="post" hx-post="/lots"><input name="title" required /></form>
                    <p class="note">{count} lots</p>
                </Card>;
            fn Main() {}
            """;
        var uri = await OpenAsync(program);
        async Task<string> HoverAt(string marker, int offset = 0) =>
            (await _server.HandleAsync("textDocument/hover", At(uri, program, marker, offset)))?["contents"]?["value"]?.GetValue<string>() ?? "";

        Assert.Contains("**`<form>`** (HTML element)", await HoverAt("form for"));
        Assert.Contains("developer.mozilla.org/docs/Web/HTML/Element/form", await HoverAt("form for", 2));
        Assert.Contains("**`for`** (Piper)", await HoverAt("for={NewLot}"));
        Assert.Contains("**`method`** (on `<form>`)", await HoverAt("method="));
        Assert.Contains("**`hx-post`** (htmx)", await HoverAt("hx-post", 3));
        Assert.Contains("**`required`** (on `<input>`)", await HoverAt("required"));
        Assert.Contains("**`class`** (HTML attribute)", await HoverAt("class="));
        Assert.Contains("**`<p>`** (HTML element)", await HoverAt("p class"));
        Assert.Contains("**`<form>`**", await HoverAt("form>\n"));                 // the end tag
        Assert.Contains("fn Card(title: string, children: Html) => Html", await HoverAt("Card title"));
        Assert.Contains("count: int", await HoverAt("count} lots"));
        Assert.DoesNotContain("HTML", await HoverAt("lots</p>"));
    }

    /// <summary>A property test's `in` makes a generator the compiler writes, which the editor doesn't see twice.</summary>
    [Fact]
    public async Task A_property_tests_parameters_are_renamed_and_hovered_once()
    {
        const string program = """
            newtype Price = int;
            fn Main() {}
            test "prices" for (price: Price in [Price(1), Price(2)], n: int in 1..5) requires n > 1 {
                Assert(price.value > 0);
            }
            """;
        var uri = await OpenAsync(program);
        var parameters = At(uri, program, "Price = int");
        parameters["newName"] = "Cost";
        var edit = await _server.HandleAsync("textDocument/rename", parameters);
        Assert.Equal(program.Split("Price").Length - 1, edit!["changes"]![uri]!.AsArray().Count);

        var hover = await _server.HandleAsync("textDocument/hover", At(uri, program, "price.value"));
        Assert.Contains("price: Price", hover!["contents"]!["value"]!.GetValue<string>());
        hover = await _server.HandleAsync("textDocument/hover", At(uri, program, "5)"));
        Assert.DoesNotContain("PiperGen", hover?["contents"]?["value"]?.GetValue<string>() ?? "");
    }

    private const string Markup = """
        using System.Collections.Generic;
        record NewLot(title: string, startPrice: decimal);
        fn Card(title: string, open: bool = false, children: Html) => Html = <section>{children}</section>;
        fn Page(lots: List<NewLot>) => Html =
            <Card title="Lots" open>
                <ul>{for lot in lots { <li>{lot.title}</li> }}</ul>
            </Card>;
        fn Main() {}
        """;

    /// <summary>A component is the function it calls: coloured, hovered and gone to as one, in both its tags.</summary>
    [Fact]
    public async Task A_component_tag_is_its_function_for_the_editor()
    {
        var uri = await OpenAsync(Markup);
        var tokens = (await _server.HandleAsync("textDocument/semanticTokens/full", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } }))!["data"]!
            .AsArray().Select(n => n!.GetValue<int>()).ToArray();
        var lines = Markup.Split('\n');
        var found = new List<string>();
        for (int i = 0, line = 0, column = 0; i < tokens.Length; i += 5)
        {
            line += tokens[i];
            column = tokens[i] == 0 ? column + tokens[i + 1] : tokens[i + 1];
            if (line >= 4)
                found.Add($"{line}:{lines[line].Substring(column, tokens[i + 2])}:{SemanticTokens.TokenTypes[tokens[i + 3]]}");
        }
        Assert.Equal(["4:Card:function", "5:lot:parameter", "5:lots:parameter", "5:lot:parameter", "5:title:property", "6:Card:function", "7:Main:function"], found);

        var hover = await _server.HandleAsync("textDocument/hover", At(uri, Markup, "Card title", 1));
        Assert.Contains("fn Card(title: string, open: bool = false, children: Html) => Html", hover!["contents"]!["value"]!.GetValue<string>());
        var definition = await _server.HandleAsync("textDocument/definition", At(uri, Markup, "</Card>", 3));
        Assert.Equal(2, definition!["range"]!["start"]!["line"]!.GetValue<int>());

        // Renaming it renames both tags.
        var parameters = At(uri, Markup, "fn Card", 3);
        parameters["newName"] = "Panel";
        var edit = await _server.HandleAsync("textDocument/rename", parameters);
        Assert.Equal(3, edit!["changes"]![uri]!.AsArray().Count);
    }

    private async Task<List<string>> LabelsAsync(string text, string marker, int offset)
    {
        var uri = await OpenAsync(text);
        var items = await _server.HandleAsync("textDocument/completion", At(uri, text, marker, offset));
        return [.. items!.AsArray().Select(i => i!["label"]!.GetValue<string>())];
    }

    /// <summary>In markup, completion offers tags, attributes and values; in a hole, code's, as anywhere else.</summary>
    [Fact]
    public async Task Completion_in_markup_offers_tags_attributes_and_fields()
    {
        // A tag: HTML's elements and the components, not code's names.
        var text = Markup.Replace("<ul>", "<ul><");
        var tags = await LabelsAsync(text, "<ul><", 5);
        Assert.Contains("li", tags);
        Assert.Contains("Card", tags);
        Assert.DoesNotContain("Page", tags.Where(t => t == "Main"));
        Assert.DoesNotContain("let", tags);

        // Inside a hole's own markup, too.
        tags = await LabelsAsync(Markup.Replace("{ <li>", "{ <l"), "{ <l", 4);
        Assert.Contains("li", tags);

        // A component's attributes are the parameters not yet given.
        var attributes = await LabelsAsync(Markup.Replace("<Card title=\"Lots\" open>", "<Card open >"), "<Card open ", 11);
        Assert.Equal(["title"], attributes);

        // An HTML element's are HTML's (and htmx's).
        attributes = await LabelsAsync(Markup.Replace("<ul>", "<ul cl>"), "<ul cl", 6);
        Assert.Contains("class", attributes);
        Assert.Contains("hx-get", attributes);

        // An input's name in a form for a record: the record's fields.
        var form = """
            record NewLot(title: string, startPrice: decimal);
            fn Page() => Html =
                <form for={NewLot} method="post">
                    <input name="" />
                </form>;
            fn Main() {}
            """;
        Assert.Equal(["title", "startPrice"], await LabelsAsync(form, "name=\"\"", 6));

        // Text has nothing to offer; a hole is code.
        Assert.Empty(await LabelsAsync(Markup.Replace("<section>", "<section>Hi "), "Hi ", 3));
        Assert.Contains("startPrice", await LabelsAsync(Markup.Replace("{lot.title}", "{lot.}"), "{lot.}", 5));
    }

    /// <summary>`nameof(total)` names the variable, so renaming the variable renames it there too.</summary>
    [Fact]
    public async Task Renaming_reaches_into_nameof()
    {
        const string text = "fn Main() {\n    let total = 1;\n    PrintLine(nameof(total));\n    PrintLine(total);\n}\n";
        var uri = await OpenAsync(text);
        var parameters = At(uri, text, "total = 1");
        parameters["newName"] = "sum";
        var edit = await _server.HandleAsync("textDocument/rename", parameters);
        Assert.Equal(3, edit!["changes"]![uri]!.AsArray().Count);
    }

    [Fact]
    public async Task Completes_members_after_a_dot_and_names_elsewhere()
    {
        var text = Program.Replace("PrintLine(q.length());", "PrintLine(q.);");
        var uri = await OpenAsync(text);
        var items = await _server.HandleAsync("textDocument/completion", At(uri, text, "q.)", 2));
        var labels = items!.AsArray().Select(i => i!["label"]!.GetValue<string>()).ToList();
        Assert.Contains("x", labels);
        Assert.Contains("length", labels);

        items = await _server.HandleAsync("textDocument/completion", At(uri, text, "PrintLine(q.)", 6));
        labels = [.. items!.AsArray().Select(i => i!["label"]!.GetValue<string>())];
        Assert.Contains("p", labels);
        Assert.Contains("scale", labels);
        Assert.Contains("Point", labels);
        Assert.Contains("match", labels);
    }

    [Fact]
    public async Task Lists_document_symbols()
    {
        var uri = await OpenAsync(Program);
        var symbols = await _server.HandleAsync("textDocument/documentSymbol", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } });
        var names = symbols!.AsArray().Select(s => s!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(["Point", "extend Point", "scale", "Main"], names);
    }

    /// <summary>
    /// A plugin's declarations (here the functions `config` makes) have names from the plugin's template, not this
    /// file. VS Code refuses the whole outline if a symbol's name is outside its range ("selectionRange must be
    /// contained in fullRange"), so every name must be inside its symbol.
    /// </summary>
    [Fact]
    public async Task Every_symbols_name_is_inside_it_even_for_a_plugins_declarations()
    {
        await File.WriteAllTextAsync(Path.Combine(_directory, "piper.json"), """{ "plugins": ["config"] }""");
        var uri = await OpenAsync("""


            config Settings from "App" {
                port: int = 8080;
            }

            fn Main() {}
            """);
        var symbols = (JsonArray)(await _server.HandleAsync("textDocument/documentSymbol", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } }))!;
        static (int, int) At(JsonNode position) => (position["line"]!.GetValue<int>(), position["character"]!.GetValue<int>());
        var all = symbols.Concat(symbols.SelectMany(s => s!["children"]!.AsArray())).ToList();
        Assert.Contains(all, s => s!["name"]!.GetValue<string>().StartsWith("Load", StringComparison.Ordinal));
        Assert.All(all, s =>
        {
            var (range, selection) = (s!["range"]!, s["selectionRange"]!);
            Assert.True(At(selection["start"]!).CompareTo(At(range["start"]!)) >= 0 && At(selection["end"]!).CompareTo(At(range["end"]!)) <= 0,
                $"{s["name"]}: {selection.ToJsonString()} isn't inside {range.ToJsonString()}");
        });
    }

    [Fact]
    public async Task A_folder_with_piper_json_is_one_program()
    {
        await File.WriteAllTextAsync(Path.Combine(_directory, "piper.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(_directory, "shapes.piper"), "record Square(side: double);");
        var text = "fn Main() { let s = Square(2.0); PrintLine(s.side); }";
        await OpenAsync(text);
        Assert.All(_notifications, n => Assert.Empty(n["params"]!["diagnostics"]!.AsArray()));
    }

    [Fact]
    public async Task Publishes_piper_json_errors_and_clears_them_when_fixed()
    {
        var project = Path.Combine(_directory, "piper.json");
        await File.WriteAllTextAsync(project, "{ \"output\": \"dll\" }");
        await OpenAsync("fn Main() { }");

        var published = _notifications.Last(n => n["params"]!["uri"]!.GetValue<string>() == PiperLanguageServer.UriOf(project));
        var error = Assert.Single(published["params"]!["diagnostics"]!.AsArray())!;
        Assert.Equal("PIP0400", error["code"]!.GetValue<string>());
        Assert.Equal(2, error["range"]!["start"]!["character"]!.GetValue<int>());

        await File.WriteAllTextAsync(project, "{ \"output\": \"exe\" }");
        await _server.HandleAsync("workspace/didChangeWatchedFiles", new JsonObject
        {
            ["changes"] = new JsonArray(new JsonObject { ["uri"] = PiperLanguageServer.UriOf(project), ["type"] = 2 }),
        });
        Assert.Empty(_notifications[^1]["params"]!["diagnostics"]!.AsArray());
        Assert.Equal(PiperLanguageServer.UriOf(project), _notifications[^1]["params"]!["uri"]!.GetValue<string>());
    }

    /// <summary>
    /// A piper.json naming a plugin this piper doesn't know (one newer than the copy of the tool running the editor) still
    /// has its other plugins loaded, so code using them is understood; and the program's files say why code needing the
    /// missing one shows errors, rather than every keyword and type failing with no word of piper.json.
    /// </summary>
    [Fact]
    public async Task A_plugin_the_editor_doesnt_know_leaves_the_others_working_and_says_so()
    {
        await File.WriteAllTextAsync(Path.Combine(_directory, "piper.json"), """{ "plugins": ["state-machines", "no-such-plugin"] }""");
        await OpenAsync("""
            statemachine Door {
                initial state Closed { on Open() => Opened; }
                state Opened;
            }
            fn Main() { let door = Door(); door.Open(); }
            """);
        var mine = _notifications.Last(n => n["params"]!["uri"]!.GetValue<string>().EndsWith(".piper", StringComparison.Ordinal));
        var diagnostic = Assert.Single(mine["params"]!["diagnostics"]!.AsArray())!;
        Assert.Equal("PIP0408", diagnostic["code"]!.GetValue<string>());
        var message = diagnostic["message"]!.GetValue<string>();
        Assert.Contains("no-such-plugin", message);
        Assert.Contains("The editor's language server is piper", message);
        Assert.Contains("dotnet tool update -g PiperLang", message);
    }

    [Fact]
    public async Task Serves_framed_json_rpc_over_streams()
    {
        static byte[] Frame(string json) => Encoding.UTF8.GetBytes($"Content-Length: {Encoding.UTF8.GetByteCount(json)}\r\n\r\n{json}");
        var input = new MemoryStream([
            .. Frame("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}"""),
            .. Frame("""{"jsonrpc":"2.0","id":2,"method":"shutdown"}"""),
            .. Frame("""{"jsonrpc":"2.0","method":"exit"}"""),
        ]);
        var output = new MemoryStream();
        Assert.Equal(0, await PiperLanguageServer.RunAsync(input, output));

        output.Position = 0;
        var connection = new JsonRpcConnection(output, Stream.Null);
        var initialized = await connection.ReadAsync();
        Assert.Equal(1, initialized!["id"]!.GetValue<int>());
        Assert.True(initialized["result"]!["capabilities"]!["hoverProvider"]!.GetValue<bool>());
        var shutdown = await connection.ReadAsync();
        Assert.Equal(2, shutdown!["id"]!.GetValue<int>());
    }
    private static JsonObject WholeDocument(string uri, string text) => new()
    {
        ["textDocument"] = new JsonObject { ["uri"] = uri },
        ["range"] = new JsonObject
        {
            ["start"] = new JsonObject { ["line"] = 0, ["character"] = 0 },
            ["end"] = new JsonObject { ["line"] = text.Count(c => c == '\n') + 1, ["character"] = 0 },
        },
    };

    [Fact]
    public async Task Signature_help_shows_the_parameter_being_written()
    {
        var text = Program.Replace("let q = scale(p, 2.0);", "let q = scale(p, ");
        var uri = await OpenAsync(text);

        var help = await _server.HandleAsync("textDocument/signatureHelp", At(uri, text, "scale(p, ", "scale(p, ".Length));

        var signature = Assert.Single(help!["signatures"]!.AsArray());
        Assert.Equal("fn scale(p: Point, by: double) => Point", signature!["label"]!.GetValue<string>());
        Assert.Equal(1, help["activeParameter"]!.GetValue<int>());
    }

    [Fact]
    public async Task Signature_help_lists_records_and_dotnet_overloads()
    {
        var text = "fn Main() {\n    let p = Point(1.0, 2.0);\n    System.Console.WriteLine($\"{p.x}\");\n}\nrecord Point(x: double, y: double);";
        var uri = await OpenAsync(text);

        var record = await _server.HandleAsync("textDocument/signatureHelp", At(uri, text, "1.0, 2.0", "1.0, ".Length));
        Assert.Equal("Point(x: double, y: double)", record!["signatures"]![0]!["label"]!.GetValue<string>());
        Assert.Equal(1, record["activeParameter"]!.GetValue<int>());

        var overloads = await _server.HandleAsync("textDocument/signatureHelp", At(uri, text, "$\"{p.x}\""));
        var labels = overloads!["signatures"]!.AsArray().Select(s => s!["label"]!.GetValue<string>()).ToList();
        Assert.Contains("fn Console.WriteLine(value: string)", labels);
        Assert.Contains("fn Console.WriteLine()", labels);
        // The comma inside the interpolated string isn't an argument separator.
        Assert.Equal(0, overloads["activeParameter"]!.GetValue<int>());
    }

    [Fact]
    public async Task Inlay_hints_show_inferred_types()
    {
        var uri = await OpenAsync(Program);

        var hints = (JsonArray)(await _server.HandleAsync("textDocument/inlayHint", WholeDocument(uri, Program)))!;

        var labels = hints.Select(h => h!["label"]!.GetValue<string>()).ToList();
        Assert.Equal([": Point", ": Point"], labels);
        var position = hints[0]!["position"]!;
        Assert.Equal((9, 9), (position["line"]!.GetValue<int>(), position["character"]!.GetValue<int>()));
    }

    [Fact]
    public async Task Semantic_tokens_classify_names()
    {
        var text = "enum Shape { Circle(r: double), Empty }\nfn area(s: Shape) => double = match s { Circle(r) => r * r, Empty => 0.0 };";
        var uri = await OpenAsync(text);

        var tokens = await _server.HandleAsync("textDocument/semanticTokens/full", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } });

        // Decode the relative groups of five into (line, column, length, type).
        var data = tokens!["data"]!.AsArray().Select(d => d!.GetValue<int>()).ToList();
        var decoded = new List<(int Line, int Column, string Text, string Type)>();
        int line = 0, column = 0;
        var lines = text.Split('\n');
        for (int i = 0; i < data.Count; i += 5)
        {
            column = data[i] == 0 ? column + data[i + 1] : data[i + 1];
            line += data[i];
            decoded.Add((line, column, lines[line].Substring(column, data[i + 2]), SemanticTokens.TokenTypes[data[i + 3]]));
        }
        Assert.Contains((0, 5, "Shape", "enum"), decoded);
        Assert.Contains((0, 13, "Circle", "enumMember"), decoded);
        Assert.Contains((1, 3, "area", "function"), decoded);
        Assert.Contains((1, 8, "s", "parameter"), decoded);
        Assert.Contains(decoded, t => t is { Line: 1, Text: "Empty", Type: "enumMember" });
    }

    [Fact]
    public async Task A_quick_fix_adds_missing_match_arms()
    {
        var text = """
            enum Shape { Circle(r: double), Rect(w: double, h: double), Empty }

            fn area(s: Shape) => double = match s {
                Circle(r) => r * r
            };
            """.ReplaceLineEndings("\n");
        var uri = await OpenAsync(text);
        var diagnostics = _notifications[^1]["params"]!["diagnostics"]!.AsArray();
        Assert.Equal("PIP0230", Assert.Single(diagnostics)!["code"]!.GetValue<string>());

        var request = WholeDocument(uri, text);
        request["context"] = new JsonObject { ["diagnostics"] = diagnostics.DeepClone() };
        var actions = (JsonArray)(await _server.HandleAsync("textDocument/codeAction", request))!;

        var action = Assert.Single(actions)!;
        Assert.Equal("Add the missing match arms", action["title"]!.GetValue<string>());
        var edit = Assert.Single(action["edit"]!["changes"]![uri]!.AsArray())!;
        var source = new Piper.Text.SourceText(text);
        int Offset(JsonNode position) => source.GetPosition(position["line"]!.GetValue<int>(), position["character"]!.GetValue<int>());
        var start = Offset(edit["range"]!["start"]!);
        var fixedText = text[..start] + edit["newText"]!.GetValue<string>() + text[Offset(edit["range"]!["end"]!)..];
        Assert.Equal("""
            enum Shape { Circle(r: double), Rect(w: double, h: double), Empty }

            fn area(s: Shape) => double = match s {
                Circle(r) => r * r,
                Rect(_, _) => throw System.NotImplementedException(),
                Empty => throw System.NotImplementedException(),
            };
            """.ReplaceLineEndings("\n"), fixedText);

        await _server.HandleAsync("textDocument/didChange", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri, ["version"] = 2 },
            ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = fixedText }),
        });
        Assert.Empty(_notifications[^1]["params"]!["diagnostics"]!.AsArray());
    }
    [Theory]
    [InlineData("""
        // Builds a greeting.
        using System;

        fn greet(name: string) => string = StringBuilder().Append("hello ").Append(name).ToString();
        """, "System.Text", """
        // Builds a greeting.
        using System;
        using System.Text;

        fn greet(name: string) => string = StringBuilder().Append("hello ").Append(name).ToString();
        """)]
    [InlineData("""
        // Freezes a list.
        using System.Collections.Generic;

        fn freeze(xs: List<int>) => int = xs.ToImmutableArray().Length;
        """, "System.Collections.Immutable", """
        // Freezes a list.
        using System.Collections.Generic;
        using System.Collections.Immutable;

        fn freeze(xs: List<int>) => int = xs.ToImmutableArray().Length;
        """)]
    [InlineData("""
        // Builds a greeting.
        fn greet(name: string) => string = StringBuilder().Append(name).ToString();
        """, "System.Text", """
        // Builds a greeting.
        using System.Text;

        fn greet(name: string) => string = StringBuilder().Append(name).ToString();
        """)]
    [InlineData("""
        namespace Greetings;

        using System.Text;

        fn read(path: string) => string = File.ReadAllText(path);
        """, "System.IO", """
        namespace Greetings;

        using System.IO;
        using System.Text;

        fn read(path: string) => string = File.ReadAllText(path);
        """)]
    public async Task A_quick_fix_adds_the_using_a_name_needs(string text, string @namespace, string expected)
    {
        text = text.ReplaceLineEndings("\n");
        var uri = await OpenAsync(text);
        var diagnostics = _notifications[^1]["params"]!["diagnostics"]!.AsArray();
        Assert.NotEmpty(diagnostics);

        var request = WholeDocument(uri, text);
        request["context"] = new JsonObject { ["diagnostics"] = diagnostics.DeepClone() };
        var actions = (JsonArray)(await _server.HandleAsync("textDocument/codeAction", request))!;

        var action = Assert.Single(actions)!;
        Assert.Equal($"Add 'using {@namespace};'", action["title"]!.GetValue<string>());
        Assert.True(action["isPreferred"]!.GetValue<bool>());
        var edit = Assert.Single(action["edit"]!["changes"]![uri]!.AsArray())!;
        var source = new Piper.Text.SourceText(text);
        int Offset(JsonNode position) => source.GetPosition(position["line"]!.GetValue<int>(), position["character"]!.GetValue<int>());
        var start = Offset(edit["range"]!["start"]!);
        var fixedText = text[..start] + edit["newText"]!.GetValue<string>() + text[Offset(edit["range"]!["end"]!)..];
        Assert.Equal(expected.ReplaceLineEndings("\n"), fixedText);

        await _server.HandleAsync("textDocument/didChange", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri, ["version"] = 2 },
            ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = fixedText }),
        });
        Assert.Empty(_notifications[^1]["params"]!["diagnostics"]!.AsArray());
    }

    [Fact]
    public async Task A_quick_fix_writes_a_spreads_three_dots()
    {
        var text = """
            record P(x: int, y: int);

            fn f(p: P, xs: List<int>) => int {
                let q = { ..p, y: 5 };
                match [q.y, ..xs] { [a, ..rest] => a + rest.Count, _ => 0 }
            }
            """.ReplaceLineEndings("\n");
        text = "using System.Collections.Generic;\n\n" + text;
        var uri = await OpenAsync(text);
        var diagnostics = _notifications[^1]["params"]!["diagnostics"]!.AsArray();
        Assert.Equal(["PIP0116", "PIP0116", "PIP0116"], diagnostics.Select(d => d!["code"]!.GetValue<string>()));

        var request = WholeDocument(uri, text);
        request["context"] = new JsonObject { ["diagnostics"] = diagnostics.DeepClone() };
        var actions = (JsonArray)(await _server.HandleAsync("textDocument/codeAction", request))!;

        // One for each, fixing its own error.
        Assert.Equal(3, actions.Count);
        Assert.All(actions, a => Assert.Equal("Change '..' to '...'", a!["title"]!.GetValue<string>()));
        Assert.All(actions, a => Assert.Single(a!["diagnostics"]!.AsArray()));
        var source = new Piper.Text.SourceText(text);
        int Offset(JsonNode position) => source.GetPosition(position["line"]!.GetValue<int>(), position["character"]!.GetValue<int>());
        var fixedText = text;
        foreach (var edit in actions.Select(a => Assert.Single(a!["edit"]!["changes"]![uri]!.AsArray())!).OrderByDescending(e => Offset(e["range"]!["start"]!)))
            fixedText = fixedText[..Offset(edit["range"]!["start"]!)] + edit["newText"]!.GetValue<string>() + fixedText[Offset(edit["range"]!["end"]!)..];
        Assert.Equal(text.Replace("..", "..."), fixedText);

        await _server.HandleAsync("textDocument/didChange", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri, ["version"] = 2 },
            ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = fixedText }),
        });
        Assert.Empty(_notifications[^1]["params"]!["diagnostics"]!.AsArray());
    }

    [Fact]
    public async Task No_using_is_offered_for_a_name_nothing_defines()
    {
        var text = "fn f() => int = Nonesuch.Count;";
        var uri = await OpenAsync(text);
        var request = WholeDocument(uri, text);
        request["context"] = new JsonObject { ["diagnostics"] = _notifications[^1]["params"]!["diagnostics"]!.DeepClone() };
        Assert.Empty((JsonArray)(await _server.HandleAsync("textDocument/codeAction", request))!);
    }
    [Fact]
    public async Task A_quick_fix_adds_the_using_for_a_name_in_another_of_the_programs_namespaces()
    {
        await File.WriteAllTextAsync(Path.Combine(_directory, "piper.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(_directory, "shapes.piper"), "namespace Geometry.Shapes;\n\nfn Twice(n: int) => int = n * 2;\n");
        var text = "fn Main() { PrintLine(Twice(21)); }";
        await File.WriteAllTextAsync(Path.Combine(_directory, "main.piper"), text);
        var uri = await OpenAsync(text);

        var request = WholeDocument(uri, text);
        request["context"] = new JsonObject { ["diagnostics"] = _notifications[^1]["params"]!["diagnostics"]!.DeepClone() };
        var actions = (JsonArray)(await _server.HandleAsync("textDocument/codeAction", request))!;

        var action = Assert.Single(actions)!;
        Assert.Equal("Add 'using Geometry.Shapes;'", action["title"]!.GetValue<string>());
        Assert.Equal("using Geometry.Shapes;\n\n", Assert.Single(action["edit"]!["changes"]![uri]!.AsArray())!["newText"]!.GetValue<string>());
    }
}
