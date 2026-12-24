using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.LanguageServer.Client;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Utilities;

namespace Piper.VisualStudio;

/// <summary>Starts the Piper language server, <c>piper lsp</c>, when a <c>.piper</c> file is opened.</summary>
[Export(typeof(ILanguageClient))]
[ContentType(PiperContentType.Name)]
internal sealed class PiperLanguageClient : ILanguageClient
{
    private const string NotFound =
        "The `piper` command wasn't found. Install it with `dotnet tool install -g PiperLang`, then restart Visual Studio.";

    public string Name => "Piper";

    public IEnumerable<string>? ConfigurationSections => null;

    public object? InitializationOptions => null;

    /// <summary>A program's other files, and its project, which change what an open file means.</summary>
    public IEnumerable<string> FilesToWatch => ["**/*.piper", "**/piper.json"];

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
            FileName = FindPiper() ?? throw new FileNotFoundException(NotFound),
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

    /// <summary>
    /// The installed <c>piper</c> tool: on the PATH, or in the folder .NET puts global tools in, which a Visual Studio
    /// that was open when the first tool was installed doesn't have on its PATH.
    /// </summary>
    private static string? FindPiper() =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split([Path.PathSeparator], StringSplitOptions.RemoveEmptyEntries)
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "tools"))
            .Where(folder => folder.IndexOfAny(Path.GetInvalidPathChars()) < 0)
            .Select(folder => Path.Combine(folder.Trim(), "piper.exe"))
            .FirstOrDefault(File.Exists);
}
