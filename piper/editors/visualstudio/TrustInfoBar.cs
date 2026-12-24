#pragma warning disable VSSDK007 // Nothing waits for the bar, or for a click on it: the language server's messages mustn't be held up by either.
using System;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace Piper.VisualStudio;

/// <summary>The bar across the top of Visual Studio that offers to trust a program's folder.</summary>
internal sealed class TrustInfoBar : IVsInfoBarUIEvents
{
    private readonly Func<Task> _trust;
    private uint _cookie;

    private TrustInfoBar(Func<Task> trust) => _trust = trust;

    public static void Show(string folder, Func<Task> trust) =>
        ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
        {
            var shellService = await AsyncServiceProvider.GlobalProvider.GetServiceAsync(typeof(SVsShell));
            var factoryService = await AsyncServiceProvider.GlobalProvider.GetServiceAsync(typeof(SVsInfoBarUIFactory));
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (shellService is not IVsShell shell || factoryService is not IVsInfoBarUIFactory factory ||
                shell.GetProperty((int)__VSSPROPID7.VSSPROPID_MainWindowInfoBarHost, out var property) != 0 || property is not IVsInfoBarHost host)
                return;
            var bar = factory.CreateInfoBar(new InfoBarModel(
                $"Piper left out plugins, packages or assemblies that the piper.json in {folder} lists, as loading them can run code. Trust the folder only if you trust who wrote it.",
                [new InfoBarButton("Trust this folder")],
                KnownMonikers.StatusSecurityWarning));
            var events = new TrustInfoBar(trust);
            bar.Advise(events, out events._cookie);
            host.AddInfoBar(bar);
        }).FileAndForget("piper/trust");

    public void OnActionItemClicked(IVsInfoBarUIElement infoBarUIElement, IVsInfoBarActionItem actionItem)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        infoBarUIElement.Close();
        ThreadHelper.JoinableTaskFactory.RunAsync(_trust).FileAndForget("piper/trust");
    }

    public void OnClosed(IVsInfoBarUIElement infoBarUIElement)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        infoBarUIElement.Unadvise(_cookie);
    }
}
