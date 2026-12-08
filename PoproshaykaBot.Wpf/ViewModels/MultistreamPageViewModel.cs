using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KeepShell.Services.Platform;
using KeepShell.ViewModels;
using MahApps.Metro.IconPacks;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.Twitch.Auth;
using PoproshaykaBot.Core.YouTube.Quota;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.ViewModels.Settings;
using PoproshaykaBot.Wpf.ViewModels.Tiles;

namespace PoproshaykaBot.Wpf.ViewModels;

public enum MultistreamAutomationTab
{
    Profiles = 0,
    Automation = 1,
    Groups = 2,
}

internal enum MultistreamSection
{
    None = 0,
    Channels = 1,
    Automation = 2,
    Platforms = 3,
    BotAuthorization = 4,
    Parameters = 5,
    Accounts = 6,
}

public enum MultistreamPlatformStep
{
    None = 0,
    Access = 1,
    Accounts = 2,
    Channels = 3,
    Settings = 4,
}

public sealed partial class MultistreamPlatformStepOption : ObservableObject
{
    public MultistreamPlatformStepOption(MultistreamPlatformStep step, string automationId)
    {
        Step = step;
        AutomationId = automationId;
    }

    public MultistreamPlatformStep Step { get; }

    public string AutomationId { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    private string _title = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    private bool _isComplete;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    private bool _hasUnsavedChanges;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    private bool _hasValidationError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBadgeCount), nameof(AccessibleName))]
    private int _badgeCount;

    [ObservableProperty]
    private string? _tooltip;

    public bool HasBadgeCount => BadgeCount > 0;

    public string AccessibleName
    {
        get
        {
            List<string> parts = [Title];
            if (HasBadgeCount)
            {
                parts.Add($"каналов: {BadgeCount}");
            }

            if (HasValidationError)
            {
                parts.Add("есть ошибки ввода");
            }
            else if (HasUnsavedChanges)
            {
                parts.Add("есть несохранённые изменения");
            }
            else if (IsComplete)
            {
                parts.Add("настроено");
            }

            return string.Join(", ", parts);
        }
    }

    public override string ToString() => Title;
}

public sealed record MultistreamAutomationTabOption(
    MultistreamAutomationTab Tab,
    SegmentOption Option,
    string AutomationId)
{
    public PackIconLucideKind Kind => Option.Kind;

    public string Text => Option.Text;

    public string? Tooltip => Option.Tooltip;

    public override string ToString() => Option.ToString();
}

