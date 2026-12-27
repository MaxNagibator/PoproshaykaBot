using PoproshaykaBot.Core.YouTube.Quota;

namespace PoproshaykaBot.Core.YouTube.Client;

internal static class YouTubeApiRead
{
    internal static async Task<string> GetStringAsync(
        HttpClient client, string uri, string method, YouTubeQuotaLease lease, CancellationToken cancellationToken)
    {
        // ResponseHeadersRead позволяет учесть статус и квоту, даже если чтение тела оборвётся.
        // Сохраняем исходный таймаут HttpClient на весь запрос, включая получение тела.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(client.Timeout);
        try
        {
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            await EnsureSuccessAsync(response, method, lease, cancellationToken, timeout.Token).ConfigureAwait(false);
            lease.Commit(method);
            return await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw YouTubeErrorClassifier.FromTransportException(ex, method);
        }
    }

    internal static async Task EnsureSuccessAsync(
        HttpResponseMessage response, string method, YouTubeQuotaLease lease, CancellationToken caller, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        string? body;
        try
        {
            body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            body = null;
        }
        var error = YouTubeErrorClassifier.FromHttpResponse(response.StatusCode, body, method, response.Headers.RetryAfter);
        lease.Commit(method, error.Kind);
        caller.ThrowIfCancellationRequested();
        throw error;
    }
}
