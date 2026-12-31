using KeepShell.Views;
using PoproshaykaBot.Wpf.ViewModels.Tiles;
using PoproshaykaBot.Wpf.ViewModels.Tiles.Chat;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PoproshaykaBot.Wpf.Views.Tiles;

public partial class MultiplatformChatTileView : UserControl, IView<MultiplatformChatTileViewModel>
{
    private MultiplatformChatTileViewModel? _viewModel;
    private ScrollViewer? _scrollViewer;
    private ChatFeedItemViewModel? _scrollAnchor;
    private bool _programmaticScroll;

    public MultiplatformChatTileView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _scrollViewer ??= FindScrollViewer(FeedListBox);
        ThemeManager.Changed += OnThemeChanged;

        if (_viewModel is not null)
        {
            _viewModel.IsDarkTheme = ThemeManager.Current?.IsDark == true;
            AttachViewModelEvents();

            if (_viewModel.IsPinnedToBottom)
            {
                ScrollToBottom();
            }
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ThemeManager.Changed -= OnThemeChanged;
        DetachViewModelEvents();
    }

    private void OnThemeChanged(object? sender, ThemeDefinition theme)
    {
        if (_viewModel is not null)
        {
            _viewModel.IsDarkTheme = theme.IsDark;
        }
    }

    private void OnMessageSearchVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && IsLoaded)
        {
            MessageSearchBox.Focus();
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        DetachViewModelEvents();
        _viewModel = DataContext as MultiplatformChatTileViewModel;
        _scrollAnchor = null;
        AttachViewModelEvents();
    }

    private void AttachViewModelEvents()
    {
        DetachViewModelEvents();
        if (_viewModel is { } viewModel)
        {
            viewModel.ScrollToBottomRequested += OnScrollToBottomRequested;
            viewModel.FeedRefreshed += OnFeedRefreshed;
        }
    }

    private void DetachViewModelEvents()
    {
        if (_viewModel is { } viewModel)
        {
            viewModel.ScrollToBottomRequested -= OnScrollToBottomRequested;
            viewModel.FeedRefreshed -= OnFeedRefreshed;
        }
    }

    private void OnFeedRefreshed(object? sender, EventArgs e)
    {
        if (_viewModel is not { IsPinnedToBottom: false } || _scrollViewer is null || _scrollAnchor is null)
        {
            return;
        }

        var index = FeedListBox.Items.IndexOf(_scrollAnchor);
        if (index >= 0 && index != (int)_scrollViewer.VerticalOffset)
        {
            _scrollViewer.ScrollToVerticalOffset(index);
        }
    }

    private void OnScrollToBottomRequested(object? sender, EventArgs e)
    {
        ScrollToBottom();
    }

    private void ScrollToBottom()
    {
        _scrollAnchor = null;
        _scrollViewer ??= FindScrollViewer(FeedListBox);

        if (_scrollViewer is null)
        {
            return;
        }

        _programmaticScroll = true;
        try
        {
            _scrollViewer.ScrollToEnd();
        }
        finally
        {
            _programmaticScroll = false;
        }
    }

    private void OnFeedScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        _scrollViewer ??= FindScrollViewer(FeedListBox);

        if (_scrollViewer is null)
        {
            return;
        }

        // После переноса текста или первого замера длинных строк влезает меньше сообщений.
        // При прокрутке читателем вверх уменьшается и само смещение.
        var atBottom = _scrollViewer.ScrollableHeight - _scrollViewer.VerticalOffset < 1;
        var fewerRowsFit = e.ViewportHeightChange < 0 && e.VerticalChange >= 0;
        if (_viewModel.IsPinnedToBottom && !atBottom && (e.ExtentHeightChange > 0 || fewerRowsFit))
        {
            ScrollToBottom();
            return;
        }

        if (_programmaticScroll)
        {
            return;
        }

        _viewModel.UpdateScrollPosition(atBottom);
        var firstVisible = (int)_scrollViewer.VerticalOffset;
        _scrollAnchor = !atBottom && firstVisible < FeedListBox.Items.Count
            ? FeedListBox.Items[firstVisible] as ChatFeedItemViewModel
            : null;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer viewer)
        {
            return viewer;
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            if (FindScrollViewer(VisualTreeHelper.GetChild(root, i)) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
