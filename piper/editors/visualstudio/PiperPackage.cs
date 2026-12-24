using System;
using System.ComponentModel.Design;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EnvDTE;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Process = System.Diagnostics.Process;
using Task = System.Threading.Tasks.Task;

namespace Piper.VisualStudio;

/// <summary>
/// The commands for the open <c>.piper</c> file's program: run it, run its tests, debug it. They're shown (Piper.vsct)
/// only while a Piper file is the active one, and using one loads this package.
/// </summary>
[PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
[ProvideMenuResource("Menus.ctmenu", 1)]
[ProvideUIContextRule(PiperFileActive, "Piper file active", "piper", ["piper"], ["ActiveEditorContentType:" + PiperContentType.Name])]
[Guid("6f0a5b0e-3a55-4c39-9d0f-6f3b8b7b7c11")]
public sealed class PiperPackage : AsyncPackage
{
    private const string PiperFileActive = "b1f3a1c5-7a0e-4f0b-8a43-0d5d3c1f7e22";
    private static readonly Guid Commands = new("d2c8e7a4-51b6-4d0a-9c1e-2b7f4a9e6d33");

    /// <summary>The debugger's engine for .NET (rather than .NET Framework) programs.</summary>
    private static readonly Guid CoreClrEngine = new("2E36F1D4-B23C-435D-AB41-18E608940038");

    private static readonly Guid OutputPane = new("a7d94c1b-0f3e-4e58-b6a2-93c5d8e1f044");

    protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
    {
        await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
        var menu = (IMenuCommandService?)await GetServiceAsync(typeof(IMenuCommandService));
        void Add(int id, Func<string, string, Task> command) => menu?.AddCommand(
            // Not "supported" here, so that Piper.vsct's rule goes on deciding when it's shown.
            new MenuCommand((_, _) => JoinableTaskFactory.RunAsync(() => ExecuteAsync(command)).FileAndForget("piper/command"), new CommandID(Commands, id)) { Supported = false });
        Add(0x0100, (piper, program) => RunInConsoleAsync(piper, "run", program));
        Add(0x0101, (piper, program) => RunInConsoleAsync(piper, "test", program));
        Add(0x0102, DebugAsync);
    }

    /// <summary>Saves the open files, then does <paramref name="command"/> with the tool and the active file's program.</summary>
    private async Task ExecuteAsync(Func<string, string, Task> command)
    {
        try
        {
            var service = await GetServiceAsync(typeof(DTE));
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            if (service is not DTE dte || dte.ActiveDocument?.FullName is not { } file || !file.EndsWith(".piper", StringComparison.OrdinalIgnoreCase))
                return;
            if (PiperTool.Find() is not { } piper)
            {
                ShowError(PiperTool.NotFound);
                return;
            }
            dte.Documents.SaveAll();
            await command(piper, PiperTool.ProgramOf(file));
        }
        catch (Exception exception) when (!ErrorHandler.IsCriticalException(exception))
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            ShowError(exception.Message);
        }
    }

    /// <summary>
    /// Runs <c>piper run</c> or <c>piper test</c> in a console that waits for a key at the end, so what it wrote can be
    /// read. The paths go in as variables, so nothing in them is read as part of cmd's command.
    /// </summary>
    private static Task RunInConsoleAsync(string piper, string subcommand, string program)
    {
        var start = new ProcessStartInfo("cmd.exe", $"/d /s /c \"title Piper: {subcommand} & \"%PIPER_TOOL%\" {subcommand} \"%PIPER_PROGRAM%\" & echo. & pause\"")
        {
            UseShellExecute = false,
            WorkingDirectory = FolderOf(program),
        };
        start.EnvironmentVariables["PIPER_TOOL"] = piper;
        start.EnvironmentVariables["PIPER_PROGRAM"] = program;
        Process.Start(start)?.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Builds the program with <c>piper build --exe</c>, into a folder of its own under the temporary one, and debugs it:
    /// its PDB maps to the .piper source, so breakpoints and stepping are in that.
    /// </summary>
    private async Task DebugAsync(string piper, string program)
    {
        var service = await GetServiceAsync(typeof(SVsShellDebugger));
        await JoinableTaskFactory.SwitchToMainThreadAsync();
        if (service is not IVsDebugger debugger)
            throw new InvalidOperationException("Visual Studio's debugger isn't available.");
        var mode = new DBGMODE[1];
        ErrorHandler.ThrowOnFailure(debugger.GetMode(mode));
        if ((mode[0] & ~DBGMODE.DBGMODE_EncMask) != DBGMODE.DBGMODE_Design)
        {
            ShowError("A program is being debugged already. Stop it first (Shift+F5).");
            return;
        }

        var name = Path.GetFileNameWithoutExtension(program);
        var folder = Path.Combine(Path.GetTempPath(), "piper-debug", $"{name}-{Hash(program)}");
        var (exitCode, output) = await BuildAsync(piper, PiperTool.Arguments(["build", program, "--exe", "-o", folder, "--name", name]), FolderOf(program));
        if (exitCode != 0)
        {
            await ShowOutputAsync(output);
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            ShowError($"{Path.GetFileName(program)} has errors, so it can't be debugged yet. The Output window's Piper pane lists them.");
            return;
        }

        await JoinableTaskFactory.SwitchToMainThreadAsync();
        var target = new VsDebugTargetInfo4
        {
            dlo = (uint)DEBUG_LAUNCH_OPERATION.DLO_CreateProcess,
            bstrExe = Path.Combine(folder, name + ".exe"),
            bstrCurDir = FolderOf(program),
            guidLaunchDebugEngine = CoreClrEngine,
            fSendToOutputWindow = false,
        };
        ((IVsDebugger4)debugger).LaunchDebugTargets4(1, [target], new VsDebugTargetProcessInfo[1]);
    }

    private static async Task<(int ExitCode, string Output)> BuildAsync(string piper, string arguments, string folder)
    {
        using var build = Process.Start(new ProcessStartInfo(piper, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = folder,
        });
        var output = build.StandardOutput.ReadToEndAsync();
        var errors = build.StandardError.ReadToEndAsync();
        await Task.WhenAll(output, errors);
        await Task.Run(build.WaitForExit);
        return (build.ExitCode, await errors + await output);
    }

    private async Task ShowOutputAsync(string text)
    {
        var service = await GetServiceAsync(typeof(SVsOutputWindow));
        await JoinableTaskFactory.SwitchToMainThreadAsync();
        if (service is not IVsOutputWindow window)
            return;
        var id = OutputPane;
        window.CreatePane(ref id, "Piper", 1, 1);
        if (ErrorHandler.Failed(window.GetPane(ref id, out var pane)))
            return;
        pane.Clear();
        pane.OutputStringThreadSafe(text);
        pane.Activate();
    }

    private void ShowError(string message)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        VsShellUtilities.ShowMessageBox(this, message, "Piper", OLEMSGICON.OLEMSGICON_WARNING, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
    }

    /// <summary>Where a program runs: beside it, as in VS Code.</summary>
    private static string FolderOf(string program) => Path.GetDirectoryName(program) ?? program;

    private static string Hash(string program)
    {
        using var sha = SHA256.Create();
        return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(program.ToLowerInvariant())).Take(6).Select(b => b.ToString("x2")));
    }
}
