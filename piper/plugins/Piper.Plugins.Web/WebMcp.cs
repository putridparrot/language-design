using System.Collections.Immutable;
using Piper.Binding;
using Piper.Plugins;
using Piper.Syntax;
using Piper.Text;
using static Piper.Plugins.Shared.HostClauses;
using static Piper.Plugins.Shared.ServiceChecks;

namespace Piper.Plugins.Web;

/// <summary>
/// A server's <c>mcp "/mcp" authorize { tools Api; tools Reports { Summary }; }</c>: endpoints served to AI agents as tools,
/// by the Model Context Protocol. Piper.Web's PiperMcp serves them. Here, once the program is type-checked, each is checked
/// to be one an agent can use: named, described, and answering with something a tool can give.
/// </summary>
public sealed partial class WebPlugin
{
    /// <summary>An <c>mcp</c> clause: its word, its address, the groups it serves, and the policies on the address itself.</summary>
    private sealed record McpData(Token Word, string Path, ImmutableArray<McpTools> Tools, ImmutableArray<PolicyName> Uses, ImmutableArray<Token> Words);

    /// <summary><c>tools Group;</c>, or <c>tools Group { A, B };</c>.</summary>
    private sealed record McpTools(Token Group, ImmutableArray<Token> Names);

    /// <summary>
    /// <c>mcp</c>, once its word is read: <c>STRING { policyWord } "{" { tools } "}"</c>. Null, and reported, without its address.
    /// </summary>
    private static McpData? Mcp(PluginParser p, Token word, Token server, List<StatementSyntax> building, List<StatementSyntax> mapping)
    {
        if (p.Current.Kind is not (TokenKind.StringLiteral or TokenKind.InterpolatedStringLiteral))
        {
            p.Report(p.Current.Span, "Expected the address agents' clients use, such as mcp \"/mcp\" { tools Api; }.");
            SkipClause(p);
            return null;
        }
        var pathToken = p.NextToken();
        var path = Route(p, pathToken);
        if (((string)path.Value!).Contains('{'))
            p.Report(pathToken.Span, "An mcp's address has no route values: a client is given it as it is.");

        var words = ReadPolicyWords(p);
        foreach (var other in words.Values.Where(w => w.Concern is not (Concern.Access or Concern.RateLimit)).ToList())
        {
            p.Report(other.Word.Span, $"'{other.Word.Text}' isn't for an mcp's address, which takes 'authorize' and 'ratelimit'; the endpoints it serves have their own.");
            words.Remove(other.Concern);
        }

        var tools = new List<McpTools>();
        ExpressionSyntax endpoint = p.Template.Expression("Piper.Web.PiperMcp.Map(app, $path, $name)", ("path", path), ("name", Said(p, server, server.Text)));
        p.Expect(TokenKind.OpenBrace);
        while (p.Current.Kind is not (TokenKind.CloseBrace or TokenKind.EndOfFile))
        {
            if (!p.AtWord("tools"))
            {
                p.Report(p.Current.Span, "Expected the endpoints to serve: tools Api; for a whole group, or tools Api { Issue, AddIssue }; for some of it.");
                SkipClause(p);
                continue;
            }
            p.ReadWord();
            var group = p.Expect(TokenKind.Identifier);
            if (group.IsMissing)
            {
                SkipClause(p);
                continue;
            }
            var names = new List<Token>();
            if (p.Current.Kind == TokenKind.OpenBrace)
            {
                var open = p.NextToken();
                while (p.Current.Kind == TokenKind.Identifier)
                {
                    var name = p.NextToken();
                    if (names.Any(n => n.Text == name.Text))
                        p.Report(name.Span, $"'{name.Text}' is already given.");
                    else
                        names.Add(name);
                    if (p.Current.Kind != TokenKind.Comma)
                        break;
                    p.NextToken();
                }
                p.Expect(TokenKind.CloseBrace);
                if (names.Count == 0)
                    p.Report(open.Span, $"Expected the endpoints to serve, by name; for all of them, tools {group.Text};");
            }
            p.Expect(TokenKind.Semicolon);
            if (tools.Any(t => t.Group.Text == group.Text))
            {
                p.Report(group.Span, $"The tools of {group.Text} are already given; put them together.");
                continue;
            }
            tools.Add(new McpTools(group, [.. names]));
            var arguments = new List<ExpressionSyntax> { endpoint, Said(p, group, group.Text) };
            arguments.AddRange(names.Select(n => Said(p, n, n.Text)));
            endpoint = p.Template.Expression("Piper.Web.PiperMcp.Tools($arguments)", ("arguments", arguments));
        }
        p.Expect(TokenKind.CloseBrace);
        if (tools.Count == 0)
            p.Report(word.Span, "This mcp serves nothing: add 'tools Api;', naming an 'endpoints' block.");

        building.Add(p.Template.Statement("Piper.Web.PiperMcp.Add(builder.Services);"));
        mapping.Add(new ExpressionStatementSyntax(word.Span, ApplyPolicies(p, endpoint, words.Values)));
        return new McpData(word, (string)path.Value!, [.. tools], [.. NamesUsed(words.Values)], [.. words.Values.Select(w => w.Word)]);
    }

