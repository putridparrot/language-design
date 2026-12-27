using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Piper.Plugins;
using Piper.Text;

namespace Piper.Tests;

/// <summary>
/// <c>piper doc</c>'s operator pages: what the plugins write for whoever runs the program (<see cref="IPiperPlugin.Document"/>).
/// The plugins that write them are loaded from their build output, as a program's piper.json would load them.
/// </summary>
public class OperatorDocTests
{
    private static readonly Lazy<(ImmutableArray<IPiperPlugin> Plugins, ProgramReferences References)> Plugins = new(() =>
    {
        var (plugins, errors) = PluginLoader.Load(PluginsDirectory(),
        [
            "Piper.Plugins.Config/bin/plugin/Piper.Plugins.Config.dll",
            "Piper.Plugins.Services/bin/plugin/Piper.Plugins.Services.dll",
            "Piper.Plugins.Web/bin/plugin/Piper.Plugins.Web.dll",
            "Piper.Plugins.Messaging/bin/plugin/Piper.Plugins.Messaging.dll",
            "Piper.Plugins.Hosting/bin/plugin/Piper.Plugins.Hosting.dll",
        ]);
        Assert.Empty(errors);
        var (references, referenceErrors) = ProgramReferences.Resolve(
            Path.GetTempPath(), ImmutableDictionary<string, string>.Empty, [.. plugins.SelectMany(p => p.Frameworks)], [.. plugins.SelectMany(PluginLoader.References)]);
        Assert.Empty(referenceErrors);
        return (plugins, references);
    });

    private static string PluginsDirectory([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "plugins"));

    private const string Program = """
        using System.Collections.Generic;
        using Piper.Messaging;
        using Piper.Web;

        /// Where mail is sent from.
        config Smtp from "Mail" {
            /// The mail server's name.
            host: string;
            port: int = 587 requires port > 0;
            secret password: string;
            recipients: List<string>;
            replyTo: string?;
        }

        record Book(code: string, title: string);
        record NewBook(code: string, title: string);
        enum BookError {
            [Status(404)] UnknownBook(code: string),
            [Status(409)] AlreadyShelved(code: string),
            Invalid,
        }

        /// The library's books.
        endpoints Library "/api" {
            /// Finds a book by its code.
            get "/books/{code}" (code: string) => Find(code);
            post "/books" authorize "librarian" (book: NewBook) => Shelve(book);
            get "/search" (q: string?, page: int?) => [Book("a", "b")];
        }

        fn Find(code: string) => Book? = None;
        fn Shelve(book: NewBook) => Result<Book, BookError> = Err(BookError.Invalid);

        /// What happens to orders.
        messages Orders {
            /// Asks for an order to be placed.
            command PlaceOrder(id: int, quantity: int) queue "orders";
            event OrderPlaced(id: int, total: decimal) topic "order-events" key id;
        }

        /// Bills placed orders.
        consumer Billing {
            on OrderPlaced(e) { Handled.Done }
        }

        fn Main() { }
        """;

    private static ApiDocs.Result Document(string text, bool api = true)
    {
        var analysis = Compilation.Analyze([new SourceText(text, "main.piper")], Plugins.Value.Plugins, Plugins.Value.References, document: true);
        Assert.DoesNotContain(analysis.Diagnostics, d => d.Severity == Diagnostics.DiagnosticSeverity.Error);
        return ApiDocs.Write(analysis.Program, new ApiDocs.Options("shop API") { Api = api, Operators = analysis.OperatorSections });
    }

    [Fact]
    public void The_index_links_the_operator_pages()
    {
        var pages = Document(Program).Pages;

        Assert.Equal(["configuration.md", "endpoints.md", "index.md", "messages.md"], pages.Keys);
        Assert.Contains("## Running it\n\n- [Configuration](configuration.md): The settings the program reads", pages["index.md"]);
        Assert.Contains("- [Endpoints](endpoints.md): What the program answers over HTTP.", pages["index.md"]);
        Assert.StartsWith("# Endpoints\n\n[shop API](index.md) › Endpoints\n", pages["endpoints.md"]);
    }

    [Fact]
    public void Ops_writes_only_the_operator_pages()
    {
        var pages = Document(Program, api: false).Pages;

        Assert.Equal(["configuration.md", "endpoints.md", "messages.md"], pages.Keys);
        Assert.StartsWith("# Endpoints\n\nWhat the program answers over HTTP.\n", pages["endpoints.md"]);
    }

    [Fact]
    public void A_config_lists_its_keys_with_their_types_defaults_and_rules()
    {
        var page = Document(Program).Pages["configuration.md"];

        Assert.Contains("## Smtp\n\nWhere mail is sent from.\n\nRead from the `Mail` section; its secrets are best kept out of appsettings.json", page);
        Assert.Contains("- `Mail:host`: `string`, required. The mail server's name.\n", page);
        Assert.Contains("- `Mail:port`: `int`, `587` if it isn't set; it must be `port > 0`\n", page);
        Assert.Contains("- `Mail:password`: `string`, required, **secret** (never logged or shown)\n", page);
        Assert.Contains("- `Mail:recipients`: a list of `string`, as `Mail:recipients:0`, `:1`, …; empty if there are none\n", page);
        Assert.Contains("- `Mail:replyTo`: `string?`, optional\n", page);
    }

