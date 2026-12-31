using Microsoft.Extensions.Logging.Abstractions;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Statistics;
using System.Text.Json;

namespace PoproshaykaBot.Core.Tests.Statistics;

[TestFixture]
public sealed partial class BroadcastHistoryStoreTests
{
    private string _directory = null!;
    private string _broadcastsPath = null!;
    private string _sessionsPath = null!;
    private BroadcastHistoryStore _store = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"broadcast-history-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        _broadcastsPath = Path.Combine(_directory, "broadcasts.json");
        _sessionsPath = Path.Combine(_directory, "stream_sessions.json");
        _store = new(NullLogger<BroadcastHistoryStore>.Instance, _broadcastsPath, _sessionsPath);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, true);
        }
    }

    private static BroadcastRecord CreateTwitchRecord(string channel, long messages, DateTimeOffset? startedAt = null)
    {
        var start = startedAt ?? new DateTimeOffset(2026, 11, 14, 12, 0, 0, TimeSpan.Zero);

        return BroadcastRecord.FromTwitchSession(new()
        {
            Channel = channel,
            StartedAt = start,
            EndedAt = start.AddHours(2),
            Title = "Заголовок",
            Game = "Игра",
            MessageCount = messages,
            ChatterCount = 2,
            PeakViewers = 5,
            AverageViewers = 3,
            Chatters =
            [
                new() { UserId = "u1", DisplayName = "Alice", MessageCount = 3 },
                new() { UserId = "u2", DisplayName = "Bob", MessageCount = 1 },
            ],
        });
    }

    private static BroadcastRecord CreateYouTubeOnlyRecord(string channel, long messages, DateTimeOffset? startedAt = null)
    {
        var start = startedAt ?? new DateTimeOffset(2026, 11, 14, 15, 0, 0, TimeSpan.Zero);
        var platform = new BroadcastPlatformRecord
        {
            Platform = StreamingPlatform.YouTube,
            Channel = channel,
            StartedAt = start,
            EndedAt = start.AddHours(1),
            Title = "YT Live",
            MessageCount = messages,
            ChatterCount = 1,
            PeakViewers = 20,
            AverageViewers = 15,
            Chatters = [new() { UserId = "yt-1", DisplayName = "YTV", MessageCount = messages }],
        };
        platform.EnsureSegments();

        var record = new BroadcastRecord
        {
            StartedAt = start,
            EndedAt = start.AddHours(1),
            PeakViewers = 20,
            AverageViewers = 15,
            ViewerSeries = [new(start, 15), new(start.AddMinutes(30), 20)],
            Platforms = [platform],
        };
        record.EnsureSegments();
        return record;
    }

    [Test]
    public void GetVisibleTimeline_UsesBroadcastOrderAndPlatformIntervals()
    {
        var earlier = CreateTwitchRecord("channel", 10);
        var later = CreateYouTubeOnlyRecord("other", 12);
        var platform = later.Platforms[0];
        platform.StreamId = "video";
        platform.ChannelId = "UC1";
        platform.StartedAt = later.StartedAt.AddMinutes(2);
        var hidden = CreateTwitchRecord("hidden", 2, later.StartedAt.AddDays(1));
        hidden.IsHidden = true;
        Assert.That(_store.TryAppend(later), Is.True);
        Assert.That(_store.TryAppend(hidden), Is.True);
        Assert.That(_store.TryAppend(earlier), Is.True);

        var timeline = _store.GetVisibleTimeline();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeline.Select(item => item.BroadcastId), Is.EqualTo(new[] { earlier.Id, later.Id }));
            Assert.That(timeline[1].StartedAt, Is.EqualTo(platform.StartedAt));
            Assert.That(timeline[1].EndedAt, Is.EqualTo(platform.EndedAt));
            Assert.That(timeline[1].StreamId, Is.EqualTo("video"));
            Assert.That(timeline[1].ChannelId, Is.EqualTo("UC1"));
        }
    }

    [Test]
    public void GetChannelNames_PreservesPlatformFirstNameAndHiddenChannels()
    {
        var first = CreateTwitchRecord("  Twitch name  ", 10);
        first.Platforms[0].ChannelId = " 42 ";
        first.IsHidden = true;
        var same = CreateTwitchRecord("other", 12, first.StartedAt.AddDays(1));
        same.Platforms[0].ChannelId = "42";
        var youtube = CreateYouTubeOnlyRecord(" ", 25);
        youtube.Platforms[0].ChannelId = "42";

        Assert.That(_store.TryAppend(first), Is.True);
        Assert.That(_store.TryAppend(same), Is.True);
        Assert.That(_store.TryAppend(CreateTwitchRecord("no id", 5, first.StartedAt.AddDays(2))), Is.True);
        var before = _store.GetChannelNames();
        Assert.That(_store.TryAppend(youtube), Is.True);
        var after = _store.GetChannelNames();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(before, Has.Count.EqualTo(1));
            Assert.That(after, Has.Count.EqualTo(2));
            Assert.That(after[new(StreamingPlatform.Twitch, "42")], Is.EqualTo("Twitch name"));
            Assert.That(after[new(StreamingPlatform.YouTube, "42")], Is.EqualTo("42"));
        }
    }

    [Test]
    public void Readers_KeepReadOnlySnapshotsUntilVisibilityChanges()
    {
        var record = CreateTwitchRecord("channel", 10);
        record.Platforms[0].ChannelId = "42";
        Assert.That(_store.TryAppend(record), Is.True);

        var channels = _store.GetChannelNames();
        var timeline = _store.GetVisibleTimeline();
        Assert.That(_store.TrySetHidden(record.Id, true), Is.True);
        var hidden = _store.GetVisibleTimeline();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(channels is IDictionary<ChannelKey, string> { IsReadOnly: false }, Is.False);
            Assert.That(timeline is ICollection<BroadcastTimelineEntry> { IsReadOnly: false }, Is.False);
            Assert.That(_store.GetChannelNames(), Is.SameAs(channels));
            Assert.That(timeline.Single().BroadcastId, Is.EqualTo(record.Id));
            Assert.That(hidden, Is.Empty);
        }

        Assert.That(_store.TrySetHidden(record.Id, false), Is.True);
        Assert.That(hidden, Is.Empty);
        Assert.That(_store.GetVisibleTimeline(), Is.EqualTo(timeline));
    }

    [Test]
    public void TryAppend_PersistsSourceAndProjectsOnlyTwitchToSessionsFile()
    {
        var twitch = CreateTwitchRecord("tw-chan", 10);
        var youtubeOnly = CreateYouTubeOnlyRecord("yt-chan", 25);

        Assert.That(_store.TryAppend(twitch), Is.True);
        Assert.That(_store.TryAppend(youtubeOnly), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_store.Load().Broadcasts, Has.Count.EqualTo(2));
            Assert.That(File.Exists(_broadcastsPath), Is.True);
            Assert.That(File.Exists(_sessionsPath), Is.True);

            var projection = _store.LoadSessionsProjection();
            Assert.That(projection.Sessions, Has.Count.EqualTo(1));
            Assert.That(projection.Sessions[0].Id, Is.EqualTo(twitch.Id));
            Assert.That(projection.Sessions[0].Channel, Is.EqualTo("tw-chan"));
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Load_IsolatesNestedHistoryAndPreservesSourceFields(bool visibleOnly)
    {
        var record = CreateYouTubeOnlyRecord("live", 45);
        var platform = record.Platforms[0];
        platform.ChannelId = "video";
        platform.StreamId = "session";
        platform.ProjectionSessionId = Guid.NewGuid();
        platform.MergedStartedAts = [record.StartedAt.AddMinutes(2)];
        platform.TrackedIntervals = [new() { StartedAt = record.StartedAt, EndedAt = record.EndedAt }, null!];
        record.MergedBroadcastIds = [Guid.NewGuid()];
        var hidden = CreateTwitchRecord("hidden", 29);
        hidden.IsHidden = true;
        Assert.That(_store.TryAppend(record), Is.True);
        Assert.That(_store.TryAppend(hidden), Is.True);

        var snapshot = visibleOnly ? _store.LoadVisible() : _store.Load();
        Assert.That(snapshot.Broadcasts, Has.Count.EqualTo(visibleOnly ? 1 : 2));
        var copy = snapshot.Broadcasts.Single(b => b.Id == record.Id);
        var expected = JsonSerializer.Serialize(record);
        Assert.That(JsonSerializer.Serialize(copy), Is.EqualTo(expected));

        var channel = copy.Platforms[0];
        channel.Chatters[0].DisplayName = "edited";
        channel.Segments[0].MessageCount++;
        channel.TrackedIntervals![0].StartedAt = DateTimeOffset.MinValue;
        channel.MergedStartedAts!.Clear();
        channel.Channel = "edited";
        copy.MergedBroadcastIds!.Clear();
        copy.ViewerSeries!.Clear();
        copy.Platforms.Clear();
        snapshot.Broadcasts.Clear();

        var reloaded = _store.Load();
        Assert.That(reloaded.Broadcasts, Has.Count.EqualTo(2));
        Assert.That(JsonSerializer.Serialize(reloaded.Broadcasts.Single(b => b.Id == record.Id)), Is.EqualTo(expected));
    }

    [Test]
    public void ChatterCount_CombinesDistinctKeysAnonymousEntriesAndLegacySummaries()
    {
        var record = CreateTwitchRecord("one", 4);
        var second = CreateTwitchRecord("two", 4).Platforms[0];
        second.Chatters.Add(new() { UserId = " " });
        second.Chatters.Add(new() { UserId = string.Empty });
        second.Chatters.Add(new() { UserId = "U1" });
        record.Platforms.Add(second);
        record.Platforms.Add(new() { Platform = StreamingPlatform.YouTube, Chatters = [new() { UserId = "u1" }] });
        record.Platforms.Add(new() { Platform = StreamingPlatform.Twitch, ChatterCount = 8 });

        Assert.That(record.EnumerateChatters().Count(), Is.EqualTo(6));
        Assert.That(record.ChatterCount, Is.EqualTo(14));
        second.Chatters.Add(new() { UserId = "u3" });
        Assert.That(record.ChatterCount, Is.EqualTo(15));
    }

    [Test]
    public void TryAppend_DoesNotShareReferenceWithCaller()
    {
        var record = CreateTwitchRecord("chan", 10);
        Assert.That(_store.TryAppend(record), Is.True);

        record.Platforms[0].MessageCount = 999;

        Assert.That(_store.Load().Broadcasts[0].MessageCount, Is.EqualTo(10));
    }

    [Test]
    public void Reload_RestoresEntriesAndPreservesMultiplatformChatters()
    {
        var tw = CreateTwitchRecord("tw", 10);
        var yt = CreateYouTubeOnlyRecord("yt", 5);
        _store.TryAppend(tw);
        _store.TryAppend(yt);

        var reloaded = new BroadcastHistoryStore(NullLogger<BroadcastHistoryStore>.Instance, _broadcastsPath, _sessionsPath);
        var broadcasts = reloaded.Load().Broadcasts;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(broadcasts, Has.Count.EqualTo(2));
            Assert.That(broadcasts[0].Platforms[0].Platform, Is.EqualTo(StreamingPlatform.Twitch));
            Assert.That(broadcasts[1].Platforms[0].Platform, Is.EqualTo(StreamingPlatform.YouTube));
        }
    }

    [Test]
    public void CorruptBroadcastsFile_CreatesBackupAndBlocksWritesUntilValid()
    {
        File.WriteAllText(_broadcastsPath, "{ это невалидный json");
        var store = new BroadcastHistoryStore(NullLogger<BroadcastHistoryStore>.Instance, _broadcastsPath, _sessionsPath);

        Assert.That(store.Load().Broadcasts, Is.Empty);
        Assert.That(store.SourceReadState, Is.EqualTo(FileReadState.Failed));
        Assert.That(Directory.GetFiles(_directory, "broadcasts.invalid-*"), Has.Length.EqualTo(1));
        var record = CreateTwitchRecord("chan", 5);
        var before = store.RecordsVersion;
        Assert.That(store.TryAppend(record), Is.False);
        Assert.That(store.RecordsVersion, Is.GreaterThan(before));
        Assert.That(store.GetVisibleTimeline().Single().BroadcastId, Is.EqualTo(record.Id));
        var appended = store.RecordsVersion;
        Assert.That(store.SetHidden(record.Id, true), Is.EqualTo(BroadcastVisibilityWriteResult.InMemoryOnly));
        Assert.That(store.RecordsVersion, Is.GreaterThan(appended));
        Assert.That(store.GetVisibleTimeline(), Is.Empty);
        Assert.That(store.SetHidden(record.Id, false), Is.EqualTo(BroadcastVisibilityWriteResult.InMemoryOnly));
        Assert.That(store.GetVisibleTimeline().Single().BroadcastId, Is.EqualTo(record.Id));
        Assert.That(File.ReadAllText(_broadcastsPath), Is.EqualTo("{ это невалидный json"));
    }

    [Test]
    public void Load_WhenOnlyLegacySessionsFileExists_MigratesOneTimeIntoBroadcastsFile()
    {
        var start = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
        var legacy = new StreamSessionHistory
        {
            Sessions =
            [
                new StreamSessionRecord
                {
                    Channel = "legacy-chan",
                    StartedAt = start,
                    EndedAt = start.AddHours(2),
                    MessageCount = 42,
                    Title = "Старый эфир",
                },
            ],
        };
        File.WriteAllText(_sessionsPath, JsonSerializer.Serialize(legacy, JsonStoreOptions.Default));

        var store = new BroadcastHistoryStore(NullLogger<BroadcastHistoryStore>.Instance, _broadcastsPath, _sessionsPath);
        var loaded = store.Load();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(loaded.Broadcasts, Has.Count.EqualTo(1));
            Assert.That(loaded.Broadcasts[0].Channel, Is.EqualTo("legacy-chan"));
            Assert.That(loaded.Broadcasts[0].MessageCount, Is.EqualTo(42));
            Assert.That(File.Exists(_broadcastsPath), Is.True);
        }
    }

    [Test]
    public void TrySetHidden_UpdatesBothFilesAndRollsBackOnWriteFailure()
    {
        var record = CreateTwitchRecord("chan", 10);
        _store.TryAppend(record);

        Assert.That(_store.TrySetHidden(record.Id, true), Is.True);

        var reloaded = new BroadcastHistoryStore(NullLogger<BroadcastHistoryStore>.Instance, _broadcastsPath, _sessionsPath);
        Assert.That(reloaded.Load().Broadcasts.Single().IsHidden, Is.True);
        Assert.That(reloaded.LoadVisible().Broadcasts, Is.Empty);
        Assert.That(reloaded.LoadSessionsProjection().Sessions.Single().IsHidden, Is.True);

        var version = reloaded.RecordsVersion;
        Assert.That(reloaded.TrySetHidden(record.Id, true), Is.True);
        Assert.That(reloaded.RecordsVersion, Is.EqualTo(version));
        Directory.CreateDirectory(_broadcastsPath + ".tmp");
        Assert.That(reloaded.TrySetHidden(record.Id, false), Is.False);
        Assert.That(reloaded.Load().Broadcasts.Single().IsHidden, Is.True);
        Assert.That(reloaded.RecordsVersion, Is.EqualTo(version));
        Assert.That(reloaded.GetVisibleTimeline(), Is.Empty);
    }

    [Test]
    public void TrySetHidden_UnknownId_ReturnsFalse()
    {
        _store.TryAppend(CreateTwitchRecord("chan", 10));

        Assert.That(_store.TrySetHidden(Guid.NewGuid(), true), Is.False);
    }

    [Test]
    public void ReadStates_TransitionFromMissingToLoadedOnFirstSave_WithoutOverwritingFailed()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_store.SourceReadState, Is.EqualTo(FileReadState.Missing));
            Assert.That(_store.ProjectionReadState, Is.EqualTo(FileReadState.Missing));
        }

        Assert.That(_store.TryAppend(CreateYouTubeOnlyRecord("yt-chan", 5)), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_store.SourceReadState, Is.EqualTo(FileReadState.Loaded));
            Assert.That(_store.ProjectionReadState, Is.EqualTo(FileReadState.Missing));
        }

        Assert.That(_store.TryAppend(CreateTwitchRecord("tw-chan", 10)), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_store.SourceReadState, Is.EqualTo(FileReadState.Loaded));
            Assert.That(_store.ProjectionReadState, Is.EqualTo(FileReadState.Loaded));
            var summary = _store.CaptureDiagnosticsSummary();
            Assert.That(summary.SourceReadState, Is.EqualTo(FileReadState.Loaded));
            Assert.That(summary.ProjectionReadState, Is.EqualTo(FileReadState.Loaded));
        }

        var failedDir = Path.Combine(_directory, "failed-proj");
        Directory.CreateDirectory(failedDir);
        var bPath = Path.Combine(failedDir, "broadcasts.json");
        var pPath = Path.Combine(failedDir, "stream_sessions.json");
        File.WriteAllText(bPath, JsonSerializer.Serialize(new BroadcastHistoryDocument { Broadcasts = [CreateTwitchRecord("tw", 1)] }, JsonStoreOptions.Default));
        File.WriteAllText(pPath, "{broken");

        var failedProjStore = new BroadcastHistoryStore(NullLogger<BroadcastHistoryStore>.Instance, bPath, pPath);
        Assert.That(failedProjStore.SourceReadState, Is.EqualTo(FileReadState.Loaded));
        Assert.That(failedProjStore.ProjectionReadState, Is.EqualTo(FileReadState.Failed));
    }
}
