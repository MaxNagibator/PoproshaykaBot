using KeepShell.Services;
using KeepShell.Services.Modal;
using KeepShell.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Infrastructure;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Statistics.Linking;
using PoproshaykaBot.Core.Users;
using PoproshaykaBot.Wpf.Tests.Support;
using PoproshaykaBot.Wpf.ViewModels;
using PoproshaykaBot.Wpf.ViewModels.Dialogs;
using PoproshaykaBot.Wpf.ViewModels.Settings;
using PoproshaykaBot.Wpf.ViewModels.Settings.Contributors;
using System.IO;

namespace PoproshaykaBot.Wpf.Tests.Users;

[TestFixture]
public sealed class UserStatisticsChannelSlicesTests
{
    private string _root = null!;

    private static readonly ChannelKey TwitchMain = new(StreamingPlatform.Twitch, "1001");
    private static readonly ChannelKey YouTubeMain = new(StreamingPlatform.YouTube, "UC_yt_1");
    private static readonly ChannelKey YouTubeSecond = new(StreamingPlatform.YouTube, "UC_yt_2");

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), $"poproshayka-wpf-slices-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Test]
    public void Slice_selector_exposes_All_channels_groups_and_unattributed_buckets()
    {
        var (_, catalog, _, page, _) = CreatePage(seedUnattributed: true);
        using (page)
        {
            var labels = page.SliceOptions.Select(static o => o.Label).ToList();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(labels, Does.Contain("Все каналы"));
                Assert.That(labels, Does.Contain("Twitch · tw_main"));
                Assert.That(labels, Does.Contain("YouTube · Канал A"));
                Assert.That(labels, Does.Contain("Группа: Основные"));
                Assert.That(labels, Does.Contain("Twitch · старые данные без канала"));
            }

            page.SelectedSliceOption = page.SliceOptions.Single(o => o.Slice.Kind == StatisticsSliceKind.Channel && o.Slice.Channel == YouTubeMain);
            Assert.That(page.Users.Select(static u => u.MessageCount), Is.EqualTo(new[] { 6UL }));
            Assert.That(page.VisibleCountText, Is.EqualTo("Показано 1 из 3"));

            page.SelectedSliceOption = page.SliceOptions.Single(o => o.Slice.Kind == StatisticsSliceKind.ChannelGroup);
            Assert.That(page.Users.Sum(static u => (long)u.MessageCount), Is.EqualTo(10L));
            Assert.That(page.VisibleCountText, Is.EqualTo("Показано 2 из 3"));

            page.SelectedSliceOption = page.SliceOptions.Single(o => o.Slice.Kind == StatisticsSliceKind.UnattributedPlatform);
            Assert.That(page.Users, Has.Count.EqualTo(1));
            Assert.That(page.Users[0].Name, Is.EqualTo("LegacyUser"));

            catalog.Mutate(s => s.Groups.Add(new()
            {
                Id = "g2",
                Name = "Новые",
                Channels = [new() { Platform = YouTubeSecond.Platform, ChannelId = YouTubeSecond.ChannelId }],
            }));

            Assert.That(page.SliceOptions.Select(static o => o.Label), Does.Contain("Группа: Новые"));
        }
    }

    [Test]
    public void Editing_members_of_the_selected_group_updates_the_rating_without_new_messages()
    {
        var (repo, catalog, _, page, _) = CreatePage(seedUnattributed: true);
        using (page)
        {
            page.SelectedSliceOption = page.SliceOptions.Single(o => o.Slice.Kind == StatisticsSliceKind.ChannelGroup);
            var groupId = page.SelectedSliceOption.Id;
            var version = repo.DataVersion;
            Assert.That(page.Users, Has.Count.EqualTo(2));

            catalog.Mutate(settings => settings.Groups.Single().Channels.RemoveAll(member => member.Key == YouTubeMain));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(repo.DataVersion, Is.EqualTo(version));
                Assert.That(page.SelectedSliceOption.Id, Is.EqualTo(groupId));
                Assert.That(page.Users.Single().Name, Is.EqualTo("AliceTw"));
                Assert.That(page.TotalMessages, Is.EqualTo("4"));
                Assert.That(page.VisibleCountText, Is.EqualTo("Показано 1 из 3"));
            }
        }
    }

    [Test]
    public void Refresh_replaces_only_the_changed_viewer_and_updates_the_selected_place()
    {
        var (repo, _, _, page, _) = CreatePage(seedUnattributed: true);
        using (page)
        {
            var leader = page.Users[0];
            var second = page.Users[1];
            var legacy = page.Users[2];
            page.SelectedRow = leader;
            var updates = 0;
            page.Users.CollectionChanged += (_, _) => updates++;

            page.RefreshCommand.Execute(null);
            Assert.That(updates, Is.Zero);

            repo.TrackMessage(TwitchMain, second.Key, "Переименован");
            page.RefreshCommand.Execute(null);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(updates, Is.EqualTo(1));
                Assert.That(page.Users[1].Name, Is.EqualTo("Переименован"));
                Assert.That(page.Users[1].MessageCount, Is.EqualTo(5UL));
                Assert.That(page.Users[1].Avatar.Name, Is.EqualTo("Переименован"));
                Assert.That(page.Users[2], Is.SameAs(legacy));
            }

            repo.IncrementBonusPoints(StatisticsCounterTarget.ForChannel(TwitchMain), second.Key, 10);
            page.RefreshCommand.Execute(null);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(page.Users[0].Points, Is.EqualTo(15));
                Assert.That(page.SelectedRow, Is.SameAs(leader));
                Assert.That(page.SelectedPlaceText, Is.EqualTo("2-е место из 3"));
                Assert.That(page.Users[1].Share, Is.EqualTo(6d / 15));
                Assert.That(page.Users[2], Is.SameAs(legacy));
            }
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Transfer_updates_channels_without_replacing_unchanged_rankings(bool hadTargetMessages)
    {
        var (repo, _, _, page, _) = CreatePage(seedUnattributed: false);
        using (page)
        {
            var viewer = new PlatformUserKey(StreamingPlatform.YouTube, "yt_alice");
            var other = new PlatformUserKey(StreamingPlatform.YouTube, "yt_bob");
            repo.TrackMessage(YouTubeMain, other, "BobYt");
            if (hadTargetMessages)
            {
                repo.TrackMessage(YouTubeSecond, viewer, "AliceYt");
            }

            page.RefreshCommand.Execute(null);
            var original = page.Users.ToArray();
            var alice = page.Users.Single(row => row.Key == viewer);
            page.SelectedRow = alice;
            var channels = alice.ChannelBreakdowns;
            Assert.That(alice.HasChannelBreakdowns, Is.EqualTo(hadTargetMessages));
            Assert.That(channels.Any(row => row.Target.AsChannelKey == YouTubeMain), Is.True);
            var updated = new List<string?>();
            alice.PropertyChanged += (_, e) => updated.Add(e.PropertyName);
            var replacements = 0;
            page.Users.CollectionChanged += (_, _) => replacements++;

            var result = repo.ExecuteTransfer(new PointsTransferRequest(
                PointsTransferSource.ForChannel(YouTubeMain), YouTubeSecond, PointsTransferMode.AllCounters));
            page.RefreshCommand.Execute(null);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.TransferredCount, Is.EqualTo(2));
                Assert.That(replacements, Is.Zero);
                Assert.That(page.Users, Is.EqualTo(original));
                Assert.That(page.SelectedRow, Is.SameAs(alice));
                Assert.That(alice.ChannelBreakdowns, Is.Not.SameAs(channels));
                Assert.That(alice.ChannelBreakdowns.Single().Target.AsChannelKey, Is.EqualTo(YouTubeSecond));
                Assert.That(alice.HasChannelBreakdowns, Is.False);
                Assert.That(alice.Aggregate.ChannelBreakdowns.Single().MessageCount, Is.EqualTo(hadTargetMessages ? 7UL : 6UL));
                Assert.That(page.SelectedAdjustmentTarget?.Target.AsChannelKey, Is.EqualTo(YouTubeSecond));
                Assert.That(updated, Does.Contain(nameof(alice.ChannelBreakdowns)));
                Assert.That(updated.Contains(nameof(alice.HasChannelBreakdowns)), Is.EqualTo(hadTargetMessages));
            }
        }
    }

    [Test]
    public void Clearing_a_group_with_the_same_viewers_also_clears_the_name_filter()
    {
        var (_, _, _, page, _) = CreatePage(seedUnattributed: false);
        using (page)
        {
            var original = page.Users.ToArray();
            page.SelectedSliceOption = page.SliceOptions.Single(o => o.Slice.Kind == StatisticsSliceKind.ChannelGroup);
            page.FilterText = "AliceTw";
            Assert.That(page.Users, Has.Count.EqualTo(1));
            Assert.That(page.Users[0].Share, Is.EqualTo(1));

            page.ClearFilterCommand.Execute(null);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(page.IsFilterActive, Is.False);
                Assert.That(page.Users, Is.EqualTo(original));
                Assert.That(page.Users[1].Share, Is.EqualTo(4d / 6));
                Assert.That(page.Users[1].Position, Is.EqualTo(2));
            }
        }
    }

    [Test]
    public void Refresh_rebuilds_rows_for_changed_point_terms_and_rank_thresholds()
    {
        var manager = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_root, "settings.json"));
        var (_, _, _, page, _) = CreatePage(seedUnattributed: false, manager);
        using (page)
        {
            var original = page.Users[0];
            page.SelectedRow = original;
            manager.UpdateCurrent(settings => settings.Ranks.PointTerm.Many = "монет");
            page.RefreshCommand.Execute(null);
            Assert.That(page.SelectedRow!.Summary, Does.Contain("6 монет"));
            Assert.That(original.ChannelBreakdowns[0].PointsDisplay, Does.Not.Contain("монет"));

            manager.UpdateCurrent(settings => settings.Ranks.Ranks = [new("♚", "ТЕСТ", 6)]);
            page.RefreshCommand.Execute(null);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(page.SelectedRow!.RankDisplay, Does.Contain("ТЕСТ"));
                Assert.That(page.SelectedRow.ChannelBreakdowns[0].PointsDisplay, Does.Contain("6 монет"));
                Assert.That(page.Users[1].Standing.Current, Is.EqualTo(UserRank.Unranked));
            }
        }
    }

    [Test]
    public void Channel_labels_follow_the_snapshot_that_supplied_each_row()
    {
        var (_, catalog, _, page, _) = CreatePage(seedUnattributed: false);
        using (page)
        {
            var before = page.Users.Single(row => row.Key.Platform == StreamingPlatform.YouTube);
            catalog.Mutate(settings => settings.Channels.Single(channel => channel.ChannelId == YouTubeMain.ChannelId).DisplayName = "Новое имя");
            var after = page.Users.Single(row => row.Key == before.Key);
            var breakdowns = after.ChannelBreakdowns;
            var accounts = after.LinkedAccounts;
            Assert.That(page.TrySelect(before.Key), Is.True);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(before.ChannelBreakdowns.Single().Label, Is.EqualTo("YouTube · Канал A"));
                Assert.That(after.ChannelBreakdowns.Single().Label, Is.EqualTo("YouTube · Новое имя"));
                Assert.That(page.SliceOptions.Single(option => option.Slice.Channel == YouTubeMain).Label, Is.EqualTo("YouTube · Новое имя"));
                Assert.That(page.SelectedRow!.ChannelBreakdowns, Is.SameAs(breakdowns));
                Assert.That(page.SelectedRow.LinkedAccounts, Is.SameAs(accounts));
                Assert.That(page.SelectedAdjustmentTarget!.Label, Does.Contain("Новое имя"));
            }
        }
    }

    [Test]
    public async Task Link_and_unlink_via_Users_page_merge_and_separate_rows_without_losing_counters()
    {
        var twAlice = new PlatformUserKey(StreamingPlatform.Twitch, "tw_alice");
        var ytAlice = new PlatformUserKey(StreamingPlatform.YouTube, "yt_alice");
        var (repo, _, _, page, dialogs) = CreatePage(seedUnattributed: false);
        using (page)
        {
            dialogs.NextLinkTarget = ytAlice;

            Assert.That(page.TrySelect(twAlice), Is.True);
            Assert.That(page.Users, Has.Count.EqualTo(2));

            var updates = new List<string?>();
            page.PropertyChanged += (_, e) => updates.Add(e.PropertyName);
            await page.LinkAccountCommand.ExecuteAsync(null);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(page.Users, Has.Count.EqualTo(1));
                Assert.That(updates.Count(name => name == nameof(page.VisibleCountText)), Is.EqualTo(1));
                Assert.That(page.Users[0].IsLinked, Is.True);
                Assert.That(page.Users[0].HasChannelBreakdowns, Is.True);
                Assert.That(page.Users[0].ChannelBreakdowns, Has.Count.EqualTo(2));
                Assert.That(page.HasMultipleAdjustmentTargets, Is.True);
                Assert.That(page.TrySelect(ytAlice), Is.True, "TrySelect должен находить объединённую строку по любому связанному аккаунту");
            }

            page.FilterText = "  ALICEtw ";
            Assert.That(page.Users.Single(), Is.SameAs(page.SelectedRow));
            page.FilterText = "YT_ALICE";
            Assert.That(page.Users.Single(), Is.SameAs(page.SelectedRow));
            page.FilterText = string.Empty;

            var linkedYtRow = page.SelectedRow!.LinkedAccounts.Single(a => a.Key == ytAlice);
            updates.Clear();
            await page.UnlinkAccountCommand.ExecuteAsync(linkedYtRow);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(page.Users, Has.Count.EqualTo(2));
                Assert.That(updates.Count(name => name == nameof(page.VisibleCountText)), Is.EqualTo(1));
                Assert.That(repo.GetLinkedKeys(twAlice), Is.EquivalentTo(new[] { twAlice }));
                Assert.That(repo.FindViewerById(StatisticsSlice.ForChannel(TwitchMain), twAlice)!.MessageCount, Is.EqualTo(4UL));
                Assert.That(repo.FindViewerById(StatisticsSlice.ForChannel(YouTubeMain), ytAlice)!.MessageCount, Is.EqualTo(6UL));
            }
        }
    }

    [Test]
    public async Task ChannelGroups_contributor_saves_groups()
    {
        var catalog = new ChannelCatalogStore(null, Path.Combine(_root, "channels.json"));
        catalog.EnsureChannelKnown(TwitchMain, "tw_main");
        catalog.EnsureChannelKnown(YouTubeMain, "Канал A");

        var repo = new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance);
        var catalogVm = new ChannelCatalogSettingsSectionViewModel(catalog);
        var vm = new ChannelGroupsSettingsSectionViewModel(catalog, repo);
        var contributor = new ChannelsSettingsSectionContributor(catalogVm, vm, catalog);

        contributor.Load(new SettingsSessionState { Settings = new() });
        using var dirtySub = contributor.SubscribeDirty(new SettingsSessionState { Settings = new() }, static () => { }, static () => { });

        vm.NewGroupName = "Стримы";
        vm.AddGroupCommand.Execute(null);
        vm.SelectedGroup!.Channels[0].IsSelected = true;

        Assert.That(contributor.ValidateBeforeSave(), Is.Null);
        var saved = await contributor.SaveAsync(new(), appSettingsWritten: true);
        Assert.That(saved.Written, Is.True);
        Assert.That(catalog.FindGroup("Стримы")?.Channels, Has.Count.EqualTo(1));
    }

    [Test]
    public void Adjustment_default_prefers_most_recent_LastSeen_channel_and_ChannelGroups_includes_history_channels()
    {
        var time = new ManualTimeProvider();
        var settingsManager = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_root, "settings-f10.json"));
        var catalog = new ChannelCatalogStore(null, Path.Combine(_root, "channels-f10.json"));
        catalog.EnsureChannelKnown(TwitchMain, "tw_main");
        catalog.EnsureChannelKnown(YouTubeMain, "Канал A");

        var repo = new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance, time);
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var linking = new AccountLinkingService(repo, bus, time);
        var dialogs = new LinkDialogStub();

        var twBob = new PlatformUserKey(StreamingPlatform.Twitch, "tw_bob");
        var ytBob = new PlatformUserKey(StreamingPlatform.YouTube, "yt_bob");
        repo.TrackMessage(TwitchMain, twBob, "BobTw");
        repo.IncrementBonusPoints(StatisticsCounterTarget.ForChannel(TwitchMain), twBob, 500, "BobTw");
        time.Advance(TimeSpan.FromHours(2));
        repo.TrackMessage(YouTubeMain, ytBob, "BobYt");
        repo.IncrementBonusPoints(StatisticsCounterTarget.ForChannel(YouTubeMain), ytBob, 10, "BobYt");
        repo.LinkAccounts([twBob, ytBob], AccountLinkOrigin.StreamerManual, new(AccountLinkAuthorKind.Streamer, StreamingPlatform.Twitch, "b", "Streamer"), allowMergeExistingGroups: true, out _);

        using var page = new UserStatisticsPageViewModel(
            repo,
            null!,
            new UserRankService(settingsManager),
            new UserPointsManagementService(repo, settingsManager, bus, NullLogger<UserPointsManagementService>.Instance),
            new FakeChannelProvider(),
            settingsManager,
            dialogs,
            bus,
            new MemorySettings(),
            FakeAvatarCache.CreateProvider(),
            channelCatalog: catalog,
            accountLinking: linking);
        // Switch to TwitchMain where ytBob wouldn't appear individually, then TrySelect(ytBob) to verify cross-slice reset & default target
        page.SelectedSliceOption = page.SliceOptions.Single(o => o.Slice.Kind == StatisticsSliceKind.AllChannels);
        page.SelectedRow = page.Users.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(page.SelectedAdjustmentTarget?.Target.AsChannelKey, Is.EqualTo(YouTubeMain));
            page.SelectedSliceOption = page.SliceOptions.Single(o => o.Slice.Channel == YouTubeMain);
            Assert.That(page.TrySelect(twBob), Is.True);
        }

        var historyStore = new BroadcastHistoryStore(
            NullLogger<BroadcastHistoryStore>.Instance,
            Path.Combine(_root, "broadcasts-f12.json"),
            Path.Combine(_root, "stream_sessions-f12.json"));
        historyStore.TryAppend(new BroadcastRecord
        {
            Id = Guid.NewGuid(),
            StartedAt = time.GetUtcNow(),
            EndedAt = time.GetUtcNow().AddHours(1),
            Platforms =
            [
                new BroadcastPlatformRecord
                {
                    Platform = YouTubeSecond.Platform,
                    Channel = "Канал из истории",
                    ChannelId = YouTubeSecond.ChannelId,
                    StartedAt = time.GetUtcNow(),
                    EndedAt = time.GetUtcNow().AddHours(1),
                },
            ],
        });

        var groupsVm = new ChannelGroupsSettingsSectionViewModel(catalog, repo, historyStore);
        groupsVm.Load();
        groupsVm.NewGroupName = "Все каналы";
        groupsVm.AddGroupCommand.Execute(null);

        Assert.That(groupsVm.SelectedGroup!.Channels.Any(c => c.Key == YouTubeSecond && c.Label.Contains("Канал из истории")), Is.True);
    }

    private (
        UserStatisticsRepository Repo,
        ChannelCatalogStore Catalog,
        AccountLinkingService Linking,
        UserStatisticsPageViewModel Page,
        LinkDialogStub Dialogs) CreatePage(bool seedUnattributed, SettingsManager? settingsManager = null)
    {
        settingsManager ??= new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_root, "settings.json"));
        var catalog = new ChannelCatalogStore(null, Path.Combine(_root, "channels.json"));
        var repo = new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance);
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var linking = new AccountLinkingService(repo, bus);
        var dialogs = new LinkDialogStub();

        catalog.Save(new ChannelsSettings
        {
            Channels =
            [
                new() { Platform = TwitchMain.Platform, ChannelId = TwitchMain.ChannelId, DisplayName = "tw_main" },
                new() { Platform = YouTubeMain.Platform, ChannelId = YouTubeMain.ChannelId, DisplayName = "Канал A" },
                new() { Platform = YouTubeSecond.Platform, ChannelId = YouTubeSecond.ChannelId, DisplayName = "Канал B" },
            ],
            Groups =
            [
                new()
                {
                    Id = "main",
                    Name = "Основные",
                    Channels =
                    [
                        new() { Platform = TwitchMain.Platform, ChannelId = TwitchMain.ChannelId },
                        new() { Platform = YouTubeMain.Platform, ChannelId = YouTubeMain.ChannelId },
                    ],
                },
            ],
        });

        if (seedUnattributed)
        {
            repo.SeedPlatform(StreamingPlatform.Twitch,
            [
                new() { UserId = "legacy_1", Name = "LegacyUser", MessageCount = 3 },
            ]);
        }

        var twAlice = new PlatformUserKey(StreamingPlatform.Twitch, "tw_alice");
        var ytAlice = new PlatformUserKey(StreamingPlatform.YouTube, "yt_alice");
        for (var i = 0; i < 4; i++)
        {
            repo.TrackMessage(TwitchMain, twAlice, "AliceTw");
        }

        for (var i = 0; i < 6; i++)
        {
            repo.TrackMessage(YouTubeMain, ytAlice, "AliceYt");
        }

        var page = new UserStatisticsPageViewModel(
            repo,
            null!,
            new UserRankService(settingsManager),
            new UserPointsManagementService(repo, settingsManager, bus, NullLogger<UserPointsManagementService>.Instance),
            new FakeChannelProvider(),
            settingsManager,
            dialogs,
            bus,
            new MemorySettings(),
            FakeAvatarCache.CreateProvider(),
            channelCatalog: catalog,
            accountLinking: linking);

        return (repo, catalog, linking, page, dialogs);
    }

    private sealed class FakeChannelProvider : IChannelProvider
    {
        public string? Channel => "tw_main";
    }

    private sealed class LinkDialogStub : IDialogService
    {
        public PlatformUserKey? NextLinkTarget { get; set; }

        public Task<bool> ShowAsync(IDialogViewModel viewModel)
        {
            if (viewModel is LinkAccountDialogViewModel linkVm && NextLinkTarget is { } target)
            {
                linkVm.SelectedCandidate = linkVm.FilteredCandidates.Single(c => c.Key == target);
                return Task.FromResult(true);
            }

            return Task.FromResult(false);
        }

        public Task<bool> ReplaceAsync(IDialogViewModel viewModel) => Task.FromResult(false);
        public bool Confirm(string title, string message, bool defaultYes = false) => true;
        public bool ConfirmWarning(string title, string message, bool defaultYes = false) => true;
        public void Info(string title, string message) { }
        public void Warning(string title, string message) { }
        public void Error(string title, string message) { }
    }
}
