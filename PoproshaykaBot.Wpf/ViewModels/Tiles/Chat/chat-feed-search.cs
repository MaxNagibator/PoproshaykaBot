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
    [NotifyPropertyChangedFor(nameof(HasActiveSearch), nameof(HasOpenThread), nameof(FeedEmptyHeading))]
    private ChatFeedMessageKey? _openThread;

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

    public bool HasActiveSearch => IsAuthorHistory || CanClearFeedSearch || HasOpenThread;

    public bool HasOpenThread => OpenThread.HasValue;

    public bool CanClearFeedSearch => !string.IsNullOrWhiteSpace(MessageSearch) || GetAuthorSearch().Length > 0;

    public string FeedEmptyHeading => CanClearFeedSearch || HasOpenThread ? "Совпадений нет" : "Сообщений пока нет";

    [RelayCommand]
    private void ShowThread(ChatFeedMessageItemViewModel? message)
    {
        if (message is { Platform: StreamingPlatform.Twitch })
        {
            OpenThread = message.Key with { MessageId = message.ReplyContext?.ThreadMessageId ?? message.Key.MessageId };
        }
    }

    [RelayCommand]
    private void CloseThread() => OpenThread = null;

    partial void OnOpenThreadChanged(ChatFeedMessageKey? value) => ApplyFeedSearch();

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
                && MatchesThread(entry)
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
                    UpdateMessageItem(retained, entry);
                }

                return retained;
            })
            .ToList();
    }

    private bool MatchesCurrentSearch(ChatMessageData entry) =>
        (SelectedPlatformFilter?.Platform is not { } platform || entry.Platform == platform)
        && MatchesFixedAuthors(entry)
        && MatchesThread(entry)
        && MatchesSearch(entry.Message, entry.DisplayName, entry.UserId, MessageSearch.Trim(), GetAuthorSearch());

    private bool MatchesFixedAuthors(ChatMessageData entry) =>
        _historyAuthors is null || _historyAuthors.Contains(new(entry.Platform, entry.UserId));

    private bool MatchesThread(ChatMessageData entry) => OpenThread is not { } thread
        || entry.Platform == thread.Platform && entry.ChannelId == thread.ChannelId
        && (entry.MessageId == thread.MessageId || entry.Reply?.ThreadMessageId == thread.MessageId);

    private string GetAuthorSearch() => AuthorSearch.Trim().TrimStart('@');

    private static bool MatchesSearch(string message, string displayName, string userId, string text, string author) =>
        message.Contains(text, StringComparison.OrdinalIgnoreCase)
        && (displayName.Contains(author, StringComparison.OrdinalIgnoreCase)
            || userId.Equals(author, StringComparison.Ordinal));
}
