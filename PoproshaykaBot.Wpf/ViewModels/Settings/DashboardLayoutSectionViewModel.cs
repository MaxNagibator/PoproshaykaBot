using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KeepShell.Bootstrap;
using PoproshaykaBot.Core.Dashboard;
using PoproshaykaBot.Core.Settings.Stores;
using PoproshaykaBot.Core.Settings.Ui;
using PoproshaykaBot.Wpf.Bootstrap;
using PoproshaykaBot.Wpf.Infrastructure;
using PoproshaykaBot.Wpf.Infrastructure.Dashboard;
using PoproshaykaBot.Wpf.ViewModels.Tiles;
using System.Windows;

namespace PoproshaykaBot.Wpf.ViewModels.Settings;

public sealed partial class DashboardLayoutSectionViewModel : ObservableObject
{
    private const string NoRootNotice = "Эту раскладку нельзя править деревом: сетку не режет ни один сквозной шов. Сбросьте раскладку, чтобы начать заново.";
    private const string CrowdedColumnNotice = "Новой колонке при этом эталоне почти не остаётся ширины: плитки уже на минимуме. Возьмите эталон шире или уберите плитку.";
    private const string CrowdedRowNotice = "Новой строке при этом эталоне почти не остаётся высоты: плитки уже на минимуме. Возьмите эталон выше или уберите плитку.";

    private readonly Dictionary<string, TileMeta> _catalog;
    private readonly Dictionary<string, DashboardTileViewModel> _previewTiles = new(StringComparer.Ordinal);
    private readonly bool _navCollapsed;

    private DashboardLayoutDraft _draft = new(DashboardLayoutDefaults.Create());
    private IReadOnlyDictionary<string, DashboardTilePlacement> _placements = new Dictionary<string, DashboardTilePlacement>(StringComparer.Ordinal);
    private double _scale = 1;
    private bool _gridFromDraft;
    private int? _loadedRevision;

    [ObservableProperty]
    private string _notice = string.Empty;

    [ObservableProperty]
    private DashboardPreviewReference _reference;

    [ObservableProperty]
    private int _columnCount = DashboardLayoutDefaults.DefaultColumnCount;

    [ObservableProperty]
    private int _rowCount = DashboardLayoutDefaults.DefaultRowCount;

    public DashboardLayoutSectionViewModel(
        IEnumerable<DashboardTileViewModel> tiles,
        ISettingsStore? settings = null,
        DashboardLayoutStore? layoutStore = null)
    {
        ArgumentNullException.ThrowIfNull(tiles);

        _catalog = new(StringComparer.Ordinal);

        foreach (var tile in tiles)
        {
            _catalog[tile.TypeId] = new(tile.TypeId, tile.Title, tile.MaxWidth, tile.MaxHeight);
            _previewTiles[tile.TypeId] = new DashboardPreviewTileViewModel(tile);
        }

        _navCollapsed = settings?.GetBool(SettingsKeys.NavCollapsed) == true;

        References =
        [
            DashboardPreviewReference.Current(RestoreWindowSize(settings, layoutStore)),
            DashboardPreviewReference.WindowCompact,
            DashboardPreviewReference.Window1024,
            DashboardPreviewReference.Window1920,
        ];

        _reference = References[0];

        Refresh();
    }

    public event EventHandler? LayoutChanged;

    public event EventHandler? Edited;

    public IReadOnlyList<DashboardPreviewReference> References { get; }

    public PaneLayout? Pane { get; private set; }

    public IReadOnlyList<TileBand> Bands { get; private set; } = [];

    public bool Stacked { get; private set; }

    public Size ContentArea { get; private set; }

    public bool CanUndo => _draft.CanUndo;

    public bool CanEditTree => Pane is not null;

    public bool TreeEdited => _draft.Version > 0;

    public bool KeepDraftCollapsed => _draft.OwnsCollapsedState;

    public void AcceptSaved() => _draft.AcceptSaved();

