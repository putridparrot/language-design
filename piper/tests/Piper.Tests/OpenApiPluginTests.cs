using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Piper.Plugins;
using Piper.Text;

namespace Piper.Tests;

/// <summary>
/// The openapi plugin (plugins/Piper.Plugins.OpenApi): an OpenAPI document whose schemas describe Piper's types as Piper
/// writes them in JSON. Microsoft.AspNetCore.OpenApi is restored as a program's package would be (from the NuGet cache
/// when it's there).
/// </summary>
public class OpenApiPluginTests
{
    private static readonly Lazy<(ImmutableArray<IPiperPlugin> Plugins, ProgramReferences References)> Plugins = new(() =>
    {
        var (plugins, errors) = PluginLoader.Load(PluginsDirectory(),
            ["Piper.Plugins.Web/bin/plugin/Piper.Plugins.Web.dll", "Piper.Plugins.OpenApi/bin/plugin/Piper.Plugins.OpenApi.dll"]);
        Assert.Empty(errors);
        var packages = plugins.SelectMany(p => p.Packages).ToDictionary(p => p.Key, p => p.Value);
        var (references, referenceErrors) = ProgramReferences.Resolve(
            Path.Combine(Path.GetTempPath(), "piper-openapi-tests"), packages,
            [.. plugins.SelectMany(p => p.Frameworks).Distinct()], [.. plugins.SelectMany(PluginLoader.References)]);
        Assert.Empty(referenceErrors);
        return (plugins, references);
    });

    private static string PluginsDirectory([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "plugins"));

    private const string Program = """"
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Net.Http;
        using Microsoft.AspNetCore.Builder;
        using Microsoft.AspNetCore.Hosting;
        using Microsoft.Extensions.DependencyInjection;
        using Microsoft.Extensions.Logging;
        using Piper.Web;
        using Piper.Web.OpenApi;

        newtype BookId = int;

        record Book(id: BookId, title: string, subtitle: string?, pages: int?);

        record Loan(book: BookId, days: int) requires days > 0;

        [Status(409)]
        enum LoanError {
            [Status(404)] UnknownBook(id: BookId),
            OutOnLoan(until: string),
            Closed,
        }

        enum Shelf { Fiction, Science }
        newtype Seats = int requires value > 0 && value <= 20;
        newtype Email = string requires value.Contains("@") else "That isn't an email address.";
        enum Pay { Cash, Card(number: string) requires number.Length == 16 }
        record Booking(code: string, seats: Seats, spare: Seats?, email: Email, price: decimal, names: List<string>, note: string?, shelf: Shelf, low: int, high: int, pay: Pay, plain: int)
            requires code.Length >= 2 && code.Length <= 10 && code.All(c => char.IsAsciiLetterUpper(c))
            requires price > 0m && price < 1000.5m
            requires names.Count > 0 && names.Count <= 3
            requires shelf != Shelf.Science else "Science is closed."
            requires seats.value != 13 else "Thirteen is unlucky."
            requires low <= high;

        record Placement(book: BookId, shelf: Shelf);

        record Note(text: string, tag: string?? = None, [System.Text.Json.Serialization.JsonIgnore] seen: int? = None, count: int = 3);
        record struct Spot(x: int, label: string? = None);
        record Retry(url: string, after: int = 2, times: int? = 5, wait: decimal? = 1.5m, last: int = 9);
        record Limits(url: string, after: int = 2, times: int? = 5) requires after > 0;
        enum Step { Stop, Wait(why: string, hours: int = 3, days: int? = 7, note: string? = null) }

        fn Find(id: BookId) => Book? = None;
        fn Lend(loan: Loan) => Result<Loan, LoanError> = Err(LoanError.Closed);
        fn Place(id: BookId) => Placement = Placement(id, Shelf.Fiction);
        fn LastError() => LoanError = LoanError.Closed;
        // Error sets: only UnknownBook (404), and Closed (409) or a string (400).
        fn Check(id: BookId) => Result<Book, _> = if id == BookId(0) { Err(LoanError.UnknownBook(id)) } else { Ok(Book(id, "t", None, None)) };
        fn Either(id: BookId) => Result<Book, _> = if id == BookId(0) { Err(LoanError.Closed) } else { Err("no such shelf") };

        endpoints Library "/api" {
            get "/books/{id:int}" (id: BookId) => Find(id);
            post "/loans" (loan: Loan) => Lend(loan);
            get "/placements/{id:int}" (id: BookId) => Place(id);
            get "/errors/last" () => LastError();
            get "/checks/{id:int}" (id: BookId) => Check(id);
            get "/either/{id:int}" (id: BookId) => Either(id);
            get "/books" (page: int?, shelf: Shelf?, after: BookId, by: string?) => Place(after);
            patch "/books/{id:int}" (id: BookId, changes: Patch<Book>) => Find(id);
            post "/notes" (note: Note) => note;
            post "/spots" (spot: Spot) => spot;
            post "/retries" (retry: Retry) => retry;
            post "/limits" (limits: Limits) => limits;
            post "/bookings" (booking: Booking, seats: Seats, spare: Seats?, email: Email, plain: int) => booking;
            get "/seats/{seats:int}" (seats: Seats) => seats;
            post "/steps" (step: Step) => step;
        }

        async fn Main() {
            let builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.Services.AddPiperOpenApi();
            let urls: string[] = ["http://127.0.0.1:0"];
            builder.WebHost.UseUrls(urls);
            let app = builder.Build();
            app.MapOpenApi();
            Library(app);
            await app.StartAsync();
            using let client = HttpClient();
            client.BaseAddress = Uri(app.Urls.First());
            PrintLine(await client.GetStringAsync("/openapi/v1.json"));
            await app.StopAsync();
        }
        """";

