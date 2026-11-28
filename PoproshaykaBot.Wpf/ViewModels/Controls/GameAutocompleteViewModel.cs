using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PoproshaykaBot.Core.Broadcast.Profiles;
using PoproshaykaBot.Wpf.Bootstrap;
using System.Collections.ObjectModel;

namespace PoproshaykaBot.Wpf.ViewModels.Controls;

public sealed partial class GameAutocompleteViewModel : ObservableObject, IDisposable
{
    private const int MinQueryLength = 2;

    private readonly IGameCategoryResolver _resolver;
    private readonly IUiTimer _debounce;
    private readonly ILogger<GameAutocompleteViewModel>? _logger;
    private CancellationTokenSource? _cts;
    private bool _suppress;

    [ObservableProperty]
    private string _query = string.Empty;

    [ObservableProperty]
    private bool _isSuggestionsOpen;

    [ObservableProperty]
    private GameSuggestion? _selected;

    public GameAutocompleteViewModel(
        IGameCategoryResolver resolver,
        IUiDispatcher uiDispatcher,
        ILogger<GameAutocompleteViewModel>? logger = null)
    {
        _resolver = resolver;
        _debounce = uiDispatcher.CreateTimer(TimeSpan.FromMilliseconds(300), OnDebounceTick);
        _logger = logger;
    }

    public ObservableCollection<GameSuggestion> Suggestions { get; } = [];

    public void SetSelected(string gameId, string gameName)
    {
        _suppress = true;
        _debounce.Stop();
        CancelPendingSearch();
        Selected = string.IsNullOrEmpty(gameId) ? null : new GameSuggestion(gameId, gameName, string.Empty);
        Query = gameName ?? string.Empty;
        Suggestions.Clear();
        IsSuggestionsOpen = false;
        _suppress = false;
    }

    public void Dispose()
    {
        _debounce.Stop();
        CancelPendingSearch();
    }

    partial void OnQueryChanged(string value)
    {
        if (_suppress)
        {
            return;
        }

        Selected = null;
        _debounce.Stop();

        if ((value ?? string.Empty).Trim().Length < MinQueryLength)
        {
            CancelPendingSearch();
            Suggestions.Clear();
            IsSuggestionsOpen = false;
            return;
        }

        _debounce.Start();
    }

    private void OnDebounceTick()
    {
        _debounce.Stop();
        _ = SearchAsync();
    }

    private async Task SearchAsync()
    {
        var query = Query.Trim();

        if (query.Length < MinQueryLength)
        {
            Suggestions.Clear();
            IsSuggestionsOpen = false;
            await CancelAndDisposeAsync(Interlocked.Exchange(ref _cts, null));
            return;
        }

        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var previous = Interlocked.Exchange(ref _cts, cts);

        try
        {
            await CancelAndDisposeAsync(previous);

            var results = await _resolver.SearchAsync(query, token);

            if (token.IsCancellationRequested || Query.Trim().Length < MinQueryLength)
            {
                return;
            }

            Suggestions.Clear();

            foreach (var suggestion in results)
            {
                Suggestions.Add(suggestion);
            }

            IsSuggestionsOpen = Suggestions.Count > 0;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger?.GameAutocompleteSearchFailed(ex);
            Suggestions.Clear();
            IsSuggestionsOpen = false;
        }
    }

    private void CancelPendingSearch()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        cts?.Cancel();
        cts?.Dispose();
    }

    private static async Task CancelAndDisposeAsync(CancellationTokenSource? cts)
    {
        if (cts is not null)
        {
            using (cts)
            {
                await cts.CancelAsync();
            }
        }
    }

    [RelayCommand]
    private void Choose(GameSuggestion? suggestion)
    {
        if (suggestion is null)
        {
            return;
        }

        _suppress = true;
        _debounce.Stop();
        CancelPendingSearch();
        Selected = suggestion;
        Query = suggestion.Name;
        Suggestions.Clear();
        IsSuggestionsOpen = false;
        _suppress = false;
    }
}
