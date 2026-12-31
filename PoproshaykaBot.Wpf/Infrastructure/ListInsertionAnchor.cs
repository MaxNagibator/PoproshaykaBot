using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace PoproshaykaBot.Wpf.Infrastructure;

public static class ListInsertionAnchor
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(ListInsertionAnchor), new PropertyMetadata(false, OnChanged));

    public static readonly DependencyProperty PreservePartialRowProperty = DependencyProperty.RegisterAttached(
        "PreservePartialRow", typeof(bool), typeof(ListInsertionAnchor), new PropertyMetadata(false));

    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State", typeof(Anchor), typeof(ListInsertionAnchor));

    public static bool GetIsEnabled(DependencyObject target) => (bool)target.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject target, bool value) => target.SetValue(IsEnabledProperty, value);

    public static bool GetPreservePartialRow(DependencyObject target) => (bool)target.GetValue(PreservePartialRowProperty);
    public static void SetPreservePartialRow(DependencyObject target, bool value) => target.SetValue(PreservePartialRowProperty, value);

    internal static void Cancel(ListBox list)
    {
        (list.GetValue(StateProperty) as Anchor)?.Clear();
    }

    private static void OnChanged(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (target is not ListBox list)
        {
            return;
        }

        (list.GetValue(StateProperty) as Anchor)?.Detach();
        list.SetValue(StateProperty, e.NewValue is true ? new Anchor(list) : null);
    }

    private sealed class Anchor
    {
        private readonly ListBox _list;
        private (ScrollViewer Scroll, FrameworkElement Viewport, object Item, double Top)? _position;
        private DispatcherOperation? _restore;

        public Anchor(ListBox list)
        {
            _list = list;
            ((INotifyCollectionChanged)_list.Items).CollectionChanged += OnItemsChanged;
            _list.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnScrollChanged));
            _list.PreviewMouseWheel += OnPointerInput;
            _list.PreviewMouseDown += OnPointerInput;
            _list.PreviewKeyDown += OnKeyDown;
            _list.IsVisibleChanged += OnVisibilityChanged;
        }

        public void Detach()
        {
            Clear();
            ((INotifyCollectionChanged)_list.Items).CollectionChanged -= OnItemsChanged;
            _list.RemoveHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnScrollChanged));
            _list.PreviewMouseWheel -= OnPointerInput;
            _list.PreviewMouseDown -= OnPointerInput;
            _list.PreviewKeyDown -= OnKeyDown;
            _list.IsVisibleChanged -= OnVisibilityChanged;
        }

        public void Clear()
        {
            CancelRestore();
            _position = null;
        }

        private void CancelRestore()
        {
            _restore?.Abort();
            _restore = null;
        }

        private void OnPointerInput(object sender, MouseEventArgs e) => CancelRestore();
        private void OnKeyDown(object sender, KeyEventArgs e) => CancelRestore();
        private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => Clear();

        private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (_restore is not null || e.OriginalSource is not ScrollViewer scroll
                || !ReferenceEquals(scroll.TemplatedParent, _list))
            {
                return;
            }

            Remember(scroll);
        }

        private void Remember(ScrollViewer scroll)
        {
            _position = null;
            if (scroll.VerticalOffset <= 0 || !_list.IsVisible
                || scroll.Template.FindName("PART_ScrollContentPresenter", scroll) is not FrameworkElement viewport
                || FindItemsHost(viewport) is not { } panel)
            {
                return;
            }

            var partial = GetPreservePartialRow(_list);
            foreach (var row in panel.Children.OfType<ListBoxItem>())
            {
                var top = row.TranslatePoint(default, viewport).Y;
                var bottom = top + row.ActualHeight;
                if (bottom <= 0 || top >= viewport.ActualHeight
                    || !partial && (top < -0.5 || bottom > viewport.ActualHeight + 0.5)
                    || _list.ItemContainerGenerator.ItemFromContainer(row) is not { } item
                    || ReferenceEquals(item, DependencyProperty.UnsetValue))
                {
                    continue;
                }

                if (_position is not { } previous || top < previous.Top)
                {
                    _position = (scroll, viewport, item, top);
                }
            }
        }

        private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            // Лента донатов убирает старейшую запись сразу после вставки новой.
            if (e.Action == NotifyCollectionChangedAction.Remove
                && _restore is not null && e.OldStartingIndex == _list.Items.Count)
            {
                return;
            }

            if (e.Action != NotifyCollectionChangedAction.Add)
            {
                Clear();
                return;
            }

            if (_restore is null && _position is not null)
            {
                _restore = _list.Dispatcher.InvokeAsync(() => Restore(allowRealization: true), DispatcherPriority.ContextIdle);
            }
        }

        private void Restore(bool allowRealization)
        {
            _restore = null;
            if (_position is not { } anchor || !_list.IsVisible || !_list.Items.Contains(anchor.Item))
            {
                return;
            }

            if (_list.ItemContainerGenerator.ContainerFromItem(anchor.Item) is ListBoxItem row
                && anchor.Viewport.IsAncestorOf(row))
            {
                var delta = row.TranslatePoint(default, anchor.Viewport).Y - anchor.Top;
                if (Math.Abs(delta) > 0.5)
                {
                    anchor.Scroll.ScrollToVerticalOffset(anchor.Scroll.VerticalOffset + delta);
                }

                return;
            }

            if (allowRealization)
            {
                _list.ScrollIntoView(anchor.Item);
                _restore = _list.Dispatcher.InvokeAsync(() => Restore(allowRealization: false), DispatcherPriority.ContextIdle);
            }
        }

        private static Panel? FindItemsHost(DependencyObject node)
        {
            if (node is Panel { IsItemsHost: true } host)
            {
                return host;
            }

            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++)
            {
                if (FindItemsHost(VisualTreeHelper.GetChild(node, index)) is { } child)
                {
                    return child;
                }
            }

            return null;
        }
    }
}
