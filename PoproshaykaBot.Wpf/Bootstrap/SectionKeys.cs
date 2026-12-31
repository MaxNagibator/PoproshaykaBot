namespace PoproshaykaBot.Wpf.Bootstrap;

public static class SectionKeys
{
    public const string Overview = "overview";
    public const string Multistream = "multistream";
    public const string Users = "users";
    public const string Streams = "streams";
    public const string Donations = "donations";
    public const string Commands = "commands";
    public const string Bot = "bot";
    public const string BotMessages = Bot + ":messages";
    public const string BotFarewell = BotMessages + ":farewell";
    public const string BotBroadcastEditor = BotMessages + ":edit";
    public const string Logs = "logs";
    public const string Diagnostics = "diagnostics";
    public const string Settings = "settings";

    public const string SelectedSuffix = ":selected";
    public const string CardsSuffix = ":cards";
    public const string HiddenSuffix = ":hidden";
    public const string ParamsSuffix = ":params";
    public const string ObsSuffix = ":obs";
    public const string ObsFullSuffix = ":obs-full";
    public const string ObsMicActiveSuffix = ":obs-mic-active";
    public const string ObsMicMutedSuffix = ":obs-mic-muted";
    public const string ObsReconnectingSuffix = ":obs-reconnecting";
    public const string ChatWaitingSuffix = ":chat-waiting";
    public const string ChatEndedSuffix = ":chat-ended";
    public const string ChatCollapsedSuffix = ":chat-collapsed";
    public const string EditSuffix = ":edit";
    public const string ReadySuffix = ":ready";
    public const string YouTubeEmptySuffix = ":youtube-empty";
    public const string CompactSuffix = ":compact";
    public const string CompactTrialSuffix = ":compact-trial";
    public const string WideSuffix = ":wide";

    public const string UsersSelected = Users + SelectedSuffix;
    public const string StreamsSelected = Streams + SelectedSuffix;
    public const string StreamsCards = Streams + CardsSuffix;
    public const string StreamsHidden = Streams + HiddenSuffix;
    public const string CommandsSelected = Commands + SelectedSuffix;
    public const string CommandsParams = Commands + ParamsSuffix;
    public const string OverviewObs = Overview + ObsSuffix;
    public const string OverviewObsFull = Overview + ObsFullSuffix;
    public const string OverviewObsMicActive = Overview + ObsMicActiveSuffix;
    public const string OverviewObsMicMuted = Overview + ObsMicMutedSuffix;
    public const string OverviewObsReconnecting = Overview + ObsReconnectingSuffix;
    public const string OverviewChatWaiting = Overview + ChatWaitingSuffix;
    public const string OverviewChatEnded = Overview + ChatEndedSuffix;
    public const string OverviewChatCollapsed = Overview + ChatCollapsedSuffix;
    public const string OverviewEdit = Overview + EditSuffix;
    public const string OverviewYouTubeEmpty = Overview + YouTubeEmptySuffix;
    public const string OverviewCompact = Overview + CompactSuffix;
    public const string OverviewCompactTrial = Overview + CompactTrialSuffix;
    public const string OverviewWide = Overview + WideSuffix;
    public const string MultistreamReady = Multistream + ReadySuffix;
    public const string MultistreamTwitchStep1 = Multistream + ":twitch-step1";
    public const string MultistreamTwitchStep2 = Multistream + ":twitch-step2";
    public const string MultistreamTwitchStep3 = Multistream + ":twitch-step3";
    public const string MultistreamTwitchSettings = Multistream + ":twitch-settings";
    public const string MultistreamAccountsChecking = Multistream + ":accounts-checking";
    public const string MultistreamYouTubeStep1 = Multistream + ":youtube-step1";
    public const string MultistreamYouTubeStep2 = Multistream + ":youtube-step2";
    public const string MultistreamYouTubeStep3Multi = Multistream + ":youtube-step3-multi";
    public const string MultistreamYouTubeSettings = Multistream + ":youtube-settings";
    public const string MultistreamYouTubeError = Multistream + ":youtube-error";
    public const string MultistreamAutomationProfiles = Multistream + ":automation-profiles";
    public const string MultistreamAutomationRules = Multistream + ":automation-rules";
    public const string MultistreamAutomationGroups = Multistream + ":automation-groups";

    public const string OverviewRailChats = Overview + ":rail-chats";

    public const string SettingsBasic = Settings + ":basic";
    public const string SettingsChat = Settings + ":chat";
    public const string SettingsObs = Settings + ":obs";
    public const string SettingsStream = Settings + ":stream";
    public const string SettingsRanks = Settings + ":ranks";
    public const string SettingsDashboard = Settings + ":dashboard";
    public const string SettingsUpdate = Settings + ":update";
    public const string SettingsDebug = Settings + ":debug";
    public const string SettingsMcp = Settings + ":mcp";
    public const string SettingsAppearance = Settings + ":appearance";
    public const string SettingsMisc = Settings + ":misc";

    public const string FullPreset = "full";

    public static IReadOnlyList<string> All { get; } = [Overview, Multistream, Users, Streams, Donations, Bot, Logs, Diagnostics, Settings];

    public static IReadOnlyList<string> SettingsSectionKeys { get; } =
    [
        "basic",
        "chat",
        "obs",
        "stream",
        "ranks",
        "dashboard",
        "update",
        "debug",
        "mcp",
        "appearance",
        "misc",
    ];

