using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Piper.Web;

/// <summary>Something wrong with a tool's arguments, said so the agent can put it right.</summary>
internal sealed class PiperMcpArgumentException(string message) : Exception(message);

/// <summary>
/// An endpoint as a tool: what an agent is told of it, and the request its arguments make. What it takes is what ASP.NET Core
/// says the endpoint reads from a request (its API explorer, as an OpenAPI document does), so services, the user and
/// cancellation aren't among it.
/// </summary>
internal sealed class PiperMcpTool
{
    /// <summary>The argument an <c>idempotent</c> endpoint's tool takes as well, unless the handler has one of the name.</summary>
    private const string KeyArgument = "idempotencyKey";

    /// <summary>JSON as it's shown to an agent: letters of any language as themselves.</summary>
    public static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private sealed record Argument(string Name, BindingSource Source, string SentAs, bool Required);

    private readonly PiperEndpointSource _source;
    private readonly RoutePattern _route;
    private readonly string _method;
    private readonly List<Argument> _arguments = [];
    private readonly JsonObject _described;

    // Whether its answer is put in an object, `{ "result": … }`; null when what it answers isn't known.
    private readonly bool? _wrapped;

    public string Name { get; }

    public PiperMcpTool(PiperEndpointSource source, string name, string? description, ApiDescription endpoint, RouteEndpoint mapped, JsonSerializerOptions options)
    {
        _source = source;
        _route = mapped.RoutePattern;
        _method = endpoint.HttpMethod ?? "GET";
        Name = name;

        var schemas = new PiperMcpSchemas(options, reading: true);
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var parameter in endpoint.ParameterDescriptions)
        {
            var from = parameter.Source;
            if (from != BindingSource.Path && from != BindingSource.Query && from != BindingSource.Header && from != BindingSource.Body)
                continue;
            // What a proxy or the client's own connection says (X-Forwarded-For) isn't an agent's to make up.
            if (from == BindingSource.Header && !PiperMcpRequests.IsPassedOn(parameter.Name) && !parameter.Name.Equals(PiperIdempotency.Header, StringComparison.OrdinalIgnoreCase))
                continue;
            var declared = (parameter.ParameterDescriptor as IParameterInfoParameterDescriptor)?.ParameterInfo;
            var type = declared?.ParameterType ?? parameter.Type ?? typeof(string);
            var schema = schemas.Of(type);
            // What's read by the type's own TryParse, which could be from anything.
            if (from != BindingSource.Body && schema.Count == 0)
                schema["type"] = "string";
            var optional = PiperMcpSchemas.MayBeLeftOut(type) || declared is { HasDefaultValue: true } ||
                           from == BindingSource.Path && _route.GetParameter(parameter.Name) is { } value && (value.IsOptional || value.Default is not null);
            var argument = new Argument(parameter.ParameterDescriptor?.Name ?? parameter.Name, from, parameter.Name, !optional);
            _arguments.Add(argument);
            properties[argument.Name] = schema;
            if (argument.Required)
                required.Add(argument.Name);
        }
        if (mapped.Metadata.GetMetadata<IdempotentEndpoint>() is not null && !HttpMethods.IsGet(_method) && _arguments.All(a => a.Name != KeyArgument))
        {
            _arguments.Add(new Argument(KeyArgument, BindingSource.Header, PiperIdempotency.Header, false));
            properties[KeyArgument] = new JsonObject
            {
                ["type"] = "string",
                ["maxLength"] = PiperIdempotency.LongestKey,
                ["description"] = "A new unique value for each new request. Give the same one again to retry a call that may not have been answered, so it isn't done twice.",
            };
        }
        var input = new JsonObject { ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false };
        if (required.Count > 0)
            input["required"] = required;
        schemas.AddDefinitions(input);

