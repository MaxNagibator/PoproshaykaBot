using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PoproshaykaBot.Core.Broadcast;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Chat.Commands;
using PoproshaykaBot.Core.Chat.Handlers;
using PoproshaykaBot.Core.Debugging;
using PoproshaykaBot.Core.Diagnostics;
using PoproshaykaBot.Core.Infrastructure.Di;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Infrastructure.Events.Lifecycle;
using PoproshaykaBot.Core.Infrastructure.Events.Statistics;
using PoproshaykaBot.Core.Infrastructure.Hosting;
using PoproshaykaBot.Core.Infrastructure.Logging;
using PoproshaykaBot.Core.Obs;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Polls;
using PoproshaykaBot.Core.Server;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Core.Tests.Debugging;
using PoproshaykaBot.Core.Tests.Fakes;
using PoproshaykaBot.Core.Tests.Polls;
using PoproshaykaBot.Core.Twitch;
using PoproshaykaBot.Core.Twitch.Chat;
using PoproshaykaBot.Core.Twitch.GameArt;
using PoproshaykaBot.Core.Update;
using PoproshaykaBot.Core.Users.Avatars;
using PoproshaykaBot.Core.YouTube;
using PoproshaykaBot.Core.YouTube.Auth;
using PoproshaykaBot.Core.YouTube.Chat;
using PoproshaykaBot.Core.YouTube.Chat.Transport;
using PoproshaykaBot.Core.YouTube.Client;
using PoproshaykaBot.Core.YouTube.Quota;
using PoproshaykaBot.Core.YouTube.Streaming;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Grpc.Core;
using PoproshaykaBot.Core.Infrastructure.Events.Streaming;

namespace PoproshaykaBot.Core.Tests.YouTube.Chat;

public abstract class YouTubeChatIngestionTestFixture
{
    private protected const string ChannelId = "UC0000000000000000000001";

    private protected string _directory = null!;
    private protected TestTimeProvider _clock = null!;
    private protected YouTubeSettingsStore _settingsStore = null!;
    private protected YouTubeAccountsStore _accountsStore = null!;
    private YouTubeQuotaStore _quotaStore = null!;
    private protected YouTubeQuotaGovernor _quotaGovernor = null!;
    private protected IYouTubeLiveBroadcastClient _broadcastClient = null!;
    private protected StubAuthService _authService = null!;
    private protected InMemoryEventBus _eventBus = null!;
    private protected YouTubeSessionContext _sessionContext = null!;
    private protected YouTubeStreamMonitor _streamMonitor = null!;

    [SetUp]
    public async Task SetUpAsync()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"yt-chat-ingest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);

        _clock = new TestTimeProvider { UtcNow = new DateTimeOffset(2026, 11, 15, 20, 0, 0, TimeSpan.Zero) };
        _settingsStore = new YouTubeSettingsStore(NullLogger<YouTubeSettingsStore>.Instance, Path.Combine(_directory, "youtube.json"));
        _settingsStore.Save(new YouTubeSettings { Enabled = true, ProjectId = "proj", Channel = ChannelId });

        _accountsStore = new YouTubeAccountsStore(NullLogger<YouTubeAccountsStore>.Instance, Path.Combine(_directory, "youtube-accounts.json"));
        _accountsStore.SaveAll(
            "secret",
            new YouTubeAccountSettings { ChannelId = "UCbot0000000000000000001", ChannelTitle = "YTBot" },
            new YouTubeAccountSettings { ChannelId = ChannelId, ChannelTitle = "YTBroadcaster" });

        _quotaStore = new YouTubeQuotaStore(NullLogger<YouTubeQuotaStore>.Instance, Path.Combine(_directory, "quota.json"));
        _quotaGovernor = new YouTubeQuotaGovernor(_quotaStore, _settingsStore, _clock, NullLogger<YouTubeQuotaGovernor>.Instance);

        _broadcastClient = Substitute.For<IYouTubeLiveBroadcastClient>();
        _broadcastClient.ListActiveBroadcastsAsync(Arg.Any<CancellationToken>())
            .Returns([new YouTubeBroadcastSummary("vid-1", ChannelId, "YTBroadcaster", "chat-1", "Live", _clock.UtcNow)]);

        _authService = new StubAuthService();

        _eventBus = new InMemoryEventBus(NullLogger<InMemoryEventBus>.Instance);
        _sessionContext = new YouTubeSessionContext();
        _sessionContext.Begin(new(ChannelId, ChannelId, "UCbot0000000000000000001", "YTBot"));