    public double Scale
    {
        get => _scale;
        set
        {
            if (Math.Abs(_scale - value) < 0.0001 || value <= 0 || !double.IsFinite(value))
            {
                return;
            }

            _scale = value;

            OnPropertyChanged(nameof(Scale));
            OnPropertyChanged(nameof(ReferenceCaption));
        }
    }

    public string ReferenceCaption => Reference.Describe(Scale);

    public string StackNote => Stacked
        ? "При таком окне «Обзор» покажет плитки стопкой, одну под другой. Превью рисует саму раскладку, чтобы её можно было править."
        : string.Empty;

    public int MinColumnCount => DashboardLayoutDefaults.MinColumnCount;

    public int MaxColumnCount => DashboardLayoutDefaults.MaxColumnCount;

    public int MinRowCount => DashboardLayoutDefaults.MinRowCount;

    public int MaxRowCount => DashboardLayoutDefaults.MaxRowCount;

    public IReadOnlyList<int> MaxWidthPresets { get; } = [200, 300, 400, 500, 600, 800];

    public IReadOnlyList<int> MaxHeightPresets { get; } = [100, 150, 200, 250, 300, 400, 500];

    public IReadOnlyList<TileMeta> AvailablePalette { get; private set; } = [];

    public DashboardLayoutPreset ActivePreset { get; private set; } = DashboardLayoutPreset.Compact;

    public bool IsCompactPreset => ActivePreset == DashboardLayoutPreset.Compact;

    public bool IsWidePreset => ActivePreset == DashboardLayoutPreset.Wide;

    public bool IsRailAndChatsPreset => ActivePreset == DashboardLayoutPreset.RailAndChats;

    public TileMeta? Meta(string typeId)
    {
        return _catalog.GetValueOrDefault(typeId);
    }

    public DashboardTileSettings? Record(string typeId)
    {
        return _draft.Layout.Tiles.FirstOrDefault(tile => string.Equals(tile.TypeId, typeId, StringComparison.Ordinal));
    }

    public void LoadSettings(DashboardLayoutSettings? draft, int? revision = null)
    {
        if (revision.HasValue && revision == _loadedRevision && string.IsNullOrEmpty(Notice))
        {
            return;
        }

        _draft = new(draft is { Tiles.Count: > 0 } ? draft : DashboardLayoutDefaults.Create());

        Notice = string.Empty;

        Refresh();
        _loadedRevision = revision;
    }

    public DashboardLayoutSettings BuildLayout()
    {
        return _draft.Layout;
    }

    public void BeginGridGesture()
    {
        _draft.BeginGridGesture();
    }

    public void EndGridGesture()
    {
        _draft.EndGridGesture();
    }

    public bool Resize(IReadOnlyList<int> path, IReadOnlyList<double> weights)
    {
        if (!_draft.Resize(path, weights))
        {
            return false;
        }

        Committed();

        return true;
    }

    public void Move(IReadOnlyList<int> sourcePath, IReadOnlyList<int> targetPath, PaneSide side)
    {
        Report(_draft.Move(sourcePath, targetPath, side));
    }

    public void Add(string typeId, IReadOnlyList<int> targetPath, PaneSide side)
    {
        if (!_catalog.ContainsKey(typeId))
        {
            return;
        }

        Report(_draft.AddAt(typeId, targetPath, side));
    }

    public PaneLayout? PreviewMove(IReadOnlyList<int> sourcePath, IReadOnlyList<int> targetPath, PaneSide side)
    {
        var root = _draft.Preview(pane => DashboardPaneEditor.TryMove(pane, sourcePath, targetPath, side, out var result) ? result : null);

        return root is null ? null : DashboardPaneBuilder.BuildTree(root, _placements);
    }

