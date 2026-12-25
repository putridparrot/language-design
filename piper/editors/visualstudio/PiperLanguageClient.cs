using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.LanguageServer.Client;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Utilities;
using StreamJsonRpc;

namespace Piper.VisualStudio;

/// <summary>Starts the Piper language server, <c>piper lsp</c>, when a <c>.piper</c> file is opened.</summary>
[Export(typeof(ILanguageClient))]
[ContentType(PiperContentType.Name)]
internal sealed class PiperLanguageClient : ILanguageClient, ILanguageClientCustomMessage2
{
    public string Name => "Piper";

    public IEnumerable<string>? ConfigurationSections => null;

    public object? InitializationOptions => WorkspaceTrust.InitializationOptions;

    private readonly WorkspaceTrust _trust = new();

    public object? MiddleLayer => _trust;

    public object? CustomMessageTarget => null;

    public Task AttachForCustomMessageAsync(JsonRpc rpc) => _trust.AttachAsync(rpc);

    /// <summary>
    /// None. The server loads a piper.json it's told has changed, and Visual Studio tells it without going through
    /// <see cref="WorkspaceTrust"/>, so one in an untrusted folder would be loaded while a trusted program is open. The
    /// server reads piper.json at each edit anyway.
    /// </summary>
    public IEnumerable<string>? FilesToWatch => null;

    public bool ShowNotificationOnInitializeFailed => true;

    public event AsyncEventHandler<EventArgs>? StartAsync;

    // Part of the interface: Visual Studio stops the server itself, as it closes.
#pragma warning disable CS0067
    public event AsyncEventHandler<EventArgs>? StopAsync;
#pragma warning restore CS0067

    public Task OnLoadedAsync() => StartAsync.InvokeAsync(this, EventArgs.Empty);

    public async Task<Connection?> ActivateAsync(CancellationToken token)
    {
        await TaskScheduler.Default.SwitchTo(alwaysYield: true);
        var server = Process.Start(new ProcessStartInfo
        {
            FileName = PiperTool.Find() ?? throw new FileNotFoundException(PiperTool.NotFound),
            Arguments = "lsp",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        // The server exits when its input closes, so it doesn't outlive Visual Studio.
        return new Connection(server.StandardOutput.BaseStream, server.StandardInput.BaseStream);
    }

    public Task OnServerInitializedAsync() => Task.CompletedTask;

    public Task<InitializationFailureContext?> OnServerInitializeFailedAsync(ILanguageClientInitializationInfo initializationState) =>
        Task.FromResult<InitializationFailureContext?>(new InitializationFailureContext
        {
            FailureMessage = $"The Piper language server didn't start. {initializationState.InitializationException?.Message ?? initializationState.StatusMessage}",
        });
}
