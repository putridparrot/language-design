using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Piper.Plugins;
using Piper.Text;

namespace Piper.Tests;

/// <summary>
/// The web plugin's `mcp` in a `server`: its endpoints as tools for AI agents. The program runs a real server, calls it
/// over HTTP as a client does, and prints each answer; the tests read them.
/// </summary>
public class McpClauseTests
{
    private static readonly Lazy<(ImmutableArray<IPiperPlugin> Plugins, ProgramReferences References)> Web = new(() =>
    {
        var (plugins, errors) = PluginLoader.Load(PluginsDirectory(),
            ["Piper.Plugins.Services/bin/plugin/Piper.Plugins.Services.dll", "Piper.Plugins.Web/bin/plugin/Piper.Plugins.Web.dll", "Piper.Plugins.Api/bin/plugin/Piper.Plugins.Api.dll"]);
        Assert.Empty(errors);
        var (references, referenceErrors) = ProgramReferences.Resolve(
            Path.GetTempPath(), ImmutableDictionary<string, string>.Empty, [.. plugins.SelectMany(p => p.Frameworks)], [.. plugins.SelectMany(PluginLoader.References)]);
        Assert.Empty(referenceErrors);
        return (plugins, references);
    });

    private static string PluginsDirectory([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "plugins"));

    private static CompilationResult Compile(string text) =>
        Compilation.Compile([new SourceText(text, "main.piper")], new CompilationOptions { Plugins = Web.Value.Plugins, References = Web.Value.References });