    public PaneLayout? PreviewAdd(string typeId, IReadOnlyList<int> targetPath, PaneSide side)
    {
        if (!_previewTiles.TryGetValue(typeId, out var previewTile))
        {
            return null;
        }

        var root = _draft.Preview(pane => DashboardLayoutDraft.Place(pane, targetPath, side, typeId));

        if (root is null)
        {
            return null;
        }

        var placements = new Dictionary<string, DashboardTilePlacement>(_placements, StringComparer.Ordinal);

        if (!placements.ContainsKey(typeId))
        {
            placements[typeId] = new(previewTile, 0, 0, 1, 1, null, null, null, null, false);
        }

        return DashboardPaneBuilder.BuildTree(root, placements);
    }

    public DashboardTileViewModel? PreviewTile(string typeId)
    {
        return _previewTiles.GetValueOrDefault(typeId);
    }

    public void Remove(IReadOnlyList<int> path)
    {
        switch (_draft.RemoveAt(path))
        {
            case DashboardRemoveStatus.Removed:
                Committed();
                return;

            case DashboardRemoveStatus.LastTile:
                Notice = "Нельзя убрать последнюю плитку. На панели должна остаться хотя бы одна.";
                return;

            default:
                Notice = "Эту плитку сейчас убрать нельзя.";
                return;
        }
    }

    public void SetMaxWidth(string typeId, int? value)
    {
        if (Record(typeId) is not { } record)
        {
            return;
        }

        record.MaxWidth = value;
        Committed();
    }

    public void SetMaxHeight(string typeId, int? value)
    {
        if (Record(typeId) is not { } record)
        {
            return;
        }

        record.MaxHeight = value;
        Committed();
    }

    [RelayCommand]
    private void Undo()
    {
        if (_draft.Undo())
        {
            Notice = string.Empty;
            Committed();

            return;
        }

        Notice = "Отменять нечего: это первое состояние панели с начала правки.";
    }

    [RelayCommand]
    private void ResetLayout()
    {
        _draft.ResetToDefaults();
        Notice = string.Empty;
        Committed();
    }

    [RelayCommand]
    private void ApplyPreset(DashboardLayoutPreset preset)
    {
        if (preset == DashboardLayoutPreset.Custom)
        {
            return;
        }

        _draft.ResetToPreset(preset);
        Notice = string.Empty;
        Committed();
    }

    private static Size RestoreWindowSize(ISettingsStore? settings, DashboardLayoutStore? layoutStore)
    {
        if (settings is not null)
        {
            var width = settings.GetDouble(SettingsKeys.WindowWidth);
            var height = settings.GetDouble(SettingsKeys.WindowHeight);

            if (width > 0 && height > 0)
            {
                return new(width, height);
            }
        }

        if (layoutStore?.LoadMainWindow() is { Width: > 0, Height: > 0 } saved)
        {
            var bounds = WinFormsPlacementImport.ToDeviceIndependent(saved, WinFormsPlacementImport.GetSystemScale());

            return new(bounds.Width, bounds.Height);
        }

        return DashboardPreviewReference.DefaultWindow;
    }

    partial void OnReferenceChanged(DashboardPreviewReference value)
    {
        Refresh();
        OnPropertyChanged(nameof(ReferenceCaption));
    }

    partial void OnColumnCountChanged(int value)
    {
        ApplyGridSize();
    }

    partial void OnRowCountChanged(int value)
    {
        ApplyGridSize();
    }

    private void ApplyGridSize()
    {
        if (_gridFromDraft)
        {
            return;
        }

        var version = _draft.Version;
        var columns = _draft.Layout.ColumnCount;
        var rows = _draft.Layout.RowCount;
        var hidden = _draft.SetGridSize(ColumnCount, RowCount);

        if (_draft.Version == version)
        {
            return;
        }

        Committed();

        if (hidden.Count > 0)
        {
            Notice = DashboardLayoutReconciler.DescribeHiddenTiles(hidden.Select(Title).ToList());

            return;
        }

        if (Crowded(_draft.Layout.ColumnCount > columns, _draft.Layout.RowCount > rows) is { Length: > 0 } crowded)
        {
            Notice = crowded;
        }
        else if (Pane is not null)
        {
            Notice = string.Empty;
        }
    }

