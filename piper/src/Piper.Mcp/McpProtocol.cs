using System.Text.Json.Nodes;

namespace Piper.Mcp;

/// <summary>
/// The Model Context Protocol's messages, for a server offering tools, whatever carries them: <c>piper mcp</c>'s stdin and
/// stdout, or a web server's <c>mcp "/mcp" { … }</c> (Piper.Web, which compiles this file too). It speaks the protocol's
/// current version, in which each request says its version, and the ones before it, which start with an <c>initialize</c>
/// handshake. It keeps nothing between requests.
/// </summary>
internal sealed class McpProtocol
{
    /// <summary>The version in which requests carry their own version, in <c>_meta</c>, and there's no handshake.</summary>
    public const string Current = "2026-07-28";

    /// <summary>The versions a client can ask for with <c>initialize</c>, newest first.</summary>
    public static readonly string[] Handshaken = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];

    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int UnknownMethod = -32601;
    public const int InvalidParams = -32602;
    public const int HeaderMismatch = -32020;
    public const int UnsupportedVersion = -32022;

    private const string VersionKey = "io.modelcontextprotocol/protocolVersion";
    private const string CapabilitiesKey = "io.modelcontextprotocol/clientCapabilities";
    private const string ServerKey = "io.modelcontextprotocol/serverInfo";

    /// <summary>What the server says it is: its <c>name</c> and <c>version</c>.</summary>
    public required Func<JsonObject> ServerInfo { get; init; }

    /// <summary>What an agent should know before using the tools, if anything.</summary>
    public string? Instructions { get; init; }

    /// <summary>How long, in milliseconds, a client can keep the list of tools.</summary>
    public required int ListLifetime { get; init; }

    /// <summary>Whether the list of tools is the same whoever asks (<c>public</c>), or a shared cache mustn't keep it (<c>private</c>).</summary>
    public required string CacheScope { get; init; }

    /// <summary>The tools, as <c>tools/list</c> describes them: new nodes each time, as a node has one parent.</summary>
    public required Func<IEnumerable<JsonObject>> Tools { get; init; }

    /// <summary>Calls a tool by name, giving its result (<c>content</c>, <c>isError</c>); null when there's no such tool.</summary>
    public required Func<string, JsonObject, CancellationToken, Task<JsonObject?>> Call { get; init; }

    /// <summary>Answers one request; null for a response to a request, as these servers make none.</summary>
    public async Task<JsonObject?> HandleAsync(JsonObject message, CancellationToken cancellation = default)
    {
        var id = message["id"];
        if (Text(message["method"]) is not { } method)
            return IsResponse(message) ? null : Error(id, InvalidRequest, "A request needs a method.");
        var parameters = message["params"] as JsonObject;

        var version = VersionOf(message);
        var current = version is not null || method == "server/discover";
        if (current)
        {
            if (version is null)
                return Error(id, InvalidParams, $"The request's _meta needs {VersionKey}.");
            if (version != Current)
                return Unsupported(id, version);
            if ((parameters!["_meta"] as JsonObject)![CapabilitiesKey] is not JsonObject)
                return Error(id, InvalidParams, $"The request's _meta needs {CapabilitiesKey}.");
        }

        JsonObject result;
        switch (method)
        {
            case "initialize" when !current:
            {
                var asked = Text(parameters?["protocolVersion"]);
                result = new JsonObject
                {
                    ["protocolVersion"] = Handshaken.Contains(asked) ? asked : Handshaken[0],
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = ServerInfo(),
                };
                if (Instructions is not null)
                    result["instructions"] = Instructions;
                break;
            }
            case "ping" when !current:
                result = [];
                break;
            case "server/discover":
                result = new JsonObject
                {
                    ["supportedVersions"] = new JsonArray(Current),
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["_meta"] = new JsonObject { [ServerKey] = ServerInfo() },
                };
                if (Instructions is not null)
                    result["instructions"] = Instructions;
                break;
            case "tools/list":
                result = new JsonObject { ["tools"] = new JsonArray([.. Tools()]) };
                break;
            case "tools/call":
            {
                if (Text(parameters?["name"]) is not { } name)
                    return Error(id, InvalidParams, "tools/call needs the tool's name.");
                if (parameters!["arguments"] is not (null or JsonObject))
                    return Error(id, InvalidParams, "A tool's arguments are a JSON object.");
                if (await Call(name, parameters["arguments"] as JsonObject ?? [], cancellation) is not { } called)
                    return Error(id, InvalidParams, $"Unknown tool: {name}");
                result = called;
                break;
            }
            default:
                return Error(id, UnknownMethod, $"Unknown method '{method}'.");
        }

        if (current)
        {
            result["resultType"] = "complete";
            if (method != "tools/call")
            {
                result["ttlMs"] = ListLifetime;
                result["cacheScope"] = CacheScope;
            }
        }
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result };
    }

    /// <summary>The version a request says it's in, as the current one's do; null for an earlier version's.</summary>
    public static string? VersionOf(JsonObject message) => Text(((message["params"] as JsonObject)?["_meta"] as JsonObject)?[VersionKey]);

    /// <summary>A client's answer to a request, rather than one of its own.</summary>
    public static bool IsResponse(JsonObject message) => message.ContainsKey("result") || message.ContainsKey("error");

    public static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public static JsonObject Unsupported(JsonNode? id, string version) =>
        Error(id, UnsupportedVersion, "Unsupported protocol version", new JsonObject { ["supported"] = new JsonArray(Current), ["requested"] = version });

    public static JsonObject Error(JsonNode? id, int code, string message, JsonObject? data = null)
    {
        var error = new JsonObject { ["code"] = code, ["message"] = message };
        if (data is not null)
            error["data"] = data;
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = error };
    }
}
