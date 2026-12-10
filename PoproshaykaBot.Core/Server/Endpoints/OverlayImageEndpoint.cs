using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using PoproshaykaBot.Core.Chat;

namespace PoproshaykaBot.Core.Server.Endpoints;

internal sealed class OverlayImageEndpoint(OverlayImageStore store) : IEndpointMapper
{
    public void Map(IEndpointRouteBuilder endpoints) => endpoints.MapGet("/api/overlay-images/{id}", (string id, HttpContext context) =>
    {
        if (store.Find(id) is not { } path) return Results.NotFound();
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
        return Results.File(path, "image/png");
    });
}