    private string Crowded(bool widened, bool heightened)
    {
        if (Pane is not { } pane || (!widened && !heightened))
        {
            return string.Empty;
        }

        return FindCrowdedNotice(pane, ContentArea.Width, ContentArea.Height, widened, heightened);
    }

    private static string FindCrowdedNotice(
        PaneLayout pane,
        double availableWidth,
        double availableHeight,
        bool checkColumns,
        bool checkRows)
    {
        if (pane is not SplitPaneLayout split)
        {
            return string.Empty;
        }

        var alongColumns = split.Orientation == SplitOrientation.Columns;
        var hasEmpty = split.Children.Any(child => child.Pane is EmptyPaneLayout);

        if (hasEmpty)
        {
            if (alongColumns
                && checkColumns
                && availableWidth - split.MinWidth(DashboardPaneSurface.ScaledStarBandMinWidth) < DashboardPaneSurface.ScaledStarBandMinWidth)
            {
                return CrowdedColumnNotice;
            }

            if (!alongColumns
                && checkRows
                && availableHeight - split.MinHeight(DashboardPaneSurface.ScaledStarBandMinHeight) < DashboardPaneSurface.ScaledStarBandMinHeight)
            {
                return CrowdedRowNotice;
            }
        }

        var availableAlong = alongColumns ? availableWidth : availableHeight;
        var leafFloor = alongColumns
            ? DashboardPaneSurface.ScaledStarBandMinWidth
            : DashboardPaneSurface.ScaledStarBandMinHeight;
        var childExtents = AllocateExtents(split.Children, availableAlong, alongColumns, leafFloor);

        for (var index = 0; index < split.Children.Count; index++)
        {
            var childWidth = alongColumns ? childExtents[index] : availableWidth;
            var childHeight = alongColumns ? availableHeight : childExtents[index];

            if (FindCrowdedNotice(split.Children[index].Pane, childWidth, childHeight, checkColumns, checkRows) is { Length: > 0 } nested)
            {
                return nested;
            }
        }

        return string.Empty;
    }

    private static double[] AllocateExtents(
        IReadOnlyList<PaneLayoutSlot> children,
        double available,
        bool alongColumns,
        double leafFloor)
    {
        var count = children.Count;
        var extents = new double[count];
        var fixedChild = new bool[count];
        var mins = new double[count];
        var maxs = new double[count];
        var remaining = Math.Max(0, available);

        for (var i = 0; i < count; i++)
        {
            var slot = children[i];
            mins[i] = alongColumns ? slot.Pane.MinWidth(leafFloor) : slot.Pane.MinHeight(leafFloor);
            maxs[i] = alongColumns ? slot.Pane.Width.Max : slot.Pane.Height.Max;

            if (slot.SizesToContent)
            {
                fixedChild[i] = true;
                extents[i] = Math.Clamp(mins[i], mins[i], maxs[i]);
                remaining = Math.Max(0, remaining - extents[i]);
            }
        }

        while (true)
        {
            var totalWeight = 0.0;

            for (var i = 0; i < count; i++)
            {
                if (!fixedChild[i])
                {
                    totalWeight += Math.Max(children[i].Weight, 0.0001);
                }
            }

            if (totalWeight <= 0)
            {
                break;
            }

            var clampedAny = false;

            for (var i = 0; i < count; i++)
            {
                if (fixedChild[i])
                {
                    continue;
                }

                var share = remaining * Math.Max(children[i].Weight, 0.0001) / totalWeight;

                if (share < mins[i])
                {
                    fixedChild[i] = true;
                    extents[i] = mins[i];
                    remaining = Math.Max(0, remaining - extents[i]);
                    clampedAny = true;
                }
                else if (share > maxs[i])
                {
                    fixedChild[i] = true;
                    extents[i] = maxs[i];
                    remaining = Math.Max(0, remaining - extents[i]);
                    clampedAny = true;
                }
            }

            if (!clampedAny)
            {
                for (var i = 0; i < count; i++)
                {
                    if (!fixedChild[i])
                    {
                        extents[i] = remaining * Math.Max(children[i].Weight, 0.0001) / totalWeight;
                    }
                }

                break;
            }
        }

        return extents;
    }

