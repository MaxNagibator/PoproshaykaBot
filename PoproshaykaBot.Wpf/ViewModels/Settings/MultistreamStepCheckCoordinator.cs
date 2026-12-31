using System.Security.Cryptography;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using KeepShell.ViewModels;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Diagnostics;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Twitch.Auth;
using PoproshaykaBot.Core.YouTube.Quota;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.Infrastructure;

namespace PoproshaykaBot.Wpf.ViewModels.Settings;

public sealed class MultistreamStepCheckCoordinator : ObservableObject, IDisposable
{
    private readonly SettingsPageViewModel _settingsPage;
    private readonly PlatformAccountsSectionViewModel? _accounts;
    private readonly ChannelCatalogSettingsSectionViewModel? _catalog;
    private readonly IClientCredentialsValidator? _twitchCredentialsValidator;
    private readonly YouTubeSettingsStore? _youtubeSettingsStore;
    private readonly YouTubeAccountsStore? _youtubeAccountsStore;
    private readonly IYouTubeQuotaGovernor? _youtubeQuotaGovernor;
    private readonly TimeProvider _timeProvider;
    private readonly Func<bool> _isHeadlessProvider;
    private readonly ILogger<MultistreamStepCheckCoordinator>? _logger;
    private readonly Dictionary<(StreamingPlatform Platform, MultistreamPlatformStep Step), CachedStepCheck> _cache = [];

    private CancellationTokenSource? _activeCts;
    private (StreamingPlatform Platform, MultistreamPlatformStep Step)? _activeScope;
    private MultistreamStepCheckState _currentState = MultistreamStepCheckState.Idle();
    private bool _disposed;

    public MultistreamStepCheckCoordinator(
        SettingsPageViewModel settingsPage,
        PlatformAccountsSectionViewModel? accounts = null,
        ChannelCatalogSettingsSectionViewModel? catalog = null,
        IClientCredentialsValidator? twitchCredentialsValidator = null,
        YouTubeSettingsStore? youtubeSettingsStore = null,
        YouTubeAccountsStore? youtubeAccountsStore = null,
        IYouTubeQuotaGovernor? youtubeQuotaGovernor = null,
        TimeProvider? timeProvider = null,
        Func<bool>? isHeadlessProvider = null,
        ILogger<MultistreamStepCheckCoordinator>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(settingsPage);

        _settingsPage = settingsPage;
        _accounts = accounts;
        _catalog = catalog;
        _twitchCredentialsValidator = twitchCredentialsValidator;
        _youtubeSettingsStore = youtubeSettingsStore;
        _youtubeAccountsStore = youtubeAccountsStore;
        _youtubeQuotaGovernor = youtubeQuotaGovernor;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _isHeadlessProvider = isHeadlessProvider ?? (static () => App.IsHeadless);
        _logger = logger;
    }

    public event EventHandler? StateChanged;

    public MultistreamStepCheckState CurrentState
    {
        get => _currentState;
        private set
        {
            if (Equals(_currentState, value))
            {
                return;
            }

            _currentState = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsChecking));
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool IsChecking => CurrentState.IsChecking;

    internal bool IsCheckingFor(StreamingPlatform platform, MultistreamPlatformStep step) =>
        _activeCts is not null && _activeScope == (platform, step);

    public async Task<MultistreamStepCheckState> CheckStepAsync(
        StreamingPlatform platform,
        MultistreamPlatformStep step,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return CurrentState;
        }

        if (step == MultistreamPlatformStep.None)
        {
            CancelActiveCheck();
            CurrentState = MultistreamStepCheckState.Idle();
            return CurrentState;
        }

        if (!force && IsCheckingFor(platform, step))
        {
            return CurrentState;
        }

