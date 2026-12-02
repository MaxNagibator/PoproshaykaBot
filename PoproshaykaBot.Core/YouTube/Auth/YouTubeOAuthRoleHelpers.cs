namespace PoproshaykaBot.Core.YouTube.Auth;

internal static class YouTubeOAuthRoleHelpers
{
    public static void ClearAccountInPlace(YouTubeAccountSettings account)
    {
        ClearCredentials(account);
        account.ChannelId = string.Empty;
        account.ChannelTitle = string.Empty;
        account.BrowserProfileName = null;
    }

    public static void ClearCredentials(YouTubeAccountSettings account)
    {
        ArgumentNullException.ThrowIfNull(account);
        account.AccessToken = string.Empty;
        account.RefreshToken = string.Empty;
        account.StoredScopes = [];
        account.AccessTokenExpiresAt = null;
        account.RefreshTokenExpiresAtUtc = null;
    }
}
