using KeepShell.Updates;
using KeepShell.Updates.Wpf;
using KeepShell.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Twitch.Auth;
using PoproshaykaBot.Core.Twitch.Chat;
using PoproshaykaBot.Core.Users;
using PoproshaykaBot.Core.YouTube;
using PoproshaykaBot.Core.YouTube.Auth;
using PoproshaykaBot.Wpf.ViewModels;
using PoproshaykaBot.Wpf.ViewModels.Dialogs;
using PoproshaykaBot.Wpf.ViewModels.Settings;
using System.IO;

namespace PoproshaykaBot.Wpf.Bootstrap;

internal static class GalleryFixtures
{
    private const string TwitchBroadcasterId = "1001";
    private const string TwitchBotId = "1002";
    private const string YouTubeMainChannelId = "UC_gallery_main";
    private const string YouTubeSecondChannelId = "UC_gallery_bob217";
    private const string YouTubeThirdChannelId = "UC_gallery_archive";
    private const string YouTubeBotChannelId = "UC_gallery_bot";

    public static IDialogViewModel CreateTransferPointsDialog(IServiceProvider services)
    {
        var userStatistics = services.GetRequiredService<IUserStatisticsRepository>();
        var channelCatalog = services.GetService<ChannelCatalogStore>();
        var pointTerm = services.GetRequiredService<SettingsManager>().Current.Ranks.PointTerm;
        var dialogService = services.GetRequiredService<IDialogService>();

        var hasSources = UserStatisticsChannelCatalog.BuildChannels(
            userStatistics,
            channelCatalog,
            includeCatalogChannels: false,
            out _).Count > 0 || userStatistics.GetUnattributedPlatforms().Count > 0;

        if (hasSources)
        {
            return new TransferPointsDialogViewModel(
                userStatistics,
                services.GetRequiredService<PointsTransferService>(),
                channelCatalog,
                pointTerm,
                dialogService);
        }

        var previewRepo = new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance);
        var twitchChannel = new ChannelKey(StreamingPlatform.Twitch, TwitchBroadcasterId);
        var youtubeChannel = new ChannelKey(StreamingPlatform.YouTube, YouTubeMainChannelId);

        previewRepo.SeedChannel(twitchChannel,
        [
            new() { UserId = "u_1", Name = "Alice", MessageCount = 124, BonusPoints = 450, PenaltyPoints = 20 },
            new() { UserId = "u_2", Name = "Bob217", MessageCount = 86, BonusPoints = 210 },
            new() { UserId = "u_3", Name = "StreamerFan", MessageCount = 42, BonusPoints = 95 },
        ]);
        previewRepo.SeedChannel(youtubeChannel,
        [
            new() { UserId = "yt_u_1", Name = "Alice YT", MessageCount = 30, BonusPoints = 80 },
        ]);

        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var transferService = new PointsTransferService(previewRepo, bus);
        var tempCatalogPath = Path.Combine(Path.GetTempPath(), $"poproshayka-gallery-transfer-{Guid.NewGuid():N}.json");
        try
        {
            var previewCatalog = new ChannelCatalogStore(filePath: tempCatalogPath);
            previewCatalog.Save(new ChannelsSettings
            {
                Channels =
                [
                    new() { Platform = StreamingPlatform.Twitch, ChannelId = TwitchBroadcasterId, DisplayName = "thevsakeeper", IsConfigured = true },
                    new() { Platform = StreamingPlatform.YouTube, ChannelId = YouTubeMainChannelId, DisplayName = "TheVSAKeeper Live", IsConfigured = true },
                ],
                Platforms =
                [
                    new() { Platform = StreamingPlatform.Twitch, ActiveChannelId = TwitchBroadcasterId },
                    new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = YouTubeMainChannelId },
                ],
            });

