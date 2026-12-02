using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PoproshaykaBot.Core.Chat;
using PoproshaykaBot.Core.Platforms;
using PoproshaykaBot.Wpf.ViewModels.Tiles.Chat;

namespace PoproshaykaBot.Wpf.ViewModels.Tiles;

public sealed partial class MultiplatformChatTileViewModel
{
    private HashSet<PlatformUserKey>? _historyAuthors;

    [ObservableProperty]
    private bool _isSearchPanelOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveSearch), nameof(FeedEmptyHeading))]
    [NotifyCanExecuteChangedFor(nameof(ClearFeedSearchCommand))]
    private string _messageSearch = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveSearch), nameof(FeedEmptyHeading))]
    [NotifyCanExecuteChangedFor(nameof(ClearFeedSearchCommand))]
    private string _authorSearch = string.Empty;

    public bool IsAuthorHistory => _historyAuthors is not null;

    public bool HasActiveSearch => IsAuthorHistory || CanClearFeedSearch;

    public bool CanClearFeedSearch => !string.IsNullOrWhiteSpace(MessageSearch) || GetAuthorSearch().Length > 0;

    public string FeedEmptyHeading => CanClearFeedSearch ? "Совпадений нет" : "Сообщений пока нет";

    internal void OpenAuthorHistory(IEnumerable<PlatformUserKey> authors)
    {
        _historyAuthors = authors.ToHashSet();
        OnPropertyChanged(nameof(IsAuthorHistory));
        OnPropertyChanged(nameof(HasActiveSearch));
        IsSearchPanelOpen = true;
        ApplyFeedSearch();
    }

    [RelayCommand]
    private void ToggleSearchPanel()
    {
        IsSearchPanelOpen = !IsSearchPanelOpen;
        if (!IsSearchPanelOpen)
        {
            ClearFeedSearch();
        }
    }

    [RelayCommand(CanExecute = nameof(CanClearFeedSearch))]
    private void ClearFeedSearch()
    {
        MessageSearch = string.Empty;
        AuthorSearch = string.Empty;
    }

    partial void OnMessageSearchChanged(string value) => ApplyFeedSearch();

    partial void OnAuthorSearchChanged(string value) => ApplyFeedSearch();

    private void ApplyFeedSearch()
    {
        RebuildVisibleItems();
        ScrollToBottom();
    }

    private List<ChatFeedItemViewModel> FindSearchResults()
    {
        var showHistory = _chatSettingsProvider?.GetCurrent().ShowHistoryInApp == true;
        var history = showHistory ? _chatHistory.GetActiveChannelHistory() : _chatHistory.GetActiveHistory();
        var platform = SelectedPlatformFilter?.Platform;
        var text = MessageSearch.Trim();
        var author = GetAuthorSearch();
        var retainedRows = new Dictionary<ChatFeedMessageKey, ChatFeedMessageItemViewModel>();
        foreach (var existing in Items.Concat(_allItems).OfType<ChatFeedMessageItemViewModel>())
        {
            retainedRows.TryAdd(existing.Key, existing);
        }

        return history.Where(entry => (platform is null || entry.Platform == platform)
                && (showHistory || !entry.IsHistorical)
                && MatchesFixedAuthors(entry)
                && MatchesSearch(entry.Message, entry.DisplayName, entry.UserId, text, author)
                && ShouldDisplayEntry(entry))
            .TakeLast(MaxFeedItems)
            .Select(entry =>
            {
                if (!retainedRows.TryGetValue(ChatFeedMessageItemViewModel.CreateKey(entry), out var retained))
                {
                    return (ChatFeedItemViewModel)CreateMessageItem(entry);
                }

                if (!string.Equals(retained.MessageText, entry.Message, StringComparison.Ordinal))
                {
                    retained.MessageText = entry.Message;
                    ApplyMessageImage(retained);
                }

                return retained;
            })
            .ToList();
    }

    private bool MatchesCurrentSearch(ChatMessageData entry) =>
        (SelectedPlatformFilter?.Platform is not { } platform || entry.Platform == platform)
        && MatchesFixedAuthors(entry)
        && MatchesSearch(entry.Message, entry.DisplayName, entry.UserId, MessageSearch.Trim(), GetAuthorSearch());

    private bool MatchesFixedAuthors(ChatMessageData entry) =>
        _historyAuthors is null || _historyAuthors.Contains(new(entry.Platform, entry.UserId));

    private string GetAuthorSearch() => AuthorSearch.Trim().TrimStart('@');

    private static bool MatchesSearch(string message, string displayName, string userId, string text, string author) =>
        message.Contains(text, StringComparison.OrdinalIgnoreCase)
        && (displayName.Contains(author, StringComparison.OrdinalIgnoreCase)
            || userId.Equals(author, StringComparison.Ordinal));
}
