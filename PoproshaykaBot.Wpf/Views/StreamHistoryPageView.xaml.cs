using KeepShell.Services.Platform;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.ViewModels;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace PoproshaykaBot.Wpf.Views;

public partial class StreamHistoryPageView : UserControl, IView<StreamHistoryPageViewModel>
{
    public static readonly DependencyProperty SegmentColumnsProperty = DependencyProperty.Register(
        nameof(SegmentColumns),
        typeof(int),
        typeof(StreamHistoryPageView),
        new PropertyMetadata(1));

    public static readonly DependencyProperty ScaledRecordCardMinWidthProperty = DependencyProperty.Register(
        nameof(ScaledRecordCardMinWidth),
        typeof(double),
        typeof(StreamHistoryPageView),
        new PropertyMetadata(RecordCardMinWidth));

    public static readonly DependencyProperty ScaledRecordsPaneMinWidthProperty = DependencyProperty.Register(
        nameof(ScaledRecordsPaneMinWidth),
        typeof(double),
        typeof(StreamHistoryPageView),
        new PropertyMetadata(RecordsPaneMinWidth));

    public static readonly DependencyProperty ScaledCategoriesPaneMinWidthProperty = DependencyProperty.Register(
        nameof(ScaledCategoriesPaneMinWidth),
        typeof(double),
        typeof(StreamHistoryPageView),
        new PropertyMetadata(CategoriesPaneMinWidth));

    public static readonly DependencyProperty IsSummaryStackedProperty = DependencyProperty.Register(
        nameof(IsSummaryStacked),
        typeof(bool),
        typeof(StreamHistoryPageView),
        new PropertyMetadata(false));

    public static readonly DependencyProperty SummaryStripMaxHeightProperty = DependencyProperty.Register(
        nameof(SummaryStripMaxHeight),
        typeof(double),
        typeof(StreamHistoryPageView),
        new PropertyMetadata(double.PositiveInfinity));

    public const double SegmentCardMinWidth = 272;
    public const double SegmentsPaneMinWidth = 220;
    public const int SegmentCardMaxColumns = 3;
    public const double SideBySideWidth = 1200;
    public const double StackedWidth = 1160;
    public const double DetailMinWidth = 360;
    public const double TableMinWidth = 792;
    public const double DetailSplitWidth = 740;
    public const double DetailStackWidth = 700;
    public const double ChattersMinWidth = 240;
    public const double RecordCardMinWidth = 164;
    public const double RecordsPaneMinWidth = 2 * (RecordCardMinWidth + 8);
    public const double CategoriesPaneMinWidth = 300;
    public const double SummarySplitWidth = CategoriesPaneMinWidth + RecordsPaneMinWidth + 40;
    public const double SummaryCollapseHeight = 500;
    public const double ConstrainedStackHeight = 320;
    public const double CompactListRowMinHeight = 120;
    public const double CompactDetailRowMinHeight = 110;
    public const double CompactDetailEmptyMinHeight = 56;
    private const int CompactVisibleRows = 4;
    private const double CompactRowMinHeight = 34;
    private const double CompactDetailEmptyFloorHeight = 32;
    private const double CompactDetailCardFloorHeight = 48;
    public const double TrendStripHeight = 40;
    public const double TrendStripCompactHeight = 36;
    public const double CardHeight = 96;
    public const double CardCompactHeight = 72;
    public const double DetailRowMinHeight = 200;
    public const double DetailCardsRowMinHeight = 150;
    public const double ListRowShare = 3;
    public const double DetailRowShare = 2;
    public const double DetailCardsRowShare = 1;
    private const double TrendLabelGap = 6;

    private readonly IClipboardService _clipboard;
    private readonly DispatcherTimer _chatterAvailabilityTimer;

    private bool _sideBySide;
    private bool _layoutApplied;
    private bool _compactStack;
    private bool _detailStacked;
    private bool _detailApplied;
    private bool _detailRowsQueued;
    private bool _detailRowsByHand;
    private bool _trendOverlayQueued;
    private Guid? _detailRowsSession;
    private ScrollViewer? _segmentsViewer;
    private ScrollViewer? _chattersViewer;
    private double _segmentCardsWidth;
    private double _detailWidth = DetailMinWidth;
    private double _detailWidthScale = 1;
    private double? _detailChattersWidth;
    private double _detailChattersWidthScale = 1;
    private double? _detailShare;
    private GridLength? _stackedDetailHeight;
    private StreamHistoryPageViewModel? _viewModel;
    private StreamSessionChatterRowViewModel? _pressedChatter;
    private INotifyCollectionChanged? _trendCollection;
    private DispatcherOperation? _sessionScroll;

    public StreamHistoryPageView()
        : this(new ClipboardService())
    {
    }