        var fingerprint = BuildFingerprint(platform, step);
        if (!force
            && (platform == StreamingPlatform.YouTube || step != MultistreamPlatformStep.Accounts)
            && _cache.TryGetValue((platform, step), out var cached)
            && string.Equals(cached.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            CancelActiveCheck();
            CurrentState = cached.State;
            return cached.State;
        }

        if (!force && _isHeadlessProvider())
        {
            CancelActiveCheck();
            CurrentState = MultistreamStepCheckState.Idle(
                "Проверка не запускалась автоматически",
                step == MultistreamPlatformStep.Accounts
                    ? "Нажмите «Обновить все роли», чтобы проверить аккаунты."
                    : "Нажмите «Перепроверить», чтобы проверить текущую вкладку.");
            return CurrentState;
        }

        CancelActiveCheck();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = cts.Token;
        _activeCts = cts;
        _activeScope = (platform, step);

        var channelInputs = step == MultistreamPlatformStep.Channels
            ? _catalog?.BuildCheckFingerprint(platform, includeVerification: false)
            : null;
        CurrentState = MultistreamStepCheckState.Checking(GetCheckingTitle(step));

        try
        {
            var result = await ExecuteStepCheckAsync(platform, step, force, ReportProgress, ct);
            ct.ThrowIfCancellationRequested();
            if (_disposed || !ReferenceEquals(_activeCts, cts))
            {
                return CurrentState;
            }

            if (channelInputs is not null && channelInputs != _catalog?.BuildCheckFingerprint(platform, includeVerification: false))
            {
                _cache.Remove((platform, step));
                CurrentState = MultistreamStepCheckState.Idle("Настройки каналов изменились. Повторите проверку.");
                return CurrentState;
            }

            var postFingerprint = BuildFingerprint(platform, step);
            _cache[(platform, step)] = new(postFingerprint, result);
            CurrentState = result;
            return result;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (ReferenceEquals(_activeCts, cts))
            {
                CurrentState = MultistreamStepCheckState.Idle();
            }

            return CurrentState;
        }
        catch (Exception exception)
        {
            _logger?.MultistreamStepCheckFailed(exception, platform, step.ToString());
            if (_disposed || !ReferenceEquals(_activeCts, cts) || cts.IsCancellationRequested)
            {
                return CurrentState;
            }

            var errorState = MultistreamStepCheckState.Error(
                "Не удалось завершить проверку",
                "Попробуйте обновить данные ещё раз.",
                _timeProvider.GetUtcNow());
            CurrentState = errorState;
            return errorState;
        }
        finally
        {
            if (ReferenceEquals(_activeCts, cts))
            {
                _activeCts = null;
                _activeScope = null;
                cts.Dispose();
            }
        }

        void ReportProgress(int completed, int total, string detail)
        {
            if (ReferenceEquals(_activeCts, cts) && !cts.IsCancellationRequested)
            {
                CurrentState = CurrentState with { Details = $"{detail} · {completed} из {total}", Completed = completed, Total = total };
            }
        }
    }

    public MultistreamStepCheckState? GetCached(StreamingPlatform platform, MultistreamPlatformStep step)
    {
        if (step == MultistreamPlatformStep.None)
        {
            return null;
        }

        var fingerprint = BuildFingerprint(platform, step);
        return _cache.TryGetValue((platform, step), out var cached)
            && string.Equals(cached.Fingerprint, fingerprint, StringComparison.Ordinal)
                ? cached.State
                : null;
    }

    public void SetPreviewState(MultistreamStepCheckState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        CancelActiveCheck();
        CurrentState = state;
    }

    public void InvalidatePlatform(StreamingPlatform platform)
    {
        foreach (var key in _cache.Keys.Where(k => k.Platform == platform).ToArray())
        {
            _cache.Remove(key);
        }
    }

    public void InvalidateNonQuotaPlatforms()
    {
        foreach (var key in _cache.Keys.Where(static k => k.Platform != StreamingPlatform.YouTube).ToArray())
        {
            _cache.Remove(key);
        }
    }

    public void InvalidateAll()
    {
        _cache.Clear();
    }

