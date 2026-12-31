using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Core.Settings;
using PoproshaykaBot.Core.Statistics;
using PoproshaykaBot.Core.Users;
using PoproshaykaBot.Wpf.Infrastructure;

namespace PoproshaykaBot.Wpf.ViewModels;

internal sealed class UserStatisticsRows(IUserStatisticsRepository repository, UserAvatarProvider avatars)
{
    // Строки хранят порядок репозитория. Сортируется только копия для показа.
    private readonly List<UserStatisticsRowViewModel> _items = [];
    private UserStatisticsRowFactory? _factory;
    private UserStatisticsSliceOption? _slice;

    public IReadOnlyList<UserStatisticsRowViewModel> Items => _items;

    public int AllChannelsCount { get; private set; }

    public long? Version { get; private set; }

    public bool Refresh(
        long version,
        UserStatisticsSliceOption slice,
        RanksSettings settings,
        ChannelsSettings? channels,
        UserStatisticsRowViewModel? selected)
    {
        if (_factory is null || !_factory.Matches(settings, channels))
        {
            _factory = new(settings, channels);
            _items.Clear();
            _slice = null;
        }

        // При изменении состава группы её идентификатор может остаться прежним.
        var rankingChanged = false;
        if (Version != version || _slice is null || _slice.Id != slice.Id
            || !_slice.Slice.GroupChannels.SetEquals(slice.Slice.GroupChannels))
        {
            var aggregates = repository.QuerySlice(slice.Slice, out var allChannelsCount);
            rankingChanged = UpdateRows(aggregates, _factory);
            AllChannelsCount = allChannelsCount;
        }

        var now = DateTimeOffset.Now;
        foreach (var row in _items)
        {
            row.RefreshActivity(now, ReferenceEquals(row, selected));
        }

        avatars.Track(_items.Select(static row => row.Avatar.UserId));
        _slice = slice;
        Version = version;
        return rankingChanged;
    }

    private bool UpdateRows(IReadOnlyList<ViewerAggregateStatistics> aggregates, UserStatisticsRowFactory factory)
    {
        var rankingChanged = _items.Count == 0 || _items.Count != aggregates.Count;
        Dictionary<ViewerIdentityKey, UserStatisticsRowViewModel>? previousRows = null;
        for (var index = 0; index < aggregates.Count; index++)
        {
            var aggregate = aggregates[index];
            var atIndex = index < _items.Count ? _items[index] : null;
            if (atIndex is not null && atIndex.Aggregate.IdentityKey != aggregate.IdentityKey)
            {
                // Перенос между каналами меняет порядок обхода счётчиков даже при прежнем рейтинге.
                previousRows ??= _items.ToDictionary(static row => row.Aggregate.IdentityKey);
            }

            var row = previousRows is null ? atIndex : previousRows.GetValueOrDefault(aggregate.IdentityKey);
            if (row is null || !row.TryRefreshChannels(aggregate))
            {
                rankingChanged = true;
                var twitch = aggregate.Accounts.FirstOrDefault(static a => a.Key.Platform == StreamingPlatform.Twitch);
                var avatar = twitch is not null
                    ? avatars.For(twitch.Key.UserId, twitch.Name)
                    : new UserAvatarViewModel(string.Empty, aggregate.DisplayName);
                row = factory.Create(aggregate, avatar);
            }

            if (atIndex is null)
            {
                _items.Add(row);
            }
            else if (!ReferenceEquals(atIndex, row))
            {
                _items[index] = row;
            }
        }

        if (_items.Count > aggregates.Count)
        {
            _items.RemoveRange(aggregates.Count, _items.Count - aggregates.Count);
        }

        return rankingChanged;
    }
}