    [Fact]
    public void Endpoints_say_what_they_take_and_answer_and_who_may_call_them()
    {
        var page = Document(Program).Pages["endpoints.md"];

        Assert.Contains("## Library\n\nThe library's books.\n\nRoutes under `/api`.\n", page);
        Assert.Contains("### GET /api/books/{code}\n\nFinds a book by its code.\n\n- **Takes:** `code: string` in the route\n- **Answers:** `Book` (200, JSON), or 404 when there's none\n", page);
        Assert.Contains("### POST /api/books\n\n- **Takes:** `book: NewBook` as the JSON body\n" +
                        "- **Answers:** `Book` (200, JSON), or `BookError` as ProblemDetails: 400 (Invalid), 404 (UnknownBook), 409 (AlreadyShelved)\n" +
                        "- **Policies:** `authorize \"librarian\"`\n", page);
        Assert.Contains("- **Takes:** `q: string?` in the query, optional; `page: int?` in the query, optional\n", page);
    }

    [Fact]
    public void An_endpoint_an_mcp_serves_says_so()
    {
        var page = Document("""
            endpoints Shop {
                /// One.
                get One "/one" () => 1;
                /// Two.
                get Two "/two" () => 2;
            }

            server Web { endpoints Shop; mcp "/mcp" { tools Shop { One }; } }

            fn Main() { }
            """).Pages["endpoints.md"];

        Assert.Contains("- **Tool for agents:** `One`, at `/mcp`\n", page);
        Assert.DoesNotContain("`Two`, at", page);
    }

    /// <summary>A record that's registered is given by the server, as a class is, however it's registered; any other is the body.</summary>
    [Theory]
    [InlineData("server Web(settings: Settings) { singleton Settings = settings; endpoints Shop; }")]
    [InlineData("services Shared { singleton Settings = Settings(5); }  server Web { services Shared; endpoints Shop; }")]
    [InlineData("""
        fn Serve() {
            let builder = WebApplication.CreateBuilder();
            builder.Services.AddSingleton<Settings>(_ => Settings(5));
            Shop(builder.Build());
        }
        """)]
    public void A_registered_record_isnt_the_body(string registers)
    {
        var page = Document($$"""
            using Microsoft.AspNetCore.Builder;
            using Microsoft.Extensions.DependencyInjection;

            record Settings(limit: int);
            record Order(sku: string);

            endpoints Shop {
                get "/limit" (settings: Settings) => settings.limit;
                post "/orders/{id}" (id: int, order: Order, settings: Settings) => order;
            }

            {{registers}}

            fn Main() { }
            """).Pages["endpoints.md"];

        Assert.Contains("### GET /limit\n\n- **Takes:** nothing\n", page);
        Assert.Contains("### POST /orders/{id}\n\n- **Takes:** `id: int` in the route; `order: Order` as the JSON body\n", page);
    }

    /// <summary>ASP.NET Core's attribute says where a parameter comes from, whatever its type.</summary>
    [Fact]
    public void An_attribute_says_where_a_parameter_comes_from()
    {
        var page = Document("""
            using Microsoft.AspNetCore.Mvc;
            using Microsoft.Extensions.DependencyInjection;

            record Settings(limit: int);
            endpoints Shop {
                get "/" ([FromKeyedServices("a")] settings: Settings, [FromHeader] page: int, [FromQuery] q: string?) => page;
            }
            server Web { singleton Settings["a"] = Settings(5); endpoints Shop; }
            fn Main() { }
            """).Pages["endpoints.md"];

        Assert.Contains("- **Takes:** `page: int` in a header; `q: string?` in the query, optional\n", page);
    }

    /// <summary>What one server registers doesn't matter to endpoints another answers.</summary>
    [Fact]
    public void A_record_another_server_registers_is_still_the_body()
    {
        var page = Document("""
            record Order(sku: string);
            endpoints Shop { post "/orders" (order: Order) => order; }
            endpoints Admin { get "/order" (order: Order) => order; }
            server Public { endpoints Shop; }
            server Private(order: Order) { singleton Order = order; endpoints Admin; }
            fn Main() { }
            """).Pages["endpoints.md"];

        Assert.Contains("### POST /orders\n\n- **Takes:** `order: Order` as the JSON body\n", page);
        Assert.Contains("### GET /order\n\n- **Takes:** nothing\n", page);
    }

    [Theory]
    [InlineData("server Web { bus from \"Messaging\"; endpoints Shop; }  endpoints Shop { get \"/\" () => \"hello\"; }")]
    [InlineData("host Web { bus from \"Messaging\"; }")]
    public void A_bus_says_what_it_reads(string declares)
    {
        var page = Document($"{declares}  fn Main() {{ }}").Pages["configuration.md"];

        Assert.Contains("## Messaging (Web)\n\nRead from the `Messaging` section as `Web` starts, to choose what its bus sends and receives messages through:\n\n" +
                        "- `Messaging:Provider`: `string`, `memory` if it isn't set; or `rabbitmq` (the rabbitmq plugin)\n" +
                        "- `Messaging:Connection`: `string`, required by `rabbitmq`", page);
        Assert.Contains("- `Messaging:Prefetch`: `int`, `16` if it isn't set, for `rabbitmq`", page);
    }

