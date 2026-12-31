using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using System.Net.WebSockets;
using System.Text;

namespace PoproshaykaBot.Core.Tests.Twitch.EventSub;

internal sealed class FakeEventSubEndpoint : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<WebSocket> _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<WebSocketCloseStatus?> _closedByClient = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private FakeEventSubEndpoint(WebApplication app)
    {
        _app = app;
    }

    public static async Task<FakeEventSubEndpoint> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        var endpoint = new FakeEventSubEndpoint(app);
        app.UseWebSockets();
        app.Run(endpoint.AcceptAsync);
        try
        {
            await app.StartAsync();
            return endpoint;
        }
        catch
        {
            await endpoint.DisposeAsync();
            throw;
        }
    }

    public Uri Uri => new UriBuilder(_app.Urls.Single()) { Scheme = "ws", Path = "/eventsub/" }.Uri;

    public Task<WebSocket> Connected => _connected.Task;

    public Task<WebSocketCloseStatus?> ClosedByClient => _closedByClient.Task;

    public async Task SendAsync(string json)
    {
        var socket = await _connected.Task;
        await socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);
    }

    public async Task CloseFromServerAsync()
    {
        var socket = await _connected.Task;
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "server close", CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        try
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
        finally
        {
            _cts.Dispose();
        }
    }

    private async Task AcceptAsync(HttpContext context)
    {
        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            _connected.TrySetResult(socket);

            var buffer = new byte[8 * 1024];

            while (socket.State == WebSocketState.Open && !_cts.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(buffer, _cts.Token);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    _closedByClient.TrySetResult(result.CloseStatus);
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
        }
        finally
        {
            _connected.TrySetCanceled();
            _closedByClient.TrySetResult(null);
        }
    }
}