    public StreamHistoryPageView(IClipboardService clipboard)
    {
        _clipboard = clipboard;
        _chatterAvailabilityTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _chatterAvailabilityTimer.Tick += (_, _) => UpdateVisibleChatterAvailability();

        InitializeComponent();
        ChatterList.IsVisibleChanged += (_, _) => UpdateChatterAvailabilityTimer();
        ApplyScaledFloors();

        DataContextChanged += OnDataContextChanged;
        SizeChanged += OnSizeChanged;
        HeaderStack.SizeChanged += OnHeaderOrTableChromeSizeChanged;
        SessionsHeader.SizeChanged += OnHeaderOrTableChromeSizeChanged;
        SessionsTable.SizeChanged += (_, e) =>
        {
            if (e.WidthChanged)
            {
                QueueTableColumns();
            }
        };
        DetailSplit.SizeChanged += OnDetailSplitSizeChanged;
        TrendStrip.SizeChanged += OnTrendGeometryChanged;
        TrendOverlay.SizeChanged += OnTrendGeometryChanged;
        TrendOverlayProbe.SizeChanged += OnTrendGeometryChanged;
        TrendStrip.ItemContainerGenerator.StatusChanged += OnTrendContainersStatusChanged;
        IsVisibleChanged += OnIsVisibleChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public int SegmentColumns
    {
        get => (int)GetValue(SegmentColumnsProperty);
        set => SetValue(SegmentColumnsProperty, value);
    }

    public double ScaledRecordCardMinWidth
    {
        get => (double)GetValue(ScaledRecordCardMinWidthProperty);
        set => SetValue(ScaledRecordCardMinWidthProperty, value);
    }

    public double ScaledRecordsPaneMinWidth
    {
        get => (double)GetValue(ScaledRecordsPaneMinWidthProperty);
        set => SetValue(ScaledRecordsPaneMinWidthProperty, value);
    }

    public double ScaledCategoriesPaneMinWidth
    {
        get => (double)GetValue(ScaledCategoriesPaneMinWidthProperty);
        set => SetValue(ScaledCategoriesPaneMinWidthProperty, value);
    }

    public bool IsSummaryStacked
    {
        get => (bool)GetValue(IsSummaryStackedProperty);
        set => SetValue(IsSummaryStackedProperty, value);
    }

    public double SummaryStripMaxHeight
    {
        get => (double)GetValue(SummaryStripMaxHeightProperty);
        set => SetValue(SummaryStripMaxHeightProperty, value);
    }

    private static void Place(UIElement element, int row, int column, int rowSpan = 1, int columnSpan = 1)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        Grid.SetRowSpan(element, rowSpan);
        Grid.SetColumnSpan(element, columnSpan);
    }

    private static void DetachSessionList(ListBox list)
    {
        if (BindingOperations.GetBindingBase(list, Selector.SelectedItemProperty) is not null)
        {
            BindingOperations.ClearBinding(list, Selector.SelectedItemProperty);
        }

        if (BindingOperations.GetBindingBase(list, ItemsControl.ItemsSourceProperty) is not null
            || list.ItemsSource is not null)
        {
            BindingOperations.ClearBinding(list, ItemsControl.ItemsSourceProperty);
            list.ItemsSource = null;
        }
    }

