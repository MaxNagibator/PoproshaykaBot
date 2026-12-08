using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Streaming;

namespace PoproshaykaBot.Wpf.ViewModels.Settings;

internal sealed class ChannelCatalogDraft
{
    private readonly List<ChannelCatalogItemViewModel> _allChannels = [];
    private readonly HashSet<ChannelKey> _removedChannels = [];
    private readonly Dictionary<StreamingPlatform, ChannelSwitchMode> _switchModes = [];
    private readonly Dictionary<StreamingPlatform, ChannelSwitchMode> _initialSwitchModes = [];
    private readonly Dictionary<StreamingPlatform, string?> _initialActiveChannels = [];
    private readonly Dictionary<StreamingPlatform, string?> _draftActiveChannels = [];
    private readonly Dictionary<StreamingPlatform, string?> _initialPreselectedNext = [];
    private readonly Dictionary<StreamingPlatform, string?> _draftPreselectedNext = [];

    public IReadOnlyList<ChannelCatalogItemViewModel> Channels => _allChannels;

    public ChannelSwitchMode GetSwitchMode(StreamingPlatform platform) =>
        _switchModes.GetValueOrDefault(platform, ChannelSwitchMode.Manual);

    public string? GetActiveChannelId(StreamingPlatform platform) => _draftActiveChannels.GetValueOrDefault(platform);

    public string? GetPreselectedNextId(StreamingPlatform platform) => _draftPreselectedNext.GetValueOrDefault(platform);

    public void SetSwitchMode(StreamingPlatform platform, ChannelSwitchMode mode) => _switchModes[platform] = mode;

    public void SetPreselectedNext(StreamingPlatform platform, string? channelId) => _draftPreselectedNext[platform] = channelId;

    public bool TrySyncActiveChannel(StreamingPlatform platform, string? activeId)
    {
        if (GetActiveChannelId(platform) != _initialActiveChannels.GetValueOrDefault(platform))
        {
            return false;
        }

        _initialActiveChannels[platform] = _draftActiveChannels[platform] = activeId;
        return true;
    }

    public void Clear()
    {
        _allChannels.Clear();
        ClearBaseline();
    }

    public void Load(ChannelsSettings settings, Func<ChannelCatalogEntry, bool, ChannelCatalogItemViewModel> createItem,
        Action<ChannelCatalogItemViewModel> onLoaded)
    {
        ReadRouting(settings);
        foreach (var entry in settings.Channels.Where(static c => c.IsConfigured))
        {
            var isActive = string.Equals(GetActiveChannelId(entry.Platform), entry.ChannelId, StringComparison.Ordinal);
            var item = createItem(entry, isActive);
            _allChannels.Add(item);
            onLoaded(item);
        }
    }

    public bool BeginAddChannel(ChannelKey key)
    {
        var isFirst = !_allChannels.Any(channel => channel.Platform == key.Platform);
        if (isFirst)
        {
            _draftActiveChannels[key.Platform] = key.ChannelId;
        }

        return isFirst;
    }

    public void Add(ChannelCatalogEntry entry, ChannelCatalogItemViewModel item)
    {
        _removedChannels.Remove(entry.Key);
        _allChannels.Add(item);
    }

    public void SetActive(ChannelCatalogItemViewModel item, bool alreadySaved)
    {
        if (alreadySaved)
        {
            _initialActiveChannels[item.Platform] = item.ChannelId;
        }

        _draftActiveChannels[item.Platform] = item.ChannelId;
        ClearPreselection(item);

        foreach (var candidate in _allChannels.Where(c => c.Platform == item.Platform))
        {
            candidate.IsActive = ReferenceEquals(candidate, item);
        }
    }

    public void AcceptRemoval(ChannelKey key, PlatformChannelRoutingSettings? routing)
    {
        var platform = key.Platform;
        _allChannels.RemoveAll(item => item.Platform == platform && item.ChannelId == key.ChannelId);
        _removedChannels.Remove(key);

        _initialActiveChannels[platform] = _draftActiveChannels[platform] = routing?.ActiveChannelId;
        var next = GetPreselectedNextId(platform);
        if (next == key.ChannelId || next == _initialPreselectedNext.GetValueOrDefault(platform))
        {
            _draftPreselectedNext[platform] = routing?.PreselectedNextChannelId;
        }

        _initialPreselectedNext[platform] = routing?.PreselectedNextChannelId;
        foreach (var item in _allChannels.Where(item => item.Platform == platform))
        {
            item.IsActive = item.ChannelId == routing?.ActiveChannelId;
        }
    }

    public void Remove(ChannelCatalogItemViewModel item, bool wasActive, ChannelCatalogItemViewModel? replacement)
    {
        _allChannels.Remove(item);
        if (!item.IsNew)
        {
            _removedChannels.Add(new(item.Platform, item.ChannelId));
        }

        ClearPreselection(item);
        if (wasActive)
        {
            _draftActiveChannels[item.Platform] = replacement?.ChannelId;
            if (replacement is not null)
            {
                replacement.IsActive = true;
            }
        }
    }

    private void ClearPreselection(ChannelCatalogItemViewModel item)
    {
        if (GetPreselectedNextId(item.Platform) == item.ChannelId)
        {
            _draftPreselectedNext[item.Platform] = null;
        }
    }

