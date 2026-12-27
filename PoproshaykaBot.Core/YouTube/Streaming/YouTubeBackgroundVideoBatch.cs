using PoproshaykaBot.Core.Platforms.Auth;

namespace PoproshaykaBot.Core.YouTube.Streaming;

// Один проход монитора и один аккаунт. Все участники получают один и тот же результат или сбой.
internal sealed class YouTubeBackgroundVideoBatch(IYouTubeLiveBroadcastClient client, string botContextId)
{
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    private Task<YouTubeVideoLiveSample?>? _single;
    private Task<IReadOnlyDictionary<string, YouTubeVideoLiveSample>>? _read;

    public int Count => _ids.Count;

    public bool HasStarted => _single is not null || _read is not null;

    public void Add(string videoId) => _ids.Add(videoId);

    public async Task<(YouTubeVideoLiveSample? Sample, bool FirstRead)> ReadAsync(string videoId, CancellationToken ct)
    {
        if (Count == 1)
        {
            _single ??= client.GetVideoLiveSampleAsync(videoId, PlatformAuthRole.Bot, botContextId, ct);
            return (await _single.ConfigureAwait(false), false);
        }
        var first = _read is null;
        _read ??= client.GetVideoLiveSamplesAsync(_ids, PlatformAuthRole.Bot, botContextId, ct);
        var samples = await _read.ConfigureAwait(false);
        return (samples.GetValueOrDefault(videoId), first);
    }
}
