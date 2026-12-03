using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Twitch.Auth;
using PoproshaykaBot.Core.YouTube.Auth;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.Infrastructure;
using System.Net.Http;

namespace PoproshaykaBot.Wpf.ViewModels.Dialogs;

public sealed partial class EmbeddedYouTubeAuthDialogViewModel : ObservableObject, IEmbeddedOAuthWindowViewModel, IDisposable
{
    private const string WebView2RuntimeDownloadUrl = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";

    private readonly IYouTubeOAuthService _oauthService;
    private readonly IShellLauncher _shellLauncher;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly ILogger<EmbeddedYouTubeAuthDialogViewModel> _logger;

    private EmbeddedYouTubeAuthRequest? _request;
    private CancellationTokenSource? _flowCts;
    private TaskCompletionSource? _profileChoice;
    private string? _expectedAccountId;
    private bool _reuseBrowserProfile;
    private bool _statusSubscribed;
    private bool _finished;
    private bool _disposed;

    [ObservableProperty]
    private string _title = "Авторизация в YouTube";

    [ObservableProperty]
    private string _statusMessage = "Готовим встроенный браузер...";

    [ObservableProperty]
    private StatusSeverity _statusSeverity = StatusSeverity.Info;

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    private string _errorHeading = string.Empty;

    [ObservableProperty]
    private string _errorDescription = string.Empty;

    [ObservableProperty]
    private bool _canDownloadRuntime;

    [ObservableProperty]
    private bool _canSwitchToBrowser;

    [ObservableProperty]
    private string _closeButtonText = "Отмена";

    [ObservableProperty]
    private BrowserProfileChoice? _selectedBrowserProfile;

    public EmbeddedYouTubeAuthDialogViewModel(
        IYouTubeOAuthService oauthService,
        IShellLauncher shellLauncher,
        IUiDispatcher uiDispatcher,
        ILogger<EmbeddedYouTubeAuthDialogViewModel> logger)
    {
        _oauthService = oauthService;
        _shellLauncher = shellLauncher;
        _uiDispatcher = uiDispatcher;
        _logger = logger;
    }

    public event Action<string>? NavigateRequested;

    public event EventHandler? CloseRequested;

    public EmbeddedYouTubeAuthResult Result { get; private set; } =
        EmbeddedYouTubeAuthResult.Canceled("Авторизация отменена");

    public ILogger Logger => _logger;

    public string UserDataFolder => WebView2UserDataFolders.ResolveYouTubeAccounts();

    public string BrowserProfileName { get; private set; } = string.Empty;

    public bool ShouldKeepBrowserProfile => _reuseBrowserProfile || Result.Outcome == EmbeddedYouTubeAuthOutcome.Completed;

    public IReadOnlyList<BrowserProfileChoice> BrowserProfiles { get; private set; } = [];

    public void Configure(EmbeddedYouTubeAuthRequest request, IReadOnlyList<BrowserProfileChoice>? availableProfiles = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        _request = request;
        _expectedAccountId = request.AccountId;
        _reuseBrowserProfile = Guid.TryParseExact(request.BrowserProfileName, "N", out var profileId);
        BrowserProfileName = _reuseBrowserProfile ? profileId.ToString("N") : Guid.NewGuid().ToString("N");
        if (!_reuseBrowserProfile && availableProfiles is { Count: > 0 })
        {
            BrowserProfiles = [new(null, "Новый профиль"), .. availableProfiles];
            SelectedBrowserProfile = BrowserProfiles[0];
            _profileChoice = new(TaskCreationOptions.RunContinuationsAsynchronously);
            StatusMessage = string.Empty;
        }

        Title = request.IsCombined
            ? "Авторизация в YouTube"
            : request.Role == PlatformAuthRole.Broadcaster
                ? "Авторизация стримера в YouTube"
                : "Авторизация бота в YouTube";
    }

    internal Task WaitForBrowserProfileAsync(CancellationToken ct) =>
        _profileChoice?.Task.WaitAsync(ct) ?? Task.CompletedTask;

    [RelayCommand]
    private void ContinueWithBrowserProfile()
    {
        if (_profileChoice is not { Task.IsCompleted: false } choice
            || SelectedBrowserProfile is not { } selected || !BrowserProfiles.Contains(selected))
        {
            return;
        }

        if (Guid.TryParseExact(selected.Name, "N", out var profileId))
        {
            BrowserProfileName = profileId.ToString("N");
            _reuseBrowserProfile = true;
            _expectedAccountId ??= selected.AccountId;
        }

        StatusMessage = "Открываем встроенный браузер...";
        choice.SetResult();
    }

    public sealed record BrowserProfileChoice(string? Name, string Label, string? AccountId = null);

