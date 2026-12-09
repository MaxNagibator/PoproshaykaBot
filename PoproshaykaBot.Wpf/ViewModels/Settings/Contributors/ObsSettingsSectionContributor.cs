using MahApps.Metro.IconPacks;
using PoproshaykaBot.Core.Obs;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Obs;
using PoproshaykaBot.Core.Settings.Stores;
using System.ComponentModel;
using System.Text.Json;

namespace PoproshaykaBot.Wpf.ViewModels.Settings.Contributors;

public sealed class ObsSettingsSectionContributor : ISettingsSectionContributor
{
    private static readonly HashSet<string> NonDirtyProperties = new(StringComparer.Ordinal)
    {
        nameof(HttpServerSectionViewModel.IsRunning),
        nameof(HttpServerSectionViewModel.ServerStatusText),
        nameof(HttpServerSectionViewModel.ServerStatusSeverity),
        nameof(HttpServerSectionViewModel.ObsUrl),
        nameof(ObsIntegrationSectionViewModel.IsBusy),
        nameof(ObsIntegrationSectionViewModel.StatusText),
        nameof(ObsIntegrationSectionViewModel.StatusSeverity),
        nameof(ObsIntegrationSectionViewModel.OverlayUrl),
        nameof(ObsIntegrationSectionViewModel.HasMissingDashboardSources),
        nameof(ObsIntegrationSectionViewModel.MissingDashboardSourcesWarning),
        nameof(ObsIntegrationSectionViewModel.HasMissingChatRefreshSources),
        nameof(ObsIntegrationSectionViewModel.MissingChatRefreshSourcesWarning),
        nameof(ObsChatSettingsSectionViewModel.IsFlowTheme),
        nameof(ObsChatSettingsSectionViewModel.CacheRefreshHint),
        nameof(ObsChatSettingsSectionViewModel.HasCacheRefreshHint),
        "HasErrors",
    };

    private const string DisconnectedCacheHint =
        "OBS WebSocket не подключён – после сохранения обновите кэш Browser Source в OBS вручную («Обновить кэш текущей страницы»).";

    private const string EmptyRefreshSourcesCacheHint =
        "Список чат-источников для автообновления пуст – после сохранения обновите кэш Browser Source в OBS вручную или выберите источники в блоке «Подключение к OBS».";

    private const string FailedRefreshCacheHint =
        "Не удалось автоматически обновить кэш Browser Source в OBS – при необходимости обновите его вручную в свойствах источника.";

    private readonly ObsIntegrationSectionViewModel _obsIntegration;
    private readonly ObsChatSettingsSectionViewModel _obsChat;
    private readonly HttpServerSectionViewModel _httpServer;
    private readonly ObsIntegrationStore _obsIntegrationStore;
    private readonly ObsChatStore _obsChatStore;
    private readonly IDialogService _dialogService;
    private readonly ObsIntegrationService? _obsIntegrationService;

    private ObsIntegrationSettings _obsIntegrationDraft = new();
    private ObsChatSettings _obsChatDraft = new();
    private string _obsChatBaselineJson = string.Empty;
    private bool _suppressReloadDirty;
    private bool _hasFailedCacheRefresh;
    private long _refreshGeneration;

    public ObsSettingsSectionContributor(
        ObsIntegrationSectionViewModel obsIntegration,
        ObsChatSettingsSectionViewModel obsChat,
        HttpServerSectionViewModel httpServer,
        ObsIntegrationStore obsIntegrationStore,
        ObsChatStore obsChatStore,
        IDialogService dialogService,
        ObsIntegrationService? obsIntegrationService = null)
    {
        ArgumentNullException.ThrowIfNull(obsIntegration);
        ArgumentNullException.ThrowIfNull(obsChat);
        ArgumentNullException.ThrowIfNull(httpServer);
        ArgumentNullException.ThrowIfNull(obsIntegrationStore);
        ArgumentNullException.ThrowIfNull(obsChatStore);
        ArgumentNullException.ThrowIfNull(dialogService);

        _obsIntegration = obsIntegration;
        _obsChat = obsChat;
        _httpServer = httpServer;
        _obsIntegrationStore = obsIntegrationStore;
        _obsChatStore = obsChatStore;
        _dialogService = dialogService;
        _obsIntegrationService = obsIntegrationService;
    }

