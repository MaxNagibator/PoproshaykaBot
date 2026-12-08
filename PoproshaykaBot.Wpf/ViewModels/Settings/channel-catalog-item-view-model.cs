using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KeepShell.ViewModels;
using PoproshaykaBot.Core.Obs;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Streaming;

namespace PoproshaykaBot.Wpf.ViewModels.Settings;

public sealed record ChannelCardStatus(
    string BroadcastText,
    StatusSeverity BroadcastSeverity,
    string? BroadcastDetails,
    string ChatText,
    StatusSeverity ChatSeverity);

public sealed partial class ChannelCatalogItemViewModel : ObservableObject
{
    private readonly Action _onEdited;
    private readonly Action _onTextEdited;
    private readonly Func<ChannelCatalogItemViewModel, Task> _setActive;
    private readonly Func<ChannelCatalogItemViewModel, Task> _remove;
    private readonly Action<ChannelCatalogItemViewModel>? _copyChannelId;
    private readonly List<string> _aliases;
    private readonly Dictionary<string, string> _parameters;
    private readonly string _channelUrl;
    private string _savedDisplayName;
    private string _savedHandle;
    private bool _savedMonitoring;
    private string _savedObsOutputName;
    private bool _suppressTextDebounce;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutomationSummary))]
    private string _displayName;

    [ObservableProperty]
    private string _handle;

    [ObservableProperty]
    private bool _monitoringEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasObsOutput), nameof(AutomationSummary))]
    private string _obsOutputName;

    [ObservableProperty]
    private string? _obsOutputDuplicateWarning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutomationSummary))]
    private bool _isActive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutomationSummary))]
    private bool _isPreselectedNext;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutomationSummary))]
    private ChannelCardStatus _runtimeStatus = new("Статус эфира неизвестен", StatusSeverity.Info, null, "Чат: не подключён", StatusSeverity.None);

    [ObservableProperty]
    private bool _isIdCopied;

    public ChannelCatalogItemViewModel(
        ChannelCatalogEntry entry,
        bool isActive,
        bool supportsMonitoring,
        Action onEdited,
        Func<ChannelCatalogItemViewModel, ChannelAccountRoleViewModel, Task> verifyAsync,
        Func<ChannelCatalogItemViewModel, ChannelAccountRoleViewModel, Task> authorizeAsync,
        Func<ChannelCatalogItemViewModel, Task> setActive,
        Func<ChannelCatalogItemViewModel, Task> remove,
        Action? onTextEdited = null,
        Action<ChannelCatalogItemViewModel>? copyChannelId = null)
    {
        Platform = entry.Platform;
        ChannelId = entry.ChannelId;
        SupportsMonitoring = supportsMonitoring;
        _channelUrl = entry.ChannelUrl;
        _aliases = [.. entry.KnownAliases];
        _parameters = new(entry.Parameters, StringComparer.Ordinal);
        _onEdited = onEdited;
        _onTextEdited = onTextEdited ?? onEdited;
        _setActive = setActive;
        _remove = remove;
        _copyChannelId = copyChannelId;

        _displayName = string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.ChannelId : entry.DisplayName;
        _handle = entry.Handle;
        _monitoringEnabled = entry.MonitoringEnabled;
        _obsOutputName = entry.ObsOutputName ?? string.Empty;
        _savedDisplayName = _displayName;
        _savedHandle = _handle;
        _savedMonitoring = _monitoringEnabled;
        _savedObsOutputName = _obsOutputName;
        _isActive = isActive;
        Roles =
        [
            new(entry, PlatformAuthRole.Bot, onEdited, role => verifyAsync(this, role), role => authorizeAsync(this, role)),
            new(entry, PlatformAuthRole.Broadcaster, onEdited, role => verifyAsync(this, role), role => authorizeAsync(this, role)),
        ];
        foreach (var role in Roles)
        {
            role.PropertyChanged += (_, _) => NotifyRoleSummaries();
        }
    }

    public StreamingPlatform Platform { get; }

    public string ChannelId { get; }

    public bool SupportsMonitoring { get; }

    public bool HasObsOutput => !string.IsNullOrWhiteSpace(ObsOutputName);

    public IReadOnlyList<ChannelAccountRoleViewModel> Roles { get; }

    public string BotSummaryText => DescribeRoleSummary(Roles[0], "Бот", emptyLabel: "не назначен").Text;

    public StatusSeverity BotSummarySeverity => DescribeRoleSummary(Roles[0], "Бот", emptyLabel: "не назначен").Severity;

    public string BroadcasterSummaryText => DescribeRoleSummary(Roles[1], "Стример", emptyLabel: "–").Text;

    public StatusSeverity BroadcasterSummarySeverity => DescribeRoleSummary(Roles[1], "Стример", emptyLabel: "–").Severity;

    public string MonitoringSummaryText => MonitoringEnabled ? "Фоновый мониторинг: вкл." : "Фоновый мониторинг: выкл.";

    public string AutomationSummary => string.Join(", ", new[]
    {
        DisplayName,
        IsActive ? "Активный" : null,
        IsPreselectedNext ? "Следующий" : null,
        RuntimeStatus.BroadcastText,
        RuntimeStatus.ChatText,
        BotSummaryText,
        BroadcasterSummaryText,
        SupportsMonitoring ? MonitoringSummaryText : null,
        HasObsOutput ? $"Выход OBS: {ObsOutputName.Trim()}" : null,
    }.Where(static part => !string.IsNullOrWhiteSpace(part)));

    internal bool IsNew { get; set; }

    private void NotifyRoleSummaries()
    {
        OnPropertyChanged(nameof(BotSummaryText));
        OnPropertyChanged(nameof(BotSummarySeverity));
        OnPropertyChanged(nameof(BroadcasterSummaryText));
        OnPropertyChanged(nameof(BroadcasterSummarySeverity));
        OnPropertyChanged(nameof(AutomationSummary));
    }

    private static (string Text, StatusSeverity Severity) DescribeRoleSummary(
        ChannelAccountRoleViewModel role, string label, string emptyLabel)
    {
        if (!role.CanManageAccount)
        {
            return (string.Empty, StatusSeverity.None);
        }

        if (string.IsNullOrWhiteSpace(role.AccountId))
        {
            return ($"{label}: {emptyLabel}", role.Role == PlatformAuthRole.Bot ? StatusSeverity.Warning : StatusSeverity.None);
        }

        var name = role.AccountDisplayName ?? role.AccountId;
        if (!role.NeedsVerification && role.StatusSeverity == StatusSeverity.Success)
        {
            return ($"{label}: {name} ✓", StatusSeverity.Success);
        }

        var severity = role.StatusSeverity == StatusSeverity.None && role.NeedsVerification
            ? StatusSeverity.Warning
            : role.StatusSeverity;
        return ($"{label}: {name}", severity);
    }

    internal void AcceptEdits()
    {
        IsNew = false;
        _savedDisplayName = DisplayName;
        _savedHandle = Handle;
        _savedMonitoring = MonitoringEnabled;
        _savedObsOutputName = ObsOutputName;
        foreach (var role in Roles)
        {
            if (role.IsEdited && !role.IsPendingVerification)
            {
                role.AcceptEdits();
            }
        }
    }

    internal void ApplyEditsTo(ChannelCatalogEntry current)
    {
        if (IsNew || DisplayName != _savedDisplayName)
        {
            current.DisplayName = DisplayName.Trim();
        }

        if (IsNew || Handle != _savedHandle)
        {
            current.Handle = Handle.Trim();
        }

        if (IsNew || MonitoringEnabled != _savedMonitoring)
        {
            current.MonitoringEnabled = MonitoringEnabled;
        }

        if (IsNew || ObsOutputName != _savedObsOutputName)
        {
            current.ObsOutputName = ObsOutputNames.NormalizeBinding(ObsOutputName);
        }

        foreach (var role in Roles.Where(role => (IsNew || role.IsEdited) && !role.IsPendingVerification))
        {
            role.ApplyTo(current);
        }
    }

    public ChannelCatalogEntry ToEntry(bool includePendingRoles = true)
    {
        var entry = new ChannelCatalogEntry
        {
            Platform = Platform,
            ChannelId = ChannelId,
            DisplayName = DisplayName.Trim(),
            Handle = Handle.Trim(),
            ChannelUrl = _channelUrl,
            KnownAliases = [.. _aliases],
            IsConfigured = true,
            MonitoringEnabled = MonitoringEnabled,
            ObsOutputName = ObsOutputNames.NormalizeBinding(ObsOutputName),
            Parameters = new(_parameters, StringComparer.Ordinal),
        };
        foreach (var role in Roles.Where(role => includePendingRoles || !role.IsPendingVerification))
        {
            role.ApplyTo(entry);
        }
        return entry;
    }

    partial void OnDisplayNameChanged(string value) => _onTextEdited();
    partial void OnHandleChanged(string value) => _onTextEdited();
    partial void OnMonitoringEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(MonitoringSummaryText));
        OnPropertyChanged(nameof(AutomationSummary));
        _onEdited();
    }

    partial void OnObsOutputNameChanged(string value)
    {
        if (!_suppressTextDebounce)
        {
            _onTextEdited();
        }
    }

    [RelayCommand]
    private void ClearObsOutput()
    {
        _suppressTextDebounce = true;
        try
        {
            ObsOutputName = string.Empty;
        }
        finally
        {
            _suppressTextDebounce = false;
        }

        _onEdited();
    }

    [RelayCommand]
    private void CopyChannelId() => _copyChannelId?.Invoke(this);

    [RelayCommand]
    private Task MakeActiveAsync() => _setActive(this);

    [RelayCommand]
    private Task RemoveAsync() => _remove(this);

}
