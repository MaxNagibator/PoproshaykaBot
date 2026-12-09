using System.Collections.ObjectModel;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Obs;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Wpf.Infrastructure;

namespace PoproshaykaBot.Wpf.ViewModels.Settings;

internal sealed class ChannelCatalogObsOutputs(
    ChannelCatalogDraft draft,
    ObsIntegrationService? obsIntegration,
    ObsIntegrationStore? obsIntegrationStore,
    ILogger<ChannelCatalogSettingsSectionViewModel>? logger)
{
    private int _refreshGeneration;

    public ObservableCollection<string> AvailableObsOutputs { get; } = [ObsOutputNames.PrimaryStreamDisplayName];

    public void InvalidateRefresh() => _refreshGeneration++;

    public void Load()
    {
        InvalidateRefresh();
        RefreshAvailableObsOutputs([]);
        if (obsIntegration is { IsConnected: true })
        {
            _ = UiAsync.RunGuardedAsync(RefreshObsOutputsAsync, exception => logger?.LogDebug(exception, "Не удалось обновить список выходов OBS"));
        }
    }

    public async Task RefreshObsOutputsAsync()
    {
        if (obsIntegration is null || obsIntegrationStore is null)
        {
            return;
        }

        try
        {
            var refresh = ++_refreshGeneration;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var outputs = await obsIntegration
                .ListSecondaryOutputNamesAsync(obsIntegrationStore.Load(), connectIfNeeded: false, cts.Token)
                .ConfigureAwait(true);
            if (refresh == _refreshGeneration)
            {
                RefreshAvailableObsOutputs(outputs);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            logger?.LogDebug(exception, "Не удалось загрузить выходы OBS");
        }
    }

    private void RefreshAvailableObsOutputs(IReadOnlyList<string> discoveredOutputs)
    {
        var items = new List<string> { ObsOutputNames.PrimaryStreamDisplayName };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ObsOutputNames.PrimaryStreamDisplayName };

        void AddIfNew(string? candidate)
        {
            var normalized = ObsOutputNames.NormalizeBinding(candidate);
            if (normalized is null || ObsOutputNames.IsPrimaryStreamAlias(normalized))
            {
                return;
            }

            if (seen.Add(normalized))
            {
                items.Add(normalized);
            }
        }

        foreach (var output in discoveredOutputs)
        {
            AddIfNew(output);
        }

        foreach (var channel in draft.Channels)
        {
            AddIfNew(channel.ObsOutputName);
        }

        AvailableObsOutputs.Clear();
        foreach (var item in items)
        {
            AvailableObsOutputs.Add(item);
        }
    }

    public void RefreshObsOutputDuplicateWarnings(StreamingPlatform platform)
    {
        var platformChannels = draft.Channels.Where(channel => channel.Platform == platform).ToArray();
        foreach (var channel in platformChannels)
        {
            var duplicate = platformChannels.FirstOrDefault(other =>
                !ReferenceEquals(channel, other)
                && ObsOutputNames.AreEquivalent(channel.ObsOutputName, other.ObsOutputName));
            channel.ObsOutputDuplicateWarning = duplicate is not null
                ? $"Выход OBS уже привязан к каналу «{duplicate.DisplayName}» – при старте этого выхода сработает первый канал по списку."
                : null;
        }
    }
}
