using System.ComponentModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;
using KeepShell.Views;
using PoproshaykaBot.Wpf.ViewModels;

namespace PoproshaykaBot.Wpf.Views;

public partial class AutoMessagesPageView : UserControl, IView<AutoMessagesPageViewModel>
{
    public AutoMessagesPageView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            Observe(DataContext as AutoMessagesPageViewModel, true);
            ShowSelectedRule(RulesList);
        };
        Unloaded += (_, _) => Observe(DataContext as AutoMessagesPageViewModel, false);
        DataContextChanged += (_, args) =>
        {
            Observe(args.OldValue as AutoMessagesPageViewModel, false);
            Observe(args.NewValue as AutoMessagesPageViewModel, IsLoaded);
        };
    }

    private void Observe(AutoMessagesPageViewModel? page, bool attach)
    {
        if (page is null)
        {
            return;
        }

        page.PropertyChanged -= OnPropertyChanged;
        if (attach)
        {
            page.PropertyChanged += OnPropertyChanged;
        }
    }

    private void OnBroadcastMenuClick(object sender, RoutedEventArgs args)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.IsOpen = true;
        }
    }

    private void OnBroadcastSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (DataContext is not AutoMessagesPageViewModel page || BroadcastRows.SelectedItem is not ScheduledBroadcastItemViewModel row
            || ReferenceEquals(page.ListedBroadcast, row)) return;

        // Подтверждение и возможный откат выбора выполняются после транзакции Selector.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(() =>
        {
            if (!IsLoaded || !ReferenceEquals(DataContext, page) || !ReferenceEquals(BroadcastRows.SelectedItem, row)) return;
            if (!page.TrySelectBroadcast(row)) BroadcastRows.GetBindingExpression(ListBox.SelectedItemProperty)?.UpdateTarget();
        }));
    }

    private void OnRuleSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (sender is ListBox list && ReferenceEquals(args.Source, list))
        {
            ShowSelectedRule(list);
        }
    }

    private void ShowSelectedRule(ListBox list)
    {
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (list.IsLoaded && list.SelectedItem is { } selected)
            {
                list.ScrollIntoView(selected);
            }
        }));
    }

    private void OnPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(AutoMessagesPageViewModel.SelectedBroadcast))
        {
            if (sender is AutoMessagesPageViewModel { IsBroadcast: true }) ShowSelectedRule(BroadcastRows);
            ContentScroll.ScrollToTop();
        }

        if (args.PropertyName != nameof(AutoMessagesPageViewModel.Notice) || sender is not AutoMessagesPageViewModel { Notice: not null })
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            var peer = UIElementAutomationPeer.FromElement(NoticeText)
                ?? UIElementAutomationPeer.CreatePeerForElement(NoticeText);
            peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }));
    }
}
