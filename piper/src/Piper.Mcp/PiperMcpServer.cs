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
    public const string Current = McpProtocol.Current;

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
                await WriteAsync(McpProtocol.Error(null, -32700, "That line isn't JSON."));
                continue;
            }
            if (message is null)
            {
                await WriteAsync(McpProtocol.Error(null, -32600, "A message is a JSON object."));
                continue;
            }
            if (message["id"] is not { } id)
            {
                // A notification. Only a cancellation asks anything of this server.
                if (McpProtocol.Text(message["method"]) == "notifications/cancelled" &&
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
                await WriteAsync(McpProtocol.Error(id, -32600, "A request with this id is still running."));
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

    private readonly McpProtocol _protocol = new()
    {
        ServerInfo = () => new() { ["name"] = "piper", ["title"] = "Piper", ["version"] = PiperVersion.Current },
        Instructions = Instructions,
        ListLifetime = ListLifetime,
        CacheScope = "public",
        Tools = () => tools.All.Select(t => t.Describe()),
        Call = async (name, arguments, cancellation) =>
            tools.All.FirstOrDefault(t => t.Name == name) is { } tool ? await CallAsync(tool, arguments, cancellation) : null,
    };

    /// <summary>Answers one request; null for a response to a request, as this server makes none.</summary>
    public Task<JsonObject?> HandleAsync(JsonObject message, CancellationToken cancellation = default) => _protocol.HandleAsync(message, cancellation);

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
}
