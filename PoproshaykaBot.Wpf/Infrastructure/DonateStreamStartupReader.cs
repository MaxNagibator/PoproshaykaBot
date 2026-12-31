using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using PoproshaykaBot.Core.Donations;

namespace PoproshaykaBot.Wpf.Infrastructure;

internal static class DonateStreamStartupReader
{
    public static async Task<DonateStreamImport> ReadAsync(nint parentWindow, DonateStreamArchive archive,
        string expectedAccount, ILogger logger, CancellationToken cancellationToken)
    {
        var controller = await OpenAsync(parentWindow, logger, cancellationToken);
        try
        {
            return await ReadHistoryAsync(controller, archive, expectedAccount, cancellationToken);
        }
        finally
        {
            controller.Close();
        }
    }

    internal static async Task<DonateStreamImport> ReadHistoryAsync(CoreWebView2Controller controller, DonateStreamArchive archive,
        string expectedAccount, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ConfigureHidden(controller);
        var browser = controller.CoreWebView2;
        await DonateStreamCabinetReader.InstallAsync(browser);
        return await new DonateStreamCabinetReader(browser).ImportAsync(archive, expectedAccount, null, cancellationToken);
    }

    internal static async Task<CoreWebView2Controller> OpenAsync(nint parentWindow, ILogger logger, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var environment = await WebView2EnvironmentFactory.CreateAsync(DonateStreamCabinetReader.UserDataFolder, logger, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return await environment.CreateCoreWebView2ControllerAsync(parentWindow);
    }

    internal static void ConfigureHidden(CoreWebView2Controller controller)
    {
        controller.IsVisible = false;
        var browser = controller.CoreWebView2;
        browser.IsMuted = true;
        browser.Settings.AreDefaultScriptDialogsEnabled = false;
        browser.NewWindowRequested += (_, e) => e.Handled = true;
        browser.DownloadStarting += (_, e) => { e.Cancel = true; e.Handled = true; };
        browser.PermissionRequested += (_, e) => { e.SavesInProfile = false; e.State = CoreWebView2PermissionState.Deny; };
        browser.BasicAuthenticationRequested += (_, e) => e.Cancel = true;
        browser.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        browser.NavigationStarting += (_, e) =>
        {
            if (!DonateStreamCabinetReader.IsFeedPage(e.Uri)) e.Cancel = true;
        };
    }
}