    private static bool IsCrowdedNotice(string notice)
    {
        return string.Equals(notice, CrowdedColumnNotice, StringComparison.Ordinal)
            || string.Equals(notice, CrowdedRowNotice, StringComparison.Ordinal);
    }

    private string Title(string typeId)
    {
        return _catalog.GetValueOrDefault(typeId)?.Title ?? typeId;
    }

    private bool IsPlaced(string typeId)
    {
        return Record(typeId) is { IsVisible: true };
    }

    private void Report(DashboardEditStatus status)
    {
        switch (status)
        {
            case DashboardEditStatus.Applied:
                Notice = string.Empty;
                Committed();
                return;

            case DashboardEditStatus.GridFull:
                Notice = "На панели больше нет места для ещё одного разреза. Перенесите плитку в другое место или уберите одну из соседних.";
                return;

            case DashboardEditStatus.Unavailable:
                Notice = NoRootNotice;
                return;

            default:
                Notice = "Плитку не получилось перенести на это место.";
                return;
        }
    }

    private void Committed()
    {
        // Даже правка предельного размера без изменения дерева требует нового
        // снимка при отмене или после слияния с раскладкой «Обзора».
        _loadedRevision = null;
        Refresh();
        Edited?.Invoke(this, EventArgs.Empty);
    }

    private void Refresh()
    {
        _gridFromDraft = true;

        ColumnCount = _draft.Layout.ColumnCount;
        RowCount = _draft.Layout.RowCount;

        _gridFromDraft = false;

        var model = DashboardPaneBuilder.Build(_draft.Layout, _previewTiles);

        foreach (var placement in model.Placements)
        {
            placement.Tile.IsCollapsed = placement.IsCollapsed;
            placement.Tile.IsCollapsedToStrip = false;
        }

        _placements = model.ByTypeId;
        Pane = model.Pane;
        Bands = model.Bands;
        ContentArea = Reference.ContentArea(_navCollapsed);
        Stacked = DashboardPaneSurface.ShouldStack(ContentArea.Width, Pane);

        DashboardPaneBuilder.ApplyCollapsedStrips(Pane, Stacked);

        AvailablePalette = _catalog.Values.Where(meta => !IsPlaced(meta.TypeId)).ToList();
        ActivePreset = DashboardLayoutPresets.DetectPreset(_draft.Layout, _catalog.Keys.ToHashSet(StringComparer.Ordinal));

        if (Pane is null)
        {
            Notice = NoRootNotice;
        }
        else if (Crowded(widened: true, heightened: true) is { Length: > 0 } crowded)
        {
            Notice = crowded;
        }
        else if (IsCrowdedNotice(Notice))
        {
            Notice = string.Empty;
        }

        OnPropertyChanged(nameof(Pane));
        OnPropertyChanged(nameof(Bands));
        OnPropertyChanged(nameof(Stacked));
        OnPropertyChanged(nameof(StackNote));
        OnPropertyChanged(nameof(ContentArea));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanEditTree));
        OnPropertyChanged(nameof(AvailablePalette));
        OnPropertyChanged(nameof(ActivePreset));
        OnPropertyChanged(nameof(IsCompactPreset));
        OnPropertyChanged(nameof(IsWidePreset));
        OnPropertyChanged(nameof(IsRailAndChatsPreset));

        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }
}

public sealed record TileMeta(string TypeId, string Title, int? DefaultMaxWidth, int? DefaultMaxHeight);
