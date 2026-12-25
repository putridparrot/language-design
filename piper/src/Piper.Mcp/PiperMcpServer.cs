using System.Collections.Concurrent;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Piper.Mcp;

/// <summary>
/// A Model Context Protocol server over stdin and stdout, a JSON-RPC message a line, offering <see cref="McpTools"/>. It
/// speaks the protocol's current version, in which each request says its version, and the ones before it, which start
/// with an <c>initialize</c> handshake.
/// </summary>
public sealed class PiperMcpServer(McpTools tools)
{
    /// <summary>The version in which requests carry their own version, in <c>_meta</c>, and there's no handshake.</summary>
    public const string Current = "2026-07-28";

    /// <summary>The versions a client can ask for with <c>initialize</c>, newest first.</summary>
    private static readonly string[] Handshaken = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];

    private const string VersionKey = "io.modelcontextprotocol/protocolVersion";
    private const string CapabilitiesKey = "io.modelcontextprotocol/clientCapabilities";
    private const string ServerKey = "io.modelcontextprotocol/serverInfo";

    /// <summary>The tools are the same for as long as the server runs, so a client can keep the list for an hour.</summary>
    private const int ListLifetime = 3_600_000;

    private const string Instructions =
        "The Piper compiler, for reading, writing and checking .piper programs. Piper looks like C# but isn't: look a feature up " +
        "with 'reference' rather than guessing its syntax. After editing a .piper file, call 'diagnostics', whose fixes are edits " +
        "to make yourself: no tool here changes source files. Lines and columns count from 1.";

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// Serves the client until it closes <paramref name="input"/>. Requests are answered as they finish, so one that's
    /// running tests can be cancelled, and doesn't hold up a ping.
    /// </summary>
    public async Task<int> RunAsync(Stream input, Stream output)
    {
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using var reader = new StreamReader(input, encoding);
        using var writing = new SemaphoreSlim(1, 1);
        var running = new ConcurrentDictionary<string, (CancellationTokenSource Cancel, Task Task)>();

        async Task WriteAsync(JsonObject message)
        {
            // One line: a JSON string's own newlines are escaped.
            var line = encoding.GetBytes(message.ToJsonString(Json) + "\n");
            await writing.WaitAsync();
            try
            {
                await output.WriteAsync(line);
                await output.FlushAsync();
            }
            finally
            {
                writing.Release();
            }
        }

        while (await reader.ReadLineAsync() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            JsonObject? message;
            try
            {
                message = JsonNode.Parse(line) as JsonObject;
            }
            catch (JsonException)
            {
                await WriteAsync(Error(null, -32700, "That line isn't JSON."));
                continue;
            }
            if (message is null)
            {
                await WriteAsync(Error(null, -32600, "A message is a JSON object."));
                continue;
            }
            if (message["id"] is not { } id)
            {
                // A notification. Only a cancellation asks anything of this server.
                if (Text(message["method"]) == "notifications/cancelled" &&
                    (message["params"] as JsonObject)?["requestId"] is { } cancelled &&
                    running.TryGetValue(cancelled.ToJsonString(), out var request))
                {
                    await request.Cancel.CancelAsync();
                }
                continue;
            }

            var key = id.ToJsonString();
            var cancel = new CancellationTokenSource();
            var started = new TaskCompletionSource();
            var task = Task.Run(async () =>
            {
                await started.Task;
                try
                {
                    var response = await HandleAsync(message, cancel.Token);
                    if (response is not null && !cancel.IsCancellationRequested)
                        await WriteAsync(response);
                }
                catch (OperationCanceledException)
                {
                    // A cancelled request gets no response.
                }
                catch (IOException)
                {
                    // The client has gone.
                }
                finally
                {
                    running.TryRemove(key, out _);
                }
            });
            if (!running.TryAdd(key, (cancel, task)))
                await WriteAsync(Error(id, -32600, "A request with this id is still running."));
            else
                started.SetResult();
        }

        // The client has closed the input: stop what's running (a test run is a process of its own).
        var left = running.Values.ToList();
        foreach (var (cancel, _) in left)
            await cancel.CancelAsync();
        await Task.WhenAll(left.Select(r => r.Task));
        return 0;
    }

    /// <summary>Answers one request; null for a response to a request, as this server makes none.</summary>
    public async Task<JsonObject?> HandleAsync(JsonObject message, CancellationToken cancellation = default)
    {
        var id = message["id"];
        if (Text(message["method"]) is not { } method)
            return message.ContainsKey("result") || message.ContainsKey("error") ? null : Error(id, -32600, "A request needs a method.");
        var parameters = message["params"] as JsonObject;

        var meta = parameters?["_meta"] as JsonObject;
        var version = Text(meta?[VersionKey]);
        var current = version is not null || method == "server/discover";
        if (current)
        {
            if (version is null)
                return Error(id, -32602, $"The request's _meta needs {VersionKey}.");
            if (version != Current)
            {
                return Error(id, -32022, "Unsupported protocol version",
                    new JsonObject { ["supported"] = new JsonArray(Current), ["requested"] = version });
            }
            if (meta![CapabilitiesKey] is not JsonObject)
                return Error(id, -32602, $"The request's _meta needs {CapabilitiesKey}.");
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
                    ["instructions"] = Instructions,
                };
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
                    ["instructions"] = Instructions,
                    ["_meta"] = new JsonObject { [ServerKey] = ServerInfo() },
                };
                break;
            case "tools/list":
                result = new JsonObject { ["tools"] = new JsonArray([.. tools.All.Select(t => t.Describe())]) };
                break;
            case "tools/call":
            {
                if (Text(parameters?["name"]) is not { } name)
                    return Error(id, -32602, "tools/call needs the tool's name.");
                if (parameters!["arguments"] is not (null or JsonObject))
                    return Error(id, -32602, "A tool's arguments are a JSON object.");
                if (tools.All.FirstOrDefault(t => t.Name == name) is not { } tool)
                    return Error(id, -32602, $"Unknown tool: {name}");
                result = await CallAsync(tool, parameters["arguments"] as JsonObject ?? [], cancellation);
                break;
            }
            default:
                return Error(id, -32601, $"Unknown method '{method}'.");
        }

        if (current)
        {
            result["resultType"] = "complete";
            if (method != "tools/call")
            {
                result["ttlMs"] = ListLifetime;
                result["cacheScope"] = "public";
            }
        }
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result };
    }

    /// <summary>What went wrong in a tool is its result, marked as an error, so the agent sees it and can put it right.</summary>
    private static async Task<JsonObject> CallAsync(McpTool tool, JsonObject arguments, CancellationToken cancellation)
    {
        string text;
        var failed = false;
        try
        {
            text = await tool.CallAsync(arguments, cancellation);
        }
        catch (ToolException problem)
        {
            (text, failed) = (problem.Message, true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            (text, failed) = ($"'{tool.Name}' failed: {exception.Message}", true);
        }
        return new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            ["isError"] = failed,
        };
    }

    private static JsonObject ServerInfo() => new() { ["name"] = "piper", ["title"] = "Piper", ["version"] = PiperVersion.Current };

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static JsonObject Error(JsonNode? id, int code, string message, JsonObject? data = null)
    {
        var error = new JsonObject { ["code"] = code, ["message"] = message };
        if (data is not null)
            error["data"] = data;
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = error };
    }
}