    public async Task RunFlowAsync()
    {
        if (_request is not { } request || _finished || _disposed)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _flowCts = cts;

        SubscribeStatus();
        SetStatus("Открываем страницу входа Google...", StatusSeverity.Info);

        try
        {
            var flow = await _oauthService.StartOAuthFlowToDraftAsync(
                request.Role,
                request.ClientId,
                request.ClientSecret,
                request.Scopes,
                RaiseNavigate,
                cts.Token);

            if (!string.IsNullOrWhiteSpace(_expectedAccountId)
                && !string.Equals(flow.ChannelId, _expectedAccountId, StringComparison.Ordinal))
            {
                var message = "Выбран другой канал YouTube. Повторите вход с нужным аккаунтом.";
                _logger.LogWarning("Встроенная авторизация YouTube вернула другой канал для роли {Role}", request.Role);
                Result = EmbeddedYouTubeAuthResult.Failed(message);
                ShowError("Выбран другой канал", message, offerRuntimeDownload: false, offerSwitchToBrowser: false);
                return;
            }

            Finish(EmbeddedYouTubeAuthResult.Completed(flow with { BrowserProfileName = BrowserProfileName }));
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Finish(EmbeddedYouTubeAuthResult.Canceled("Авторизация отменена"));
        }
        catch (Exception exception)
        {
            _logger.EmbeddedAuthFlowFailed(exception, request.Role);

            var message = SafeMessage(exception);
            Result = EmbeddedYouTubeAuthResult.Failed(message);
            ShowError("Не удалось авторизоваться", message, false);
        }
        finally
        {
            UnsubscribeStatus();

            if (ReferenceEquals(_flowCts, cts))
            {
                _flowCts = null;
            }

            cts.Dispose();
        }
    }

    public void ShowRuntimeMissing()
    {
        Result = EmbeddedYouTubeAuthResult.Unavailable(
            "Требуется Microsoft Edge WebView2 Runtime – включите вход через системный браузер.");

        ShowError("Требуется Microsoft Edge WebView2 Runtime",
            "Без него встроенный вход недоступен. Установите его или откройте вход в системном браузере.",
            offerRuntimeDownload: true,
            offerSwitchToBrowser: true);
    }

    public void ShowInitializationFailure()
    {
        Result = EmbeddedYouTubeAuthResult.Unavailable(
            "Встроенный браузер не запустился – включите вход через системный браузер.");

        ShowError("Не удалось открыть встроенный браузер",
            "Откройте вход в системном браузере. Подробности – в логах.",
            offerRuntimeDownload: false,
            offerSwitchToBrowser: true);
    }

    public void Cancel()
    {
        if (_flowCts is not { IsCancellationRequested: false } cts)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        UnsubscribeStatus();

        if (_flowCts is { } cts)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    [RelayCommand]
    private void CloseDialog()
    {
        Cancel();
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void SwitchToBrowser()
    {
        Finish(EmbeddedYouTubeAuthResult.SwitchToBrowser(
            "Открываем вход в Google через системный браузер..."));
    }

    [RelayCommand]
    private void DownloadRuntime()
    {
        if (_shellLauncher.Open(WebView2RuntimeDownloadUrl))
        {
            return;
        }

        SetStatus("Не удалось открыть ссылку на WebView2 Runtime.", StatusSeverity.Error);
    }

    private void RaiseNavigate(string authUrl)
    {
        _uiDispatcher.Invoke(() =>
        {
            if (_disposed)
            {
                return;
            }

            NavigateRequested?.Invoke(authUrl);
        });
    }

    private void Finish(EmbeddedYouTubeAuthResult result)
    {
        if (_finished)
        {
            return;
        }

        _finished = true;
        Result = result;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private void ShowError(string heading, string description, bool offerRuntimeDownload, bool offerSwitchToBrowser = false)
    {
        HasError = true;
        ErrorHeading = heading;
        ErrorDescription = description;
        CanDownloadRuntime = offerRuntimeDownload;
        CanSwitchToBrowser = offerSwitchToBrowser;
        CloseButtonText = "Закрыть";

        SetStatus(string.Empty, StatusSeverity.None);
    }

    private void SetStatus(string message, StatusSeverity severity)
    {
        StatusMessage = message;
        StatusSeverity = severity;
    }

    private void OnOAuthStatusChanged(PlatformAuthRole role, string message)
    {
        if (_request is null || role != _request.Role)
        {
            return;
        }

        _uiDispatcher.Invoke(() =>
        {
            if (_disposed || HasError)
            {
                return;
            }

            SetStatus(message, StatusSeverity.Info);
        });
    }

    private void SubscribeStatus()
    {
        if (_statusSubscribed)
        {
            return;
        }

        _oauthService.StatusChanged += OnOAuthStatusChanged;
        _statusSubscribed = true;
    }

    private void UnsubscribeStatus()
    {
        if (!_statusSubscribed)
        {
            return;
        }

        _oauthService.StatusChanged -= OnOAuthStatusChanged;
        _statusSubscribed = false;
    }

    private static string SafeMessage(Exception exception)
    {
        return exception switch
        {
            YouTubeOAuthException oauthException => YouTubeOAuthErrorFormatter.DescribeSafe(oauthException),
            OperationCanceledException => "Авторизация отменена",
            TimeoutException => "Время ожидания авторизации истекло",
            HttpRequestException => "Ошибка сети при запросе токена",
            ArgumentException => "Не заполнены Client ID или Client Secret",
            _ => "Проверьте Client ID и Client Secret Google-проекта или попробуйте вход через системный браузер.",
        };
    }
}
