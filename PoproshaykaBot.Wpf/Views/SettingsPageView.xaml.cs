using PoproshaykaBot.Wpf.ViewModels;
using KeepShell.Views.Controls;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.ViewModels.Settings;
using PoproshaykaBot.Wpf.Views.Settings;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace PoproshaykaBot.Wpf.Views;

public partial class SettingsPageView : UserControl, IView<SettingsPageViewModel>
{
    private const double BlockTopPadding = 12;

    private readonly List<(string Key, FrameworkElement Element)> _blocks = [];
    private readonly HashSet<ItemContainerGenerator> _railGenerators = [];

    private SettingsSectionList? _sections;
    private string? _blocksSectionKey;
    private bool _automationRefreshPending;
    private bool _restoringScroll;
    private DispatcherOperation? _revealKeyboardFocus;

    public SettingsPageView()
    {
        InitializeComponent();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;
        DataContextChanged += OnDataContextChanged;
        SectionsHost.ItemContainerGenerator.StatusChanged += OnItemContainersStatusChanged;
    }

    private static void Collect(DependencyObject root, List<(string Key, FrameworkElement Element)> blocks)
    {
        if (root is UIElement { Visibility: not Visibility.Visible })
        {
            return;
        }

        if (root is FrameworkElement element && SettingsBlock.GetKey(element) is { Length: > 0 } key)
        {
            blocks.Add((key, element));
        }

        var count = VisualTreeHelper.GetChildrenCount(root);

        for (var index = 0; index < count; index++)
        {
            Collect(VisualTreeHelper.GetChild(root, index), blocks);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachSections();
        ApplyRailAutomationIds();
        ScheduleAutomationRefresh();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachSections();
        DetachRailAutomationIds();
        ClearBlocksCache();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        DetachSections();
        DetachRailAutomationIds();
        ClearBlocksCache();

        if (IsLoaded)
        {
            AttachSections();
            ScheduleAutomationRefresh();
        }
    }

    private void OnItemContainersStatusChanged(object? sender, EventArgs e)
    {
        if (SectionsHost.ItemContainerGenerator.Status == GeneratorStatus.ContainersGenerated)
        {
            ClearBlocksCache();
        }
    }

    private void ClearBlocksCache()
    {
        _revealKeyboardFocus?.Abort();
        _revealKeyboardFocus = null;
        _blocks.Clear();
        _blocksSectionKey = null;
    }

    private void AttachSections()
    {
        if (_sections is not null || DataContext is not SettingsPageViewModel viewModel)
        {
            return;
        }

        _sections = viewModel.Sections;
        _sections.ChildActivated += OnChildActivated;
        _sections.PropertyChanged += OnSectionsPropertyChanged;

        if (IsVisible && _sections.SelectedChild is not null)
        {
            RestoreScroll();
        }
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible)
        {
            RevealableInputs.MaskAll(this);
            ClearBlocksCache();
        }
        else if (_sections is not null)
        {
            RestoreScroll();
            ScheduleAutomationRefresh();
        }
    }

    private void RestoreScroll()
    {
        if (_restoringScroll)
        {
            return;
        }

        // Первая разметка при возврате ещё показывает прежнее смещение.
        // ScrollChanged не должен менять выбор до перехода к нужному блоку.
        _restoringScroll = true;
        _ = Dispatcher.BeginInvoke(() =>
        {
            _restoringScroll = false;
            if (!IsVisible || _sections is null)
            {
                return;
            }

            if (_sections.SelectedChild is { } restored)
            {
                ScrollToBlock(restored);
            }
            else
            {
                VisibleSectionScroll()?.ScrollToTop();
            }
        }, DispatcherPriority.Loaded);
    }

    private ScrollViewer? VisibleSectionScroll()
    {
        for (var index = 0; index < SectionsHost.Items.Count; index++)
        {
            if (SectionsHost.ItemContainerGenerator.ContainerFromIndex(index) is ContentPresenter { IsVisible: true } item)
            {
                return SectionsHost.ItemTemplate.FindName("SectionScroll", item) as ScrollViewer;
            }
        }

        return null;
    }