    private const string Program = """"
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Net.Http;
        using System.Security.Claims;
        using System.Text;
        using System.Text.Encodings.Web;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.AspNetCore.Authentication;
        using Microsoft.AspNetCore.Builder;
        using Microsoft.AspNetCore.Http;
        using Microsoft.Extensions.DependencyInjection;
        using Microsoft.Extensions.Logging;
        using Microsoft.Extensions.Options;
        using Piper.Web;

        newtype ItemId = int;
        enum Colour { Red, Green }
        enum Move { Stop, Go(speed: int, why: string? = null) }
        record Item(id: ItemId, title: string, colour: Colour?, count: int = 1);
        record NewItem(title: string, colour: Colour? = None, move: Move? = None) requires title.Length > 0 else "Give it a title.";
        newtype Seats = int requires value > 0 && value <= 20;
        enum Pay { Cash, Card(number: string) requires number.Length == 16 }
        record Booking(code: string, seats: Seats, spare: Seats?, names: List<string>, low: int, high: int, pay: Pay)
            requires code.Length >= 2 && code.Length <= 10 && code.All(c => char.IsAsciiLetterUpper(c))
            requires names.Count <= 3
            requires low <= high else "The lowest can't be more than the highest.";
        record Times(at: DateTime, on: DateOnly, from: TimeOnly?);
        record Tree(name: string, children: List<Tree>);
        [Status(409)] enum Refusal { Taken(title: string) }

        [Piper.Runtime.Shareable] class Counts() {
            mut alive: int = 0;
            mut added: int = 0;
            fn Use(by: int) { this.alive += by; }
            fn Add() => int { this.added += 1; this.added }
            fn Alive() => int = this.alive;
            mut lost: int = 0;
            fn Lose() { this.lost += 1; }
            fn Lost() => int = this.lost;
        }

        /// A request's own service, which must be disposed with it.
        class Usage(counts: Counts): IDisposable {
            fn Use() => bool { counts.Use(1); true }
            fn Dispose() { counts.Use(-1); }
        }

        class HeaderAuthentication(options: IOptionsMonitor<AuthenticationSchemeOptions>, logger: ILoggerFactory, encoder: UrlEncoder)
            : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder) {
            protected override fn HandleAuthenticateAsync() => Task<AuthenticateResult> {
                let name = this.Request.Headers["X-User"].ToString();
                if name == "" { return Task.FromResult(AuthenticateResult.NoResult()); }
                let identity = ClaimsIdentity("Header");
                identity.AddClaim(Claim(ClaimTypes.Name, name));
                if name == "admin" { identity.AddClaim(Claim(ClaimTypes.Role, "admin")); }
                Task.FromResult(AuthenticateResult.Success(AuthenticationTicket(ClaimsPrincipal(identity), "Header")))
            }
        }

        policies Security {
            authorize "admin" roles "admin";
            ratelimit "twice" fixed 2 per hour per user;
        }

        api ItemsApi "/api" {
            /// Finds an item by its number.
            fn Item(id: ItemId) => Item? = get "/items/{id:int}";
            /// Adds an item.
            fn AddItem(note: string?, item: NewItem) => Result<Item, Refusal> = post "/items";
        }

        endpoints Items: ItemsApi "/api" authorize idempotent {
            get "/items/{id:int}" (id: ItemId) => if id == ItemId(3) { Some(Item(id, "three", Some(Colour.Green))) } else { None };
            post "/items" (note: string?, item: NewItem, counts: Counts) => {
                if item.title == "taken" { Err(Refusal.Taken(item.title)) } else { Ok(Item(ItemId(counts.Add()), item.title, item.colour)) }
            };
        }

        endpoints More "/more" {
            /// Who's asking, and through what.
            get Who "/who" (user: ClaimsPrincipal, http: HttpContext, used: Usage) =>
                $"{user.Identity?.Name ?? "nobody"} {http.Request.Path} {http.Request.Headers["Cookie"]} {http.Request.Headers["Mcp-Method"]} {used.Use()}";
            /// Removes one.
            delete Remove "/{name}" authorize "admin" (name: string) => $"removed {name}";
            /// Removes everything.
            delete Clear "/{name}/all" (name: string) => $"cleared {name}";
            /// Limited.
            get Limited "/limited" authorize ratelimit "twice" () => "ok";
            /// By tags.
            get Tagged "/tagged" (tag: string[], since: DateTime?, colour: Colour?) => [...tag, $"{colour ?? Colour.Green}"].ToList();
            /// A tree.
            get Trees "/trees" (depth: int) => Tree("root", [Tree("leaf", [])]);
            /// Breaks.
            get Broken "/broken" () => { let zero = 0; $"{1 / zero}" };
            /// Times.
            get When "/when" (at: DateTime, from: TimeOnly?) => Times(at, DateOnly(2026, 1, 2), from);
            /// Headers.
            get Headers "/headers" ([Microsoft.AspNetCore.Mvc.FromHeader(Name = "X-Tenant")] tenant: string?, [Microsoft.AspNetCore.Mvc.FromHeader(Name = "X-Forwarded-For")] proxied: string?) =>
                $"{tenant ?? "none"} {proxied ?? "none"}";
            /// Books seats.
            post Book "/bookings" (booking: Booking, extra: Seats?) => booking;
            /// Nothing to say.
            put Touch "/touch" () => { let _ = 1; };
            get Page "/page" () => <p>hello</p>;
        }

        server App {
            urls "http://127.0.0.1:0";
            singleton Counts;
            scoped Usage;
            policies Security;
            configure {
                builder.Logging.ClearProviders();
                builder.Services.AddHttpContextAccessor();
                builder.Services.AddAuthentication("Header").AddScheme<AuthenticationSchemeOptions, HeaderAuthentication>("Header", options => {});
            }
            // The MCP request is still the current one after a tool's own request has come and gone.
            use {
                app.Use(async (context: HttpContext, next: RequestDelegate) => {
                    let accessor = context.RequestServices.GetRequiredService<IHttpContextAccessor>();
                    await next(context);
                    if context.Request.Path == PathString("/mcp") && accessor.HttpContext != context { app.Services.GetRequiredService<Counts>().Lose(); }
                });
            }
            mcp "/mcp" {
                tools Items;
                tools More { Who, Book, Remove, Limited, Tagged, Trees, Broken, Touch, When, Headers };
            }
            mcp "/private" authorize { tools Items { Item }; }
            endpoints Items, More;
        }

        async fn Main() {
            let app = App();
            await app.StartAsync();
            using let client = HttpClient();
            client.BaseAddress = Uri(app.Urls.First());

            async fn Post(label: string, body: string, headers: string = "", path: string = "/mcp", content: string = "application/json") {
                using let request = HttpRequestMessage(HttpMethod.Post, path);
                request.Content = StringContent(body, Encoding.UTF8, content);
                for header in headers.Split(';').Where(h => h != "") {
                    let at = header.IndexOf('=');
                    request.Headers.TryAddWithoutValidation(header.Substring(0, at), header.Substring(at + 1));
                }
                using let answer = await client.SendAsync(request);
                PrintLine($"{label}|{(int)answer.StatusCode}|{await answer.Content.ReadAsStringAsync()}");
            }
            // As an earlier version's client calls, with no headers of the protocol's; and as the current one's does.
            async fn Call(label: string, user: string, tool: string, arguments: string) {
                await Post(label, """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"TOOL","arguments":ARGS}}""".Replace("TOOL", tool).Replace("ARGS", arguments),
                    if user == "" { "" } else { $"X-User={user};Cookie=a=b" });
            }
            let meta = "\"_meta\":{\"io.modelcontextprotocol/protocolVersion\":\"2026-07-28\",\"io.modelcontextprotocol/clientCapabilities\":{}}";
            let version = "MCP-Protocol-Version=2026-07-28;";

            await Post("list", """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            await Call("found", "ada", "Item", """{"id":3}""");
            await Call("missing", "ada", "Item", """{"id":4}""");
            await Call("unsigned", "", "Item", """{"id":3}""");
            await Call("not a number", "ada", "Item", """{"id":"x"}""");
            await Call("no id", "ada", "Item", "{}");
            await Call("unknown argument", "ada", "Item", """{"id":3,"nope":1}""");
            await Call("object id", "ada", "Item", """{"id":{"a":1}}""");
            await Call("add", "ada", "AddItem", """{"item":{"title":"one","colour":"Red"},"idempotencyKey":"k1"}""");
            await Call("add again", "ada", "AddItem", """{"item":{"title":"one","colour":"Red"},"idempotencyKey":"k1"}""");
            await Call("add other", "ada", "AddItem", """{"item":{"title":"two"},"idempotencyKey":"k1"}""");
            await Call("taken", "ada", "AddItem", """{"item":{"title":"taken"}}""");
            await Call("invalid", "ada", "AddItem", """{"item":{"title":""}}""");
            await Call("who", "ada", "Who", "{}");
            await Call("forbidden", "ada", "Remove", """{"name":"x"}""");
            await Call("removed", "admin", "Remove", """{"name":"a b%25/all"}""");
            await Call("empty", "admin", "Remove", """{"name":""}""");
            for user in ["ada", "ada", "ada", "bob"] { await Call($"limited {user}", user, "Limited", "{}"); }
            await Call("tagged", "", "Tagged", """{"tag":["a&b","c"],"colour":"Red"}""");
            await Call("tree", "", "Trees", """{"depth":1}""");
            await Call("broken", "", "Broken", "{}");
            await Call("touch", "", "Touch", "{}");
            await Call("when", "", "When", """{"at":"2026-01-02T03:04:05","from":"09:30:00"}""");
            await Call("header", "", "Headers", """{"tenant":"acme"}""");
            await Call("proxy header", "", "Headers", """{"proxied":"10.0.0.1"}""");
            await Post("book", """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"Book","arguments":{"booking":{"code":"AB","seats":20,"names":[],"low":1,"high":1,"pay":"Cash"}}}}""");
            await Post("book too many", """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"Book","arguments":{"booking":{"code":"AB","seats":21,"names":[],"low":1,"high":1,"pay":"Cash"}}}}""");
            await Post("client header", """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"Headers","arguments":{"tenant":"other"}}}""", "X-Tenant=acme");
            await Call("not served", "admin", "Clear", """{"name":"x"}""");

            await Post("private unsigned", """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", path: "/private");
            await Post("private", """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", "X-User=ada", "/private");

            await Post("initialize", """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");
            await Post("initialized", """{"jsonrpc":"2.0","method":"notifications/initialized"}""", "MCP-Protocol-Version=2025-06-18");
            await Post("old version", """{"jsonrpc":"2.0","id":1,"method":"ping"}""", "MCP-Protocol-Version=2020-01-01");
            await Post("discover", "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"server/discover\",\"params\":{" + meta + "}}", version + "Mcp-Method=server/discover");
            let call = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"Trees\",\"arguments\":{\"depth\":1}," + meta + "}}";
            await Post("current", call, version + "Mcp-Method=tools/call;Mcp-Name==?base64?VHJlZXM=?=");
            await Post("no headers", call);
            await Post("wrong name", call, version + "Mcp-Method=tools/call;Mcp-Name=Item");
            await Post("wrong method", call, version + "Mcp-Method=tools/list;Mcp-Name=Trees");
            await Post("unknown method", "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"nope\",\"params\":{" + meta + "}}", version + "Mcp-Method=nope");
            await Post("not json", "{", "");
            await Post("twice", """{"jsonrpc":"2.0","id":1,"id":2,"method":"ping"}""");
            await Post("form", "a=b", content: "application/x-www-form-urlencoded");
            await Post("other site", """{"jsonrpc":"2.0","id":1,"method":"ping"}""", "Origin=https://evil.example");
            await Post("renamed site", """{"jsonrpc":"2.0","id":1,"method":"ping"}""", "Origin=http://evil.example;Host=evil.example");
            await Post("own site", """{"jsonrpc":"2.0","id":1,"method":"ping"}""", $"Origin={app.Urls.First()}");
            PrintLine($"get|{(int)(await client.GetAsync("/mcp")).StatusCode}|");
            PrintLine($"alive|{app.Services.GetRequiredService<Counts>().Alive()}|");
            PrintLine($"lost|{app.Services.GetRequiredService<Counts>().Lost()}|");
            await app.StopAsync();
        }
        """";

    private static readonly Lazy<Dictionary<string, (int Status, string Body)>> Answers = new(() =>
    {
        var result = Compile(Program);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors) + run.Output);
        var answers = new Dictionary<string, (int, string)>();
        foreach (var line in run.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.TrimEnd('\r').Split('|', 3);
            var label = parts[0];
            while (answers.ContainsKey(label))
                label += "+";
            answers[label] = (int.Parse(parts[1]), parts[2]);
        }
        return answers;
    });

    private static JsonElement Answer(string label, int status = 200)
    {
        var (got, body) = Answers.Value[label];
        Assert.True(got == status, $"{label}: {got} {body}");
        return JsonDocument.Parse(body).RootElement;
    }

    private static JsonElement Result(string label, int status = 200) => Answer(label, status).GetProperty("result");

    private static string Text(JsonElement result) => result.GetProperty("content")[0].GetProperty("text").GetString()!;

    /// <summary>A call that worked: its structured answer.</summary>
    private static string Worked(string label)
    {
        var result = Result(label);
        Assert.False(result.GetProperty("isError").GetBoolean(), $"{label}: {result}");
        return result.GetProperty("structuredContent").GetRawText();
    }

    /// <summary>A call that didn't: what the agent is told.</summary>
    private static string Failed(string label)
    {
        var result = Result(label);
        Assert.True(result.GetProperty("isError").GetBoolean(), $"{label}: {result}");
        return Text(result);
    }

    private static JsonElement Tool(string name) => Result("list").GetProperty("tools").EnumerateArray().Single(t => t.GetProperty("name").GetString() == name);

    [Fact]
    public void Tools_are_the_endpoints_named_by_their_own_names_or_the_apis()
    {
        var names = Result("list").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString());
        Assert.Equal(["AddItem", "Book", "Broken", "Headers", "Item", "Limited", "Remove", "Tagged", "Touch", "Trees", "When", "Who"], names);
        Assert.Equal("Finds an item by its number.", Tool("Item").GetProperty("description").GetString());
        Assert.Equal("Removes one.", Tool("Remove").GetProperty("description").GetString());
        Assert.Equal("""{"readOnlyHint":true}""", Tool("Item").GetProperty("annotations").GetRawText());
        Assert.Equal("""{"readOnlyHint":false,"destructiveHint":true,"idempotentHint":true}""", Tool("Remove").GetProperty("annotations").GetRawText());
        Assert.Equal("""{"readOnlyHint":false}""", Tool("AddItem").GetProperty("annotations").GetRawText());
    }

    /// <summary>What a `requires` says is in what a tool takes, as limits or else in words, and is checked all the same.</summary>
    [Fact]
    public void A_tools_schemas_say_what_requires_does()
    {
        var takes = Tool("Book").GetProperty("inputSchema").GetProperty("properties");
        Assert.Equal("""{"type":["integer","null"],"minimum":1,"maximum":20}""", takes.GetProperty("extra").GetRawText());
        var booking = takes.GetProperty("booking");
        Assert.Equal("The lowest can't be more than the highest.", booking.GetProperty("description").GetString());
        var fields = booking.GetProperty("properties");
        var code = fields.GetProperty("code");
        Assert.Equal((2, 10), (code.GetProperty("minLength").GetInt32(), code.GetProperty("maxLength").GetInt32()));
        Assert.Equal("Requires: code.Length >= 2 && code.Length <= 10 && code.All(c => char.IsAsciiLetterUpper(c))", code.GetProperty("description").GetString());
        Assert.Equal("""{"type":"integer","minimum":1,"maximum":20}""", fields.GetProperty("seats").GetRawText());
        Assert.Equal("""{"type":["integer","null"],"minimum":1,"maximum":20}""", fields.GetProperty("spare").GetRawText());
        Assert.Equal("""{"type":"array","items":{"type":"string"},"maxItems":3}""", fields.GetProperty("names").GetRawText());
        Assert.Equal("""{"type":"string","minLength":16,"maxLength":16}""", fields.GetProperty("pay").GetProperty("anyOf")[1].GetProperty("properties").GetProperty("number").GetRawText());
        Assert.Equal("""{"type":"string","minLength":1}""", Tool("AddItem").GetProperty("inputSchema").GetProperty("properties").GetProperty("item").GetProperty("properties").GetProperty("title").GetRawText());

        // An answer has met them already.
        var answer = Tool("Book").GetProperty("outputSchema").GetProperty("properties");
        Assert.Equal("""{"type":"string"}""", answer.GetProperty("code").GetRawText());
        Assert.Equal("""{"type":"integer"}""", answer.GetProperty("seats").GetRawText());

        Assert.Contains("\"seats\":20", Worked("book"));
        Assert.Contains("400", Failed("book too many"));
    }

    [Fact]
    public void A_tools_schemas_describe_pipers_types_as_json()
    {
        Assert.Equal("""{"type":"object","properties":{"id":{"type":"integer"}},"additionalProperties":false,"required":["id"]}""", Tool("Item").GetProperty("inputSchema").GetRawText());
        Assert.Equal(
            """{"type":"object","properties":{"id":{"type":"integer"},"title":{"type":"string"},"colour":{"anyOf":[{"type":"string","enum":["Red","Green"]},{"type":"null"}]},"count":{"type":"integer","default":1}},"required":["id","title"]}""",
            Tool("Item").GetProperty("outputSchema").GetRawText());

        var add = Tool("AddItem").GetProperty("inputSchema");
        Assert.Equal("""["item"]""", add.GetProperty("required").GetRawText());
        Assert.Equal("""{"type":["string","null"]}""", add.GetProperty("properties").GetProperty("note").GetRawText());
        Assert.True(add.GetProperty("properties").TryGetProperty("idempotencyKey", out _));
        var item = add.GetProperty("properties").GetProperty("item");
        Assert.Equal("""["title"]""", item.GetProperty("required").GetRawText());
        Assert.Equal(
            """{"anyOf":[{"anyOf":[{"type":"string","enum":["Stop"]},{"type":"object","properties":{"kind":{"type":"string","enum":["Go"]},"speed":{"type":"integer"},"why":{"type":["string","null"]}},"required":["kind","speed"]}]},{"type":"null"}]}""",
            item.GetProperty("properties").GetProperty("move").GetRawText());

        // Only what the caller sends: not the user, the request or a service.
        Assert.Equal("""{"type":"object","properties":{},"additionalProperties":false}""", Tool("Who").GetProperty("inputSchema").GetRawText());
        Assert.Equal("""{"type":"array","items":{"type":"string"}}""", Tool("Tagged").GetProperty("inputSchema").GetProperty("properties").GetProperty("tag").GetRawText());
        Assert.Equal("""{"type":"object","properties":{"result":{"type":"array","items":{"type":"string"}}},"required":["result"]}""", Tool("Tagged").GetProperty("outputSchema").GetRawText());
        // A time as .NET writes it may have no time zone, which a format with one would have a client refuse.
        var times = Tool("When").GetProperty("outputSchema").GetProperty("properties");
        Assert.False(times.GetProperty("at").TryGetProperty("format", out _));
        Assert.False(times.GetProperty("from").TryGetProperty("format", out _));
        Assert.Equal("date", times.GetProperty("on").GetProperty("format").GetString());
        Assert.Equal("date-time", Tool("When").GetProperty("inputSchema").GetProperty("properties").GetProperty("at").GetProperty("format").GetString());
        // One that contains itself is written once, and referred to.
        Assert.Equal(
            """{"$ref":"#/$defs/Tree","type":"object","$defs":{"Tree":{"type":"object","properties":{"name":{"type":"string"},"children":{"type":"array","items":{"$ref":"#/$defs/Tree"}}},"required":["name","children"]}}}""",
            Tool("Trees").GetProperty("outputSchema").GetRawText());
        Assert.False(Tool("Touch").TryGetProperty("outputSchema", out _));
    }

    [Fact]
    public void A_call_is_the_request_it_stands_for()
    {
        Assert.Equal("""{"id":3,"title":"three","colour":"Green","count":1}""", Worked("found"));
        Assert.Equal("""{"result":"ada /more/who a=b  True"}""", Worked("who"));
        Assert.Equal("""{"result":["a&b","c","Red"]}""", Worked("tagged"));
        Assert.Equal("""{"name":"root","children":[{"name":"leaf","children":[]}]}""", Worked("tree"));
        Assert.Equal("""{"at":"2026-01-02T03:04:05","on":"2026-01-02","from":"09:30:00"}""", Worked("when"));
        Assert.Equal("Done.", Text(Result("touch")));
        // Its services are disposed with it.
        Assert.Equal(0, Answers.Value["alive"].Status);
        // And the MCP request is still IHttpContextAccessor's once a tool's own has come and gone.
        Assert.Equal(0, Answers.Value["lost"].Status);
    }

    [Fact]
    public void Its_policies_and_checks_apply()
    {
        Assert.Contains("401", Failed("unsigned"));
        Assert.Contains("403", Failed("forbidden"));
        Assert.Contains("404", Failed("missing"));
        Assert.Contains("\"kind\":\"Taken\"", Failed("taken"));
        Assert.Contains("409", Failed("taken"));
        Assert.Contains("400", Failed("invalid"));
        Assert.Equal("""{"result":"ok"}""", Worked("limited ada"));
        Assert.Equal("""{"result":"ok"}""", Worked("limited ada+"));
        Assert.Contains("429", Failed("limited ada++"));
        Assert.Equal("""{"result":"ok"}""", Worked("limited bob"));
        // An exception's message isn't the caller's to see.
        Assert.Equal("""{"title":"Internal Server Error","status":500}""", Failed("broken"));
    }

    [Fact]
    public void A_retry_with_the_same_key_is_answered_with_the_first()
    {
        Assert.Equal("""{"id":1,"title":"one","colour":"Red","count":1}""", Worked("add"));
        Assert.Equal(Worked("add"), Worked("add again"));
        Assert.Contains("422", Failed("add other"));
    }

    [Fact]
    public void A_wrong_argument_is_said_so_it_can_be_put_right()
    {
        Assert.Equal("Item needs 'id'.", Failed("no id"));
        Assert.Equal("Item has no argument 'nope'; it takes 'id'.", Failed("unknown argument"));
        Assert.Contains("'id' should be", Failed("object id"));
        Assert.Contains("404", Failed("not a number"));
        Assert.Equal("'name' can't be empty.", Failed("empty"));
    }

    [Fact]
    public void An_agent_cant_change_what_the_client_or_a_proxy_says()
    {
        Assert.Equal("""{"result":"acme none"}""", Worked("header"));
        Assert.Equal("Headers has no argument 'proxied'; it takes 'tenant'.", Failed("proxy header"));
        Assert.Equal("'tenant' is already given by the client, as its X-Tenant header: leave it out.", Failed("client header"));
    }

    /// <summary>`Remove("a b/all")` stays Remove, rather than reaching `/{name}/all`, which isn't served.</summary>
    [Fact]
    public void A_value_with_a_slash_cant_reach_another_endpoint()
    {
        Assert.Equal("""{"result":"removed a b%25%2Fall"}""", Worked("removed"));
        Assert.Equal("Unknown tool: Clear", Answer("not served").GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public void The_address_has_policies_of_its_own()
    {
        Assert.Equal(401, Answers.Value["private unsigned"].Status);
        Assert.Equal("Item", Assert.Single(Result("private").GetProperty("tools").EnumerateArray()).GetProperty("name").GetString());
    }

    [Fact]
    public void Each_version_of_the_protocol_is_answered_as_it_says()
    {
        Assert.Equal("2025-06-18", Result("initialize").GetProperty("protocolVersion").GetString());
        Assert.Equal("App", Result("initialize").GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.Equal((202, ""), Answers.Value["initialized"]);
        Answer("old version", 400);

        Assert.Equal("private", Result("discover").GetProperty("cacheScope").GetString());
        Assert.Equal("complete", Result("current").GetProperty("resultType").GetString());
        foreach (var label in new[] { "no headers", "wrong name", "wrong method" })
            Assert.Equal(-32020, Answer(label, 400).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32601, Answer("unknown method", 404).GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public void Only_json_and_only_this_sites_pages()
    {
        Assert.Equal(-32700, Answer("not json", 400).GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(-32700, Answer("twice", 400).GetProperty("error").GetProperty("code").GetInt32());
        Answer("form", 415);
        Answer("other site", 403);
        Answer("renamed site", 403);
        Answer("own site");
        Assert.Equal(405, Answers.Value["get"].Status);
    }

    private static IEnumerable<string> Messages(string server, string endpoints = """
        endpoints Api {
            /// One.
            get One "/one" () => 1;
            /// Two.
            get "/two" () => 2;
            /// A page.
            get Page "/page" () => <p>hello</p>;
            get Undescribed "/undescribed" () => 3;
        }
        endpoints Other {
            /// One.
            get One "/other" () => 1;
        }
        """) =>
        Compile($$"""
            {{endpoints}}
            server App { endpoints Api; {{server}} }
            fn Main() {}
            """).FormattedDiagnostics;

    [Theory]
    [InlineData("mcp \"/mcp\" { tools Other; }", "App doesn't map Other, so it can't serve its endpoints as tools: add 'endpoints Other;'.")]
    [InlineData("mcp \"/mcp\" { tools Api { Nope }; }", "Api has no endpoint named Nope; it has One, Page, Undescribed.")]
    [InlineData("mcp \"/mcp\" { tools Api; }", "get \"/page\" answers with a page, so it can't be a tool: name those that can, tools Api { … };")]
    [InlineData("mcp \"/mcp\" { tools Api; }", "App serves this endpoint to agents as a tool, which needs a name: get Name \"/two\".")]
    [InlineData("mcp \"/mcp\" { tools Api { Page }; }", "get \"/page\" answers with a page, so it can't be a tool: leave it out.")]
    [InlineData("mcp \"/mcp\" { tools Api { Undescribed }; }", "The tool Undescribed has no description, which an agent chooses it by: say what it does in a /// comment above it.")]
    [InlineData("endpoints Other; mcp \"/mcp\" { tools Api { One }; tools Other; }", "Two tools would be named One, Api's and Other's: give one another name, or leave it out.")]
    [InlineData("mcp \"/mcp\" { }", "This mcp serves nothing: add 'tools Api;', naming an 'endpoints' block.")]
    [InlineData("mcp \"/mcp\" { tools Api { One }; tools Api { Page }; }", "The tools of Api are already given; put them together.")]
    [InlineData("mcp \"/mcp\" { tools Api { }; }", "Expected the endpoints to serve, by name; for all of them, tools Api;")]
    [InlineData("mcp \"/mcp\" cors \"x\" { tools Api { One }; }", "'cors' isn't for an mcp's address")]
    [InlineData("mcp { tools Api; }", "Expected the address agents' clients use")]
    [InlineData("mcp \"/{x}\" { tools Api { One }; }", "An mcp's address has no route values")]
    [InlineData("mcp \"/a\" { tools Api { One }; } mcp \"/a\" { tools Api { One }; }", "App already has an mcp at \"/a\".")]
    [InlineData("mcp \"/mcp\" authorize { tools Api { One }; }", "'authorize' needs the app to register and use its middleware")]
    public void Mistakes_are_found_as_it_builds(string server, string message) =>
        Assert.Contains(Messages(server), d => d.Contains(message));

    [Fact]
    public void What_isnt_served_neednt_be_named_or_described() =>
        Assert.Empty(Messages("mcp \"/mcp\" { tools Api { One }; }"));

    [Fact]
    public void A_policy_only_an_mcp_uses_is_used()
    {
        var messages = Messages("policies Limits; mcp \"/mcp\" ratelimit \"slow\" { tools Api { One }; }", """
            policies Limits { ratelimit "slow" fixed 5 per minute; }
            endpoints Api {
                /// One.
                get One "/one" () => 1;
            }
            """);
        Assert.Empty(messages);
    }

    [Fact]
    public void Signing_in_needs_a_scheme_and_forms_arent_tools()
    {
        var messages = Messages("policies Users; mcp \"/mcp\" authorize { tools Api; }", """
            using Piper.Web;
            record Bid(amount: int);
            policies Users { }
            endpoints Api {
                /// Bids.
                post Bid "/bid" (form: Form<Bid>) => "ok";
            }
            """);
        Assert.Contains(messages, m => m.Contains("This mcp needs a signed-in user ('authorize'), but App adds no authentication scheme"));
        Assert.Contains(messages, m => m.Contains("post \"/bid\" takes a form, so it can't be a tool"));
    }
}
