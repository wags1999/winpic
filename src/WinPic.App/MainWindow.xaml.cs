using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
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
    private readonly Dictionary<int, MediaTileControl> _activeTiles = new();
    private int _currentDecodedWidth;
    private int _currentDecodedHeight;
    private bool _suppressFilterEvents;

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

        _vm.PropertyChanged += OnViewModelPropertyChanged;
        _vm.ViewerItemChanged += OnViewerItemChanged;
        _vm.SlotsReloaded += (_, _) => DispatcherQueue.TryEnqueue(UpdateGalleryVisibility);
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
        if (_vm.IsViewerMode)
        {
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            GalleryScrollViewer.Visibility = Visibility.Collapsed;
            ViewerPanel.Visibility = Visibility.Visible;
        }
        else if (_vm.IsEmptyLibrary && _vm.Slots.Count == 0 && !_vm.HasActiveFacetFilters)
        {
            EmptyStatePanel.Visibility = Visibility.Visible;
            GalleryScrollViewer.Visibility = Visibility.Collapsed;
            ViewerPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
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

        if (tile.MediaId != 0 && _activeTiles.TryGetValue(tile.MediaId, out var prevTile) && ReferenceEquals(prevTile, tile))
        {
            _activeTiles.Remove(tile.MediaId);
        }

        var slot = _vm.Slots[args.Index];
        tile.TileSelected -= OnTileSelected;
        tile.TileActivated -= OnTileActivated;
        tile.TileSelected += OnTileSelected;
        tile.TileActivated += OnTileActivated;

        _activeTiles[slot.MediaId] = tile;

        _ = BindTileAsync(tile, slot);
    }

    private async Task BindTileAsync(MediaTileControl tile, MediaIndexSlot slot)
    {
        try
        {
            var path = await _vm.ResolveFilePathAsync(slot.MediaId).ConfigureAwait(false);
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (_activeTiles.TryGetValue(slot.MediaId, out var current) && ReferenceEquals(current, tile))
                {
                    tile.BindSlot(slot, path, _vm.IsMediaSelected(slot.MediaId), _vm.ThumbnailScheduler);
                }
            });
        }
        catch { }
    }

    private void OnGalleryElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is MediaTileControl tile)
        {
            _activeTiles.Remove(tile.MediaId);
            tile.Reset();
        }
    }

    private void UpdateTileSelectionVisuals()
    {
        foreach (var (id, tile) in _activeTiles)
        {
            tile.SetSelected(_vm.IsMediaSelected(id));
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
        if (GalleryGridLayout is null) return;
        GalleryGridLayout.MinItemWidth = e.NewValue;
        GalleryGridLayout.MinItemHeight = e.NewValue;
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
        var availW = GalleryRepeater.ActualWidth > 0
            ? GalleryRepeater.ActualWidth
            : Math.Max(0, GalleryScrollViewer.ViewportWidth - 20);
        if (availW <= 0) return 1;

        var minW = Math.Max(1.0, GalleryGridLayout.MinItemWidth);
        var spacing = GalleryGridLayout.MinColumnSpacing;
        return Math.Max(1, (int)Math.Floor((availW + spacing) / (minW + spacing)));
    }

    private void ScrollGalleryIndexIntoView(int index)
    {
        if (GalleryScrollViewer.Visibility != Visibility.Visible || index < 0 || index >= _vm.Slots.Count) return;

        if (GalleryRepeater.TryGetElement(index) is FrameworkElement element)
        {
            element.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            return;
        }

        var cols = GetGalleryColumnCount();
        var row = index / cols;
        var rowStride = GalleryGridLayout.MinItemHeight + GalleryGridLayout.MinRowSpacing;
        var itemTop = row * rowStride;
        var itemBottom = itemTop + GalleryGridLayout.MinItemHeight;
        var viewTop = GalleryScrollViewer.VerticalOffset;
        var viewBottom = viewTop + GalleryScrollViewer.ViewportHeight;

        if (itemTop < viewTop)
        {
            GalleryScrollViewer.ChangeView(null, itemTop, null, disableAnimation: true);
        }
        else if (itemBottom > viewBottom)
        {
            GalleryScrollViewer.ChangeView(null, Math.Max(0, itemBottom - GalleryScrollViewer.ViewportHeight + 16), null, disableAnimation: true);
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

    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (SlideshowHost.Visibility == Visibility.Visible) return;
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
                _ = _vm.MoveSelectionByOffsetAsync(-GetGalleryColumnCount(), shift);
                e.Handled = true;
                break;
            case VirtualKey.Down:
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
