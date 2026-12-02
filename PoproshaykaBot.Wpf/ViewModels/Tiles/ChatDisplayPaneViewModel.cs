using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KeepShell.Services;
using MahApps.Metro.IconPacks;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.Infrastructure.Platforms;
using System.Windows.Input;

namespace PoproshaykaBot.Wpf.ViewModels.Tiles;

public enum ChatFallbackTone
{
    None = 0,
    Neutral = 1,
    Waiting = 2,
    Ended = 3,
    Error = 4,
    Disconnected = 5,
}

public sealed record ChatSwitchChannelOption(string ChannelId, string DisplayName, string Label, bool IsOnline);

public sealed partial class ChatDisplayPaneViewModel(
    IShellLauncher shellLauncher, IChatPlatformRegistry? platformRegistry, ISettingsStore? uiSettings = null) : ObservableObject
{
    private Func<string, string, Task>? _signInBrowserAsync;
    private Action<string, string>? _resetBrowserSession;
    private Func<ChatSwitchChannelOption, Task>? _switchChannelAsync;
    private ICommand? _setupCommand;
    private string? _setupActionText;
    private bool _supportsWebChatLogin;
    private bool _supportsDefaultBrowserSignIn;
    private bool _updatingAccounts;
    private StreamingPlatform? _accountsPlatform;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAccountChoices), nameof(HasBrowserSessionControls))]
    private IReadOnlyList<ChatDisplayAccountOption> _accountChoices = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSwitchChannelChoices), nameof(HasMultipleSwitchChannelChoices), nameof(FallbackActionCommand), nameof(FallbackActionText))]
    private IReadOnlyList<ChatSwitchChannelOption> _switchChannelChoices = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FallbackActionText))]
    [NotifyCanExecuteChangedFor(nameof(SwitchChannelCommand))]
    private ChatSwitchChannelOption? _selectedSwitchChannel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FallbackActionText))]
    [NotifyCanExecuteChangedFor(nameof(SwitchChannelCommand))]
    private bool _isSwitchingChannel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSignInBrowser), nameof(CanResetBrowserSession), nameof(HasBrowserSessionControls))]
    [NotifyCanExecuteChangedFor(nameof(SignInBrowserCommand), nameof(ResetBrowserSessionCommand))]
    private ChatDisplayAccountOption? _selectedAccount;

    [ObservableProperty]
    private string? _statusNotice;

    [ObservableProperty]
    private bool _isShown;

    [ObservableProperty]
    private bool _hasFallback;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FallbackActionCommand), nameof(FallbackActionText), nameof(HasSwitchChannelChoices), nameof(HasMultipleSwitchChannelChoices))]
    [NotifyCanExecuteChangedFor(nameof(SwitchChannelCommand))]
    private bool _runtimeMissing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FallbackActionCommand), nameof(FallbackActionText))]
    private Uri? _externalUri;

    [ObservableProperty]
    private string _fallbackHeading = string.Empty;

    [ObservableProperty]
    private string _fallbackDescription = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEndedFallback), nameof(IsWaitingFallback), nameof(IsErrorFallback), nameof(IsDisconnectedFallback), nameof(FallbackActionCommand), nameof(FallbackActionText))]
    private ChatFallbackTone _fallbackTone = ChatFallbackTone.Neutral;

    [ObservableProperty]
    private PackIconLucideKind _fallbackIcon = PackIconLucideKind.MessageSquareWarning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderTitle), nameof(HasChannelName))]
    private string? _channelName;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName), nameof(HeaderTitle), nameof(CanSignInBrowser), nameof(CanResetBrowserSession))]
    [NotifyCanExecuteChangedFor(nameof(SignInBrowserCommand), nameof(ResetBrowserSessionCommand))]
    private StreamingPlatform _platform;

    public string DisplayName => PlatformVisuals.GetDisplayName(Platform, platformRegistry);
    public bool HasChannelName => !string.IsNullOrWhiteSpace(ChannelName);
    public string HeaderTitle => HasChannelName ? $"{DisplayName} – {ChannelName}" : DisplayName;
    public bool IsEndedFallback => FallbackTone == ChatFallbackTone.Ended;
    public bool IsWaitingFallback => FallbackTone == ChatFallbackTone.Waiting;
    public bool IsErrorFallback => FallbackTone == ChatFallbackTone.Error;
    public bool IsDisconnectedFallback => FallbackTone == ChatFallbackTone.Disconnected;
    public bool HasSwitchChannelChoices => SwitchChannelChoices.Count > 0 && !RuntimeMissing;
    public bool HasMultipleSwitchChannelChoices => SwitchChannelChoices.Count > 1 && !RuntimeMissing;
    public bool HasBrowserSessionControls => HasAccountChoices || CanSignInBrowser || CanResetBrowserSession;
    public Uri? ChannelUri { get; private set; }
    public bool SupportsClutterBlocking { get; private set; }
    public bool AppliesPreferredColorScheme { get; private set; }

    public bool HasAccountChoices => AccountChoices.Count > 1;

    public bool CanSignInBrowser => SelectedAccount is { BrowserProfile: null } account
        && (account.Id.Length == 0 ? _supportsDefaultBrowserSignIn : _supportsWebChatLogin)
        && _signInBrowserAsync is not null;

    public bool CanResetBrowserSession => _supportsWebChatLogin
        && !string.IsNullOrWhiteSpace(SelectedAccount?.Id)
        && SelectedAccount.BrowserProfile is not null
        && _resetBrowserSession is not null;

    internal event Action? ChatAccountChanged;

    internal void SetBrowserSessionHandlers(
        bool supportsWebChatLogin,
        bool supportsDefaultBrowserSignIn,
        Func<string, string, Task>? signInBrowserAsync,
        Action<string, string>? resetBrowserSession)
    {
        _supportsWebChatLogin = supportsWebChatLogin;
        _supportsDefaultBrowserSignIn = supportsDefaultBrowserSignIn;
        _signInBrowserAsync = signInBrowserAsync;
        _resetBrowserSession = resetBrowserSession;
        OnPropertyChanged(nameof(CanSignInBrowser));
        OnPropertyChanged(nameof(CanResetBrowserSession));
        OnPropertyChanged(nameof(HasBrowserSessionControls));
        SignInBrowserCommand.NotifyCanExecuteChanged();
        ResetBrowserSessionCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanSignInBrowser))]
    private async Task SignInBrowserAsync()
    {
        if (!CanSignInBrowser || SelectedAccount is not { } account || _signInBrowserAsync is null)
        {
            return;
        }

        await _signInBrowserAsync(account.Id, account.Label);
    }

    [RelayCommand(CanExecute = nameof(CanResetBrowserSession))]
    private void ResetBrowserSession()
    {
        if (!CanResetBrowserSession || SelectedAccount is not { } account || _resetBrowserSession is null)
        {
            return;
        }

        _resetBrowserSession(account.Id, account.Label);
    }

    internal void SetAccounts(IPlatformAccountDirectory? directory, string defaultLabel)
    {
        var options = new List<ChatDisplayAccountOption> { new(string.Empty, defaultLabel, null) };
        foreach (var account in directory?.ListAccounts() ?? [])
        {
            var authorizations = account.Authorizations.Where(static grant => grant.HasToken || grant.ChatBrowserProfile is not null).ToArray();
            if (authorizations.Length == 0)
            {
                continue;
            }

            var browserProfile = authorizations.Select(grant => grant.ChatBrowserProfile).FirstOrDefault(profile => profile is not null);
            var roles = string.Join(", ", authorizations.Select(grant => PlatformAuthRoles.Describe(grant.Role)).Distinct(StringComparer.Ordinal));
            options.Add(new(account.Key.AccountId, $"{account.DisplayName} ({roles})", browserProfile));
        }

        if (_accountsPlatform == Platform && options.SequenceEqual(AccountChoices))
        {
            return;
        }

        var persistedId = uiSettings?.GetStringValue(AccountSettingKey)
            ?? (_accountsPlatform == Platform ? SelectedAccount?.Id : null);
        var previous = SelectedAccount;
        _updatingAccounts = true;
        try
        {
            AccountChoices = options;
            _accountsPlatform = Platform;
            SelectedAccount = options.Find(option => option.Id == persistedId) ?? options[0];
        }
        finally
        {
            _updatingAccounts = false;
        }

        ApplyAccountChange(previous, SelectedAccount);
    }

    private string AccountSettingKey => SettingsKeys.ChatTileAccountPrefix + Platform.ToString().ToLowerInvariant();

    partial void OnSelectedAccountChanged(ChatDisplayAccountOption? oldValue, ChatDisplayAccountOption? newValue)
    {
        if (_updatingAccounts || _accountsPlatform != Platform || newValue is null || !AccountChoices.Contains(newValue))
        {
            return;
        }

        uiSettings?.SetValue(AccountSettingKey, newValue.Id);
        ApplyAccountChange(oldValue, newValue);
    }

    private void ApplyAccountChange(ChatDisplayAccountOption? previous, ChatDisplayAccountOption? current)
    {
        if (previous?.Id != current?.Id)
        {
            StatusNotice = null;
        }

        if (previous?.BrowserProfile != current?.BrowserProfile)
        {
            ChatAccountChanged?.Invoke();
        }
    }

    public ICommand? FallbackActionCommand => RuntimeMissing ? OpenRuntimeDownloadCommand
        : _setupCommand ?? (HasSwitchChannelChoices && !IsDisconnectedFallback && _switchChannelAsync is not null
            ? SwitchChannelCommand
            : ExternalUri is not null ? OpenInBrowserCommand : null);

    public string? FallbackActionText => RuntimeMissing ? "Скачать WebView2 Runtime"
        : _setupActionText ?? (HasSwitchChannelChoices && !IsDisconnectedFallback && _switchChannelAsync is not null
            ? ResolveSwitchActionText()
            : ExternalUri is not null ? "Открыть в браузере" : null);

    internal void SetSwitchChannelChoices(
        IReadOnlyList<ChatSwitchChannelOption> choices,
        Func<ChatSwitchChannelOption, Task>? switchChannelAsync)
    {
        _switchChannelAsync = switchChannelAsync;

        var sameSet = HasSameSwitchChannelIdentity(SwitchChannelChoices, choices);
        if (!sameSet)
        {
            var previousId = SelectedSwitchChannel?.ChannelId;
            SwitchChannelChoices = choices;
            SelectedSwitchChannel = choices.FirstOrDefault(c => string.Equals(c.ChannelId, previousId, StringComparison.Ordinal))
                ?? choices.FirstOrDefault(static c => c.IsOnline)
                ?? (choices.Count > 0 ? choices[0] : null);
        }

        SwitchChannelCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(FallbackActionCommand));
        OnPropertyChanged(nameof(FallbackActionText));
    }

    private static bool HasSameSwitchChannelIdentity(
        IReadOnlyList<ChatSwitchChannelOption> current,
        IReadOnlyList<ChatSwitchChannelOption> next)
    {
        if (current.Count != next.Count)
        {
            return false;
        }

        for (var i = 0; i < current.Count; i++)
        {
            if (!string.Equals(current[i].ChannelId, next[i].ChannelId, StringComparison.Ordinal)
                || !string.Equals(current[i].DisplayName, next[i].DisplayName, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private string ResolveSwitchActionText()
    {
        if (IsSwitchingChannel)
        {
            return "Переключение…";
        }

        if (SwitchChannelChoices.Count == 1)
        {
            return $"Переключить на «{SwitchChannelChoices[0].DisplayName}»";
        }

        return "Переключить канал";
    }

    private bool CanSwitchChannel() =>
        !IsSwitchingChannel
        && !RuntimeMissing
        && SelectedSwitchChannel is not null
        && _switchChannelAsync is not null;

    [RelayCommand(CanExecute = nameof(CanSwitchChannel))]
    private async Task SwitchChannelAsync()
    {
        if (!CanSwitchChannel() || SelectedSwitchChannel is not { } target || _switchChannelAsync is null)
        {
            return;
        }

        await _switchChannelAsync(target);
    }

    internal bool SetTarget(
        StreamingPlatform platform,
        Uri? channelUri,
        Uri? externalUri,
        bool shown,
        bool supportsClutterBlocking = false,
        bool appliesPreferredColorScheme = false,
        string? unavailableHeading = null,
        string? unavailableDescription = null,
        ICommand? setupCommand = null,
        string? setupActionText = null,
        string? channelName = null,
        ChatFallbackTone fallbackTone = ChatFallbackTone.Neutral,
        PackIconLucideKind fallbackIcon = PackIconLucideKind.MessageSquareWarning)
    {
        ExternalUri = externalUri;
        _setupCommand = setupCommand;
        _setupActionText = setupActionText;
        SupportsClutterBlocking = supportsClutterBlocking;
        AppliesPreferredColorScheme = appliesPreferredColorScheme;
        ChannelName = string.IsNullOrWhiteSpace(channelName) ? null : channelName.Trim();
        var changed = IsShown != shown || Platform != platform || ChannelUri != channelUri;
        if (changed)
        {
            StatusNotice = null;
            RuntimeMissing = false;
        }

        IsShown = shown;
        Platform = platform;
        ChannelUri = channelUri;
        if (shown && !RuntimeMissing)
        {
            HasFallback = channelUri is null;
            if (channelUri is null)
            {
                FallbackHeading = unavailableHeading ?? "Чат эфира недоступен";
                FallbackDescription = unavailableDescription ?? "Чат появится, когда у выбранного канала начнётся эфир с доступным чатом.";
                FallbackTone = fallbackTone;
                FallbackIcon = fallbackIcon;
            }
            else
            {
                FallbackTone = ChatFallbackTone.None;
            }
        }

        OnPropertyChanged(nameof(FallbackActionCommand));
        OnPropertyChanged(nameof(FallbackActionText));
        return changed;
    }

    internal void ShowRuntimeMissingFallback()
    {
        HasFallback = true;
        RuntimeMissing = true;
        FallbackHeading = "Требуется Microsoft Edge WebView2 Runtime";
        FallbackDescription = "Установите его, чтобы открыть чат в приложении.";
        FallbackTone = ChatFallbackTone.Error;
        FallbackIcon = PackIconLucideKind.MessageSquareWarning;
    }

    internal void ShowGenericFallback()
    {
        HasFallback = true;
        RuntimeMissing = false;
        FallbackHeading = $"Не удалось открыть чат {DisplayName}";
        FallbackDescription = ExternalUri is not null ? "Откройте чат в браузере или попробуйте обновить его."
            : "Попробуйте обновить чат. Подробности – в журнале.";
        FallbackTone = ChatFallbackTone.Error;
        FallbackIcon = PackIconLucideKind.MessageSquareWarning;
    }

    [RelayCommand]
    private void OpenInBrowser()
    {
        if (ExternalUri is not null)
        {
            shellLauncher.Open(ExternalUri.AbsoluteUri);
        }
    }

    [RelayCommand]
    private void OpenRuntimeDownload() => shellLauncher.Open("https://go.microsoft.com/fwlink/p/?LinkId=2124703");
}

public sealed record ChatDisplayAccountOption(
    string Id, string Label, PlatformChatBrowserProfile? BrowserProfile);
