using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Piper.Plugins;
using Piper.Text;

namespace Piper.Tests;

/// <summary>
/// <c>piper doc</c>'s operator pages: what the plugins write for whoever runs the program (<see cref="IPiperPlugin.Document"/>).
/// The config, web and messaging plugins are loaded from their build output, as a program's piper.json would load them.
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
