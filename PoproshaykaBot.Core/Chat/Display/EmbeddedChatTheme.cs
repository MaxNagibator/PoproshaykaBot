using System.Globalization;

namespace PoproshaykaBot.Core.Chat.Display;

public static class EmbeddedChatTheme
{
    public const string TwitchCookieTargetUrl = "https://www.twitch.tv";
    public const string TwitchThemeCookieName = "twilight.theme";
    public const string TwitchThemeCookieDomain = ".twitch.tv";

    public const string YouTubeCookieTargetUrl = "https://www.youtube.com";
    public const string YouTubePrefCookieName = "PREF";
    public const string YouTubePrefCookieDomain = ".youtube.com";

    private const ulong YouTubeThemeMask = 0x400UL | 0x40000UL | 0x80000UL;
    private const ulong YouTubeDarkBit = 0x400UL;
    private const ulong YouTubeLightBit = 0x80000UL;

    private const string ThemeStyleScriptTemplate = """
                                                    (function () {
                                                        const scheme = '__SCHEME__';
                                                        const apply = () => {
                                                            const root = document.documentElement;
                                                            if (!root) {
                                                                return false;
                                                            }
                                                            root.style.colorScheme = scheme;
                                                            const id = 'poproshayka-chat-theme';
                                                            let style = document.getElementById(id);
                                                            if (!style) {
                                                                style = document.createElement('style');
                                                                style.id = id;
                                                                (document.head || root).appendChild(style);
                                                            }
                                                            style.textContent = `:root { color-scheme: ${scheme} !important; }`;
                                                            return true;
                                                        };
                                                        if (!apply()) {
                                                            document.addEventListener('DOMContentLoaded', apply, { once: true });
                                                        }
                                                    })();
                                                    """;

    public static string GetTwitchThemeCookieValue(bool isDarkTheme)
    {
        return isDarkTheme ? "1" : "0";
    }

    public static string UpdateYouTubePrefCookieValue(string? existingValue, bool isDarkTheme)
    {
        var segments = new List<string>();
        var hasF6 = false;

        if (!string.IsNullOrEmpty(existingValue))
        {
            foreach (var segment in existingValue.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment.StartsWith("f6=", StringComparison.Ordinal))
                {
                    if (hasF6)
                    {
                        continue;
                    }

                    hasF6 = true;
                    var rawHex = segment.AsSpan(3);
                    var current = ulong.TryParse(rawHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed)
                        ? parsed
                        : 0UL;
                    segments.Add(FormatF6Segment(current, isDarkTheme));
                }
                else
                {
                    segments.Add(segment);
                }
            }
        }

        if (!hasF6)
        {
            segments.Add(FormatF6Segment(0UL, isDarkTheme));
        }

        return string.Join('&', segments);
    }

    public static string BuildThemeStyleScript(bool isDarkTheme)
    {
        return ThemeStyleScriptTemplate.Replace("__SCHEME__", isDarkTheme ? "dark" : "light", StringComparison.Ordinal);
    }

    private static string FormatF6Segment(ulong current, bool isDarkTheme)
    {
        var updated = (current & ~YouTubeThemeMask) | (isDarkTheme ? YouTubeDarkBit : YouTubeLightBit);
        return string.Create(CultureInfo.InvariantCulture, $"f6={updated:x}");
    }
}
