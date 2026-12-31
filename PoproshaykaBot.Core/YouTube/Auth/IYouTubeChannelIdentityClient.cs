namespace PoproshaykaBot.Core.YouTube.Auth;

using PoproshaykaBot.Core.Platforms.Auth;

public sealed record YouTubeChannelIdentity(
    string ChannelId,
    string ChannelTitle);

public interface IYouTubeChannelIdentityClient
{
    Task<YouTubeChannelIdentity> GetOwnChannelAsync(string accessToken, PlatformAuthRole role = PlatformAuthRole.None, CancellationToken ct = default);

    Task<YouTubeChannelIdentity?> ResolveChannelByHandleAsync(
        string handle,
        string accessToken,
        CancellationToken ct = default) => Task.FromResult<YouTubeChannelIdentity?>(null);
}
