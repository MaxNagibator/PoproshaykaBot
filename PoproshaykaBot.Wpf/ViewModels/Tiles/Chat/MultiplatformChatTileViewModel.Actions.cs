using CommunityToolkit.Mvvm.Input;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.ViewModels.Tiles.Chat;
using System.Globalization;

namespace PoproshaykaBot.Wpf.ViewModels.Tiles;

public sealed partial class MultiplatformChatTileViewModel
{
    [RelayCommand(CanExecute = nameof(CanCopyMessage))]
    private void CopyMessage(ChatFeedMessageItemViewModel? message)
    {
        if (message is not null && _clipboard?.TrySetText(message.MessageText) == false)
        {
            _dialogService?.Warning("Копирование", "Не удалось скопировать сообщение. Попробуйте ещё раз.");
        }
    }

    private bool CanCopyMessage(ChatFeedMessageItemViewModel? message) =>
        _clipboard is not null && message is not null;

    [RelayCommand(CanExecute = nameof(CanOpenMessageLink))]
    private void OpenMessageLink(Uri? link)
    {
        if (IsWebLink(link) && _shellLauncher?.Open(link!.AbsoluteUri) == false)
        {
            _dialogService?.Warning("Открытие ссылки", "Не удалось открыть ссылку в браузере.");
        }
    }

    private bool CanOpenMessageLink(Uri? link) => _shellLauncher is not null && IsWebLink(link);

    internal static bool IsWebLink(Uri? link) =>
        link is { IsAbsoluteUri: true, UserInfo.Length: 0, Host.Length: > 0 }
        && (link.Scheme == Uri.UriSchemeHttps || link.Scheme == Uri.UriSchemeHttp);

    [RelayCommand]
    private void OpenNativeChat(ChatFeedMessageItemViewModel? message)
    {
        if (message is null || _platformRegistry?.Find(message.Platform) is not { } platform)
        {
            return;
        }

        var channel = _channelCatalog?.GetActiveChannel(platform.Id);
        if (channel is null || !string.Equals(channel.ChannelId, message.Key.ChannelId, StringComparison.Ordinal))
        {
            _dialogService?.Info("Чат площадки", "Этот канал сейчас не выбран.");
            return;
        }

        var url = platform.BuildNativeChatUrl(platform.StreamStatus.CurrentStream, platform.ConfiguredChannel, IsDarkTheme);
        if (Uri.TryCreate(url, UriKind.Absolute, out var link))
        {
            OpenMessageLink(link);
        }
        else
        {
            _dialogService?.Info("Чат площадки", "Чат этого эфира пока недоступен.");
        }
    }

    private bool CanOpenRecording(ChatFeedMessageItemViewModel? message) =>
        _shellLauncher is not null && message is not null
        && (message.Platform == StreamingPlatform.YouTube || message.Platform == StreamingPlatform.Twitch && _twitchHelix is not null)
        && (message.StreamId is { Length: > 0 } && message.StreamStartedAtUtc.HasValue || _knownBroadcasts.Count > 0);

    [RelayCommand(CanExecute = nameof(CanOpenRecording))]
    private async Task OpenRecordingAsync(ChatFeedMessageItemViewModel? message, CancellationToken cancellationToken)
    {
        if (message is null || !CanOpenRecording(message))
        {
            return;
        }

        var streamId = message.StreamId;
        var started = message.StreamStartedAtUtc;
        if ((string.IsNullOrWhiteSpace(streamId) || !started.HasValue)
            && TryMatchKnownBroadcast(message, out _, out var broadcast))
        {
            streamId = broadcast.StreamId;
            started = broadcast.StartedAt.UtcDateTime;
        }

        if (string.IsNullOrWhiteSpace(streamId) || !started.HasValue || started.Value == default)
        {
            _dialogService?.Info("Запись эфира", "Для этого сообщения время в записи неизвестно.");
            return;
        }

        var offset = TimeSpan.FromSeconds(Math.Max(0, Math.Floor((message.TimestampUtc - started.Value.ToUniversalTime()).TotalSeconds)));
        try
        {
            string? recordingUrl = message.Platform == StreamingPlatform.YouTube
                ? string.Create(CultureInfo.InvariantCulture, $"https://www.youtube.com/watch?v={Uri.EscapeDataString(streamId)}&t={(long)offset.TotalSeconds}s")
                : await GetTwitchRecordingUrlAsync(message.Key.ChannelId, streamId, offset, cancellationToken);

            if (recordingUrl is null)
            {
                _dialogService?.Info("Запись эфира", "На площадке нет доступной записи этого эфира.");
                return;
            }

            OpenMessageLink(new Uri(recordingUrl));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.ChatRecordingLookupFailed(ex);
            _dialogService?.Warning("Запись эфира", "Не удалось проверить доступность записи. Попробуйте позже.");
        }
    }

    private async Task<string?> GetTwitchRecordingUrlAsync(string channelId, string streamId, TimeSpan offset, CancellationToken cancellationToken)
    {
        if (_twitchHelix is null || string.IsNullOrEmpty(channelId) || !channelId.All(char.IsAsciiDigit))
        {
            return null;
        }

        var channel = _channelCatalog?.FindEntry(new ChannelKey(StreamingPlatform.Twitch, channelId));
        using var context = PlatformAuthRequestOptions.UseContext(channel?.BotContextId);
        var videoId = await _twitchHelix.GetArchiveVideoIdAsync(channelId, streamId, cancellationToken).ConfigureAwait(false);
        return !string.IsNullOrEmpty(videoId) && videoId.All(char.IsAsciiDigit)
            ? string.Create(CultureInfo.InvariantCulture, $"https://www.twitch.tv/videos/{videoId}?t={(long)offset.TotalHours}h{offset.Minutes}m{offset.Seconds}s")
            : null;
    }
}