    /// <summary>Every <c>mcp</c> clause, with the file it's in, for the checks of policies.</summary>
    private static IEnumerable<(SourceText File, McpData Mcp)> McpPolicies(PluginAnalysis analysis) =>
        analysis.Expansions.Where(e => e.Data is ServerData).SelectMany(e => ((ServerData)e.Data!).Mcp.Select(m => (e.File, m)));

    /// <summary>An endpoint as a tool: its name, by itself or by the api's call it answers, and whether either describes it.</summary>
    private sealed record McpTool(string? Name, bool Described, EndpointDoc Endpoint, Token RouteToken);

    /// <summary>A block's endpoints as tools, in order. An endpoint without its own name or description has its api call's.</summary>
    private static List<McpTool> ToolsOf(PluginAnalysis analysis, EndpointsData data)
    {
        var api = data.Api is { } name ? analysis.Program.Types.FirstOrDefault(t => t.Name == name.Text) : null;
        var calls = api is null ? [] : CallsOf(analysis.Program, api);
        return [.. data.Endpoints.Zip(data.Routes, (endpoint, route) =>
        {
            var call = calls.FirstOrDefault(c => c.Method == endpoint.Method && SameRoute(c.Route, endpoint.Route));
            var described = !string.IsNullOrWhiteSpace(endpoint.Documentation) || call?.Symbol.Attributes.Any(a => a.Type.Name is "DescriptionAttribute" or "Description") == true;
            return new McpTool(endpoint.Name?.Text ?? call?.Symbol.Name, described, endpoint, route.RouteToken);
        })];
    }