        _described = new JsonObject
        {
            ["name"] = name,
            ["description"] = description ?? $"{_method} /{endpoint.RelativePath}",
            ["inputSchema"] = input,
        };
        if (Output(mapped, options) is var (output, wrapped))
        {
            _described["outputSchema"] = output;
            _wrapped = wrapped;
        }
        // Hints: whether it only reads; whether it destroys something, which a client otherwise supposes of what doesn't
        // only read; and whether doing it again changes nothing more.
        var hints = new JsonObject { ["readOnlyHint"] = _method == "GET" };
        if (_method == "DELETE")
            hints["destructiveHint"] = true;
        if (_method is "PUT" or "DELETE")
            hints["idempotentHint"] = true;
        _described["annotations"] = hints;
    }

    public JsonObject Describe() => (JsonObject)_described.DeepClone();

    /// <summary>
    /// The schema of its successful answer, and whether that's put in an object, as clients of earlier versions take only
    /// objects; null when it answers nothing, or in more ways than one.
    /// </summary>
    private static (JsonObject Schema, bool Wrapped)? Output(RouteEndpoint endpoint, JsonSerializerOptions options)
    {
        var answers = endpoint.Metadata.OfType<IProducesResponseTypeMetadata>().Where(m => m.StatusCode is >= 200 and < 300).ToList();
        if (answers.Count != 1 || answers[0].Type is not { } type || type == typeof(void))
            return null;
        var schemas = new PiperMcpSchemas(options, reading: false);
        var schema = schemas.Of(type);
        var wrapped = !schemas.IsObject(schema);
        if (wrapped)
            schema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["result"] = schema }, ["required"] = new JsonArray("result") };
        else
            schema["type"] = "object";   // beside a reference, for a type that contains itself
        schemas.AddDefinitions(schema);
        return (schema, wrapped);
    }

    public async Task<JsonObject> CallAsync(HttpContext http, PiperMcpRequests requests, JsonObject arguments)
    {
        PiperMcpAnswer answer;
        try
        {
            var (path, query, headers, body) = Request(http, arguments);
            answer = await requests.SendAsync(http, _source, _method, path, query, headers, body);
        }
        catch (PiperMcpArgumentException problem)
        {
            return Failed(problem.Message);
        }
        catch (Exception e) when (e is not OperationCanceledException || !http.RequestAborted.IsCancellationRequested)
        {
            // As a server without `problems` answers it: what went wrong is for the log, not the caller.
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Piper.Web.PiperMcp").LogError(e, "The MCP tool {Tool} failed.", Name);
            return Failed("""{"title":"Internal Server Error","status":500}""");
        }
        return Result(answer);
    }

    /// <summary>The request the arguments make: the route filled in, the query, headers and the body.</summary>
    private (string Path, QueryString Query, List<(string, string)> Headers, string? Body) Request(HttpContext http, JsonObject arguments)
    {
        foreach (var (name, _) in arguments)
        {
            if (_arguments.All(a => a.Name != name))
            {
                throw new PiperMcpArgumentException(_arguments.Count == 0
                    ? $"{Name} takes no arguments."
                    : $"{Name} has no argument '{name}'; it takes {string.Join(", ", _arguments.Select(a => $"'{a.Name}'"))}.");
            }
        }

        var route = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var query = new List<KeyValuePair<string, string?>>();
        var headers = new List<(string, string)>();
        string? body = null;
        foreach (var argument in _arguments)
        {
            if (arguments[argument.Name] is not { } given)
            {
                if (argument.Required)
                    throw new PiperMcpArgumentException($"{Name} needs '{argument.Name}'.");
                continue;
            }
            if (argument.Source == BindingSource.Body)
                body = given.ToJsonString();
            else if (argument.Source == BindingSource.Path)
                route[argument.SentAs] = Text(argument, given);
            else if (argument.Source == BindingSource.Query)
            {
                // A list is the name given once for each: `?tag=a&tag=b`.
                foreach (var one in given is JsonArray many ? many.Select(v => v ?? throw Wrong(argument)) : [given])
                    query.Add(new(argument.SentAs, Text(argument, one)));
            }
            else
            {
                var text = Text(argument, given);
                if (text.Any(char.IsControl))
                    throw new PiperMcpArgumentException($"'{argument.Name}' is sent as a header, so it can't have line breaks or other control characters.");
                // What the person set in the client (who they are, say) isn't for an agent to change.
                if (PiperMcpRequests.IsPassedOn(argument.SentAs) && http.Request.Headers.ContainsKey(argument.SentAs))
                    throw new PiperMcpArgumentException($"'{argument.Name}' is already given by the client, as its {argument.SentAs} header: leave it out.");
                headers.Add((argument.SentAs, text));
            }
        }
        return (Path(route), QueryString.Create(query), headers, body);
    }

    private static PiperMcpArgumentException Wrong(Argument argument) => new($"'{argument.Name}' should be a string, a number, or true or false.");

    /// <summary>A value as a route or a query has it: a string as it is, and anything else as JSON writes it.</summary>
    private static string Text(Argument argument, JsonNode value) => value.GetValueKind() switch
    {
        JsonValueKind.String => value.GetValue<string>(),
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.ToJsonString(),
        _ => throw Wrong(argument),
    };

    /// <summary>
    /// The route with its values in it, as a server gives a request's path: decoded, but for a '/' in a value, which stays
    /// <c>%2F</c>, so a value is never read as more of the route.
    /// </summary>
    private string Path(Dictionary<string, string> values)
    {
        var path = new StringBuilder();
        foreach (var segment in _route.PathSegments)
        {
            var text = new StringBuilder();
            var left = false;
            foreach (var part in segment.Parts)
            {
                switch (part)
                {
                    case RoutePatternLiteralPart literal:
                        text.Append(literal.Content);
                        break;
                    case RoutePatternSeparatorPart separator:
                        text.Append(separator.Content);
                        break;
                    case RoutePatternParameterPart parameter when values.TryGetValue(parameter.Name, out var value):
                        if (value.Length == 0)
                            throw new PiperMcpArgumentException($"'{parameter.Name}' can't be empty.");
                        text.Append(parameter.IsCatchAll ? value.TrimStart('/') : value.Replace("/", "%2F"));
                        break;
                    case RoutePatternParameterPart:
                        left = true;
                        break;
                }
            }
            // An optional value left out: what follows it can only be more of the same.
            if (left && text.Length == 0)
                break;
            path.Append('/').Append(text);
        }
        return path.Length == 0 ? "/" : path.ToString();
    }

    private JsonObject Result(PiperMcpAnswer answer)
    {
        var type = answer.Headers.ContentType.ToString().Split(';')[0].Trim();
        var isJson = type.Equals("application/json", StringComparison.OrdinalIgnoreCase) || type.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
        var isText = isJson || type.Length == 0 || type.StartsWith("text/", StringComparison.OrdinalIgnoreCase);

        if (answer.Status is < 200 or >= 300)
        {
            var problem = isText ? Encoding.UTF8.GetString(answer.Body) : "";
            // Without `problems`, a refusal has no body: its status says what it is.
            if (problem.Length == 0)
            {
                var status = new JsonObject { ["title"] = ReasonPhrases.GetReasonPhrase(answer.Status), ["status"] = answer.Status };
                if (answer.Headers.Location.ToString() is { Length: > 0 } location)
                    status["location"] = location;
                problem = status.ToJsonString(Json);
            }
            if (answer.Headers.RetryAfter.ToString() is { Length: > 0 } wait)
                problem += $"\nTry again after: {wait}{(int.TryParse(wait, CultureInfo.InvariantCulture, out _) ? " seconds" : "")}.";
            return Failed(problem);
        }
        if (!isText)
            return Failed($"{Name} was answered with {type}, which a tool can't give.");
        if (answer.Body.Length == 0)
            return Content("Done.");

        var text = Encoding.UTF8.GetString(answer.Body);
        var value = isJson ? JsonNode.Parse(text) : JsonValue.Create(text);
        var structured = _wrapped ?? value is not JsonObject ? new JsonObject { ["result"] = value } : value as JsonObject;
        var result = Content(isJson ? structured!.ToJsonString(Json) : text);
        result["structuredContent"] = structured;
        return result;
    }

    private static JsonObject Content(string text) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = false,
    };

    /// <summary>What went wrong is the tool's result, marked as an error, so the agent sees it and can put it right.</summary>
    private static JsonObject Failed(string problem)
    {
        var result = Content(problem);
        result["isError"] = true;
        return result;
    }

    /// <summary>
    /// The tools <paramref name="wanted"/> names, by name: each group's endpoints, or those named of it. Named in the same
    /// order whatever they were written in, so a client that keeps the list sees the same one.
    /// </summary>
    public static IReadOnlyDictionary<string, PiperMcpTool> All(IServiceProvider services, IReadOnlyList<(string Group, string[] Names)> wanted)
    {
        var options = services.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
        var mapped = services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<PiperEndpointSource>() is not null)
            .GroupBy(e => e.Metadata.GetMetadata<PiperEndpointSource>()!).ToDictionary(g => g.Key, g => g.First());
        var tools = new SortedDictionary<string, PiperMcpTool>(StringComparer.Ordinal);
        foreach (var endpoint in services.GetRequiredService<IApiDescriptionGroupCollectionProvider>().ApiDescriptionGroups.Items.SelectMany(g => g.Items))
        {
            if (endpoint.ActionDescriptor.EndpointMetadata.OfType<PiperEndpointSource>().FirstOrDefault() is not { } source || !mapped.TryGetValue(source, out var route))
                continue;
            var asked = wanted.Where(w => w.Group == source.Group).ToList();
            if (asked.Count == 0)
                continue;
            var (name, description) = source.Described(endpoint.HttpMethod ?? "GET", route.RoutePattern.RawText ?? "");
            // The compiler has refused an endpoint without a name, and two with the same one.
            if (name is not null && asked.Any(w => w.Names.Length == 0 || w.Names.Contains(name)))
                tools.TryAdd(name, new PiperMcpTool(source, name, description, endpoint, route, options));
        }
        return tools;
    }
}