            return new TransferPointsDialogViewModel(
                previewRepo,
                transferService,
                previewCatalog,
                pointTerm,
                dialogService,
                PointsTransferSource.ForChannel(twitchChannel));
        }
        finally
        {
            if (File.Exists(tempCatalogPath))
            {
                File.Delete(tempCatalogPath);
            }
        }
    }

    public static IDialogViewModel CreateLinkAccountDialog()
    {
        var now = new DateTime(2026, 11, 20, 18, 0, 0, DateTimeKind.Utc);
        var accounts = new List<ViewerAccountRecord>
        {
            new() { Platform = StreamingPlatform.Twitch, UserId = "tw_101", Name = "thevsakeeper", FirstSeen = now.AddDays(-30), LastSeen = now },
            new() { Platform = StreamingPlatform.YouTube, UserId = "UC_viewer_1", Name = "TheVSAKeeper YT", FirstSeen = now.AddDays(-14), LastSeen = now.AddMinutes(-5) },
            new() { Platform = StreamingPlatform.YouTube, UserId = "UC_viewer_2", Name = "bob217", FirstSeen = now.AddDays(-10), LastSeen = now.AddHours(-2) },
            new() { Platform = StreamingPlatform.Twitch, UserId = "tw_102", Name = "moderator_alex", FirstSeen = now.AddDays(-7), LastSeen = now.AddDays(-1) },
        };

        var excluded = new HashSet<PlatformUserKey>
        {
            new(StreamingPlatform.Twitch, "tw_101"),
        };

        return new LinkAccountDialogViewModel("thevsakeeper", accounts, excluded);
    }

    public static IDialogViewModel CreateUpdateDetailsDialog()
    {
        var version = Version.Parse("3.2.0.1");
        var fileName = $"PoproshaykaBot-v{version}-x64-portable.exe";
        var candidate = new UpdateCandidate(
            version,
            "v3.2.0.1",
            new(KeepShell.Updates.UpdateKind.SingleFile, "x64", true, null, fileName, null, 68_157_440),
            "https://github.com/TheVSAKeeper/PoproshaykaBot/releases/download/v3.2.0.1/" + fileName,
            "https://github.com/TheVSAKeeper/PoproshaykaBot/releases/tag/v3.2.0.1",
            """
            ### Что нового
            - Поддержка мультистриминга Twitch и YouTube с независимым выбором активного канала.
            - Предпросмотр раскладки дашборда и улучшенная строка состояния.
            - Исправлены мелкие ошибки интерфейса и привязок.
            """);

        return UpdateDetailsDialogViewModel.ForCandidate(
            candidate,
            Version.Parse("3.1.0.15"),
            UpdateDeliveryMode.SingleFileSwap,
            isReadyToApply: false);
    }

    public static Action ApplyMultistreamCase(IServiceProvider services, MultistreamPageViewModel page, string caseKey)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(caseKey);

        var previousCard = page.SelectedCard;
        var previousStep = page.SelectedPlatformStep;
        var previousAutomation = page.IsAutomationSelected;
        var previousAutomationTab = page.SelectedAutomationTab;
        var previousStep1Complete = page.IsStep1Complete;
        var previousStep1Summary = page.Step1SummaryText;
        var previousStep2Complete = page.IsStep2Complete;
        var previousStep2Summary = page.Step2SummaryText;
        var previousStep3Complete = page.IsStep3Complete;
        var previousCatalogNotice = page.Catalog?.StepDependencyNotice;
        var previousCheckState = page.CurrentStepCheck;

        if (TryGetAutomationTab(caseKey, out var automationTab))
        {
            page.OpenAutomation();
            page.SelectAutomationTab(automationTab);

            return () =>
            {
                page.SelectAutomationTab(previousAutomationTab);
                page.IsAutomationSelected = previousAutomation;
                if (!previousAutomation && previousCard is not null)
                {
                    page.SelectPlatform(previousCard);
                    page.SelectPlatformStep(previousStep);
                }

                page.SetStepCheckStateForPreview(previousCheckState);
            };
        }

        var catalogStore = services.GetService<ChannelCatalogStore>();
        var ytSettingsStore = services.GetService<YouTubeSettingsStore>();
        var accountsStore = services.GetService<AccountsStore>();
        var ytAccountsStore = services.GetService<YouTubeAccountsStore>();
        var settingsManager = services.GetRequiredService<SettingsManager>();

        var previousCatalog = catalogStore?.Load();
        var previousYtSettings = ytSettingsStore?.Load();
        var previousTwBot = accountsStore?.LoadBot();
        var previousTwBroadcaster = accountsStore?.LoadBroadcaster();
        var previousYtSecret = ytAccountsStore?.LoadClientSecret();
        var previousYtBot = ytAccountsStore?.LoadBot();
        var previousYtBroadcaster = ytAccountsStore?.LoadBroadcaster();
        var previousTwClientId = settingsManager.Current.Twitch.ClientId;
        var previousTwClientSecret = settingsManager.Current.Twitch.ClientSecret;
        var previousTwRedirectUri = settingsManager.Current.Twitch.RedirectUri;
        var previousTwEnabled = settingsManager.Current.Twitch.Enabled;

        SeedPlatformStores(
            caseKey,
            catalogStore,
            ytSettingsStore,
            accountsStore,
            ytAccountsStore,
            settingsManager);

        page.Settings.ReloadDraft();
        page.Catalog?.Load();
        page.Accounts?.Load();

        var isYouTube = IsYouTubeCase(caseKey);
        var targetPlatform = isYouTube ? StreamingPlatform.YouTube : StreamingPlatform.Twitch;
        var targetCard = page.Cards.FirstOrDefault(card => card.Status.Platform == targetPlatform)
            ?? (page.Cards.Count > 0 ? page.Cards[0] : null);

        if (targetCard is not null)
        {
            page.IsAutomationSelected = false;
            page.SelectPlatform(targetCard);
        }

        page.RefreshStepStates();
        ApplyStepAndState(page, caseKey);

        Action? refreshPreview = null;
        if (IsYouTubeMultiChannelCase(caseKey) && page.Catalog is { } catalog)
        {
            // За время подготовки кадра таймер может обновить карточки по данным отключённого мониторинга.
            refreshPreview = () => ApplyYouTubeMultiChannelStatuses(catalog.VisibleChannels);
            page.Status.ChannelStatesRefreshed += refreshPreview;
        }

        return () =>
        {
            if (refreshPreview is not null)
            {
                page.Status.ChannelStatesRefreshed -= refreshPreview;
            }

            if (ytSettingsStore is not null && previousYtSettings is not null)
            {
                ytSettingsStore.Save(previousYtSettings);
            }

            if (accountsStore is not null && previousTwBot is not null && previousTwBroadcaster is not null)
            {
                accountsStore.SaveAll(previousTwBot, previousTwBroadcaster);
            }

            if (ytAccountsStore is not null && previousYtSecret is not null && previousYtBot is not null && previousYtBroadcaster is not null)
            {
                ytAccountsStore.SaveAll(previousYtSecret, previousYtBot, previousYtBroadcaster);
            }

            settingsManager.Current.Twitch.ClientId = previousTwClientId;
            settingsManager.Current.Twitch.ClientSecret = previousTwClientSecret;
            settingsManager.Current.Twitch.RedirectUri = previousTwRedirectUri;
            settingsManager.Current.Twitch.Enabled = previousTwEnabled;

            // Обработчик Changed сразу читает настройки и аккаунты для карточек обеих площадок.
            if (catalogStore is not null && previousCatalog is not null)
            {
                catalogStore.Save(previousCatalog);
            }

            page.Settings.ReloadDraft();
            page.Catalog?.Load();
            page.Accounts?.Load();

            page.IsAutomationSelected = previousAutomation;
            if (previousCard is not null)
            {
                page.SelectPlatform(previousCard);
            }

            page.IsStep1Complete = previousStep1Complete;
            page.Step1SummaryText = previousStep1Summary;
            page.IsStep2Complete = previousStep2Complete;
            page.Step2SummaryText = previousStep2Summary;
            page.IsStep3Complete = previousStep3Complete;
            if (page.Catalog is not null)
            {
                page.Catalog.StepDependencyNotice = previousCatalogNotice;
            }

            page.SelectPlatformStep(previousStep);
            page.SetStepCheckStateForPreview(previousCheckState);
        };
    }

    public static void ReapplyMultistreamOverlays(MultistreamPageViewModel page, string caseKey)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(caseKey);

        if (TryGetAutomationTab(caseKey, out _))
        {
            return;
        }

        ApplyStepAndState(page, caseKey);
    }

    private static bool TryGetAutomationTab(string caseKey, out MultistreamAutomationTab tab)
    {
        if (string.Equals(caseKey, SectionKeys.MultistreamAutomationProfiles, StringComparison.OrdinalIgnoreCase))
        {
            tab = MultistreamAutomationTab.Profiles;
            return true;
        }

        if (string.Equals(caseKey, SectionKeys.MultistreamAutomationRules, StringComparison.OrdinalIgnoreCase))
        {
            tab = MultistreamAutomationTab.Automation;
            return true;
        }

        if (string.Equals(caseKey, SectionKeys.MultistreamAutomationGroups, StringComparison.OrdinalIgnoreCase))
        {
            tab = MultistreamAutomationTab.Groups;
            return true;
        }

        tab = default;
        return false;
    }

    private static bool IsYouTubeCase(string caseKey) =>
        string.Equals(caseKey, SectionKeys.MultistreamYouTubeStep1, StringComparison.OrdinalIgnoreCase)
        || string.Equals(caseKey, SectionKeys.MultistreamYouTubeStep2, StringComparison.OrdinalIgnoreCase)
        || string.Equals(caseKey, SectionKeys.MultistreamYouTubeSettings, StringComparison.OrdinalIgnoreCase)
        || IsYouTubeMultiChannelCase(caseKey);

    private static bool IsYouTubeMultiChannelCase(string caseKey) =>
        string.Equals(caseKey, SectionKeys.MultistreamYouTubeStep3Multi, StringComparison.OrdinalIgnoreCase)
        || string.Equals(caseKey, SectionKeys.MultistreamYouTubeError, StringComparison.OrdinalIgnoreCase);

    private static void SeedPlatformStores(
        string caseKey,
        ChannelCatalogStore? catalogStore,
        YouTubeSettingsStore? ytSettingsStore,
        AccountsStore? accountsStore,
        YouTubeAccountsStore? ytAccountsStore,
        SettingsManager settingsManager)
    {
        settingsManager.Current.Twitch.ClientId = "gallery-twitch-client-id";
        settingsManager.Current.Twitch.ClientSecret = "gallery-twitch-client-secret";
        settingsManager.Current.Twitch.RedirectUri = "http://localhost:8080/callback";
        settingsManager.Current.Twitch.Enabled = true;

        if (accountsStore is not null)
        {
            accountsStore.SaveAll(
                new TwitchAccountSettings
                {
                    UserId = TwitchBotId,
                    Login = "poproshayka_bot",
                    AccessToken = "gallery-tw-bot-token",
                    RefreshToken = "gallery-tw-bot-refresh",
                    Scopes = [.. TwitchScopes.BotRequired],
                    StoredScopes = [.. TwitchScopes.BotRequired],
                    AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
                },
                new TwitchAccountSettings
                {
                    UserId = TwitchBroadcasterId,
                    Login = "thevsakeeper",
                    AccessToken = "gallery-tw-broadcaster-token",
                    RefreshToken = "gallery-tw-broadcaster-refresh",
                    Scopes = [.. TwitchScopes.BroadcasterRequired],
                    StoredScopes = [.. TwitchScopes.BroadcasterRequired],
                    AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
                });
        }

        if (ytSettingsStore is not null)
        {
            ytSettingsStore.Save(new YouTubeSettings
            {
                Enabled = true,
                ProjectId = "poproshayka-gallery",
                ClientId = "1234567890-gallery.apps.googleusercontent.com",
                Channel = YouTubeMainChannelId,
                DailyQuotaBudget = YouTubeSettings.DefaultDailyQuotaBudget,
            });
        }

        if (ytAccountsStore is not null)
        {
            ytAccountsStore.SaveAll(
                "gallery-youtube-client-secret",
                new YouTubeAccountSettings
                {
                    ChannelId = YouTubeBotChannelId,
                    ChannelTitle = "PoproshaykaBot",
                    AccessToken = "gallery-yt-bot-token",
                    RefreshToken = "gallery-yt-bot-refresh",
                    Scopes = [.. YouTubeScopes.BotRequired],
                    StoredScopes = [.. YouTubeScopes.BotRequired],
                    AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
                },
                new YouTubeAccountSettings
                {
                    ChannelId = YouTubeMainChannelId,
                    ChannelTitle = "TheVSAKeeper Live",
                    AccessToken = "gallery-yt-broadcaster-token",
                    RefreshToken = "gallery-yt-broadcaster-refresh",
                    Scopes = [.. YouTubeScopes.BroadcasterRequired],
                    StoredScopes = [.. YouTubeScopes.BroadcasterRequired],
                    AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
                });
        }

        if (catalogStore is null)
        {
            return;
        }

        var channels = new List<ChannelCatalogEntry>
        {
            new()
            {
                Platform = StreamingPlatform.Twitch,
                ChannelId = TwitchBroadcasterId,
                DisplayName = "thevsakeeper",
                Handle = "thevsakeeper",
                IsConfigured = true,
                MonitoringEnabled = true,
                BotAccountId = TwitchBotId,
                BotVerifiedSubjectId = TwitchBotId,
                BroadcasterAccountId = TwitchBroadcasterId,
                BroadcasterVerifiedSubjectId = TwitchBroadcasterId,
            },
            new()
            {
                Platform = StreamingPlatform.YouTube,
                ChannelId = YouTubeMainChannelId,
                DisplayName = "TheVSAKeeper Live",
                Handle = "@thevsakeeper",
                IsConfigured = true,
                MonitoringEnabled = true,
                BotAccountId = YouTubeBotChannelId,
                BotVerifiedSubjectId = YouTubeBotChannelId,
                BroadcasterAccountId = YouTubeMainChannelId,
                BroadcasterVerifiedSubjectId = YouTubeMainChannelId,
            },
        };

        if (IsYouTubeMultiChannelCase(caseKey))
        {
            channels.Add(new()
            {
                Platform = StreamingPlatform.YouTube,
                ChannelId = YouTubeSecondChannelId,
                DisplayName = "bob217",
                Handle = "@bob217",
                IsConfigured = true,
                MonitoringEnabled = true,
                BotAccountId = YouTubeBotChannelId,
                BotVerifiedSubjectId = YouTubeBotChannelId,
                BroadcasterAccountId = null,
                BroadcasterVerifiedSubjectId = null,
            });
            channels.Add(new()
            {
                Platform = StreamingPlatform.YouTube,
                ChannelId = YouTubeThirdChannelId,
                DisplayName = "Архив стримов",
                Handle = "@vsa_archive",
                IsConfigured = true,
                MonitoringEnabled = false,
                BotAccountId = YouTubeBotChannelId,
                BotVerifiedSubjectId = YouTubeBotChannelId,
                BroadcasterAccountId = null,
                BroadcasterVerifiedSubjectId = null,
            });
        }

        catalogStore.Save(new ChannelsSettings
        {
            Channels = channels,
            Platforms =
            [
                new() { Platform = StreamingPlatform.Twitch, ActiveChannelId = TwitchBroadcasterId, SwitchMode = ChannelSwitchMode.Manual },
                new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = YouTubeMainChannelId, SwitchMode = ChannelSwitchMode.Manual },
            ],
        });
    }

    private static void ApplyStepAndState(MultistreamPageViewModel page, string caseKey)
    {
        page.IsStep1Complete = true;
        page.Step1SummaryText = "Ключи приложения и Redirect URI настроены";
        page.IsStep2Complete = true;
        page.Step2SummaryText = "Бот и стример готовы";
        page.IsStep3Complete = true;
        if (page.Catalog is not null)
        {
            page.Catalog.StepDependencyNotice = null;
        }

        if (string.Equals(caseKey, SectionKeys.MultistreamTwitchStep1, StringComparison.OrdinalIgnoreCase))
        {
            page.SelectPlatformStep(MultistreamPlatformStep.Access);
            page.SetStepCheckStateForPreview(MultistreamStepCheckState.Ready(
                "Доступ Twitch настроен",
                "Client ID, Client Secret и Redirect URI готовы."));
            return;
        }

        if (string.Equals(caseKey, SectionKeys.MultistreamTwitchSettings, StringComparison.OrdinalIgnoreCase)
            || string.Equals(caseKey, SectionKeys.MultistreamYouTubeSettings, StringComparison.OrdinalIgnoreCase))
        {
            page.SelectPlatformStep(MultistreamPlatformStep.Settings);
            return;
        }

        if (string.Equals(caseKey, SectionKeys.MultistreamAccountsChecking, StringComparison.OrdinalIgnoreCase))
        {
            page.SelectPlatformStep(MultistreamPlatformStep.Accounts);
            page.SetStepCheckStateForPreview(MultistreamStepCheckState.Checking(
                "Проверяем аккаунты и права…",
                "Обновляем вход для роли «Стример» · thevsakeeper · 1 из 2") with { Completed = 1, Total = 2 });
            return;
        }

        if (string.Equals(caseKey, SectionKeys.MultistreamTwitchStep2, StringComparison.OrdinalIgnoreCase))
        {
            page.SelectPlatformStep(MultistreamPlatformStep.Accounts);
            page.SetStepCheckStateForPreview(MultistreamStepCheckState.Ready(
                "Аккаунты Twitch готовы",
                "Бот: poproshayka_bot, стример: thevsakeeper."));
            return;
        }

        if (string.Equals(caseKey, SectionKeys.MultistreamYouTubeStep1, StringComparison.OrdinalIgnoreCase))
        {
            page.SelectPlatformStep(MultistreamPlatformStep.Access);
            page.SetStepCheckStateForPreview(MultistreamStepCheckState.Ready(
                "Доступ YouTube настроен",
                "Project ID, Client ID и Client Secret готовы."));
            return;
        }

        if (string.Equals(caseKey, SectionKeys.MultistreamYouTubeStep2, StringComparison.OrdinalIgnoreCase))
        {
            page.SelectPlatformStep(MultistreamPlatformStep.Accounts);
            page.SetStepCheckStateForPreview(MultistreamStepCheckState.Ready(
                "Аккаунты YouTube готовы",
                "Бот: PoproshaykaBot, стример: TheVSAKeeper Live."));
            return;
        }

        if (string.Equals(caseKey, SectionKeys.MultistreamYouTubeStep3Multi, StringComparison.OrdinalIgnoreCase))
        {
            page.SelectPlatformStep(MultistreamPlatformStep.Channels);
            if (page.Catalog is not null)
            {
                var selected = page.Catalog.VisibleChannels.FirstOrDefault(channel =>
                    string.Equals(channel.ChannelId, YouTubeSecondChannelId, StringComparison.Ordinal));
                if (selected is not null)
                {
                    page.Catalog.SelectedChannel = selected;
                }

                ApplyYouTubeMultiChannelStatuses(page.Catalog.VisibleChannels);
            }

            page.SetStepCheckStateForPreview(MultistreamStepCheckState.Ready(
                "Каналы и роли готовы",
                "Проверено каналов: 3, подтверждено ролей: 4."));
            return;
        }

        if (string.Equals(caseKey, SectionKeys.MultistreamYouTubeError, StringComparison.OrdinalIgnoreCase))
        {
            page.SelectPlatformStep(MultistreamPlatformStep.Channels);
            if (page.Catalog is not null)
            {
                ApplyYouTubeMultiChannelStatuses(page.Catalog.VisibleChannels);
            }

            page.SetStepCheckStateForPreview(MultistreamStepCheckState.Error(
                "Проверка каналов YouTube не удалась",
                "Дневная квота YouTube Data API исчерпана или доступ аккаунта бота отозван."));
            return;
        }

        page.SelectPlatformStep(MultistreamPlatformStep.Channels);
        page.SetStepCheckStateForPreview(MultistreamStepCheckState.Ready(
            "Каналы и роли готовы",
            "Проверено каналов: 1, подтверждено ролей: 1."));
    }

    private static void ApplyYouTubeMultiChannelStatuses(IReadOnlyList<ChannelCatalogItemViewModel> channels)
    {
        foreach (var channel in channels)
        {
            if (string.Equals(channel.ChannelId, YouTubeMainChannelId, StringComparison.Ordinal))
            {
                channel.RuntimeStatus = new(
                    "В эфире · 3 зр.",
                    StatusSeverity.Success,
                    "Стрим на YouTube",
                    "Чат: подключён",
                    StatusSeverity.Success);
            }
            else if (string.Equals(channel.ChannelId, YouTubeSecondChannelId, StringComparison.Ordinal))
            {
                channel.RuntimeStatus = new(
                    "Не в эфире",
                    StatusSeverity.None,
                    null,
                    "Чат: не подключён",
                    StatusSeverity.None);
            }
            else
            {
                channel.RuntimeStatus = new(
                    "Статус эфира неизвестен",
                    StatusSeverity.Info,
                    null,
                    "Чат: не подключён",
                    StatusSeverity.None);
            }
        }
    }
}
