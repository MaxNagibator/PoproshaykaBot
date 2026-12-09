using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Streaming;
using PoproshaykaBot.Wpf.Infrastructure;
using System.Globalization;

namespace PoproshaykaBot.Wpf.Infrastructure.Platforms;

public sealed record PlatformViewerBreakdown(
    StreamingPlatform Platform,
    string DisplayName,
    int ViewerCount);

public sealed record LiveViewersSummary(
    int OnlineCount,
    int TotalViewers,
    IReadOnlyList<PlatformViewerBreakdown> LivePlatforms);

internal static class LiveStreamSummaryCalculator
{
    public static LiveViewersSummary Compute(
        IChatPlatformRegistry platformRegistry,
        IReadOnlyDictionary<StreamingPlatform, IPlatformChannelMonitor> monitors,
        ChannelCatalogStore? catalogStore)
    {
        var livePlatforms = new List<PlatformViewerBreakdown>();
        var totalViewers = 0;

        foreach (var platform in platformRegistry.All)
        {
            if (!platform.IsEnabled)
            {
                continue;
            }

            var active = platform.UsesChannelCatalog ? catalogStore?.GetActiveChannel(platform.Id) : null;
            monitors.TryGetValue(platform.Id, out var monitor);
            var monitoring = active is not null && monitor is not null
                ? monitor.GetSnapshot(active.Key)
                : null;
            var status = monitoring is { Status: not StreamStatus.Unknown }
                ? monitoring.Status
                : platform.StreamStatus.CurrentStatus;

            if (status != StreamStatus.Online)
            {
                continue;
            }

            var liveInfo = ResolveLiveStreamInfo(platform.StreamStatus.CurrentStream, monitoring?.Stream);
            var viewers = liveInfo is null ? 0 : Math.Max(0, liveInfo.ViewerCount);
            totalViewers += viewers;
            livePlatforms.Add(new(platform.Id, platform.DisplayName, viewers));
        }

        return new(livePlatforms.Count, totalViewers, livePlatforms);
    }

    public static StreamInfo? ResolveLiveStreamInfo(StreamInfo? platformStream, StreamInfo? monitoredStream)
    {
        if (platformStream is { IsBare: false })
        {
            return platformStream;
        }

        return monitoredStream is { IsBare: false } ? monitoredStream : null;
    }

    public static string? FormatCompactViewerCount(int count)
    {
        if (count <= 0)
        {
            return null;
        }

        if (count < 1000)
        {
            return count.ToString(CultureInfo.InvariantCulture);
        }

        if (count < 10_000)
        {
            var tenths = (count + 50) / 100;
            if (tenths >= 100)
            {
                return "10k";
            }

            return tenths % 10 == 0
                ? $"{tenths / 10}k"
                : $"{tenths / 10}.{tenths % 10}k";
        }

        if (count < 1_000_000)
        {
            var thousands = (count + 500) / 1000;
            return thousands >= 1000 ? "1M" : $"{thousands}k";
        }

        var millionsTenths = (count + 50_000) / 100_000;
        return millionsTenths % 10 == 0
            ? $"{millionsTenths / 10}M"
            : $"{millionsTenths / 10}.{millionsTenths % 10}M";
    }

    public static string FormatBreakdownTooltip(
        int onlineCount,
        int totalViewers,
        IReadOnlyList<(string DisplayName, int ViewerCount)> livePlatforms)
    {
        if (onlineCount <= 0)
        {
            return string.Empty;
        }

        var header = totalViewers > 0
            ? $"Зрители в эфире: {totalViewers.ToString("N0", UiCulture.Russian)}"
            : $"В эфире: {onlineCount}";

        if (livePlatforms.Count == 0)
        {
            return header;
        }

        var lines = new List<string>(livePlatforms.Count + 1) { header };
        foreach (var (displayName, viewers) in livePlatforms)
        {
            var countText = viewers > 0
                ? $"{viewers.ToString("N0", UiCulture.Russian)} зр."
                : "в эфире";
            lines.Add($"{displayName}: {countText}");
        }

        return string.Join("\n", lines);
    }
}