        var resolver = new YouTubeTargetChannelResolver(_broadcastClient, _accountsStore, NullLogger<YouTubeTargetChannelResolver>.Instance);
        _streamMonitor = new YouTubeStreamMonitor(
            _broadcastClient,
            resolver,
            new InMemoryYouTubeBroadcastSelectionStore(),
            _authService,
            _settingsStore,
            _quotaGovernor,
            _eventBus,
            _clock,
            NullLogger<YouTubeStreamMonitor>.Instance);

        await _streamMonitor.RefreshLiveSnapshotAsync();
    }

    [TearDown]
    public void TearDown()
    {
        _streamMonitor.Dispose();
        _quotaStore.Dispose();

        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private protected YouTubeChatIngestionService CreateIngestion(
        IYouTubeLiveChatStreamClient streamClient,
        IYouTubeLiveChatPollingClient pollingClient,
        IYouTubeActiveBroadcastSource? broadcastSource = null,
        IYouTubeSentMessageTracker? sentMessageTracker = null,
        Func<YouTubeChatTransportKind, TimeSpan, TimeSpan>? idleSchedule = null)
    {
        return new(
            streamClient,
            pollingClient,
            new YouTubeChatMessageMapper(sentMessageTracker),
            broadcastSource ?? _streamMonitor,
            _sessionContext,
            _authService,
            _accountsStore,
            _quotaGovernor,
            _eventBus,
            _clock,
            NullLogger<YouTubeChatIngestionService>.Instance,
            sentMessageTracker: sentMessageTracker,
            idleSchedule: idleSchedule);
    }

    private protected static YouTubeLiveChatItem TextItem(string id, DateTimeOffset publishedAt, string text)
    {
        return new(
            id,
            YouTubeLiveChatItemKind.TextMessage,
            publishedAt,
            text,
            text,
            new("UCviewer1", "Viewer1", false, false, false, false),
            "textMessageEvent");
    }

    private protected sealed class FakeStreamClient(Func<string?, IReadOnlyList<YouTubeLiveChatBatch>> produce)
        : IYouTubeLiveChatStreamClient
    {
        public async IAsyncEnumerable<YouTubeLiveChatBatch> StreamBatchesAsync(
            string liveChatId,
            string? pageToken,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            var batches = produce(pageToken);

            foreach (var batch in batches)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return batch;
            }
        }
    }

    private protected sealed class FakePollingClient(Func<string, string?, Task<YouTubeLiveChatBatch>> handler)
        : IYouTubeLiveChatPollingClient
    {
        public Task<YouTubeLiveChatBatch> ListMessagesAsync(string liveChatId, string? pageToken, CancellationToken cancellationToken)
        {
            return handler(liveChatId, pageToken);
        }
    }

    private protected sealed class StubAuthService : IPlatformAuthService
    {
        public string? BotToken { get; set; } = "bot-token";

        public StreamingPlatform Platform => StreamingPlatform.YouTube;

        public bool HasUsableAccessToken(PlatformAuthRole role) => role != PlatformAuthRole.Bot || !string.IsNullOrWhiteSpace(BotToken);

        public ValueTask<string?> GetAccessTokenAsync(PlatformAuthRole role, bool forceRefresh = false, CancellationToken ct = default)
            => ValueTask.FromResult<string?>(role == PlatformAuthRole.Bot ? BotToken : "broadcaster-token");

        public bool TryClearAccessToken(PlatformAuthRole role, string failedAccessToken) => false;

        public void ResetRetryState(PlatformAuthRole role)
        {
        }
    }

    private protected sealed class MutableBroadcastSource : IYouTubeActiveBroadcastSource
    {
        public YouTubeBroadcastSummary? CurrentBroadcast { get; set; }

        public Task RefreshLiveSnapshotAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private protected sealed class ControlledStreamClient(bool waitForFirstBatch = false, Action? onCancel = null)
        : IYouTubeLiveChatStreamClient
    {
        public Channel<YouTubeLiveChatBatch> Batches { get; } = Channel.CreateUnbounded<YouTubeLiveChatBatch>();

        public TaskCompletionSource FirstBatchYielded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource FirstMoveNextEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<YouTubeLiveChatBatch> StreamBatchesAsync(
            string liveChatId,
            string? pageToken,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            try
            {
                if (onCancel is not null)
                {
                    cancellationToken.Register(onCancel);
                }

                FirstMoveNextEntered.TrySetResult();
                yield return waitForFirstBatch
                    ? await Batches.Reader.ReadAsync(cancellationToken)
                    : new([], "init-tok", TimeSpan.FromSeconds(5), null);
                FirstBatchYielded.TrySetResult();

                await foreach (var batch in Batches.Reader.ReadAllAsync(cancellationToken))
                {
                    yield return batch;
                }
            }
            finally
            {
                Closed.TrySetResult();
            }
        }
    }
}
