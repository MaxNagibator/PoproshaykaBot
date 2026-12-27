using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using PoproshaykaBot.Core.Platforms.Auth;
using PoproshaykaBot.Core.YouTube.Client;
using PoproshaykaBot.Core.YouTube.Quota;
using static PoproshaykaBot.Core.YouTube.Chat.Transport.YouTubeRestLiveChatPollingClient;

namespace PoproshaykaBot.Core.YouTube.Chat.Transport;

internal sealed class YouTubeHttpLiveChatStreamClient(
    IHttpClientFactory httpClientFactory,
    IYouTubeQuotaGovernor quotaGovernor,
    YouTubeChatReaderOptions? readerOptions = null,
    TimeProvider? timeProvider = null) : IYouTubeLiveChatStreamClient
{
    private const string Method = "liveChatMessages.streamList";
    private const string Endpoint = "https://youtube.googleapis.com/youtube/v3/liveChat/messages/stream";

    // У streamList дедлайн RPC 30 с. При ResponseHeadersRead таймаут HttpClient не покрывает тело.
    private static readonly TimeSpan StreamDeadline = TimeSpan.FromSeconds(30);

    public async IAsyncEnumerable<YouTubeLiveChatBatch> StreamBatchesAsync(
        string liveChatId, string? pageToken, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(liveChatId);
        cancellationToken.ThrowIfCancellationRequested();
        if (!quotaGovernor.TryReserve(PlatformAuthRole.Bot, YouTubeQuotaPriority.CriticalReadAndMonitor,
                YouTubeQuotaCosts.ChatReadUnits, out var lease, YouTubeQuotaCategory.ChatRead))
        {
            throw new YouTubeApiException(YouTubeApiErrorKind.LocalQuotaBudgetReached,
                "Локальный бюджет квоты YouTube исчерпан перед streamList.", reason: "localBudgetReached");
        }

        using (lease)
        using (var client = httpClientFactory.CreateClient(YouTubeEndpoints.BotApiHttpClient))
        using (var deadline = new CancellationTokenSource(StreamDeadline, timeProvider ?? TimeProvider.System))
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken))
        {
            var uri = $"{Endpoint}?liveChatId={Uri.EscapeDataString(liveChatId)}&part=id,snippet,authorDetails&maxResults=200";
            if (!string.IsNullOrEmpty(pageToken))
            {
                uri += $"&pageToken={Uri.EscapeDataString(pageToken)}";
            }

            await using var messages = ReadStreamAsync(client, uri, lease, cancellationToken).GetAsyncEnumerator(linked.Token);
            while (true)
            {
                bool hasNext;
                try
                {
                    hasNext = await messages.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
                    || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw YouTubeErrorClassifier.FromTransportException(ex, Method);
                }

                if (!hasNext)
                {
                    yield break;
                }
                yield return messages.Current;
            }
        }
    }

    private async IAsyncEnumerable<YouTubeLiveChatBatch> ReadStreamAsync(
        HttpClient client, string uri, YouTubeQuotaLease lease, CancellationToken caller,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string? body;
            try
            {
                body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                // Даже при обрыве тела статус 401 или 429 запрещает повтор через другой транспорт.
                body = null;
            }
            var error = YouTubeErrorClassifier.FromHttpResponse(response.StatusCode, body, Method);
            lease.Commit(Method, error.Kind);
            caller.ThrowIfCancellationRequested();
            throw error;
        }

        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var pipe = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true));
            try
            {
                var topLevelValues = await StartsWithObjectAsync(pipe, ct).ConfigureAwait(false);
                var messages = JsonSerializer.DeserializeAsyncEnumerable(pipe,
                    YouTubeRestLiveChatJsonContext.Default.LiveChatMessagesListResponseDto, topLevelValues, ct);
                var received = false;
                await foreach (var message in messages.ConfigureAwait(false))
                {
                    if (message?.Error is { ValueKind: JsonValueKind.Object } error)
                    {
                        var status = error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number
                            && code.TryGetInt32(out var value) ? (HttpStatusCode)value : HttpStatusCode.InternalServerError;
                        var failure = YouTubeErrorClassifier.FromHttpResponse(status, "{\"error\":" + error.GetRawText() + "}", Method);
                        lease.Commit(Method, failure.Kind);
                        throw failure;
                    }

                    if (message is null || (string.IsNullOrWhiteSpace(message.NextPageToken) && message.OfflineAt is null
                        && message.Items?.Any(item => item?.Snippet?.Type == "chatEndedEvent") != true))
                    {
                        throw new JsonException("В потоке YouTube отсутствует позиция продолжения.");
                    }
                    received = true;
                    lease.Commit(Method);
                    yield return MapBatch(message, YouTubeChatTransportKind.OfficialHttpStream, readerOptions?.RetainRawPayloads == true);
                }
                if (!received)
                {
                    throw new JsonException("Поток YouTube завершился без ответа.");
                }
            }
            finally
            {
                await pipe.CompleteAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            // HTTP 200 уже получен. В том числе учитываем обрыв или отмену до первой порции.
            lease.Commit(Method);
        }
    }

    private static async Task<bool> StartsWithObjectAsync(PipeReader pipe, CancellationToken ct)
    {
        while (true)
        {
            var read = await pipe.ReadAsync(ct).ConfigureAwait(false);
            var reader = new SequenceReader<byte>(read.Buffer);
            reader.AdvancePastAny(" \t\r\n"u8);
            var found = reader.TryPeek(out var first);
            pipe.AdvanceTo(reader.Position);
            if (found)
            {
                return first == (byte)'{';
            }
            if (read.IsCompleted)
            {
                throw new JsonException("Пустой ответ потокового чата YouTube.");
            }
        }
    }
}