    public void CancelActiveCheck()
    {
        var cts = _activeCts;
        _activeCts = null;
        _activeScope = null;
        if (cts is null)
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

        cts.Dispose();
        if (CurrentState.IsChecking)
        {
            CurrentState = MultistreamStepCheckState.Idle();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelActiveCheck();
        _cache.Clear();
    }

    private string BuildFingerprint(StreamingPlatform platform, MultistreamPlatformStep step) => step switch
    {
        MultistreamPlatformStep.Access => BuildStep1Fingerprint(platform),
        MultistreamPlatformStep.Accounts => _accounts?.BuildCheckFingerprint(platform) ?? $"{platform}:accounts:none",
        MultistreamPlatformStep.Channels => _catalog?.BuildCheckFingerprint(platform) ?? $"{platform}:channels:none",
        _ => $"{platform}:none",
    };

    private string BuildStep1Fingerprint(StreamingPlatform platform)
    {
        var (twitchDraft, youtubeDraft) = _settingsPage.GetCredentialDrafts();
        var builder = new StringBuilder();
        builder.Append(platform).Append('|');

        if (platform == StreamingPlatform.Twitch)
        {
            var saved = _settingsPage.SettingsManager.Current.Twitch;
            builder.Append(twitchDraft?.ClientId?.Trim() ?? string.Empty).Append('|')
                .Append(twitchDraft?.ClientSecret?.Trim() ?? string.Empty).Append('|')
                .Append(twitchDraft?.RedirectUri?.Trim() ?? string.Empty).Append('|')
                .Append(saved.ClientId).Append('|')
                .Append(saved.ClientSecret).Append('|')
                .Append(saved.RedirectUri);
        }
        else if (platform == StreamingPlatform.YouTube)
        {
            var saved = _youtubeSettingsStore?.Load();
            var savedSecret = _youtubeAccountsStore?.LoadClientSecret() ?? string.Empty;
            builder.Append(youtubeDraft?.Enabled ?? false).Append('|')
                .Append(youtubeDraft?.ProjectId?.Trim() ?? string.Empty).Append('|')
                .Append(youtubeDraft?.ClientId?.Trim() ?? string.Empty).Append('|')
                .Append(youtubeDraft?.ClientSecret?.Trim() ?? string.Empty).Append('|')
                .Append(youtubeDraft?.DailyQuotaBudgetText?.Trim() ?? string.Empty).Append('|')
                .Append(youtubeDraft?.HasQuotaBudgetError ?? false).Append('|')
                .Append(saved?.Enabled ?? false).Append('|')
                .Append(saved?.ClientId ?? string.Empty).Append('|')
                .Append(savedSecret);
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(hash);
    }

    private async Task<MultistreamStepCheckState> ExecuteStepCheckAsync(
        StreamingPlatform platform,
        MultistreamPlatformStep step,
        bool force,
        Action<int, int, string> reportProgress,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        return step switch
        {
            MultistreamPlatformStep.Access => await CheckStep1Async(platform, ct),
            MultistreamPlatformStep.Accounts => _accounts is not null
                ? await _accounts.CheckPlatformAccountsAsync(platform, force, refreshAll: force, reportProgress, ct)
                : MultistreamStepCheckState.Neutral("Управление аккаунтами недоступно.", checkedAt: _timeProvider.GetUtcNow()),
            MultistreamPlatformStep.Channels => _catalog is not null
                ? await _catalog.CheckPlatformChannelsAsync(platform, force, reportProgress, ct)
                : MultistreamStepCheckState.Neutral("Редактор каналов недоступен.", checkedAt: _timeProvider.GetUtcNow()),
            _ => MultistreamStepCheckState.Idle(),
        };
    }

    private async Task<MultistreamStepCheckState> CheckStep1Async(StreamingPlatform platform, CancellationToken ct)
    {
        var checkedAt = _timeProvider.GetUtcNow();
        var (twitchDraft, youtubeDraft) = _settingsPage.GetCredentialDrafts();

        if (platform == StreamingPlatform.Twitch)
        {
            if (twitchDraft is null)
            {
                return MultistreamStepCheckState.Neutral("Параметры доступа Twitch недоступны.", checkedAt: checkedAt);
            }

            var readiness = PlatformStep1Readiness.EvaluateTwitch(twitchDraft, _settingsPage.SettingsManager);
            if (!readiness.Ready)
            {
                return MultistreamStepCheckState.Warning(
                    "Настройка доступа Twitch не завершена",
                    readiness.MissingReason,
                    checkedAt);
            }

            if (_twitchCredentialsValidator is null)
            {
                return MultistreamStepCheckState.Ready(
                    readiness.Summary ?? "Ключи приложения и Redirect URI настроены",
                    checkedAt: checkedAt);
            }

            var validation = await _twitchCredentialsValidator.ValidateAsync(
                twitchDraft.ClientId.Trim(),
                twitchDraft.ClientSecret.Trim(),
                ct);
            ct.ThrowIfCancellationRequested();

            return validation switch
            {
                ClientCredentialsValidationResult.Valid => MultistreamStepCheckState.Ready(
                    "Ключи приложения Twitch подтверждены",
                    "Twitch принял Client ID и Client Secret; формат Redirect URI корректен локально.",
                    checkedAt),
                ClientCredentialsValidationResult.Invalid => MultistreamStepCheckState.Error(
                    "Ключи Twitch отклонены",
                    "Twitch не принял Client ID или Client Secret. Проверьте значения в консоли разработчика Twitch.",
                    checkedAt),
                ClientCredentialsValidationResult.NetworkError => MultistreamStepCheckState.Warning(
                    "Не удалось связаться с Twitch",
                    "Параметры заполнены, но проверить ключи по сети сейчас не удалось. Нажмите «Перепроверить» позже.",
                    checkedAt),
                _ => MultistreamStepCheckState.Warning(
                    "Заполните Client ID и Client Secret",
                    "Укажите ключи приложения Twitch для авторизации и мониторинга.",
                    checkedAt),
            };
        }

        if (platform == StreamingPlatform.YouTube)
        {
            if (youtubeDraft is null)
            {
                return MultistreamStepCheckState.Neutral("Параметры доступа YouTube недоступны.", checkedAt: checkedAt);
            }

            if (!youtubeDraft.Enabled)
            {
                return MultistreamStepCheckState.Neutral(
                    "YouTube выключен",
                    "Включите переключатель выше, чтобы использовать и проверять интеграцию YouTube.",
                    checkedAt);
            }

            var readiness = _youtubeSettingsStore is not null && _youtubeAccountsStore is not null
                ? PlatformStep1Readiness.EvaluateYouTube(youtubeDraft, _youtubeSettingsStore, _youtubeAccountsStore)
                : _settingsPage.EvaluateStep1Readiness(StreamingPlatform.YouTube);
            if (!readiness.Ready)
            {
                return MultistreamStepCheckState.Warning(
                    "Настройка YouTube не завершена",
                    readiness.MissingReason,
                    checkedAt);
            }

            if (_youtubeQuotaGovernor is null)
            {
                return MultistreamStepCheckState.Ready(
                    readiness.Summary ?? "YouTube включён, ключи Google-проекта сохранены",
                    checkedAt: checkedAt);
            }

            var quota = _youtubeQuotaGovernor.CaptureDiagnostics();
            var quotaDetails = FormatYouTubeQuotaDetails(quota);
            if (quota.ExhaustedByServer || quota.Tier1RemainingUnits <= 0)
            {
                return MultistreamStepCheckState.Warning(
                    "YouTube настроен, но дневная квота исчерпана",
                    quotaDetails,
                    checkedAt);
            }

            return MultistreamStepCheckState.Ready(
                "Доступ YouTube настроен",
                quotaDetails,
                checkedAt);
        }

        return MultistreamStepCheckState.Neutral("Проверка доступа для этой площадки не требуется.", checkedAt: checkedAt);
    }

    private static string FormatYouTubeQuotaDetails(YouTubeQuotaStatus quota)
    {
        var culture = UiCulture.Russian;
        var budget = Math.Max(0, quota.DailyBudget);
        var committed = Math.Max(0, quota.CommittedUnits);
        var tier1Remaining = Math.Max(0, quota.Tier1RemainingUnits);

        return string.Format(
            culture,
            "Ключи Google-проекта сохранены. Квота за сегодня: {0:N0} из {1:N0} ед. (доступно для приоритетных запросов: {2:N0} ед.).",
            committed,
            budget,
            tier1Remaining);
    }

    private static string GetCheckingTitle(MultistreamPlatformStep step) => step switch
    {
        MultistreamPlatformStep.Access => "Проверяем настройки доступа…",
        MultistreamPlatformStep.Accounts => "Проверяем аккаунты и права…",
        MultistreamPlatformStep.Channels => "Проверяем каналы и роли…",
        _ => "Выполняем проверку…",
    };

    private sealed record CachedStepCheck(string Fingerprint, MultistreamStepCheckState State);
}