public sealed partial class MultistreamPlatformCard : ObservableObject
{
    public MultistreamPlatformCard(MultistreamPlatformRowViewModel status, IMultistreamPlatformControls? controls)
    {
        Status = status;
        Controls = controls;
        status.PropertyChanged += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.PropertyName)
                || e.PropertyName == nameof(MultistreamPlatformRowViewModel.AutomationSummary))
            {
                OnPropertyChanged(nameof(AutomationSummary));
            }
        };
    }

    public MultistreamPlatformRowViewModel Status { get; }

    public IMultistreamPlatformControls? Controls { get; }

    public string AutomationSummary => Status.AutomationSummary;

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class MultistreamPageViewModel : ObservableObject, IPageHeader, IUnsavedChangesPage, IPageLeaveAware, IDisposable
{
    private readonly IReadOnlyDictionary<StreamingPlatform, IReadOnlyList<SettingsSectionBlockDescriptor>> _platformSettings;
    private readonly IReadOnlyDictionary<StreamingPlatform, IReadOnlyList<SettingsSectionBlockDescriptor>> _platformLifecycleSettings;
    private readonly ChannelCatalogStore? _catalogStore;
    private readonly MultistreamAutosaveCoordinator _autosave;
    private readonly MultistreamStepCheckCoordinator _stepCheck;
    private readonly ILogger<MultistreamPageViewModel>? _logger;
    private MultistreamSection _requestedSection;
    private MultistreamPlatformStep _selectedPlatformStep;
    private bool _suppressAutoCheckTrigger;
    private bool _isLeavingPage;
    private bool _disposed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedPlatform), nameof(HasSelectedPlatform), nameof(IsPlatformSelected),
        nameof(SelectedPlatformCard), nameof(PlatformSettings), nameof(HasPlatformSettings), nameof(PlatformLifecycleSettings),
        nameof(HasPlatformAccounts), nameof(HasStep1), nameof(HasStep2),
        nameof(IsAccessTabSelected), nameof(IsAccountsTabSelected), nameof(IsChannelsTabSelected),
        nameof(PlatformSettingsTitle), nameof(EditorTitle), nameof(ShowParametersButtonInHeader),
        nameof(ShowBotAuthButtonInHeader), nameof(HeaderSetupActionLabel),
        nameof(SelectedPlatformChannelCount), nameof(HasSelectedPlatformChannels),
        nameof(SelectedPlatformAccountCount), nameof(HasSelectedPlatformAccounts),
        nameof(HasCurrentStepCheck), nameof(IsIntegratedReadyActionVisible), nameof(IsStandaloneReadyBannerVisible))]
    [NotifyCanExecuteChangedFor(nameof(RecheckCurrentStepCommand))]
    private MultistreamPlatformCard? _selectedCard;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlatformSelected), nameof(SelectedPlatformCard), nameof(IsAutomationExpanded),
        nameof(HasCurrentStepCheck), nameof(IsIntegratedReadyActionVisible), nameof(IsStandaloneReadyBannerVisible))]
    [NotifyCanExecuteChangedFor(nameof(RecheckCurrentStepCommand))]
    private bool _isAutomationSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProfilesTabSelected), nameof(IsAutomationTabSelected), nameof(IsGroupsTabSelected))]
    private MultistreamAutomationTab _selectedAutomationTab = MultistreamAutomationTab.Profiles;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlatformReadyBannerVisible), nameof(IsIntegratedReadyActionVisible), nameof(IsStandaloneReadyBannerVisible))]
    private bool _isStep1Complete;

    [ObservableProperty]
    private string _step1SummaryText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlatformReadyBannerVisible), nameof(IsIntegratedReadyActionVisible), nameof(IsStandaloneReadyBannerVisible))]
    private bool _isStep2Complete;

    [ObservableProperty]
    private string _step2SummaryText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlatformReadyBannerVisible), nameof(IsIntegratedReadyActionVisible), nameof(IsStandaloneReadyBannerVisible))]
    private bool _isStep3Complete;

    public MultistreamPageViewModel(
        SettingsPageViewModel settingsPage,
        MultistreamTileViewModel status,
        IEnumerable<IMultistreamPlatformControls> platformControls,
        PlatformAccountsSectionViewModel? accounts = null,
        YouTubeSettingsStore? youtubeSettingsStore = null,
        ChannelCatalogStore? catalogStore = null,
        AccountsStore? accountsStore = null,
        YouTubeAccountsStore? youtubeAccountsStore = null,
        PlatformLifecycleSettingsStore? platformLifecycleStore = null,
        ITargetChannelProvider? targetChannelProvider = null,
        IClientCredentialsValidator? twitchCredentialsValidator = null,
        IYouTubeQuotaGovernor? youtubeQuotaGovernor = null,
        IUiDispatcher? uiDispatcher = null,
        TimeProvider? timeProvider = null,
        ILoggerFactory? loggerFactory = null,
        TimeSpan? autosaveDebounceDelay = null,
        Func<bool>? isHeadlessProvider = null)
    {
        ArgumentNullException.ThrowIfNull(settingsPage);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(platformControls);
        Settings = settingsPage;
        Status = status;
        Accounts = accounts;
        _catalogStore = catalogStore;
        _logger = loggerFactory?.CreateLogger<MultistreamPageViewModel>();

        Settings.PropertyChanged += OnSettingsPropertyChanged;
        Settings.SettingsSaved += OnSettingsSaved;
        var (twitchDraft, youtubeDraft) = settingsPage.GetCredentialDrafts();
        if (twitchDraft is not null)
        {
            twitchDraft.SettingChanged += OnCredentialDraftChanged;
        }

        if (youtubeDraft is not null)
        {
            youtubeDraft.SettingChanged += OnCredentialDraftChanged;
        }

        status.ApplyPlatformControls(platformControls);
        var controls = platformControls.ToDictionary(item => item.Platform);
        Cards = [.. status.Rows.Select(row => new MultistreamPlatformCard(row, controls.GetValueOrDefault(row.Platform)))];
        Catalog = Cards.Count > 0 ? settingsPage.FindSectionContent<ChannelCatalogSettingsSectionViewModel>() : null;
        if (Catalog is not null)
        {
            Catalog.PropertyChanged += OnCatalogPropertyChanged;
            Catalog.Edited += OnCatalogEdited;
            Catalog.AccountsChanged += OnCatalogAccountsChanged;
            Catalog.CatalogStateChanged += OnCatalogStateChanged;
            status.ChannelStatesRefreshed += RefreshChannelCards;
        }

        if (Accounts is not null)
        {
            Accounts.SetCredentialDrafts(twitchDraft, youtubeDraft);
            Accounts.SetStep1Save(null, null);
            Accounts.SetStep1Navigation(OpenAccessTabCommand);
            Accounts.PropertyChanged += OnAccountsPropertyChanged;
            Accounts.AccountsChanged += OnAccountsSectionChanged;
            Accounts.AccountStateChanged += OnAccountStateChanged;
        }

        _autosave = new MultistreamAutosaveCoordinator(
            settingsPage,
            accountsStore,
            youtubeSettingsStore,
            youtubeAccountsStore,
            platformLifecycleStore,
            catalogStore,
            targetChannelProvider,
            uiDispatcher,
            timeProvider,
            loggerFactory?.CreateLogger<MultistreamAutosaveCoordinator>(),
            autosaveDebounceDelay);
        _autosave.StatusChanged += OnAutosaveStatusChanged;
        _autosave.SliceSaved += OnAutosaveSliceSaved;
        _autosave.PropertyChanged += OnAutosavePropertyChanged;
        _autosave.Attach();

        _stepCheck = new MultistreamStepCheckCoordinator(
            settingsPage,
            accounts,
            Catalog,
            twitchCredentialsValidator,
            youtubeSettingsStore,
            youtubeAccountsStore,
            youtubeQuotaGovernor,
            timeProvider,
            isHeadlessProvider,
            loggerFactory?.CreateLogger<MultistreamStepCheckCoordinator>());
        _stepCheck.StateChanged += OnStepCheckStateChanged;

        var presentations = settingsPage.PlatformPresentations;
        var platformPresentations = presentations
            .Select(presentation => (Platform: PlatformSettingsPages.GetPlatform(presentation.Group), presentation.Blocks))
            .Where(presentation => presentation.Platform.HasValue)
            .ToArray();
        _platformSettings = platformPresentations
            .ToDictionary(
                presentation => presentation.Platform.GetValueOrDefault(),
                presentation => (IReadOnlyList<SettingsSectionBlockDescriptor>)[.. presentation.Blocks.Where(b =>
                    b.Key != PlatformSettingsPages.ChannelCatalogKey && !IsPlatformLifecycleBlock(b))]);
        _platformLifecycleSettings = platformPresentations
            .ToDictionary(
                presentation => presentation.Platform.GetValueOrDefault(),
                presentation => (IReadOnlyList<SettingsSectionBlockDescriptor>)[.. presentation.Blocks.Where(IsPlatformLifecycleBlock)]);
        AutomationSettings = presentations.FirstOrDefault(p => p.Group?.Key == PlatformSettingsPages.MultistreamKey)?.Blocks ?? [];
        ProfilesBlocks = [.. AutomationSettings.Where(b => b.Key == "platforms/profiles")];
        LifecycleAndBroadcastBlocks = [.. AutomationSettings.Where(b => b.Key is "stream/lifecycle" or "stream/auto")];
        ChannelGroupsBlocks = [.. AutomationSettings.Where(b => b.Key == "channels/groups")];

        _suppressAutoCheckTrigger = true;
        try
        {
            SelectedCard = Cards.Count > 0 ? Cards[0] : null;
            RefreshStepStates();
            SelectDefaultStepForSelectedPlatform();
        }
        finally
        {
            _suppressAutoCheckTrigger = false;
        }
    }

    internal event EventHandler? SectionRequested;

    internal event EventHandler? PlatformStepChanged;

    public event EventHandler? OverviewRequested;

    public string PageTitle => "Каналы и профили";

    public string? PageDescription => null;

    public SettingsPageViewModel Settings { get; }

    public MultistreamTileViewModel Status { get; }

    public ChannelCatalogSettingsSectionViewModel? Catalog { get; }

    public PlatformAccountsSectionViewModel? Accounts { get; }

    internal MultistreamAutosaveCoordinator Autosave => _autosave;

    internal MultistreamStepCheckCoordinator StepCheck => _stepCheck;

    public IReadOnlyList<MultistreamPlatformCard> Cards { get; }

    public ObservableCollection<MultistreamPlatformStepOption> PlatformStepTabs { get; } = [];

    public MultistreamAutosaveStatus AutosaveStatus => _autosave.Status;

    public string AutosaveStatusText => _autosave.Status.Text;

    public StatusSeverity AutosaveSeverity => _autosave.Status.Severity;

    public bool HasAutosaveStatus => !string.IsNullOrWhiteSpace(_autosave.Status.Text);

    public bool IsAutosaveBusy => _autosave.Status.IsSaving;

    public MultistreamStepCheckState CurrentStepCheck => _stepCheck.CurrentState;

    public bool IsCurrentStepChecking => _stepCheck.IsChecking;

    public bool HasCurrentStepCheck => IsPlatformSelected
        && SelectedPlatformStep != MultistreamPlatformStep.Settings
        && CurrentStepCheck.Kind != MultistreamStepCheckKind.None;

    public bool CanEditCurrentStep => !IsCurrentStepChecking;

    public string RecheckCurrentStepLabel => IsAccountsTabSelected ? "Обновить все роли" : "Перепроверить";

    public bool CanSwitchPlatformStep => true;

    public MultistreamPlatformStep SelectedPlatformStep
    {
        get => _selectedPlatformStep;
        set
        {
            var resolved = value == MultistreamPlatformStep.None && SelectedCard is not null
                ? _selectedPlatformStep != MultistreamPlatformStep.None
                    ? ResolveAvailableStep(_selectedPlatformStep)
                    : GetDefaultStepForSelectedPlatform()
                : ResolveAvailableStep(value);
            if (_selectedPlatformStep == resolved)
            {
                return;
            }

            FlushPendingBeforeContextSwitch();
            _selectedPlatformStep = resolved;
            if (resolved == MultistreamPlatformStep.Accounts && Accounts is { IsAuthorizing: false } accounts)
            {
                accounts.Load();
            }

            OnPropertyChanged();
            NotifyStepTabSelectionProperties();
            RecheckCurrentStepCommand.NotifyCanExecuteChanged();
            if (resolved != MultistreamPlatformStep.None)
            {
                PlatformStepChanged?.Invoke(this, EventArgs.Empty);
                if (!IsAutomationSelected)
                {
                    TriggerCurrentStepCheck(force: false);
                }
            }
        }
    }

    public bool IsAccessTabSelected => HasStep1 && SelectedPlatformStep == MultistreamPlatformStep.Access;

    public bool IsAccountsTabSelected => HasStep2 && SelectedPlatformStep == MultistreamPlatformStep.Accounts;

    public bool IsChannelsTabSelected => HasSelectedPlatform && SelectedPlatformStep == MultistreamPlatformStep.Channels;

    public bool IsPlatformSettingsTabSelected => SelectedPlatformStep == MultistreamPlatformStep.Settings;

    public IReadOnlyList<MultistreamAutomationTabOption> AutomationTabOptions { get; } =
    [
        new(MultistreamAutomationTab.Profiles, new SegmentOption(PackIconLucideKind.ListChecks, "Профили трансляции"), "MultistreamAutoTabProfiles"),
        new(MultistreamAutomationTab.Automation, new SegmentOption(PackIconLucideKind.Bot, "Автоматика"), "MultistreamAutoTabAutomation"),
        new(MultistreamAutomationTab.Groups, new SegmentOption(PackIconLucideKind.Users, "Группы каналов"), "MultistreamAutoTabGroups"),
    ];

    public MultistreamPlatformCard? SelectedPlatformCard
    {
        get => IsAutomationSelected ? null : SelectedCard;
        set
        {
            if (value is not null)
            {
                SelectPlatform(value);
            }
        }
    }

    public StreamingPlatform? SelectedPlatform => SelectedCard?.Status.Platform;

    public bool HasSelectedPlatform => SelectedCard is not null;

    public bool IsPlatformSelected => !IsAutomationSelected && HasSelectedPlatform;

    public bool IsAutomationExpanded
    {
        get => IsAutomationSelected;
        set => IsAutomationSelected = value;
    }

    public bool IsProfilesTabSelected
    {
        get => SelectedAutomationTab == MultistreamAutomationTab.Profiles;
        set
        {
            if (value)
            {
                SelectAutomationTab(MultistreamAutomationTab.Profiles);
            }
        }
    }

    public bool IsAutomationTabSelected
    {
        get => SelectedAutomationTab == MultistreamAutomationTab.Automation;
        set
        {
            if (value)
            {
                SelectAutomationTab(MultistreamAutomationTab.Automation);
            }
        }
    }

    public bool IsGroupsTabSelected
    {
        get => SelectedAutomationTab == MultistreamAutomationTab.Groups;
        set
        {
            if (value)
            {
                SelectAutomationTab(MultistreamAutomationTab.Groups);
            }
        }
    }

    public string HeaderSetupActionLabel => SelectedCard?.Controls?.SetupActionLabel ?? "Открыть параметры";

    public bool ShowParametersButtonInHeader =>
        SelectedCard is { } card
        && !card.Status.ShowConnectionAction
        && card.Controls?.RequiresCardSetup == true
        && HasPlatformSettings;

    public bool ShowBotAuthButtonInHeader =>
        SelectedCard is { } card
        && !card.Status.ShowConnectionAction
        && !ShowParametersButtonInHeader
        && card.Status.NeedsBotAuthorization;

    public IReadOnlyList<SettingsSectionBlockDescriptor> PlatformSettings =>
        SelectedPlatform is { } platform ? _platformSettings.GetValueOrDefault(platform) ?? [] : [];

    public bool HasPlatformSettings => PlatformSettings.Count > 0;

    public IReadOnlyList<SettingsSectionBlockDescriptor> PlatformLifecycleSettings =>
        SelectedPlatform is { } platform ? _platformLifecycleSettings.GetValueOrDefault(platform) ?? [] : [];

    public bool HasPlatformAccounts => Accounts?.SupportsAccountsFor(SelectedPlatform) == true;

    public bool HasStep1 => HasPlatformSettings;

    public bool HasStep2 => HasPlatformAccounts;

    public IReadOnlyList<SettingsSectionBlockDescriptor> AutomationSettings { get; }

    public IReadOnlyList<SettingsSectionBlockDescriptor> ProfilesBlocks { get; }

    public IReadOnlyList<SettingsSectionBlockDescriptor> LifecycleAndBroadcastBlocks { get; }

    public IReadOnlyList<SettingsSectionBlockDescriptor> AutomationBlocks => LifecycleAndBroadcastBlocks;

    public IReadOnlyList<SettingsSectionBlockDescriptor> ChannelGroupsBlocks { get; }

    public string? PlatformSettingsTitle => SelectedCard is { } card ? $"Параметры {card.Status.DisplayName}" : null;

    public string? EditorTitle => SelectedCard is { } card ? $"Каналы {card.Status.DisplayName}" : null;

    public int SelectedPlatformChannelCount => Catalog?.VisibleChannelCount ?? 0;

    public bool HasSelectedPlatformChannels => SelectedPlatformChannelCount > 0;

    public int SelectedPlatformAccountCount => Accounts?.AccountCount ?? 0;

    public bool HasSelectedPlatformAccounts => SelectedPlatformAccountCount > 0;

    public bool IsPlatformReadyBannerVisible =>
        IsPlatformSelected
        && (!HasStep1 || IsStep1Complete)
        && (!HasStep2 || IsStep2Complete)
        && IsStep3Complete;

    public bool IsIntegratedReadyActionVisible =>
        IsPlatformReadyBannerVisible
        && IsChannelsTabSelected
        && CurrentStepCheck.Kind == MultistreamStepCheckKind.Ready;

    public bool IsStandaloneReadyBannerVisible =>
        IsPlatformReadyBannerVisible && !IsIntegratedReadyActionVisible;

    public string PlatformReadyBannerText => SelectedCard is { } card
        ? $"Площадка {card.Status.DisplayName} готова к работе – можно вернуться на «Обзор»."
        : "Площадка готова к работе – можно вернуться на «Обзор».";

    public bool HasUnsavedChanges =>
        _autosave.HasInvalidDrafts
        || _autosave.HasFailedWrites
        || _autosave.HasPendingWork
        || Accounts?.HasPendingManualEdits == true
        || Catalog?.HasPendingTextEdits == true
        || Catalog?.HasPendingRoleVerification == true;

    public string UnsavedChangesSubject => "На странице «Каналы и профили» есть несохранённые изменения.";

    public async Task TryFlushBeforeLeaveAsync()
    {
        if (_disposed)
        {
            return;
        }

        _isLeavingPage = true;
        try
        {
            _stepCheck.CancelActiveCheck();
            await FlushEditsAsync();
            _stepCheck.CancelActiveCheck();
        }
        finally
        {
            _isLeavingPage = false;
        }
    }

    public void OnEnter()
    {
        _isLeavingPage = false;
        _stepCheck.CancelActiveCheck();
        _stepCheck.InvalidateNonQuotaPlatforms();

        _suppressAutoCheckTrigger = true;
        try
        {
            if (Catalog is not null && SelectedPlatform is { } platform)
            {
                Catalog.SelectedPlatform = platform;
            }

            if (Accounts is not null && SelectedPlatform is { } selectedPlatform)
            {
                Accounts.SelectedPlatform = selectedPlatform;
                Accounts.Load();
            }

            if (!_autosave.HasPendingWork && !_autosave.HasInvalidDrafts && !_autosave.HasFailedWrites)
            {
                Settings.ReloadDraft();
            }

            Accounts?.RefreshCredentialDependency();
            RefreshStepStates();
            SelectDefaultStepForSelectedPlatform();
        }
        finally
        {
            _suppressAutoCheckTrigger = false;
        }

        if (!IsAutomationSelected)
        {
            TriggerCurrentStepCheck(force: false);
        }
    }

    public void SetStepCheckStateForPreview(MultistreamStepCheckState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        _stepCheck.SetPreviewState(state);
    }

    [RelayCommand(CanExecute = nameof(CanRecheckCurrentStep), AllowConcurrentExecutions = true)]
    private Task RecheckCurrentStepAsync() => TriggerCurrentStepCheckAsync(force: true);

    private bool CanRecheckCurrentStep() =>
        !IsCurrentStepChecking
        && IsPlatformSelected
        && SelectedPlatform.HasValue
        && !(IsAccountsTabSelected && Accounts?.IsAuthorizing == true)
        && SelectedPlatformStep is MultistreamPlatformStep.Access or MultistreamPlatformStep.Accounts or MultistreamPlatformStep.Channels;

    [RelayCommand]
    public void SelectPlatform(MultistreamPlatformCard? card)
    {
        if (card is null)
        {
            return;
        }

        FlushPendingBeforeContextSwitch();
        if (ReferenceEquals(SelectedCard, card))
        {
            _suppressAutoCheckTrigger = true;
            try
            {
                IsAutomationSelected = false;
                SelectDefaultStepForSelectedPlatform();
            }
            finally
            {
                _suppressAutoCheckTrigger = false;
            }

            PlatformStepChanged?.Invoke(this, EventArgs.Empty);
            TriggerCurrentStepCheck(force: false);
            return;
        }

        SelectedCard = card;
        IsAutomationSelected = false;
    }

    [RelayCommand(CanExecute = nameof(CanSwitchPlatformStep))]
    public void SelectPlatformStep(MultistreamPlatformStep step)
    {
        SelectedPlatformStep = step;
    }

    [RelayCommand]
    private void OpenAccessTab()
    {
        if (!HasStep1)
        {
            return;
        }

        FlushPendingBeforeContextSwitch();
        SelectedPlatformStep = MultistreamPlatformStep.Access;
        IsAutomationSelected = false;
        Reveal(MultistreamSection.Parameters);
    }

    [RelayCommand]
    private void OpenAccountsTab()
    {
        if (!HasStep2)
        {
            return;
        }

        FlushPendingBeforeContextSwitch();
        SelectedPlatformStep = MultistreamPlatformStep.Accounts;
        IsAutomationSelected = false;
        Reveal(MultistreamSection.Accounts);
    }

    [RelayCommand]
    public void SelectAutomationTab(MultistreamAutomationTab tab)
    {
        if (SelectedAutomationTab != tab)
        {
            FlushPendingBeforeContextSwitch();
        }

        SelectedAutomationTab = tab;
    }

    [RelayCommand]
    public void OpenSelectedPlatformParameters()
    {
        if (!HasPlatformSettings)
        {
            return;
        }

        FlushPendingBeforeContextSwitch();
        SelectedPlatformStep = MultistreamPlatformStep.Access;
        IsAutomationSelected = false;
        Reveal(MultistreamSection.Parameters);
    }

    [RelayCommand]
    public void OpenSelectedPlatformBotAuth()
    {
        if (SelectedCard is null)
        {
            return;
        }

        FlushPendingBeforeContextSwitch();
        if (HasPlatformAccounts)
        {
            SelectedPlatformStep = MultistreamPlatformStep.Accounts;
            IsAutomationSelected = false;
            Reveal(MultistreamSection.Accounts);
        }
        else
        {
            SelectedPlatformStep = MultistreamPlatformStep.Channels;
            IsAutomationSelected = false;
            Reveal(MultistreamSection.BotAuthorization);
        }
    }

    [RelayCommand]
    public void OpenPlatform(StreamingPlatform platform)
    {
        var card = Cards.FirstOrDefault(candidate => candidate.Status.Platform == platform);
        if (card is not null)
        {
            FlushPendingBeforeContextSwitch();
            _suppressAutoCheckTrigger = true;
            try
            {
                IsAutomationSelected = false;
                SelectedCard = card;
                Catalog?.SelectActiveChannel();
                RefreshStepStates();
                if (HasStep1 && !IsStep1Complete)
                {
                    SelectedPlatformStep = MultistreamPlatformStep.Access;
                    Reveal(MultistreamSection.Parameters);
                }
                else if (card.Status.IsBlockedByDebugSession)
                {
                    SelectDefaultStepForSelectedPlatform();
                    Reveal(MultistreamSection.Platforms);
                }
                else if (HasStep2 && (!IsStep2Complete || card.Status.NeedsBotAuthorization))
                {
                    SelectedPlatformStep = MultistreamPlatformStep.Accounts;
                    Reveal(MultistreamSection.Accounts);
                }
                else if (card.Status.NeedsBotAuthorization)
                {
                    SelectedPlatformStep = MultistreamPlatformStep.Channels;
                    Reveal(MultistreamSection.BotAuthorization);
                }
                else
                {
                    SelectedPlatformStep = MultistreamPlatformStep.Channels;
                    Reveal(MultistreamSection.Channels);
                }
            }
            finally
            {
                _suppressAutoCheckTrigger = false;
            }

            TriggerCurrentStepCheck(force: false);
        }
    }

    internal void OpenPlatformFromOverview(StreamingPlatform platform) => OpenPlatform(platform);

    [RelayCommand]
    public void OpenOverview() => OverviewRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    public void OpenAutomation()
    {
        FlushPendingBeforeContextSwitch();
        IsAutomationSelected = true;
        Reveal(MultistreamSection.Automation);
    }

    internal void OpenProfileTargets(Guid? profileId)
    {
        OpenAutomation();
        SelectAutomationTab(MultistreamAutomationTab.Profiles);
        if (profileId is { } id
            && ProfilesBlocks is [{ Content: BroadcastProfilesSettingsSectionViewModel section }])
        {
            section.Profiles.OpenEditor(id);
        }
    }

    internal MultistreamSection TakeSectionRequest()
    {
        var requested = _requestedSection;
        _requestedSection = MultistreamSection.None;
        return requested;
    }

    private void Reveal(MultistreamSection section)
    {
        _requestedSection = section;
        SectionRequested?.Invoke(this, EventArgs.Empty);
    }

    private static bool IsPlatformLifecycleBlock(SettingsSectionBlockDescriptor block) =>
        block.Key.StartsWith("stream/lifecycle/", StringComparison.Ordinal);

    partial void OnSelectedCardChanged(MultistreamPlatformCard? oldValue, MultistreamPlatformCard? newValue)
    {
        FlushPendingBeforeContextSwitch();

        if (oldValue is not null)
        {
            oldValue.Status.PropertyChanged -= OnSelectedCardStatusChanged;
            if (oldValue.Controls is not null)
            {
                oldValue.Controls.StateChanged -= OnSelectedCardControlsChanged;
            }
        }

        if (newValue is not null)
        {
            newValue.Status.PropertyChanged += OnSelectedCardStatusChanged;
            if (newValue.Controls is not null)
            {
                newValue.Controls.StateChanged += OnSelectedCardControlsChanged;
            }

            if (Catalog is not null)
            {
                Catalog.SelectedPlatform = newValue.Status.Platform;
            }

            if (Accounts is not null)
            {
                Accounts.SelectedPlatform = newValue.Status.Platform;
                Accounts.Load();
            }
        }

        var wasSuppressed = _suppressAutoCheckTrigger;
        _suppressAutoCheckTrigger = true;
        try
        {
            SyncCardSelection();
            RefreshStepStates();
            SelectDefaultStepForSelectedPlatform();
        }
        finally
        {
            _suppressAutoCheckTrigger = wasSuppressed;
        }

        PlatformStepChanged?.Invoke(this, EventArgs.Empty);
        if (!wasSuppressed && !IsAutomationSelected)
        {
            TriggerCurrentStepCheck(force: false);
        }
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName is nameof(SettingsPageViewModel.HasChanges) or nameof(SettingsPageViewModel.IsSaving))
        {
            OnPropertyChanged(nameof(CanSwitchPlatformStep));
            SelectPlatformStepCommand.NotifyCanExecuteChanged();
            SaveCommand.NotifyCanExecuteChanged();
            RefreshStepStates();
        }
    }

    private void OnSettingsSaved(object? sender, EventArgs e)
    {
        Accounts?.RefreshCredentialDependency();
        RefreshStepStates();
    }

    private void OnCredentialDraftChanged(object? sender, EventArgs e)
    {
        RefreshStepStates();
    }

    private void OnCatalogEdited(object? sender, EventArgs e)
    {
        RefreshChannelCards();
        if (SelectedPlatform is { } platform)
        {
            Accounts?.RefreshIfPlatform(platform);
        }

        RefreshStepStates();
    }

    private void OnCatalogAccountsChanged(object? sender, StreamingPlatform platform)
    {
        Accounts?.RefreshIfPlatform(platform);
        RefreshStepStates();
    }

    private void OnCatalogStateChanged(StreamingPlatform platform)
    {
        RefreshChannelCards();
        Accounts?.RefreshIfPlatform(platform);
        RefreshStepStates();

        if (!_stepCheck.IsCheckingFor(platform, MultistreamPlatformStep.Channels))
        {
            _stepCheck.InvalidatePlatform(platform);
            if (!IsAutomationSelected && SelectedPlatform == platform)
            {
                TriggerCurrentStepCheck(force: false);
            }
        }
    }

    private void OnAccountsSectionChanged(object? sender, StreamingPlatform platform)
    {
        Catalog?.RefreshAccountOptions(platform);
        RefreshStepStates();
    }

    private void OnAccountStateChanged(StreamingPlatform platform)
    {
        Catalog?.RefreshAccountOptions(platform);
        RefreshStepStates();

        if (!_stepCheck.IsCheckingFor(platform, MultistreamPlatformStep.Accounts))
        {
            _stepCheck.InvalidatePlatform(platform);
            if (!IsAutomationSelected && SelectedPlatform == platform)
            {
                TriggerCurrentStepCheck(force: false);
            }
        }
    }

    private void OnAccountsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(PlatformAccountsSectionViewModel.IsAuthorizing))
        {
            RecheckCurrentStepCommand.NotifyCanExecuteChanged();
        }

        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName is nameof(PlatformAccountsSectionViewModel.AccountCount)
                or nameof(PlatformAccountsSectionViewModel.HasAccounts)
                or nameof(PlatformAccountsSectionViewModel.Step1DependencyNotice))
        {
            OnPropertyChanged(nameof(SelectedPlatformAccountCount));
            OnPropertyChanged(nameof(HasSelectedPlatformAccounts));
            RefreshStepStates();
        }

        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName == nameof(PlatformAccountsSectionViewModel.HasPendingManualEdits))
        {
            OnPropertyChanged(nameof(HasUnsavedChanges));
        }
    }

    private void OnAutosaveStatusChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(AutosaveStatus));
        OnPropertyChanged(nameof(AutosaveStatusText));
        OnPropertyChanged(nameof(AutosaveSeverity));
        OnPropertyChanged(nameof(HasAutosaveStatus));
        OnPropertyChanged(nameof(IsAutosaveBusy));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        SyncPlatformStepTabs();
    }

    private void OnAutosavePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName is nameof(MultistreamAutosaveCoordinator.HasPendingWork)
                or nameof(MultistreamAutosaveCoordinator.HasInvalidDrafts)
                or nameof(MultistreamAutosaveCoordinator.HasFailedWrites))
        {
            OnPropertyChanged(nameof(HasUnsavedChanges));
            SyncPlatformStepTabs();
        }
    }

    private void OnAutosaveSliceSaved(StreamingPlatform? platform)
    {
        Accounts?.RefreshCredentialDependency();
        RefreshStepStates();

        if (platform is { } changedPlatform)
        {
            _stepCheck.InvalidatePlatform(changedPlatform);
            if (!IsAutomationSelected && SelectedPlatform == changedPlatform)
            {
                TriggerCurrentStepCheck(force: false);
            }
        }
    }

    private void OnStepCheckStateChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(CurrentStepCheck));
        OnPropertyChanged(nameof(IsCurrentStepChecking));
        OnPropertyChanged(nameof(CanEditCurrentStep));
        OnPropertyChanged(nameof(HasCurrentStepCheck));
        OnPropertyChanged(nameof(IsIntegratedReadyActionVisible));
        OnPropertyChanged(nameof(IsStandaloneReadyBannerVisible));
        RecheckCurrentStepCommand.NotifyCanExecuteChanged();
    }

    private void OnSelectedCardStatusChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName is nameof(MultistreamPlatformRowViewModel.ShowConnectionAction)
                or nameof(MultistreamPlatformRowViewModel.NeedsBotAuthorization)
                or nameof(MultistreamPlatformRowViewModel.IsPlatformEnabled)
                or nameof(MultistreamPlatformRowViewModel.ChannelName)
                or nameof(MultistreamPlatformRowViewModel.ChannelCount))
        {
            NotifyHeaderActionsChanged();
            RefreshStepStates();
        }
    }

    private void OnSelectedCardControlsChanged(object? sender, EventArgs e)
    {
        NotifyHeaderActionsChanged();
        RefreshStepStates();
    }

    private void OnCatalogPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ChannelCatalogSettingsSectionViewModel.VisibleChannelCount))
        {
            RefreshChannelCards();
        }

        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName is nameof(ChannelCatalogSettingsSectionViewModel.VisibleChannelCount)
                or nameof(ChannelCatalogSettingsSectionViewModel.HasChannels)
                or nameof(ChannelCatalogSettingsSectionViewModel.SelectedChannel))
        {
            OnPropertyChanged(nameof(SelectedPlatformChannelCount));
            OnPropertyChanged(nameof(HasSelectedPlatformChannels));
            RefreshStepStates();
        }

        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName is nameof(ChannelCatalogSettingsSectionViewModel.HasPendingTextEdits)
                or nameof(ChannelCatalogSettingsSectionViewModel.HasPendingRoleVerification))
        {
            OnPropertyChanged(nameof(HasUnsavedChanges));
        }
    }

    private void RefreshChannelCards()
    {
        if (Catalog is null || SelectedCard?.Status is not { } platform || Catalog.SelectedPlatform != platform.Platform)
        {
            return;
        }

        foreach (var channel in Catalog.VisibleChannels)
        {
            var isActive = string.Equals(channel.ChannelId, platform.ActiveChannelId, StringComparison.Ordinal);
            var snapshot = platform.IsPlatformEnabled && !platform.IsChannelSwitchBlockedByDebug
                ? Status.GetChannelSnapshot(new(channel.Platform, channel.ChannelId))
                : null;
            var (status, stream, detail) = DescribeChannelBroadcast(platform, snapshot, isActive);
            var (text, severity) = status switch
            {
                StreamStatus.Online when stream?.ViewerCount > 0 =>
                    ($"В эфире · {stream.ViewerCount.ToString("N0", UiCulture.Russian)} зр.", StatusSeverity.Success),
                StreamStatus.Online => ("В эфире", StatusSeverity.Success),
                StreamStatus.Offline => ("Не в эфире", StatusSeverity.None),
                _ => ("Статус эфира неизвестен", StatusSeverity.Info),
            };
            channel.RuntimeStatus = new(text, severity, detail,
                isActive ? platform.ChatText : "Чат: не подключён",
                isActive ? platform.ChatSeverity : StatusSeverity.None);
        }
    }

    private static (StreamStatus Status, StreamInfo? Stream, string? Detail) DescribeChannelBroadcast(
        MultistreamPlatformRowViewModel platform, ChannelMonitoringSnapshot? snapshot, bool isActive)
    {
        if (platform.IsChannelSwitchBlockedByDebug || !platform.IsPlatformEnabled)
        {
            return (StreamStatus.Unknown, null, platform.IsChannelSwitchBlockedByDebug
                ? "Площадка работает в режиме отладки"
                : "Площадка выключена");
        }

        if (snapshot is { Availability: ChannelMonitoringAvailability.Active or ChannelMonitoringAvailability.Degraded,
            Status: not StreamStatus.Unknown })
        {
            return (snapshot.Status, snapshot.Stream, snapshot.Stream?.Title);
        }

        if (snapshot is null && isActive)
        {
            var current = platform.Source.StreamStatus.GetSnapshot();
            return (current.Status, current.Stream, current.Stream?.Title);
        }

        return (StreamStatus.Unknown, null, snapshot?.Detail
            ?? MultistreamPlatformRowViewModel.DescribeUnavailableReason(snapshot?.Reason));
    }

    private void NotifyHeaderActionsChanged()
    {
        OnPropertyChanged(nameof(ShowParametersButtonInHeader));
        OnPropertyChanged(nameof(ShowBotAuthButtonInHeader));
        OnPropertyChanged(nameof(HeaderSetupActionLabel));
    }

    internal void RefreshStepStates()
    {
        if (SelectedCard is not { } card)
        {
            IsStep1Complete = false;
            Step1SummaryText = string.Empty;
            IsStep2Complete = false;
            Step2SummaryText = string.Empty;
            IsStep3Complete = false;
            if (Catalog is not null)
            {
                Catalog.StepDependencyNotice = null;
                Catalog.SetPrerequisiteStep(null, null);
            }

            SyncPlatformStepTabs();
            NotifyStepVisibilityProperties();
            return;
        }

        var platform = card.Status.Platform;
        var readiness = HasStep1
            ? Settings.EvaluateStep1Readiness(platform)
            : new Step1ReadinessResult(true, null, null);
        var step1Ready = readiness.Ready;
        var step1Summary = readiness.Summary;
        var step1Missing = readiness.MissingReason;
        if (HasStep1 && card.Controls?.RequiresCardSetup == true && step1Ready)
        {
            step1Ready = false;
            step1Missing = $"Сохраните включение и параметры площадки на вкладке «{GetStepTitle(MultistreamPlatformStep.Access)}».";
        }

        IsStep1Complete = step1Ready;
        Step1SummaryText = step1Summary ?? "Доступ настроен";

        var (hasBotReady, hasBroadcasterScopeWarning, step2Summary) = ResolveAccountReadiness(card);
        var step2Ready = !HasStep2 || (step1Ready && hasBotReady && !hasBroadcasterScopeWarning);
        IsStep2Complete = step2Ready;
        Step2SummaryText = step2Summary;
        IsStep3Complete = HasVerifiedBotChannel();

        SyncPlatformStepTabs();

        var accessTitle = GetStepTitle(MultistreamPlatformStep.Access);
        var accountsTitle = GetStepTitle(MultistreamPlatformStep.Accounts);
        Accounts?.SetStep1Navigation(OpenAccessTabCommand, $"Открыть «{accessTitle}»");

        if (Catalog is not null && Catalog.SelectedPlatform == platform)
        {
            if (HasStep1 && !step1Ready)
            {
                Catalog.StepDependencyNotice = step1Missing
                    ?? Accounts?.Step1DependencyNotice
                    ?? $"Сначала заполните и сохраните вкладку «{accessTitle}», чтобы добавлять каналы и назначать роли.";
                Catalog.SetPrerequisiteStep($"Открыть «{accessTitle}»", OpenAccessTabCommand);
            }
            else if (HasStep2 && !step2Ready)
            {
                Catalog.StepDependencyNotice = hasBroadcasterScopeWarning
                    ? $"Проверьте права стримера на вкладке «{accountsTitle}»."
                    : $"Сначала войдите в аккаунт на вкладке «{accountsTitle}», чтобы назначать роли и проверять доступ.";
                Catalog.SetPrerequisiteStep($"Открыть «{accountsTitle}»", OpenAccountsTabCommand);
            }
            else
            {
                Catalog.StepDependencyNotice = null;
                Catalog.SetPrerequisiteStep(null, null);
            }
        }

        NotifyStepVisibilityProperties();
    }

    private void NotifyStepVisibilityProperties()
    {
        OnPropertyChanged(nameof(HasStep1));
        OnPropertyChanged(nameof(HasStep2));
        NotifyStepTabSelectionProperties();
        OnPropertyChanged(nameof(IsPlatformReadyBannerVisible));
        OnPropertyChanged(nameof(IsIntegratedReadyActionVisible));
        OnPropertyChanged(nameof(IsStandaloneReadyBannerVisible));
        OnPropertyChanged(nameof(PlatformReadyBannerText));
    }

    private void NotifyStepTabSelectionProperties()
    {
        OnPropertyChanged(nameof(IsAccessTabSelected));
        OnPropertyChanged(nameof(IsAccountsTabSelected));
        OnPropertyChanged(nameof(IsChannelsTabSelected));
        OnPropertyChanged(nameof(IsPlatformSettingsTabSelected));
        OnPropertyChanged(nameof(HasCurrentStepCheck));
        OnPropertyChanged(nameof(RecheckCurrentStepLabel));
        OnPropertyChanged(nameof(IsIntegratedReadyActionVisible));
        OnPropertyChanged(nameof(IsStandaloneReadyBannerVisible));
    }

    partial void OnIsStep1CompleteChanged(bool value) => SyncPlatformStepTabs();

    partial void OnIsStep2CompleteChanged(bool value) => SyncPlatformStepTabs();

    partial void OnIsStep3CompleteChanged(bool value) => SyncPlatformStepTabs();

    private void SelectDefaultStepForSelectedPlatform()
    {
        SelectedPlatformStep = GetDefaultStepForSelectedPlatform();
    }

    private MultistreamPlatformStep GetDefaultStepForSelectedPlatform()
    {
        if (SelectedCard is not { } card)
        {
            return MultistreamPlatformStep.None;
        }

        if (HasStep1 && !IsStep1Complete)
        {
            return MultistreamPlatformStep.Access;
        }

        if (HasStep2 && (!IsStep2Complete || card.Status.NeedsBotAuthorization))
        {
            return MultistreamPlatformStep.Accounts;
        }

        return MultistreamPlatformStep.Channels;
    }

    private MultistreamPlatformStep ResolveAvailableStep(MultistreamPlatformStep step)
    {
        if (SelectedCard is null)
        {
            return MultistreamPlatformStep.None;
        }

        return step switch
        {
            MultistreamPlatformStep.Access when HasStep1 => MultistreamPlatformStep.Access,
            MultistreamPlatformStep.Accounts when HasStep2 => MultistreamPlatformStep.Accounts,
            MultistreamPlatformStep.Channels => MultistreamPlatformStep.Channels,
            MultistreamPlatformStep.Settings when PlatformLifecycleSettings.Count > 0 => MultistreamPlatformStep.Settings,
            _ => GetDefaultStepForSelectedPlatform(),
        };
    }

    private string GetStepTitle(MultistreamPlatformStep step)
    {
        var option = PlatformStepTabs.FirstOrDefault(tab => tab.Step == step);
        if (option is not null)
        {
            return option.Title;
        }

        var index = 1;
        if (step == MultistreamPlatformStep.Access)
        {
            return "1. Доступ";
        }

        if (HasStep1)
        {
            index++;
        }

        if (step == MultistreamPlatformStep.Accounts)
        {
            return $"{index}. Аккаунты";
        }

        if (HasStep2)
        {
            index++;
        }

        return $"{index}. Каналы";
    }

    private void SyncPlatformStepTabs()
    {
        if (SelectedCard is null)
        {
            PlatformStepTabs.Clear();
            return;
        }

        List<(MultistreamPlatformStep Step, string AutomationId, string BaseTitle)> desired = [];
        if (HasStep1)
        {
            desired.Add((MultistreamPlatformStep.Access, "MultistreamStepTabAccess", "Доступ"));
        }

        if (HasStep2)
        {
            desired.Add((MultistreamPlatformStep.Accounts, "MultistreamStepTabAccounts", "Аккаунты"));
        }

        desired.Add((MultistreamPlatformStep.Channels, "MultistreamStepTabChannels", "Каналы"));
        if (PlatformLifecycleSettings.Count > 0)
        {
            desired.Add((MultistreamPlatformStep.Settings, "MultistreamStepTabSettings", "Настройки"));
        }

        var structureChanged = PlatformStepTabs.Count != desired.Count
            || PlatformStepTabs.Where((t, i) => t.Step != desired[i].Step).Any();

        if (structureChanged)
        {
            PlatformStepTabs.Clear();
            foreach (var item in desired)
            {
                PlatformStepTabs.Add(new(item.Step, item.AutomationId));
            }
        }

        var step1HasValidationError = SelectedPlatform is { } selectedPlatform
            && _autosave.HasValidationError(selectedPlatform);

        for (var i = 0; i < desired.Count; i++)
        {
            var tab = PlatformStepTabs[i];
            tab.Title = $"{i + 1}. {desired[i].BaseTitle}";
            switch (tab.Step)
            {
                case MultistreamPlatformStep.Access:
                    tab.IsComplete = IsStep1Complete;
                    tab.HasUnsavedChanges = false;
                    tab.HasValidationError = step1HasValidationError;
                    tab.BadgeCount = 0;
                    tab.Tooltip = step1HasValidationError
                        ? "Есть ошибки ввода – изменения не сохранены"
                        : IsStep1Complete && !string.IsNullOrWhiteSpace(Step1SummaryText)
                            ? Step1SummaryText
                            : null;
                    break;
                case MultistreamPlatformStep.Accounts:
                    tab.IsComplete = IsStep2Complete;
                    tab.HasUnsavedChanges = false;
                    tab.HasValidationError = false;
                    tab.BadgeCount = 0;
                    tab.Tooltip = IsStep2Complete && !string.IsNullOrWhiteSpace(Step2SummaryText)
                        ? Step2SummaryText
                        : null;
                    break;
                case MultistreamPlatformStep.Channels:
                    tab.IsComplete = IsStep3Complete;
                    tab.HasUnsavedChanges = false;
                    tab.HasValidationError = false;
                    tab.BadgeCount = SelectedPlatformChannelCount;
                    tab.Tooltip = SelectedPlatformChannelCount > 0
                        ? $"Каналов: {SelectedPlatformChannelCount}"
                        : null;
                    break;
            }
        }

        if (SelectedPlatformStep != MultistreamPlatformStep.None)
        {
            var resolved = ResolveAvailableStep(SelectedPlatformStep);
            if (resolved != _selectedPlatformStep)
            {
                _selectedPlatformStep = resolved;
                OnPropertyChanged(nameof(SelectedPlatformStep));
                NotifyStepTabSelectionProperties();
            }
            else if (structureChanged)
            {
                OnPropertyChanged(nameof(SelectedPlatformStep));
            }
        }
    }

    private bool HasVerifiedBotChannel()
    {
        if (Catalog is null || SelectedPlatform is not { } platform || Catalog.SelectedPlatform != platform)
        {
            return false;
        }

        return Catalog.VisibleChannels.Any(static channel =>
            channel.Roles.FirstOrDefault(static role => role.Role == PlatformAuthRole.Bot)
                is { HasAssignedAccount: true, NeedsVerification: false });
    }

    private (bool HasBotReady, bool HasBroadcasterScopeWarning, string Summary) ResolveAccountReadiness(
        MultistreamPlatformCard card)
    {
        var platform = card.Status.Platform;
        if (card.Status.NeedsBotAuthorization)
        {
            return (false, false, string.Empty);
        }

        if (Accounts is not null && Accounts.SupportsAccountsFor(platform) && Accounts.SelectedPlatform == platform)
        {
            var botAccount = Accounts.Accounts.FirstOrDefault(static account =>
                account.HasBotRole && account.BotBadgeSeverity is StatusSeverity.Success or StatusSeverity.Info);
            var broadcasterAccount = Accounts.Accounts.FirstOrDefault(static account =>
                account.HasBroadcasterRole && account.BroadcasterBadgeSeverity is StatusSeverity.Success or StatusSeverity.Info);
            var hasBot = botAccount is not null;
            var hasBroadcaster = broadcasterAccount is not null;
            var activePlatformChannel = _catalogStore?.GetActiveChannel(platform);
            var activeBroadcasterId = activePlatformChannel?.GetAccountAssignment(PlatformAuthRole.Broadcaster)?.Account.AccountId;
            var activeBroadcasterContextId = activePlatformChannel?.BroadcasterContextId;
            var relevantAccounts = !string.IsNullOrWhiteSpace(activeBroadcasterId)
                ? Accounts.Accounts.Where(a => string.Equals(a.AccountId, activeBroadcasterId, StringComparison.Ordinal))
                : Accounts.Accounts;

            var hasBroadcasterScopeWarning = relevantAccounts.Any(account =>
                account.Grants.Any(grant =>
                    grant.Role == PlatformAuthRole.Broadcaster
                    && grant.TokenStatusSeverity == StatusSeverity.Warning
                    && (string.IsNullOrWhiteSpace(activeBroadcasterContextId)
                        || string.Equals(grant.ContextId, activeBroadcasterContextId, StringComparison.Ordinal))));

            var summary = hasBroadcaster && broadcasterAccount is not null && botAccount is not null
                ? ReferenceEquals(botAccount, broadcasterAccount)
                    ? $"Бот и стример: {botAccount.DisplayName}"
                    : $"Бот: {botAccount.DisplayName}, стример: {broadcasterAccount.DisplayName}"
                : botAccount is not null
                    ? $"Бот: {botAccount.DisplayName}"
                    : "Аккаунты готовы";
            return (hasBot, hasBroadcasterScopeWarning, summary);
        }

        return (true, false, "Аккаунты готовы");
    }

    partial void OnIsAutomationSelectedChanged(bool value)
    {
        SyncCardSelection();
        if (value)
        {
            _stepCheck.CancelActiveCheck();
        }
        else if (!_suppressAutoCheckTrigger)
        {
            TriggerCurrentStepCheck(force: false);
        }
    }

    private void SyncCardSelection()
    {
        foreach (var card in Cards)
        {
            card.IsSelected = !IsAutomationSelected && ReferenceEquals(card, SelectedCard);
        }
    }

    private bool CanSave() => HasUnsavedChanges && !_autosave.Status.IsSaving;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private Task SaveAsync() => TrySaveUnsavedChangesAsync();

    public async Task<bool> TrySaveUnsavedChangesAsync()
    {
        await TryFlushBeforeLeaveAsync();
        if (_autosave.HasInvalidDrafts
            && HasStep1
            && SelectedPlatformStep != MultistreamPlatformStep.Access
            && SelectedPlatform is { } platform
            && _autosave.HasValidationError(platform))
        {
            SelectedPlatformStep = MultistreamPlatformStep.Access;
            Reveal(MultistreamSection.Parameters);
        }

        return !HasUnsavedChanges;
    }

    [RelayCommand]
    public void DiscardUnsavedChanges()
    {
        var currentStep = SelectedPlatformStep;
        _stepCheck.CancelActiveCheck();
        _autosave.DiscardInvalidDrafts();
        Accounts?.DiscardUnsavedManualEdits();
        Catalog?.FlushPendingEdits();
        Catalog?.DiscardPendingRoleVerifications();
        RefreshStepStates();
        OnPropertyChanged(nameof(HasUnsavedChanges));
        SelectedPlatformStep = ResolveAvailableStep(currentStep);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Settings.PropertyChanged -= OnSettingsPropertyChanged;
        Settings.SettingsSaved -= OnSettingsSaved;

        var (twitchDraft, youtubeDraft) = Settings.GetCredentialDrafts();
        if (twitchDraft is not null)
        {
            twitchDraft.SettingChanged -= OnCredentialDraftChanged;
        }

        if (youtubeDraft is not null)
        {
            youtubeDraft.SettingChanged -= OnCredentialDraftChanged;
        }

        if (Catalog is not null)
        {
            Catalog.PropertyChanged -= OnCatalogPropertyChanged;
            Catalog.Edited -= OnCatalogEdited;
            Catalog.AccountsChanged -= OnCatalogAccountsChanged;
            Catalog.CatalogStateChanged -= OnCatalogStateChanged;
            Status.ChannelStatesRefreshed -= RefreshChannelCards;
        }

        if (Accounts is not null)
        {
            Accounts.PropertyChanged -= OnAccountsPropertyChanged;
            Accounts.AccountsChanged -= OnAccountsSectionChanged;
            Accounts.AccountStateChanged -= OnAccountStateChanged;
        }

        if (SelectedCard is not null)
        {
            SelectedCard.Status.PropertyChanged -= OnSelectedCardStatusChanged;
            if (SelectedCard.Controls is not null)
            {
                SelectedCard.Controls.StateChanged -= OnSelectedCardControlsChanged;
            }
        }

        _autosave.StatusChanged -= OnAutosaveStatusChanged;
        _autosave.SliceSaved -= OnAutosaveSliceSaved;
        _autosave.PropertyChanged -= OnAutosavePropertyChanged;
        _autosave.Dispose();

        _stepCheck.StateChanged -= OnStepCheckStateChanged;
        _stepCheck.Dispose();
    }

    private void FlushPendingBeforeContextSwitch()
    {
        _stepCheck.CancelActiveCheck();
        Catalog?.FlushPendingEdits();
        if (_autosave.HasPendingWork || Accounts?.HasPendingManualEdits == true)
        {
            _ = UiAsync.RunGuardedAsync(FlushEditsAsync, OnBackgroundFlushFailure);
        }
    }

    private async Task FlushEditsAsync()
    {
        await _autosave.FlushAsync();
        if (Accounts is not null)
        {
            await Accounts.FlushManualEditsAsync();
        }

        Catalog?.FlushPendingEdits();
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    private void TriggerCurrentStepCheck(bool force)
    {
        if (_disposed || _suppressAutoCheckTrigger || _isLeavingPage)
        {
            return;
        }

        _ = UiAsync.RunGuardedAsync(
            () => TriggerCurrentStepCheckAsync(force),
            OnBackgroundStepCheckFailure);
    }

    internal async Task TriggerCurrentStepCheckAsync(bool force)
    {
        if (_disposed
            || _isLeavingPage
            || IsAutomationSelected
            || SelectedPlatform is not { } platform)
        {
            return;
        }

        if (SelectedPlatformStep is MultistreamPlatformStep.None or MultistreamPlatformStep.Settings)
        {
            _stepCheck.CancelActiveCheck();
            return;
        }

        if (!IsAccountsTabSelected || Accounts?.IsAuthorizing != true)
        {
            await _stepCheck.CheckStepAsync(platform, SelectedPlatformStep, force);
        }
    }

    private void OnBackgroundFlushFailure(Exception exception) =>
        _logger?.LogWarning(exception, "Ошибка сброса автосохранения страницы «Каналы и профили»");

    private void OnBackgroundStepCheckFailure(Exception exception) =>
        _logger?.LogWarning(exception, "Ошибка автопроверки шага страницы «Каналы и профили»");
}