    private static void AnalyzeMcp(PluginAnalysis analysis)
    {
        var blocks = analysis.Expansions.Where(e => e.Data is EndpointsData).ToList();
        var warned = new HashSet<Token>();
        foreach (var (file, server, mcp) in analysis.Expansions.Where(e => e.Data is ServerData)
                     .SelectMany(e => ((ServerData)e.Data!).Mcp.Select(m => (e.File, (ServerData)e.Data!, m))))
        {
            var named = new Dictionary<string, string>();
            foreach (var tools in mcp.Tools)
            {
                var group = tools.Group.Text;
                if (server.Endpoints.All(e => e.Text != group))
                {
                    analysis.ReportError(file, tools.Group.Span, $"{server.Name.Text} doesn't map {group}, so it can't serve its endpoints as tools: add 'endpoints {group};'.");
                    continue;
                }
                if (blocks.FirstOrDefault(e => ((EndpointsData)e.Data!).Name.Text == group) is not { } block)
                {
                    analysis.ReportError(file, tools.Group.Span, $"{group} isn't an 'endpoints' block, whose endpoints can be tools.");
                    continue;
                }
                var data = (EndpointsData)block.Data!;
                var all = ToolsOf(analysis, data);
                foreach (var name in tools.Names.Where(n => all.All(t => t.Name != n.Text)))
                {
                    var names = all.Select(t => t.Name).OfType<string>().ToList();
                    analysis.ReportError(file, name.Span, $"{group} has no endpoint named {name.Text}" +
                        (names.Count == 0 ? "; name one, such as get Item \"/items/{id}\"." : $"; it has {string.Join(", ", names)}."));
                }

                var bound = FunctionOf(analysis, block) is { } map ? MappedHandlers(map.Body, data) : [];
                foreach (var tool in all)
                {
                    var at = tools.Names.FirstOrDefault(n => n.Text == tool.Name);
                    if (!tools.Names.IsEmpty && at is null)
                        continue;
                    var (method, route) = (tool.Endpoint.Method.ToLowerInvariant(), tool.Endpoint.Route);
                    if (bound.TryGetValue(tool.Endpoint.Handler, out var lambda) && NotForATool(tool.Endpoint.Handler, lambda) is { } reason)
                    {
                        analysis.ReportError(file, (at ?? tools.Group).Span, $"{method} \"{route}\" {reason}, so it can't be a tool: " +
                            (at is null ? $"name those that can, tools {group} {{ … }};" : "leave it out."));
                        continue;
                    }
                    if (tool.Name is null)
                    {
                        analysis.ReportError(block.File, tool.RouteToken.Span,
                            $"{server.Name.Text} serves this endpoint to agents as a tool, which needs a name: {method} Name {tool.RouteToken.Text}.");
                        continue;
                    }
                    if (tool.Name.Length > 128 || !tool.Name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                        analysis.ReportError(block.File, (tool.Endpoint.Name ?? tool.RouteToken).Span, $"A tool's name has only the letters a to z, digits and '_', and at most 128 of them, so '{tool.Name}' can't be one.");
                    if (!named.TryAdd(tool.Name, group))
                        analysis.ReportError(file, (at ?? tools.Group).Span, $"Two tools would be named {tool.Name}, {named[tool.Name]}'s and {group}'s: give one another name, or leave it out.");
                    if (!tool.Described && warned.Add(tool.RouteToken))
                        analysis.ReportWarning(block.File, (tool.Endpoint.Name ?? tool.RouteToken).Span, $"The tool {tool.Name} has no description, which an agent chooses it by: say what it does in a /// comment above it.");
                }
            }
        }
    }

    /// <summary>Why an endpoint can't be a tool, which takes JSON and answers with it: "answers with a page". Null if it can.</summary>
    private static string? NotForATool(LambdaExpressionSyntax handler, BoundLambdaExpression lambda)
    {
        foreach (var (parameter, type) in Parameters(handler, lambda))
        {
            if (From(parameter) == "Form" || type.OriginalDefinition.Name is "IFormFile" or "IFormFileCollection" or "IFormCollection" ||
                type is ClrTypeSymbol { Type: var form } && form.Namespace == "Piper.Web" && form.Name.StartsWith("Form`", StringComparison.Ordinal))
                return "takes a form";
        }
        return Answer(Unwrapped(lambda.BodyType));

        static string? Answer(TypeSymbol type) =>
            (type.IsOption || type.IsResult) && !type.TypeArguments.IsEmpty ? Answer(type.TypeArguments[0])
            : type.Name == "Html" ? "answers with a page"
            : type is ClrTypeSymbol { Type: var clr } && clr.Namespace == "Microsoft.AspNetCore.Http.HttpResults" ? clr.Name.Split('`')[0] switch
            {
                "ServerSentEventsResult" => "answers with a live stream",
                "FileContentHttpResult" or "FileStreamHttpResult" or "PhysicalFileHttpResult" or "VirtualFileHttpResult" or "PushStreamHttpResult" => "answers with a file",
                "RedirectHttpResult" or "RedirectToRouteHttpResult" => "redirects",
                _ => null,
            }
            : null;
    }
}
