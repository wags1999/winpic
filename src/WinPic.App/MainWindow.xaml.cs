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
using WinPic.App.ViewModels;
using WinPic.Core.Models;
using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;

namespace WinPic.App;

public sealed partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private CancellationTokenSource? _viewerLoadCts;
    private readonly HashSet<MediaTileControl> _realizedTiles = new();
    private readonly HashSet<UniformGridLayout> _activeGroupLayouts = new();
    private static DataTemplate? _sharedMediaTileTemplate;
    private int _currentDecodedWidth;
    private int _currentDecodedHeight;
    private bool _suppressFilterEvents;
    private bool _isDeleteDialogOpen;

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

        _vm.SetUiDispatcher(
            action => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () => action()),
            action => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => action()));

        GalleryRepeater.ItemsSource = _vm.Slots;
        FoldersListView.ItemsSource = _vm.WatchedFolders;
        TagsListView.ItemsSource = _vm.TagHierarchy;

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
            ApplyTileDimensionsToLayouts();
            SyncGalleryViewMode(forceRefreshFlat: true);
        });
        _vm.MediaDetailsUpdated += (_, item) => DispatcherQueue.TryEnqueue(() =>
        {
            foreach (var tile in _realizedTiles)
            {
                if (tile.MediaId == item.MediaId)
                {
                    tile.UpdateMetadata(item);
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
            FoldersListView.ItemsSource = _vm.WatchedFolders;
            TagsListView.ItemsSource = _vm.TagHierarchy;
        });

        Closed += (_, _) => _vm.Dispose();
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

    private void OnGalleryElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is not MediaTileControl tile) return;
        if (args.Index < 0 || args.Index >= _vm.Slots.Count) return;

        AttachAndBindTile(tile, _vm.Slots[args.Index]);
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

        _realizedTiles.Add(tile);
        tile.Tag = slot.MediaId;

        _ = BindTileAsync(tile, slot);
    }

    private void OnTileRatingChanged(int mediaId, byte rating) => _ = _vm.SetSingleItemRatingAsync(mediaId, rating);
    private void OnTileCaptionChanged(int mediaId, string caption) => _ = _vm.SetSingleItemCaptionAsync(mediaId, caption);

    private async Task BindTileAsync(MediaTileControl tile, MediaIndexSlot slot)
    {
        try
        {
            var mode = _vm.ViewMode;
            string? path;
            MediaItem? details = null;

            if (mode == GalleryViewMode.Thumbnails)
            {
                path = await _vm.ResolveFilePathAsync(slot.MediaId).ConfigureAwait(false);
            }
            else
            {
                details = await _vm.ResolveMediaItemAsync(slot.MediaId).ConfigureAwait(false);
                path = details?.FilePath;
            }

            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (_realizedTiles.Contains(tile) && tile.Tag is int expectedId && expectedId == slot.MediaId)
                {
                    tile.BindSlot(slot, path, _vm.IsMediaSelected(slot.MediaId), _vm.ThumbnailScheduler, mode, details);
                }
            });
        }
        catch { }
    }

    private void OnGalleryElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is MediaTileControl tile)
        {
            _realizedTiles.Remove(tile);
            tile.Tag = null;
            tile.Reset();
        }
    }

    private void UpdateTileSelectionVisuals()
    {
        foreach (var tile in _realizedTiles)
        {
            if (tile.MediaId > 0)
            {
                tile.SetSelected(_vm.IsMediaSelected(tile.MediaId));
            }
        }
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

    private void ApplyTileDimensionsToLayouts()
    {
        if (GalleryGridLayout is null) return;
        var baseSize = TileSizeSlider?.Value ?? 180;
        var (w, h) = ComputeTileDimensions(baseSize);
        GalleryGridLayout.MinItemWidth = w;
        GalleryGridLayout.MinItemHeight = h;

        foreach (var layout in _activeGroupLayouts)
        {
            layout.MinItemWidth = w;
            layout.MinItemHeight = h;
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

    private void SyncGalleryViewMode(bool forceRefreshFlat = false)
    {
        _realizedTiles.Clear();
        _activeGroupLayouts.Clear();
        ApplyTileDimensionsToLayouts();

        if (_vm.IsGroupedMode && _vm.Groups.Count > 0)
        {
            GalleryRepeater.Visibility = Visibility.Collapsed;
            GroupedGalleryRepeater.Visibility = Visibility.Visible;
            GroupedGalleryRepeater.ItemsSource = null;
            GroupedGalleryRepeater.ItemsSource = _vm.Groups;
        }
        else
        {
            GroupedGalleryRepeater.ItemsSource = null;
            GroupedGalleryRepeater.Visibility = Visibility.Collapsed;
            GalleryRepeater.Visibility = Visibility.Visible;
            if (forceRefreshFlat)
            {
                GalleryRepeater.ItemsSource = null;
                GalleryRepeater.ItemsSource = _vm.Slots;
            }
        }

        RebuildGroupByToolbarFlyout();
    }

    private static DataTemplate GetSharedMediaTileTemplate()
    {
        _sharedMediaTileTemplate ??= (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            """
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                          xmlns:controls="using:WinPic.App.Controls">
                <controls:MediaTileControl />
            </DataTemplate>
            """);
        return _sharedMediaTileTemplate;
    }

    private void OnGroupSectionPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is not StackPanel container) return;
        if (args.Index < 0 || args.Index >= _vm.Groups.Count) return;

        var group = _vm.Groups[args.Index];
        container.Children.Clear();
        container.Tag = null;

        // 1. WPG-style clickable group header: "⌄ May 2026  (6 items)"
        var chevron = new FontIcon
        {
            Glyph = group.IsExpanded ? "\uE70D" : "\uE76C",
            FontSize = 12,
            Opacity = 0.75,
            VerticalAlignment = VerticalAlignment.Center
        };

        var titleText = new TextBlock
        {
            Text = group.Title,
            FontSize = 22,
            FontWeight = Microsoft.UI.Text.FontWeights.Light,
            Foreground = (Brush)Application.Current.Resources["SystemControlForegroundAccentBrush"],
            VerticalAlignment = VerticalAlignment.Center
        };

        var countText = new TextBlock
        {
            Text = $"({group.Count:N0} {(group.Count == 1 ? "item" : "items")})",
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
            Padding = new Thickness(4, 2, 10, 4),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        if (!string.IsNullOrEmpty(group.Subtitle))
        {
            ToolTipService.SetToolTip(headerButton, group.Subtitle);
        }

        // Right-click menu on a group header (Select all in group, Expand/Collapse)
        headerButton.RightTapped += (s, rtArgs) =>
        {
            rtArgs.Handled = true;
            var headerFlyout = new MenuFlyout();

            var selGroup = new MenuFlyoutItem { Text = $"Select all in \"{group.Title}\" ({group.Count:N0})" };
            selGroup.Click += (_, _) => _ = _vm.SelectGroupItemsAsync(group, additive: false);
            headerFlyout.Items.Add(selGroup);

            var toggleOne = new MenuFlyoutItem { Text = group.IsExpanded ? "Collapse group" : "Expand group" };
            toggleOne.Click += (_, _) =>
            {
                _vm.SetGroupExpanded(group, !group.IsExpanded);
                SyncGalleryViewMode();
            };
            headerFlyout.Items.Add(toggleOne);

            headerFlyout.Items.Add(new MenuFlyoutSeparator());

            var expAll = new MenuFlyoutItem { Text = "Expand all groups" };
            expAll.Click += (_, _) => _vm.SetAllGroupsExpanded(true);
            var colAll = new MenuFlyoutItem { Text = "Collapse all groups" };
            colAll.Click += (_, _) => _vm.SetAllGroupsExpanded(false);
            headerFlyout.Items.Add(expAll);
            headerFlyout.Items.Add(colAll);

            headerFlyout.ShowAt(headerButton, rtArgs.GetPosition(headerButton));
        };

        // 2. Inner virtualized ItemsRepeater for this group's tiles
        var (tileW, tileH) = ComputeTileDimensions(TileSizeSlider?.Value ?? 180);
        var layout = new UniformGridLayout
        {
            MinItemWidth = tileW,
            MinItemHeight = tileH,
            MinRowSpacing = 4,
            MinColumnSpacing = 4,
            ItemsStretch = UniformGridLayoutItemsStretch.Fill
        };
        _activeGroupLayouts.Add(layout);

        var innerRepeater = new ItemsRepeater
        {
            Layout = layout,
            ItemTemplate = GetSharedMediaTileTemplate(),
            Visibility = group.IsExpanded ? Visibility.Visible : Visibility.Collapsed
        };

        innerRepeater.ElementPrepared += (_, e) =>
        {
            if (e.Element is not MediaTileControl tile) return;
            if (e.Index < 0 || e.Index >= group.Slots.Length) return;
            AttachAndBindTile(tile, group.Slots[e.Index]);
        };

        innerRepeater.ElementClearing += (_, e) =>
        {
            if (e.Element is MediaTileControl tile)
            {
                _realizedTiles.Remove(tile);
                tile.Tag = null;
                tile.Reset();
            }
        };

        if (group.IsExpanded)
        {
            innerRepeater.ItemsSource = group.Slots;
        }

        headerButton.Click += (_, _) =>
        {
            var nextExpanded = !group.IsExpanded;
            _vm.SetGroupExpanded(group, nextExpanded);
            chevron.Glyph = nextExpanded ? "\uE70D" : "\uE76C";
            innerRepeater.Visibility = nextExpanded ? Visibility.Visible : Visibility.Collapsed;
            if (nextExpanded && innerRepeater.ItemsSource is null)
            {
                innerRepeater.ItemsSource = group.Slots;
            }
        };

        container.Tag = layout;
        container.Children.Add(headerButton);
        container.Children.Add(innerRepeater);
    }

    private void OnGroupSectionClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is StackPanel container)
        {
            if (container.Tag is UniformGridLayout layout)
            {
                _activeGroupLayouts.Remove(layout);
            }
            container.Tag = null;
            container.Children.Clear();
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

            ViewerVideoPlayer.Visibility = Visibility.Collapsed;
            VideoToolsBar.Visibility = Visibility.Collapsed;
            PhotoZoomViewer.Visibility = Visibility.Visible;
            UpdatePhotoFitHostSize();
            PhotoZoomViewer.ChangeView(0, 0, 1.0f, disableAnimation: true);

            var decoded = await _vm.ViewerPreload.GetOrDecodeAsync(item.MediaId, item.FilePath, item.MediaType, 2560, ct);
            if (ct.IsCancellationRequested || decoded is null) return;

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
            SearchBox.Text = string.Empty;
        }
        finally
        {
            _suppressFilterEvents = false;
        }
        _vm.ClearAllFacetFilters();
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

    private void OnTileSizeChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        ApplyTileDimensionsToLayouts();
    }

    private void OnNavAllMediaClicked(object sender, RoutedEventArgs e) => _vm.SelectNavFilter(ActiveNavFilter.AllMedia);
    private void OnNavFavoritesClicked(object sender, RoutedEventArgs e) => _vm.SelectNavFilter(ActiveNavFilter.Favorites);
    private void OnNavFlaggedClicked(object sender, RoutedEventArgs e) => _vm.SelectNavFilter(ActiveNavFilter.Flagged);
    private void OnNavVideosClicked(object sender, RoutedEventArgs e) => _vm.SelectNavFilter(ActiveNavFilter.Videos);
    private void OnNavRawClicked(object sender, RoutedEventArgs e) => _vm.SelectNavFilter(ActiveNavFilter.RawPhotos);

    private void OnFolderItemClicked(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is FolderNode folder)
        {
            _vm.SelectNavFilter(ActiveNavFilter.Folder, folderId: folder.FolderId, title: folder.Name);
        }
    }

    private void OnTagItemClicked(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is TagNode tag)
        {
            _vm.AddTagFilterChip(tag.FullPath, exclude: false);
        }
    }

    private void OnTagListRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not TagNode tag) return;

        var flyout = new MenuFlyout();
        var incItem = new MenuFlyoutItem { Text = $"Include Tag (+{tag.FullPath})" };
        incItem.Click += (_, _) => _vm.AddTagFilterChip(tag.FullPath, exclude: false);
        var excItem = new MenuFlyoutItem { Text = $"Exclude Tag (NOT {tag.FullPath})" };
        excItem.Click += (_, _) => _vm.AddTagFilterChip(tag.FullPath, exclude: true);
        flyout.Items.Add(incItem);
        flyout.Items.Add(excItem);
        flyout.ShowAt(TagsListView, e.GetPosition(TagsListView));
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
        if (GalleryGridLayout is null) return 1;
        var availW = _vm.IsGroupedMode
            ? (GroupedGalleryRepeater.ActualWidth > 0 ? GroupedGalleryRepeater.ActualWidth : Math.Max(0, GalleryScrollViewer.ViewportWidth - 28))
            : (GalleryRepeater.ActualWidth > 0 ? GalleryRepeater.ActualWidth : Math.Max(0, GalleryScrollViewer.ViewportWidth - 28));
        if (availW <= 0) return 1;

        var minW = Math.Max(1.0, GalleryGridLayout.MinItemWidth);
        var spacing = GalleryGridLayout.MinColumnSpacing;
        return Math.Max(1, (int)Math.Floor((availW + spacing) / (minW + spacing)));
    }

    private void ScrollGalleryIndexIntoView(int index)
    {
        if (GalleryScrollViewer.Visibility != Visibility.Visible || index < 0 || index >= _vm.Slots.Count) return;

        if (_vm.IsGroupedMode && _vm.Groups.Count > 0)
        {
            var targetId = _vm.Slots[index].MediaId;
            foreach (var tile in _realizedTiles)
            {
                if (tile.MediaId == targetId)
                {
                    tile.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                    return;
                }
            }

            // Estimate vertical position across preceding groups when target group is scrolled offscreen
            var gCols = GetGalleryColumnCount();
            var rowStride = GalleryGridLayout.MinItemHeight + GalleryGridLayout.MinRowSpacing;
            double estY = 0;
            foreach (var g in _vm.Groups)
            {
                estY += 46; // group header height + spacing
                if (g.IsExpanded)
                {
                    for (var i = 0; i < g.Slots.Length; i++)
                    {
                        if (g.Slots[i].MediaId == targetId)
                        {
                            var row = i / gCols;
                            var itemTop = estY + row * rowStride;
                            var itemBottom = itemTop + GalleryGridLayout.MinItemHeight;
                            var vTop = GalleryScrollViewer.VerticalOffset;
                            var vBottom = vTop + GalleryScrollViewer.ViewportHeight;
                            if (itemTop < vTop) GalleryScrollViewer.ChangeView(null, itemTop, null, disableAnimation: true);
                            else if (itemBottom > vBottom) GalleryScrollViewer.ChangeView(null, Math.Max(0, itemBottom - GalleryScrollViewer.ViewportHeight + 20), null, disableAnimation: true);
                            return;
                        }
                    }
                    var totalRows = (g.Slots.Length + gCols - 1) / gCols;
                    estY += totalRows * rowStride;
                }
                estY += 16; // StackLayout spacing between groups
            }
            return;
        }

        if (GalleryRepeater.TryGetElement(index) is FrameworkElement element)
        {
            element.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            return;
        }

        var cols = GetGalleryColumnCount();
        var flatRow = index / cols;
        var flatRowStride = GalleryGridLayout.MinItemHeight + GalleryGridLayout.MinRowSpacing;
        var flatTop = flatRow * flatRowStride;
        var flatBottom = flatTop + GalleryGridLayout.MinItemHeight;
        var viewTop = GalleryScrollViewer.VerticalOffset;
        var viewBottom = viewTop + GalleryScrollViewer.ViewportHeight;

        if (flatTop < viewTop)
        {
            GalleryScrollViewer.ChangeView(null, flatTop, null, disableAnimation: true);
        }
        else if (flatBottom > viewBottom)
        {
            GalleryScrollViewer.ChangeView(null, Math.Max(0, flatBottom - GalleryScrollViewer.ViewportHeight + 16), null, disableAnimation: true);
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
        if (SlideshowHost.Visibility == Visibility.Visible) return;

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
                _ = _vm.MoveSelectionByOffsetAsync(-1, shift);
                e.Handled = true;
                break;
            case VirtualKey.Right:
                _ = _vm.MoveSelectionByOffsetAsync(1, shift);
                e.Handled = true;
                break;
            case VirtualKey.Up:
                if (_vm.IsGroupedMode)
                    _ = _vm.MoveSelectionVerticallyInGroupsAsync(-1, GetGalleryColumnCount(), shift);
                else
                    _ = _vm.MoveSelectionByOffsetAsync(-GetGalleryColumnCount(), shift);
                e.Handled = true;
                break;
            case VirtualKey.Down:
                if (_vm.IsGroupedMode)
                    _ = _vm.MoveSelectionVerticallyInGroupsAsync(1, GetGalleryColumnCount(), shift);
                else
                    _ = _vm.MoveSelectionByOffsetAsync(GetGalleryColumnCount(), shift);
                e.Handled = true;
                break;
            case VirtualKey.Home:
                _ = _vm.SelectIndexAsync(0, shift);
                e.Handled = true;
                break;
            case VirtualKey.End:
                _ = _vm.SelectIndexAsync(_vm.Slots.Count - 1, shift);
                e.Handled = true;
                break;
        }
    }

    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (SlideshowHost.Visibility == Visibility.Visible) return;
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
