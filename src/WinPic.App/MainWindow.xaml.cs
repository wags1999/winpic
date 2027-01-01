using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Media.Core;
using Windows.Storage.Pickers;
using Windows.System;
using WinPic.App.Controls;
using WinPic.App.Dialogs;
using WinPic.App.Services;
using WinPic.App.ViewModels;
using WinPic.Core.Models;
using WinPic.Core.Services;
using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;

namespace WinPic.App;

public sealed partial class MainWindow : Window
{
    private sealed class RowContainerVisual
    {
        public required Grid RootHost { get; init; }
        public required Button HeaderButton { get; init; }
        public required FontIcon Chevron { get; init; }
        public required TextBlock TitleText { get; init; }
        public required TextBlock CountText { get; init; }
        public required Grid MediaStripGrid { get; init; }
        public List<MediaTileControl> PooledTiles { get; } = new();
        public int ConfiguredColumns { get; set; }
        public int BoundRowIndex { get; set; } = -1;
        public MediaGroupBucket? CurrentHeaderGroup { get; set; }
    }

    private readonly MainViewModel _vm;
    private CancellationTokenSource? _viewerLoadCts;
    private CancellationTokenSource? _hydrationCts;
    private readonly Dictionary<MediaTileControl, MediaIndexSlot> _realizedTiles = new();
    private readonly HashSet<MediaTileControl> _pendingHydrationTiles = new();
    private readonly Dictionary<int, RowContainerVisual> _activeRowVisuals = new();
    private readonly Stack<RowContainerVisual> _recycledRowPool = new();
    private List<GalleryVisualRow> _galleryRows = [];
    private int _currentColumnCount = 4;
    private double _currentContentWidth = 800;
    private bool _updatingVisibleRows;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _scrollSettleTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _microBatchTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _scrollTooltipHideTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _tileSizeDebounceTimer;
    private int _currentDecodedWidth;
    private int _currentDecodedHeight;
    private bool _suppressFilterEvents;
    private bool _isDeleteDialogOpen;
    private bool _isFastScrolling;
    private double _lastScrollOffset;
    private long _lastScrollTimestamp;
    private IReadOnlyList<FaceRegionItem> _viewerFaces = [];

    private static readonly GalleryViewMode[] AllViewModeMenuOptions =
    [
        GalleryViewMode.Thumbnails,
        GalleryViewMode.ThumbnailsWithDateTaken,
        GalleryViewMode.ThumbnailsWithDateModified,
        GalleryViewMode.ThumbnailsWithFileSize,
        GalleryViewMode.ThumbnailsWithImageSize,
        GalleryViewMode.ThumbnailsWithRating,
        GalleryViewMode.ThumbnailsWithCaption,
        GalleryViewMode.ThumbnailsWithFileName,
        GalleryViewMode.Details
    ];

    private static readonly MediaGroupBy[] AllGroupByMenuOptions =
    [
        MediaGroupBy.Auto,
        MediaGroupBy.DateTaken,
        MediaGroupBy.MonthTaken,
        MediaGroupBy.YearTaken,
        MediaGroupBy.TimeTaken,
        MediaGroupBy.FileSize,
        MediaGroupBy.ImageSize,
        MediaGroupBy.Orientation,
        MediaGroupBy.FileType,
        MediaGroupBy.MediaType,
        MediaGroupBy.Rating,
        MediaGroupBy.Flag,
        MediaGroupBy.Folder,
        MediaGroupBy.Tag,
        MediaGroupBy.People,
        MediaGroupBy.Geotag,
        MediaGroupBy.Camera,
        MediaGroupBy.None
    ];

