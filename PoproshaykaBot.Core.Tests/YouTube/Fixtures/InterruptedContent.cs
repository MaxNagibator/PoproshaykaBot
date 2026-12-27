using System.Net;

namespace PoproshaykaBot.Core.Tests.YouTube.Fixtures;

internal sealed class InterruptedContent : HttpContent
{
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        Task.FromException(new IOException("Соединение оборвалось после заголовков ответа"));

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}