    private void DetachSections()
    {
        if (_sections is null)
        {
            return;
        }

        _sections.ChildActivated -= OnChildActivated;
        _sections.PropertyChanged -= OnSectionsPropertyChanged;
        _sections = null;
    }

    private void OnSectionsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsSectionList.NoMatches) && _sections is { } sections
            && !string.Equals(SectionRail.SearchText, sections.Query, StringComparison.Ordinal))
        {
            SectionRail.SetCurrentValue(SettingsRail.SearchTextProperty, sections.Query);
        }

        if (e.PropertyName == nameof(SettingsSectionList.Selected))
        {
            ClearBlocksCache();
            ScheduleAutomationRefresh();
        }
    }

    private void OnChildActivated(object? sender, SettingsSubsection child)
    {
        ScrollToBlock(child);
    }

    private void ScrollToBlock(SettingsSubsection child)
    {
        if (!IsVisible || _sections?.Selected is not { } section)
        {
            return;
        }

        SectionsHost.UpdateLayout();

        if (VisibleSectionScroll() is not { } scroll || FindBlock($"{section.Key}/{child.Key}") is not { } element)
        {
            return;
        }

        var top = element.TransformToAncestor(scroll).Transform(default).Y + scroll.VerticalOffset;

        scroll.ScrollToVerticalOffset(Math.Max(0, top - BlockTopPadding));
    }

    private FrameworkElement? FindBlock(string key)
    {
        foreach (var (blockKey, element) in Blocks())
        {
            if (element.IsVisible && string.Equals(blockKey, key, StringComparison.Ordinal))
            {
                return element;
            }
        }

        return null;
    }

    private IReadOnlyList<(string Key, FrameworkElement Element)> Blocks()
    {
        var selectedKey = (DataContext as SettingsPageViewModel)?.Sections.Selected?.Key;
        if (!string.Equals(_blocksSectionKey, selectedKey, StringComparison.Ordinal))
        {
            _blocks.Clear();
            _blocksSectionKey = selectedKey;
        }

        if (_blocks.Count == 0 && selectedKey is not null)
        {
            Collect(SectionsHost, _blocks);
        }

        return _blocks;
    }

    private void SectionScroll_OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is ScrollViewer { IsVisible: true, VerticalOffset: > 0 } scroll)
        {
            scroll.ScrollToTop();
        }
    }

    private void SectionScroll_OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_restoringScroll || sender is not ScrollViewer { IsVisible: true } scroll
            || !ReferenceEquals(scroll, e.OriginalSource)
            || _sections is not { Selected: { Children.Count: > 0 } section })
        {
            return;
        }

        var offset = scroll.VerticalOffset;
        var prefix = $"{section.Key}/";
        var tops = new List<(string Key, double Top)>();

        foreach (var (key, element) in Blocks())
        {
            if (element.IsVisible && key.StartsWith(prefix, StringComparison.Ordinal))
            {
                tops.Add((key[prefix.Length..], element.TransformToAncestor(scroll).Transform(default).Y + offset));
            }
        }

        var atBottom = scroll.ScrollableHeight > 0 && offset >= scroll.ScrollableHeight - 1;
        var visible = SettingsBlock.VisibleAt(tops, offset, atBottom);

        if (section.FindChild(visible) is { } child && !ReferenceEquals(_sections.SelectedChild, child))
        {
            _sections.SelectedChild = child;
        }
    }

    private void SuppressAutoScroll(object sender, RequestBringIntoViewEventArgs e)
    {
        if (e.OriginalSource is not TextBox)
        {
            e.Handled = true;
        }
    }

    private void SectionScroll_OnGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        _revealKeyboardFocus?.Abort();
        _revealKeyboardFocus = null;
        if (InputManager.Current.MostRecentInputDevice is MouseDevice
            || sender is not ScrollViewer scroll || e.NewFocus is not FrameworkElement target)
        {
            return;
        }

        _revealKeyboardFocus = Dispatcher.InvokeAsync(() =>
        {
            _revealKeyboardFocus = null;
            if (!ReferenceEquals(target, Keyboard.FocusedElement) || !scroll.IsVisible
                || !target.IsVisible || !scroll.IsAncestorOf(target)
                || scroll.Template.FindName("PART_ScrollContentPresenter", scroll) is not FrameworkElement viewport)
            {
                return;
            }

            var reveal = target;
            for (var parent = VisualTreeHelper.GetParent(target); parent is not null && parent != viewport;
                 parent = VisualTreeHelper.GetParent(parent))
            {
                if (parent is FrameworkElement row && parent is SettingRowPanel or NumericSettingField
                    && row.ActualHeight <= viewport.ActualHeight)
                {
                    reveal = row;
                    break;
                }
            }

            var bounds = reveal.TransformToAncestor(viewport).TransformBounds(new Rect(reveal.RenderSize));
            var delta = bounds.Height > viewport.ActualHeight || bounds.Top < 0
                ? bounds.Top
                : Math.Max(0, bounds.Bottom - viewport.ActualHeight);
            if (Math.Abs(delta) > 0.5)
            {
                scroll.ScrollToVerticalOffset(scroll.VerticalOffset + delta);
            }
        }, DispatcherPriority.Loaded);
    }

    private void OnRailContainersStatusChanged(object? sender, EventArgs e)
    {
        if (sender is ItemContainerGenerator { Status: GeneratorStatus.ContainersGenerated })
        {
            ScheduleAutomationRefresh();
        }
    }

    private void ScheduleAutomationRefresh()
    {
        if (_automationRefreshPending)
        {
            return;
        }

        _automationRefreshPending = true;
        _ = Dispatcher.BeginInvoke(() =>
        {
            _automationRefreshPending = false;
            if (IsLoaded)
            {
                ApplyRailAutomationIds();
                RefreshSectionAutomation();
            }
        }, DispatcherPriority.Loaded);
    }

    private void RefreshSectionAutomation()
    {
        if (!IsVisible || UIElementAutomationPeer.FromElement(SectionsHost)?.GetChildren() is not { } items)
        {
            return;
        }

        // UI Automation могла обойти свёрнутый раздел до первого показа.
        // У его ItemAutomationPeer тогда остался пустой список дочерних полей.
        foreach (var item in items.OfType<ItemAutomationPeer>())
        {
            if (SectionsHost.ItemContainerGenerator.ContainerFromItem(item.Item) is UIElement { IsVisible: true })
            {
                item.ResetChildrenCache();
            }
        }
    }

    private void ApplyRailAutomationIds()
    {
        ApplyRailAutomationIdsRecursive(SectionRail, currentSectionKey: null);
    }

    private void ApplyRailAutomationIdsRecursive(DependencyObject root, string? currentSectionKey)
    {
        if (root is ItemsControl itemsControl && _railGenerators.Add(itemsControl.ItemContainerGenerator))
        {
            itemsControl.ItemContainerGenerator.StatusChanged += OnRailContainersStatusChanged;
        }

        if (root is FrameworkElement { DataContext: SettingsSection { Key.Length: > 0 } section })
        {
            currentSectionKey = section.Key;
        }

        if (root is TextBox searchBox
            && string.IsNullOrEmpty(AutomationProperties.GetAutomationId(searchBox)))
        {
            AutomationProperties.SetAutomationId(searchBox, "SettingsSearchBox");
        }
        else if (root is Button button)
        {
            if (button.DataContext is SettingsSection { Key.Length: > 0 } itemSection)
            {
                SetAutomationIdIfDifferent(button, $"SettingsSection_{itemSection.Key}");
            }
            else if (button.DataContext is SettingsSubsection { Key.Length: > 0 } subsection
                     && !string.IsNullOrEmpty(currentSectionKey))
            {
                SetAutomationIdIfDifferent(button, $"SettingsSubsection_{currentSectionKey}_{subsection.Key}");
            }
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            ApplyRailAutomationIdsRecursive(VisualTreeHelper.GetChild(root, index), currentSectionKey);
        }
    }

    private void DetachRailAutomationIds()
    {
        foreach (var generator in _railGenerators)
        {
            generator.StatusChanged -= OnRailContainersStatusChanged;
        }

        _railGenerators.Clear();
    }

    private static void SetAutomationIdIfDifferent(DependencyObject element, string automationId)
    {
        if (!string.Equals(AutomationProperties.GetAutomationId(element), automationId, StringComparison.Ordinal))
        {
            AutomationProperties.SetAutomationId(element, automationId);
        }
    }
}