    private static void AttachSessionList(ListBox list)
    {
        if (BindingOperations.GetBindingBase(list, ItemsControl.ItemsSourceProperty) is null)
        {
            list.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(StreamHistoryPageViewModel.SortedSessions))
            {
                Mode = BindingMode.OneWay,
            });
        }

        if (BindingOperations.GetBindingBase(list, Selector.SelectedItemProperty) is null)
        {
            list.SetBinding(Selector.SelectedItemProperty, new Binding(nameof(StreamHistoryPageViewModel.SelectedRow))
            {
                Mode = BindingMode.TwoWay,
            });
        }
    }

    private void SyncSessionLists(StreamHistoryPageViewModel? viewModel)
    {
        if (viewModel is null)
        {
            DetachSessionList(SessionCards);
            DetachSessionList(SessionsList);
            return;
        }

        if (viewModel.IsCardsView)
        {
            DetachSessionList(SessionsList);
            AttachSessionList(SessionCards);
        }
        else
        {
            DetachSessionList(SessionCards);
            AttachSessionList(SessionsList);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateChatterAvailabilityTimer();
        FontScaleManager.Changed -= OnFontScaleChanged;
        FontScaleManager.Changed += OnFontScaleChanged;
        ApplyScaledFloors();
        _layoutApplied = false;
        UpdateLayoutMode();

        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            AttachTrendCollection(_viewModel.Trend);
            SyncSessionLists(_viewModel);
            _viewModel.Sessions.CollectionChanged -= OnTableSessionsChanged;
            _viewModel.Sessions.CollectionChanged += OnTableSessionsChanged;
            InvalidateTableColumnMinimums();

            ScrollToSelection(_viewModel);
            UpdateTrendOverlayLabels();
        }
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        _sessionScroll?.Abort();
        if (!IsVisible || !IsLoaded || _viewModel is null)
        {
            return;
        }

        // Ручное деление панелей действует в пределах одного посещения страницы.
        UpdateLayoutMode(resetSplit: true);
        UpdateDetailMode(resetSplit: true);
        DetailBodyScroll.ScrollToTop();
        ScrollToSelection(_viewModel);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _sessionScroll?.Abort();
        _chatterAvailabilityTimer.Stop();
        _pressedChatter = null;
        FontScaleManager.Changed -= OnFontScaleChanged;
        DetachTrendCollection();

        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.Sessions.CollectionChanged -= OnTableSessionsChanged;
        }
    }

    private void OnFontScaleChanged(object? sender, double scale)
    {
        InvalidateTableColumnMinimums();
        ApplyScaledFloors();
        _layoutApplied = false;
        _detailApplied = false;
        UpdateLayoutMode();
        UpdateDetailMode();
        ApplySegmentColumns();
        QueueTrendOverlayUpdate();
    }

    private void ApplyScaledFloors()
    {
        var scale = FontScaleManager.Current;

        ScaledRecordCardMinWidth = RecordCardMinWidth * scale;
        ScaledRecordsPaneMinWidth = RecordsPaneMinWidth * scale;
        ScaledCategoriesPaneMinWidth = CategoriesPaneMinWidth * scale;
    }

    private void OnSegmentCardsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _segmentCardsWidth = e.NewSize.Width;
        ApplySegmentColumns();
    }

    private void ApplySegmentColumns()
    {
        if (_segmentCardsWidth <= 0)
        {
            return;
        }

        var fits = (int)(_segmentCardsWidth / (SegmentCardMinWidth * FontScaleManager.Current));

        SegmentColumns = Math.Clamp(fits, 1, SegmentCardMaxColumns);
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateLayoutMode();
    }

    private void OnHeaderOrTableChromeSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_layoutApplied && !_sideBySide && e.HeightChanged)
        {
            UpdateLayoutMode();
        }
    }

    private void OnDetailSplitSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateDetailMode();
        QueueDetailRows();
    }

    private void OnDetailListScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer { TemplatedParent: ListBox list } viewer)
        {
            return;
        }

        if (ReferenceEquals(list, SegmentCards))
        {
            _segmentsViewer = viewer;
        }
        else if (ReferenceEquals(list, ChatterList))
        {
            _chattersViewer = viewer;
        }
        else
        {
            return;
        }

        if (e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0)
        {
            QueueDetailRows();
        }
    }

    private void OnDetailSplitterMouseDown(object sender, MouseButtonEventArgs e)
    {
        TakeDetailRowsByHand();
    }

    private void OnDetailSplitterKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Up or Key.Down or Key.Left or Key.Right)
        {
            TakeDetailRowsByHand();
        }
    }

    private void TakeDetailRowsByHand()
    {
        _detailRowsByHand = true;

        var rows = DetailSplit.RowDefinitions;

        if (!_detailStacked || rows.Count != 3 || rows[0].ActualHeight <= 0 || rows[2].ActualHeight <= 0)
        {
            return;
        }

        rows[0].Height = new(rows[0].ActualHeight, GridUnitType.Star);
        rows[2].Height = new(rows[2].ActualHeight, GridUnitType.Star);
    }

    private void QueueDetailRows()
    {
        if (_detailRowsQueued || _detailRowsByHand || !_detailStacked)
        {
            return;
        }

        _detailRowsQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(ApplyDetailRows));
    }

    private void ApplyDetailRows()
    {
        _detailRowsQueued = false;

        var rows = DetailSplit.RowDefinitions;

        if (_detailRowsByHand || !_detailStacked || rows.Count != 3)
        {
            return;
        }

        var available = DetailSplit.ActualHeight - rows[1].ActualHeight;

        if (available <= 0)
        {
            return;
        }

        var (segments, chatters) = ShareDetailRows(
            ContentHeight(SegmentsPane, SegmentCards, _segmentsViewer),
            ContentHeight(ChattersPane, ChatterList, _chattersViewer),
            available);

        if (!SameLength(rows[0].Height, segments))
        {
            rows[0].Height = segments;
        }

        if (!SameLength(rows[2].Height, chatters))
        {
            rows[2].Height = chatters;
        }
    }

    private static (GridLength Segments, GridLength Chatters) ShareDetailRows(double segments, double chatters, double available)
    {
        var rest = new GridLength(1, GridUnitType.Star);

        if (segments + chatters <= available || segments <= available / 2)
        {
            return (new(segments), rest);
        }

        return chatters <= available / 2
            ? (rest, new(chatters))
            : (rest, rest);
    }

    private static double ContentHeight(FrameworkElement pane, ListBox list, ScrollViewer? viewer)
    {
        var overflow = list.Visibility == Visibility.Visible && viewer is not null
            ? Math.Max(0, viewer.ExtentHeight - viewer.ViewportHeight)
            : 0;

        return Math.Ceiling(pane.DesiredSize.Height + overflow);
    }

    private static bool SameLength(GridLength current, GridLength next)
    {
        return current.GridUnitType == next.GridUnitType && Math.Abs(current.Value - next.Value) < 0.5;
    }

    private void UpdateDetailMode(bool resetSplit = false)
    {
        var width = DetailSplit.ActualWidth;

        if (width <= 0)
        {
            return;
        }

        var scale = FontScaleManager.Current;

        var stacked = _detailStacked
            ? width < DetailSplitWidth * scale
            : width < DetailStackWidth * scale;

        if (!resetSplit && _detailApplied && stacked == _detailStacked)
        {
            return;
        }

        if (resetSplit)
        {
            _detailChattersWidth = null;
        }
        else
        {
            RememberDetailSplit();
        }

        _detailStacked = stacked;
        _detailApplied = true;
        _detailRowsByHand = false;

        DetailSplit.ColumnDefinitions.Clear();
        DetailSplit.RowDefinitions.Clear();

        if (stacked)
        {
            DetailSplit.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star), MinHeight = 96 });
            DetailSplit.RowDefinitions.Add(new() { Height = new(12, GridUnitType.Pixel) });
            DetailSplit.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star), MinHeight = 120 });

            Place(SegmentsPane, 0, 0);
            Place(DetailSplitter, 1, 0);
            Place(ChattersPane, 2, 0);

            DetailSplitter.ResizeDirection = GridResizeDirection.Rows;
            QueueDetailRows();
        }
        else
        {
            var chattersWidth = _detailChattersWidth is { } chatters
                ? new GridLength(chatters * scale)
                : GridLength.Auto;

            DetailSplit.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star), MinWidth = SegmentsPaneMinWidth * scale });
            DetailSplit.ColumnDefinitions.Add(new() { Width = new(12, GridUnitType.Pixel) });
            DetailSplit.ColumnDefinitions.Add(new()
            {
                Width = chattersWidth,
                MinWidth = ChattersMinWidth * scale,
                MaxWidth = 360 * scale,
            });

            _detailChattersWidthScale = scale;

            Place(SegmentsPane, 0, 0);
            Place(DetailSplitter, 0, 1);
            Place(ChattersPane, 0, 2);

            DetailSplitter.ResizeDirection = GridResizeDirection.Columns;
        }
    }

    private void RememberDetailSplit()
    {
        var columns = DetailSplit.ColumnDefinitions;

        if (columns.Count == 3 && columns[2].Width.IsAbsolute)
        {
            _detailChattersWidth = columns[2].Width.Value / _detailChattersWidthScale;
        }
    }

    private void UpdateLayoutMode(bool resetSplit = false)
    {
        var width = ActualWidth;

        if (width <= 0)
        {
            return;
        }

        var scale = FontScaleManager.Current;

        var sideBySide = _sideBySide
            ? width >= StackedWidth * scale
            : width >= SideBySideWidth * scale;

        var compactStack = ApplyHeightBudget(width, scale, sideBySide);

        if (!resetSplit && _layoutApplied && sideBySide == _sideBySide && compactStack == _compactStack)
        {
            if (sideBySide)
            {
                ApplyDetailCeiling(width);
            }
            else if (compactStack)
            {
                UpdateCompactStackedBudget(scale);
            }

            return;
        }

        if (resetSplit)
        {
            _detailWidth = DetailMinWidth;
            _detailShare = null;
        }
        else
        {
            RememberSplit();
        }

        _sideBySide = sideBySide;
        _compactStack = compactStack;
        _layoutApplied = true;

        ApplyCompactMode(!sideBySide, scale);

        if (sideBySide)
        {
            ApplySideBySide(scale);
            ApplyDetailCeiling(width);
        }
        else
        {
            ApplyStacked(compactStack, scale);
        }
    }

    private bool ApplyHeightBudget(double width, double scale, bool sideBySide)
    {
        IsSummaryStacked = width < SummarySplitWidth * scale;

        var height = ActualHeight;
        var viewModel = DataContext as StreamHistoryPageViewModel;
        var headerHeight = HeaderStack.Children.OfType<UIElement>()
            .Where(child => !ReferenceEquals(child, SummaryStrip))
            .Sum(child => child.DesiredSize.Height);
        var remaining = Math.Max(0, height - headerHeight);
        var listBudget = (2 * CompactRowMinHeight + 56) * scale;
        var detailBudget = 150 * scale;
        var trendBudget = (TrendStripCompactHeight + 20) * scale;
        var summaryBudget = remaining - listBudget - detailBudget - trendBudget;
        var summaryConstrained = height > 0 && (height < SummaryCollapseHeight * scale
            || !sideBySide && summaryBudget < (IsSummaryStacked ? 330 : 230) * scale);
        SummaryStripMaxHeight = summaryConstrained
            ? Math.Max(130, sideBySide ? height * 0.38 : summaryBudget)
            : double.PositiveInfinity;

        var compactStack = !sideBySide && height > 0
            && (height < ConstrainedStackHeight * scale || remaining < listBudget + detailBudget);

        if (viewModel is not null)
        {
            viewModel.IsSummaryHeightConstrained = summaryConstrained;
            viewModel.IsTrendAutoHidden = compactStack
                || !sideBySide && height > 0 && remaining < listBudget + detailBudget + trendBudget;
        }

        return compactStack;
    }

    private void RememberSplit()
    {
        var columns = PageGrid.ColumnDefinitions;
        var rows = PageGrid.RowDefinitions;

        if (columns.Count == 3)
        {
            _detailWidth = columns[2].Width.Value / _detailWidthScale;
        }
        else if (_stackedDetailHeight is { } applied && rows.Count == 4 && rows[3].Height != applied)
        {
            _detailShare = rows[3].Height.Value / (rows[1].Height.Value + rows[3].Height.Value);
        }
    }

    private void ApplyDetailCeiling(double width)
    {
        var columns = PageGrid.ColumnDefinitions;

        if (columns.Count != 3)
        {
            return;
        }

        var splitter = double.IsNaN(LayoutSplitter.Width) ? 0 : LayoutSplitter.Width;

        columns[2].MaxWidth = Math.Max(columns[2].MinWidth, width - columns[0].MinWidth - splitter);
    }

    private void ApplyCompactMode(bool compact, double scale)
    {
        TrendContainer.Height = (compact ? TrendStripCompactHeight : TrendStripHeight) * scale;
        TrendContainer.Margin = new(16, 6, 10, compact ? 6 : 0);

        if (DataContext is StreamHistoryPageViewModel viewModel)
        {
            viewModel.IsCompactLayout = compact;
        }

        UpdateTrendOverlayLabels();
    }

    private void ApplyStacked(bool compactStack, double scale)
    {
        PageGrid.ColumnDefinitions.Clear();
        PageGrid.RowDefinitions.Clear();

        var viewModel = DataContext as StreamHistoryPageViewModel;
        var cards = viewModel is { IsCardsView: true };
        var hasSelection = viewModel is { HasSelection: true };
        var listHeight = new GridLength(ListRowShare, GridUnitType.Star);
        var detailHeight = new GridLength(cards ? DetailCardsRowShare : DetailRowShare, GridUnitType.Star);
        double listMinHeight = 160;
        double detailMinHeight = cards ? DetailCardsRowMinHeight : DetailRowMinHeight;

        if (_detailShare is { } share)
        {
            listHeight = new(1 - share, GridUnitType.Star);
            detailHeight = new(share, GridUnitType.Star);
        }
        else if (compactStack)
        {
            detailHeight = new(1, GridUnitType.Star);
            (listMinHeight, detailMinHeight) = ComputeCompactStackedHeights(hasSelection, cards, scale);
        }

        _stackedDetailHeight = detailHeight;

        PageGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        PageGrid.RowDefinitions.Add(new() { Height = listHeight, MinHeight = listMinHeight });
        PageGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        PageGrid.RowDefinitions.Add(new()
        {
            Height = detailHeight,
            MinHeight = detailMinHeight,
        });

        Place(HeaderStack, 0, 0);
        Place(TableCard, 1, 0);
        Place(LayoutSplitter, 2, 0);
        Place(DetailEmpty, 3, 0);
        Place(DetailCard, 3, 0);
        Place(HistoryEmpty, 1, 0, rowSpan: 3);

        LayoutSplitter.ResizeDirection = GridResizeDirection.Rows;
        LayoutSplitter.Width = double.NaN;
        LayoutSplitter.Height = 8;
    }

    private void UpdateCompactStackedBudget(double scale)
    {
        if (_detailShare is not null || PageGrid.RowDefinitions.Count != 4)
        {
            return;
        }

        var viewModel = DataContext as StreamHistoryPageViewModel;
        var cards = viewModel is { IsCardsView: true };
        var hasSelection = viewModel is { HasSelection: true };
        var (listMinHeight, detailMinHeight) = ComputeCompactStackedHeights(hasSelection, cards, scale);

        if (Math.Abs(PageGrid.RowDefinitions[1].MinHeight - listMinHeight) > 0.5)
        {
            PageGrid.RowDefinitions[1].MinHeight = listMinHeight;
        }

        if (Math.Abs(PageGrid.RowDefinitions[3].MinHeight - detailMinHeight) > 0.5)
        {
            PageGrid.RowDefinitions[3].MinHeight = detailMinHeight;
        }
    }

    private (double ListMinHeight, double DetailMinHeight) ComputeCompactStackedHeights(bool hasSelection, bool cards, double scale)
    {
        var tableOverhead = MeasureTableOverheadHeight(cards);
        var desiredTableHeight = cards
            ? Math.Ceiling(tableOverhead + (CardCompactHeight * scale) + 6)
            : Math.Ceiling(tableOverhead + (CompactVisibleRows * MeasureSessionRowHeight()));
        var targetListMin = Math.Max(CompactListRowMinHeight, desiredTableHeight);

        var detailTarget = hasSelection ? CompactDetailRowMinHeight * scale : CompactDetailEmptyMinHeight;
        var detailFloor = hasSelection ? CompactDetailCardFloorHeight : CompactDetailEmptyFloorHeight;

        var totalHeight = ActualHeight;
        if (totalHeight <= 0)
        {
            return (targetListMin, detailTarget);
        }

        var headerHeight = Math.Max(HeaderStack.ActualHeight, HeaderStack.DesiredSize.Height);
        if (headerHeight <= 0 && ActualWidth > 0)
        {
            HeaderStack.Measure(new(ActualWidth, double.PositiveInfinity));
            headerHeight = HeaderStack.DesiredSize.Height;
        }

        var splitterHeight = LayoutSplitter.Visibility == Visibility.Visible ? 8.0 : 0.0;
        var available = Math.Max(0, totalHeight - headerHeight - splitterHeight);

        var detailFloorClamped = Math.Min(detailFloor, available);
        var detailMin = Math.Clamp(available - targetListMin, detailFloorClamped, detailTarget);
        var listMin = Math.Min(targetListMin, Math.Max(0, available - detailMin));

        return (listMin, detailMin);
    }

    private double MeasureTableOverheadHeight(bool cards)
    {
        var border = TableCard.BorderThickness.Top + TableCard.BorderThickness.Bottom;
        var trend = 0.0;

        if (TrendContainer.Visibility == Visibility.Visible)
        {
            trend += (TrendContainer.ActualHeight > 0 ? TrendContainer.ActualHeight : TrendContainer.Height)
                + TrendContainer.Margin.Top
                + TrendContainer.Margin.Bottom
                + (TrendBaseline.Visibility == Visibility.Visible ? 1 : 0)
                + (TrendLabels.Visibility == Visibility.Visible
                    ? Math.Max(TrendLabels.ActualHeight, TrendLabels.DesiredSize.Height) + TrendLabels.Margin.Top + TrendLabels.Margin.Bottom
                    : 0)
                + (TrendDivider.Visibility == Visibility.Visible ? 1 : 0);
        }

        if (cards || SessionsTable.Visibility != Visibility.Visible)
        {
            return border + trend;
        }

        var sessionsHeaderHeight = Math.Max(SessionsHeader.ActualHeight, SessionsHeader.DesiredSize.Height);
        if (sessionsHeaderHeight <= 0 && ActualWidth > 0)
        {
            SessionsHeader.Measure(new(ActualWidth, double.PositiveInfinity));
            sessionsHeaderHeight = SessionsHeader.DesiredSize.Height;
        }

        return border + trend + sessionsHeaderHeight + SessionsHeader.Margin.Top + SessionsHeader.Margin.Bottom + 1;
    }

    private double MeasureSessionRowHeight()
    {
        if (SessionsList.ItemContainerGenerator.ContainerFromIndex(0) is FrameworkElement item)
        {
            var measured = Math.Max(item.ActualHeight, item.DesiredSize.Height);
            if (measured > 0)
            {
                return measured;
            }
        }

        return CompactRowMinHeight;
    }

    private void ApplySideBySide(double scale)
    {
        PageGrid.ColumnDefinitions.Clear();
        PageGrid.RowDefinitions.Clear();

        PageGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        PageGrid.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });

        PageGrid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star), MinWidth = TableMinWidth * scale });
        PageGrid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        PageGrid.ColumnDefinitions.Add(new() { Width = new(_detailWidth * scale), MinWidth = DetailMinWidth * scale });

        _detailWidthScale = scale;

        Place(HeaderStack, 0, 0, columnSpan: 3);
        Place(TableCard, 1, 0);
        Place(LayoutSplitter, 1, 1);
        Place(DetailEmpty, 1, 2);
        Place(DetailCard, 1, 2);
        Place(HistoryEmpty, 1, 0, columnSpan: 3);

        LayoutSplitter.ResizeDirection = GridResizeDirection.Columns;
        LayoutSplitter.ClearValue(HeightProperty);
        LayoutSplitter.ClearValue(WidthProperty);
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.Sessions.CollectionChanged -= OnTableSessionsChanged;
        }

        DetachTrendCollection();

        _viewModel = e.NewValue as StreamHistoryPageViewModel;
        SyncSessionLists(_viewModel);
        InvalidateTableColumnMinimums();

        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.Sessions.CollectionChanged += OnTableSessionsChanged;
            AttachTrendCollection(_viewModel.Trend);
            _layoutApplied = false;
            UpdateLayoutMode();
            ScrollToSelection(_viewModel);
            UpdateTrendOverlayLabels();
        }
        else
        {
            UpdateTrendOverlayLabels();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not StreamHistoryPageViewModel viewModel)
        {
            return;
        }

        if (e.PropertyName == nameof(StreamHistoryPageViewModel.IsCardsView))
        {
            SyncSessionLists(viewModel);
            QueueTableColumns();
        }

        if (e.PropertyName == nameof(StreamHistoryPageViewModel.IsCardsView)
            || e.PropertyName == nameof(StreamHistoryPageViewModel.HasSelection))
        {
            if (e.PropertyName == nameof(StreamHistoryPageViewModel.IsCardsView))
            {
                _layoutApplied = false;
            }

            UpdateLayoutMode();
        }

        if (e.PropertyName is nameof(StreamHistoryPageViewModel.IsCardsView)
            || (e.PropertyName is nameof(StreamHistoryPageViewModel.SelectedRow) && !viewModel.IsRefreshingRows))
        {
            ScrollToSelection(viewModel);
        }

        if (e.PropertyName is nameof(StreamHistoryPageViewModel.SelectedRow)
            or nameof(StreamHistoryPageViewModel.HasTrendLabels)
            or nameof(StreamHistoryPageViewModel.HasTrend)
            or nameof(StreamHistoryPageViewModel.IsCompactLayout))
        {
            UpdateTrendOverlayLabels();
        }

        if (e.PropertyName is nameof(StreamHistoryPageViewModel.SelectedRow)
            && viewModel.SelectedRow?.Source.Id != _detailRowsSession)
        {
            _detailRowsSession = viewModel.SelectedRow?.Source.Id;
            _detailRowsByHand = false;
            QueueDetailRows();
        }

        if (e.PropertyName is nameof(StreamHistoryPageViewModel.Notice)
            && !string.IsNullOrEmpty(viewModel.Notice))
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(AnnounceNotice));
        }
    }

    internal static (double? PeakLeft, double? SelectedLeft) PlaceTrendLabels(
        double stripWidth,
        (double CenterX, double Width)? peak,
        (double CenterX, double Width)? selected,
        double gap = TrendLabelGap)
    {
        if (stripWidth <= 0)
        {
            return (null, null);
        }

        if (peak is not { } peakSlot)
        {
            return selected is { } onlySelected
                ? (null, ClampTrendLabelLeft(onlySelected.CenterX, onlySelected.Width, stripWidth))
                : (null, null);
        }

        if (selected is not { } selectedSlot)
        {
            return (ClampTrendLabelLeft(peakSlot.CenterX, peakSlot.Width, stripWidth), null);
        }

        var leftIsPeak = peakSlot.CenterX <= selectedSlot.CenterX;
        var left = leftIsPeak ? peakSlot : selectedSlot;
        var right = leftIsPeak ? selectedSlot : peakSlot;

        var leftX = ClampTrendLabelLeft(left.CenterX, left.Width, stripWidth);
        var rightX = ClampTrendLabelLeft(right.CenterX, right.Width, stripWidth);

        if (leftX + left.Width + gap <= rightX)
        {
            return leftIsPeak ? (leftX, rightX) : (rightX, leftX);
        }

        if (left.Width + gap + right.Width > stripWidth)
        {
            return (null, ClampTrendLabelLeft(selectedSlot.CenterX, selectedSlot.Width, stripWidth));
        }

        var overlap = leftX + left.Width + gap - rightX;
        leftX -= overlap / 2;
        rightX += overlap / 2;

        if (leftX < 0)
        {
            leftX = 0;
            rightX = left.Width + gap;
        }
        else if (rightX + right.Width > stripWidth)
        {
            rightX = stripWidth - right.Width;
            leftX = rightX - gap - left.Width;
        }

        return leftIsPeak ? (leftX, rightX) : (rightX, leftX);
    }

    private static double ClampTrendLabelLeft(double centerX, double width, double stripWidth)
    {
        var maxLeft = Math.Max(0, stripWidth - width);

        return Math.Clamp(centerX - (width / 2), 0, maxLeft);
    }

    private void AttachTrendCollection(INotifyCollectionChanged collection)
    {
        if (ReferenceEquals(_trendCollection, collection))
        {
            return;
        }

        DetachTrendCollection();
        _trendCollection = collection;
        _trendCollection.CollectionChanged += OnTrendCollectionChanged;
    }

    private void DetachTrendCollection()
    {
        if (_trendCollection is null)
        {
            return;
        }

        _trendCollection.CollectionChanged -= OnTrendCollectionChanged;
        _trendCollection = null;
    }

    private void OnTrendCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        QueueTrendOverlayUpdate();
    }

    private void OnTrendGeometryChanged(object? sender, SizeChangedEventArgs e)
    {
        UpdateTrendOverlayLabels();
    }

    private void OnTrendContainersStatusChanged(object? sender, EventArgs e)
    {
        if (TrendStrip.ItemContainerGenerator.Status == GeneratorStatus.ContainersGenerated)
        {
            QueueTrendOverlayUpdate();
        }
    }

    private void QueueTrendOverlayUpdate()
    {
        if (_trendOverlayQueued)
        {
            return;
        }

        _trendOverlayQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(RunQueuedTrendOverlayUpdate));
    }

    private void RunQueuedTrendOverlayUpdate()
    {
        _trendOverlayQueued = false;
        UpdateTrendOverlayLabels();
    }

    private void UpdateTrendOverlayLabels()
    {
        if (_viewModel is not { HasTrendLabels: true } viewModel || viewModel.Trend.Count == 0)
        {
            TrendPeakLabel.Visibility = Visibility.Collapsed;
            TrendSelectedLabel.Visibility = Visibility.Collapsed;
            return;
        }

        var stripWidth = TrendStrip.ActualWidth;

        if (stripWidth <= 0)
        {
            TrendPeakLabel.Visibility = Visibility.Collapsed;
            TrendSelectedLabel.Visibility = Visibility.Collapsed;
            return;
        }

        var count = viewModel.Trend.Count;
        var peakIndex = -1;
        var selectedIndex = -1;

        for (var index = 0; index < count; index++)
        {
            var bar = viewModel.Trend[index];

            if (bar.IsPeak)
            {
                peakIndex = index;
            }

            if (bar.IsSelected)
            {
                selectedIndex = index;
            }
        }

        if (peakIndex == selectedIndex)
        {
            peakIndex = -1;
        }

        var peakSlot = peakIndex >= 0
            ? PrepareTrendLabelSlot(TrendPeakLabel, viewModel.Trend[peakIndex].ValueText, ResolveTrendBarCenter(peakIndex, count, stripWidth))
            : ((double CenterX, double Width)?)null;

        var selectedSlot = selectedIndex >= 0
            ? PrepareTrendLabelSlot(TrendSelectedLabel, viewModel.Trend[selectedIndex].ValueText, ResolveTrendBarCenter(selectedIndex, count, stripWidth))
            : ((double CenterX, double Width)?)null;

        var (peakLeft, selectedLeft) = PlaceTrendLabels(
            stripWidth,
            peakSlot,
            selectedSlot,
            TrendLabelGap * FontScaleManager.Current);

        ApplyTrendLabelPlacement(TrendPeakLabel, peakLeft);
        ApplyTrendLabelPlacement(TrendSelectedLabel, selectedLeft);
    }

    private double ResolveTrendBarCenter(int index, int count, double stripWidth)
    {
        if (TrendStrip.ItemContainerGenerator.Status == GeneratorStatus.ContainersGenerated
            && TrendStrip.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement container
            && container.ActualWidth > 0)
        {
            var originX = container.TransformToAncestor(TrendStrip).Transform(default).X;

            return originX + (container.ActualWidth / 2);
        }

        return (index + 0.5) * (stripWidth / count);
    }

    private static (double CenterX, double Width) PrepareTrendLabelSlot(TextBlock label, string text, double centerX)
    {
        label.Text = text;
        label.Visibility = Visibility.Visible;
        label.Measure(new(double.PositiveInfinity, double.PositiveInfinity));

        return (centerX, label.DesiredSize.Width);
    }

    private static void ApplyTrendLabelPlacement(TextBlock label, double? left)
    {
        if (left is not { } value)
        {
            label.Visibility = Visibility.Collapsed;
            return;
        }

        Canvas.SetLeft(label, value);
        Canvas.SetTop(label, 0);
        label.Visibility = Visibility.Visible;
    }

    private void AnnounceNotice()
    {
        var peer = UIElementAutomationPeer.FromElement(NoticeText)
                   ?? UIElementAutomationPeer.CreatePeerForElement(NoticeText);

        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void ScrollToSelection(StreamHistoryPageViewModel viewModel)
    {
        _sessionScroll?.Abort();
        if (viewModel.SelectedRow?.Source.Id is not { } id)
        {
            return;
        }

        var list = viewModel.IsCardsView ? SessionCards : SessionsList;
        ListInsertionAnchor.Cancel(list);
        _sessionScroll = Dispatcher.BeginInvoke(
            () =>
            {
                _sessionScroll = null;
                if (!ReferenceEquals(viewModel, _viewModel) || IsLoaded && !list.IsVisible
                    || viewModel.SelectedRow is not { } row || row.Source.Id != id)
                {
                    return;
                }

                list.ScrollIntoView(row);
            },
            DispatcherPriority.Background);
    }

    private void OnTrendMenuClick(object sender, RoutedEventArgs e)
    {
        OpenMenu(sender);
    }

    private void OnSortMenuClick(object sender, RoutedEventArgs e)
    {
        OpenMenu(sender);
    }

    private static void OpenMenu(object sender)
    {
        if (sender is not Button { ContextMenu: { } menu } button)
        {
            return;
        }

        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnSegmentFilterClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: StreamSessionSegmentRowViewModel segment }
            || DataContext is not StreamHistoryPageViewModel viewModel
            || !segment.CanFilter)
        {
            return;
        }

        viewModel.FilterByGameCommand.Execute(segment);
    }

    private void OnCopySessionCanExecute(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = ResolveSessionRow(e.Parameter) is not null;
        e.Handled = true;
    }

    private void OnCopySessionExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        if (ResolveSessionRow(e.Parameter) is not { } row)
        {
            return;
        }

        _clipboard.TrySetText(BuildRowClipboardText(row));
        e.Handled = true;
    }

    private StreamSessionRowViewModel? ResolveSessionRow(object? parameter)
    {
        if (parameter is StreamSessionRowViewModel parameterRow)
        {
            return parameterRow;
        }

        return (DataContext as StreamHistoryPageViewModel)?.SelectedRow;
    }

    private static string BuildRowClipboardText(StreamSessionRowViewModel row)
    {
        return string.Join(
            '\t',
            row.StartedAtFormatted,
            row.DurationFormatted,
            row.TitleFormatted,
            row.GameCellText,
            row.MessageCountFormatted,
            row.ChatterCountFormatted,
            row.PeakViewersFormatted,
            row.AverageViewersFormatted);
    }

    private void OnCategoryRowActivated(object sender, MouseButtonEventArgs e)
    {
        FilterByCategory(sender);
    }

    private void OnCategoryRowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space))
        {
            return;
        }

        if (FilterByCategory(sender))
        {
            e.Handled = true;
        }
    }

    private bool FilterByCategory(object sender)
    {
        if (sender is not ListBoxItem { DataContext: StreamCategoryRowViewModel category }
            || DataContext is not StreamHistoryPageViewModel viewModel)
        {
            return false;
        }

        viewModel.FilterByGameCommand.Execute(category);

        return true;
    }

    private void UpdateChatterAvailabilityTimer()
    {
        _chatterAvailabilityTimer.IsEnabled = ChatterList.IsLoaded && ChatterList.IsVisible;
        if (_chatterAvailabilityTimer.IsEnabled)
        {
            UpdateVisibleChatterAvailability();
        }
    }

    internal void UpdateVisibleChatterAvailability()
    {
        if (_viewModel is null || !ChatterList.IsVisible)
        {
            return;
        }

        _viewModel.UpdateChatterAvailability(RealizedChatters(ChatterList));
    }

    private static IEnumerable<StreamSessionChatterRowViewModel> RealizedChatters(DependencyObject root)
    {
        if (root is ListBoxItem { DataContext: StreamSessionChatterRowViewModel row })
        {
            yield return row;
            yield break;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            foreach (var chatter in RealizedChatters(VisualTreeHelper.GetChild(root, index)))
            {
                yield return chatter;
            }
        }
    }

    private void OnChatterRowPressed(object sender, MouseButtonEventArgs e)
    {
        _pressedChatter = (sender as ListBoxItem)?.DataContext as StreamSessionChatterRowViewModel;
    }

    private void OnChatterRowActivated(object sender, MouseButtonEventArgs e)
    {
        var pressed = _pressedChatter;
        _pressedChatter = null;
        if (pressed is not null && sender is ListBoxItem { DataContext: var released }
            && ReferenceEquals(pressed, released))
        {
            _viewModel?.TryOpenChatter(pressed);
        }
    }

    private void OnChatterRowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space))
        {
            return;
        }

        if (sender is ListBoxItem { DataContext: StreamSessionChatterRowViewModel chatter })
        {
            e.Handled = true;
            _viewModel?.TryOpenChatter(chatter);
        }
    }
}