    public MainWindow(MainViewModel viewModel)
    {
        _vm = viewModel;
        InitializeComponent();

        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        try
        {
            var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
            if (File.Exists(icoPath)) AppWindow.SetIcon(icoPath);
            var pngPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.png");
            if (File.Exists(pngPath)) TitleBarIcon.Source = new BitmapImage(new Uri(pngPath));
        }
        catch { }

        _vm.SetUiDispatcher(
            action => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () => action()),
            action => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => action()));

        _scrollSettleTimer = DispatcherQueue.CreateTimer();
        _scrollSettleTimer.Interval = TimeSpan.FromMilliseconds(110);
        _scrollSettleTimer.IsRepeating = false;
        _scrollSettleTimer.Tick += (_, _) =>
        {
            _isFastScrolling = false;
            _ = HydratePendingTilesAsync();
        };

        _microBatchTimer = DispatcherQueue.CreateTimer();
        _microBatchTimer.Interval = TimeSpan.FromMilliseconds(22);
        _microBatchTimer.IsRepeating = false;
        _microBatchTimer.Tick += (_, _) =>
        {
            if (!_isFastScrolling)
            {
                _ = HydratePendingTilesAsync();
            }
        };

        _scrollTooltipHideTimer = DispatcherQueue.CreateTimer();
        _scrollTooltipHideTimer.Interval = TimeSpan.FromMilliseconds(950);
        _scrollTooltipHideTimer.IsRepeating = false;
        _scrollTooltipHideTimer.Tick += (_, _) => ScrollGroupTooltip.Visibility = Visibility.Collapsed;

        _tileSizeDebounceTimer = DispatcherQueue.CreateTimer();
        _tileSizeDebounceTimer.Interval = TimeSpan.FromMilliseconds(75);
        _tileSizeDebounceTimer.IsRepeating = false;
        _tileSizeDebounceTimer.Tick += (_, _) => RebuildGalleryRows();

        FoldersListView.ItemsSource = _vm.VisibleFolders;

        SidebarSplitter.CoordinateReference = RootGrid;
        SidebarSplitter.GetCurrentWidth = () => SidebarColumn.ActualWidth > 0 ? SidebarColumn.ActualWidth : SidebarColumn.Width.Value;
        SidebarSplitter.ApplyWidth = w => SidebarColumn.Width = new GridLength(Math.Round(w));
        SidebarSplitter.DragCompleted = w => _ = _vm.SaveLeftSidebarWidthAsync(Math.Round(w));

        RebuildViewModeToolbarFlyout();
        UpdateViewModeLabel();
        RebuildGroupByToolbarFlyout();
        UpdateGroupByLabel();

        _vm.PropertyChanged += OnViewModelPropertyChanged;
        _vm.ViewerItemChanged += OnViewerItemChanged;
        _vm.SlotsReloaded += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            SyncGalleryViewMode();
            UpdateGalleryVisibility();
        });
        _vm.GroupOptionsChanged += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            UpdateGroupByLabel();
            RebuildGroupByToolbarFlyout();
        });
        _vm.ViewModeChanged += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            UpdateViewModeLabel();
            RebuildViewModeToolbarFlyout();
            RebuildGalleryRows();
        });
        _vm.MediaDetailsUpdated += (_, item) => DispatcherQueue.TryEnqueue(() =>
        {
            foreach (var tile in _realizedTiles.Keys)
            {
                if (tile.MediaId == item.MediaId)
                {
                    tile.UpdateMetadata(item);
                }
            }
        });
        _vm.MediaThumbnailInvalidated += (_, mediaId) => DispatcherQueue.TryEnqueue(() =>
        {
            foreach (var tile in _realizedTiles.Keys)
            {
                if (tile.MediaId == mediaId)
                {
                    tile.ReloadThumbnail();
                }
            }
        });
        _vm.SelectionChanged += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            UpdateTileSelectionVisuals();
            UpdateInspector();
            if (!_vm.IsViewerMode && _vm.SelectedIndex >= 0)
            {
                ScrollGalleryIndexIntoView(_vm.SelectedIndex);
            }
        });
        _vm.FiltersChanged += (_, _) => DispatcherQueue.TryEnqueue(UpdateFilterChipsUi);
        _vm.SidebarUpdated += (_, _) => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_vm.SelectedFolderId.HasValue &&
                (FoldersListView.SelectedItem as FolderNode)?.FolderId != _vm.SelectedFolderId.Value)
            {
                var match = _vm.VisibleFolders.FirstOrDefault(f => f.FolderId == _vm.SelectedFolderId.Value);
                if (match is not null) FoldersListView.SelectedItem = match;
            }
            if (BrowseTagsListView is not null)
            {
                BrowseTagsListView.ItemsSource = _vm.TagHierarchy;
            }
        });

        Closed += (_, _) =>
        {
            _scrollSettleTimer.Stop();
            _microBatchTimer.Stop();
            _scrollTooltipHideTimer.Stop();
            _tileSizeDebounceTimer.Stop();
            _hydrationCts?.Cancel();
            _hydrationCts?.Dispose();
            _vm.Dispose();
        };
        _ = InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        try
        {
            await _vm.InitializeAsync();
            DispatcherQueue.TryEnqueue(() =>
            {
                UpdateGalleryVisibility();
                SyncStatusBar();
            });
        }
        catch (Exception ex)
        {
            DispatcherQueue.TryEnqueue(() => StatusBarText.Text = $"Initialization error: {ex.Message}");
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            switch (e.PropertyName)
            {
                case nameof(MainViewModel.StatusText):
                case nameof(MainViewModel.IndexingStatusText):
                case nameof(MainViewModel.MetadataSyncStatusText):
                case nameof(MainViewModel.IsIndexing):
                    SyncStatusBar();
                    break;
                case nameof(MainViewModel.IsViewerMode):
                case nameof(MainViewModel.IsEmptyLibrary):
                case nameof(MainViewModel.IsLoadingLibrary):
                    UpdateGalleryVisibility();
                    break;
                case nameof(MainViewModel.ActiveHeaderTitle):
                    HeaderTitleText.Text = _vm.ActiveHeaderTitle;
                    break;
                case nameof(MainViewModel.SelectedMedia):
                case nameof(MainViewModel.SelectedCount):
                    UpdateInspector();
                    break;
                case nameof(MainViewModel.SelectedMediaId):
                    UpdateTileSelectionVisuals();
                    break;
                case nameof(MainViewModel.IsInspectorVisible):
                    InspectorColumn.Width = _vm.IsInspectorVisible ? new GridLength(305) : new GridLength(0);
                    InspectorPane.Visibility = _vm.IsInspectorVisible ? Visibility.Visible : Visibility.Collapsed;
                    InspectorToggle.IsChecked = _vm.IsInspectorVisible;
                    break;
                case nameof(MainViewModel.LeftSidebarWidth):
                    SidebarColumn.Width = new GridLength(Math.Clamp(_vm.LeftSidebarWidth, 150, 520));
                    break;
                case nameof(MainViewModel.SortDirection):
                    SortDirIcon.Glyph = _vm.SortDirection == SortDirection.Descending ? "\uE74B" : "\uE74A";
                    break;
            }
        });
    }

    private void UpdateGalleryVisibility()
    {
        if (_vm.IsLoadingLibrary)
        {
            LoadingLibraryPanel.Visibility = Visibility.Visible;
            LoadingLibraryRing.IsActive = true;
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            GalleryScrollViewer.Visibility = Visibility.Collapsed;
            ViewerPanel.Visibility = Visibility.Collapsed;
        }
        else if (_vm.IsViewerMode)
        {
            ScrollGroupTooltip.Visibility = Visibility.Collapsed;
            LoadingLibraryPanel.Visibility = Visibility.Collapsed;
            LoadingLibraryRing.IsActive = false;
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            GalleryScrollViewer.Visibility = Visibility.Collapsed;
            ViewerPanel.Visibility = Visibility.Visible;
        }
        else if (_vm.IsEmptyLibrary && _vm.Slots.Count == 0 && !_vm.HasActiveFacetFilters)
        {
            LoadingLibraryPanel.Visibility = Visibility.Collapsed;
            LoadingLibraryRing.IsActive = false;
            EmptyStatePanel.Visibility = Visibility.Visible;
            GalleryScrollViewer.Visibility = Visibility.Collapsed;
            ViewerPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            LoadingLibraryPanel.Visibility = Visibility.Collapsed;
            LoadingLibraryRing.IsActive = false;
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            GalleryScrollViewer.Visibility = Visibility.Visible;
            ViewerPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void SyncStatusBar()
    {
        StatusBarText.Text = _vm.StatusText;
        IndexingStatusText.Text = _vm.IndexingStatusText;
        MetadataSyncStatusText.Text = _vm.MetadataSyncStatusText;
        IndexingRing.IsActive = _vm.IsIndexing;
        IndexingRing.Visibility = _vm.IsIndexing ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateInspector()
    {
        if (_vm.SelectedCount > 1)
        {
            MultiSelectBanner.Visibility = Visibility.Visible;
            MultiSelectBannerText.Text = $"{_vm.SelectedCount:N0} items selected — ratings, flags, tags, location, and date adjustments apply to all selected items.";
        }
        else
        {
            MultiSelectBanner.Visibility = Visibility.Collapsed;
        }

        var item = _vm.SelectedMedia;
        if (item is null)
        {
            InspectorEmptyText.Visibility = Visibility.Visible;
            InspectorContent.Visibility = Visibility.Collapsed;
            return;
        }

        InspectorEmptyText.Visibility = Visibility.Collapsed;
        InspectorContent.Visibility = Visibility.Visible;

        InspectorFileName.Text = item.FileName;
        InspectorSubline.Text = $"{item.FormattedDimensions} · {item.FormattedFileSize} · {item.MediaType}";
        CaptionTextBox.Text = item.Caption;
        SelectedTagsList.ItemsSource = item.Tags;

        LocationNameBox.Text = item.LocationName;
        LatBox.Text = item.Latitude.HasValue ? item.Latitude.Value.ToString("F5", CultureInfo.InvariantCulture) : string.Empty;
        LonBox.Text = item.Longitude.HasValue ? item.Longitude.Value.ToString("F5", CultureInfo.InvariantCulture) : string.Empty;

        InspectorDateTaken.Text = $"Taken: {item.DateTakenLocal:yyyy-MM-dd HH:mm:ss}";
        InspectorCamera.Text = string.IsNullOrEmpty(item.CameraMakeModel)
            ? string.Empty
            : $"Camera: {item.CameraMakeModel}" + (string.IsNullOrEmpty(item.LensModel) ? string.Empty : $" ({item.LensModel})");
        InspectorCamera.Visibility = string.IsNullOrEmpty(InspectorCamera.Text) ? Visibility.Collapsed : Visibility.Visible;

        InspectorExposure.Text = item.ExposureSummary;
        InspectorExposure.Visibility = string.IsNullOrEmpty(item.ExposureSummary) ? Visibility.Collapsed : Visibility.Visible;

        if (item.MediaType == MediaType.Video)
        {
            var fpsText = item.FrameRate > 0 ? $" · {item.FrameRate:F2} fps" : string.Empty;
            var brText = item.BitrateKbps > 0 ? $" · {item.BitrateKbps:N0} kbps" : string.Empty;
            InspectorVideoInfo.Text = $"Video: {item.FormattedDuration} · {item.VideoCodec}/{item.AudioCodec}{fpsText}{brText}";
            InspectorVideoInfo.Visibility = Visibility.Visible;
        }
        else
        {
            InspectorVideoInfo.Visibility = Visibility.Collapsed;
        }

        InspectorPath.Text = item.FilePath;
    }

    private void UpdateFilterChipsUi()
    {
        TagLogicButton.Content = _vm.FacetTagLogic == TagFilterLogic.And ? "Tags: AND" : "Tags: OR";
        ClearFiltersButton.Visibility = _vm.HasActiveFacetFilters ? Visibility.Visible : Visibility.Collapsed;

        ActiveTagChipsPanel.Children.Clear();
        ActiveTagChipsPanel.Visibility = (_vm.IncludedTagFilters.Count > 0 || _vm.ExcludedTagFilters.Count > 0)
            ? Visibility.Visible
            : Visibility.Collapsed;

        foreach (var tag in _vm.IncludedTagFilters)
        {
            var captured = tag;
            var btn = new Button
            {
                Content = $"+{tag} ✕",
                Padding = new Thickness(8, 2, 8, 2),
                FontSize = 11
            };
            btn.Click += (_, _) => _vm.RemoveTagFilterChip(captured);
            ActiveTagChipsPanel.Children.Add(btn);
        }

        foreach (var tag in _vm.ExcludedTagFilters)
        {
            var captured = tag;
            var btn = new Button
            {
                Content = $"NOT {tag} ✕",
                Padding = new Thickness(8, 2, 8, 2),
                FontSize = 11,
                Background = new SolidColorBrush(Microsoft.UI.Colors.DarkRed),
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.White)
            };
            btn.Click += (_, _) => _vm.RemoveTagFilterChip(captured);
            ActiveTagChipsPanel.Children.Add(btn);
        }
    }

    private void OnTileRatingChanged(int mediaId, byte rating) => _ = _vm.SetSingleItemRatingAsync(mediaId, rating);
    private void OnTileCaptionChanged(int mediaId, string caption) => _ = _vm.SetSingleItemCaptionAsync(mediaId, caption);

    private async Task HydratePendingTilesAsync()
    {
        if (_pendingHydrationTiles.Count == 0 || _isFastScrolling) return;

        // Snapshot only tiles that are STILL realized in the viewport
        var snapshot = new List<(MediaTileControl Tile, MediaIndexSlot Slot)>(_pendingHydrationTiles.Count);
        foreach (var tile in _pendingHydrationTiles)
        {
            if (_realizedTiles.TryGetValue(tile, out var slot) && tile.Tag is int id && id == slot.MediaId)
            {
                snapshot.Add((tile, slot));
            }
        }
        _pendingHydrationTiles.Clear();
        if (snapshot.Count == 0) return;

        _hydrationCts?.Cancel();
        _hydrationCts?.Dispose();
        _hydrationCts = new CancellationTokenSource();
        var ct = _hydrationCts.Token;
        var mode = _vm.ViewMode;

        try
        {
            var ids = snapshot.Select(s => s.Slot.MediaId).Distinct().ToArray();
            var detailsMap = await _vm.ResolveMediaBatchAsync(ids, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;

            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (ct.IsCancellationRequested || _isFastScrolling) return;
                foreach (var (tile, slot) in snapshot)
                {
                    if (_realizedTiles.TryGetValue(tile, out var currentSlot) &&
                        currentSlot.MediaId == slot.MediaId &&
                        tile.Tag is int expectedId && expectedId == slot.MediaId &&
                        detailsMap.TryGetValue(slot.MediaId, out var details))
                    {
                        tile.BindSlot(slot, details.FilePath, _vm.IsMediaSelected(slot.MediaId), _vm.ThumbnailScheduler, mode, mode == GalleryViewMode.Thumbnails ? null : details);
                    }
                }
            });
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void AttachAndBindTile(MediaTileControl tile, MediaIndexSlot slot)
    {
        tile.TileSelected -= OnTileSelected;
        tile.TileActivated -= OnTileActivated;
        tile.TileRatingChanged -= OnTileRatingChanged;
        tile.TileCaptionChanged -= OnTileCaptionChanged;

        tile.TileSelected += OnTileSelected;
        tile.TileActivated += OnTileActivated;
        tile.TileRatingChanged += OnTileRatingChanged;
        tile.TileCaptionChanged += OnTileCaptionChanged;

        _realizedTiles[tile] = slot;
        tile.Tag = slot.MediaId;

        var mode = _vm.ViewMode;
        var isSelected = _vm.IsMediaSelected(slot.MediaId);

        // During rapid scrollbar thumb dragging, paint ONLY lightweight placeholders (0 SQLite, 0 BitmapImage allocations)
        // and defer hydration until scroll settles (~110 ms), preventing GPU/COM exhaustion and UI freezes!
        if (_isFastScrolling)
        {
            tile.BindPlaceholder(slot, isSelected, mode);
            _pendingHydrationTiles.Add(tile);
            return;
        }

        // Fast zero-SQLite path when file path / details are already in RAM cache
        if (mode == GalleryViewMode.Thumbnails && _vm.TryGetCachedFilePath(slot.MediaId, out var cachedPath))
        {
            _pendingHydrationTiles.Remove(tile);
            tile.BindSlot(slot, cachedPath, isSelected, _vm.ThumbnailScheduler, mode, details: null);
            return;
        }

        if (mode != GalleryViewMode.Thumbnails && _vm.TryGetCachedMediaItem(slot.MediaId, out var cachedDetails) && cachedDetails is not null)
        {
            _pendingHydrationTiles.Remove(tile);
            tile.BindSlot(slot, cachedDetails.FilePath, isSelected, _vm.ThumbnailScheduler, mode, cachedDetails);
            return;
        }

        // Otherwise show instant placeholder and micro-batch all visible uncached tiles into ONE SQLite query!
        tile.BindPlaceholder(slot, isSelected, mode);
        _pendingHydrationTiles.Add(tile);
        if (!_microBatchTimer.IsRunning)
        {
            _microBatchTimer.Start();
        }
    }

    private void UpdateTileSelectionVisuals()
    {
        foreach (var tile in _realizedTiles.Keys)
        {
            if (tile.MediaId > 0)
            {
                tile.SetSelected(_vm.IsMediaSelected(tile.MediaId));
            }
        }
    }

    private void OnGalleryScrollViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        var offset = GalleryScrollViewer.VerticalOffset;
        var now = Stopwatch.GetTimestamp();
        var deltaPx = Math.Abs(offset - _lastScrollOffset);
        var elapsedMs = _lastScrollTimestamp > 0 ? (now - _lastScrollTimestamp) * 1000.0 / Stopwatch.Frequency : 999.0;
        _lastScrollOffset = offset;
        _lastScrollTimestamp = now;

        // Detect rapid thumb dragging or large scroll jumps (> 260 px jump or > 2.2 px/ms velocity)
        var velocityPxPerMs = elapsedMs > 1 ? deltaPx / elapsedMs : deltaPx;
        if (deltaPx > 260 || (e.IsIntermediate && velocityPxPerMs > 2.2))
        {
            _isFastScrolling = true;
            _hydrationCts?.Cancel();
            _scrollSettleTimer.Stop();
            _scrollSettleTimer.Start();
        }
        else if (_isFastScrolling && !e.IsIntermediate)
        {
            _scrollSettleTimer.Stop();
            _isFastScrolling = false;
            _ = HydratePendingTilesAsync();
        }

        UpdateVisibleCanvasRows();
        UpdateScrollGroupTooltip(offset);
    }

    private void UpdateScrollGroupTooltip(double verticalOffset)
    {
        var scrollable = GalleryScrollViewer.ScrollableHeight;
        if (scrollable <= 60 || _galleryRows.Count == 0)
        {
            ScrollGroupTooltip.Visibility = Visibility.Collapsed;
            return;
        }

        var rowIdx = GalleryRowBuilder.FindRowIndexAtOffset(_galleryRows, verticalOffset);
        if (rowIdx < 0 || rowIdx >= _galleryRows.Count) return;

        var row = _galleryRows[rowIdx];
        string title;
        string subtitle;

        if (row.Group is not null)
        {
            title = row.Group.Title;
            subtitle = $"{row.Group.Count:N0} {(row.Group.Count == 1 ? "item" : "items")} · Group {row.GroupIndex + 1:N0} of {row.TotalGroupCount:N0}";
        }
        else if (row.SourceSlots is { Length: > 0 } && row.StartSlotIndex < row.SourceSlots.Length)
        {
            var slot = row.SourceSlots[row.StartSlotIndex];
            if (slot.DateTakenUtcTicks > 0)
            {
                var dt = slot.DateTakenUtc.ToLocalTime();
                title = dt.ToString("MMMM yyyy", CultureInfo.CurrentCulture);
                subtitle = $"Item {row.StartSlotIndex + 1:N0} of {row.SourceSlots.Length:N0}";
            }
            else
            {
                title = $"Item {row.StartSlotIndex + 1:N0}";
                subtitle = $"of {row.SourceSlots.Length:N0}";
            }
        }
        else
        {
            return;
        }

        ScrollTooltipTitle.Text = title;
        ScrollTooltipSubtitle.Text = subtitle;

        // Pure GPU TranslateTransform positioning (ZERO Measure/Arrange layout passes triggered during scrolling!)
        var viewH = GalleryScrollViewer.ViewportHeight > 0 ? GalleryScrollViewer.ViewportHeight : GalleryScrollViewer.ActualHeight;
        var ratio = Math.Clamp(verticalOffset / scrollable, 0.0, 1.0);
        var usableH = Math.Max(20.0, viewH - 84.0);
        ScrollTooltipTransform.Y = ratio * usableH;

        if (ScrollGroupTooltip.Visibility != Visibility.Visible)
        {
            ScrollGroupTooltip.Visibility = Visibility.Visible;
        }

        _scrollTooltipHideTimer.Stop();
        _scrollTooltipHideTimer.Start();
    }

    // --- Windows Photo Gallery "View" & "Group By" Menus ---

    private void UpdateViewModeLabel()
    {
        ViewModeButtonLabel.Text = $"View: {MainViewModel.GetViewModeShortLabel(_vm.ViewMode)}";
    }

    private void RebuildViewModeToolbarFlyout()
    {
        var flyout = new MenuFlyout();
        PopulateViewModeFlyoutItems(flyout.Items);
        ViewModeDropDown.Flyout = flyout;
    }

    private void PopulateViewModeFlyoutItems(IList<MenuFlyoutItemBase> targetItems)
    {
        foreach (var option in AllViewModeMenuOptions)
        {
            var captured = option;
            var item = new ToggleMenuFlyoutItem
            {
                Text = MainViewModel.GetViewModeDisplayName(option),
                IsChecked = _vm.ViewMode == option
            };
            item.Click += (_, _) => _vm.ViewMode = captured;
            targetItems.Add(item);
        }
    }

    private (double Width, double Height) ComputeTileDimensions(double baseSize)
    {
        return _vm.ViewMode switch
        {
            GalleryViewMode.Thumbnails => (baseSize, baseSize),
            GalleryViewMode.Details => (Math.Max(340, baseSize + 175), Math.Max(148, Math.Round(baseSize * 0.82))),
            _ => (baseSize, baseSize + 30) // Thumbnails with date/size/rating/caption/filename
        };
    }

    private double GetGalleryContentWidth()
    {
        var w = GalleryScrollViewer.ViewportWidth > 0
            ? GalleryScrollViewer.ViewportWidth - 32
            : GalleryScrollViewer.ActualWidth - 48;
        return Math.Max(220.0, w);
    }

    private void OnGalleryScrollViewerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var nextWidth = GetGalleryContentWidth();
        var nextCols = GetGalleryColumnCount();
        if (nextCols != _currentColumnCount && _vm.Slots.Count > 0)
        {
            RebuildGalleryRows();
            return;
        }

        if (Math.Abs(nextWidth - _currentContentWidth) > 0.5)
        {
            _currentContentWidth = nextWidth;
            GalleryCanvas.Width = nextWidth;
            foreach (var visual in _activeRowVisuals.Values)
            {
                visual.RootHost.Width = nextWidth;
            }
        }

        if (_galleryRows.Count > 0)
        {
            UpdateVisibleCanvasRows();
        }
    }

    private void UpdateGroupByLabel()
    {
        GroupByButtonLabel.Text = $"Group by: {MainViewModel.GetGroupByDisplayName(_vm.GroupBy)}";
    }

    private void RebuildGroupByToolbarFlyout()
    {
        var flyout = new MenuFlyout();
        PopulateGroupByFlyoutItems(flyout.Items);

        if (_vm.IsGroupedMode && _vm.Groups.Count > 0)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var expandAll = new MenuFlyoutItem { Text = "Expand all groups" };
            expandAll.Click += (_, _) => _vm.SetAllGroupsExpanded(true);
            var collapseAll = new MenuFlyoutItem { Text = "Collapse all groups" };
            collapseAll.Click += (_, _) => _vm.SetAllGroupsExpanded(false);
            flyout.Items.Add(expandAll);
            flyout.Items.Add(collapseAll);
        }

        GroupByDropDown.Flyout = flyout;
    }

    private void PopulateGroupByFlyoutItems(IList<MenuFlyoutItemBase> targetItems)
    {
        foreach (var option in AllGroupByMenuOptions)
        {
            var captured = option;
            var item = new ToggleMenuFlyoutItem
            {
                Text = MainViewModel.GetGroupByDisplayName(option),
                IsChecked = _vm.GroupBy == option
            };
            item.Click += (_, _) => _vm.GroupBy = captured;
            targetItems.Add(item);
        }

        targetItems.Add(new MenuFlyoutSeparator());

        var ascItem = new ToggleMenuFlyoutItem
        {
            Text = "Ascending",
            IsChecked = _vm.GroupDirection == SortDirection.Ascending
        };
        ascItem.Click += (_, _) => _vm.GroupDirection = SortDirection.Ascending;

        var descItem = new ToggleMenuFlyoutItem
        {
            Text = "Descending",
            IsChecked = _vm.GroupDirection == SortDirection.Descending
        };
        descItem.Click += (_, _) => _vm.GroupDirection = SortDirection.Descending;

        targetItems.Add(ascItem);
        targetItems.Add(descItem);
    }

    private async void OnGalleryRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (e.Handled || _vm.IsViewerMode) return;
        var anchorPoint = e.GetPosition(GalleryScrollViewer);

        // Detect if user right-clicked directly on a media tile (vs empty gallery canvas)
        var clickedTile = FindVisualAncestor<MediaTileControl>(e.OriginalSource as DependencyObject);
        IReadOnlyList<MediaItem> targetItems = [];

        if (clickedTile is not null && clickedTile.MediaId > 0)
        {
            if (!_vm.IsMediaSelected(clickedTile.MediaId))
            {
                await _vm.SelectMediaAsync(clickedTile.MediaId, ctrlPressed: false, shiftPressed: false);
            }
            targetItems = await _vm.GetSelectedMediaItemsAsync();
        }

        var flyout = new MenuFlyout();

        // Item-specific actions when right-clicking a photo/video tile
        if (targetItems.Count > 0)
        {
            PopulateMediaItemActions(flyout.Items, targetItems, isViewerMode: false);
            flyout.Items.Add(new MenuFlyoutSeparator());
        }

        // View > (WPG Thumbnails / Thumbnails with ... / Details)
        var viewSub = new MenuFlyoutSubItem { Text = "View" };
        PopulateViewModeFlyoutItems(viewSub.Items);
        flyout.Items.Add(viewSub);

        // Group by >
        var groupSub = new MenuFlyoutSubItem { Text = "Group by" };
        PopulateGroupByFlyoutItems(groupSub.Items);
        flyout.Items.Add(groupSub);

        // Sort by >
        var sortSub = new MenuFlyoutSubItem { Text = "Sort by" };
        var sortFields = new (MediaSortField Field, string Label)[]
        {
            (MediaSortField.DateTaken, "Date taken"),
            (MediaSortField.DateModified, "Date modified"),
            (MediaSortField.FileName, "File name"),
            (MediaSortField.FileSize, "File size"),
            (MediaSortField.Rating, "Rating"),
            (MediaSortField.Dimensions, "Dimensions")
        };
        foreach (var (field, label) in sortFields)
        {
            var captured = field;
            var item = new ToggleMenuFlyoutItem { Text = label, IsChecked = _vm.SortField == field };
            item.Click += (_, _) =>
            {
                _vm.SortField = captured;
                SyncSortComboFromViewModel();
            };
            sortSub.Items.Add(item);
        }
        sortSub.Items.Add(new MenuFlyoutSeparator());
        var sAsc = new ToggleMenuFlyoutItem { Text = "Ascending", IsChecked = _vm.SortDirection == SortDirection.Ascending };
        sAsc.Click += (_, _) => _vm.SortDirection = SortDirection.Ascending;
        var sDesc = new ToggleMenuFlyoutItem { Text = "Descending", IsChecked = _vm.SortDirection == SortDirection.Descending };
        sDesc.Click += (_, _) => _vm.SortDirection = SortDirection.Descending;
        sortSub.Items.Add(sAsc);
        sortSub.Items.Add(sDesc);
        flyout.Items.Add(sortSub);

        if (_vm.IsGroupedMode && _vm.Groups.Count > 0)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var expAll = new MenuFlyoutItem { Text = "Expand all groups" };
            expAll.Click += (_, _) => _vm.SetAllGroupsExpanded(true);
            var colAll = new MenuFlyoutItem { Text = "Collapse all groups" };
            colAll.Click += (_, _) => _vm.SetAllGroupsExpanded(false);
            flyout.Items.Add(expAll);
            flyout.Items.Add(colAll);
        }

        flyout.Items.Add(new MenuFlyoutSeparator());

        var refreshItem = new MenuFlyoutItem { Text = "Refresh" };
        refreshItem.Click += (_, _) => _ = _vm.RescanAllFoldersAsync();
        var selectAllItem = new MenuFlyoutItem { Text = "Select all" };
        selectAllItem.Click += (_, _) => _ = _vm.SelectAllVisibleAsync();

        flyout.Items.Add(refreshItem);
        flyout.Items.Add(selectAllItem);

        flyout.ShowAt(GalleryScrollViewer, anchorPoint);
    }

    private async void OnViewerRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (e.Handled || !_vm.IsViewerMode || _vm.SelectedMediaId <= 0) return;
        var anchorPoint = e.GetPosition(ViewerPanel);

        var current = _vm.SelectedMedia ?? await _vm.ResolveMediaItemAsync(_vm.SelectedMediaId);
        if (current is null) return;

        var flyout = new MenuFlyout();
        PopulateMediaItemActions(flyout.Items, new[] { current }, isViewerMode: true);
        flyout.ShowAt(ViewerPanel, anchorPoint);
    }

    private void PopulateMediaItemActions(
        IList<MenuFlyoutItemBase> menuItems,
        IReadOnlyList<MediaItem> selectedItems,
        bool isViewerMode)
    {
        if (selectedItems.Count == 0) return;
        var isSingle = selectedItems.Count == 1;
        var first = selectedItems[0];
        var selectedIds = selectedItems.Select(i => i.MediaId).ToArray();

        if (!isViewerMode && isSingle)
        {
            var openItem = new MenuFlyoutItem
            {
                Text = "Open",
                Icon = new FontIcon { Glyph = "\uE8A7" }
            };
            openItem.Click += (_, _) => _ = _vm.OpenViewerAsync(first.MediaId);
            menuItems.Add(openItem);
        }

        // Phase 3: Edit Photo / Copy & Paste Edits / Batch Export / Trim Video
        if (isSingle && first.MediaType != MediaType.Video)
        {
            var editItem = new MenuFlyoutItem
            {
                Text = "Edit Photo... (E)",
                Icon = new FontIcon { Glyph = "\uE70F" }
            };
            editItem.Click += (_, _) => _ = OpenPhotoEditorForItemAsync(first);
            menuItems.Add(editItem);

            var copyEditsItem = new MenuFlyoutItem
            {
                Text = "Copy Edits",
                Icon = new FontIcon { Glyph = "\uE8C8" }
            };
            copyEditsItem.Click += (_, _) => _ = _vm.CopyEditRecipeFromMediaAsync(first.MediaId);
            menuItems.Add(copyEditsItem);
        }

        var hasAnyPhotos = selectedItems.Any(i => i.MediaType != MediaType.Video);
        if (hasAnyPhotos && _vm.HasCopiedEditRecipe)
        {
            var pasteEditsItem = new MenuFlyoutItem
            {
                Text = isSingle ? "Paste Edits" : $"Paste Edits ({selectedItems.Count(i => i.MediaType != MediaType.Video):N0} photos)",
                Icon = new FontIcon { Glyph = "\uE77F" }
            };
            pasteEditsItem.Click += (_, _) => _ = _vm.PasteCopiedEditsAsync(selectedIds);
            menuItems.Add(pasteEditsItem);
        }

        if (hasAnyPhotos)
        {
            var exportItem = new MenuFlyoutItem
            {
                Text = isSingle ? "Export / Resize..." : $"Batch Export / Resize ({selectedItems.Count(i => i.MediaType != MediaType.Video):N0})...",
                Icon = new FontIcon { Glyph = "\uEDE1" }
            };
            var capturedItems = selectedItems.ToList();
            exportItem.Click += (_, _) => _ = Phase3Dialogs.ShowBatchExportDialogAsync(this, RootGrid.XamlRoot, _vm, capturedItems);
            menuItems.Add(exportItem);

            // Phase 4: Create > (Collage, Panorama, Photo Fuse) & Print Studio
            var photoCount = capturedItems.Count(i => i.MediaType != MediaType.Video);
            if (photoCount >= 2)
            {
                var createSub = new MenuFlyoutSubItem
                {
                    Text = "Create",
                    Icon = new FontIcon { Glyph = "\uE8A9" }
                };
                var colItem = new MenuFlyoutItem { Text = "Auto Collage..." };
                colItem.Click += (_, _) => _ = Phase4Dialogs.ShowCollageDialogAsync(RootGrid.XamlRoot, _vm, capturedItems);
                var panoItem = new MenuFlyoutItem { Text = "Stitch Panorama..." };
                panoItem.Click += (_, _) => _ = Phase4Dialogs.ShowPanoramaDialogAsync(RootGrid.XamlRoot, _vm, capturedItems);
                var fuseItem = new MenuFlyoutItem { Text = "Photo Fuse..." };
                fuseItem.Click += (_, _) => _ = Phase4Dialogs.ShowPhotoFuseDialogAsync(RootGrid.XamlRoot, _vm, capturedItems);
                createSub.Items.Add(colItem);
                createSub.Items.Add(panoItem);
                createSub.Items.Add(fuseItem);
                menuItems.Add(createSub);
            }

            var printItem = new MenuFlyoutItem
            {
                Text = isSingle ? "Print..." : $"Print ({photoCount:N0} photos)...",
                Icon = new FontIcon { Glyph = "\uE749" }
            };
            printItem.Click += (_, _) => _ = Phase4Dialogs.ShowPrintStudioDialogAsync(this, RootGrid.XamlRoot, _vm, capturedItems);
            menuItems.Add(printItem);
        }

        // Phase 4: Native Windows Share
        var sharePaths = selectedItems.Select(i => i.FilePath).ToArray();
        var shareItem = new MenuFlyoutItem
        {
            Text = isSingle ? "Share..." : $"Share ({selectedItems.Count:N0} items)...",
            Icon = new FontIcon { Glyph = "\uE72D" }
        };
        shareItem.Click += (_, _) => WindowsShareHelper.ShareFiles(this, sharePaths);
        menuItems.Add(shareItem);

        if (isSingle && first.MediaType == MediaType.Video)
        {
            var trimItem = new MenuFlyoutItem
            {
                Text = "Trim Video...",
                Icon = new FontIcon { Glyph = "\uE8C6" }
            };
            trimItem.Click += (_, _) =>
            {
                double? posSec = null;
                if (isViewerMode && ViewerVideoPlayer.MediaPlayer?.PlaybackSession is { } session)
                {
                    posSec = session.Position.TotalSeconds;
                }
                _ = Phase3Dialogs.ShowVideoTrimDialogAsync(RootGrid.XamlRoot, _vm, first, posSec);
            };
            menuItems.Add(trimItem);
        }

        if (isViewerMode)
        {
            // Rating >
            var rateSub = new MenuFlyoutSubItem
            {
                Text = "Rating",
                Icon = new FontIcon { Glyph = "\uE734" }
            };
            var clearRate = new ToggleMenuFlyoutItem { Text = "Unrated", IsChecked = first.Rating == 0 };
            clearRate.Click += (_, _) => _ = _vm.SetRatingAsync(0);
            rateSub.Items.Add(clearRate);
            for (byte r = 1; r <= 5; r++)
            {
                var stars = r;
                var rateOption = new ToggleMenuFlyoutItem
                {
                    Text = $"{new string('★', stars)} ({stars})",
                    IsChecked = first.Rating == stars
                };
                rateOption.Click += (_, _) => _ = _vm.SetRatingAsync(stars);
                rateSub.Items.Add(rateOption);
            }
            menuItems.Add(rateSub);

            // Flag >
            var flagSub = new MenuFlyoutSubItem
            {
                Text = "Flag",
                Icon = new FontIcon { Glyph = "\uE7C1" }
            };
            var pickOpt = new ToggleMenuFlyoutItem { Text = "Pick (P)", IsChecked = first.Flag == MediaFlag.Pick };
            pickOpt.Click += (_, _) => _ = _vm.SetFlagAsync(MediaFlag.Pick);
            var rejOpt = new ToggleMenuFlyoutItem { Text = "Reject (X)", IsChecked = first.Flag == MediaFlag.Reject };
            rejOpt.Click += (_, _) => _ = _vm.SetFlagAsync(MediaFlag.Reject);
            var clrOpt = new ToggleMenuFlyoutItem { Text = "Unflagged (U)", IsChecked = first.Flag == MediaFlag.None };
            clrOpt.Click += (_, _) => _ = _vm.SetFlagAsync(MediaFlag.None);
            flagSub.Items.Add(pickOpt);
            flagSub.Items.Add(rejOpt);
            flagSub.Items.Add(clrOpt);
            menuItems.Add(flagSub);

            menuItems.Add(new MenuFlyoutSeparator());
        }

        // Duplicate (saved to same folder with updated filename)
        var dupItem = new MenuFlyoutItem
        {
            Text = isSingle ? "Duplicate" : $"Duplicate ({selectedItems.Count:N0} items)",
            Icon = new FontIcon { Glyph = "\uE8C8" }
        };
        dupItem.Click += (_, _) => _ = _vm.DuplicateMediaItemsAsync(selectedIds);
        menuItems.Add(dupItem);

        // Convert to > (JPEG for non-JPEG photos + PNG, WebP, TIFF, BMP + MP4 / Still Frame for videos)
        var convertSub = new MenuFlyoutSubItem
        {
            Text = "Convert to",
            Icon = new FontIcon { Glyph = "\uE8AB" }
        };

        var photoFormats = new[]
        {
            MediaConvertFormat.Jpeg,
            MediaConvertFormat.Png,
            MediaConvertFormat.Webp,
            MediaConvertFormat.Tiff,
            MediaConvertFormat.Bmp
        };

        var addedPhotoFormat = false;
        foreach (var fmt in photoFormats)
        {
            var eligibleCount = selectedItems.Count(item => MainViewModel.IsFormatConversionApplicable(item, fmt));
            if (eligibleCount == 0) continue;

            var capturedFmt = fmt;
            var label = isSingle
                ? MainViewModel.GetConvertFormatDisplayName(fmt)
                : $"{MainViewModel.GetConvertFormatDisplayName(fmt)} ({eligibleCount:N0})";
            var convItem = new MenuFlyoutItem { Text = label };
            convItem.Click += (_, _) => _ = _vm.ConvertMediaItemsAsync(selectedIds, capturedFmt);
            convertSub.Items.Add(convItem);
            addedPhotoFormat = true;
        }

        var videoCount = selectedItems.Count(i => i.MediaType == MediaType.Video);
        if (videoCount > 0)
        {
            if (addedPhotoFormat) convertSub.Items.Add(new MenuFlyoutSeparator());

            var mp4Label = isSingle
                ? MainViewModel.GetConvertFormatDisplayName(MediaConvertFormat.Mp4H264)
                : $"{MainViewModel.GetConvertFormatDisplayName(MediaConvertFormat.Mp4H264)} ({videoCount:N0})";
            var mp4Item = new MenuFlyoutItem { Text = mp4Label };
            mp4Item.Click += (_, _) => _ = _vm.ConvertMediaItemsAsync(selectedIds, MediaConvertFormat.Mp4H264);
            convertSub.Items.Add(mp4Item);

            var frameLabel = isViewerMode && isSingle
                ? "Capture Current Frame as JPEG (.jpg)"
                : (isSingle ? "Extract Still Frame as JPEG (.jpg)" : $"Extract Still Frame as JPEG ({videoCount:N0})");
            var frameItem = new MenuFlyoutItem { Text = frameLabel };
            frameItem.Click += (_, _) =>
            {
                double? posSec = null;
                if (isViewerMode && isSingle && ViewerVideoPlayer.MediaPlayer?.PlaybackSession is { } session)
                {
                    posSec = session.Position.TotalSeconds;
                }
                _ = _vm.ConvertMediaItemsAsync(selectedIds, MediaConvertFormat.VideoFrameJpeg, posSec);
            };
            convertSub.Items.Add(frameItem);
        }

        if (convertSub.Items.Count > 0)
        {
            menuItems.Add(convertSub);
        }

        var refreshThumbItem = new MenuFlyoutItem
        {
            Text = isSingle ? "Refresh Thumbnail" : $"Refresh Thumbnails ({selectedItems.Count:N0} items)",
            Icon = new FontIcon { Glyph = "\uE72C" }
        };
        refreshThumbItem.Click += (_, _) => _ = _vm.RefreshThumbnailsAsync(selectedIds);
        menuItems.Add(refreshThumbItem);

        if (isSingle)
        {
            var openExplorerItem = new MenuFlyoutItem
            {
                Text = "Open in File Explorer",
                Icon = new FontIcon { Glyph = "\uE8DA" }
            };
            openExplorerItem.Click += (_, _) =>
            {
                try
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{first.FilePath}\"") { UseShellExecute = true });
                }
                catch { }
            };
            menuItems.Add(openExplorerItem);

            var copyPathItem = new MenuFlyoutItem
            {
                Text = "Copy File Path",
                Icon = new FontIcon { Glyph = "\uE71B" }
            };
            copyPathItem.Click += (_, _) =>
            {
                try
                {
                    var pkg = new DataPackage();
                    pkg.SetText(first.FilePath);
                    Clipboard.SetContent(pkg);
                    _vm.StatusText = "Copied file path to clipboard.";
                }
                catch { }
            };
            menuItems.Add(copyPathItem);
        }

        menuItems.Add(new MenuFlyoutSeparator());

        var deleteItem = new MenuFlyoutItem
        {
            Text = isSingle ? "Delete (Move to Recycle Bin)..." : $"Delete {selectedItems.Count:N0} items (Move to Recycle Bin)...",
            Icon = new FontIcon { Glyph = "\uE74D" }
        };
        deleteItem.Click += (_, _) => _ = ConfirmAndDeleteSelectedAsync(selectedIds);
        menuItems.Add(deleteItem);
    }

    private async Task ConfirmAndDeleteSelectedAsync(IReadOnlyList<int>? explicitIds = null)
    {
        if (_isDeleteDialogOpen) return;

        var ids = explicitIds is { Count: > 0 } ? explicitIds.ToArray() : _vm.GetSelectedMediaIds();
        if (ids.Length == 0) return;

        _isDeleteDialogOpen = true;
        try
        {
            string message;
            if (ids.Length == 1)
            {
                var item = await _vm.ResolveMediaItemAsync(ids[0]);
                var name = item?.FileName ?? "this item";
                message = $"Are you sure you want to move \"{name}\" to the Recycle Bin?";
            }
            else
            {
                message = $"Are you sure you want to move {ids.Length:N0} selected items to the Recycle Bin?";
            }

            var dialog = new ContentDialog
            {
                Title = ids.Length == 1 ? "Delete File" : $"Delete {ids.Length:N0} Files",
                Content = message,
                PrimaryButtonText = "Move to Recycle Bin",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootGrid.XamlRoot
            };

            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                // Release active media player handle BEFORE recycling so locked videos move cleanly to Recycle Bin!
                if (_vm.IsViewerMode && ids.Contains(_vm.SelectedMediaId))
                {
                    ViewerVideoPlayer.Source = null;
                    ViewerPhotoImage.Source = null;
                }

                await _vm.DeleteMediaItemsAsync(ids);
            }
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"Delete error: {ex.Message}";
        }
        finally
        {
            _isDeleteDialogOpen = false;
        }
    }

    private static T? FindVisualAncestor<T>(DependencyObject? start) where T : DependencyObject
    {
        var cur = start;
        while (cur is not null)
        {
            if (cur is T match) return match;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return null;
    }

    private void SyncSortComboFromViewModel()
    {
        var idx = (int)_vm.SortField;
        if (idx >= 0 && idx < SortFieldCombo.Items.Count && SortFieldCombo.SelectedIndex != idx)
        {
            SortFieldCombo.SelectedIndex = idx;
        }
    }

    private void SyncGalleryViewMode() => RebuildGalleryRows();

    private void RebuildGalleryRows()
    {
        _hydrationCts?.Cancel();
        _pendingHydrationTiles.Clear();

        // Recycle all currently active rows cleanly back into the pool (never remove XAML children during scroll!)
        foreach (var visual in _activeRowVisuals.Values)
        {
            RecycleRowVisual(visual);
        }
        _activeRowVisuals.Clear();

        foreach (var tile in _realizedTiles.Keys)
        {
            tile.Tag = null;
            tile.Reset();
        }
        _realizedTiles.Clear();

        var (_, tileH) = ComputeTileDimensions(TileSizeSlider?.Value ?? 180);
        _currentContentWidth = GetGalleryContentWidth();
        _currentColumnCount = GetGalleryColumnCount();

        _galleryRows = GalleryRowBuilder.BuildRows(
            _vm.IsGroupedMode && _vm.Groups.Count > 0,
            _vm.Groups,
            _vm.Slots.AsSpan(),
            _currentColumnCount,
            tileH);

        // Fixed exact extent set ONCE — never fluctuates during scrolling, guaranteeing zero 0x88000FA8 layout cycles!
        GalleryCanvas.Width = _currentContentWidth;
        GalleryCanvas.Height = GalleryRowBuilder.ComputeTotalHeight(_galleryRows);

        UpdateVisibleCanvasRows();
        RebuildGroupByToolbarFlyout();
    }

    private void UpdateVisibleCanvasRows()
    {
        if (_updatingVisibleRows) return;
        _updatingVisibleRows = true;
        try
        {
            if (_galleryRows.Count == 0)
            {
                foreach (var visual in _activeRowVisuals.Values)
                {
                    RecycleRowVisual(visual);
                }
                _activeRowVisuals.Clear();
                return;
            }

            var viewportTop = GalleryScrollViewer.VerticalOffset;
            var viewportH = GalleryScrollViewer.ViewportHeight > 0
                ? GalleryScrollViewer.ViewportHeight
                : (GalleryScrollViewer.ActualHeight > 0 ? GalleryScrollViewer.ActualHeight : 800.0);

            const double overscanPx = 240.0;
            var minY = Math.Max(0.0, viewportTop - overscanPx);
            var maxY = viewportTop + viewportH + overscanPx;

            var firstRow = GalleryRowBuilder.FindRowIndexAtOffset(_galleryRows, minY);
            if (firstRow < 0) firstRow = 0;
            while (firstRow > 0 && _galleryRows[firstRow - 1].TopY + _galleryRows[firstRow - 1].RowHeight >= minY)
            {
                firstRow--;
            }

            var lastRow = firstRow;
            while (lastRow + 1 < _galleryRows.Count && _galleryRows[lastRow + 1].TopY <= maxY)
            {
                lastRow++;
            }

            // 1. Recycle rows that scrolled outside [firstRow .. lastRow]
            List<int>? toRemove = null;
            foreach (var rowIdx in _activeRowVisuals.Keys)
            {
                if (rowIdx < firstRow || rowIdx > lastRow)
                {
                    toRemove ??= new List<int>(8);
                    toRemove.Add(rowIdx);
                }
            }
            if (toRemove is not null)
            {
                foreach (var rowIdx in toRemove)
                {
                    var visual = _activeRowVisuals[rowIdx];
                    _activeRowVisuals.Remove(rowIdx);
                    RecycleRowVisual(visual);
                }
            }

            // 2. Realize and position newly visible rows from our fixed pool
            for (var r = firstRow; r <= lastRow; r++)
            {
                if (_activeRowVisuals.ContainsKey(r)) continue;

                var visual = _recycledRowPool.Count > 0 ? _recycledRowPool.Pop() : CreateRowContainerVisual();
                BindRowVisual(visual, r, _galleryRows[r]);
                _activeRowVisuals[r] = visual;
            }
        }
        finally
        {
            _updatingVisibleRows = false;
        }
    }

    private RowContainerVisual CreateRowContainerVisual()
    {
        var chevron = new FontIcon
        {
            FontSize = 12,
            Opacity = 0.75,
            VerticalAlignment = VerticalAlignment.Center
        };
        var titleText = new TextBlock
        {
            FontSize = 22,
            FontWeight = Microsoft.UI.Text.FontWeights.Light,
            Foreground = (Brush)Application.Current.Resources["SystemControlForegroundAccentBrush"],
            VerticalAlignment = VerticalAlignment.Center
        };
        var countText = new TextBlock
        {
            FontSize = 12,
            Opacity = 0.6,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(4, 0, 0, 4)
        };
        var headerRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        headerRow.Children.Add(chevron);
        headerRow.Children.Add(titleText);
        headerRow.Children.Add(countText);

        var headerButton = new Button
        {
            Content = headerRow,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(4, 2, 10, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom
        };

        var stripGrid = new Grid { ColumnSpacing = 4 };
        var rootHost = new Grid { Visibility = Visibility.Collapsed };
        rootHost.Children.Add(headerButton);
        rootHost.Children.Add(stripGrid);

        var visual = new RowContainerVisual
        {
            RootHost = rootHost,
            HeaderButton = headerButton,
            Chevron = chevron,
            TitleText = titleText,
            CountText = countText,
            MediaStripGrid = stripGrid
        };

        headerButton.Click += (_, _) =>
        {
            var g = visual.CurrentHeaderGroup;
            if (g is null) return;
            _vm.SetGroupExpanded(g, !g.IsExpanded);
            RebuildGalleryRows();
        };

        headerButton.RightTapped += (_, rtArgs) =>
        {
            var g = visual.CurrentHeaderGroup;
            if (g is null) return;
            rtArgs.Handled = true;
            var headerFlyout = new MenuFlyout();

            var selGroup = new MenuFlyoutItem { Text = $"Select all in \"{g.Title}\" ({g.Count:N0})" };
            selGroup.Click += (_, _) => _ = _vm.SelectGroupItemsAsync(g, additive: false);
            headerFlyout.Items.Add(selGroup);

            var toggleOne = new MenuFlyoutItem { Text = g.IsExpanded ? "Collapse group" : "Expand group" };
            toggleOne.Click += (_, _) =>
            {
                _vm.SetGroupExpanded(g, !g.IsExpanded);
                RebuildGalleryRows();
            };
            headerFlyout.Items.Add(toggleOne);

            headerFlyout.Items.Add(new MenuFlyoutSeparator());

            var expAll = new MenuFlyoutItem { Text = "Expand all groups" };
            expAll.Click += (_, _) => _vm.SetAllGroupsExpanded(true);
            var colAll = new MenuFlyoutItem { Text = "Collapse all groups" };
            colAll.Click += (_, _) => _vm.SetAllGroupsExpanded(false);
            headerFlyout.Items.Add(expAll);
            headerFlyout.Items.Add(colAll);

            headerFlyout.ShowAt(visual.HeaderButton, rtArgs.GetPosition(visual.HeaderButton));
        };

        GalleryCanvas.Children.Add(rootHost);
        return visual;
    }

    private void BindRowVisual(RowContainerVisual visual, int rowIndex, GalleryVisualRow row)
    {
        visual.BoundRowIndex = rowIndex;
        visual.RootHost.Width = _currentContentWidth;
        visual.RootHost.Height = row.RowHeight;
        Canvas.SetLeft(visual.RootHost, 0);
        Canvas.SetTop(visual.RootHost, row.TopY);
        visual.RootHost.Visibility = Visibility.Visible;

        if (row.Kind == GalleryRowKind.GroupHeader && row.Group is not null)
        {
            ReleaseRowTiles(visual);
            visual.CurrentHeaderGroup = row.Group;
            visual.HeaderButton.Visibility = Visibility.Visible;
            visual.MediaStripGrid.Visibility = Visibility.Collapsed;

            visual.Chevron.Glyph = row.Group.IsExpanded ? "\uE70D" : "\uE76C";
            visual.TitleText.Text = row.Group.Title;
            visual.CountText.Text = $"({row.Group.Count:N0} {(row.Group.Count == 1 ? "item" : "items")})";
            ToolTipService.SetToolTip(visual.HeaderButton, string.IsNullOrEmpty(row.Group.Subtitle) ? null : row.Group.Subtitle);
        }
        else
        {
            visual.CurrentHeaderGroup = null;
            visual.HeaderButton.Visibility = Visibility.Collapsed;
            visual.MediaStripGrid.Visibility = Visibility.Visible;

            EnsureStripColumns(visual, row.ColumnCount);
            var slots = row.SourceSlots;
            for (var c = 0; c < visual.PooledTiles.Count; c++)
            {
                var tile = visual.PooledTiles[c];
                if (slots is not null && c < row.SlotCount && row.StartSlotIndex + c < slots.Length)
                {
                    tile.Visibility = Visibility.Visible;
                    AttachAndBindTile(tile, slots[row.StartSlotIndex + c]);
                }
                else
                {
                    _realizedTiles.Remove(tile);
                    _pendingHydrationTiles.Remove(tile);
                    tile.Tag = null;
                    tile.Reset();
                    tile.Visibility = Visibility.Collapsed;
                }
            }
        }
    }

    private void RecycleRowVisual(RowContainerVisual visual)
    {
        // If focus was inside a recycled row (e.g. a tile button/caption), move focus safely to GalleryScrollViewer
        // BEFORE collapsing the row so WinUI 3 FocusManager never ejects focus to the sidebar, search box, or slider!
        var focused = FocusManager.GetFocusedElement(Content.XamlRoot) as DependencyObject;
        while (focused is not null)
        {
            if (ReferenceEquals(focused, visual.RootHost))
            {
                GalleryScrollViewer.Focus(FocusState.Programmatic);
                break;
            }
            focused = VisualTreeHelper.GetParent(focused);
        }

        visual.BoundRowIndex = -1;
        visual.CurrentHeaderGroup = null;
        ReleaseRowTiles(visual);
        visual.RootHost.Visibility = Visibility.Collapsed;
        _recycledRowPool.Push(visual);
    }

    private static void EnsureStripColumns(RowContainerVisual visual, int columns)
    {
        if (visual.ConfiguredColumns == columns) return;

        visual.MediaStripGrid.ColumnDefinitions.Clear();
        for (var i = 0; i < columns; i++)
        {
            visual.MediaStripGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        while (visual.PooledTiles.Count < columns)
        {
            var tile = new MediaTileControl();
            Grid.SetColumn(tile, visual.PooledTiles.Count);
            visual.PooledTiles.Add(tile);
            visual.MediaStripGrid.Children.Add(tile);
        }

        for (var i = 0; i < visual.PooledTiles.Count; i++)
        {
            visual.PooledTiles[i].Visibility = i < columns ? Visibility.Visible : Visibility.Collapsed;
        }

        visual.ConfiguredColumns = columns;
    }

    private void ReleaseRowTiles(RowContainerVisual visual)
    {
        for (var i = 0; i < visual.PooledTiles.Count; i++)
        {
            var tile = visual.PooledTiles[i];
            if (_realizedTiles.Remove(tile) || tile.MediaId != 0)
            {
                _pendingHydrationTiles.Remove(tile);
                tile.Tag = null;
                tile.Reset();
            }
        }
    }

    private void OnTileSelected(int mediaId, bool ctrl, bool shift)
    {
        GalleryScrollViewer.Focus(FocusState.Programmatic);
        _ = _vm.SelectMediaAsync(mediaId, ctrl, shift);
    }
    private void OnTileActivated(int mediaId) => _ = _vm.OpenViewerAsync(mediaId);

    private void OnViewerItemChanged(object? sender, MediaItem? item)
    {
        DispatcherQueue.TryEnqueue(() => _ = DisplayViewerItemAsync(item));
    }

    private async Task DisplayViewerItemAsync(MediaItem? item)
    {
        try
        {
            _viewerLoadCts?.Cancel();
            _viewerLoadCts?.Dispose();
            _viewerLoadCts = new CancellationTokenSource();
            var ct = _viewerLoadCts.Token;

            ViewerVideoPlayer.Source = null;

            if (item is null)
            {
                ViewerPhotoImage.Source = null;
                return;
            }

            ViewerTitleText.Text = $"{item.FileName}  ({item.FormattedDimensions})";

            if (item.MediaType == MediaType.Video)
            {
                ViewerFacesToggle.Visibility = Visibility.Collapsed;
                ViewerAddFaceBtn.Visibility = Visibility.Collapsed;
                ViewerFaceOverlayCanvas.Visibility = Visibility.Collapsed;
                ViewerFaceOverlayCanvas.Children.Clear();
                _viewerFaces = [];
                EditPhotoViewerBtn.Visibility = Visibility.Collapsed;
                ExportViewerBtn.Visibility = Visibility.Collapsed;
                PrintViewerBtn.Visibility = Visibility.Collapsed;
                PhotoZoomViewer.Visibility = Visibility.Collapsed;
                ViewerVideoPlayer.Visibility = Visibility.Visible;
                ViewerVideoPlayer.Stretch = Stretch.Uniform;
                VideoToolsBar.Visibility = Visibility.Visible;
                VideoTechBadge.Text = $"{item.FormattedDuration} · {item.VideoCodec} · {item.FrameRate:F1} fps";

                if (File.Exists(item.FilePath))
                {
                    ViewerVideoPlayer.Source = MediaSource.CreateFromUri(new Uri(item.FilePath));
                }
                return;
            }

            ViewerFacesToggle.Visibility = Visibility.Visible;
            EditPhotoViewerBtn.Visibility = Visibility.Visible;
            ExportViewerBtn.Visibility = Visibility.Visible;
            PrintViewerBtn.Visibility = Visibility.Visible;
            ViewerVideoPlayer.Visibility = Visibility.Collapsed;
            VideoToolsBar.Visibility = Visibility.Collapsed;
            PhotoZoomViewer.Visibility = Visibility.Visible;
            UpdatePhotoFitHostSize();
            PhotoZoomViewer.ChangeView(0, 0, 1.0f, disableAnimation: true);

            var decoded = await _vm.ViewerPreload.GetOrDecodeAsync(item.MediaId, item.FilePath, item.MediaType, 2560, ct);
            if (ct.IsCancellationRequested || decoded is null) return;

            // Apply non-destructive PhotoEditRecipe seamlessly if saved in SQLite EditRecipes
            var recipe = await _vm.GetEditRecipeAsync(item.MediaId, ct);
            if (recipe is not null && !recipe.IsIdentity)
            {
                var capturedDecoded = decoded;
                decoded = await Task.Run(() => _vm.PhotoEditService.Render(capturedDecoded, recipe, ct).Rendered, ct);
                if (ct.IsCancellationRequested) return;
                ViewerTitleText.Text = $"{item.FileName}  ({decoded.Width} × {decoded.Height}) · Edited";
            }

            var wb = new WriteableBitmap(decoded.Width, decoded.Height);
            using (var pixelStream = wb.PixelBuffer.AsStream())
            {
                await pixelStream.WriteAsync(decoded.BgraPixels, ct);
            }
            wb.Invalidate();

            if (!ct.IsCancellationRequested)
            {
                _currentDecodedWidth = decoded.Width;
                _currentDecodedHeight = decoded.Height;
                ViewerPhotoImage.Source = wb;
                UpdatePhotoFitHostSize();
                PhotoZoomViewer.ChangeView(0, 0, 1.0f, disableAnimation: true);
                if (ViewerFacesToggle.IsChecked == true)
                {
                    _ = RefreshViewerFacesAsync(item, autoDetectIfEmpty: false);
                }
                else
                {
                    ViewerFaceOverlayCanvas.Visibility = Visibility.Collapsed;
                    ViewerFaceOverlayCanvas.Children.Clear();
                    _viewerFaces = [];
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ViewerTitleText.Text = $"Unable to open file: {ex.Message}";
        }
    }

    // --- Toolbar & Phase 2 Dialog Handlers ---

    private async void OnAddFolderClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));

            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null) await _vm.AddWatchedFolderAsync(folder.Path);
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"Unable to add folder: {ex.Message}";
        }
    }

    private async void OnAddPicturesQuickClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            if (Directory.Exists(pictures)) await _vm.AddWatchedFolderAsync(pictures);
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"Unable to add Pictures folder: {ex.Message}";
        }
    }

    private void OnImportWizardClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var decoder = (WinPic.Core.Abstractions.IImageDecoder)App.Services.GetService(typeof(WinPic.Core.Abstractions.IImageDecoder))!;
            var suggester = (WinPic.Core.Abstractions.IImportSuggestionService)App.Services.GetService(typeof(WinPic.Core.Abstractions.IImportSuggestionService))!;
            var importWin = new ImportWindow(_vm, decoder, suggester);
            importWin.Activate();
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"Import window error: {ex.Message}";
        }
    }

    private async void OnBatchRenameClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var items = await _vm.GetSelectedMediaItemsAsync();
            if (items.Count == 0)
            {
                _vm.StatusText = "Select one or more items first to batch rename.";
                return;
            }
            await Phase2Dialogs.ShowBatchRenameDialogAsync(this, RootGrid.XamlRoot, _vm, items);
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"Batch rename error: {ex.Message}";
        }
    }

    private async void OnAdjustDateClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var count = _vm.GetSelectedMediaIds().Length;
            if (count == 0)
            {
                _vm.StatusText = "Select one or more items first to adjust Date Taken.";
                return;
            }
            await Phase2Dialogs.ShowAdjustDateDialogAsync(RootGrid.XamlRoot, _vm, count);
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"Date adjust error: {ex.Message}";
        }
    }

    private async void OnSettingsClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            await Phase2Dialogs.ShowSettingsDialogAsync(RootGrid.XamlRoot, _vm, this);
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"Settings error: {ex.Message}";
        }
    }

    private void OnSyncMetadataNowClicked(object sender, RoutedEventArgs e) => _ = _vm.SyncMetadataNowAsync();

    private async void OnStartSlideshowClicked(object sender, RoutedEventArgs e)
    {
        await StartSlideshowAsync();
    }

    private async Task StartSlideshowAsync()
    {
        if (_vm.Slots.Count == 0) return;

        var selected = _vm.GetSelectedMediaIds();
        int[] playlist;
        if (selected.Length > 1)
        {
            playlist = selected;
        }
        else
        {
            var span = _vm.Slots.AsSpan();
            playlist = new int[span.Length];
            var startIdx = Math.Max(0, _vm.SelectedIndex);
            for (var i = 0; i < span.Length; i++)
            {
                playlist[i] = span[(startIdx + i) % span.Length].MediaId;
            }
        }

        TrySetFullScreen(true);
        await SlideshowHost.StartAsync(_vm, playlist);
    }

    private void OnSlideshowExitRequested(object? sender, EventArgs e)
    {
        SlideshowHost.Stop();
        TrySetFullScreen(false);
    }

    private void TrySetFullScreen(bool fullScreen)
    {
        try
        {
            AppWindow.SetPresenter(fullScreen ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Overlapped);
        }
        catch { }
    }

    // --- Filter Ribbon Handlers ---

    private void OnFilterTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressFilterEvents || FilterTypeCombo?.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        _vm.FacetMediaType = tag switch
        {
            "Photo" => MediaType.Photo,
            "Video" => MediaType.Video,
            "RawPhoto" => MediaType.RawPhoto,
            _ => null
        };
    }

    private void OnFilterRatingChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressFilterEvents || FilterRatingCombo?.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        if (tag == "Unrated")
        {
            _vm.FacetMinRating = null;
            _vm.FacetOnlyUnrated = true;
        }
        else if (byte.TryParse(tag, out var stars))
        {
            _vm.FacetOnlyUnrated = false;
            _vm.FacetMinRating = stars;
        }
        else
        {
            _vm.FacetOnlyUnrated = false;
            _vm.FacetMinRating = null;
        }
    }

    private void OnFilterFlagChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressFilterEvents || FilterFlagCombo?.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        _vm.FacetFlag = tag switch
        {
            "Pick" => MediaFlag.Pick,
            "Reject" => MediaFlag.Reject,
            "None" => MediaFlag.None,
            _ => null
        };
    }

    private void OnFilterDateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressFilterEvents || FilterDateCombo?.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        if (Enum.TryParse<DateRangePreset>(tag, out var preset))
        {
            _vm.FacetDateRange = preset;
        }
    }

    private void OnToggleTagLogicClicked(object sender, RoutedEventArgs e)
    {
        _vm.FacetTagLogic = _vm.FacetTagLogic == TagFilterLogic.And ? TagFilterLogic.Or : TagFilterLogic.And;
    }

    private void OnClearFiltersClicked(object sender, RoutedEventArgs e)
    {
        _suppressFilterEvents = true;
        try
        {
            FilterTypeCombo.SelectedIndex = 0;
            FilterRatingCombo.SelectedIndex = 0;
            FilterFlagCombo.SelectedIndex = 0;
            FilterDateCombo.SelectedIndex = 0;
            FilterTagSuggestBox.Text = string.Empty;
            FilterTagSuggestBox.ItemsSource = null;
            SearchBox.Text = string.Empty;
        }
        finally
        {
            _suppressFilterEvents = false;
        }
        _vm.ClearAllFacetFilters();
    }

    private void OnFilterTagTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            var alreadyFiltered = _vm.IncludedTagFilters.Concat(_vm.ExcludedTagFilters).ToArray();
            sender.ItemsSource = TagSuggestionHelper.GetSuggestions(
                sender.Text,
                _vm.TagHierarchy,
                alreadyFiltered,
                commaSeparated: false);
        }
    }

    private void OnFilterTagSuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is string chosen)
        {
            sender.Text = chosen;
        }
    }

    private void OnFilterTagQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var tag = (args.ChosenSuggestion as string) ?? sender.Text;
        if (string.IsNullOrWhiteSpace(tag)) return;
        _vm.AddTagFilterChip(tag.Trim(), exclude: false);
        sender.Text = string.Empty;
        sender.ItemsSource = null;
    }

    private void OnIncludeTypedTagClicked(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(FilterTagSuggestBox.Text)) return;
        _vm.AddTagFilterChip(FilterTagSuggestBox.Text.Trim(), exclude: false);
        FilterTagSuggestBox.Text = string.Empty;
        FilterTagSuggestBox.ItemsSource = null;
    }

    private void OnExcludeTypedTagClicked(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(FilterTagSuggestBox.Text)) return;
        _vm.AddTagFilterChip(FilterTagSuggestBox.Text.Trim(), exclude: true);
        FilterTagSuggestBox.Text = string.Empty;
        FilterTagSuggestBox.ItemsSource = null;
    }

    private void OnBrowseTagsFlyoutOpening(object sender, object e)
    {
        BrowseTagsListView.ItemsSource = _vm.TagHierarchy;
    }

    private void OnBrowseTagItemClicked(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is TagNode tag)
        {
            _vm.AddTagFilterChip(tag.FullPath, exclude: false);
            BrowseTagsDropDown.Flyout?.Hide();
        }
    }

    private void OnBrowseTagRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not TagNode tag) return;
        e.Handled = true;

        var flyout = new MenuFlyout();
        var incItem = new MenuFlyoutItem { Text = $"Include Tag (+{tag.FullPath})" };
        incItem.Click += (_, _) =>
        {
            _vm.AddTagFilterChip(tag.FullPath, exclude: false);
            BrowseTagsDropDown.Flyout?.Hide();
        };
        var excItem = new MenuFlyoutItem { Text = $"Exclude Tag (NOT {tag.FullPath})" };
        excItem.Click += (_, _) =>
        {
            _vm.AddTagFilterChip(tag.FullPath, exclude: true);
            BrowseTagsDropDown.Flyout?.Hide();
        };
        flyout.Items.Add(incItem);
        flyout.Items.Add(excItem);
        flyout.ShowAt(BrowseTagsListView, e.GetPosition(BrowseTagsListView));
    }

    private void OnRescanClicked(object sender, RoutedEventArgs e) => _ = _vm.RescanAllFoldersAsync();
    private void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        _vm.SearchText = sender.Text;
        ClearFiltersButton.Visibility = _vm.HasActiveFacetFilters ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSortFieldChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SortFieldCombo?.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
            Enum.TryParse<MediaSortField>(tag, out var field))
        {
            _vm.SortField = field;
        }
    }

    private void OnSortDirectionClicked(object sender, RoutedEventArgs e) => _vm.ToggleSortDirection();
    private void OnToggleInspectorClicked(object sender, RoutedEventArgs e) => _vm.ToggleInspector();

    private void SetFilterBarVisible(bool visible)
    {
        FilterBarGrid.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        FilterBarToggle.IsChecked = visible;
    }

    private void OnToggleFilterBarClicked(object sender, RoutedEventArgs e)
    {
        SetFilterBarVisible(FilterBarToggle.IsChecked == true);
    }

    private void OnTileSizeChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_tileSizeDebounceTimer is null || _vm.Slots.Count == 0) return;
        _tileSizeDebounceTimer.Stop();
        _tileSizeDebounceTimer.Start();
    }

    private void OnNavAllMediaClicked(object sender, RoutedEventArgs e)
    {
        FoldersListView.SelectedItem = null;
        _vm.SelectNavFilter(ActiveNavFilter.AllMedia);
    }

    private void OnFolderItemClicked(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is FolderNode folder)
        {
            _vm.SelectNavFilter(ActiveNavFilter.Folder, folderId: folder.FolderId, title: folder.Name);
        }
    }

    private void OnFolderChevronClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int folderId })
        {
            _vm.ToggleFolderExpanded(folderId);
        }
    }

    private void OnExpandAllFoldersClicked(object sender, RoutedEventArgs e) => _vm.ExpandAllFolders();
    private void OnCollapseAllFoldersClicked(object sender, RoutedEventArgs e) => _vm.CollapseAllFolders();

    private static FolderNode? ResolveFolderFromSource(object? originalSource)
    {
        if (originalSource is FrameworkElement fe && fe.DataContext is FolderNode direct)
            return direct;
        var lvi = FindVisualAncestor<ListViewItem>(originalSource as DependencyObject);
        return lvi?.Content as FolderNode ?? lvi?.DataContext as FolderNode;
    }

    private void OnFolderListDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        var folder = ResolveFolderFromSource(e.OriginalSource);
        if (folder is not null && folder.HasChildren)
        {
            _vm.ToggleFolderExpanded(folder.FolderId);
            e.Handled = true;
        }
    }

    private void OnFolderListRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        var folder = ResolveFolderFromSource(e.OriginalSource);
        var flyout = new MenuFlyout();

        if (folder is null)
        {
            var addItem = new MenuFlyoutItem { Text = "Add Folder to Library...", Icon = new FontIcon { Glyph = "\uE8F4" } };
            addItem.Click += (_, _) => OnAddFolderClicked(this, new RoutedEventArgs());
            var expAll = new MenuFlyoutItem { Text = "Expand All", Icon = new FontIcon { Glyph = "\uE70D" } };
            expAll.Click += (_, _) => _vm.ExpandAllFolders();
            var colAll = new MenuFlyoutItem { Text = "Collapse All", Icon = new FontIcon { Glyph = "\uE76C" } };
            colAll.Click += (_, _) => _vm.CollapseAllFolders();
            flyout.Items.Add(addItem);
            flyout.Items.Add(new MenuFlyoutSeparator());
            flyout.Items.Add(expAll);
            flyout.Items.Add(colAll);
            flyout.ShowAt(FoldersListView, e.GetPosition(FoldersListView));
            return;
        }

        // Expand / Collapse
        if (folder.HasChildren)
        {
            var toggleItem = new MenuFlyoutItem
            {
                Text = folder.IsExpanded ? "Collapse" : "Expand",
                Icon = new FontIcon { Glyph = folder.IsExpanded ? "\uE76C" : "\uE70D" }
            };
            toggleItem.Click += (_, _) => _vm.ToggleFolderExpanded(folder.FolderId);
            flyout.Items.Add(toggleItem);
        }

        var expandAllItem = new MenuFlyoutItem { Text = "Expand All" };
        expandAllItem.Click += (_, _) => _vm.ExpandAllFolders();
        var collapseAllItem = new MenuFlyoutItem { Text = "Collapse All" };
        collapseAllItem.Click += (_, _) => _vm.CollapseAllFolders();
        flyout.Items.Add(expandAllItem);
        flyout.Items.Add(collapseAllItem);

        flyout.Items.Add(new MenuFlyoutSeparator());

        // Create / Rename
        var newSubItem = new MenuFlyoutItem
        {
            Text = "New Subfolder...",
            Icon = new FontIcon { Glyph = "\uE8F4" }
        };
        newSubItem.Click += (_, _) => _ = PromptCreateSubfolderAsync(folder);
        flyout.Items.Add(newSubItem);

        var renameItem = new MenuFlyoutItem
        {
            Text = "Rename...",
            Icon = new FontIcon { Glyph = "\uE8AC" }
        };
        renameItem.Click += (_, _) => _ = PromptRenameFolderAsync(folder);
        flyout.Items.Add(renameItem);

        flyout.Items.Add(new MenuFlyoutSeparator());

        // Cut / Copy / Paste
        var cutItem = new MenuFlyoutItem
        {
            Text = "Cut",
            Icon = new FontIcon { Glyph = "\uE8C6" }
        };
        cutItem.Click += (_, _) => _vm.CutFolder(folder);
        flyout.Items.Add(cutItem);

        var copyItem = new MenuFlyoutItem
        {
            Text = "Copy",
            Icon = new FontIcon { Glyph = "\uE8C8" }
        };
        copyItem.Click += (_, _) => _vm.CopyFolder(folder);
        flyout.Items.Add(copyItem);

        var pasteLabel = _vm.ClipboardFolder is not null
            ? (_vm.ClipboardIsCut ? $"Paste \"{_vm.ClipboardFolder.Name}\" (Move Here)" : $"Paste \"{_vm.ClipboardFolder.Name}\" (Copy Here)")
            : "Paste";
        var pasteItem = new MenuFlyoutItem
        {
            Text = pasteLabel,
            IsEnabled = _vm.HasClipboardFolder,
            Icon = new FontIcon { Glyph = "\uE77F" }
        };
        pasteItem.Click += (_, _) => _ = PasteFolderWithFeedbackAsync(folder);
        flyout.Items.Add(pasteItem);

        flyout.Items.Add(new MenuFlyoutSeparator());

        // Explorer / Copy Path
        var explorerItem = new MenuFlyoutItem
        {
            Text = "Open in File Explorer",
            Icon = new FontIcon { Glyph = "\uE8DA" }
        };
        explorerItem.Click += (_, _) =>
        {
            try
            {
                if (Directory.Exists(folder.Path))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder.Path}\"") { UseShellExecute = true });
                }
            }
            catch { }
        };
        flyout.Items.Add(explorerItem);

        var copyPathItem = new MenuFlyoutItem
        {
            Text = "Copy Folder Path",
            Icon = new FontIcon { Glyph = "\uE71B" }
        };
        copyPathItem.Click += (_, _) =>
        {
            try
            {
                var pkg = new DataPackage();
                pkg.SetText(folder.Path);
                Clipboard.SetContent(pkg);
                _vm.StatusText = "Copied folder path to clipboard.";
            }
            catch { }
        };
        flyout.Items.Add(copyPathItem);

        flyout.Items.Add(new MenuFlyoutSeparator());

        // Remove from WinPic Library (non-destructive) — shown for watched root folders
        if (folder.IsWatchedRoot)
        {
            var removeLibraryItem = new MenuFlyoutItem
            {
                Text = "Remove from Library...",
                Icon = new FontIcon { Glyph = "\uE738" }
            };
            removeLibraryItem.Click += (_, _) => _ = ConfirmRemoveFolderFromLibraryAsync(folder);
            flyout.Items.Add(removeLibraryItem);
        }

        // Delete Folder from disk (moves to Windows Recycle Bin)
        var deleteFolderItem = new MenuFlyoutItem
        {
            Text = "Delete Folder (Recycle Bin)...",
            Icon = new FontIcon { Glyph = "\uE74D" }
        };
        deleteFolderItem.Click += (_, _) => _ = ConfirmDeleteFolderToRecycleBinAsync(folder);
        flyout.Items.Add(deleteFolderItem);

        flyout.ShowAt(FoldersListView, e.GetPosition(FoldersListView));
    }

    private async Task PromptCreateSubfolderAsync(FolderNode parent)
    {
        var nameBox = new TextBox
        {
            PlaceholderText = "New folder name",
            Text = "New Folder"
        };
        nameBox.SelectAll();

        var dialog = new ContentDialog
        {
            Title = $"New Subfolder in \"{parent.Name}\"",
            Content = nameBox,
            PrimaryButtonText = "Create",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var (ok, err) = await _vm.CreateSubfolderAsync(parent, nameBox.Text);
        if (!ok)
        {
            await ShowSimpleMessageAsync("Create Folder Failed", err ?? "Could not create subfolder.");
        }
    }

    private async Task PromptRenameFolderAsync(FolderNode folder)
    {
        var nameBox = new TextBox
        {
            Header = "New Folder Name",
            Text = folder.Name
        };
        nameBox.SelectAll();

        var dialog = new ContentDialog
        {
            Title = $"Rename Folder \"{folder.Name}\"",
            Content = nameBox,
            PrimaryButtonText = "Rename",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        if (_vm.IsViewerMode && _vm.SelectedMedia is not null &&
            _vm.SelectedMedia.FilePath.StartsWith(folder.Path, StringComparison.OrdinalIgnoreCase))
        {
            ViewerVideoPlayer.Source = null;
        }

        var (ok, err) = await _vm.RenameFolderAsync(folder, nameBox.Text);
        if (!ok)
        {
            await ShowSimpleMessageAsync("Rename Folder Failed", err ?? "Could not rename folder.");
        }
    }

    private async Task PasteFolderWithFeedbackAsync(FolderNode targetFolder)
    {
        if (_vm.ClipboardIsCut && _vm.ClipboardFolder is not null && _vm.IsViewerMode &&
            _vm.SelectedMedia is not null &&
            _vm.SelectedMedia.FilePath.StartsWith(_vm.ClipboardFolder.Path, StringComparison.OrdinalIgnoreCase))
        {
            ViewerVideoPlayer.Source = null;
        }

        var (ok, err) = await _vm.PasteFolderIntoAsync(targetFolder);
        if (!ok)
        {
            await ShowSimpleMessageAsync("Paste Folder Failed", err ?? "Could not paste folder.");
        }
    }

    private async Task ConfirmRemoveFolderFromLibraryAsync(FolderNode folder)
    {
        var dialog = new ContentDialog
        {
            Title = "Remove Folder from WinPic Library",
            Content = $"Remove \"{folder.Name}\" ({folder.Path}) from WinPic?\n\nYour photos, videos, and folders on disk will NOT be deleted — they will simply stop appearing in WinPic.",
            PrimaryButtonText = "Remove from Library",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await _vm.RemoveWatchedFolderAsync(folder.FolderId, folder.Path);
        }
    }

    private async Task ConfirmDeleteFolderToRecycleBinAsync(FolderNode folder)
    {
        var dialog = new ContentDialog
        {
            Title = "Delete Folder",
            Content = $"Are you sure you want to move the folder \"{folder.Name}\" and ALL photos, videos, and subfolders inside it to the Windows Recycle Bin?\n\nLocation: {folder.Path}",
            PrimaryButtonText = "Move to Recycle Bin",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        if (_vm.IsViewerMode && _vm.SelectedMedia is not null &&
            _vm.SelectedMedia.FilePath.StartsWith(folder.Path, StringComparison.OrdinalIgnoreCase))
        {
            ViewerVideoPlayer.Source = null;
            ViewerPhotoImage.Source = null;
        }

        var (ok, err) = await _vm.DeleteFolderToRecycleBinAsync(folder);
        if (!ok)
        {
            await ShowSimpleMessageAsync("Delete Folder Failed", err ?? "Could not move folder to Recycle Bin.");
        }
    }

    private async Task ShowSimpleMessageAsync(string title, string message)
    {
        var dlg = new ContentDialog
        {
            Title = title,
            Content = message,
            CloseButtonText = "OK",
            XamlRoot = RootGrid.XamlRoot
        };
        await dlg.ShowAsync();
    }

    private void OnBackToGalleryClicked(object sender, RoutedEventArgs e) => _vm.CloseViewer();
    private void OnPrevItemClicked(object sender, RoutedEventArgs e) => _ = _vm.PreviousItemAsync();
    private void OnNextItemClicked(object sender, RoutedEventArgs e) => _ = _vm.NextItemAsync();

    private void OnPhotoZoomViewerSizeChanged(object sender, SizeChangedEventArgs e) => UpdatePhotoFitHostSize();

    private void UpdatePhotoFitHostSize()
    {
        var w = PhotoZoomViewer.ViewportWidth > 0 ? PhotoZoomViewer.ViewportWidth : PhotoZoomViewer.ActualWidth;
        var h = PhotoZoomViewer.ViewportHeight > 0 ? PhotoZoomViewer.ViewportHeight : PhotoZoomViewer.ActualHeight;
        if (w <= 0 || h <= 0) return;

        PhotoViewportHost.Width = w;
        PhotoViewportHost.Height = h;
    }

    private void OnViewerZoomInClicked(object sender, RoutedEventArgs e) =>
        PhotoZoomViewer.ChangeView(null, null, Math.Min(12f, PhotoZoomViewer.ZoomFactor * 1.25f));

    private void OnViewerZoomOutClicked(object sender, RoutedEventArgs e) =>
        PhotoZoomViewer.ChangeView(null, null, Math.Max(0.5f, PhotoZoomViewer.ZoomFactor / 1.25f));

    private void OnViewerZoomFitClicked(object sender, RoutedEventArgs e)
    {
        if (ViewerVideoPlayer.Visibility == Visibility.Visible)
        {
            ViewerVideoPlayer.Stretch = Stretch.Uniform;
            return;
        }

        UpdatePhotoFitHostSize();
        PhotoZoomViewer.ChangeView(0, 0, 1.0f, disableAnimation: false);
    }

    private void OnViewerZoom100Clicked(object sender, RoutedEventArgs e)
    {
        if (ViewerVideoPlayer.Visibility == Visibility.Visible) return;

        UpdatePhotoFitHostSize();
        var hostW = PhotoViewportHost.Width;
        var hostH = PhotoViewportHost.Height;
        if (hostW > 0 && hostH > 0 && _currentDecodedWidth > 0 && _currentDecodedHeight > 0)
        {
            var scale = PhotoZoomViewer.XamlRoot?.RasterizationScale ?? 1.0;
            var imgDipW = _currentDecodedWidth / scale;
            var imgDipH = _currentDecodedHeight / scale;
            var fitScale = Math.Min(hostW / imgDipW, hostH / imgDipH);
            var actualZoom = fitScale > 0 ? (float)Math.Clamp(1.0 / fitScale, 1.0, 12.0) : 2.0f;
            PhotoZoomViewer.ChangeView(null, null, actualZoom, disableAnimation: false);
        }
        else
        {
            PhotoZoomViewer.ChangeView(null, null, 2.0f, disableAnimation: false);
        }
    }

    private void OnVideoStepBackClicked(object sender, RoutedEventArgs e)
    {
        if (ViewerVideoPlayer.MediaPlayer is { } mp) { mp.Pause(); mp.StepBackwardOneFrame(); }
    }

    private void OnVideoStepForwardClicked(object sender, RoutedEventArgs e)
    {
        if (ViewerVideoPlayer.MediaPlayer is { } mp) { mp.Pause(); mp.StepForwardOneFrame(); }
    }

    // --- Phase 3: Photo Editor, Batch Export, Video Frame Capture & Trim Handlers ---

    private async void OnEditPhotoClicked(object sender, RoutedEventArgs e)
    {
        var item = _vm.SelectedMedia;
        if (item is null && _vm.SelectedMediaId > 0)
        {
            item = await _vm.ResolveMediaItemAsync(_vm.SelectedMediaId);
        }
        if (item is null || item.MediaType == MediaType.Video)
        {
            _vm.StatusText = "Select a photo to open in the Photo Editor.";
            return;
        }
        await OpenPhotoEditorForItemAsync(item);
    }

    private async Task OpenPhotoEditorForItemAsync(MediaItem item)
    {
        if (item.MediaType == MediaType.Video) return;
        SearchBox.Visibility = Visibility.Collapsed;
        await PhotoEditorHost.OpenAsync(_vm, item);
        if (PhotoEditorHost.Visibility != Visibility.Visible)
        {
            SearchBox.Visibility = Visibility.Visible;
        }
    }

    private void OnPhotoEditorClosed(object? sender, bool savedOrChanged)
    {
        SearchBox.Visibility = Visibility.Visible;
        if (savedOrChanged && _vm.IsViewerMode && _vm.SelectedMedia is not null)
        {
            _ = DisplayViewerItemAsync(_vm.SelectedMedia);
        }
    }

    private async void OnPhotoEditorExportRequested(object? sender, (MediaItem Item, PhotoEditRecipe Recipe) e)
    {
        try
        {
            await Phase3Dialogs.ShowBatchExportDialogAsync(this, RootGrid.XamlRoot, _vm, new[] { e.Item }, e.Recipe);
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"Export error: {ex.Message}";
        }
    }

    private async void OnBatchExportClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var items = await _vm.GetSelectedMediaItemsAsync();
            if (items.Count == 0 && _vm.SelectedMedia is not null)
            {
                items = new[] { _vm.SelectedMedia };
            }
            await Phase3Dialogs.ShowBatchExportDialogAsync(this, RootGrid.XamlRoot, _vm, items);
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"Export error: {ex.Message}";
        }
    }

    private async void OnCopyEditsClicked(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedMediaId <= 0)
        {
            _vm.StatusText = "Select a photo first to copy its edits.";
            return;
        }
        await _vm.CopyEditRecipeFromMediaAsync(_vm.SelectedMediaId);
    }

    private async void OnPasteEditsClicked(object sender, RoutedEventArgs e)
    {
        if (!_vm.HasCopiedEditRecipe)
        {
            _vm.StatusText = "No copied photo edits available. Edit a photo and choose Copy Edits first.";
            return;
        }
        var ids = _vm.GetSelectedMediaIds();
        if (ids.Length == 0)
        {
            _vm.StatusText = "Select one or more photos to paste edits onto.";
            return;
        }
        await _vm.PasteCopiedEditsAsync(ids);
        if (_vm.IsViewerMode && _vm.SelectedMedia is not null)
        {
            await DisplayViewerItemAsync(_vm.SelectedMedia);
        }
    }

    private async void OnVideoCaptureFrameClicked(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedMedia is not { MediaType: MediaType.Video } video) return;

        double? posSec = null;
        if (ViewerVideoPlayer.MediaPlayer?.PlaybackSession is { } session)
        {
            ViewerVideoPlayer.MediaPlayer.Pause();
            posSec = session.Position.TotalSeconds;
        }

        await _vm.ConvertMediaItemsAsync(new[] { video.MediaId }, MediaConvertFormat.VideoFrameJpeg, posSec);
    }

    private async void OnVideoTrimClicked(object sender, RoutedEventArgs e)
    {
        var item = _vm.SelectedMedia;
        if (item is null && _vm.SelectedMediaId > 0)
        {
            item = await _vm.ResolveMediaItemAsync(_vm.SelectedMediaId);
        }
        if (item is null || item.MediaType != MediaType.Video)
        {
            _vm.StatusText = "Select a video to trim.";
            return;
        }

        double? posSec = null;
        if (_vm.IsViewerMode && ViewerVideoPlayer.MediaPlayer?.PlaybackSession is { } session)
        {
            ViewerVideoPlayer.MediaPlayer.Pause();
            posSec = session.Position.TotalSeconds;
        }

        await Phase3Dialogs.ShowVideoTrimDialogAsync(RootGrid.XamlRoot, _vm, item, posSec);
    }

    // --- Phase 4: People Hub, Interactive Face Tagging, Create Suite, Print Studio & Windows Share ---

    private async void OnPeopleHubClicked(object sender, RoutedEventArgs e)
    {
        if (PeopleHubHost.Visibility == Visibility.Visible) return;
        try
        {
            await Phase4Dialogs.ShowPeopleHubOverlayAsync(PeopleHubHost, _vm, personName =>
            {
                SetFilterBarVisible(true);
                _vm.FilterGalleryByPerson(personName);
            });
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"People Hub error: {ex.Message}";
        }
    }

    private async void OnCreateCollageClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var items = await GetSelectedOrActiveMediaItemsAsync();
            await Phase4Dialogs.ShowCollageDialogAsync(RootGrid.XamlRoot, _vm, items);
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"Collage error: {ex.Message}";
        }
    }

    private async void OnCreatePanoramaClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var items = await GetSelectedOrActiveMediaItemsAsync();
            await Phase4Dialogs.ShowPanoramaDialogAsync(RootGrid.XamlRoot, _vm, items);
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"Panorama error: {ex.Message}";
        }
    }

    private async void OnCreatePhotoFuseClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var items = await GetSelectedOrActiveMediaItemsAsync();
            await Phase4Dialogs.ShowPhotoFuseDialogAsync(RootGrid.XamlRoot, _vm, items);
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"Photo Fuse error: {ex.Message}";
        }
    }

    private async void OnPrintStudioClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var items = await GetSelectedOrActiveMediaItemsAsync();
            await Phase4Dialogs.ShowPrintStudioDialogAsync(this, RootGrid.XamlRoot, _vm, items);
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"Print Studio error: {ex.Message}";
        }
    }

    private async void OnShareSelectedClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var items = await GetSelectedOrActiveMediaItemsAsync();
            if (items.Count == 0)
            {
                _vm.StatusText = "Select one or more photos or videos to share.";
                return;
            }
            WindowsShareHelper.ShareFiles(this, items.Select(i => i.FilePath).ToArray());
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"Share error: {ex.Message}";
        }
    }

    private async Task<IReadOnlyList<MediaItem>> GetSelectedOrActiveMediaItemsAsync()
    {
        var items = await _vm.GetSelectedMediaItemsAsync();
        if (items.Count == 0 && _vm.SelectedMedia is not null)
        {
            items = new[] { _vm.SelectedMedia };
        }
        return items;
    }

    private async void OnViewerFacesToggled(object sender, RoutedEventArgs e)
    {
        var show = ViewerFacesToggle.IsChecked == true;
        ViewerAddFaceBtn.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
        {
            ViewerFaceOverlayCanvas.Visibility = Visibility.Collapsed;
            ViewerFaceOverlayCanvas.Children.Clear();
            return;
        }

        if (_vm.SelectedMedia is { MediaType: not MediaType.Video } item)
        {
            await RefreshViewerFacesAsync(item, autoDetectIfEmpty: true);
        }
    }

    private async Task RefreshViewerFacesAsync(MediaItem item, bool autoDetectIfEmpty)
    {
        var faces = await _vm.GetFaceRegionsAsync(item.MediaId);
        if (faces.Count == 0 && autoDetectIfEmpty && _vm.PeopleService.IsFaceAiReady)
        {
            _vm.StatusText = $"Detecting faces in {item.FileName}...";
            faces = await _vm.ScanSinglePhotoFacesAsync(item);
        }

        _viewerFaces = faces;
        ViewerFaceOverlayCanvas.Visibility = ViewerFacesToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        RenderViewerFaceBoxes();
    }

    private void OnViewerPhotoImageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ViewerFacesToggle.IsChecked == true)
        {
            RenderViewerFaceBoxes();
        }
    }

    private void RenderViewerFaceBoxes()
    {
        ViewerFaceOverlayCanvas.Children.Clear();
        if (ViewerFacesToggle.IsChecked != true || _viewerFaces.Count == 0) return;

        var imgW = ViewerPhotoImage.ActualWidth;
        var imgH = ViewerPhotoImage.ActualHeight;
        if (imgW <= 4 || imgH <= 4) return;

        Windows.Foundation.Point origin;
        try
        {
            origin = ViewerPhotoImage.TransformToVisual(ViewerFaceOverlayCanvas).TransformPoint(new Windows.Foundation.Point(0, 0));
        }
        catch
        {
            return;
        }

        foreach (var face in _viewerFaces)
        {
            var left = origin.X + face.RectX * imgW;
            var top = origin.Y + face.RectY * imgH;
            var width = Math.Max(26, face.RectW * imgW);
            var height = Math.Max(26, face.RectH * imgH);

            var borderBrush = face.IsConfirmed
                ? new SolidColorBrush(Microsoft.UI.Colors.LimeGreen)
                : new SolidColorBrush(Microsoft.UI.Colors.DeepSkyBlue);

            var faceBox = new Border
            {
                Width = width,
                Height = height,
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(2),
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(20, 255, 255, 255))
            };
            Canvas.SetLeft(faceBox, left);
            Canvas.SetTop(faceBox, top);
            ViewerFaceOverlayCanvas.Children.Add(faceBox);

            var labelBtn = new Button
            {
                Content = face.DisplayLabel,
                FontSize = 11,
                Padding = new Thickness(8, 3, 8, 3),
                Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(215, 20, 22, 26)),
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4)
            };
            var capturedFace = face;
            labelBtn.Click += async (_, _) => await ShowTagFaceFlyoutAsync(labelBtn, capturedFace);
            Canvas.SetLeft(labelBtn, left);
            Canvas.SetTop(labelBtn, top + height + 3);
            ViewerFaceOverlayCanvas.Children.Add(labelBtn);
        }
    }

    private async Task ShowTagFaceFlyoutAsync(FrameworkElement anchor, FaceRegionItem face)
    {
        var existingPeople = await _vm.GetPeopleSummariesAsync();
        var flyout = new Flyout();
        var panel = new StackPanel { Spacing = 8, Width = 220 };
        var box = new AutoSuggestBox
        {
            PlaceholderText = "Type person's name...",
            Text = face.PersonName ?? string.Empty
        };
        box.TextChanged += (s, args) =>
        {
            if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
            {
                var q = s.Text.Trim();
                s.ItemsSource = existingPeople
                    .Select(p => p.DisplayName)
                    .Where(n => string.IsNullOrEmpty(q) || n.Contains(q, StringComparison.OrdinalIgnoreCase))
                    .Take(8)
                    .ToList();
            }
        };

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var saveBtn = new Button
        {
            Content = "Confirm",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            FontSize = 12
        };
        saveBtn.Click += async (_, _) =>
        {
            var name = box.Text.Trim();
            if (string.IsNullOrWhiteSpace(name)) return;
            flyout.Hide();
            await _vm.AssignFacesToPersonAsync(new[] { face.FaceId }, name);
            if (_vm.SelectedMedia is not null)
            {
                await RefreshViewerFacesAsync(_vm.SelectedMedia, autoDetectIfEmpty: false);
            }
        };

        var removeBtn = new Button { Content = "Delete Box", FontSize = 12 };
        removeBtn.Click += async (_, _) =>
        {
            flyout.Hide();
            await _vm.RemoveFaceRegionAsync(face.FaceId, deleteRegion: true);
            if (_vm.SelectedMedia is not null)
            {
                await RefreshViewerFacesAsync(_vm.SelectedMedia, autoDetectIfEmpty: false);
            }
        };

        btnRow.Children.Add(saveBtn);
        btnRow.Children.Add(removeBtn);
        panel.Children.Add(new TextBlock { Text = "Tag Person", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 13 });
        panel.Children.Add(box);
        panel.Children.Add(btnRow);
        flyout.Content = panel;
        flyout.ShowAt(anchor);
    }

    private async void OnViewerAddManualFaceClicked(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedMedia is not { MediaType: not MediaType.Video } item) return;

        var nameBox = new TextBox { PlaceholderText = "Person's name (e.g. Alice)" };
        var dlg = new ContentDialog
        {
            Title = "Add Person Tag",
            Content = nameBox,
            PrimaryButtonText = "Add Face Tag",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        var name = nameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name)) return;

        // Place centered face region (user can also see/tag immediately, synced to MP:RegionInfo & MWG-RS)
        await _vm.AddManualFaceAsync(item.MediaId, 0.38f, 0.22f, 0.24f, 0.28f, name);
        await RefreshViewerFacesAsync(item, autoDetectIfEmpty: false);
    }

    private void OnRateButtonClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string s && byte.TryParse(s, out var rating))
            _ = _vm.SetRatingAsync(rating);
    }

    private void OnFlagPickClicked(object sender, RoutedEventArgs e) => _ = _vm.SetFlagAsync(MediaFlag.Pick);
    private void OnFlagRejectClicked(object sender, RoutedEventArgs e) => _ = _vm.SetFlagAsync(MediaFlag.Reject);
    private void OnFlagClearClicked(object sender, RoutedEventArgs e) => _ = _vm.SetFlagAsync(MediaFlag.None);

    private void OnCaptionLostFocus(object sender, RoutedEventArgs e)
    {
        _vm.EditableCaption = CaptionTextBox.Text;
        _ = _vm.SaveCaptionAsync();
    }

    private void OnSaveLocationClicked(object sender, RoutedEventArgs e)
    {
        double? lat = double.TryParse(LatBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedLat) ? parsedLat : null;
        double? lon = double.TryParse(LonBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedLon) ? parsedLon : null;
        _ = _vm.SaveLocationAsync(LocationNameBox.Text, lat, lon);
    }

    private void OnNewTagTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            var existingOnItem = _vm.SelectedCount == 1 ? _vm.SelectedMedia?.Tags : null;
            sender.ItemsSource = WinPic.Core.Services.TagSuggestionHelper.GetSuggestions(
                sender.Text,
                _vm.TagHierarchy,
                existingOnItem,
                commaSeparated: false);
        }
    }

    private void OnNewTagSuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is string chosen)
        {
            sender.Text = chosen;
        }
    }

    private void OnNewTagQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var tagToAdd = (args.ChosenSuggestion as string) ?? sender.Text;
        if (string.IsNullOrWhiteSpace(tagToAdd)) return;

        _vm.NewTagInput = tagToAdd.Trim();
        sender.Text = string.Empty;
        sender.ItemsSource = null;
        _ = _vm.AddTagToSelectedAsync();
    }

    private void OnAddTagClicked(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(NewTagSuggestBox.Text)) return;
        _vm.NewTagInput = NewTagSuggestBox.Text.Trim();
        NewTagSuggestBox.Text = string.Empty;
        NewTagSuggestBox.ItemsSource = null;
        _ = _vm.AddTagToSelectedAsync();
    }

    private void OnRemoveTagClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
            _ = _vm.RemoveTagFromSelectedAsync(tag);
    }

    private int GetGalleryColumnCount()
    {
        var availW = GalleryScrollViewer.ViewportWidth > 0
            ? Math.Max(0, GalleryScrollViewer.ViewportWidth - 32)
            : Math.Max(0, GalleryScrollViewer.ActualWidth - 48);
        if (availW <= 0) return Math.Max(1, _currentColumnCount);

        var (minW, _) = ComputeTileDimensions(TileSizeSlider?.Value ?? 180);
        const double spacing = 4.0;
        return Math.Max(1, (int)Math.Floor((availW + spacing) / (Math.Max(1.0, minW) + spacing)));
    }

    private void ScrollGalleryIndexIntoView(int index)
    {
        if (GalleryScrollViewer.Visibility != Visibility.Visible || index < 0 || index >= _vm.Slots.Count) return;

        var targetId = _vm.Slots[index].MediaId;
        foreach (var tile in _realizedTiles.Keys)
        {
            if (tile.MediaId == targetId)
            {
                tile.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                return;
            }
        }

        // Exact pixel-accurate scroll using GalleryVisualRow.TopY (works identically in Grouped & Flat modes!)
        foreach (var row in _galleryRows)
        {
            if (row.Kind != GalleryRowKind.MediaStrip || row.SourceSlots is null) continue;
            for (var i = 0; i < row.SlotCount; i++)
            {
                if (row.SourceSlots[row.StartSlotIndex + i].MediaId == targetId)
                {
                    var itemTop = row.TopY;
                    var itemBottom = row.TopY + row.RowHeight;
                    var vTop = GalleryScrollViewer.VerticalOffset;
                    var vBottom = vTop + GalleryScrollViewer.ViewportHeight;
                    if (itemTop < vTop)
                    {
                        GalleryScrollViewer.ChangeView(null, itemTop, null, disableAnimation: true);
                    }
                    else if (itemBottom > vBottom)
                    {
                        GalleryScrollViewer.ChangeView(null, Math.Max(0, itemBottom - GalleryScrollViewer.ViewportHeight + 20), null, disableAnimation: true);
                    }
                    return;
                }
            }
        }
    }

    private bool IsControlConsumingArrowsFocused()
    {
        var focused = FocusManager.GetFocusedElement(Content.XamlRoot) as DependencyObject;
        while (focused is not null)
        {
            if (focused is TextBox or AutoSuggestBox or ComboBox or Slider or ListView or ListViewItem)
            {
                return true;
            }
            focused = VisualTreeHelper.GetParent(focused);
        }
        return false;
    }

    private bool IsTextInputFocused()
    {
        var focused = FocusManager.GetFocusedElement(Content.XamlRoot) as DependencyObject;
        while (focused is not null)
        {
            if (focused is TextBox or AutoSuggestBox or PasswordBox or NumberBox or RichEditBox)
            {
                return true;
            }
            focused = VisualTreeHelper.GetParent(focused);
        }
        return false;
    }

    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (SlideshowHost.Visibility == Visibility.Visible ||
            PhotoEditorHost.Visibility == Visibility.Visible ||
            PeopleHubHost.Visibility == Visibility.Visible) return;

        // Delete / Backspace -> confirm and move selected item(s) to Recycle Bin (both Gallery AND Single Media View!)
        if ((e.Key == VirtualKey.Delete || e.Key == VirtualKey.Back) &&
            !_isDeleteDialogOpen &&
            !IsTextInputFocused() &&
            (_vm.IsViewerMode || GalleryScrollViewer.Visibility == Visibility.Visible))
        {
            if (_vm.GetSelectedMediaIds().Length > 0)
            {
                e.Handled = true;
                _ = ConfirmAndDeleteSelectedAsync();
                return;
            }
        }

        if (_vm.IsViewerMode || GalleryScrollViewer.Visibility != Visibility.Visible) return;
        if (IsControlConsumingArrowsFocused()) return;

        var shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        switch (e.Key)
        {
            case VirtualKey.Left:
                GalleryScrollViewer.Focus(FocusState.Programmatic);
                _ = _vm.MoveSelectionByOffsetAsync(-1, shift);
                e.Handled = true;
                break;
            case VirtualKey.Right:
                GalleryScrollViewer.Focus(FocusState.Programmatic);
                _ = _vm.MoveSelectionByOffsetAsync(1, shift);
                e.Handled = true;
                break;
            case VirtualKey.Up:
                GalleryScrollViewer.Focus(FocusState.Programmatic);
                if (_vm.IsGroupedMode)
                    _ = _vm.MoveSelectionVerticallyInGroupsAsync(-1, GetGalleryColumnCount(), shift);
                else
                    _ = _vm.MoveSelectionByOffsetAsync(-GetGalleryColumnCount(), shift);
                e.Handled = true;
                break;
            case VirtualKey.Down:
                GalleryScrollViewer.Focus(FocusState.Programmatic);
                if (_vm.IsGroupedMode)
                    _ = _vm.MoveSelectionVerticallyInGroupsAsync(1, GetGalleryColumnCount(), shift);
                else
                    _ = _vm.MoveSelectionByOffsetAsync(GetGalleryColumnCount(), shift);
                e.Handled = true;
                break;
            case VirtualKey.Home:
                GalleryScrollViewer.Focus(FocusState.Programmatic);
                _ = _vm.SelectIndexAsync(0, shift);
                e.Handled = true;
                break;
            case VirtualKey.End:
                GalleryScrollViewer.Focus(FocusState.Programmatic);
                _ = _vm.SelectIndexAsync(_vm.Slots.Count - 1, shift);
                e.Handled = true;
                break;
        }
    }

    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (SlideshowHost.Visibility == Visibility.Visible ||
            PhotoEditorHost.Visibility == Visibility.Visible ||
            PeopleHubHost.Visibility == Visibility.Visible) return;
        var focused = FocusManager.GetFocusedElement(Content.XamlRoot);
        if (focused is TextBox or AutoSuggestBox) return;

        var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        if (ctrl && e.Key == VirtualKey.F)
        {
            SearchBox.Focus(FocusState.Programmatic);
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == VirtualKey.A && !_vm.IsViewerMode)
        {
            _ = _vm.SelectAllVisibleAsync();
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == VirtualKey.P)
        {
            OnPrintStudioClicked(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.F5:
                _ = StartSlideshowAsync();
                e.Handled = true;
                break;
            case VirtualKey.Escape when _vm.IsViewerMode:
                _vm.CloseViewer();
                e.Handled = true;
                break;
            case VirtualKey.Enter when !_vm.IsViewerMode && _vm.SelectedMediaId > 0:
                _ = _vm.OpenViewerAsync(_vm.SelectedMediaId);
                e.Handled = true;
                break;
            case VirtualKey.Right:
                _ = _vm.NextItemAsync();
                e.Handled = true;
                break;
            case VirtualKey.Left:
                _ = _vm.PreviousItemAsync();
                e.Handled = true;
                break;
            case VirtualKey.I:
                _vm.ToggleInspector();
                e.Handled = true;
                break;
            case VirtualKey.E when _vm.SelectedMediaId > 0:
                OnEditPhotoClicked(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case VirtualKey.P:
                _ = _vm.SetFlagAsync(MediaFlag.Pick);
                e.Handled = true;
                break;
            case VirtualKey.X:
                _ = _vm.SetFlagAsync(MediaFlag.Reject);
                e.Handled = true;
                break;
            case VirtualKey.U:
                _ = _vm.SetFlagAsync(MediaFlag.None);
                e.Handled = true;
                break;
            case VirtualKey.Number0: _ = _vm.SetRatingAsync(0); e.Handled = true; break;
            case VirtualKey.Number1: _ = _vm.SetRatingAsync(1); e.Handled = true; break;
            case VirtualKey.Number2: _ = _vm.SetRatingAsync(2); e.Handled = true; break;
            case VirtualKey.Number3: _ = _vm.SetRatingAsync(3); e.Handled = true; break;
            case VirtualKey.Number4: _ = _vm.SetRatingAsync(4); e.Handled = true; break;
            case VirtualKey.Number5: _ = _vm.SetRatingAsync(5); e.Handled = true; break;
            case (VirtualKey)188 when _vm.IsViewerMode:
                OnVideoStepBackClicked(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case (VirtualKey)190 when _vm.IsViewerMode:
                OnVideoStepForwardClicked(this, new RoutedEventArgs());
                e.Handled = true;
                break;
        }
    }
}
