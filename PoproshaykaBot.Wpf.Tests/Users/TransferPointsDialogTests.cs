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
using System.IO;

namespace PoproshaykaBot.Wpf.Tests.Users;

[TestFixture]
public sealed class TransferPointsDialogTests
{
    private string _root = null!;

    private static readonly ChannelKey TwitchMain = new(StreamingPlatform.Twitch, "tw_main");
    private static readonly ChannelKey TwitchAlt = new(StreamingPlatform.Twitch, "tw_alt");
    private static readonly ChannelKey YouTubeMain = new(StreamingPlatform.YouTube, "UC_yt_main");

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), $"poproshayka-wpf-transfer-{Guid.NewGuid():N}");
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
    public async Task Dialog_preview_filters_manual_selection_and_excludes_same_target()
    {
        var catalog = new ChannelCatalogStore(null, Path.Combine(_root, "channels.json"));
        catalog.Save(new ChannelsSettings
        {
            Channels =
            [
                new() { Platform = TwitchMain.Platform, ChannelId = TwitchMain.ChannelId, DisplayName = "Основной Twitch" },
                new() { Platform = TwitchAlt.Platform, ChannelId = TwitchAlt.ChannelId, DisplayName = "Второй Twitch" },
                new() { Platform = YouTubeMain.Platform, ChannelId = YouTubeMain.ChannelId, DisplayName = "YouTube" },
            ],
        });

        var repo = new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance);
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var transferService = new PointsTransferService(repo, bus);
        var dialogs = new StubDialogService { ConfirmWarningResult = true };

        var u1 = new PlatformUserKey(StreamingPlatform.Twitch, "u1");
        var u2 = new PlatformUserKey(StreamingPlatform.Twitch, "u2");
        var yt1 = new PlatformUserKey(StreamingPlatform.YouTube, "yt1");

        repo.SeedChannel(TwitchMain,
        [
            new() { UserId = "u1", Name = "Alice", MessageCount = 5, BonusPoints = 10 },
            new() { UserId = "u2", Name = "Bob", MessageCount = 3, BonusPoints = 2 },
        ]);
        repo.SeedChannel(YouTubeMain,
        [
            new() { UserId = "yt1", Name = "AliceYT", MessageCount = 1 },
        ]);
        repo.LinkAccounts([u1, yt1], AccountLinkOrigin.StreamerManual, new(AccountLinkAuthorKind.Streamer, ActorDisplayName: "host"), true, out _);

        var dialog = new TransferPointsDialogViewModel(
            repo,
            transferService,
            catalog,
            new PointTerm(),
            dialogs,
            initialSource: PointsTransferSource.ForChannel(TwitchMain),
            filteredUserKeys: [u1],
            initialSelectedUserKeys: [u1],
            hasPageFilter: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dialog.SelectedSource?.Source, Is.EqualTo(PointsTransferSource.ForChannel(TwitchMain)));
            Assert.That(dialog.TargetOptions.Any(t => t.Channel == TwitchMain), Is.False);
            Assert.That(dialog.TransferredCount, Is.EqualTo(2));
            Assert.That(dialog.CanUseFilteredScope, Is.True);
        }

        dialog.SelectedTarget = dialog.TargetOptions.Single(t => t.Channel == YouTubeMain);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dialog.IsCrossPlatform, Is.True);
            Assert.That(dialog.TransferredCount, Is.EqualTo(1));
            Assert.That(dialog.SkippedCount, Is.EqualTo(1));
            Assert.That(dialog.PreviewUsers.Single(u => u.SourceUserKey == u1).StatusText, Is.EqualTo("Перенесётся"));
            Assert.That(dialog.PreviewUsers.Single(u => u.SourceUserKey == u2).StatusText, Is.EqualTo("Пропущен: нет связанного аккаунта"));
        }

        dialog.SelectedTarget = dialog.TargetOptions.Single(t => t.Channel == TwitchAlt);
        dialog.IsScopeFiltered = true;
        Assert.That(dialog.TransferredCount, Is.EqualTo(1));

        dialog.IsScopeSelected = true;
        Assert.That(dialog.TransferredCount, Is.EqualTo(1));
        dialog.SelectAllUsersCommand.Execute(null);
        Assert.That(dialog.TransferredCount, Is.EqualTo(2));

        dialogs.ConfirmWarningResult = false;
        await dialog.ExecuteTransferCommand.ExecuteAsync(null);
        Assert.That(dialog.HasCompleted, Is.False);
        Assert.That(repo.QuerySlice(StatisticsSlice.ForChannel(TwitchAlt)), Is.Empty);

        dialogs.ConfirmWarningResult = true;
        dialog.IsModeAdjustmentsOnly = true;
        await dialog.ExecuteTransferCommand.ExecuteAsync(null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dialog.HasCompleted, Is.True);
            Assert.That(dialog.ExecutionResult?.Result.TransferredCount, Is.EqualTo(2));
            Assert.That(dialog.ExecuteTransferCommand.CanExecute(null), Is.False);
            Assert.That(repo.FindViewerById(StatisticsSlice.ForChannel(TwitchAlt), u1)?.BonusPoints, Is.EqualTo(10UL));
            Assert.That(repo.FindViewerById(StatisticsSlice.ForChannel(TwitchMain), u1)?.MessageCount, Is.EqualTo(5UL));
            Assert.That(repo.FindViewerById(StatisticsSlice.ForChannel(TwitchMain), u1)?.BonusPoints, Is.EqualTo(0UL));
        }
    }

    [TestCase(true, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    public async Task Users_page_reloads_only_new_data_after_a_transfer(bool confirmedHere, bool lateMessage)
    {
        var settingsManager = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_root, "settings.json"));
        var catalog = new ChannelCatalogStore(null, Path.Combine(_root, "channels.json"));
        catalog.Save(new ChannelsSettings
        {
            Channels =
            [
                new() { Platform = TwitchMain.Platform, ChannelId = TwitchMain.ChannelId, DisplayName = "Основной Twitch" },
            ],
        });

        var repo = new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance);
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var transferService = new PointsTransferService(repo, bus);
        var dialogs = new StubDialogService
        {
            ConfirmWarningResult = true,
            OnShowAsync = async vm =>
            {
                if (vm is TransferPointsDialogViewModel transferVm)
                {
                    Assert.That(transferVm.SelectedSource?.Source, Is.EqualTo(PointsTransferSource.ForUnattributed(StreamingPlatform.Twitch)));
                    transferVm.SelectedTarget = transferVm.TargetOptions.Single(t => t.Channel == TwitchMain);
                    if (confirmedHere)
                    {
                        await transferVm.ExecuteTransferCommand.ExecuteAsync(null);
                    }
                    else
                    {
                        await transferService.TransferAsync(new(
                            PointsTransferSource.ForUnattributed(StreamingPlatform.Twitch),
                            TwitchMain,
                            PointsTransferMode.AllCounters));
                    }

                    if (lateMessage)
                    {
                        // Новая запись успела попасть и в автосохранение, пока пользователь читает результат.
                        repo.TrackMessage(TwitchMain, new(StreamingPlatform.Twitch, "late"), "Late");
                        repo.CreateSnapshotAndMarkSaved();
                    }

                    transferVm.CloseCommand.Execute(null);
                    return confirmedHere;
                }

                return false;
            },
        };

        repo.SeedPlatform(StreamingPlatform.Twitch,
        [
            new() { UserId = "legacy_1", Name = "LegacyAlice", MessageCount = 4, BonusPoints = 6 },
        ]);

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
            accountLinking: new AccountLinkingService(repo, bus),
            pointsTransfer: transferService);

        string? statusMessage = null;
        page.StatusReported += (msg, _) => statusMessage = msg;

        page.SelectedSliceOption = page.SliceOptions.Single(o => o.Slice.Kind == StatisticsSliceKind.UnattributedPlatform);
        Assert.That(page.TrySelect("legacy_1"), Is.True);

        var refreshes = 0;
        page.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(page.VisibleCountText))
            {
                refreshes++;
            }
        };

        await page.TransferPointsCommand.ExecuteAsync(null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(page.SliceOptions.Any(o => o.Slice.Kind == StatisticsSliceKind.UnattributedPlatform), Is.False);
            Assert.That(page.SelectedSliceOption.Slice.Kind, Is.EqualTo(StatisticsSliceKind.AllChannels));
            Assert.That(refreshes, Is.EqualTo(lateMessage ? 2 : 1));
            string[] expected = lateMessage ? ["legacy_1", "late"] : ["legacy_1"];
            Assert.That(page.Users.Select(row => row.UserId), Is.EquivalentTo(expected));
            if (confirmedHere)
            {
                Assert.That(page.SelectedRow?.Points, Is.EqualTo(10L));
                Assert.That(statusMessage, Does.Contain("Перенос баллов завершён"));
            }
            else
            {
                Assert.That(statusMessage, Is.Null);
            }
        }
    }

    [Test]
    public void Manual_checks_keep_the_same_rows_until_the_preview_changes()
    {
        var repo = new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance);
        var alice = new PlatformUserKey(StreamingPlatform.Twitch, "alice");
        var bob = new PlatformUserKey(StreamingPlatform.Twitch, "bob");
        repo.TrackMessage(TwitchMain, alice, "Alice");
        repo.TrackMessage(TwitchMain, bob, "Bob");
        var dialog = CreateManualDialog(repo);
        var initial = dialog.PreviewUsers.ToArray();
        var publishedCounts = new List<int>();
        dialog.PreviewUsers.CollectionChanged += (_, _) => publishedCounts.Add(dialog.PreviewUsers.Count);

        dialog.IsScopeSelected = true;
        Assert.That(dialog.PreviewUsers.Any(row => row.IsSelected), Is.False);
        Assert.That(dialog.PreviewUsers.Select(row => row.StatusText), Is.All.EqualTo("Не выбран"));
        dialog.SelectAllUsersCommand.Execute(null);
        Assert.That(dialog.PreviewUsers.All(row => row.IsSelected), Is.True);
        Assert.That(dialog.PreviewUsers.Select(row => row.StatusText), Is.All.EqualTo("Перенесётся"));
        Assert.That(dialog.TransferredCount, Is.EqualTo(2));
        Assert.That(dialog.PreviewSummaryText, Does.Contain("Отмечено: 2").And.Contain("пропущено: 0"));
        dialog.ClearSelectedUsersCommand.Execute(null);
        Assert.That(dialog.PreviewUsers.Any(row => row.IsSelected), Is.False);
        Assert.That(dialog.PreviewUsers.Select(row => row.StatusText), Is.All.EqualTo("Не выбран"));
        Assert.That(dialog.ExecuteTransferCommand.CanExecute(null), Is.False);
        Assert.That(dialog.PreviewUsers, Is.EqualTo(initial));
        Assert.That(publishedCounts, Is.Empty);

        dialog.IsModeAdjustmentsOnly = true;
        Assert.That(publishedCounts, Is.EqualTo(new[] { 2 }));
        Assert.That(dialog.PreviewUsers.Any(row => row.WillTransfer), Is.False);
    }

    [Test]
    public void Checking_a_viewer_updates_the_displayed_counters_when_statistics_changed()
    {
        var repo = new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance);
        var alice = new PlatformUserKey(StreamingPlatform.Twitch, "alice");
        repo.TrackMessage(TwitchMain, alice, "Alice");
        var dialog = CreateManualDialog(repo);
        dialog.IsScopeSelected = true;
        Assert.That(dialog.PreviewUsers.Single().CountersText, Does.StartWith("1 балл"));

        repo.TrackMessage(TwitchMain, alice, "Alice");
        dialog.PreviewUsers.Single().IsSelected = true;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dialog.PreviewUsers.Single().IsSelected, Is.True);
            Assert.That(dialog.PreviewUsers.Single().CountersText, Does.StartWith("2 балла"));
            Assert.That(dialog.PreviewDetailsText, Does.StartWith("Сообщений: 2"));
        }
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public async Task Manual_selection_transfers_only_the_last_checked_viewer(int initialCount)
    {
        var repo = new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance);
        var alice = new PlatformUserKey(StreamingPlatform.Twitch, "alice");
        var bob = new PlatformUserKey(StreamingPlatform.Twitch, "bob");
        repo.TrackMessage(TwitchMain, alice, "Alice");
        repo.TrackMessage(TwitchMain, bob, "Bob");
        var dialog = CreateManualDialog(repo, new[] { alice, bob }.Take(initialCount).ToArray());
        dialog.IsScopeSelected = true;

        dialog.PreviewUsers.Single(row => row.SourceUserKey == alice).IsSelected = false;
        dialog.PreviewUsers.Single(row => row.SourceUserKey == bob).IsSelected = true;
        Assert.That(dialog.TransferredCount, Is.EqualTo(1));
        Assert.That(dialog.ExecuteTransferCommand.CanExecute(null), Is.True);
        await dialog.ExecuteTransferCommand.ExecuteAsync(null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dialog.ExecutionResult?.Result.TransferredCount, Is.EqualTo(1));
            Assert.That(repo.QuerySlice(StatisticsSlice.ForChannel(TwitchMain)).Select(row => row.PrimaryKey),
                Is.EqualTo(new[] { alice }));
            Assert.That(repo.QuerySlice(StatisticsSlice.ForChannel(TwitchAlt)).Select(row => row.PrimaryKey),
                Is.EqualTo(new[] { bob }));
        }
    }

    [Test]
    public async Task Dialog_implements_ICancelableDialog_and_locks_confirmed_user_set()
    {
        var repo = new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance);
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var transferService = new PointsTransferService(repo, bus);
        var u1 = new PlatformUserKey(StreamingPlatform.Twitch, "u1");
        var u2 = new PlatformUserKey(StreamingPlatform.Twitch, "u2");
        var u3 = new PlatformUserKey(StreamingPlatform.Twitch, "u3");

        repo.TrackMessage(TwitchMain, u1, "Alice");
        repo.TrackMessage(TwitchMain, u2, "Bob");

        var dialogs = new StubDialogService
        {
            OnConfirmWarning = () =>
            {
                repo.TrackMessage(TwitchMain, u3, "Latecomer");
                return true;
            },
        };

        var vm = new TransferPointsDialogViewModel(
            repo,
            transferService,
            null,
            new PointTerm(),
            dialogs,
            PointsTransferSource.ForChannel(TwitchMain));

        vm.TargetOptions.Add(new(TwitchAlt, "Twitch · Alt"));
        vm.SelectedTarget = vm.TargetOptions.Single(t => t.Channel == TwitchAlt);

        Assert.That(vm, Is.InstanceOf<ICancelableDialog>());
        Assert.That(((ICancelableDialog)vm).CanCancel, Is.True);

        await vm.ExecuteTransferCommand.ExecuteAsync(null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(vm.ExecutionResult?.Result.TransferredCount, Is.EqualTo(2));
            Assert.That(repo.FindViewerById(StatisticsSlice.ForChannel(TwitchAlt), u3), Is.Null);
            Assert.That(repo.FindViewerById(StatisticsSlice.ForChannel(TwitchMain), u3)?.MessageCount, Is.EqualTo(1UL));
        }
    }

    [TestCase("source", 5UL)]
    [TestCase("link", 4UL)]
    [TestCase("capacity", 1UL)]
    public async Task Dialog_requires_confirmation_again_when_transfer_plan_changes(string change, ulong refreshedMessages)
    {
        var repo = new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance);
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var alice = new PlatformUserKey(StreamingPlatform.Twitch, "alice");
        var aliceTarget = new PlatformUserKey(StreamingPlatform.YouTube, "alice-yt");
        var otherTarget = new PlatformUserKey(StreamingPlatform.YouTube, "other-yt");
        var author = new AccountLinkAuthor(AccountLinkAuthorKind.Streamer, ActorDisplayName: "host");
        repo.SeedChannel(TwitchMain,
        [
            new() { UserId = alice.UserId, Name = "Alice", MessageCount = 3 },
            new() { UserId = "bob", Name = "Bob", MessageCount = 1 },
        ]);
        repo.SeedChannel(YouTubeMain,
        [
            new() { UserId = aliceTarget.UserId, Name = "Alice YT", MessageCount = change == "capacity" ? ulong.MaxValue - 1 : 1 },
            new() { UserId = "bob-yt", Name = "Bob YT", MessageCount = 1 },
            new() { UserId = otherTarget.UserId, Name = "Other YT", MessageCount = 1 },
        ]);
        repo.LinkAccounts([alice, aliceTarget], AccountLinkOrigin.StreamerManual, author, true, out _);
        repo.LinkAccounts([new(StreamingPlatform.Twitch, "bob"), new(StreamingPlatform.YouTube, "bob-yt")],
            AccountLinkOrigin.StreamerManual, author, true, out _);

        var previewShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var update = UpdateStatisticsAsync();
        var confirmations = 0;
        var dialogs = new StubDialogService
        {
            OnConfirmWarning = () =>
            {
                if (++confirmations == 1)
                {
                    previewShown.SetResult();
                    update.GetAwaiter().GetResult();
                }

                return true;
            },
        };
        var vm = new TransferPointsDialogViewModel(repo, new PointsTransferService(repo, bus), null,
            new PointTerm(), dialogs, PointsTransferSource.ForChannel(TwitchMain));
        vm.SelectedTarget = vm.TargetOptions.Single(t => t.Channel == YouTubeMain);
        if (change == "link")
        {
            vm.IsScopeSelected = true;
            vm.SelectAllUsersCommand.Execute(null);
        }

        await vm.ExecuteTransferCommand.ExecuteAsync(null);
        Assert.That(confirmations, Is.EqualTo(1));
        var (sourceBefore, targetBefore) = await update;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(vm.HasCompleted, Is.False);
            Assert.That(vm.ExecutionResult, Is.Null);
            Assert.That(CountersIn(TwitchMain), Is.EqualTo(sourceBefore));
            Assert.That(CountersIn(YouTubeMain), Is.EqualTo(targetBefore));
            Assert.That(vm.PreviewSummaryText, Does.StartWith("Данные изменились."));
            Assert.That(vm.PreviewDetailsText, Does.StartWith($"Сообщений: {refreshedMessages} ·"));
            if (change == "capacity")
            {
                Assert.That(vm.PreviewUsers.Single(row => row.SourceUserKey == alice).StatusText,
                    Is.EqualTo("Пропущен: счётчики цели заполнены"));
            }
            else if (change == "link")
            {
                Assert.That(vm.PreviewUsers.Single(row => row.SourceUserKey == alice).DisplayName,
                    Does.Contain("Other YT"));
            }
        }

        await vm.ExecuteTransferCommand.ExecuteAsync(null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(vm.ExecutionResult?.Result.TotalMessages, Is.EqualTo(refreshedMessages));
            Assert.That(vm.ExecutionResult?.Result.SkippedCount, Is.EqualTo(change == "capacity" ? 1 : 0));
            Assert.That(repo.QuerySlice(StatisticsSlice.ForChannel(TwitchMain)).Select(static user => user.MessageCount),
                Is.EqualTo(change == "capacity" ? new[] { 3UL } : []));
            Assert.That(repo.FindViewerById(StatisticsSlice.ForChannel(YouTubeMain), otherTarget)?.MessageCount,
                Is.EqualTo(change == "link" ? 4UL : 1UL));
            Assert.That(confirmations, Is.EqualTo(change == "capacity" ? 1 : 2));
        }

        (string UserId, ulong Messages, ulong Bonus, ulong Penalty)[] CountersIn(ChannelKey channel) =>
            repo.QuerySlice(StatisticsSlice.ForChannel(channel))
                .OrderBy(static user => user.PrimaryKey.UserId, StringComparer.Ordinal)
                .Select(static user => (user.PrimaryKey.UserId, user.MessageCount, user.BonusPoints, user.PenaltyPoints))
                .ToArray();

        async Task<((string, ulong, ulong, ulong)[] Source, (string, ulong, ulong, ulong)[] Target)> UpdateStatisticsAsync()
        {
            await previewShown.Task.ConfigureAwait(false);
            switch (change)
            {
                case "source":
                    repo.TrackMessage(TwitchMain, alice, "Alice");
                    break;
                case "link":
                    repo.UnlinkAccount(alice, author);
                    repo.LinkAccounts([alice, otherTarget], AccountLinkOrigin.StreamerManual, author, true, out _);
                    break;
                case "capacity":
                    repo.TrackMessage(YouTubeMain, aliceTarget, "Alice YT");
                    break;
            }

            return (CountersIn(TwitchMain), CountersIn(YouTubeMain));
        }
    }

    [Test]
    public async Task Users_page_unattributed_banner_shows_only_when_needed_and_prefills_transfer_source()
    {
        var settingsManager = new SettingsManager(NullLogger<SettingsManager>.Instance, Path.Combine(_root, "banner-settings.json"));
        var catalog = new ChannelCatalogStore(null, Path.Combine(_root, "banner-channels.json"));
        catalog.Save(new ChannelsSettings
        {
            Channels =
            [
                new() { Platform = TwitchMain.Platform, ChannelId = TwitchMain.ChannelId, DisplayName = "Основной Twitch" },
            ],
        });

        var repo = new UserStatisticsRepository(NullLogger<UserStatisticsRepository>.Instance);
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var transferService = new PointsTransferService(repo, bus);
        var dialogs = new StubDialogService
        {
            ConfirmWarningResult = true,
            OnShowAsync = async vm =>
            {
                if (vm is TransferPointsDialogViewModel transferVm)
                {
                    Assert.That(transferVm.SelectedSource?.Source, Is.EqualTo(PointsTransferSource.ForUnattributed(StreamingPlatform.Twitch)));
                    transferVm.SelectedTarget = transferVm.TargetOptions.Single(t => t.Channel == TwitchMain);
                    await transferVm.ExecuteTransferCommand.ExecuteAsync(null);
                    transferVm.CloseCommand.Execute(null);
                    return true;
                }

                return false;
            },
        };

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
            accountLinking: new AccountLinkingService(repo, bus),
            pointsTransfer: transferService);

        Assert.That(page.HasUnattributedPlatforms, Is.False);
        Assert.That(page.UnattributedBannerText, Is.Empty);

        repo.SeedPlatform(StreamingPlatform.Twitch,
        [
            new() { UserId = "legacy_banner", Name = "LegacyViewer", MessageCount = 2, BonusPoints = 5 },
        ]);
        page.RefreshCommand.Execute(null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(page.HasUnattributedPlatforms, Is.True);
            Assert.That(page.UnattributedBannerText, Does.Contain("Twitch"));
            Assert.That(page.SelectedSliceOption.Slice.Kind, Is.EqualTo(StatisticsSliceKind.AllChannels));
        }

        await page.TransferUnattributedPointsCommand.ExecuteAsync(null);

        Assert.That(page.HasUnattributedPlatforms, Is.False);
    }

    private static TransferPointsDialogViewModel CreateManualDialog(
        UserStatisticsRepository repo,
        IReadOnlyCollection<PlatformUserKey>? selected = null)
    {
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        return new TransferPointsDialogViewModel(
            repo,
            new PointsTransferService(repo, bus),
            null,
            new PointTerm(),
            new StubDialogService { ConfirmWarningResult = false },
            PointsTransferSource.ForChannel(TwitchMain),
            initialSelectedUserKeys: selected)
        {
            SelectedTarget = new(TwitchAlt, "Второй Twitch"),
        };
    }

    private sealed class FakeChannelProvider : IChannelProvider
    {
        public string? Channel => "tw_main";
    }

    private sealed class StubDialogService : IDialogService
    {
        public bool ConfirmWarningResult { get; set; } = true;
        public Func<bool>? OnConfirmWarning { get; set; }
        public Func<IDialogViewModel, Task<bool>>? OnShowAsync { get; set; }

        public Task<bool> ShowAsync(IDialogViewModel viewModel)
        {
            return OnShowAsync is not null ? OnShowAsync(viewModel) : Task.FromResult(false);
        }

        public Task<bool> ReplaceAsync(IDialogViewModel viewModel) => Task.FromResult(false);
        public bool Confirm(string title, string message, bool defaultYes = false) => true;
        public bool ConfirmWarning(string title, string message, bool defaultYes = false) =>
            OnConfirmWarning is not null ? OnConfirmWarning() : ConfirmWarningResult;
        public void Info(string title, string message) { }
        public void Warning(string title, string message) { }
        public void Error(string title, string message) { }
    }
}
