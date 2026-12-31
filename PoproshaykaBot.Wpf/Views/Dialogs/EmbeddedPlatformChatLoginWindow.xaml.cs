using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.ViewModels.Dialogs;
using System.ComponentModel;
using System.Windows;

namespace PoproshaykaBot.Wpf.Views.Dialogs;

public partial class EmbeddedPlatformChatLoginWindow : EmbeddedBrowserWindow
{
    private readonly EmbeddedPlatformChatLoginDialogViewModel _viewModel;
    private readonly CancellationTokenSource _lifetime = new();

    private bool _initialized;
    private bool _tornDown;

    public EmbeddedPlatformChatLoginWindow(EmbeddedPlatformChatLoginDialogViewModel viewModel)
    {
        InitializeComponent();

        _viewModel = viewModel;
        DataContext = viewModel;

        _viewModel.CloseRequested += OnCloseRequested;

        Loaded += OnLoaded;
        Closing += OnClosing;
        Closed += OnClosed;
        Dispatcher.ShutdownStarted += OnShutdownStarted;
        AttachBrowser(WebView);
    }

    private static void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        if (sender is not CoreWebView2 core)
        {
            return;
        }

        e.Handled = true;
        if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            core.Navigate(uri.AbsoluteUri);
        }
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (sender is CoreWebView2 core)
        {
            _ = RefreshSignedInStateAsync(core);
        }
    }

    private void OnSourceChanged(object? sender, CoreWebView2SourceChangedEventArgs e)
    {
        if (sender is CoreWebView2 core)
        {
            _ = RefreshSignedInStateAsync(core);
        }
    }

    private int _cookieCheckVersion;

    private async Task RefreshSignedInStateAsync(CoreWebView2 core)
    {
        if (_tornDown || !ReferenceEquals(core, WebView.CoreWebView2))
        {
            return;
        }

        var checkVersion = ++_cookieCheckVersion;
        var descriptor = _viewModel.Descriptor;
        try
        {
            if (!IsAllowedPlatformPage(core.Source, descriptor.AllowedHosts))
            {
                _viewModel.SetSignedIn(false);
                return;
            }

            var cookies = await core.CookieManager.GetCookiesAsync(descriptor.CookieTargetUrl);
            if (_tornDown || !ReferenceEquals(core, WebView.CoreWebView2) || checkVersion != _cookieCheckVersion)
            {
                return;
            }

            var authCookies = descriptor.AuthCookieNames;
            var signedIn = cookies.Any(cookie =>
                authCookies.Contains(cookie.Name, StringComparer.Ordinal)
                && !string.IsNullOrWhiteSpace(cookie.Value));

            _viewModel.SetSignedIn(signedIn);
        }
        catch (Exception exception)
        {
            if (_viewModel.Logger.IsEnabled(LogLevel.Debug))
            {
                _viewModel.Logger.LogDebug(exception, "Не удалось проверить состояние входа веб-чата {Platform} в WebView2", descriptor.PlatformDisplayName);
            }
        }
    }

    private static bool IsAllowedPlatformPage(string? url, IReadOnlyList<string> allowedHosts)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        foreach (var host in allowedHosts)
        {
            if (uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith("." + host, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_initialized || _tornDown)
        {
            return;
        }

        _initialized = true;

        if (!await TryInitializeWebViewAsync() || _tornDown || WebView.CoreWebView2 is null)
        {
            return;
        }

        _viewModel.SetBrowserReady();
        WebView.CoreWebView2.Navigate(_viewModel.StartUrl);
    }

    private async Task<bool> TryInitializeWebViewAsync()
    {
        var descriptor = _viewModel.Descriptor;
        try
        {
            await InitializeBrowserAsync(WebView, descriptor.UserDataFolder, _viewModel.BrowserProfileName, _viewModel.Logger, _lifetime.Token);
            WebView.CoreWebView2.NewWindowRequested += OnNewWindowRequested;
            WebView.CoreWebView2.NavigationCompleted += OnNavigationCompleted;
            WebView.CoreWebView2.SourceChanged += OnSourceChanged;

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (WebView2RuntimeNotFoundException exception)
        {
            _viewModel.Logger.LogWarning(exception, "WebView2 Runtime не найден при открытии встроенного входа {Platform}", descriptor.PlatformDisplayName);
            _viewModel.ShowRuntimeMissing();

            return false;
        }
        catch (Exception exception)
        {
            _viewModel.Logger.LogError(exception, "Ошибка инициализации WebView2 для встроенного входа {Platform}", descriptor.PlatformDisplayName);
            _viewModel.ShowInitializationFailure();

            return false;
        }
    }

    private void OnCloseRequested(object? sender, EventArgs e)
    {
        if (_tornDown)
        {
            return;
        }

        Close();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        _viewModel.Cancel();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        TearDown();
    }

    private void OnShutdownStarted(object? sender, EventArgs e)
    {
        TearDown();
    }

    private void TearDown()
    {
        if (_tornDown)
        {
            return;
        }

        _tornDown = true;

        Dispatcher.ShutdownStarted -= OnShutdownStarted;
        Loaded -= OnLoaded;
        Closing -= OnClosing;
        Closed -= OnClosed;
        _viewModel.CloseRequested -= OnCloseRequested;

        DetachBrowser();
        _lifetime.Cancel();

        var shouldDeleteProfile = !_viewModel.ShouldKeepBrowserProfile;
        var userDataFolder = _viewModel.Descriptor.UserDataFolder;
        var profileName = _viewModel.BrowserProfileName;

        if (WebView.CoreWebView2 is { } core)
        {
            core.NewWindowRequested -= OnNewWindowRequested;
            core.NavigationCompleted -= OnNavigationCompleted;
            core.SourceChanged -= OnSourceChanged;
            if (shouldDeleteProfile)
            {
                core.Profile.Delete();
            }
        }

        WebView.Dispose();
        if (shouldDeleteProfile)
        {
            WebView2EnvironmentFactory.TryDeleteProfileDirectory(userDataFolder, profileName, _viewModel.Logger);
        }

        _lifetime.Dispose();
    }
}