    public int Order => 4;

    public string SectionKey => "obs";

    public SettingsSection CreateSection()
    {
        return new(
            SectionKey,
            "OBS",
            PackIconLucideKind.MonitorPlay,
            "websocket подключение хост пароль сцена браузер источник оверлей чат тема flow обтекаемый цвета шрифт анимация http сервер порт",
            [
                new SettingsSubsection("connection", "Подключение к OBS"),
                new SettingsSubsection("overlay", "Оформление чат-оверлея"),
                new SettingsSubsection("server", "HTTP сервер оверлея"),
            ]);
    }

    public IReadOnlyList<SettingsSectionBlockDescriptor> GetBlocks()
    {
        return
        [
            new(
                "obs/connection",
                "Подключение к OBS",
                "Адрес и пароль WebSocket, через который приложение управляет OBS.",
                _obsIntegration),
            new(
                "obs/overlay",
                "Оформление чат-оверлея",
                "Как чат выглядит в браузерном источнике на трансляции.",
                _obsChat),
            new(
                "obs/server",
                "HTTP сервер оверлея",
                "Порт и адреса страниц, которые открывает браузерный источник.",
                _httpServer),
        ];
    }

    public void Load(SettingsSessionState session)
    {
        ArgumentNullException.ThrowIfNull(session);

        _obsChatDraft = JsonStoreClone.DeepClone(_obsChatStore.Load());
        _obsChatBaselineJson = SerializeObsChat(_obsChatDraft);
        _obsIntegrationDraft = JsonStoreClone.DeepClone(_obsIntegrationStore.Load());

        _httpServer.LoadSettings(session.Settings.Twitch);
        _obsChat.LoadFrom(_obsChatDraft);
        _obsIntegration.Load(_obsIntegrationDraft);
        Interlocked.Increment(ref _refreshGeneration);
        _hasFailedCacheRefresh = false;
        UpdateCacheRefreshHint(_obsIntegrationDraft);
    }

    public IDisposable SubscribeDirty(SettingsSessionState session, Action markDirty, Action notifyChangesState)
    {
        ArgumentNullException.ThrowIfNull(markDirty);

        var subscription = new CompositeSettingsSubscription();

        void OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (_suppressReloadDirty)
            {
                return;
            }

            if (e.PropertyName is { } name && NonDirtyProperties.Contains(name))
            {
                if (string.Equals(name, nameof(ObsIntegrationSectionViewModel.StatusText), StringComparison.Ordinal))
                {
                    _obsIntegration.SaveTo(_obsIntegrationDraft);
                    UpdateCacheRefreshHint(_obsIntegrationDraft);
                }

                return;
            }

            if (_obsIntegration.IsAutoPopulating
                && (ReferenceEquals(sender, _obsIntegration) || sender is ObsSourceItemViewModel))
            {
                return;
            }

            markDirty();
        }

        subscription.TrackPropertyChanged(_obsChat, OnPropertyChanged);
        subscription.TrackPropertyChanged(_obsIntegration, OnPropertyChanged);
        subscription.TrackCollectionItems(_obsIntegration.DashboardSources, OnPropertyChanged);
        subscription.TrackCollectionItems(_obsIntegration.ChatRefreshSources, OnPropertyChanged);