    private static JsonElement Document()
    {
        var result = Compilation.Compile([new SourceText(Program, "main.piper")],
            new CompilationOptions { Plugins = Plugins.Value.Plugins, References = Plugins.Value.References });
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files, references: result.References);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        return JsonDocument.Parse(run.Output).RootElement;
    }

    private static readonly Lazy<JsonElement> Generated = new(Document);

    private static JsonElement Schema(string name) => Generated.Value.GetProperty("components").GetProperty("schemas").GetProperty(name);

    /// <summary>
    /// A schema's types, sorted, following a $ref. ASP.NET Core's "string" beside "integer" is left out: web JSON reads a
    /// number from a string too, which isn't Piper's doing.
    /// </summary>
    private static string Types(JsonElement schema)
    {
        if (schema.TryGetProperty("$ref", out var reference))
            return Types(Schema(reference.GetString()!.Split('/')[^1]));
        var types = schema.GetProperty("type") is { ValueKind: JsonValueKind.Array } many
            ? many.EnumerateArray().Select(t => t.GetString()!).ToList()
            : [schema.GetProperty("type").GetString()!];
        if (types.Contains("integer") || types.Contains("number"))
            types.Remove("string");
        return string.Join(",", types.Order());
    }

    [Fact]
    public void An_optional_field_is_its_value_or_null_and_isnt_required()
    {
        var book = Schema("Book");
        var properties = book.GetProperty("properties");
        Assert.Equal("null,string", Types(properties.GetProperty("subtitle")));
        Assert.Equal("integer,null", Types(properties.GetProperty("pages")));
        var required = book.GetProperty("required").EnumerateArray().Select(r => r.GetString()).ToHashSet();
        Assert.Contains("title", required);
        Assert.DoesNotContain("subtitle", required);
    }

    [Fact]
    public void A_patch_requires_no_field_and_takes_null_where_the_record_does()
    {
        var body = Generated.Value.GetProperty("paths").GetProperty("/api/books/{id}").GetProperty("patch")
            .GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema");
        Assert.EndsWith("/BookPatch", body.GetProperty("$ref").GetString());
        var patch = Schema("BookPatch");
        Assert.False(patch.TryGetProperty("required", out var required) && required.GetArrayLength() > 0);
        var properties = patch.GetProperty("properties");
        Assert.Equal("null,string", Types(properties.GetProperty("title")));
        Assert.Equal("null,string", Types(properties.GetProperty("subtitle")));
        Assert.Equal("integer,null", Types(properties.GetProperty("id")));
    }

    [Fact]
    public void A_field_None_unless_given_keeps_the_others_required_and_defaulted()
    {
        var note = Schema("Note");
        Assert.Equal(["text"], note.GetProperty("required").EnumerateArray().Select(r => r.GetString()!));
        var properties = note.GetProperty("properties");
        Assert.Equal("null,string", Types(properties.GetProperty("tag")));
        Assert.Equal(3, properties.GetProperty("count").GetProperty("default").GetInt32());
        Assert.False(properties.TryGetProperty("seen", out _));
        var spot = Schema("Spot");
        Assert.Equal(["x"], spot.GetProperty("required").EnumerateArray().Select(r => r.GetString()!));
        Assert.Equal("null,string", Types(spot.GetProperty("properties").GetProperty("label")));
    }

    /// <summary>.NET can't keep an optional's default that isn't null, nor so one before it.</summary>
    [Fact]
    public void An_optional_fields_default_is_described()
    {
        var retry = Schema("Retry");
        Assert.Equal(["url"], retry.GetProperty("required").EnumerateArray().Select(r => r.GetString()!));
        decimal Default(string field) => retry.GetProperty("properties").GetProperty(field).GetProperty("default").GetDecimal();
        Assert.Equal([2, 5, 1.5m, 9], [Default("after"), Default("times"), Default("wait"), Default("last")]);
    }

    /// <summary>So are those of a record with invariants, and of an enum's variant, which JSON makes in ways of their own.</summary>
    [Fact]
    public void Defaults_beside_invariants_and_in_variants_are_described()
    {
        static void Has(System.Text.Json.JsonElement schema, string[] required, params (string Field, int Default)[] defaults)
        {
            Assert.Equal(required, schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()!));
            Assert.Equal(defaults, schema.GetProperty("properties").EnumerateObject().Where(p => p.Value.TryGetProperty("default", out _)).Select(p => (p.Name, p.Value.GetProperty("default").GetInt32())));
        }
        Has(Schema("Limits"), ["url"], ("after", 2), ("times", 5));
        Has(Schema("Step").GetProperty("oneOf")[1], ["kind", "why"], ("hours", 3), ("days", 7));
    }

    [Fact]
    public void A_newtype_is_its_value()
    {
        Assert.Equal("integer", Types(Schema("Book").GetProperty("properties").GetProperty("id")));
    }

    [Fact]
    public void A_record_with_invariants_is_an_object_of_its_fields()
    {
        var loan = Schema("Loan");
        Assert.Equal("object", Types(loan));
        Assert.Equal("integer", Types(loan.GetProperty("properties").GetProperty("days")));
        Assert.Equal(["book", "days"], loan.GetProperty("required").EnumerateArray().Select(r => r.GetString()!).Order());
    }

    /// <summary>What a schema limits, but for the pattern .NET gives a number it also reads from a string.</summary>
    private static string Limits(JsonElement schema) =>
        string.Join(" ", schema.EnumerateObject().Where(p => p.Name is not ("type" or "format" or "items" or "$ref") && !p.Value.ToString().StartsWith("^-?")).Select(p => $"{p.Name}={p.Value}"));

    [Fact]
    public void What_requires_says_is_limits_or_else_words()
    {
        var booking = Schema("Booking");
        Assert.Equal("Requires: low <= high\nThirteen is unlucky.\nScience is closed.", booking.GetProperty("description").GetString());
        var fields = booking.GetProperty("properties");
        var code = fields.GetProperty("code");
        Assert.Equal((2, 10), (code.GetProperty("minLength").GetInt32(), code.GetProperty("maxLength").GetInt32()));
        Assert.Equal("Requires: code.Length >= 2 && code.Length <= 10 && code.All(c => char.IsAsciiLetterUpper(c))", code.GetProperty("description").GetString());
        Assert.Equal("maximum=20 minimum=1", Sorted(Schema("Seats")));
        Assert.Equal("maximum=20 minimum=1", Sorted(fields.GetProperty("spare")));
        Assert.Equal("integer,null", Types(fields.GetProperty("spare")));
        Assert.Equal("pattern=@", Sorted(Schema("Email")));
        Assert.Equal("exclusiveMaximum=1000.5 exclusiveMinimum=0", Sorted(fields.GetProperty("price")));
        Assert.Equal("maxItems=3 minItems=1", Sorted(fields.GetProperty("names")));
        Assert.Equal("", Sorted(fields.GetProperty("note")));
        // One type's limits don't reach another of the same .NET type, nor a field's the schema its type's uses share.
        Assert.Equal("", Sorted(fields.GetProperty("plain")));
        Assert.False(Schema("Shelf").TryGetProperty("description", out _));
        Assert.Equal(["high", "low", "seats", "shelf"], fields.EnumerateObject().Where(f => f.Name is "high" or "low" or "seats" or "shelf" && !f.Value.TryGetProperty("description", out _)).Select(f => f.Name).Order());
        var card = Schema("Pay").GetProperty("oneOf")[1].GetProperty("properties").GetProperty("number");
        Assert.Equal("maxLength=16 minLength=16", Sorted(card));

        static string Sorted(JsonElement schema) => string.Join(" ", Limits(schema).Split(' ').Order());
    }

    [Fact]
    public void A_newtypes_requires_limit_a_parameter()
    {
        var parameters = Generated.Value.GetProperty("paths").GetProperty("/api/bookings").GetProperty("post").GetProperty("parameters")
            .EnumerateArray().ToDictionary(p => p.GetProperty("name").GetString()!, p => p.GetProperty("schema"));
        foreach (var name in new[] { "seats", "spare" })
            Assert.Equal((1, 20), (parameters[name].GetProperty("minimum").GetInt32(), parameters[name].GetProperty("maximum").GetInt32()));
        Assert.Equal("@", parameters["email"].GetProperty("pattern").GetString());
        Assert.False(parameters["plain"].TryGetProperty("minimum", out _));
        var route = Generated.Value.GetProperty("paths").GetProperty("/api/seats/{seats}").GetProperty("get").GetProperty("parameters")[0].GetProperty("schema");
        Assert.Equal((1, 20), (route.GetProperty("minimum").GetInt32(), route.GetProperty("maximum").GetInt32()));
    }

    [Fact]
    public void An_enum_is_one_of_its_variants()
    {
        var variants = Schema("LoanError").GetProperty("oneOf").EnumerateArray().ToList();
        Assert.Equal(3, variants.Count);
        var unknown = variants[0];
        Assert.Equal("UnknownBook", unknown.GetProperty("properties").GetProperty("kind").GetProperty("enum")[0].GetString());
        Assert.Equal("integer", Types(unknown.GetProperty("properties").GetProperty("id")));
        Assert.Equal("Closed", variants[2].GetProperty("enum")[0].GetString());

        // An enum of fieldless variants is one of their names.
        var shelf = Schema("Shelf");
        Assert.Equal("string", Types(shelf));
        Assert.Equal(["Fiction", "Science"], shelf.GetProperty("enum").EnumerateArray().Select(v => v.GetString()!));
    }

    [Fact]
    public void A_query_parameter_is_described_as_the_value_it_takes()
    {
        // Options and newtypes are bound by their TryParse, which ASP.NET Core describes as a string.
        var parameters = Generated.Value.GetProperty("paths").GetProperty("/api/books").GetProperty("get").GetProperty("parameters")
            .EnumerateArray().ToDictionary(p => p.GetProperty("name").GetString()!);
        bool Required(string name) => parameters[name].TryGetProperty("required", out var r) && r.GetBoolean();

        Assert.Equal("integer", Types(parameters["page"].GetProperty("schema")));
        Assert.False(Required("page"));
        Assert.Equal("string", Types(parameters["shelf"].GetProperty("schema")));
        Assert.Equal(["Fiction", "Science"], ResolvedEnum(parameters["shelf"].GetProperty("schema")));
        Assert.False(Required("shelf"));
        Assert.Equal("integer", Types(parameters["after"].GetProperty("schema")));
        Assert.True(Required("after"));
        Assert.Equal("string", Types(parameters["by"].GetProperty("schema")));
        Assert.False(Required("by"));
    }

    private static List<string> ResolvedEnum(JsonElement schema) =>
        (schema.TryGetProperty("$ref", out var reference) ? Schema(reference.GetString()!.Split('/')[^1]) : schema)
            .GetProperty("enum").EnumerateArray().Select(v => v.GetString()!).ToList();

    private static List<string> Statuses(string path, string verb) =>
        [.. Generated.Value.GetProperty("paths").GetProperty(path).GetProperty(verb).GetProperty("responses").EnumerateObject().Select(r => r.Name).Order()];

    [Fact]
    public void A_results_errors_are_the_statuses_its_error_type_gives()
    {
        Assert.Equal(["200", "404", "409"], Statuses("/api/loans", "post"));
    }

    /// <summary>A set's statuses are its own, not its C# type's: the whole enum, or object.</summary>
    [Fact]
    public void An_error_sets_statuses_are_only_its_members()
    {
        Assert.Equal(["200", "404"], Statuses("/api/checks/{id}", "get"));
        Assert.Equal(["200", "400", "409"], Statuses("/api/either/{id}", "get"));
    }

    [Fact]
    public void An_optional_result_is_its_value_and_a_404()
    {
        var get = Generated.Value.GetProperty("paths").GetProperty("/api/books/{id}").GetProperty("get");
        var responses = get.GetProperty("responses");
        Assert.True(responses.TryGetProperty("404", out _));
        var schema = responses.GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema");
        Assert.Equal("#/components/schemas/Book", schema.GetProperty("$ref").GetString());
        Assert.Equal(["Library"], get.GetProperty("tags").EnumerateArray().Select(t => t.GetString()!));
    }
}