    public static IReadOnlyList<string> SettingsSections { get; } =
    [
        SettingsBasic,
        SettingsChat,
        SettingsObs,
        SettingsStream,
        SettingsRanks,
        SettingsDashboard,
        SettingsUpdate,
        SettingsDebug,
        SettingsMcp,
        SettingsAppearance,
        SettingsMisc,
    ];

    public static IReadOnlyList<string> MultistreamCases { get; } =
    [
        MultistreamTwitchStep1,
        MultistreamTwitchStep2,
        MultistreamTwitchStep3,
        MultistreamTwitchSettings,
        MultistreamAccountsChecking,
        MultistreamReady,
        MultistreamYouTubeStep1,
        MultistreamYouTubeStep2,
        MultistreamYouTubeStep3Multi,
        MultistreamYouTubeSettings,
        MultistreamYouTubeError,
        MultistreamAutomationProfiles,
        MultistreamAutomationRules,
        MultistreamAutomationGroups,
    ];

    public static IReadOnlyList<string> Selected { get; } = [UsersSelected, StreamsSelected, CommandsSelected];

    public static IReadOnlyList<string> Cards { get; } = [StreamsCards];

    public static IReadOnlyList<string> Hidden { get; } = [StreamsHidden];

    public static IReadOnlyList<string> Params { get; } = [CommandsParams];

    public static IReadOnlyList<string> Obs { get; } =
    [
        OverviewObs,
        OverviewObsFull,
        OverviewObsMicActive,
        OverviewObsMicMuted,
        OverviewObsReconnecting,
    ];

    public static IReadOnlyList<string> Chat { get; } =
    [
        OverviewChatWaiting,
        OverviewChatEnded,
        OverviewChatCollapsed,
    ];

    public static IReadOnlyList<string> Edit { get; } = [OverviewEdit];

    public static IReadOnlyList<string> Full { get; } =
    [
        .. All,
        .. Obs,
        .. Chat,
        OverviewYouTubeEmpty,
        .. Edit,
        OverviewCompact,
        OverviewCompactTrial,
        OverviewWide,
        OverviewRailChats,
        .. MultistreamCases,
        .. Selected,
        .. Cards,
        .. Hidden,
        Commands,
        .. Params,
        BotMessages,
        BotBroadcastEditor,
        BotFarewell,
        .. SettingsSections,
        .. GalleryDialogs.All.Select(static dialog => dialog.Key),
    ];

    public static IReadOnlyDictionary<string, string> LegacyTitles { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Обзор"] = Overview,
        ["Мультистрим"] = Multistream,
        ["Каналы и профили"] = Multistream,
        ["Пользователи"] = Users,
        ["История стримов"] = Streams,
        ["Команды"] = Commands,
        ["Логи"] = Logs,
        ["Настройки"] = Settings,
    };

    public static bool IsSelectedCase(string key)
    {
        ArgumentNullException.ThrowIfNull(key);

        return Selected.Contains(key, StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsCardsCase(string key)
    {
        ArgumentNullException.ThrowIfNull(key);

        return Cards.Contains(key, StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsHiddenCase(string key)
    {
        ArgumentNullException.ThrowIfNull(key);

        return Hidden.Contains(key, StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsParamsCase(string key)
    {
        ArgumentNullException.ThrowIfNull(key);

        return Params.Contains(key, StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsObsCase(string key)
    {
        ArgumentNullException.ThrowIfNull(key);

        return Obs.Contains(key, StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsChatCase(string key)
    {
        ArgumentNullException.ThrowIfNull(key);

        return Chat.Contains(key, StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsEditCase(string key)
    {
        ArgumentNullException.ThrowIfNull(key);

        return Edit.Contains(key, StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsMultistreamCase(string key)
    {
        ArgumentNullException.ThrowIfNull(key);

        return MultistreamCases.Contains(key, StringComparer.OrdinalIgnoreCase);
    }

    public static bool IsSettingsSectionCase(string key)
    {
        ArgumentNullException.ThrowIfNull(key);

        return SettingsSections.Contains(key, StringComparer.OrdinalIgnoreCase);
    }

    public static bool TryGetSettingsSection(string key, out string sectionKey)
    {
        ArgumentNullException.ThrowIfNull(key);

        var match = SettingsSections.FirstOrDefault(known => string.Equals(known, key, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            sectionKey = match[(Settings.Length + 1)..];
            return true;
        }

        sectionKey = string.Empty;
        return false;
    }

    public static string PageOf(string key)
    {
        ArgumentNullException.ThrowIfNull(key);

        if (IsObsCase(key)
            || IsChatCase(key)
            || IsEditCase(key)
            || string.Equals(key, OverviewYouTubeEmpty, StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, OverviewCompact, StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, OverviewCompactTrial, StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, OverviewWide, StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, OverviewRailChats, StringComparison.OrdinalIgnoreCase))
        {
            return Overview;
        }

        if (IsMultistreamCase(key))
        {
            return Multistream;
        }

        if (IsSettingsSectionCase(key))
        {
            return Settings;
        }

        if (string.Equals(key, BotMessages, StringComparison.OrdinalIgnoreCase) || string.Equals(key, BotBroadcastEditor, StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, BotFarewell, StringComparison.OrdinalIgnoreCase))
        {
            return Bot;
        }

        if (IsSelectedCase(key))
        {
            return key[..^SelectedSuffix.Length];
        }

        if (IsCardsCase(key))
        {
            return key[..^CardsSuffix.Length];
        }

        if (IsParamsCase(key))
        {
            return key[..^ParamsSuffix.Length];
        }

        return IsHiddenCase(key) ? key[..^HiddenSuffix.Length] : key;
    }
}
