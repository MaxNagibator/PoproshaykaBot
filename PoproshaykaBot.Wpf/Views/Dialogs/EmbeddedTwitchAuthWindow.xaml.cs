using Microsoft.Web.WebView2.Core;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.ViewModels.Dialogs;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Windows;

namespace PoproshaykaBot.Wpf.Views.Dialogs;

public partial class EmbeddedTwitchAuthWindow : EmbeddedBrowserWindow
{
    private readonly IEmbeddedOAuthWindowViewModel _viewModel;
    private readonly CancellationTokenSource _lifetime = new();

    private bool _initialized;
    private bool _tornDown;

    public EmbeddedTwitchAuthWindow(IEmbeddedOAuthWindowViewModel viewModel)
    {
        InitializeComponent();

        _viewModel = viewModel;
        DataContext = viewModel;

        _viewModel.NavigateRequested += OnNavigateRequested;
        _viewModel.CloseRequested += OnCloseRequested;

        Loaded += OnLoaded;
        Closing += OnClosing;
        Closed += OnClosed;
        Dispatcher.ShutdownStarted += OnShutdownStarted;
        AttachBrowser(WebView);
    }

    internal static bool TryResolveNewWindowNavigationUri(string? rawUri, [NotNullWhen(true)] out string? targetUri)
    {
        if (Uri.TryCreate(rawUri, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            targetUri = uri.AbsoluteUri;
            return true;
        }

        targetUri = null;
        return false;
    }

    private static void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        if (sender is not CoreWebView2 core)
        {
            return;
        }

        e.Handled = true;
        if (TryResolveNewWindowNavigationUri(e.Uri, out var targetUri))
        {
            core.Navigate(targetUri);
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_initialized || _tornDown)
        {
            return;
        }

        _initialized = true;

        if (_viewModel is EmbeddedYouTubeAuthDialogViewModel { BrowserProfiles.Count: > 0 } youtube)
        {
            WebView.SetCurrentValue(VisibilityProperty, Visibility.Collapsed);
            YouTubeProfilePicker.Content = youtube;
            YouTubeProfilePicker.Visibility = Visibility.Visible;
            try
            {
                await youtube.WaitForBrowserProfileAsync(_lifetime.Token);
            }
            catch (OperationCanceledException) when (_tornDown)
            {
                return;
            }

            if (_tornDown)
            {
                return;
            }

            YouTubeProfilePicker.Visibility = Visibility.Collapsed;
            WebView.SetCurrentValue(VisibilityProperty, Visibility.Visible);
        }

        if (!await TryInitializeWebViewAsync())
        {
            return;
        }

        await _viewModel.RunFlowAsync();
    }

    private async Task<bool> TryInitializeWebViewAsync()
    {
        try
        {
            await InitializeBrowserAsync(WebView, _viewModel.UserDataFolder, _viewModel.BrowserProfileName, _viewModel.Logger, _lifetime.Token);
            WebView.CoreWebView2.NewWindowRequested += OnNewWindowRequested;

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (WebView2RuntimeNotFoundException exception)
        {
            _viewModel.Logger.EmbeddedAuthRuntimeMissing(exception);
            _viewModel.ShowRuntimeMissing();

            return false;
        }
        catch (Exception exception)
        {
            _viewModel.Logger.EmbeddedAuthWebViewFailed(exception);
            _viewModel.ShowInitializationFailure();

            return false;
        }
    }

    private void OnNavigateRequested(string authUrl)
    {
        if (_tornDown || WebView.CoreWebView2 is null)
        {
            return;
        }

        WebView.CoreWebView2.Navigate(authUrl);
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

        _viewModel.NavigateRequested -= OnNavigateRequested;
        _viewModel.CloseRequested -= OnCloseRequested;

        DetachBrowser();
        _lifetime.Cancel();

        var shouldDeleteProfile = !_viewModel.ShouldKeepBrowserProfile;
        var userDataFolder = _viewModel.UserDataFolder;
        var profileName = _viewModel.BrowserProfileName;

        if (WebView.CoreWebView2 is { } core)
        {
            core.NewWindowRequested -= OnNewWindowRequested;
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