    /// <summary>Two clauses reading one section are one section of the page, each saying what it chooses.</summary>
    [Fact]
    public void Clauses_reading_the_same_section_are_together()
    {
        var page = Document("""
            using Piper.Runtime;

            host Shop {
                provider store: IEventStore from "Data";
                provider IDistributedLocks from "Data";
                provider IFeatureFlags from "Features";
            }
            fn Main() { }
            """).Pages["configuration.md"];

        Assert.Single(System.Text.RegularExpressions.Regex.Matches(page, "## Data"));
        Assert.Contains("to choose its `IEventStore`:\n\n- `Data:Provider`: `string`, `memory` if it isn't set; or `sqlite`, `sqlserver` or `postgres` (the data plugin", page);
        Assert.Contains("- `Data:Connection`: `string`, required by `sqlite`, `sqlserver` or `postgres`", page);
        Assert.Contains("to choose its `IDistributedLocks`:\n", page);
        Assert.Contains("## Features (Shop)\n", page);
        Assert.Contains("- `Features:Provider`: `string`, `config` if it isn't set; or `openfeature`, or one the program names with `OpenFeatureFlags.Register` (the openfeature plugin), with its own settings\n- `Features:<flag>`: for `config`, one for each flag", page);
    }

    /// <summary>A service of the program's own has providers only it knows, and a section named by code no name to give.</summary>
    [Fact]
    public void A_service_or_section_piper_doesnt_know_is_said_as_far_as_it_can_be()
    {
        var page = Document("""
            trait Mailer { fn Send(to: string); }
            host Shop(section: string) { provider Mailer from section; }
            fn Main() { }
            """).Pages["configuration.md"];

        Assert.Contains("## section (Shop)\n\nRead from the section `section` names as `Shop` starts, to choose its `Mailer`:\n\n" +
                        "- `Provider`: `string`, the name of a registered provider of `Mailer`", page);
    }

    /// <summary>
    /// The page's providers are written beside the clauses, apart from the libraries registering them: each one a
    /// library registers by name must be on the page.
    /// </summary>
    [Fact]
    public void Every_provider_piper_registers_is_on_the_page()
    {
        var root = Path.GetDirectoryName(PluginsDirectory())!;
        var documented = File.ReadAllText(Path.Combine(root, "plugins", "Shared", "HostDocs.cs"));
        var registered = new[] { "plugins", "src" }
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(root, folder), "*.cs", SearchOption.AllDirectories))
            .Where(file => !file.Split(Path.DirectorySeparatorChar).Contains("obj"))
            .SelectMany(file => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(file), @"^\s+(?:PiperProviders\.)?Register<(I\w+)>\((?:""(\w+)"")?", System.Text.RegularExpressions.RegexOptions.Multiline))
            .Select(match => (Service: match.Groups[1].Value, Provider: match.Groups[2].Value)).ToList();

        Assert.True(registered.Count >= 11, $"Found only {registered.Count} registrations.");
        foreach (var (service, provider) in registered)
        {
            var entry = System.Text.RegularExpressions.Regex.Match(documented, $@"\[""{service}""\] = (.*)").Groups[1].Value;
            Assert.True(entry.Length > 0, $"HostDocs has no {service}.");
            // The data plugin registers its databases together, not by a name written there, and the openfeature plugin what a program names.
            Assert.True(provider.Length == 0 ? entry.Contains("{Databases}") || entry.Contains("the program names") : entry.Contains($"\"{provider}\"") || entry.Contains($"`{provider}`"),
                $"HostDocs has no {provider} provider of {service}.");
        }
    }

    [Fact]
    public void Messages_say_where_they_go_and_who_handles_them()
    {
        var page = Document(Program).Pages["messages.md"];

        Assert.Contains("## Orders\n\nWhat happens to orders.\n", page);
        Assert.Contains("### command PlaceOrder\n\nAsks for an order to be placed.\n\n- **Sent to** the queue `orders`, for one receiver\n" +
                        "- **Fields:** `id: int`, `quantity: int`\n- **Handled by:** no consumer in this program\n", page);
        Assert.Contains("### event OrderPlaced\n\n- **Published to** the topic `order-events`, for every subscriber, in order per `id`\n", page);
        Assert.Contains("- **Handled by:** Billing\n", page);
        Assert.Contains("## Billing (consumer)\n\nBills placed orders.\n\nA consumer, handling:\n\n- `OrderPlaced`, from the topic `order-events`\n", page);
    }

    [Fact]
    public void Without_piper_doc_the_plugins_write_nothing()
    {
        var analysis = Compilation.Analyze([new SourceText(Program, "main.piper")], Plugins.Value.Plugins, Plugins.Value.References);

        Assert.Empty(analysis.OperatorSections);
    }
}
