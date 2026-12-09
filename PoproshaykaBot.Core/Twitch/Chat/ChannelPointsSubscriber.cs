using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Infrastructure.Events;
using PoproshaykaBot.Core.Infrastructure.Events.Chat;
using PoproshaykaBot.Core.Infrastructure.Hosting;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Twitch.EventSub;
using PoproshaykaBot.Core.Twitch.Helix;
using System.Text.Json;

namespace PoproshaykaBot.Core.Twitch.Chat;

internal sealed class ChannelPointsSubscriber(
    [FromKeyedServices(TwitchEndpoints.EventSubBroadcasterSession)] ITwitchEventSubClient client,
    [FromKeyedServices(TwitchEndpoints.HelixBroadcasterClient)] ITwitchHelixClient helix,
    ChannelCatalogStore catalog,
    PlatformChannelRegistry channels,
    TwitchChannelAuthorization authorization,
    IEventBus events,
    TimeProvider time,
    ILogger<ChannelPointsSubscriber> logger) : IStreamHostedComponent
{
    private const string CustomRedemption = "channel.channel_points_custom_reward_redemption.add";
    private const string AutomaticRedemption = "channel.channel_points_automatic_reward_redemption.add";
    private readonly EventSubSubscriptionLedger _subscriptions = new(helix, logger);
    private readonly EventSubSubscriptionRetry _retry = new(helix, client, time, logger);
    private ChatOrigin? _origin;

    public string Name => "Награды за баллы канала Twitch";
    public int StartOrder => 261;

    public Task StartAsync(IProgress<string> progress, CancellationToken cancellationToken)
    {
        client.OnSessionWelcome += OnWelcomeAsync;
        client.OnSessionReconnect += OnReconnectAsync;
        client.OnDisconnected += OnDisconnectedAsync;
        client.OnRevocation += OnRevocationAsync;
        client.OnNotification += OnNotificationAsync;
        return client.SessionId is { Length: > 0 } id
            ? OnWelcomeAsync(new(id, null), cancellationToken)
            : Task.CompletedTask;
    }

    public async Task StopAsync(IProgress<string> progress, CancellationToken cancellationToken)
    {
        client.OnSessionWelcome -= OnWelcomeAsync;
        client.OnSessionReconnect -= OnReconnectAsync;
        client.OnDisconnected -= OnDisconnectedAsync;
        client.OnRevocation -= OnRevocationAsync;
        client.OnNotification -= OnNotificationAsync;
        Interlocked.Exchange(ref _origin, null)?.Close();
        await _retry.CancelAndDrainAsync(cancellationToken).ConfigureAwait(false);
        await _subscriptions.CloseAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task OnWelcomeAsync(EventSubSessionWelcomeArgs args, CancellationToken ct)
    {
        _retry.Cancel();
        Interlocked.Exchange(ref _origin, null)?.Close();
        var generation = await _subscriptions.BeginSessionAsync(ct).ConfigureAwait(false);
        if (CurrentChannel() is not { } channel || !TryAuthorize(channel, out var contextId))
        {
            return;
        }

        Volatile.Write(ref _origin, new(channel, args.SessionId));
        await Task.WhenAll(
            SubscribeAsync(generation, CustomRedemption, channel, contextId, args.SessionId, ct),
            SubscribeAsync(generation, AutomaticRedemption, channel, contextId, args.SessionId, ct)).ConfigureAwait(false);
    }

    private Task OnReconnectAsync(EventSubReconnectArgs args, CancellationToken ct)
    {
        _retry.MigrateSession(args.OldSessionId, args.NewSessionId);
        return Task.CompletedTask;
    }

    private Task OnDisconnectedAsync(EventSubDisconnectedArgs args, CancellationToken ct)
    {
        _retry.Cancel();
        Interlocked.Exchange(ref _origin, null)?.Close();
        return Task.CompletedTask;
    }

    private Task OnRevocationAsync(EventSubRevocationArgs args, CancellationToken ct)
    {
        if (!_subscriptions.Holds(args.SubscriptionType, args.SubscriptionId))
        {
            return Task.CompletedTask;
        }

        _subscriptions.Forget(args.SubscriptionType, args.SubscriptionId);
        return client.SessionId is { Length: > 0 } sessionId
               && Volatile.Read(ref _origin) is { IsCurrent: true } origin && CurrentChannel() == origin.Channel
               && TryAuthorize(origin.Channel, out var contextId)
            ? SubscribeAsync(_subscriptions.Generation, args.SubscriptionType, origin.Channel, contextId, sessionId, ct)
            : Task.CompletedTask;
    }

    private async Task SubscribeAsync(long generation, string type, ChannelKey channel, string contextId, string sessionId, CancellationToken ct)
    {
        using var _ = PlatformAuthRequestOptions.UseContext(contextId, channel.ChannelId);
        try
        {
            var condition = new Dictionary<string, string>(StringComparer.Ordinal) { ["broadcaster_user_id"] = channel.ChannelId };
            var result = await _retry.CreateAsync(type, type == AutomaticRedemption ? "2" : "1", condition, sessionId,
                async retried => await _subscriptions.RecordAsync(generation, type, retried).ConfigureAwait(false), ct).ConfigureAwait(false);
            await _subscriptions.RecordAsync(generation, type, result).ConfigureAwait(false);
        }
        catch (HelixRequestException ex)
        {
            LogRejectedSubscription(type, (int)ex.StatusCode);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Не удалось подписаться на награды Twitch {Type}", type);
        }
    }

    private void LogRejectedSubscription(string type, int statusCode) =>
        logger.LogWarning("Подписка на награды Twitch {Type} отклонена, HTTP {Status}", type, statusCode);

    private Task OnNotificationAsync(EventSubNotificationArgs args, CancellationToken ct)
    {
        var origin = Volatile.Read(ref _origin);
        if (origin is not { IsCurrent: true } || CurrentChannel() != origin.Channel
            || args.SubscriptionId is not { Length: > 0 } id || !_subscriptions.Holds(args.SubscriptionType, id)
            || args.Payload.ValueKind != JsonValueKind.Object || !args.Payload.TryGetProperty("event", out var evt)
            || EventSubChatMessageMapper.MapRedemption(evt) is not { } message || message.ChannelId != origin.Channel.ChannelId)
        {
            return Task.CompletedTask;
        }

        var timestamp = new DateTimeOffset(args.MessageTimestamp, TimeSpan.Zero);
        return events.PublishAsync(new RawChatMessageReceived(message with { Origin = origin }, timestamp), ct);
    }

    private ChannelKey? CurrentChannel() => channels.GetBinding(StreamingPlatform.Twitch)?.Key
        ?? catalog.GetActiveChannel(StreamingPlatform.Twitch)?.Key;

    private bool TryAuthorize(ChannelKey channel, out string contextId) =>
        authorization.TryGetAccount(PlatformAuthRole.Broadcaster, out contextId, out var account)
        && account.UserId == channel.ChannelId
        && TwitchScopes.HasUsableAuthorization(PlatformAuthRole.Broadcaster, account)
        && (TwitchScopes.IsGranted(account, TwitchScopes.ChannelReadRedemptions)
            || TwitchScopes.IsGranted(account, TwitchScopes.ChannelManageRedemptions));
}
