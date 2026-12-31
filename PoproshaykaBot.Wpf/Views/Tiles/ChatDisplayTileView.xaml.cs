using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using PoproshaykaBot.Core.Chat.Display;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.ViewModels.Tiles;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;

namespace PoproshaykaBot.Wpf.Views.Tiles;

public partial class ChatDisplayTileView : UserControl, IView<ChatDisplayTileViewModel>
{
    private readonly CancellationTokenSource _lifetime = new();
    private WebViewThemeBackground _themeBackground;
    private WebViewThemeBackground _platformThemeBackground;
    private BrowserState _primaryBrowser = new();
    private BrowserState _secondaryBrowser = new();

    private bool _initialized;
    private bool _disposed;
    private bool _webViewRuntimeMissing;
    private ChatDisplayTileViewModel? _viewModel;

    public ChatDisplayTileView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;
        Dispatcher.ShutdownStarted += OnShutdownStarted;
        ThemeManager.Changed += OnThemeChanged;
        _themeBackground = WebViewThemeBackground.Attach(WebView);
        _platformThemeBackground = WebViewThemeBackground.Attach(PlatformWebView);
    }

    private ChatDisplayPaneViewModel? PaneFor(WebView2 browser) =>
        ReferenceEquals(browser, WebView) ? _viewModel?.PrimaryChat : _viewModel?.SecondaryChat;

    private BrowserState StateFor(WebView2 browser) => ReferenceEquals(browser, WebView) ? _primaryBrowser : _secondaryBrowser;

    private bool IsCurrentBrowser(WebView2 browser) => !_disposed
        && (ReferenceEquals(browser, WebView) || ReferenceEquals(browser, PlatformWebView));

    private WebView2? BrowserForCore(object? sender)
    {
        if (sender is not CoreWebView2 core)
        {
            return null;
        }

        return ReferenceEquals(core, WebView.CoreWebView2) ? WebView
            : ReferenceEquals(core, PlatformWebView.CoreWebView2) ? PlatformWebView : null;
    }

    private WebView2 BrowserForPane(ChatDisplayPaneViewModel pane) =>
        ReferenceEquals(pane, _viewModel?.PrimaryChat) ? WebView : PlatformWebView;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (!_initialized)
        {
            if (DataContext is not ChatDisplayTileViewModel viewModel)
            {
                return;
            }

            _initialized = true;
            _viewModel = viewModel;
            _viewModel.SetDarkTheme(ThemeManager.Current?.IsDark == true);
            _viewModel.OpenRequested += OnOpenRequested;
            _viewModel.ResetSessionRequested += OnResetSessionRequested;
            _viewModel.ResetPaneSessionRequested += OnResetPaneSessionRequested;
            _viewModel.ClutterScriptChanged += OnClutterScriptChanged;
            _viewModel.YouTubeModeChanged += OnYouTubeModeChanged;
        }

        if (IsVisible)
        {
            await Task.WhenAll(OpenChatAsync(WebView), OpenChatAsync(PlatformWebView));
        }
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_disposed || !IsLoaded || !_initialized || _viewModel is not { } viewModel)
        {
            return;
        }

        if (IsVisible)
        {
            ResumeAndOpenVisibleBrowsers();
            return;
        }

        if (!viewModel.IsLayoutEditing && !viewModel.IsModalDialogOpen)
        {
            _ = SuspendBrowsersAsync();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (!IsLoaded)
            {
                Release();
            }
        });
    }

    private void OnShutdownStarted(object? sender, EventArgs e)
    {
        Release();
    }

    private void OnThemeChanged(object? sender, ThemeDefinition theme)
    {
        _viewModel?.SetDarkTheme(theme.IsDark);
    }

    private void Release()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Loaded -= OnLoaded;
        Unloaded -= OnUnloaded;
        IsVisibleChanged -= OnIsVisibleChanged;
        Dispatcher.ShutdownStarted -= OnShutdownStarted;
        ThemeManager.Changed -= OnThemeChanged;
        _themeBackground.Detach();
        _platformThemeBackground.Detach();
        _lifetime.Cancel();

        if (_viewModel is not null)
        {
            _viewModel.OpenRequested -= OnOpenRequested;
            _viewModel.ResetSessionRequested -= OnResetSessionRequested;
            _viewModel.ResetPaneSessionRequested -= OnResetPaneSessionRequested;
            _viewModel.ClutterScriptChanged -= OnClutterScriptChanged;
            _viewModel.YouTubeModeChanged -= OnYouTubeModeChanged;
        }

        ReleaseBrowser(WebView, _primaryBrowser);
        ReleaseBrowser(PlatformWebView, _secondaryBrowser);
        _lifetime.Dispose();
    }

    private void ResumeAndOpenVisibleBrowsers()
    {
        foreach (var browser in new[] { WebView, PlatformWebView })
        {
            if (!IsCurrentBrowser(browser))
            {
                continue;
            }

            var state = StateFor(browser);
            if (browser.CoreWebView2 is { } core && (state.IsSuspended || core.IsSuspended))
            {
                core.Resume();
                state.IsSuspended = false;
            }

            if (state.Initialization is null || state.PendingOpen)
            {
                var reload = state.PendingReload;
                state.PendingOpen = false;
                state.PendingReload = false;
                _ = OpenChatAsync(browser, reload);
            }
        }
    }

    private async Task SuspendBrowsersAsync()
    {
        // IsVisibleChanged плитки приходит раньше, чем WebView2 скроет дочерний HWND.
        // До этого TrySuspendAsync получает ERROR_INVALID_STATE. После прохода WPF
        // ещё раз проверяем видимость на случай быстрого возврата к «Обзору».
        await Dispatcher.Yield(DispatcherPriority.Loaded);

        foreach (var browser in new[] { WebView, PlatformWebView })
        {
            if (!IsCurrentBrowser(browser) || IsVisible || browser.IsVisible || browser.CoreWebView2 is not { } core)
            {
                continue;
            }

            if (_viewModel is { IsLayoutEditing: true } or { IsModalDialogOpen: true })
            {
                return;
            }

            var state = StateFor(browser);
            // У созданного в фоне контроллера до первой навигации нет страницы чата.
            // Её открытие уже отложено до показа, а приостановка пустого HWND недоступна.
            if (state.Navigation.Target is null || state.IsSuspended)
            {
                continue;
            }

            await state.Lifetime.SuspendAsync(() => SuspendBrowserAsync(browser, core, state));
        }
    }

    private async Task SuspendBrowserAsync(WebView2 browser, CoreWebView2 core, BrowserState state)
    {
        try
        {
            var suspended = await core.TrySuspendAsync();
            if (!IsCurrentBrowser(browser) || !ReferenceEquals(browser.CoreWebView2, core))
            {
                return;
            }

            if (IsVisible)
            {
                core.Resume();
                state.IsSuspended = false;
            }
            else if (suspended)
            {
                state.IsSuspended = true;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _viewModel?.Logger.LogDebug(exception, "Не удалось приостановить WebView2 чата трансляции");
        }
    }

    private void ReleaseBrowser(WebView2 browser, BrowserState state)
    {
        if (browser.CoreWebView2 is { } core)
        {
            core.ProcessFailed -= OnProcessFailed;
            core.NavigationStarting -= OnNavigationStarting;
            core.NavigationCompleted -= OnNavigationCompleted;
            core.DOMContentLoaded -= OnChatDocumentLoaded;
            core.NewWindowRequested -= OnNewWindowRequested;
        }

        // HwndHost also disposes the browser at Dispatcher.ShutdownFinished if the dispatcher stops first.
        state.Lifetime.Release(browser.Dispose);
    }

    private bool DeferOpenIfHidden(BrowserState state, bool reload)
    {
        if (IsVisible)
        {
            return false;
        }

        state.PendingOpen = true;
        state.PendingReload |= reload;
        return true;
    }

    private async Task OpenChatAsync(WebView2 browser, bool reload = false)
    {
        if (!IsCurrentBrowser(browser) || App.IsHeadless || _viewModel is not { } viewModel || PaneFor(browser) is not { } pane)
        {
            return;
        }

        var state = StateFor(browser);
        if (!pane.IsShown)
        {
            state.OpenRequest++;
            state.PendingOpen = false;
            state.PendingReload = false;
            if (state.Initialization is not null || browser.CoreWebView2 is not null)
            {
                _ = ReplaceBrowser(browser);
            }

            return;
        }

        if (DeferOpenIfHidden(state, reload))
        {
            return;
        }

        var profile = pane.SelectedAccount?.BrowserProfile;
        var dataFolder = profile?.UserDataFolder ?? viewModel.GetDefaultUserDataFolder(pane);
        var session = (DataFolder: dataFolder, ProfileName: profile?.ProfileName);
        if (state.Session is { } active && active != session)
        {
            browser = ReplaceBrowser(browser);
            state = StateFor(browser);
        }

        state.Session = session;
        var request = ++state.OpenRequest;

        var uri = pane.ChannelUri;
        var isDarkTheme = viewModel.IsDarkTheme;
        Task? initialization = null;

        try
        {
            if (uri is null)
            {
                state.AppliedDarkTheme = null;
                if (state.Navigation.Target is not null)
                {
                    state.Navigation.Begin(null);
                    browser.CoreWebView2?.Navigate("about:blank");
                }

                return;
            }

            if (_webViewRuntimeMissing)
            {
                pane.ShowRuntimeMissingFallback();
                viewModel.UpdateWebViewActions();
                return;
            }

            initialization = state.Initialization ??= InitializeBrowserAsync(browser, pane, session, viewModel);
            await initialization;

            if (!IsCurrentBrowser(browser) || request != state.OpenRequest || browser.CoreWebView2 is not { } core)
            {
                return;
            }

            if (DeferOpenIfHidden(state, reload))
            {
                return;
            }

            if (state.IsSuspended || core.IsSuspended)
            {
                core.Resume();
                state.IsSuspended = false;
            }

            var themeMismatch = pane.AppliesPreferredColorScheme && state.AppliedDarkTheme != isDarkTheme;
            if (reload || themeMismatch || !state.Navigation.CanReuse(uri))
            {
                if (pane.AppliesPreferredColorScheme)
                {
                    state.AppliedDarkTheme = null;
                    core.Profile.PreferredColorScheme = isDarkTheme
                        ? CoreWebView2PreferredColorScheme.Dark
                        : CoreWebView2PreferredColorScheme.Light;
                    bool IsRequestCurrent() => IsCurrentBrowser(browser)
                        && request == state.OpenRequest
                        && ReferenceEquals(browser.CoreWebView2, core);
                    await SyncPlatformThemeCookiesAsync(core, pane.Platform, isDarkTheme, viewModel.Logger, IsRequestCurrent);
                    if (!IsRequestCurrent())
                    {
                        return;
                    }

                    await RegisterThemeScriptAsync(browser, viewModel, isDarkTheme);
                    if (!IsRequestCurrent())
                    {
                        return;
                    }

                    state.AppliedDarkTheme = isDarkTheme;
                }

                if (DeferOpenIfHidden(state, reload))
                {
                    return;
                }

                state.Navigation.Begin(uri);
                core.Navigate(uri.AbsoluteUri);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebView2RuntimeNotFoundException exception)
        {
            if (IsCurrentBrowser(browser) && !_webViewRuntimeMissing)
            {
                _webViewRuntimeMissing = true;
                viewModel.Logger.LogError(exception, "WebView2 Runtime не установлен");
            }

            if (IsCurrentBrowser(browser) && request == state.OpenRequest && pane.IsShown && pane.ChannelUri is not null)
            {
                pane.ShowRuntimeMissingFallback();
                viewModel.UpdateWebViewActions();
            }
        }
        catch (Exception exception)
        {
            if (!IsCurrentBrowser(browser))
            {
                return;
            }

            if (initialization is not { IsFaulted: true } || ReferenceEquals(state.Initialization, initialization))
            {
                if (initialization is { IsFaulted: true })
                {
                    state.Initialization = null;
                }

                state.Navigation.RequireRetry();
                viewModel.Logger.LogError(exception, "Не удалось открыть WebView2 для чата трансляции");
            }

            if (request == state.OpenRequest && uri is not null)
            {
                pane.ShowGenericFallback();
            }
        }
    }

    private WebView2 ReplaceBrowser(WebView2 browser)
    {
        var isPrimary = ReferenceEquals(browser, WebView);
        var oldState = StateFor(browser);
        var host = (Grid)browser.Parent;
        var replacement = new WebView2 { Style = browser.Style, Name = browser.Name };
        if (BindingOperations.GetBindingBase(browser, WebView2.ZoomFactorProperty) is { } zoomBinding)
        {
            BindingOperations.SetBinding(replacement, WebView2.ZoomFactorProperty, zoomBinding);
        }

        var index = host.Children.IndexOf(browser);
        host.Children.RemoveAt(index);
        UnregisterName(browser.Name);
        RegisterName(replacement.Name, replacement);
        if (isPrimary)
        {
            _themeBackground.Detach();
            _themeBackground = WebViewThemeBackground.Attach(replacement);
            WebView = replacement;
            _primaryBrowser = new();
        }
        else
        {
            _platformThemeBackground.Detach();
            _platformThemeBackground = WebViewThemeBackground.Attach(replacement);
            PlatformWebView = replacement;
            _secondaryBrowser = new();
        }

        ReleaseBrowser(browser, oldState);
        host.Children.Insert(index, replacement);
        return replacement;
    }

    private async Task InitializeBrowserAsync(
        WebView2 browser,
        ChatDisplayPaneViewModel pane,
        (string DataFolder, string? ProfileName) session,
        ChatDisplayTileViewModel viewModel)
    {
        var environment = await WebView2EnvironmentFactory.CreateAsync(session.DataFolder, viewModel.Logger, _lifetime.Token);
        if (!IsCurrentBrowser(browser))
        {
            return;
        }

        var options = session.ProfileName is null ? null : environment.CreateCoreWebView2ControllerOptions();
        if (options is not null)
        {
            options.ProfileName = session.ProfileName;
        }

        await browser.EnsureCoreWebView2Async(environment, options);
        if (!IsCurrentBrowser(browser))
        {
            return;
        }

        var core = browser.CoreWebView2;
        core.ProcessFailed += OnProcessFailed;
        core.NavigationStarting += OnNavigationStarting;
        core.NavigationCompleted += OnNavigationCompleted;
        core.DOMContentLoaded += OnChatDocumentLoaded;

        if (pane.SupportsClutterBlocking)
        {
            await RegisterClutterScriptAsync(browser, viewModel);
        }
        else
        {
            core.NewWindowRequested += OnNewWindowRequested;
        }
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

    private Task<bool> RegisterClutterScriptAsync(WebView2 browser, ChatDisplayTileViewModel viewModel) =>
        RegisterDocumentScriptAsync(
            browser,
            StateFor(browser).ClutterScript,
            viewModel.BuildHideClutterScript(),
            exception => viewModel.Logger.LogWarning(exception, "Не удалось применить блокираторы баннеров чата"));

    private void OnChatDocumentLoaded(object? sender, CoreWebView2DOMContentLoadedEventArgs e)
    {
        if (BrowserForCore(sender) is { } browser && _viewModel is { UsesYouTubeMode: false })
        {
            _ = ApplyYouTubeModeAsync(browser);
        }
    }

    private void OnYouTubeModeChanged()
    {
        _ = ApplyYouTubeModeAsync(WebView);
        _ = ApplyYouTubeModeAsync(PlatformWebView);
    }

    private async Task ApplyYouTubeModeAsync(WebView2 browser)
    {
        if (!IsCurrentBrowser(browser)
            || PaneFor(browser) is not { IsShown: true, Platform: StreamingPlatform.YouTube }
            || browser.CoreWebView2 is not { } core
            || _viewModel is not { } viewModel)
        {
            return;
        }

        try
        {
            await core.ExecuteScriptAsync(YouTubeChatModeScript.Build(viewModel.PreferredYouTubeMode));
        }
        catch (Exception exception)
        {
            if (IsCurrentBrowser(browser))
            {
                viewModel.Logger.LogDebug(exception, "Не удалось применить режим чата YouTube");
            }
        }
    }

    private Task<bool> RegisterThemeScriptAsync(WebView2 browser, ChatDisplayTileViewModel viewModel, bool isDarkTheme) =>
        RegisterDocumentScriptAsync(
            browser,
            StateFor(browser).ThemeScript,
            EmbeddedChatTheme.BuildThemeStyleScript(isDarkTheme),
            exception => viewModel.Logger.LogWarning(exception, "Не удалось применить скрипт темы чата"));

    private async Task<bool> RegisterDocumentScriptAsync(
        WebView2 browser,
        DocumentScriptSlot slot,
        string script,
        Action<Exception> onError)
    {
        if (!IsCurrentBrowser(browser) || browser.CoreWebView2 is not { } core)
        {
            return false;
        }

        var generation = ++slot.Generation;

        try
        {
            if (slot.ScriptId is not null)
            {
                core.RemoveScriptToExecuteOnDocumentCreated(slot.ScriptId);
                slot.ScriptId = null;
            }

            var scriptId = await core.AddScriptToExecuteOnDocumentCreatedAsync(script);

            if (!IsCurrentBrowser(browser) || !ReferenceEquals(core, browser.CoreWebView2))
            {
                return false;
            }

            if (generation != slot.Generation)
            {
                core.RemoveScriptToExecuteOnDocumentCreated(scriptId);
                return false;
            }

            slot.ScriptId = scriptId;
            return true;
        }
        catch (Exception exception)
        {
            onError(exception);
            return false;
        }
    }

    private static async Task SyncPlatformThemeCookiesAsync(
        CoreWebView2 core,
        StreamingPlatform platform,
        bool isDarkTheme,
        ILogger logger,
        Func<bool> isCurrent)
    {
        try
        {
            switch (platform)
            {
                case StreamingPlatform.Twitch:
                {
                    var cookie = core.CookieManager.CreateCookie(
                        EmbeddedChatTheme.TwitchThemeCookieName,
                        EmbeddedChatTheme.GetTwitchThemeCookieValue(isDarkTheme),
                        EmbeddedChatTheme.TwitchThemeCookieDomain,
                        "/");
                    cookie.IsSecure = true;
                    cookie.SameSite = CoreWebView2CookieSameSiteKind.Lax;
                    cookie.Expires = DateTime.UtcNow.AddYears(1);
                    core.CookieManager.AddOrUpdateCookie(cookie);
                    break;
                }
                case StreamingPlatform.YouTube:
                {
                    var cookies = await core.CookieManager.GetCookiesAsync(EmbeddedChatTheme.YouTubeCookieTargetUrl);
                    if (!isCurrent())
                    {
                        return;
                    }

                    var existing = cookies.FirstOrDefault(static item =>
                        string.Equals(item.Name, EmbeddedChatTheme.YouTubePrefCookieName, StringComparison.Ordinal));
                    var updatedValue = EmbeddedChatTheme.UpdateYouTubePrefCookieValue(existing?.Value, isDarkTheme);
                    var domain = string.IsNullOrWhiteSpace(existing?.Domain)
                        ? EmbeddedChatTheme.YouTubePrefCookieDomain
                        : existing.Domain;
                    var path = string.IsNullOrWhiteSpace(existing?.Path)
                        ? "/"
                        : existing.Path;
                    var cookie = core.CookieManager.CreateCookie(
                        EmbeddedChatTheme.YouTubePrefCookieName,
                        updatedValue,
                        domain,
                        path);
                    cookie.IsHttpOnly = existing?.IsHttpOnly ?? false;
                    cookie.IsSecure = existing?.IsSecure ?? true;
                    cookie.SameSite = existing?.SameSite ?? CoreWebView2CookieSameSiteKind.Lax;
                    if (existing is not null && !existing.IsSession && existing.Expires > DateTime.UtcNow)
                    {
                        cookie.Expires = existing.Expires;
                    }
                    else if (existing is null)
                    {
                        cookie.Expires = DateTime.UtcNow.AddYears(1);
                    }

                    core.CookieManager.AddOrUpdateCookie(cookie);
                    break;
                }
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Не удалось синхронизировать cookie темы чата для {Platform}", platform);
        }
    }

    private void OnClutterScriptChanged()
    {
        if (_viewModel is not { } viewModel)
        {
            return;
        }

        _ = UiAsync.RunGuardedAsync(
            () => ReapplyClutterScriptAsync(viewModel),
            exception => viewModel.Logger.LogWarning(exception, "Не удалось перезагрузить чат после смены блокираторов баннеров"));
    }

    private async Task ReapplyClutterScriptAsync(ChatDisplayTileViewModel viewModel)
    {
        if (_disposed)
        {
            return;
        }

        foreach (var browser in new[] { WebView, PlatformWebView })
        {
            if (PaneFor(browser) is not { IsShown: true, SupportsClutterBlocking: true } || browser.CoreWebView2 is null)
            {
                continue;
            }

            if (!await RegisterClutterScriptAsync(browser, viewModel) || _disposed)
            {
                return;
            }

            await RefreshPaneAfterSettingsChangeAsync(browser);
        }
    }

    private void OnOpenRequested(ChatDisplayPaneViewModel pane, bool reload)
    {
        _ = OpenChatAsync(BrowserForPane(pane), reload);
    }

    private void OnResetSessionRequested()
    {
        if (_viewModel is not { } viewModel)
        {
            return;
        }

        var pane = viewModel.PrimaryChat.IsShown ? viewModel.PrimaryChat : viewModel.SecondaryChat;
        if (!pane.IsShown)
        {
            return;
        }

        if (pane.SelectedAccount is { Id.Length: > 0, BrowserProfile: not null } selectedAccount)
        {
            OnResetPaneSessionRequested(pane, selectedAccount.Id, selectedAccount.Label);
            return;
        }

        var browser = BrowserForPane(pane);
        if (browser.CoreWebView2?.Profile is not { } profile)
        {
            return;
        }

        var confirmed = StyledMessageBox.Show(
            $"Это завершит вход в чате {pane.DisplayName} и очистит куки профиля «{pane.SelectedAccount?.Label}». Продолжить?",
            $"Сброс сессии {pane.DisplayName}",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning) == MessageBoxResult.Yes;

        if (!confirmed || !IsCurrentBrowser(browser))
        {
            return;
        }

        _ = UiAsync.RunGuardedAsync(
            () => ClearSessionAsync(browser, profile),
            exception => viewModel.Logger.LogError(exception, "Не удалось очистить данные сессии WebView2"));
    }

    private void OnResetPaneSessionRequested(ChatDisplayPaneViewModel pane, string accountId, string accountLabel)
    {
        var browser = BrowserForPane(pane);
        if (_viewModel is not { } viewModel || !pane.IsShown)
        {
            return;
        }

        var targetPlatform = pane.Platform;
        var platformDisplayName = pane.DisplayName;
        var confirmed = StyledMessageBox.Show(
            $"Это завершит веб-сессию {platformDisplayName} и очистит куки профиля «{accountLabel}». Продолжить?",
            $"Сброс веб-сессии {platformDisplayName}",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning) == MessageBoxResult.Yes;

        if (!confirmed || !IsCurrentBrowser(browser))
        {
            return;
        }

        var profile = browser.CoreWebView2?.Profile;
        var browserProfile = pane.SelectedAccount?.BrowserProfile;
        _ = UiAsync.RunGuardedAsync(
            () => ClearPaneSessionAsync(browser, profile, browserProfile, viewModel, pane, targetPlatform, platformDisplayName, accountId),
            exception =>
            {
                viewModel.Logger.LogError(exception, "Не удалось очистить веб-сессию {Platform} WebView2", platformDisplayName);
                pane.StatusNotice = $"Не удалось очистить куки веб-сессии {platformDisplayName}. Попробуйте позже.";
            });
    }

    private async Task ClearPaneSessionAsync(
        WebView2 browser,
        CoreWebView2Profile? profile,
        PlatformChatBrowserProfile? browserProfile,
        ChatDisplayTileViewModel viewModel,
        ChatDisplayPaneViewModel pane,
        StreamingPlatform targetPlatform,
        string platformDisplayName,
        string accountId)
    {
        if (profile is null && browserProfile is not null && IsCurrentBrowser(browser))
        {
            var state = StateFor(browser);
            var targetSession = (DataFolder: browserProfile.UserDataFolder, ProfileName: (string?)browserProfile.ProfileName);
            if (state.Session is { } active && active != targetSession)
            {
                browser = ReplaceBrowser(browser);
                state = StateFor(browser);
            }

            state.Session = targetSession;
            var init = state.Initialization ??= InitializeBrowserAsync(browser, pane, targetSession, viewModel);
            await init;

            if (!IsCurrentBrowser(browser))
            {
                return;
            }

            profile = browser.CoreWebView2?.Profile;
        }

        if (profile is null)
        {
            viewModel.Logger.LogWarning("Профиль WebView2 для аккаунта {Platform} {AccountId} недоступен для очистки", platformDisplayName, accountId);
            pane.StatusNotice = $"Не удалось очистить веб-сессию {platformDisplayName}: браузер недоступен.";
            return;
        }

        await profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.AllSite);
        profile.Delete();

        if (_disposed)
        {
            return;
        }

        viewModel.CompletePaneSessionReset(pane, targetPlatform, accountId);
    }

    private async Task ClearSessionAsync(WebView2 browser, CoreWebView2Profile profile)
    {
        if (!IsCurrentBrowser(browser))
        {
            return;
        }

        await profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.AllSite);

        if (!IsCurrentBrowser(browser))
        {
            return;
        }

        await RefreshPaneAfterSettingsChangeAsync(browser);
    }

    private Task RefreshPaneAfterSettingsChangeAsync(WebView2 browser)
    {
        StateFor(browser).Navigation.RequireRetry();
        return OpenChatAsync(browser, reload: true);
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (BrowserForCore(sender) is { } browser)
        {
            StateFor(browser).Navigation.Started(e.Uri, e.NavigationId, e.IsRedirected);
        }
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        if (BrowserForCore(sender) is not { } browser)
        {
            return;
        }

        _viewModel?.Logger.LogError("WebView2 процесс упал: {Reason}", e.ProcessFailedKind);

        var navigation = StateFor(browser).Navigation;
        navigation.RequireRetry();
        if (PaneFor(browser) is not { IsShown: true, ChannelUri: not null } pane)
        {
            return;
        }

        if (!navigation.TryRecover())
        {
            pane.ShowGenericFallback();
            return;
        }

        _ = Dispatcher.BeginInvoke(() =>
        {
            if (IsCurrentBrowser(browser) && pane.IsShown)
            {
                _ = OpenChatAsync(browser, reload: true);
            }
        });
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        var success = e.IsSuccess && e.HttpStatusCode < 400;
        if (BrowserForCore(sender) is not { } browser
            || !StateFor(browser).Navigation.TryComplete(e.NavigationId, success)
            || e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled
            || PaneFor(browser) is not { IsShown: true, ChannelUri: not null } pane)
        {
            return;
        }

        if (success)
        {
            pane.HasFallback = false;
            return;
        }

        _viewModel?.Logger.LogWarning("Чат {Platform} не загрузился: status={HttpStatusCode}, error={WebErrorStatus}",
            pane.Platform, e.HttpStatusCode, e.WebErrorStatus);
        pane.ShowGenericFallback();
    }

    private sealed class DocumentScriptSlot
    {
        public string? ScriptId { get; set; }
        public int Generation { get; set; }
    }

    private sealed class BrowserState
    {
        public ChatBrowserLifetime Lifetime { get; } = new();
        public (string DataFolder, string? ProfileName)? Session { get; set; }
        public int OpenRequest { get; set; }
        public Task? Initialization { get; set; }
        public bool IsSuspended { get; set; }
        public bool PendingOpen { get; set; }
        public bool PendingReload { get; set; }
        public DocumentScriptSlot ClutterScript { get; } = new();
        public DocumentScriptSlot ThemeScript { get; } = new();
        public bool? AppliedDarkTheme { get; set; }
        public ChatBrowserNavigation Navigation { get; } = new();
    }
}
