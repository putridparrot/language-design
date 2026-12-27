using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Piper.Mcp;

namespace Piper.Web;

/// <summary>
/// What a <c>server</c>'s <c>mcp "/mcp" { tools Api; }</c> calls: its endpoints as tools for AI agents, by the Model Context
/// Protocol over HTTP. Each message is a POST, answered with JSON, and nothing is kept between them, so any instance can
/// answer any of them.
/// </summary>
public static class PiperMcp
{
    /// <summary>How long a client can keep the list of tools, which changes only with the app: ten minutes.</summary>
    private const int ListLifetime = 600_000;

    /// <summary>Registers what tool calls need, before the app is built.</summary>
    public static void Add(IServiceCollection services)
    {
        services.AddEndpointsApiExplorer();
        services.TryAddSingleton<PiperMcpRequests>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStartupFilter, PiperMcpRequests>(provider => provider.GetRequiredService<PiperMcpRequests>()));
    }

    /// <summary>
    /// The middleware, before the endpoints: a tool's request that would reach any other endpoint is answered 404. Its route
    /// is made so that it can't, and this is why it needn't be trusted to be.
    /// </summary>
    public static void Guard(IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        if (context.Features.Get<PiperMcpRequests.ToolRequest>() is { } request && context.GetEndpoint() is { } endpoint &&
            !ReferenceEquals(endpoint.Metadata.GetMetadata<PiperEndpointSource>(), request.Tool))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        await next(context);
    });

    /// <summary>Maps the address agents' clients post to. <see cref="Tools"/> says what it serves.</summary>
    public static McpEndpoint Map(WebApplication app, string path, string name)
    {
        var tools = new List<(string, string[])>();
        var server = new Server(name, tools);
        var endpoint = app.MapPost(path, (RequestDelegate)server.HandleAsync).ExcludeFromDescription().WithDisplayName($"MCP: POST {path}");
        return new McpEndpoint(endpoint, tools);
    }

    /// <summary><c>tools Api;</c>, every endpoint of the group, or <c>tools Api { Issue, AddIssue };</c>, those named.</summary>
    public static McpEndpoint Tools(McpEndpoint mcp, string group, params string[] names)
    {
        mcp.Wanted.Add((group, names));
        return mcp;
    }

    private sealed class Server
    {
        private readonly string _name;
        private readonly IReadOnlyList<(string, string[])> _wanted;
        private readonly Lock _making = new();
        private IReadOnlyDictionary<string, PiperMcpTool>? _tools;

        public Server(string name, IReadOnlyList<(string, string[])> wanted) => (_name, _wanted) = (name, wanted);

        /// <summary>Made at the first request, when every endpoint has been mapped.</summary>
        private IReadOnlyDictionary<string, PiperMcpTool> Tools(HttpContext http)
        {
            lock (_making)
                return _tools ??= PiperMcpTool.All(http.RequestServices, _wanted);
        }

        private McpProtocol Protocol(HttpContext http) => new()
        {
            ServerInfo = () => new() { ["name"] = _name, ["version"] = Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "1.0.0" },
            ListLifetime = ListLifetime,
            // It may take signing in to see it.
            CacheScope = "private",
            Tools = () => Tools(http).Values.Select(t => t.Describe()),
            Call = async (name, arguments, _) => Tools(http).TryGetValue(name, out var tool)
                ? await tool.CallAsync(http, http.RequestServices.GetRequiredService<PiperMcpRequests>(), arguments)
                : null,
        };

        public async Task HandleAsync(HttpContext http)
        {
            if (!IsOurOrigin(http))
            {
                await AnswerAsync(http, StatusCodes.Status403Forbidden, McpProtocol.Error(null, McpProtocol.InvalidRequest, "A page from another site can't use this server."));
                return;
            }
            // Which also keeps out another site's form, as it can't post JSON.
            if (!http.Request.HasJsonContentType())
            {
                await AnswerAsync(http, StatusCodes.Status415UnsupportedMediaType, McpProtocol.Error(null, McpProtocol.InvalidRequest, "A message is JSON: Content-Type: application/json."));
                return;
            }
            JsonObject? message;
            try
            {
                message = await JsonNode.ParseAsync(http.Request.Body, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false },
                    cancellationToken: http.RequestAborted) as JsonObject;
            }
            catch (JsonException)
            {
                await AnswerAsync(http, StatusCodes.Status400BadRequest, McpProtocol.Error(null, McpProtocol.ParseError, "That isn't JSON."));
                return;
            }
            if (message is null)
            {
                await AnswerAsync(http, StatusCodes.Status400BadRequest, McpProtocol.Error(null, McpProtocol.InvalidRequest, "A message is a JSON object."));
                return;
            }
            // A notification, or an answer to something this never asks: there's nothing to do for either.
            if (McpProtocol.IsResponse(message) || message["id"] is null && McpProtocol.Text(message["method"]) is not null)
            {
                http.Response.StatusCode = StatusCodes.Status202Accepted;
                return;
            }
            if (WrongHeaders(http.Request, message, out var current) is { } wrong)
            {
                await AnswerAsync(http, StatusCodes.Status400BadRequest, wrong);
                return;
            }

            if (await Protocol(http).HandleAsync(message, http.RequestAborted) is not { } answer)
                return;
            // Only the current version gives an error a status of its own: to an earlier client, a 404 is a session that's ended.
            var status = !current || answer["error"]?["code"]?.GetValue<int>() is not { } code ? StatusCodes.Status200OK
                : code == McpProtocol.UnknownMethod ? StatusCodes.Status404NotFound
                : StatusCodes.Status400BadRequest;
            await AnswerAsync(http, status, answer);
        }

        private static async Task AnswerAsync(HttpContext http, int status, JsonObject message)
        {
            http.Response.StatusCode = status;
            http.Response.ContentType = "application/json";
            await http.Response.WriteAsync(message.ToJsonString(PiperMcpTool.Json), http.RequestAborted);
        }
    }

    /// <summary>
    /// Whether a browser's request is from a page of this server's own; anything else sends no <c>Origin</c>. A page elsewhere
    /// can point its own name at this machine, and so seem to be from here, so a server asked by the machine it's on takes
    /// only a name that's the machine's.
    /// </summary>
    private static bool IsOurOrigin(HttpContext http)
    {
        var origin = http.Request.Headers.Origin.ToString();
        if (origin.Length == 0)
            return true;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var from) ||
            !Uri.TryCreate($"{from.Scheme}://{http.Request.Host.ToUriComponent()}", UriKind.Absolute, out var here) ||
            !string.Equals(from.Authority, here.Authority, StringComparison.OrdinalIgnoreCase))
            return false;
        return http.Connection.RemoteIpAddress is not { } asker || !IPAddress.IsLoopback(asker) || from.IsLoopback;
    }

    /// <summary>
    /// The current version's headers repeat what a message says, for proxies that don't read it, so they must agree. An
    /// earlier version has only its own, once a client has agreed one.
    /// </summary>
    private static JsonObject? WrongHeaders(HttpRequest request, JsonObject message, out bool current)
    {
        var said = McpProtocol.VersionOf(message);
        var version = Header(request, "MCP-Protocol-Version");
        var method = McpProtocol.Text(message["method"]);
        current = said is not null || version == McpProtocol.Current || method == "server/discover";
        var id = message["id"];
        if (!current)
            return version is null || McpProtocol.Handshaken.Contains(version) ? null : McpProtocol.Unsupported(id, version);

        JsonObject? Mismatch(string header, string? sent, string? expected) =>
            sent == expected ? null
            : McpProtocol.Error(id, McpProtocol.HeaderMismatch, sent is null ? $"The request needs an {header} header." : $"The {header} header isn't what the message says.");
        return Mismatch("MCP-Protocol-Version", version, said)
            ?? Mismatch("Mcp-Method", Header(request, "Mcp-Method"), method)
            ?? (method == "tools/call" ? Mismatch("Mcp-Name", Header(request, "Mcp-Name"), McpProtocol.Text((message["params"] as JsonObject)?["name"])) : null);
    }

    /// <summary>A header's value, which is in base64 when it has what a header can't: <c>=?base64?…?=</c>.</summary>
    private static string? Header(HttpRequest request, string name)
    {
        if (request.Headers[name].ToString() is not { Length: > 0 } value)
            return null;
        const string Start = "=?base64?", End = "?=";
        if (!value.StartsWith(Start, StringComparison.Ordinal) || !value.EndsWith(End, StringComparison.Ordinal) || value.Length < Start.Length + End.Length)
            return value;
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(value[Start.Length..^End.Length]));
        }
        catch (FormatException)
        {
            return value;
        }
    }
}

/// <summary>The address a server's <c>mcp</c> is at, whose policies are its own: <c>mcp "/mcp" authorize { … }</c>.</summary>
public sealed class McpEndpoint : IEndpointConventionBuilder
{
    private readonly IEndpointConventionBuilder _endpoint;

    internal McpEndpoint(IEndpointConventionBuilder endpoint, List<(string Group, string[] Names)> wanted) => (_endpoint, Wanted) = (endpoint, wanted);

    internal List<(string Group, string[] Names)> Wanted { get; }

    public void Add(Action<EndpointBuilder> convention) => _endpoint.Add(convention);

    public void Finally(Action<EndpointBuilder> finallyConvention) => _endpoint.Finally(finallyConvention);
}
