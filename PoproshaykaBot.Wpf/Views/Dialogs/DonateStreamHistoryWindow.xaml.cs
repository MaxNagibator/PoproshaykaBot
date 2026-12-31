using System.Windows;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using PoproshaykaBot.Core.Donations;
using PoproshaykaBot.Wpf.Infrastructure;

namespace PoproshaykaBot.Wpf.Views.Dialogs;

internal sealed partial class DonateStreamHistoryWindow : EmbeddedBrowserWindow, IDisposable
{
    private readonly DonateStreamArchive _archive;
    private DonateStreamImport? _result;
    private CancellationTokenSource? _attempt;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _closed;

    internal static DonateStreamImport? Import(DonateStreamArchive archive, ILogger logger)
    {
        if (App.IsHeadless) return null;
        using var window = new DonateStreamHistoryWindow(archive, logger) { Owner = DialogOwner.Resolve() };
        window.ShowDialog();
        return window._result;
    }

    internal DonateStreamHistoryWindow(DonateStreamArchive archive, ILogger logger)
    {
        InitializeComponent();
        _archive = archive;
        _logger = logger;
        AttachBrowser(Browser);
        Dispatcher.ShutdownStarted += OnShutdown;
        Loaded += (_, _) => _ = InitializeAsync();
        Closing += (_, e) =>
        {
            if (_attempt is null) return;
            e.Cancel = true;
            _attempt.Cancel();
        };
        Closed += (_, _) => Dispose();
    }

    private void OnShutdown(object? sender, EventArgs e) => Dispose();

    private async void OnReadHistory(object sender, RoutedEventArgs e) => await ImportAsync();

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _attempt?.Cancel();
        Dispatcher.ShutdownStarted -= OnShutdown;
        _lifetime.Cancel();
        DetachBrowser();
        Browser.Dispose();
        _lifetime.Dispose();
    }

    private async Task InitializeAsync()
    {
        try
        {
            await InitializeBrowserAsync(Browser, DonateStreamCabinetReader.UserDataFolder, null, _logger, _lifetime.Token);
            var core = Browser.CoreWebView2;
            await DonateStreamCabinetReader.InstallAsync(core);
            if (_closed) return;
            core.NavigationStarting += (_, e) =>
            {
                if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                {
                    e.Cancel = true;
                    return;
                }

                Title = $"Donate.Stream – {uri.IdnHost}";
            };
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps) core.Navigate(uri.AbsoluteUri);
            };
            await ImportAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_closed) Status.Text = ex is WebView2RuntimeNotFoundException
                ? "Для входа в кабинет установите Microsoft Edge WebView2 Runtime."
                : "Не удалось открыть кабинет Donate.Stream. Закройте окно и повторите обновление.";
        }
    }

    private async Task ImportAsync()
    {
        if (_closed || _attempt is not null) return;
        using var attempt = new CancellationTokenSource();
        _attempt = attempt;
        ReadHistory.IsEnabled = false;
        try
        {
            var reader = new DonateStreamCabinetReader(Browser.CoreWebView2);
            _result = await reader.ImportAsync(_archive, null,
                page => Status.Text = $"Читается страница {page}. Если открыт экран входа, войдите в свой аккаунт.", attempt.Token);
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Status.Text = DonateStreamCabinetReader.DescribeFailure(ex);
        }
        finally
        {
            _attempt = null;
        }

        if (_closed) return;
        if (_result is not null) DialogResult = true;
        else if (attempt.IsCancellationRequested) await Dispatcher.InvokeAsync(Close);
        else ReadHistory.IsEnabled = true;
    }
}
