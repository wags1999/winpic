using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Media.Core;
using Windows.Storage.Pickers;
using Windows.System;
using WinPic.App.Controls;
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
        TagsListView.ItemsSource = _vm.AllTags;

        _vm.PropertyChanged += OnViewModelPropertyChanged;
        _vm.ViewerItemChanged += OnViewerItemChanged;
        _vm.SlotsReloaded += (_, _) => DispatcherQueue.TryEnqueue(UpdateGalleryVisibility);
        _vm.SidebarUpdated += (_, _) => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            FoldersListView.ItemsSource = _vm.WatchedFolders;
            TagsListView.ItemsSource = _vm.AllTags;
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
                    UpdateInspector();
                    break;
                case nameof(MainViewModel.SelectedMediaId):
                    UpdateTileSelectionVisuals();
                    break;
                case nameof(MainViewModel.IsInspectorVisible):
                    InspectorColumn.Width = _vm.IsInspectorVisible ? new GridLength(300) : new GridLength(0);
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
        else if (_vm.IsEmptyLibrary && _vm.Slots.Count == 0)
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
        IndexingRing.IsActive = _vm.IsIndexing;
        IndexingRing.Visibility = _vm.IsIndexing ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateInspector()
    {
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

        InspectorDateTaken.Text = $"Taken: {item.DateTakenLocal:yyyy-MM-dd HH:mm:ss}";
        InspectorCamera.Text = string.IsNullOrEmpty(item.CameraMakeModel) ? string.Empty : $"Camera: {item.CameraMakeModel}" + (string.IsNullOrEmpty(item.LensModel) ? string.Empty : $" ({item.LensModel})");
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

        if (item.Latitude.HasValue && item.Longitude.HasValue)
        {
            InspectorLocation.Text = $"GPS: {item.Latitude.Value:F5}, {item.Longitude.Value:F5}";
            InspectorLocation.Visibility = Visibility.Visible;
        }
        else
        {
            InspectorLocation.Visibility = Visibility.Collapsed;
        }

        InspectorPath.Text = item.FilePath;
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
                    tile.BindSlot(slot, path, slot.MediaId == _vm.SelectedMediaId, _vm.ThumbnailScheduler);
                }
            });
        }
        catch
        {
            // Tile may have been recycled or file deleted
        }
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
            tile.SetSelected(id == _vm.SelectedMediaId);
        }
    }

    private void OnTileSelected(int mediaId) => _ = _vm.SelectMediaAsync(mediaId);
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

            // Stop any running video first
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
        catch (OperationCanceledException)
        {
            // Expected when rapidly stepping through photos
        }
        catch (Exception ex)
        {
            ViewerTitleText.Text = $"Unable to open file: {ex.Message}";
        }
    }

    private async void OnAddFolderClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary
            };
            picker.FileTypeFilter.Add("*");

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null)
            {
                await _vm.AddWatchedFolderAsync(folder.Path);
            }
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
            if (Directory.Exists(pictures))
            {
                await _vm.AddWatchedFolderAsync(pictures);
            }
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"Unable to add Pictures folder: {ex.Message}";
        }
    }

    private void OnRescanClicked(object sender, RoutedEventArgs e) => _ = _vm.RescanAllFoldersAsync();
    private void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => _vm.SearchText = sender.Text;

    private void OnSortFieldChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SortFieldCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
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
        if (e.ClickedItem is TagSummary tag)
        {
            _vm.SelectNavFilter(ActiveNavFilter.Tag, tagName: tag.Name);
        }
    }

    private void OnBackToGalleryClicked(object sender, RoutedEventArgs e) => _vm.CloseViewer();
    private void OnPrevItemClicked(object sender, RoutedEventArgs e) => _ = _vm.PreviousItemAsync();
    private void OnNextItemClicked(object sender, RoutedEventArgs e) => _ = _vm.NextItemAsync();

    private void OnPhotoZoomViewerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdatePhotoFitHostSize();
    }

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
        if (ViewerVideoPlayer.MediaPlayer is { } mp)
        {
            mp.Pause();
            mp.StepBackwardOneFrame();
        }
    }

    private void OnVideoStepForwardClicked(object sender, RoutedEventArgs e)
    {
        if (ViewerVideoPlayer.MediaPlayer is { } mp)
        {
            mp.Pause();
            mp.StepForwardOneFrame();
        }
    }

    private void OnRateButtonClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string s && byte.TryParse(s, out var rating))
        {
            _ = _vm.SetRatingAsync(rating);
        }
    }

    private void OnFlagPickClicked(object sender, RoutedEventArgs e) => _ = _vm.SetFlagAsync(MediaFlag.Pick);
    private void OnFlagRejectClicked(object sender, RoutedEventArgs e) => _ = _vm.SetFlagAsync(MediaFlag.Reject);
    private void OnFlagClearClicked(object sender, RoutedEventArgs e) => _ = _vm.SetFlagAsync(MediaFlag.None);

    private void OnCaptionLostFocus(object sender, RoutedEventArgs e)
    {
        _vm.EditableCaption = CaptionTextBox.Text;
        _ = _vm.SaveCaptionAsync();
    }

    private void OnNewTagKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            _vm.NewTagInput = NewTagTextBox.Text;
            NewTagTextBox.Text = string.Empty;
            _ = _vm.AddTagToSelectedAsync();
            e.Handled = true;
        }
    }

    private void OnAddTagClicked(object sender, RoutedEventArgs e)
    {
        _vm.NewTagInput = NewTagTextBox.Text;
        NewTagTextBox.Text = string.Empty;
        _ = _vm.AddTagToSelectedAsync();
    }

    private void OnRemoveTagClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            _ = _vm.RemoveTagFromSelectedAsync(tag);
        }
    }

    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Do not hijack keys while typing into text boxes
        if (FocusManager.GetFocusedElement(Content.XamlRoot) is TextBox) return;

        var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        if (ctrl && e.Key == VirtualKey.F)
        {
            SearchBox.Focus(FocusState.Programmatic);
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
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
            case VirtualKey.Number0:
                _ = _vm.SetRatingAsync(0);
                e.Handled = true;
                break;
            case VirtualKey.Number1:
                _ = _vm.SetRatingAsync(1);
                e.Handled = true;
                break;
            case VirtualKey.Number2:
                _ = _vm.SetRatingAsync(2);
                e.Handled = true;
                break;
            case VirtualKey.Number3:
                _ = _vm.SetRatingAsync(3);
                e.Handled = true;
                break;
            case VirtualKey.Number4:
                _ = _vm.SetRatingAsync(4);
                e.Handled = true;
                break;
            case VirtualKey.Number5:
                _ = _vm.SetRatingAsync(5);
                e.Handled = true;
                break;
            case (VirtualKey)188 when _vm.IsViewerMode: // ','
                OnVideoStepBackClicked(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case (VirtualKey)190 when _vm.IsViewerMode: // '.'
                OnVideoStepForwardClicked(this, new RoutedEventArgs());
                e.Handled = true;
                break;
        }
    }
}