        return subscription;
    }

    public void BeginSave(AppSettings targetSettings)
    {
        _obsChat.ApplyTo(_obsChatDraft);
        _obsIntegration.SaveTo(_obsIntegrationDraft);
    }

    public Task<SettingsSectionSaveOutcome> SaveAsync(AppSettings targetSettings, bool appSettingsWritten)
    {
        var obsChatChanged = !string.Equals(SerializeObsChat(_obsChatDraft), _obsChatBaselineJson, StringComparison.Ordinal);
        var obsChatSaved = SaveObsChatDraftWithConflictCheck();
        _obsIntegrationStore.Save(_obsIntegrationDraft);

        if (obsChatChanged && obsChatSaved)
        {
            var refreshSources = NormalizeChatRefreshSources(_obsIntegrationDraft);
            if (_obsIntegrationService is { IsConnected: true } obsIntegration && refreshSources.Count > 0)
            {
                _ = RefreshChatSourcesAfterSaveAsync(obsIntegration, refreshSources);
            }
            else
            {
                UpdateCacheRefreshHint(_obsIntegrationDraft);
            }
        }
        else
        {
            UpdateCacheRefreshHint(_obsIntegrationDraft);
        }

        return Task.FromResult(SettingsSectionSaveOutcome.Clean);
    }

    public void OnSectionShown()
    {
        _obsIntegration.RunAutoConnectionCheck();
        UpdateCacheRefreshHint(_obsIntegrationDraft);
    }

    private bool SaveObsChatDraftWithConflictCheck()
    {
        var current = _obsChatStore.Load();
        var currentJson = SerializeObsChat(current);

        if (!string.Equals(currentJson, _obsChatBaselineJson, StringComparison.Ordinal)
            && !_dialogService.ConfirmWarning(
                "Конфликт настроек чат-оверлея",
                "Настройки чат-оверлея были изменены извне (например, через демо-страницу) уже после открытия этой страницы.\n\nПерезаписать их значениями отсюда?\n\n«Да» – применить значения из этой страницы.\n«Нет» – оставить внешние изменения, не трогая раздел «Оформление чат-оверлея»."))
        {
            _obsChatDraft = JsonStoreClone.DeepClone(current);
            _suppressReloadDirty = true;
            try
            {
                _obsChat.LoadFrom(_obsChatDraft);
            }
            finally
            {
                _suppressReloadDirty = false;
            }

            _obsChatBaselineJson = currentJson;
            return false;
        }

        _obsChatStore.Save(_obsChatDraft);
        _obsChatBaselineJson = SerializeObsChat(_obsChatDraft);
        return true;
    }

    private async Task RefreshChatSourcesAfterSaveAsync(
        ObsIntegrationService obsIntegration,
        IReadOnlyList<string> sourceNames)
    {
        var generation = Interlocked.Increment(ref _refreshGeneration);

        try
        {
            var allSucceeded = true;
            foreach (var sourceName in sourceNames)
            {
                if (!await obsIntegration.TryRefreshBrowserSourceAsync(sourceName, CancellationToken.None))
                {
                    allSucceeded = false;
                }
            }

            if (Volatile.Read(ref _refreshGeneration) != generation)
            {
                return;
            }

            if (allSucceeded)
            {
                _hasFailedCacheRefresh = false;
                UpdateCacheRefreshHint(_obsIntegrationDraft);
            }
            else
            {
                _hasFailedCacheRefresh = true;
                _obsChat.SetCacheRefreshHint(FailedRefreshCacheHint);
            }
        }
        catch (Exception)
        {
            if (Volatile.Read(ref _refreshGeneration) != generation)
            {
                return;
            }

            _hasFailedCacheRefresh = true;
            _obsChat.SetCacheRefreshHint(FailedRefreshCacheHint);
        }
    }

    private void UpdateCacheRefreshHint(ObsIntegrationSettings integrationSettings)
    {
        if (_obsIntegrationService is not { IsConnected: true })
        {
            _hasFailedCacheRefresh = false;
            _obsChat.SetCacheRefreshHint(DisconnectedCacheHint);
            return;
        }

        if (NormalizeChatRefreshSources(integrationSettings).Count == 0)
        {
            _hasFailedCacheRefresh = false;
            _obsChat.SetCacheRefreshHint(EmptyRefreshSourcesCacheHint);
            return;
        }

        if (_hasFailedCacheRefresh)
        {
            _obsChat.SetCacheRefreshHint(FailedRefreshCacheHint);
            return;
        }

        _obsChat.ClearCacheRefreshHint();
    }

    private static IReadOnlyList<string> NormalizeChatRefreshSources(ObsIntegrationSettings settings)
    {
        return settings.ChatRefreshSources
            .Select(static name => name?.Trim() ?? string.Empty)
            .Where(static name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string SerializeObsChat(ObsChatSettings settings)
    {
        return JsonSerializer.Serialize(settings, JsonStoreOptions.Default);
    }
}