    public void ApplyTo(ChannelsSettings target, bool applyActive)
    {
        ArgumentNullException.ThrowIfNull(target);

        var channels = target.Channels.ToDictionary(static entry => entry.Key);
        foreach (var item in _allChannels)
        {
            var key = new ChannelKey(item.Platform, item.ChannelId);
            if (channels.TryGetValue(key, out var current) && current.IsConfigured)
            {
                item.ApplyEditsTo(current);
            }
            else if (item.IsNew)
            {
                var entry = item.ToEntry(includePendingRoles: false);
                entry.KnownAliases = [.. entry.KnownAliases.Union(current?.KnownAliases ?? [], StringComparer.OrdinalIgnoreCase)];
                channels[key] = entry;
            }
        }

        target.Channels = channels.Values.Where(entry => !entry.IsConfigured || !_removedChannels.Contains(entry.Key)).ToList();

        var existingPlatforms = target.Platforms.ToDictionary(static p => p.Platform);
        var editedModes = _switchModes
            .Where(draft => draft.Value != _initialSwitchModes.GetValueOrDefault(draft.Key, ChannelSwitchMode.Manual))
            .Select(static draft => draft.Key)
            .ToHashSet();
        var editedPlatforms = editedModes
            .Union(_draftActiveChannels.Where(draft => draft.Value != _initialActiveChannels.GetValueOrDefault(draft.Key))
                .Select(static draft => draft.Key))
            .Union(_draftPreselectedNext.Where(draft => draft.Value != _initialPreselectedNext.GetValueOrDefault(draft.Key))
                .Select(static draft => draft.Key))
            .Union(_removedChannels.Select(static channel => channel.Platform));

        foreach (var platform in editedPlatforms)
        {
            existingPlatforms.TryGetValue(platform, out var livePlatform);
            var mode = editedModes.Contains(platform)
                ? _switchModes[platform]
                : livePlatform?.SwitchMode ?? ChannelSwitchMode.Manual;
            var initialActive = _initialActiveChannels.GetValueOrDefault(platform);
            var draftActive = _draftActiveChannels.GetValueOrDefault(platform);
            var activeChangedInDraft = !string.Equals(initialActive, draftActive, StringComparison.Ordinal);

            var finalActive = activeChangedInDraft && applyActive
                ? draftActive
                : livePlatform?.ActiveChannelId;

            if (!string.IsNullOrWhiteSpace(finalActive)
                && !target.Channels.Any(c => c.Platform == platform && c.IsConfigured && c.ChannelId == finalActive))
            {
                var replacement = target.Channels.FirstOrDefault(c => c.Platform == platform && c.IsConfigured);
                if (!applyActive && replacement is not null)
                {
                    throw new InvalidOperationException("Активный канал изменился во время сохранения. Повторите сохранение.");
                }

                finalActive = replacement?.ChannelId;
            }

            var initialNext = _initialPreselectedNext.GetValueOrDefault(platform);
            var draftNext = _draftPreselectedNext.GetValueOrDefault(platform);
            var nextChangedInDraft = !string.Equals(initialNext, draftNext, StringComparison.Ordinal);
            var finalNext = nextChangedInDraft
                ? draftNext
                : (livePlatform is not null ? livePlatform.PreselectedNextChannelId : draftNext);

            if (!string.IsNullOrWhiteSpace(finalNext)
                && !target.Channels.Any(c => c.Platform == platform && c.IsConfigured && c.ChannelId == finalNext))
            {
                finalNext = null;
            }

            existingPlatforms[platform] = new()
            {
                Platform = platform,
                ActiveChannelId = finalActive,
                SwitchMode = mode,
                PreselectedNextChannelId = finalNext,
            };
        }

        target.Platforms = [.. existingPlatforms.Values];
    }

    public IReadOnlyList<ChannelCatalogEntry> GetPendingActiveChanges(ChannelsSettings target)
    {
        var editedPlatforms = _draftActiveChannels
            .Where(draft => draft.Value != _initialActiveChannels.GetValueOrDefault(draft.Key))
            .Select(static draft => draft.Key)
            .Union(_removedChannels.Select(static key => key.Platform))
            .ToArray();
        var activeBefore = editedPlatforms.ToDictionary(platform => platform, platform => GetActiveEntry(target, platform)?.Key);
        ApplyTo(target, applyActive: true);

        var changes = new List<ChannelCatalogEntry>();
        foreach (var platform in editedPlatforms)
        {
            if (GetActiveEntry(target, platform) is { } activeAfter && activeAfter.Key != activeBefore[platform])
            {
                changes.Add(activeAfter);
            }
        }

        return changes;
    }

    private static ChannelCatalogEntry? GetActiveEntry(ChannelsSettings settings, StreamingPlatform platform)
    {
        var activeId = settings.Platforms.FirstOrDefault(routing => routing.Platform == platform)?.ActiveChannelId;
        var entries = settings.Channels.Where(entry => entry.Platform == platform && entry.IsConfigured);
        return entries.FirstOrDefault(entry => entry.ChannelId == activeId) ?? entries.FirstOrDefault();
    }

    public void AcceptSavedCatalog(ChannelsSettings saved)
    {
        ClearBaseline();
        ReadRouting(saved);

        foreach (var item in _allChannels)
        {
            item.AcceptEdits();
            item.IsActive = GetActiveEntry(saved, item.Platform)?.ChannelId == item.ChannelId;
        }
    }

    private void ClearBaseline()
    {
        _removedChannels.Clear();
        _initialSwitchModes.Clear();
        _initialActiveChannels.Clear();
        _draftActiveChannels.Clear();
        _initialPreselectedNext.Clear();
        _draftPreselectedNext.Clear();
        _switchModes.Clear();
    }

    private void ReadRouting(ChannelsSettings settings)
    {
        foreach (var routing in settings.Platforms)
        {
            _initialActiveChannels[routing.Platform] = _draftActiveChannels[routing.Platform] = routing.ActiveChannelId;
            _initialPreselectedNext[routing.Platform] = _draftPreselectedNext[routing.Platform] = routing.PreselectedNextChannelId;
            _initialSwitchModes[routing.Platform] = _switchModes[routing.Platform] = routing.SwitchMode;
        }
    }
}
