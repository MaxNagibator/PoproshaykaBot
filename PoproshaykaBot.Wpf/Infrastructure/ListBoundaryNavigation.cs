using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace PoproshaykaBot.Wpf.Infrastructure;

public static class ListBoundaryNavigation
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(ListBoundaryNavigation), new PropertyMetadata(false, OnChanged));

    public static bool GetIsEnabled(DependencyObject target) => (bool)target.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject target, bool value) => target.SetValue(IsEnabledProperty, value);

    private static void OnChanged(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (target is not ListBox list)
        {
            return;
        }

        list.PreviewKeyDown -= OnPreviewKeyDown;
        if (e.NewValue is true)
        {
            list.PreviewKeyDown += OnPreviewKeyDown;
        }
    }

    private static void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not ListBox list || e.Key is not (Key.Home or Key.End)
            || Keyboard.Modifiers != ModifierKeys.None || list.Items.IsEmpty
            || e.OriginalSource is not (ListBox or ListBoxItem))
        {
            return;
        }

        var index = e.Key == Key.Home ? 0 : list.Items.Count - 1;
        var item = list.Items[index];
        e.Handled = true;
        list.SetCurrentValue(Selector.SelectedItemProperty, item);
        list.ScrollIntoView(item);

        if (list.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem container)
        {
            container.Focus();
            return;
        }

        var previousFocus = Keyboard.FocusedElement;
        _ = list.Dispatcher.InvokeAsync(() =>
        {
            if (list.IsVisible && list.IsKeyboardFocusWithin
                && ReferenceEquals(previousFocus, Keyboard.FocusedElement)
                && ReferenceEquals(item, list.SelectedItem)
                && list.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem realized)
            {
                realized.Focus();
            }
        }, DispatcherPriority.Loaded);
    }
}
