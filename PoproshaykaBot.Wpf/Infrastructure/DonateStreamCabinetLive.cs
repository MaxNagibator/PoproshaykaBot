using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using PoproshaykaBot.Core.Donations;
using System.IO;
using System.Text.Json;

namespace PoproshaykaBot.Wpf.Infrastructure;

internal static class DonateStreamCabinetLive
{
    public static async Task ListenAsync(nint parent, ILogger logger, string account, Action<string?> connected,
        Action<DonateStreamHistoryEntry> received, CancellationToken cancellationToken)
    {
        var controller = await DonateStreamStartupReader.OpenAsync(parent, logger, cancellationToken);
        try
        {
            DonateStreamStartupReader.ConfigureHidden(controller);
            await ObserveAsync(controller.CoreWebView2, account, connected, received, cancellationToken);
        }
        finally { controller.Close(); }
    }

    internal static async Task ObserveAsync(CoreWebView2 browser, string account, Action<string?> connected,
        Action<DonateStreamHistoryEntry> received, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await DonateStreamCabinetReader.InstallAsync(browser);
        var run = Guid.NewGuid().ToString("N");
        var url = DonateStreamCabinetReader.LiveUrl(run);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var navigating = false;
        void OnNavigation(object? sender, CoreWebView2NavigationStartingEventArgs e)
        {
            if (!navigating && string.Equals(e.Uri, url, StringComparison.Ordinal)) { navigating = true; return; }
            e.Cancel = true;
            ended.TrySetResult(new CabinetReadException("Войдите в Donate.Stream, чтобы возобновить приём."));
        }
        void OnFailure(object? sender, CoreWebView2ProcessFailedEventArgs e) => ended.TrySetResult(new IOException());
        void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (ended.Task.IsCompleted || cancellationToken.IsCancellationRequested || !string.Equals(e.Source, url, StringComparison.Ordinal)) return;
            try
            {
                using var json = JsonDocument.Parse(e.WebMessageAsJson);
                var root = json.RootElement;
                if (root.GetProperty("run").GetString() != run) return;
                if (root.TryGetProperty("error", out var error))
                {
                    ended.TrySetResult(error.GetString() is "access" or "schema" or "request"
                        ? new CabinetReadException(DonateStreamCabinetReader.ErrorMessage(error.GetString())) : new IOException());
                }
                else if (root.TryGetProperty("ready", out var available) && available.GetBoolean())
                {
                    if (root.GetProperty("owner").GetString() is not { Length: > 0 } owner || DonateStreamArchive.AccountKey(owner) != account)
                        ended.TrySetResult(new DonateStreamAccountMismatchException());
                    else if (ready.TrySetResult()) connected(DonateStreamCabinetReader.ReadDisplayName(root));
                }
                else if (ready.Task.IsCompletedSuccessfully && root.TryGetProperty("entry", out var entry))
                    received(DonateStreamHistoryPage.ReadEntry(entry));
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or InvalidDataException)
            { ended.TrySetResult(new CabinetReadException(DonateStreamCabinetReader.ErrorMessage("schema"))); }
        }
        browser.WebMessageReceived += OnMessage;
        browser.NavigationStarting += OnNavigation;
        browser.ProcessFailed += OnFailure;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            browser.Navigate(url);
            await Task.WhenAny(ready.Task, ended.Task).WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            throw await ended.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            browser.WebMessageReceived -= OnMessage;
            browser.NavigationStarting -= OnNavigation;
            browser.ProcessFailed -= OnFailure;
        }
    }
}
