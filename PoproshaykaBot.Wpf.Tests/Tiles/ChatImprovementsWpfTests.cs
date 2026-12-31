using KeepShell.Services;
using KeepShell.Services.Modal;
using KeepShell.Services.Platform;
using KeepShell.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.Display;
using PoproshaykaBot.Core.Chat.History;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Diagnostics;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Infrastructure.Events.Lifecycle;
using PoproshaykaBot.Core.Infrastructure.Events.Streaming;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Chat;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.Streaming.Switching;
using PoproshaykaBot.Core.Twitch.Chat;
using PoproshaykaBot.Core.YouTube.Auth;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.ViewModels.Settings;
using PoproshaykaBot.Wpf.ViewModels.Tiles;
using PoproshaykaBot.Wpf.ViewModels.Tiles.Chat;
using System.IO;

namespace PoproshaykaBot.Wpf.Tests.Tiles;

[TestFixture]
internal sealed class ChatImprovementsWpfTests
{
    private string _tempDir = null!;

    [OneTimeSetUp]
    public void RegisterPackUris() => PackScheme.Ensure();

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "pb-wpf-chat-imp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            Directory.Delete(_tempDir, true);
        }
        catch
        {
        }
    }

    [Test]
    public async Task YouTubePane_SwitchesBetweenApiFallbackAndEmbeddedWebProfile()
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_tempDir, "settings.json"));
        var displayStore = new ChatDisplayStore(NullLogger<ChatDisplayStore>.Instance, _tempDir);
        var ytAccounts = new YouTubeAccountsStore(NullLogger<YouTubeAccountsStore>.Instance, Path.Combine(_tempDir, "yt-accounts.json"));
        ytAccounts.UpsertContexts(
        [
            (PlatformAuthRole.Bot, "yt-bot-UC1", "TheVSAKeeper", new YouTubeAccountSettings
            {
                AccessToken = "tok",
                ChannelId = "UC1",
                ChannelTitle = "TheVSAKeeper",
            }),
        ]);

        var ytPlatform = new StubYouTubePlatform(new StubStreamStatus(), new StubAccountMessenger());
        var registry = new ChatPlatformRegistry([ytPlatform]);

        var profileId = Guid.NewGuid().ToString("N");
        var loginDialog = new StubWebChatLoginDialog(PlatformWebChatLoginResult.Completed(profileId));

        using var tile = new ChatDisplayTileViewModel(
            settings,
            new StubTargetChannelProvider(),
            NullLogger<ChatDisplayTileViewModel>.Instance,
            new StubShellLauncher(),
            new StubDialogService(),
            bus,
            displayStore,
            platformRegistry: registry,
            accountDirectories: [ytAccounts],
            webChatLogin: loginDialog);

        tile.PrimaryChat.SelectedAccount = tile.PrimaryChat.AccountChoices.Single(o => o.Id == "UC1");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tile.PrimaryChat.CanSignInBrowser, Is.True);
            Assert.That(tile.PrimaryChat.CanResetBrowserSession, Is.False);
        }

        await tile.PrimaryChat.SignInBrowserCommand.ExecuteAsync(null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tile.PrimaryChat.SelectedAccount?.BrowserProfile?.ProfileName, Is.EqualTo(profileId));
            Assert.That(tile.PrimaryChat.CanSignInBrowser, Is.False);
            Assert.That(tile.PrimaryChat.CanResetBrowserSession, Is.True);
        }

        var resetRequestedAccountId = string.Empty;
        tile.ResetPaneSessionRequested += (pane, accountId, _) =>
        {
            resetRequestedAccountId = accountId;
            tile.CompletePaneSessionReset(pane, pane.Platform, accountId);
        };

        tile.PrimaryChat.ResetBrowserSessionCommand.Execute(null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resetRequestedAccountId, Is.EqualTo("UC1"));
            Assert.That(tile.PrimaryChat.SelectedAccount?.BrowserProfile, Is.Null);
            Assert.That(tile.PrimaryChat.CanSignInBrowser, Is.True);
            Assert.That(tile.PrimaryChat.CanResetBrowserSession, Is.False);
        }
    }

    [Test]
    public async Task MultiplatformChatTile_RefreshesStreamMatchForExistingMessage()
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_tempDir, "settings.json"));
        var clock = new Support.ManualTimeProvider();
        using var history = new ChatHistoryManager(settings, bus, timeProvider: clock);
        var store = new BroadcastHistoryStore(null, Path.Combine(_tempDir, "broadcasts.json"), Path.Combine(_tempDir, "sessions.json"));
        var start = clock.GetUtcNow().AddMinutes(-1);
        history.AddMessage(new()
        {
            Platform = StreamingPlatform.YouTube, ChannelId = "UC1", Channel = "YouTube",
            MessageId = "message", UserId = "author", DisplayName = "Автор", Message = "Привет",
            Timestamp = start.UtcDateTime.AddSeconds(42),
        });
        var launcher = new StubShellLauncher();
        using var tile = new MultiplatformChatTileViewModel(history, bus, broadcastHistoryStore: store, shellLauncher: launcher);
        var row = tile.Items.OfType<ChatFeedMessageItemViewModel>().Single();
        var broadcast = new BroadcastRecord
        {
            StartedAt = start, EndedAt = start.AddHours(1),
            Platforms =
            [
                new()
                {
                    Platform = StreamingPlatform.YouTube, ChannelId = "UC1", StreamId = "abc123",
                    StartedAt = start, EndedAt = start.AddHours(1), Title = "Вечерний эфир",
                },
            ],
        };
        Assert.That(store.TryAppend(broadcast), Is.True);
        var online = new StreamWentOnline(StreamingPlatform.YouTube, "YouTube", null);
        await bus.PublishAsync(online);

        Assert.That(tile.Items.OfType<ChatFeedStreamDividerItemViewModel>().Single().Label, Does.Contain("Вечерний эфир"));
        await tile.OpenRecordingCommand.ExecuteAsync(row);
        Assert.That(launcher.Opened, Is.EqualTo(new[] { "https://www.youtube.com/watch?v=abc123&t=42s" }));

        Assert.That(store.TrySetHidden(broadcast.Id, true), Is.True);
        await bus.PublishAsync(online);
        Assert.That(tile.Items.OfType<ChatFeedMessageItemViewModel>().Single(), Is.SameAs(row));
        Assert.That(tile.Items.OfType<ChatFeedStreamDividerItemViewModel>().Any(d => d.IsStreamBoundary), Is.False);
        Assert.That(tile.OpenRecordingCommand.CanExecute(row), Is.False);
    }

    [Test]
    public void MultiplatformChatTile_InsertsStreamAndDateDividersAcrossStreams()
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_tempDir, "settings-div.json"));
        var historySettings = new StaticHistorySettings(new ChatSettings { ShowHistoryInApp = true });
        var clock = new Support.ManualTimeProvider();
        using var history = new ChatHistoryManager(settings, bus, historySettings, timeProvider: clock);

        var stream1 = Guid.NewGuid();
        var stream2 = Guid.NewGuid();
        var t2 = clock.GetUtcNow().UtcDateTime.AddHours(-1);
        var t1 = t2.AddDays(-2);

        history.AddMessage(new ChatMessageData
        {
            Platform = StreamingPlatform.Twitch,
            Channel = "bobito217",
            ChannelId = "177128531",
            BroadcastId = stream1,
            StreamId = "s-1",
            StreamStartedAtUtc = t1,
            StreamTitle = "Первый эфир",
            MessageId = "m1",
            Timestamp = t1.AddMinutes(5),
            UserId = "u1",
            DisplayName = "User1",
            Message = "Привет 1",
        });

        history.AddMessage(new ChatMessageData
        {
            Platform = StreamingPlatform.Twitch,
            Channel = "bobito217",
            ChannelId = "177128531",
            BroadcastId = stream2,
            StreamId = "s-2",
            StreamStartedAtUtc = t2,
            StreamTitle = "Второй эфир",
            MessageId = "m2",
            Timestamp = t2.AddMinutes(5),
            UserId = "u2",
            DisplayName = "User2",
            Message = "Привет 2",
        });

        using var tile = new MultiplatformChatTileViewModel(history, bus, historySettings);
        var dividers = tile.Items.OfType<ChatFeedStreamDividerItemViewModel>().ToList();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dividers, Has.Count.EqualTo(2));
            Assert.That(dividers[0].Label, Does.Contain("Первый эфир"));
            Assert.That(dividers[1].Label, Does.Contain("Второй эфир"));
        }
    }

    [Test]
    public void BasicSettingsSectionViewModel_LoadsAndSavesTwitchFetchRecentMessages()
    {
        var vm = new BasicSettingsSectionViewModel();
        var loaded = new TwitchSettings
        {
            Channel = "bobito217",
            FetchRecentMessages = true,
        };

        vm.LoadSettings(loaded);
        Assert.That(vm.FetchRecentMessages, Is.True);

        vm.FetchRecentMessages = false;
        var saved = new TwitchSettings();
        vm.SaveSettings(saved);
        Assert.That(saved.FetchRecentMessages, Is.False);
    }

    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(false, false)]
    public async Task YouTubePane_OffersEmbeddedSignInAndRetainsBrowserProfilesWithoutApiTokens(
        bool hasToken, bool hasBrowserProfile)
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_tempDir, "settings-bc.json"));
        var displayStore = new ChatDisplayStore(NullLogger<ChatDisplayStore>.Instance, _tempDir);
        var ytAccounts = new YouTubeAccountsStore(NullLogger<YouTubeAccountsStore>.Instance, Path.Combine(_tempDir, "yt-bc.json"));
        var savedProfile = hasBrowserProfile ? Guid.NewGuid().ToString("N") : null;
        ytAccounts.UpsertContexts(
        [
            (PlatformAuthRole.Broadcaster, "yt-broadcaster-UCB", "BroadcasterOnly", new YouTubeAccountSettings
            {
                AccessToken = hasToken ? "tok" : string.Empty,
                ChannelId = "UCB",
                ChannelTitle = "BroadcasterOnly",
                BrowserProfileName = savedProfile,
            }),
        ]);

        var ytPlatform = new StubYouTubePlatform(new StubStreamStatus(), new DenyAccountMessenger());
        var registry = new ChatPlatformRegistry([ytPlatform]);
        var webLogin = new StubWebChatLoginDialog(PlatformWebChatLoginResult.Completed("Default"));

        using var tile = new ChatDisplayTileViewModel(
            settings,
            new StubTargetChannelProvider(),
            NullLogger<ChatDisplayTileViewModel>.Instance,
            new StubShellLauncher(),
            new StubDialogService(),
            bus,
            displayStore,
            platformRegistry: registry,
            accountDirectories: [ytAccounts],
            webChatLogin: webLogin);

        var pane = tile.PrimaryChat;
        var option = pane.AccountChoices.SingleOrDefault(o => o.Id == "UCB");
        if (hasToken || hasBrowserProfile)
        {
            Assert.That(option, Is.Not.Null);
            pane.SelectedAccount = option;
            Assert.That(pane.SelectedAccount?.BrowserProfile?.ProfileName, Is.EqualTo(savedProfile));
            Assert.That(pane.CanSignInBrowser, Is.EqualTo(!hasBrowserProfile));
        }
        else
        {
            Assert.That(option, Is.Null);
        }

        pane.SelectedAccount = pane.AccountChoices[0];
        Assert.That(pane.CanSignInBrowser, Is.True);
        var reloads = 0;
        tile.OpenRequested += (_, reload) => reloads += reload ? 1 : 0;

        await pane.SignInBrowserCommand.ExecuteAsync(null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(webLogin.LastRequest?.BrowserProfileName, Is.EqualTo("Default"));
            Assert.That(webLogin.LastRequest?.Descriptor.UserDataFolder, Is.EqualTo(tile.GetDefaultUserDataFolder(pane)));
            Assert.That(reloads, Is.EqualTo(1));
            Assert.That(ytAccounts.ListAccounts().Single().Authorizations.Single().ChatBrowserProfile?.ProfileName,
                Is.EqualTo(savedProfile));
        }
    }

    [TestCase(StreamingPlatform.Twitch)]
    [TestCase(StreamingPlatform.YouTube)]
    public void EmbeddedPlatformChatLoginDialogViewModel_BlocksConfirmUntilBrowserReadyAndSignedIn(StreamingPlatform platform)
    {
        var descriptor = PlatformWebChatDescriptors.ForPlatform(platform)!;
        var vm = new ViewModels.Dialogs.EmbeddedPlatformChatLoginDialogViewModel(
            new StubShellLauncher(),
            NullLogger<ViewModels.Dialogs.EmbeddedPlatformChatLoginDialogViewModel>.Instance);
        vm.Configure(new(descriptor, "acc1", "TestAccount"));

        Assert.That(vm.ConfirmCommand.CanExecute(null), Is.False);

        vm.SetBrowserReady();
        Assert.That(vm.ConfirmCommand.CanExecute(null), Is.False);

        vm.SetSignedIn(true);
        Assert.That(vm.ConfirmCommand.CanExecute(null), Is.True);

        vm.SetSignedIn(false);
        Assert.That(vm.ConfirmCommand.CanExecute(null), Is.False);
    }

    [Test]
    public void EmbeddedPlatformChatLoginDialogViewModel_ExposesTopHint_AndHidesOnError()
    {
        var vm = new ViewModels.Dialogs.EmbeddedPlatformChatLoginDialogViewModel(
            new StubShellLauncher(),
            NullLogger<ViewModels.Dialogs.EmbeddedPlatformChatLoginDialogViewModel>.Instance);
        vm.Configure(new(PlatformWebChatDescriptors.Twitch, "acc1", "TestAccount"));

        Assert.Multiple(() =>
        {
            Assert.That(vm.HasTopHint, Is.True);
            Assert.That(vm.TopHint, Is.EqualTo("Войдите в существующий аккаунт (не создавайте новый)"));
        });

        vm.ShowRuntimeMissing();
        Assert.That(vm.HasTopHint, Is.False);
    }

    [TestCase("Default", true)]
    [TestCase("0123456789abcdef0123456789abcdef", true)]
    [TestCase("../other", false)]
    [TestCase(null, false)]
    public void EmbeddedYouTubeChatLogin_OpensSavedProfileAndKeepsItOnCancel(string? profileName, bool reuse)
    {
        var descriptor = PlatformWebChatDescriptors.YouTube;
        var vm = new ViewModels.Dialogs.EmbeddedPlatformChatLoginDialogViewModel(
            new StubShellLauncher(),
            NullLogger<ViewModels.Dialogs.EmbeddedPlatformChatLoginDialogViewModel>.Instance);
        vm.Configure(new(descriptor, "acc1", "TestAccount", profileName));
        vm.CloseDialogCommand.Execute(null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(vm.BrowserProfileName == profileName, Is.EqualTo(reuse));
            Assert.That(vm.StartUrl, Is.EqualTo(reuse ? descriptor.CookieTargetUrl : descriptor.StartUrl));
            Assert.That(vm.ShouldKeepBrowserProfile, Is.EqualTo(reuse));
            Assert.That(vm.Result.Outcome, Is.EqualTo(PlatformWebChatLoginOutcome.Canceled));
        }
    }

    [Test]
    public async Task MultiplatformChatTile_PreservesTopDividerAtCap_ScopesModeration_AndLoadsPastBroadcastEvents()
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_tempDir, "settings-cap.json"));
        var historySettings = new StaticHistorySettings(new ChatSettings { ShowHistoryInApp = true });
        var clock = new Support.ManualTimeProvider();
        using var history = new ChatHistoryManager(settings, bus, historySettings, timeProvider: clock);

        var streamId = Guid.NewGuid();
        var start = clock.GetUtcNow().UtcDateTime.AddHours(-1);
        for (var i = 0; i < MultiplatformChatTileViewModel.MaxFeedItems; i++)
        {
            history.AddMessage(new ChatMessageData
            {
                Platform = StreamingPlatform.Twitch,
                Channel = "bobito217",
                ChannelId = "177128531",
                BroadcastId = streamId,
                StreamId = "s-cap",
                StreamStartedAtUtc = start,
                StreamTitle = "Длинный стрим",
                MessageId = $"m-{i}",
                Timestamp = start.AddSeconds(i),
                UserId = "u1",
                DisplayName = "User1",
                Message = $"msg {i}",
            });
        }

        using var tile = new MultiplatformChatTileViewModel(history, bus, historySettings);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tile.Items.OfType<ChatFeedMessageItemViewModel>().Count(), Is.EqualTo(MultiplatformChatTileViewModel.MaxFeedItems));
            Assert.That(tile.Items[0], Is.TypeOf<ChatFeedStreamDividerItemViewModel>());
        }

        // Verify moderation in one YouTube session does not delete another YouTube session of same user
        using var ytHistory = new ChatHistoryManager(settings, bus, historySettings, timeProvider: clock);
        var scope1 = ChatHistoryScope.ForYouTube("UC1", "live-1", "YT");
        var scope2 = ChatHistoryScope.ForYouTube("UC1", "live-2", "YT");
        ytHistory.ImportHistory(scope1,
        [
            new()
            {
                Platform = StreamingPlatform.YouTube,
                Channel = "YT",
                ChannelId = "UC1",
                ChatSessionId = "live-1",
                MessageId = "yt-m1",
                Timestamp = start,
                UserId = "u-bad",
                DisplayName = "User",
                Message = "old stream msg",
                IsHistorical = true,
            },
        ]);
        ytHistory.ImportHistory(scope2,
        [
            new()
            {
                Platform = StreamingPlatform.YouTube,
                Channel = "YT",
                ChannelId = "UC1",
                ChatSessionId = "live-2",
                MessageId = "yt-m2",
                Timestamp = start.AddHours(2),
                UserId = "u-bad",
                DisplayName = "User",
                Message = "new stream msg",
            },
        ]);

        using var ytTile = new MultiplatformChatTileViewModel(ytHistory, bus, historySettings);
        await bus.PublishAsync(new Core.Infrastructure.Events.Chat.ChatMessagesDeleted(scope2, [], "u-bad"));

        var remainingIds = ytTile.Items.OfType<ChatFeedMessageItemViewModel>().Select(static m => m.Key.MessageId).ToList();
        Assert.That(remainingIds, Is.EqualTo(new[] { "yt-m1" }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task MultiplatformChatTile_AppliesMessageCapAfterPlatformFilter(bool showHistory)
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_tempDir, "settings-feed.json"));
        var historySettings = new StaticHistorySettings(new ChatSettings { ShowHistoryInApp = showHistory });
        using var history = new ChatHistoryManager(settings, bus, historySettings);
        var start = DateTime.UtcNow.AddMinutes(-10);
        var twitchScope = ChatHistoryScope.ForTwitch("100", "twitch");
        var youtubeScope = ChatHistoryScope.ForYouTube("UC1", "live-1", "youtube");
        var youtube = CreateMessage(youtubeScope, 0, showHistory);
        if (showHistory)
        {
            history.ImportHistory(youtubeScope, [youtube]);
        }
        else
        {
            history.AddMessage(youtube);
        }
        using var tile = new MultiplatformChatTileViewModel(history, bus, historySettings);
        var youtubeFilter = tile.PlatformOptions.Single(option => option.Platform == StreamingPlatform.YouTube);
        tile.SelectedPlatformFilter = youtubeFilter;
        tile.UpdateScrollPosition(false);

        for (var i = 1; i <= MultiplatformChatTileViewModel.MaxFeedItems; i++)
        {
            var message = CreateMessage(twitchScope, i);
            history.AddMessage(message);
            await bus.PublishAsync(new Core.Infrastructure.Events.Chat.ChatMessageReceived(
                message.Platform, message.Channel, message.MessageId, message.UserId, message.UserId,
                message.DisplayName, message.Message, message.Status, false, message));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tile.Items.OfType<ChatFeedMessageItemViewModel>().Select(message => message.Key.MessageId),
                Is.EqualTo(new[] { youtube.MessageId }));
            Assert.That(tile.Items.Any(item => item is ChatFeedHistoryBoundaryItemViewModel), Is.EqualTo(showHistory));
            Assert.That(tile.UnreadCount, Is.Zero);
        }

        tile.SelectedPlatformFilter = tile.PlatformOptions.Single(option => option.Platform is null);
        Assert.That(tile.Items.OfType<ChatFeedMessageItemViewModel>().Select(message => message.Platform),
            Is.EqualTo(Enumerable.Repeat(StreamingPlatform.Twitch, MultiplatformChatTileViewModel.MaxFeedItems)));

        using var reopened = new MultiplatformChatTileViewModel(history, bus, historySettings);
        reopened.SelectedPlatformFilter = youtubeFilter;
        Assert.That(reopened.Items.OfType<ChatFeedMessageItemViewModel>().Select(message => message.Key.MessageId),
            Is.EqualTo(new[] { youtube.MessageId }));

        ChatMessageData CreateMessage(ChatHistoryScope scope, int index, bool historical = false) => new()
        {
            Platform = scope.Platform,
            Channel = scope.ChannelName,
            ChannelId = scope.ChannelId,
            ChatSessionId = scope.SessionScopeId,
            MessageId = $"m-{index}",
            Timestamp = start.AddSeconds(index),
            UserId = "u1",
            DisplayName = "User",
            Message = $"msg {index}",
            IsHistorical = historical,
        };
    }

    [TestCase(false)]
    [TestCase(true)]
    public void MultiplatformChatTile_SearchesBeyondVisibleMessagesAndRespectsHistorySetting(bool showHistory)
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_tempDir, "settings-feed-search.json"));
        var historySettings = new StaticHistorySettings(new ChatSettings { ShowHistoryInApp = showHistory });
        using var history = new ChatHistoryManager(settings, bus, historySettings);
        var start = DateTime.UtcNow.AddMinutes(-10);
        var scope = ChatHistoryScope.ForTwitch("100", "test");
        history.ImportHistory(scope, [Message("historical", "Кира", "Историческая Смета", -1)]);
        history.AddMessage(Message("older", "Кира", "Смета", 0));
        history.AddMessage(Message("other-author", "Иван", "Смета", 1));
        for (var i = 0; i < MultiplatformChatTileViewModel.MaxFeedItems; i++)
        {
            history.AddMessage(Message($"new-{i}", "Кира", "Новое сообщение", i + 2));
        }

        using var tile = new MultiplatformChatTileViewModel(history, bus, historySettings);
        Assert.That(tile.Items.OfType<ChatFeedMessageItemViewModel>().Any(message => message.Key.MessageId == "older"), Is.False);
        tile.MessageSearch = "СМЕТА";
        tile.AuthorSearch = "@кира";
        Assert.That(tile.Items.OfType<ChatFeedMessageItemViewModel>().Select(message => message.Key.MessageId),
            Is.EqualTo(showHistory ? new[] { "historical", "older" } : new[] { "older" }));

        tile.AuthorSearch = "неизвестный";
        Assert.That(tile.IsEmpty, Is.True);
        Assert.That(tile.FeedEmptyHeading, Is.EqualTo("Совпадений нет"));
        tile.ClearFeedSearchCommand.Execute(null);
        Assert.That(tile.Items.OfType<ChatFeedMessageItemViewModel>().Count(), Is.EqualTo(MultiplatformChatTileViewModel.MaxFeedItems));

        tile.OpenAuthorHistory([new(StreamingPlatform.Twitch, "Кира")]);
        tile.MessageSearch = "смета";
        Assert.That(tile.Items.OfType<ChatFeedMessageItemViewModel>().Select(message => message.Key.MessageId),
            Is.EqualTo(showHistory ? new[] { "historical", "older" } : new[] { "older" }));

        ChatMessageData Message(string id, string author, string text, int seconds) => new()
        {
            Platform = scope.Platform,
            Channel = scope.ChannelName,
            ChannelId = scope.ChannelId,
            MessageId = id,
            Timestamp = start.AddSeconds(seconds),
            UserId = author,
            DisplayName = author,
            Message = text,
        };
    }

    [Test]
    public async Task MultiplatformChatTile_CopiesTextAndOpensWebLinksAndTimedYouTubePlayback()
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_tempDir, "settings-feed-actions.json"));
        using var history = new ChatHistoryManager(settings, bus);
        var start = DateTime.UtcNow.AddMinutes(-4);
        const string text = "Ссылки (https://example.test/one), http://example.test/two. file:///somewhere";
        history.AddMessage(new()
        {
            Platform = StreamingPlatform.YouTube,
            Channel = "YouTube",
            ChannelId = "UC1",
            MessageId = "message",
            UserId = "author",
            DisplayName = "Автор",
            Message = text,
            Timestamp = start.AddSeconds(42),
            StreamStartedAtUtc = start,
            StreamId = "abc123",
        });
        var clipboard = new StubClipboard();
        var launcher = new StubShellLauncher();
        using var tile = new MultiplatformChatTileViewModel(history, bus, clipboard: clipboard, shellLauncher: launcher);
        var row = tile.Items.OfType<ChatFeedMessageItemViewModel>().Single();
        tile.CopyMessageCommand.Execute(row);
        tile.OpenMessageLinkCommand.Execute(row.Links[0]);
        tile.OpenMessageLinkCommand.Execute(new Uri("file:///C:/test"));
        await tile.OpenRecordingCommand.ExecuteAsync(row);

        Assert.That(clipboard.Text, Is.EqualTo(text));
        Assert.That(row.Links.Select(link => link.AbsoluteUri), Is.EqualTo(new[] { "https://example.test/one", "http://example.test/two" }));
        Assert.That(launcher.Opened, Is.EqualTo(new[] { "https://example.test/one", "https://www.youtube.com/watch?v=abc123&t=42s" }));
    }

    [TestCase(0, "площадка отклонила сообщение")]
    [TestCase(1, "Отправлено частей: 1")]
    public async Task MultiplatformChatTile_KeepsDraftsAndRepliesBoundToTheirChannelAfterDeliveryFails(int sentParts, string notice)
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_tempDir, "settings-composer.json"));
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(_tempDir, "composer-channels.json"));
        catalog.Save(new()
        {
            Channels = [Channel("100", "Первый"), Channel("200", "Второй")],
            Platforms = [new() { Platform = StreamingPlatform.Twitch, ActiveChannelId = "100" }],
        });
        using var history = new ChatHistoryManager(settings, bus, channelCatalogStore: catalog);
        var messenger = new StubAccountMessenger();
        var platform = new StubPlatform(StreamingPlatform.Twitch, "Twitch") { AccountMessenger = messenger };
        var timestamp = DateTime.UtcNow;
        history.AddMessage(new()
        {
            Platform = StreamingPlatform.Twitch, Channel = "Первый", ChannelId = "100", MessageId = "parent",
            DisplayName = "Автор", UserId = "viewer", Timestamp = timestamp, Message = "Начало ветки",
        });
        history.AddMessage(new()
        {
            Platform = StreamingPlatform.Twitch, Channel = "Первый", ChannelId = "100", MessageId = "reply",
            DisplayName = "Другой", UserId = "viewer-2", Timestamp = timestamp.AddSeconds(1), Message = "Ответ",
            Reply = new("parent", "Автор", "Начало ветки", "parent"),
        });
        using var tile = new MultiplatformChatTileViewModel(history, bus, platformRegistry: new ChatPlatformRegistry([platform]), channelCatalog: catalog);
        var reply = tile.Items.OfType<ChatFeedMessageItemViewModel>().Single(row => row.Key.MessageId == "reply");
        tile.ShowThreadCommand.Execute(reply);
        Assert.That(tile.Items.OfType<ChatFeedMessageItemViewModel>().Select(row => row.Key.MessageId),
            Is.EqualTo(new[] { "parent", "reply" }));
        tile.StartReplyCommand.Execute(reply);
        tile.DraftText = "Длинный исходный текст";
        var image = OverlayImageChoice.Stored(new string('f', 64));
        tile.DraftImage = image;
        messenger.Delivery = Task.FromResult(new ChatAccountSendResult(ChatEnqueueResult.Queued, ChatDeliveryStatus.Rejected, sentParts));
        await tile.SendDraftCommand.ExecuteAsync(null);

        Assert.That(tile.DraftText, Is.EqualTo("Длинный исходный текст"));
        Assert.That(tile.DraftImage, Is.SameAs(image));
        Assert.That(messenger.LastMark?.Image?.ImageId, Is.EqualTo(image!.Id));
        Assert.That(messenger.LastText, Is.EqualTo("Длинный исходный текст"));
        Assert.That(tile.DeliveryNotice, Does.Contain(notice));
        Assert.That(messenger.LastAddress?.ChannelId, Is.EqualTo("100"));
        Assert.That(messenger.LastReplyTo, Is.EqualTo("reply"));

        var delivery = new TaskCompletionSource<ChatAccountSendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        messenger.Delivery = delivery.Task;
        var sending = tile.SendDraftCommand.ExecuteAsync(null);
        await ChangeChannel("100", "200", "Второй");
        Assert.That(tile.DraftImage, Is.Null);
        Assert.That(tile.DraftText, Is.Empty);
        Assert.That(tile.ReplyTarget, Is.Null);
        tile.DraftText = "Сообщение для второго";
        delivery.SetResult(new(ChatEnqueueResult.Queued, ChatDeliveryStatus.Sent, 1));
        await sending;
        Assert.That(tile.DraftText, Is.EqualTo("Сообщение для второго"));

        async Task ChangeChannel(string oldId, string newId, string channelName)
        {
            catalog.Mutate(document => document.Platforms[0].ActiveChannelId = newId);
            await bus.PublishAsync(new ActiveChannelChanged(StreamingPlatform.Twitch,
                new(StreamingPlatform.Twitch, oldId), new(StreamingPlatform.Twitch, newId), channelName, ChannelSwitchMode.Manual));
        }

        static ChannelCatalogEntry Channel(string id, string name) => new()
        {
            Platform = StreamingPlatform.Twitch, ChannelId = id, DisplayName = name, IsConfigured = true,
            BotAccountId = "bot-account", BotVerifiedSubjectId = "bot-account", BotContextId = "bot-context",
        };
    }

    [Test]
    public async Task MultiplatformChatTile_TracksEachSourceAndRejectsAnOutdatedConnectAction()
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_tempDir, "settings-feed-status.json"));
        using var history = new ChatHistoryManager(settings, bus);
        var twitch = new StubPlatform(StreamingPlatform.Twitch, "Twitch")
        {
            ChatStatus = new(ConnectionState.Connected, "twitch", null, null),
        };
        var youtube = new StubPlatform(StreamingPlatform.YouTube, "YouTube")
        {
            ChatStatus = new(ConnectionState.Connected, "youtube", null, null),
        };
        using var tile = new MultiplatformChatTileViewModel(history, bus, platformRegistry: new ChatPlatformRegistry([twitch, youtube]));
        var connections = new List<StreamingPlatform>();
        var configurations = new List<StreamingPlatform>();
        tile.ConnectionRequested += (_, platform) => connections.Add(platform);
        tile.PlatformSetupRequested += (_, platform) => configurations.Add(platform);
        Assert.That(tile.IsEmpty, Is.True);

        await SetStatusAsync(ConnectionState.Disconnected);
        var connectAction = tile.SourceStatuses.Single(status => status.Platform == StreamingPlatform.YouTube);
        Assert.That(connectAction.Text, Is.EqualTo("YouTube · Отключён"));
        tile.UseSourceActionCommand.Execute(connectAction);

        await SetStatusAsync(ConnectionState.Reconnecting, ChatReadIssue.TransientError);
        tile.UseSourceActionCommand.Execute(connectAction);
        Assert.That(tile.SourceStatuses.Select(status => status.Text), Does.Contain("YouTube · Восстанавливается связь…"));

        await SetStatusAsync(ConnectionState.Connecting, ChatReadIssue.WaitingForActiveBroadcast);
        Assert.That(tile.SourceStatuses.Select(status => status.Text), Does.Contain("YouTube · Ожидание эфира"));

        await SetStatusAsync(ConnectionState.Failed, ChatReadIssue.QuotaExhausted);
        Assert.That(tile.SourceStatuses.Select(status => status.Text), Does.Contain("YouTube · Квота исчерпана"));

        await SetStatusAsync(ConnectionState.Failed, ChatReadIssue.MissingBotAuth);
        var authorizeAction = tile.SourceStatuses.Single(status => status.Platform == StreamingPlatform.YouTube);
        Assert.That(authorizeAction.Text, Is.EqualTo("YouTube · Нужен вход"));
        tile.UseSourceActionCommand.Execute(authorizeAction);

        await SetStatusAsync(ConnectionState.Connected);
        Assert.That(tile.SourceStatuses.Select(status => status.Text), Is.EquivalentTo(new[] { "Twitch · Подключён", "YouTube · Подключён" }));
        Assert.That(tile.SourceStatuses.All(status => !status.HasAction), Is.True);
        Assert.That(connections, Is.EqualTo(new[] { StreamingPlatform.YouTube }));
        Assert.That(configurations, Is.EqualTo(new[] { StreamingPlatform.YouTube }));

        async Task SetStatusAsync(ConnectionState state, ChatReadIssue issue = ChatReadIssue.None)
        {
            youtube.ChatStatus = new(state, "youtube", null, null, issue);
            await bus.PublishAsync(new PlatformChatStatusChanged(StreamingPlatform.YouTube, state, issue));
        }
    }

    [Test]
    public async Task YouTubePane_DisplaysActiveChannelTitle_AndResponsiveHeaderAtCompactWidth()
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_tempDir, "settings-yt-hdr.json"));
        var displayStore = new ChatDisplayStore(NullLogger<ChatDisplayStore>.Instance, _tempDir);
        var ytAccounts = new YouTubeAccountsStore(NullLogger<YouTubeAccountsStore>.Instance, Path.Combine(_tempDir, "yt-hdr-acc.json"));
        ytAccounts.UpsertContexts(
        [
            (PlatformAuthRole.Bot, "yt-bot-UC1", "Мой бот", new YouTubeAccountSettings
            {
                AccessToken = "tok",
                ChannelId = "UC1",
                ChannelTitle = "Мой бот",
            }),
        ]);

        var catalog = new ChannelCatalogStore(filePath: Path.Combine(_tempDir, "channels.json"));
        catalog.Mutate(s =>
        {
            s.Channels.Add(new()
            {
                Platform = StreamingPlatform.YouTube,
                ChannelId = "UC_EDU",
                DisplayName = "Образовательный канал",
                Handle = "@educator",
                IsConfigured = true,
            });
            s.Platforms.Add(new()
            {
                Platform = StreamingPlatform.YouTube,
                ActiveChannelId = "UC_EDU",
            });
        });

        var ytPlatform = new StubYouTubePlatform(new StubStreamStatus(), new StubAccountMessenger(), catalog);
        var registry = new ChatPlatformRegistry([ytPlatform]);

        using var tile = new ChatDisplayTileViewModel(
            settings,
            new StubTargetChannelProvider(),
            NullLogger<ChatDisplayTileViewModel>.Instance,
            new StubShellLauncher(),
            new StubDialogService(),
            bus,
            displayStore,
            platformRegistry: registry,
            accountDirectories: [ytAccounts],
            webChatLogin: new StubWebChatLoginDialog(PlatformWebChatLoginResult.Canceled()),
            channelCatalogStore: catalog);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tile.PrimaryChat.ChannelName, Is.EqualTo("Образовательный канал"));
            Assert.That(tile.PrimaryChat.HeaderTitle, Is.EqualTo("YouTube – Образовательный канал"));
        }

        catalog.Mutate(s =>
        {
            s.Channels.Add(new()
            {
                Platform = StreamingPlatform.YouTube,
                ChannelId = "UC_GAMES",
                DisplayName = "Игровой канал",
                Handle = "@gamer",
                IsConfigured = true,
            });
            s.Platforms[0].ActiveChannelId = "UC_GAMES";
        });

        await Task.Yield();
        Assert.That(tile.PrimaryChat.ChannelName, Is.EqualTo("Игровой канал"));
    }

    [Test]
    public async Task DelayedStreamWentOfflineForPreviousYouTubeChannel_DoesNotMarkNewChannelEnded()
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_tempDir, "settings-yt-delay.json"));
        var displayStore = new ChatDisplayStore(NullLogger<ChatDisplayStore>.Instance, _tempDir);
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(_tempDir, "channels-delay.json"));
        catalog.Mutate(s =>
        {
            s.Channels.Add(new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC_OLD", DisplayName = "Старый канал", Handle = "@old", IsConfigured = true });
            s.Channels.Add(new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC_NEW", DisplayName = "Новый канал", Handle = "@new", IsConfigured = true });
            s.Platforms.Add(new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = "UC_OLD" });
        });

        var streamStatus = new MutableStreamStatus { CurrentStatus = StreamStatus.Unknown };
        var ytPlatform = new StubYouTubePlatform(streamStatus, new StubAccountMessenger(), catalog);
        var registry = new ChatPlatformRegistry([ytPlatform]);

        using var tile = new ChatDisplayTileViewModel(
            settings,
            new StubTargetChannelProvider(),
            NullLogger<ChatDisplayTileViewModel>.Instance,
            new StubShellLauncher(),
            new StubDialogService(),
            bus,
            displayStore,
            platformRegistry: registry,
            channelCatalogStore: catalog);

        catalog.Mutate(s => s.Platforms[0].ActiveChannelId = "UC_NEW");
        await bus.PublishAsync(new Core.Infrastructure.Events.Streaming.ActiveChannelChanged(
            StreamingPlatform.YouTube,
            new(StreamingPlatform.YouTube, "UC_OLD"),
            new(StreamingPlatform.YouTube, "UC_NEW"),
            "Новый канал",
            ChannelSwitchMode.Manual));

        Assert.That(tile.PrimaryChat.FallbackTone, Is.EqualTo(ChatFallbackTone.Waiting));

        await bus.PublishAsync(new Core.Infrastructure.Events.Streaming.StreamWentOffline(
            StreamingPlatform.YouTube,
            "@old",
            ChannelId: "UC_OLD"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tile.PrimaryChat.FallbackTone, Is.EqualTo(ChatFallbackTone.Waiting));
            Assert.That(tile.PrimaryChat.FallbackHeading, Does.StartWith("Ожидание эфира"));
        }

        await bus.PublishAsync(new Core.Infrastructure.Events.Streaming.StreamWentOffline(
            StreamingPlatform.YouTube,
            "@new",
            ChannelId: "UC_NEW"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tile.PrimaryChat.FallbackTone, Is.EqualTo(ChatFallbackTone.Ended));
            Assert.That(tile.PrimaryChat.FallbackHeading, Is.EqualTo("Эфир завершён / не в сети"));
        }
    }

    [Test]
    public void GalleryPreview_DoesNotPersistDisplayMode_AndSharesFallbackTextWithLivePane()
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var settings = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_tempDir, "settings-gallery-preview.json"));
        var displayStore = new ChatDisplayStore(NullLogger<ChatDisplayStore>.Instance, _tempDir);
        var uiSettings = new KeepShell.Testing.MemorySettings();
        var catalog = new ChannelCatalogStore(filePath: Path.Combine(_tempDir, "channels-preview.json"));
        catalog.Mutate(s =>
        {
            s.Channels.Add(new() { Platform = StreamingPlatform.YouTube, ChannelId = "UC_EDU", DisplayName = "Образовательный канал", Handle = "@educator", IsConfigured = true });
            s.Platforms.Add(new() { Platform = StreamingPlatform.YouTube, ActiveChannelId = "UC_EDU" });
        });

        var twitchPlatform = new StubPlatform(StreamingPlatform.Twitch, "Twitch");
        var ytPlatform = new StubYouTubePlatform(new MutableStreamStatus { CurrentStatus = StreamStatus.Unknown }, new StubAccountMessenger(), catalog);
        var registry = new ChatPlatformRegistry([twitchPlatform, ytPlatform]);

        using var tile = new ChatDisplayTileViewModel(
            settings,
            new StubTargetChannelProvider(),
            NullLogger<ChatDisplayTileViewModel>.Instance,
            new StubShellLauncher(),
            new StubDialogService(),
            bus,
            displayStore,
            platformRegistry: registry,
            uiSettings: uiSettings,
            channelCatalogStore: catalog);

        var singleMode = tile.Modes.Single(static m => m.Platform == StreamingPlatform.Twitch && m.Layout == ChatDisplayLayout.Single);
        tile.SelectModeCommand.Execute(singleMode);
        Assert.That(uiSettings.GetStringValue(SettingsKeys.ChatTileDisplayMode), Is.EqualTo(singleMode.SettingsValue));

        var previous = tile.BeginGalleryPreview(ChatDisplayLayout.Columns, "Образовательный канал", ChatFallbackTone.Waiting);
        var previewHeading = tile.SecondaryChat.FallbackHeading;
        var previewDesc = tile.SecondaryChat.FallbackDescription;
        var previewIcon = tile.SecondaryChat.FallbackIcon;
        tile.EndGalleryPreview(previous);

        var columnsMode = tile.Modes.Single(static m => m.Platform == StreamingPlatform.YouTube && m.Layout == ChatDisplayLayout.Columns);
        tile.SelectModeCommand.Execute(columnsMode);
        var liveWaitingHeading = tile.SecondaryChat.FallbackHeading;
        var liveWaitingDesc = tile.SecondaryChat.FallbackDescription;
        var liveWaitingIcon = tile.SecondaryChat.FallbackIcon;

        tile.SelectModeCommand.Execute(singleMode);
        uiSettings.SetValue(SettingsKeys.ChatTileDisplayMode, singleMode.SettingsValue);

        var prev2 = tile.BeginGalleryPreview(ChatDisplayLayout.Columns, "Образовательный канал", ChatFallbackTone.Waiting);
        Assert.That(uiSettings.GetStringValue(SettingsKeys.ChatTileDisplayMode), Is.EqualTo(singleMode.SettingsValue),
            "Предпросмотр галереи не должен перезаписывать настройку режима чата.");
        tile.EndGalleryPreview(prev2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tile.SelectedMode, Is.EqualTo(singleMode));
            Assert.That(uiSettings.GetStringValue(SettingsKeys.ChatTileDisplayMode), Is.EqualTo(singleMode.SettingsValue));
            Assert.That(previewHeading, Is.EqualTo(liveWaitingHeading));
            Assert.That(previewDesc, Is.EqualTo(liveWaitingDesc));
            Assert.That(previewIcon, Is.EqualTo(liveWaitingIcon));
        }
    }

    private sealed class DenyAccountMessenger : IChatAccountMessenger
    {
        public bool CanSendAs(ChatSenderAccount account) => false;
        public Task<ChatAccountSendResult> SendAsAsync(ChatSenderAccount account, string streamId, string text) =>
            Task.FromResult(new ChatAccountSendResult(ChatEnqueueResult.NotConnected, ChatDeliveryStatus.Rejected, 0));
    }

    private sealed class StaticHistorySettings(ChatSettings current) : IChatHistorySettingsProvider
    {
        public event Action<ChatSettings>? Changed
        {
            add { }
            remove { }
        }

        public ChatSettings GetCurrent() => current;
    }

    private sealed class StubWebChatLoginDialog(PlatformWebChatLoginResult result) : IPlatformWebChatLoginDialog
    {
        public PlatformWebChatLoginRequest? LastRequest { get; private set; }

        public Task<PlatformWebChatLoginResult> SignInAsync(PlatformWebChatLoginRequest request)
        {
            LastRequest = request;
            return Task.FromResult(result);
        }
    }

    private sealed class StubTargetChannelProvider : ITargetChannelProvider
    {
        public TargetChannelState Current { get; } = new("chan", "chan", false, true);
        public void BeginSession() { }
        public void EndSession() { }
    }

    private sealed class StubStreamStatus : IStreamStatus
    {
        public StreamStatus CurrentStatus => StreamStatus.Online;
        public StreamInfo CurrentStream { get; } = new() { Id = "video-1", Title = "Live" };
        public StreamStatusSnapshot GetSnapshot() => throw new NotSupportedException();
        public Task RefreshLiveSnapshotAsync() => Task.CompletedTask;
    }

    private sealed class MutableStreamStatus : IStreamStatus
    {
        public StreamStatus CurrentStatus { get; set; } = StreamStatus.Offline;
        public StreamInfo? CurrentStream { get; set; }
        public StreamStatusSnapshot GetSnapshot() => new(CurrentStatus, CurrentStream, null);
        public Task RefreshLiveSnapshotAsync() => Task.CompletedTask;
    }

    private sealed class StubPlatform(StreamingPlatform id, string displayName) : IChatPlatform
    {
        public StreamingPlatform Id => id;
        public string DisplayName => displayName;
        public PlatformCapabilities Capabilities => PlatformCapabilities.None;
        public bool IsEnabled => true;
        public bool IsConnected => true;
        public ChatConnectionStatus? ChatStatus { get; set; }
        public ChatConnectionStatus? CaptureChatStatus(BotLifecyclePhase phase) => ChatStatus;
        public IStreamStatus StreamStatus { get; } = new MutableStreamStatus();
        public IPlatformMessenger Messenger => throw new NotSupportedException();
        public IChatAccountMessenger? AccountMessenger { get; init; }
    }

    private sealed class StubYouTubePlatform(
        IStreamStatus status,
        IChatAccountMessenger messenger,
        ChannelCatalogStore? catalog = null) : IChatPlatform
    {
        public StreamingPlatform Id => StreamingPlatform.YouTube;
        public string DisplayName => "YouTube";
        public PlatformCapabilities Capabilities => PlatformCapabilities.ServerChatHistory;
        public bool IsEnabled => true;
        public bool IsConnected => true;
        public string? ConfiguredChannel => catalog?.GetActiveChannel(Id)?.Handle;
        public string? ConfiguredChannelDisplayName => catalog?.GetActiveChannel(Id)?.DisplayName ?? ConfiguredChannel;
        public IStreamStatus StreamStatus => status;
        public IPlatformMessenger Messenger => throw new NotSupportedException();
        public IChatAccountMessenger? AccountMessenger => messenger;
        public string BuildNativeChatUrl(StreamInfo stream) => $"https://www.youtube.com/live_chat?v={stream.Id}&is_popout=1";
        public string BuildStreamUrl(StreamInfo? stream = null) => $"https://www.youtube.com/watch?v={stream?.Id}";
    }

    private sealed class StubAccountMessenger : IChatAccountMessenger
    {
        public ChannelKey? LastAddress { get; private set; }
        public string? LastReplyTo { get; private set; }
        public string? LastText { get; private set; }
        public CommandResponseMark? LastMark { get; private set; }
        public Task<ChatAccountSendResult> Delivery { get; set; } =
            Task.FromResult(new ChatAccountSendResult(ChatEnqueueResult.Queued, ChatDeliveryStatus.Sent, 1));

        public Task<ChatAccountSendResult> SendToAsync(
            ChatSenderAccount account, ChannelKey channel, string? streamId, string text, string? replyToMessageId = null, CommandResponseMark? mark = null)
        {
            LastAddress = channel;
            LastReplyTo = replyToMessageId;
            LastText = text;
            LastMark = mark;
            return Delivery;
        }

        public bool CanSendAs(ChatSenderAccount account) => true;
        public Task<ChatAccountSendResult> SendAsAsync(ChatSenderAccount account, string streamId, string text) =>
            Task.FromResult(new ChatAccountSendResult(ChatEnqueueResult.Queued, ChatDeliveryStatus.Sent, 1));
    }

    private sealed class StubShellLauncher : IShellLauncher
    {
        public List<string> Opened { get; } = [];

        public bool Open(string pathOrUrl)
        {
            Opened.Add(pathOrUrl);
            return true;
        }
        public bool Reveal(string path) => true;
        public bool Start(string executable, params string[] arguments) => true;
    }

    private sealed class StubClipboard : IClipboardService
    {
        public string? Text { get; private set; }

        public bool TrySetText(string? text)
        {
            Text = text;
            return true;
        }
    }

    private sealed class StubDialogService : IDialogService
    {
        public Task<bool> ShowAsync(IDialogViewModel viewModel) => Task.FromResult(false);
        public Task<bool> ReplaceAsync(IDialogViewModel viewModel) => Task.FromResult(false);
        public bool Confirm(string title, string message, bool defaultYes = false) => false;
        public bool ConfirmWarning(string title, string message, bool defaultYes = false) => false;
        public void Info(string title, string message) { }
        public void Warning(string title, string message) { }
        public void Error(string title, string message) { }
    }
}
