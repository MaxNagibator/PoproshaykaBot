using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.ViewModels;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace PoproshaykaBot.Wpf.Views;

public partial class StreamHistoryPageView
{
    private static readonly int[] ColumnsMovedToDetails = [3, 2, 1, 5, 4, 7, 6];
    private static readonly string[] ColumnNames =
        ["начало", "длительность", "название", "игра", "сообщения", "чаттеры", "пик", "среднее число зрителей"];

    public static readonly DependencyProperty TableColumnVisibilityProperty = DependencyProperty.Register(
        nameof(TableColumnVisibility), typeof(IReadOnlyList<Visibility>), typeof(StreamHistoryPageView),
        new PropertyMetadata(new Visibility[8]));

    public static readonly DependencyProperty TableDetailsCaptionProperty = DependencyProperty.Register(
        nameof(TableDetailsCaption), typeof(string), typeof(StreamHistoryPageView), new PropertyMetadata(string.Empty));

    public IReadOnlyList<Visibility> TableColumnVisibility =>
        (IReadOnlyList<Visibility>)GetValue(TableColumnVisibilityProperty);

    public string TableDetailsCaption => (string)GetValue(TableDetailsCaptionProperty);

    private bool _tableColumnsQueued;
    private double[]? _tableColumnMinimums;

    private void OnTableSessionsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        InvalidateTableColumnMinimums();
    }

    private void InvalidateTableColumnMinimums()
    {
        _tableColumnMinimums = null;
        QueueTableColumns();
    }

    private void QueueTableColumns()
    {
        if (_tableColumnsQueued)
        {
            return;
        }

        _tableColumnsQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _tableColumnsQueued = false;
            UpdateTableColumns();
        }));
    }

    private void UpdateTableColumns()
    {
        if (_viewModel is null || _viewModel.IsCardsView || SessionsTable.ActualWidth <= 0)
        {
            if (TableDetailsCaption.Length > 0)
            {
                ClearValue(TableColumnVisibilityProperty);
            }

            SetCurrentValue(TableDetailsCaptionProperty, string.Empty);
            return;
        }

        var minimums = _tableColumnMinimums ??= MeasureTableColumnMinimums(_viewModel.Sessions);
        var available = SessionsTable.ActualWidth - SessionsHeader.Margin.Left - SessionsHeader.Margin.Right - 8;
        var required = minimums.Sum();
        var visibility = new Visibility[minimums.Length];
        foreach (var column in ColumnsMovedToDetails)
        {
            if (required <= available)
            {
                break;
            }

            visibility[column] = Visibility.Collapsed;
            required -= minimums[column];
        }

        if (!visibility.SequenceEqual(TableColumnVisibility))
        {
            SetCurrentValue(TableColumnVisibilityProperty, visibility);
        }

        var omitted = ColumnNames.Where((_, column) => visibility[column] == Visibility.Collapsed).ToArray();
        SetCurrentValue(TableDetailsCaptionProperty,
            omitted.Length == 0 ? string.Empty : $"В подробностях: {string.Join(", ", omitted)}");
    }

    private double[] MeasureTableColumnMinimums(IReadOnlyList<StreamSessionRowViewModel> sessions)
    {
        var headerFontSize = (double)FindResource("Font.Size.Caption");
        var bodyFontSize = (double)FindResource("Font.Size.Body");
        var mono = (FontFamily)FindResource("Font.Mono");
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double TextWidth(string text, FontFamily family, double size) => new FormattedText(
            text, UiCulture.Russian, FlowDirection, new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
            size, Brushes.Black, dpi).WidthIncludingTrailingWhitespace;

        var minimums = new double[8];
        foreach (var button in SessionsHeader.Children.OfType<Button>())
        {
            var column = Grid.GetColumn(button);
            var caption = (TextBlock)((StackPanel)button.Content).Children[0];
            // Поля кнопки, стрелка сортировки и округление при отрисовке.
            minimums[column] = Math.Ceiling(TextWidth(caption.Text, FontFamily, headerFontSize)) + 42;
        }

        minimums[0] = Math.Max(minimums[0], TextWidth("00.00.0000 00:00", mono, bodyFontSize) + 22);
        minimums[1] = Math.Max(minimums[1], sessions
            .Select(static row => row.DurationFormatted).Distinct(StringComparer.Ordinal)
            .Select(text => TextWidth(text, FontFamily, bodyFontSize) + 20)
            .DefaultIfEmpty().Max());
        minimums[2] = Math.Max(minimums[2], 72);
        minimums[3] = Math.Max(minimums[3], 72);

        var numberLengths = new int[4];
        foreach (var row in sessions)
        {
            numberLengths[0] = Math.Max(numberLengths[0], row.MessageCountFormatted.Length);
            numberLengths[1] = Math.Max(numberLengths[1], row.ChatterCountFormatted.Length);
            numberLengths[2] = Math.Max(numberLengths[2], row.PeakViewersFormatted.Length);
            numberLengths[3] = Math.Max(numberLengths[3], row.AverageViewersFormatted.Length);
        }

        for (var index = 0; index < numberLengths.Length; index++)
        {
            minimums[index + 4] = Math.Max(minimums[index + 4],
                TextWidth(new string('0', numberLengths[index]), mono, bodyFontSize) + 20);
        }

        return minimums;
    }
}
