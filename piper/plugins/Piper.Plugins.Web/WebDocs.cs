using System.Text;
using Piper.Binding;
using Piper.Plugins;
using Piper.Syntax;
using static Piper.Plugins.Shared.ServiceChecks;

namespace Piper.Plugins.Web;

/// <summary>
/// <c>piper doc</c>'s endpoints page: each <c>endpoints</c> block's routes, with what a caller sends (route values, query
/// values and the body: the handler's other parameters are the server's own services), what it's answered with (an
/// Option's 404, a Result's error statuses from its <c>[Status]</c>es), and the policies that apply.
/// </summary>
public sealed partial class WebPlugin
{
    public void Document(PluginAnalysis analysis)
    {
        foreach (var expansion in analysis.Expansions.Where(e => e.Data is EndpointsData))
        {
            var data = (EndpointsData)expansion.Data!;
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
            foreach (var endpoint in data.Endpoints)
                Endpoint(text, endpoint, bound.GetValueOrDefault(endpoint.Handler));
            analysis.Document(OperatorPage.Endpoints, data.Name.Text, text.ToString());
        }
    }

    private static void Endpoint(StringBuilder text, EndpointDoc endpoint, BoundLambdaExpression? lambda)
    {
        text.Append($"### {endpoint.Method} {endpoint.Route}\n\n");
        if (endpoint.Documentation is { } documentation)
            text.Append(documentation.Trim()).Append("\n\n");
        var takes = lambda is null ? [] : Takes(endpoint, lambda).ToList();
        text.Append($"- **Takes:** {(takes.Count == 0 ? "nothing" : string.Join("; ", takes))}\n");
        if (lambda is not null)
            text.Append($"- **Answers:** {Answers(Unwrapped(lambda.BodyType))}\n");
        if (!endpoint.Policies.IsEmpty)
            text.Append($"- **Policies:** {string.Join(", ", endpoint.Policies.Select(p => $"`{p}`"))}\n");
        text.Append('\n');
    }

    /// <summary>What a caller sends: each route value, query value and body, by name and type, with where it goes.</summary>
    private static IEnumerable<string> Takes(EndpointDoc endpoint, BoundLambdaExpression lambda)
    {
        var routeValues = RouteValues(endpoint.Route);
        foreach (var (parameter, type) in Parameters(endpoint.Handler, lambda))
        {
            var value = $"`{parameter.Name.Text}: {type}`";
            if (routeValues.Contains(parameter.Name.Text))
                yield return $"{value} in the route";
            else if (type.IsOption || IsQueryValue(parameter.Type!))
                yield return $"{value} in the query{(type.IsOption ? ", optional" : "")}";
            else if (type.OriginalDefinition is RecordSymbol || type.OriginalDefinition is EnumSymbol && !type.IsResult)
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
