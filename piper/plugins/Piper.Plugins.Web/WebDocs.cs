using System.Text;
using Piper.Binding;
using Piper.Plugins;
using Piper.Plugins.Shared;
using Piper.Syntax;
using static Piper.Plugins.Shared.ServiceChecks;

namespace Piper.Plugins.Web;

/// <summary>
/// <c>piper doc</c>'s endpoints page: each <c>endpoints</c> block's routes, with what a caller sends (route values, query
/// values and the body: the handler's other parameters are the server's own services), what it's answered with (an
/// Option's 404, a Result's error statuses from its <c>[Status]</c>es), and the policies that apply. And its
/// configuration page: what each <c>server</c>'s `bus`, `provider` and `database` clauses read.
/// </summary>
public sealed partial class WebPlugin
{
    public void Document(PluginAnalysis analysis)
    {
        foreach (var expansion in analysis.Expansions.Where(e => e.Data is EndpointsData))
        {
            var data = (EndpointsData)expansion.Data!;
            var services = ServicesOf(analysis, data.Name.Text).Types;
            var bound = FunctionOf(analysis, expansion) is { } map ? MappedHandlers(map.Body, data) : [];
            var text = new StringBuilder();
            if (data.Documentation is { } documentation)
                text.Append(documentation.Trim()).Append("\n\n");
            var facts = new List<string>();
            if (data.Prefix is { Length: > 0 } prefix)
                facts.Add($"Routes under `{prefix}`");
            if (data.Api is { } api)
                facts.Add($"answering the api `{api.Text}`, whose clients call it");
            if (facts.Count > 0)
                text.Append(string.Join(", ", facts)).Append(".\n\n");
            var tools = ToolsOf(analysis, data);
            foreach (var (endpoint, tool) in data.Endpoints.Zip(tools))
                Endpoint(text, endpoint, bound.GetValueOrDefault(endpoint.Handler), services, ServedAsTool(analysis, data.Name.Text, tool.Name));
            analysis.Document(OperatorPage.Endpoints, data.Name.Text, text.ToString());
        }
        foreach (var expansion in analysis.Expansions)
        {
            if (expansion.Data is ServerData server)
                HostDocs.Document(analysis, expansion.File, server.Name, server.Sections);
        }
    }

    /// <summary>
    /// The types registered as services where <paramref name="endpoints"/> are answered: by every server that maps them,
    /// or, mapped by hand (<c>Api(app);</c>), anywhere in the program. ASP.NET Core gives a handler one of these itself,
    /// a record too, rather than reading it from the body. <c>MayBeHidden</c> is whether a registration may be out of sight.
    /// </summary>
    private static (HashSet<TypeSymbol> Types, bool MayBeHidden) ServicesOf(PluginAnalysis analysis, string endpoints)
    {
        var servers = analysis.Expansions
            .Where(e => e.Data is ServerData server && server.Endpoints.Any(name => name.Text == endpoints))
            .Select(e => FunctionOf(analysis, e)).OfType<BoundFunction>().ToList();
        var registered = (servers.Count > 0 ? servers : [.. analysis.Program.Functions])
            .Select(function => RegisteredBy(analysis.Program, function)).ToList();
        // A server that doesn't register it reads it from the body, whatever another does.
        var services = registered.SelectMany(r => r.Services.Keys).Where(s => s.Key is null && (servers.Count == 0 || registered.All(r => r.Services.ContainsKey(s))));
        return ([.. services.Select(s => s.Type)], registered.Any(r => r.MayBeHidden));
    }

    /// <summary>The tool an endpoint is to agents, and the addresses of the servers' <c>mcp</c>s that serve it; null if none does.</summary>
    private static string? ServedAsTool(PluginAnalysis analysis, string group, string? name)
    {
        var paths = McpPolicies(analysis)
            .Where(m => name is not null && m.Mcp.Tools.Any(t => t.Group.Text == group && (t.Names.IsEmpty || t.Names.Any(n => n.Text == name))))
            .Select(m => $"`{m.Mcp.Path}`").Distinct().ToList();
        return paths.Count == 0 ? null : $"`{name}`, at {string.Join(" and ", paths)}";
    }

    private static void Endpoint(StringBuilder text, EndpointDoc endpoint, BoundLambdaExpression? lambda, HashSet<TypeSymbol> services, string? tool)
    {
        text.Append($"### {endpoint.Method} {endpoint.Route}\n\n");
        if (endpoint.Documentation is { } documentation)
            text.Append(documentation.Trim()).Append("\n\n");
        var takes = lambda is null ? [] : Takes(endpoint, lambda, services).ToList();
        text.Append($"- **Takes:** {(takes.Count == 0 ? "nothing" : string.Join("; ", takes))}\n");
        if (lambda is not null)
            text.Append($"- **Answers:** {Answers(Unwrapped(lambda.BodyType))}\n");
        if (!endpoint.Policies.IsEmpty)
            text.Append($"- **Policies:** {string.Join(", ", endpoint.Policies.Select(p => $"`{p}`"))}\n");
        if (tool is not null)
            text.Append($"- **Tool for agents:** {tool}\n");
        text.Append('\n');
    }

