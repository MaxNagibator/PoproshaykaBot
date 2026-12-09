using System.ComponentModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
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

    private void OnConditionClick(object sender, MouseButtonEventArgs args)
    {
        if (args.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(ConditionChoices, source) is ListBoxItem)
            CloseConditionChoices();
    }

    private void OnConditionKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key is Key.Enter or Key.Escape)
        {
            CloseConditionChoices();
            args.Handled = true;
        }
    }

    private void CloseConditionChoices()
    {
        if (DataContext is not AutoMessagesPageViewModel page) return;
        page.IsChoosingCondition = false;
        if (ConditionToggle.IsVisible) ConditionToggle.Focus();
        else BroadcastName.Focus();
    }

    private void OnPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(AutoMessagesPageViewModel.SelectedBroadcast))
        {
            ShowSelectedRule(BroadcastRows);
            ContentScroll.ScrollToTop();
        }

        if (args.PropertyName == nameof(AutoMessagesPageViewModel.IsChoosingCondition) && sender is AutoMessagesPageViewModel { IsChoosingCondition: true })
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (ConditionChoices.IsVisible) ConditionChoices.BringIntoView();
            }));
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
