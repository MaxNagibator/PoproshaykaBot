using KeepShell.Services;
using KeepShell.Services.Modal;
using KeepShell.Testing;
using KeepShell.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Broadcast.Profiles;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Broadcasting;
using PoproshaykaBot.Core.Infrastructure.Events.Streaming;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.YouTube.Auth;
using PoproshaykaBot.Core.YouTube.Streaming;
using PoproshaykaBot.Wpf.Tests.Support;
using PoproshaykaBot.Wpf.ViewModels.Controls;
using PoproshaykaBot.Wpf.ViewModels.Dialogs;
using PoproshaykaBot.Wpf.ViewModels.Tiles;
using PoproshaykaBot.Wpf.Views.Dialogs;
using PoproshaykaBot.Wpf.Views.Tiles;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PoproshaykaBot.Wpf.Tests.Tiles;

[TestFixture]
public sealed class BroadcastProfileMultistreamTests
{
    private static readonly string[] Dictionaries =
    [
        "pack://application:,,,/KeepShell;component/Resources/Themes/Light.xaml",
        "pack://application:,,,/KeepShell;component/Resources/Themes/Tokens.xaml",
        "pack://application:,,,/KeepShell;component/Resources/Converters.xaml",
        "pack://application:,,,/KeepShell;component/Resources/Styles/Controls.xaml",
        "pack://application:,,,/PoproshaykaBot.Wpf;component/Infrastructure/Converters/AppConverters.xaml",
        "pack://application:,,,/PoproshaykaBot.Wpf;component/Resources/TableStyles.xaml",
        "pack://application:,,,/PoproshaykaBot.Wpf;component/Resources/RatingStyles.xaml",
        "pack://application:,,,/PoproshaykaBot.Wpf;component/Resources/PlatformIcons.xaml",
    ];

    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "wpf-multistream-profiles-" + Guid.NewGuid().ToString("N"));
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
    public void BroadcastProfileEditDialog_Toggles_PlatformSections_And_RoundTrips_YouTubeMetadata()
    {
        var registry = CreateRegistry();
        using var game = new GameAutocompleteViewModel(new StubGameResolver(), new ManualUiDispatcher());
        using var dialog = new BroadcastProfileEditDialogViewModel(
            game,
            null!,
            null!,
            NullLogger<BroadcastProfileEditDialogViewModel>.Instance,
            registry);

        dialog.LoadFrom(
            new BroadcastProfile { Name = "Эфир", Title = "Общий #{n}", CurrentNumber = 4 },
            new HashSet<StreamingPlatform> { StreamingPlatform.Twitch },
            new BroadcastProfileYouTubeMetadata
            {
                TitleOverride = "YT заголовок #{n}",
                Description = "Описание серии {n}",
                PrivacyStatus = YouTubeBroadcastPrivacyStatus.Unlisted,
            });

        Assert.Multiple(() =>
        {
            Assert.That(dialog.IsTwitchSelected, Is.True);
            Assert.That(dialog.IsYouTubeSelected, Is.False);
            Assert.That(dialog.YouTubeTitleOverride, Is.EqualTo("YT заголовок #{n}"));
            Assert.That(dialog.YouTubeDescription, Is.EqualTo("Описание серии {n}"));
            Assert.That(dialog.YouTubePrivacyStatus, Is.EqualTo(YouTubeBroadcastPrivacyStatus.Unlisted));
        });

        var raised = new List<string?>();
        dialog.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        var youtubeOption = dialog.TargetPlatforms.Single(o => o.Platform == StreamingPlatform.YouTube);
        var twitchOption = dialog.TargetPlatforms.Single(o => o.Platform == StreamingPlatform.Twitch);

        youtubeOption.IsSelected = true;
        twitchOption.IsSelected = false;

        Assert.Multiple(() =>
        {
            Assert.That(dialog.IsYouTubeSelected, Is.True);
            Assert.That(dialog.IsTwitchSelected, Is.False);
            Assert.That(raised, Does.Contain(nameof(BroadcastProfileEditDialogViewModel.IsYouTubeSelected)));
            Assert.That(raised, Does.Contain(nameof(BroadcastProfileEditDialogViewModel.IsTwitchSelected)));
        });

        dialog.YouTubeTitleOverride = "  Новый YT  ";
        dialog.YouTubeDescription = "  Новое описание  ";
        dialog.YouTubePrivacyStatus = YouTubeBroadcastPrivacyStatus.Private;

        var built = dialog.BuildYouTubeMetadata();
        Assert.Multiple(() =>
        {
            Assert.That(built.TitleOverride, Is.EqualTo("Новый YT"));
            Assert.That(built.Description, Is.EqualTo("Новое описание"));
            Assert.That(built.PrivacyStatus, Is.EqualTo(YouTubeBroadcastPrivacyStatus.Private));
            Assert.That(built.IsEmpty, Is.False);
        });
    }

    [Test]
    public void BroadcastProfileEditDialog_Reflects_YouTubeWriteAccess_For_ReadOnly_And_Combined_Auth()
    {
        var registry = CreateRegistry();
        var catalogStore = new ChannelCatalogStore(null, Path.Combine(_root, "channels.json"));
        var accountsStore = new YouTubeAccountsStore(null, Path.Combine(_root, "youtube-accounts.json"));

        accountsStore.Mutate(PlatformAuthRole.Broadcaster, account =>
        {
            account.AccessToken = "ro-token";
            account.StoredScopes = [YouTubeScopes.ReadOnly];
        });

        using var game = new GameAutocompleteViewModel(new StubGameResolver(), new ManualUiDispatcher());
        using var readOnlyDialog = new BroadcastProfileEditDialogViewModel(
            game,
            null!,
            null!,
            NullLogger<BroadcastProfileEditDialogViewModel>.Instance,
            registry,
            catalogStore,
            accountsStore);

        Assert.Multiple(() =>
        {
            Assert.That(readOnlyDialog.HasYouTubeWriteAccessWarning, Is.True);
            Assert.That(readOnlyDialog.YouTubeWriteAccessHint, Does.Contain("Нет прав записи"));
        });

        accountsStore.Mutate(PlatformAuthRole.Broadcaster, account =>
        {
            account.AccessToken = "rw-token";
            account.StoredScopes = [YouTubeScopes.ForceSsl, YouTubeScopes.ReadOnly];
        });

        readOnlyDialog.LoadFrom(
            new BroadcastProfile { Name = "Мульти" },
            new HashSet<StreamingPlatform> { StreamingPlatform.Twitch, StreamingPlatform.YouTube });

        Assert.Multiple(() =>
        {
            Assert.That(readOnlyDialog.HasYouTubeWriteAccessWarning, Is.False);
            Assert.That(readOnlyDialog.YouTubeWriteAccessHint, Does.Contain("Права записи YouTube активны"));
        });
    }

    [Test]
    public async Task BroadcastProfilesTile_PartialApply_Sets_WarningStatus_With_PlatformDetails()
    {
        var registry = CreateRegistry();
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var profilesStore = new BroadcastProfilesStore(null, Path.Combine(_root, "broadcast-profiles.json"));
        var platformsStore = new BroadcastProfilePlatformsStore(null, Path.Combine(_root, "broadcast-profile-platforms.json"));
        var youtubeStore = new BroadcastProfileYouTubeStore(null, Path.Combine(_root, "broadcast-profile-youtube.json"));
        var manager = new BroadcastProfilesManager(
            profilesStore,
            null!,
            bus,
            TimeProvider.System,
            NullLogger<BroadcastProfilesManager>.Instance,
            platformsStore,
            youtubeStore);

        var profile = new BroadcastProfile { Name = "Вечерний стрим", Title = "Прохождение" };
        manager.Upsert(profile, [StreamingPlatform.Twitch, StreamingPlatform.YouTube]);

        using var tile = new BroadcastProfilesTileViewModel(
            manager,
            profilesStore,
            new IdleStreamStatus(),
            null!,
            null!,
            null!,
            new StubDialogService(),
            null!,
            bus,
            registry);

        await bus.PublishAsync(new BroadcastProfileApplied(
            profile,
            [
                new(StreamingPlatform.Twitch, true),
                new(StreamingPlatform.YouTube, false, "Нет прав записи YouTube"),
            ]));

        Assert.Multiple(() =>
        {
            Assert.That(tile.HasStatusMessage, Is.True);
            Assert.That(tile.IsStatusError, Is.False);
            Assert.That(tile.IsStatusWarning, Is.True);
            Assert.That(tile.StatusMessage, Does.Contain("Вечерний стрим"));
            Assert.That(tile.StatusMessage, Does.Contain("Twitch обновлён"));
            Assert.That(tile.StatusMessage, Does.Contain("YouTube – Нет прав записи YouTube"));
        });
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    [NonParallelizable]
    public void BroadcastProfileEditDialogView_Instantiates_And_Binds_Cleanly_With_YouTubeSection()
    {
        TestResources.Ensure(Dictionaries);

        var registry = CreateRegistry();
        using var game = new GameAutocompleteViewModel(new StubGameResolver(), new ManualUiDispatcher());
        using var vm = new BroadcastProfileEditDialogViewModel(
            game,
            null!,
            null!,
            NullLogger<BroadcastProfileEditDialogViewModel>.Instance,
            registry);

        vm.LoadFrom(
            new BroadcastProfile { Name = "Мульти", Title = "Серия #{n}" },
            new HashSet<StreamingPlatform> { StreamingPlatform.Twitch, StreamingPlatform.YouTube },
            new BroadcastProfileYouTubeMetadata
            {
                TitleOverride = "YT #{n}",
                Description = "Описание",
                PrivacyStatus = YouTubeBroadcastPrivacyStatus.Public,
            });

        var view = new BroadcastProfileEditDialogView { DataContext = vm };
        view.Measure(new(640, 720));
        view.Arrange(new(0, 0, 640, 720));
        view.UpdateLayout();

        Assert.Multiple(() =>
        {
            Assert.That(vm.IsTwitchSelected, Is.True);
            Assert.That(vm.IsYouTubeSelected, Is.True);
            Assert.That(view.ActualWidth, Is.GreaterThan(0));
            Assert.That(view.ActualHeight, Is.GreaterThan(0));
        });
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    [NonParallelizable]
    public void BroadcastProfileEditDialogView_Toggling_YouTube_Keeps_Dialog_Size_Stable()
    {
        TestResources.Ensure(Dictionaries);

        static System.Windows.Size MeasureConverged(BroadcastProfileEditDialogView view, System.Windows.Size ceiling)
        {
            for (var pass = 0; pass < 3; pass++)
            {
                view.InvalidateMeasure();
                view.Measure(ceiling);
                view.Arrange(new(view.DesiredSize));
                view.UpdateLayout();
            }

            return view.DesiredSize;
        }

        var registry = CreateRegistry();
        using var game = new GameAutocompleteViewModel(new StubGameResolver(), new ManualUiDispatcher());
        using var vm = new BroadcastProfileEditDialogViewModel(
            game,
            null!,
            null!,
            NullLogger<BroadcastProfileEditDialogViewModel>.Instance,
            registry);

        vm.LoadFrom(
            new BroadcastProfile
            {
                Name = ".net помойка",
                Title = ".net помойка / готовимся к собесам",
                CurrentNumber = 10,
                GameId = "1",
                GameName = "Software and Game Development",
            },
            new HashSet<StreamingPlatform> { StreamingPlatform.Twitch });

        var view = new BroadcastProfileEditDialogView { DataContext = vm };
        var scrollViewer = ((System.Windows.Controls.Grid)view.Content).Children
            .OfType<System.Windows.Controls.ScrollViewer>()
            .First();
        var modalCeiling = new System.Windows.Size(1100, 760);

        var twitchOnlySize = MeasureConverged(view, modalCeiling);
        var twitchOnlyExtent = scrollViewer.ExtentHeight;

        var youtubeOption = vm.TargetPlatforms.Single(o => o.Platform == StreamingPlatform.YouTube);
        youtubeOption.IsSelected = true;

        var withYouTubeSize = MeasureConverged(view, modalCeiling);
        var withYouTubeExtent = scrollViewer.ExtentHeight;

        // Negative case: long {n} title preview without YouTube must also keep dialog width fixed
        youtubeOption.IsSelected = false;
        vm.ProfileTitle = "Очень длинный заголовок трансляции с шаблоном номера серии #{n} для проверки ширины диалога";
        var withLongPreviewSize = MeasureConverged(view, modalCeiling);

        // Negative case: compact 1024x640 ModalHost ceiling must never clip footer buttons
        youtubeOption.IsSelected = true;
        var compactCeiling = new System.Windows.Size(976, 572);
        var compactSize = MeasureConverged(view, compactCeiling);

        Assert.Multiple(() =>
        {
            Assert.That(withYouTubeExtent - twitchOnlyExtent, Is.GreaterThan(150),
                "Секция YouTube должна реально участвовать в расчёте ScrollViewer");
            Assert.That(withYouTubeSize.Width, Is.EqualTo(twitchOnlySize.Width).Within(0.5),
                $"Ширина диалога прыгнула: {twitchOnlySize.Width:F1} -> {withYouTubeSize.Width:F1}");
            Assert.That(withLongPreviewSize.Width, Is.EqualTo(twitchOnlySize.Width).Within(0.5),
                $"Ширина диалога прыгнула на длинном превью: {twitchOnlySize.Width:F1} -> {withLongPreviewSize.Width:F1}");
            Assert.That(withYouTubeSize.Height - twitchOnlySize.Height, Is.LessThanOrEqualTo(55),
                $"Высота диалога резко выросла: {twitchOnlySize.Height:F1} -> {withYouTubeSize.Height:F1}");
            Assert.That(compactSize.Height, Is.LessThanOrEqualTo(compactCeiling.Height + 0.5),
                "При компактном окне 1024x640 диалог не должен выходить за доступную высоту ModalHost");
        });
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    [NonParallelizable]
    public async Task BroadcastProfilesTile_Tracks_Synced_Drifted_And_Pending_Across_All_Platforms()
    {
        TestResources.Ensure(Dictionaries);

        var twitchPlatform = new StubChatPlatform(StreamingPlatform.Twitch, "Twitch");
        var youtubePlatform = new StubChatPlatform(StreamingPlatform.YouTube, "YouTube");
        var registry = new StubPlatformRegistry(twitchPlatform, youtubePlatform);
        var bus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        var profilesStore = new BroadcastProfilesStore(null, Path.Combine(_root, "broadcast-profiles.json"));
        var platformsStore = new BroadcastProfilePlatformsStore(null, Path.Combine(_root, "broadcast-profile-platforms.json"));
        var youtubeStore = new BroadcastProfileYouTubeStore(null, Path.Combine(_root, "broadcast-profile-youtube.json"));

        var twitchApplier = new StubSyncApplier(StreamingPlatform.Twitch, BroadcastProfileSyncMatcher.EvaluateTwitch);
        var youtubeApplier = new StubSyncApplier(
            StreamingPlatform.YouTube,
            (profile, stream) =>
            {
                if (stream is null or { IsBare: true })
                {
                    return new(StreamingPlatform.YouTube, BroadcastProfileSyncState.Pending);
                }

                var expected = youtubeStore.GetMetadata(profile.Id)?.TitleOverride ?? profile.Title;
                return string.Equals(expected, stream.Title, StringComparison.Ordinal)
                    ? new(StreamingPlatform.YouTube, BroadcastProfileSyncState.Synced)
                    : new(StreamingPlatform.YouTube, BroadcastProfileSyncState.Drifted, "Название отличается");
            });

        var manager = new BroadcastProfilesManager(
            profilesStore,
            applier: null,
            bus,
            TimeProvider.System,
            NullLogger<BroadcastProfilesManager>.Instance,
            platformsStore,
            youtubeStore,
            youtubeApplier: null,
            platformAppliers: [twitchApplier, youtubeApplier],
            platformRegistry: registry);

        var profile = new BroadcastProfile
        {
            Name = "Мультистрим",
            Title = "Общий эфир",
            GameId = "100",
        };
        manager.Upsert(
            profile,
            [StreamingPlatform.Twitch, StreamingPlatform.YouTube],
            new BroadcastProfileYouTubeMetadata { TitleOverride = "YouTube эфир" });

        profilesStore.Mutate(bp => bp.LastAppliedProfileId = profile.Id);

        twitchPlatform.SetStream(new() { Title = "Общий эфир", GameId = "100", ViewerCount = 5 });
        youtubePlatform.SetStream(null);

        using var tile = new BroadcastProfilesTileViewModel(
            manager,
            profilesStore,
            new IdleStreamStatus(),
            null!,
            null!,
            null!,
            new StubDialogService(),
            null!,
            bus,
            registry);

        var pendingItem = tile.Items.Single();
        var pendingEdgeBrush = ResolveActiveEdgeBrush(pendingItem);
        var successBrush = (Brush)Application.Current.FindResource("State.Success");
        var warningBrush = (Brush)Application.Current.FindResource("State.Warning");
        var neutralBrush = (Brush)Application.Current.FindResource("Border.Strong");

        Assert.Multiple(() =>
        {
            Assert.That(pendingItem.SyncState, Is.EqualTo(BroadcastProfileSyncState.Pending));
            Assert.That(pendingItem.HasDrift, Is.False);
            Assert.That(pendingItem.SyncToolTip, Does.Contain("Ожидает данные: YouTube"));
            Assert.That(tile.HeaderStatus?.Severity, Is.EqualTo(StatusSeverity.None));
            Assert.That(tile.HeaderStatus?.Text, Does.Contain("ожидает данные: YouTube"));
            Assert.That(pendingEdgeBrush, Is.SameAs(neutralBrush), "Пока YouTube офлайн, зелёная полоса гореть не должна");
            Assert.That(pendingEdgeBrush, Is.Not.SameAs(successBrush));
        });

        youtubePlatform.SetStream(new() { Title = "Другой заголовок", ViewerCount = 3 });
        await bus.PublishAsync(new YouTubeActiveBroadcastChanged(
            new YouTubeBroadcastSummary("vid-1", "UC1", "YT", "chat-1", "Другой заголовок", DateTimeOffset.UtcNow)));

        var driftedItem = tile.Items.Single();
        var driftedEdgeBrush = ResolveActiveEdgeBrush(driftedItem);

        Assert.Multiple(() =>
        {
            Assert.That(driftedItem.SyncState, Is.EqualTo(BroadcastProfileSyncState.Drifted));
            Assert.That(driftedItem.HasDrift, Is.True);
            Assert.That(driftedItem.SyncToolTip, Is.EqualTo("YouTube · Название отличается"));
            Assert.That(tile.HeaderStatus?.Severity, Is.EqualTo(StatusSeverity.Warning));
            Assert.That(tile.HeaderStatus?.Description, Does.Contain(driftedItem.SyncToolTip!));
            Assert.That(driftedEdgeBrush, Is.SameAs(warningBrush));
        });

        twitchPlatform.SetStream(new() { Title = "Другая игра", GameId = "200", ViewerCount = 5 });
        await bus.PublishAsync(new StreamMetadataResolved(StreamingPlatform.Twitch, "1", twitchPlatform.StreamStatus.CurrentStream!));
        var view = new BroadcastProfilesTileView { DataContext = tile };
        view.Measure(new(320, 245));
        view.Arrange(new(0, 0, 320, 245));
        view.UpdateLayout();
        var warning = (TextBlock)view.FindName("DriftWarning");
        Assert.That(warning.Visibility, Is.EqualTo(Visibility.Visible));
        Assert.That(warning.Text, Does.Contain("Twitch · Название и категория отличаются").And.Contain("YouTube · Название отличается"));
        Assert.That(tile.Items.Single().ActiveStatusText, Does.Contain(warning.Text));
        Assert.That(tile.HeaderStatus?.Description, Does.Contain(warning.Text));

        twitchPlatform.SetStream(new() { Title = "Общий эфир", GameId = "100", ViewerCount = 5 });
        youtubePlatform.SetStream(new() { Title = "YouTube эфир", ViewerCount = 8 });
        await bus.PublishAsync(new StreamMetadataResolved(StreamingPlatform.YouTube, "UC1", youtubePlatform.StreamStatus.CurrentStream!));

        var syncedItem = tile.Items.Single();
        view.UpdateLayout();
        Assert.That(warning.Visibility, Is.EqualTo(Visibility.Collapsed));
        var syncedEdgeBrush = ResolveActiveEdgeBrush(syncedItem);

        Assert.Multiple(() =>
        {
            Assert.That(syncedItem.SyncState, Is.EqualTo(BroadcastProfileSyncState.Synced));
            Assert.That(syncedItem.HasDrift, Is.False);
            Assert.That(tile.HeaderStatus?.Severity, Is.EqualTo(StatusSeverity.Success));
            Assert.That(tile.HeaderStatus?.Text, Is.EqualTo("Мультистрим"));
            Assert.That(syncedEdgeBrush, Is.SameAs(successBrush));
        });
    }

    private static Brush? ResolveActiveEdgeBrush(BroadcastProfileItemViewModel item)
    {
        var template = (DataTemplate)new BroadcastProfilesTileView().Resources["ProfileCardTemplate"];
        var card = (Border)template.LoadContent();
        card.DataContext = item;
        var host = new Grid { Width = 300 };
        host.Children.Add(card);
        host.Measure(new(300, double.PositiveInfinity));
        host.Arrange(new(0, 0, 300, host.DesiredSize.Height));
        host.UpdateLayout();
        var edge = (Border)card.FindName("ActiveEdge");
        return edge.Background;
    }

    private static StubPlatformRegistry CreateRegistry()
    {
        return new(
            new StubChatPlatform(StreamingPlatform.Twitch, "Twitch"),
            new StubChatPlatform(StreamingPlatform.YouTube, "YouTube"));
    }

    private sealed class StubSyncApplier(
        StreamingPlatform platform,
        Func<BroadcastProfile, StreamInfo?, BroadcastProfileSyncEvaluation> evaluate) : IPlatformBroadcastProfileApplier
    {
        public StreamingPlatform Platform => platform;

        public Task<BroadcastProfilePlatformApplyResult> ApplyAsync(
            BroadcastProfile profile,
            string resolvedTitle,
            CancellationToken cancellationToken)
            => Task.FromResult(new BroadcastProfilePlatformApplyResult(platform, true));

        public BroadcastProfileSyncEvaluation EvaluateSync(BroadcastProfile profile, StreamInfo? stream)
            => evaluate(profile, stream);
    }

    private sealed class StubChatPlatform(StreamingPlatform id, string displayName) : IChatPlatform
    {
        private readonly MutableStreamStatus _streamStatus = new();
        public StreamingPlatform Id => id;
        public string DisplayName => displayName;
        public PlatformCapabilities Capabilities => PlatformCapabilities.None;
        public bool IsEnabled => true;
        public bool IsConnected => false;
        public IStreamStatus StreamStatus => _streamStatus;
        public IPlatformMessenger Messenger => null!;
        public void SetStream(StreamInfo? stream) => _streamStatus.Stream = stream;
    }

    private sealed class MutableStreamStatus : IStreamStatus
    {
        public StreamInfo? Stream { get; set; }
        public StreamStatus CurrentStatus => Stream is null ? StreamStatus.Offline : StreamStatus.Online;
        public StreamInfo? CurrentStream => Stream;
        public StreamStatusSnapshot GetSnapshot() => new(CurrentStatus, Stream, null);
        public Task RefreshLiveSnapshotAsync() => Task.CompletedTask;
    }

    private sealed class StubPlatformRegistry(params IChatPlatform[] platforms) : IChatPlatformRegistry
    {
        public IReadOnlyList<IChatPlatform> All => platforms;
        public IChatPlatform? Find(StreamingPlatform platform) => platforms.FirstOrDefault(p => p.Id == platform);
        public bool TryGet(StreamingPlatform platform, [NotNullWhen(true)] out IChatPlatform? chatPlatform)
        {
            chatPlatform = Find(platform);
            return chatPlatform is not null;
        }
        public IChatPlatform GetRequired(StreamingPlatform platform) => Find(platform) ?? throw new KeyNotFoundException();
        public IReadOnlyList<IChatPlatform> GetEnabled() => platforms.Where(p => p.IsEnabled).ToArray();
        public IReadOnlyList<IChatPlatform> GetConnected() => platforms.Where(p => p.IsConnected).ToArray();
        public string? GetConfiguredChannel(StreamingPlatform platform) => null;
        public string? BuildStreamUrl(StreamingPlatform platform, StreamInfo? stream = null) => null;
    }

    private sealed class IdleStreamStatus : IStreamStatus
    {
        public StreamStatus CurrentStatus => StreamStatus.Unknown;
        public StreamInfo? CurrentStream => null;
        public StreamStatusSnapshot GetSnapshot() => new(StreamStatus.Unknown, null, null);
        public Task RefreshLiveSnapshotAsync() => Task.CompletedTask;
    }

    private sealed class StubGameResolver : IGameCategoryResolver
    {
        public Task<IReadOnlyList<GameSuggestion>> SearchAsync(string query, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<GameSuggestion>>([]);

        public Task<GameCategoryResolution> ResolveAsync(string query, CancellationToken cancellationToken)
            => Task.FromResult(new GameCategoryResolution(null, []));

        public Task RememberAsync(GameSuggestion suggestion) => Task.CompletedTask;
    }

    private sealed class StubDialogService : IDialogService
    {
        public Task<bool> ShowAsync(IDialogViewModel viewModel) => Task.FromResult(false);
        public Task<bool> ReplaceAsync(IDialogViewModel viewModel) => Task.FromResult(false);
        public bool Confirm(string title, string message, bool defaultYes = false) => true;
        public bool ConfirmWarning(string title, string message, bool defaultYes = false) => true;
        public void Info(string title, string message) { }
        public void Warning(string title, string message) { }
        public void Error(string title, string message) { }
    }
}