    /// <summary>What a caller sends: each route value, query value and body, by name and type, with where it goes.</summary>
    private static IEnumerable<string> Takes(EndpointDoc endpoint, BoundLambdaExpression lambda, HashSet<TypeSymbol> services)
    {
        var routeValues = RouteValues(endpoint.Route);
        foreach (var (parameter, type) in Parameters(endpoint.Handler, lambda))
        {
            var value = $"`{parameter.Name.Text}: {type}`";
            if (routeValues.Contains(parameter.Name.Text))
                yield return $"{value} in the route";
            else if (From(parameter) is { } from)
            {
                // Said by ASP.NET Core's attribute; a service's says it isn't the caller's to send.
                if (from switch { "Query" => "in the query", "Header" => "in a header", "Form" => "in a form", "Body" => "as the JSON body", _ => null } is { } where)
                    yield return $"{value} {where}{(type.IsOption ? ", optional" : "")}";
            }
            else if (type.IsOption || IsQueryValue(parameter.Type!))
                yield return $"{value} in the query{(type.IsOption ? ", optional" : "")}";
            else if (!services.Contains(type) && (type.OriginalDefinition is RecordSymbol || type.OriginalDefinition is EnumSymbol && !type.IsResult))
                yield return $"{value} as the JSON body";
            // Anything else (a service, the user, the request) is the server's own, not the caller's to send.
        }
    }

    private static HashSet<string> RouteValues(string route)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(route, @"\{\*?([A-Za-z_][A-Za-z0-9_]*)"))
            names.Add(match.Groups[1].Value);
        return names;
    }

    /// <summary>How a handler's answer of <paramref name="type"/> is answered, as Piper.Web's PiperResponses answers it.</summary>
    private static string Answers(TypeSymbol type)
    {
        if (type == TypeSymbol.Unit || type is ClrTypeSymbol { Type: var task } && task == typeof(Task))
            return "200, with no body";
        if (type.IsOption && type.TypeArguments is [var some])
            return $"{Value(some)}, or 404 when there's none";
        if (type.IsResult && type.TypeArguments is [var ok, var error])
            return $"{Value(ok)}, or `{error}` as ProblemDetails: {string.Join(", ", Statuses(error))}";
        return Value(type);
    }

    /// <summary>A successful answer: markup is a page, a string text, ASP.NET Core's typed results their statuses, anything else JSON.</summary>
    private static string Value(TypeSymbol type) =>
        type.Name == "Html" ? "a page (200, `text/html`)"
        : type == TypeSymbol.String ? "text (200)"
        : type.IsOption && type.TypeArguments is [var inner] ? $"{Value(inner)}, or 404 when there's none"
        : HttpResult(type) is { } result ? result
        : $"`{type}` (200, JSON)";

    /// <summary>
    /// ASP.NET Core's typed results (<c>TypedResults.Created(…)</c>) by what they answer: <c>Created&lt;Todo&gt;</c> is 201
    /// with a Todo; <c>Results&lt;Ok&lt;Todo&gt;, NotFound&gt;</c> is either. Null for any other type.
    /// </summary>
    private static string? HttpResult(TypeSymbol type)
    {
        if (type is not ClrTypeSymbol { Type: var clr } || clr.Namespace != "Microsoft.AspNetCore.Http.HttpResults")
            return null;
        var name = clr.Name.Split('`')[0];
        if (name == "Results")
            return string.Join("; or ", type.TypeArguments.Select(Value));
        var body = type.TypeArguments is [var value] ? $" with `{value}`" : "";
        return name switch
        {
            "Ok" => $"200{body}",
            "Created" or "CreatedAtRoute" => $"201{body}",
            "Accepted" or "AcceptedAtRoute" => $"202{body}",
            "NoContent" => "204",
            "BadRequest" => $"400{body}",
            "UnauthorizedHttpResult" => "401",
            "ForbidHttpResult" => "403",
            "NotFound" => $"404{body}",
            "Conflict" => $"409{body}",
            "UnprocessableEntity" => $"422{body}",
            "ProblemHttpResult" => "ProblemDetails",
            "ValidationProblem" => "400, with the validation problems",
            _ => $"`{type}`",
        };
    }

    /// <summary>
    /// The statuses an error can be answered with: each variant's <c>[Status]</c>, or the enum's own, or 400, with the
    /// variants that give each.
    /// </summary>
    private static IEnumerable<string> Statuses(TypeSymbol error)
    {
        var definition = error as ErrorSetSymbol is { } set ? set.Enum : error.OriginalDefinition;
        var variants = error is ErrorSetSymbol errors ? errors.Variants : definition is EnumSymbol @enum ? @enum.Variants : [];
        var own = Status(definition) ?? 400;
        if (variants.IsEmpty)
            return [$"{own}"];
        return variants
            .GroupBy(v => Status(v) ?? own)
            .OrderBy(g => g.Key)
            .Select(g => $"{g.Key} ({string.Join(", ", g.Select(v => v.Name))})");
    }

    private static int? Status(Symbol? symbol) =>
        symbol?.Attributes.FirstOrDefault(a => a.Type.Name is "StatusAttribute" or "Status") is { Arguments: [BoundLiteralExpression { Value: int status }, ..] }
            ? status
            : null;
}
