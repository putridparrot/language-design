using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.LanguageServer.Client;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Newtonsoft.Json.Linq;
using StreamJsonRpc;
using Task = System.Threading.Tasks.Task;

namespace Piper.VisualStudio;

/// <summary>
/// Tells the language server whether to load what a piper.json lists that can run code. The server has one setting for
/// everything it has open, so it's on only while every open file is in a trusted folder. It sees each file opening and closing on its way
/// to the server, so the setting is right before a file is opened, not soon after. Anything unexpected leaves it off.
/// </summary>
internal sealed class WorkspaceTrust : ILanguageClientMiddleLayer
{
    /// <summary>The server's warning, on a piper.json, that it left something out of an untrusted folder's program.</summary>
    private const string NotLoaded = "PIP0404";

    /// <summary>Has each message, and what it changes here, finish before the next.</summary>
    private readonly ReentrantSemaphore _order = ReentrantSemaphore.Create(1, ThreadHelper.JoinableTaskContext, ReentrantSemaphore.ReentrancyMode.NotRecognized);
    private readonly HashSet<string> _open = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _asked = new(StringComparer.OrdinalIgnoreCase);
    private JsonRpc? _server;
    private bool _trusted;

    /// <summary>What a new server is told as it starts: nothing is trusted until a file is opened.</summary>
    public static object InitializationOptions => new { trusted = false };

    /// <summary>A server has started, with nothing open.</summary>
    public Task AttachAsync(JsonRpc server) => _order.ExecuteAsync(() =>
    {
        _server = server;
        _open.Clear();
        _trusted = false;
        return Task.CompletedTask;
    });

    public bool CanHandle(string methodName) =>
        methodName is "textDocument/didOpen" or "textDocument/didClose" or "textDocument/publishDiagnostics";

    public Task<JToken?> HandleRequestAsync(string methodName, JToken methodParam, Func<JToken, Task<JToken?>> sendRequest) => sendRequest(methodParam);

    public async Task HandleNotificationAsync(string methodName, JToken methodParam, Func<JToken, Task> sendNotification)
    {
        if (methodName == "textDocument/publishDiagnostics")
        {
            await sendNotification(methodParam);
            AskIfNotLoaded(methodParam);
            return;
        }

        await _order.ExecuteAsync(async () =>
        {
            var file = PathOf(methodParam["textDocument"]?["uri"]);
            if (methodName == "textDocument/didOpen")
            {
                _open.Add(file);
                await UpdateAsync();
                await sendNotification(methodParam);
            }
            else
            {
                // The server analyzes the file's program once more as it closes, so it counts until then.
                await sendNotification(methodParam);
                _open.Remove(file);
                await UpdateAsync();
            }
        });
    }

    /// <summary>Tells the server if whether everything open is trusted has changed.</summary>
    private async Task UpdateAsync()
    {
        var trusted = _open.Count > 0 && _open.All(TrustedFolders.Contains);
        if (trusted == _trusted || _server is null)
            return;
        await _server.NotifyWithParameterObjectAsync("piper/trust", new { trusted });
        _trusted = trusted;
    }

    /// <summary>Offers to trust a program's folder, once, if the server said it left out part of what its piper.json lists.</summary>
    private void AskIfNotLoaded(JToken published)
    {
        if (published["diagnostics"] is not JArray diagnostics || !diagnostics.Any(d => (string?)d["code"] == NotLoaded))
            return;
        var folder = Path.GetDirectoryName(PathOf(published["uri"]));
        if (string.IsNullOrEmpty(folder) || TrustedFolders.Contains(folder!))
            return;
        lock (_asked)
        {
            if (!_asked.Add(folder!))
                return;
        }
        TrustInfoBar.Show(folder!, async () =>
        {
            TrustedFolders.Add(folder!);
            await _order.ExecuteAsync(UpdateAsync);
        });
    }

    /// <summary>A file's path; for anything else, a path that's in no trusted folder.</summary>
    private static string PathOf(JToken? uri) =>
        Uri.TryCreate((string?)uri, UriKind.Absolute, out var parsed) && parsed.IsFile ? Path.GetFullPath(parsed.LocalPath) : "";
}
