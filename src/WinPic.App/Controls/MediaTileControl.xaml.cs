using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.Text;
using WinPic.Core.Models;
using WinPic.Imaging;
using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;

namespace WinPic.App.Controls;

public sealed partial class MediaTileControl : UserControl
{
    private const int HoverSpriteFrames = 12;
    private static readonly SolidColorBrush SelectedBrush = new(Colors.DeepSkyBlue);
    private static readonly SolidColorBrush DefaultBorderBrush = new(Colors.Transparent);
    private static readonly SolidColorBrush FilledStarBrush = new(Colors.Gold);
    private static readonly SolidColorBrush EmptyStarBrush = new(Colors.Gray);

    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _spriteCts;
    private MediaIndexSlot _slot;
    private MediaItem? _details;
    private string? _filePath;
    private ViewportThumbnailScheduler? _scheduler;
    private GalleryViewMode _viewMode = GalleryViewMode.Thumbnails;
    private byte _currentRating;
    private string _currentCaption = string.Empty;
    private bool _spriteLoaded;
    private bool _isPointerOver;
    private bool _editingCaption;

    private readonly TextBlock[] _detailStarGlyphs = new TextBlock[5];
    private readonly TextBlock[] _footerStarGlyphs = new TextBlock[5];

    public int MediaId => _slot.MediaId;

    public event Action<int, bool, bool>? TileSelected;
    public event Action<int>? TileActivated;
    public event Action<int, byte>? TileRatingChanged;
    public event Action<int, string>? TileCaptionChanged;

    public MediaTileControl()
    {
        InitializeComponent();
        BuildStarControls(DetailStarsPanel, _detailStarGlyphs);
        BuildStarControls(FooterStarsPanel, _footerStarGlyphs);
    }

    private void BuildStarControls(StackPanel panel, TextBlock[] targetArray)
    {
        panel.Children.Clear();
        for (var i = 0; i < 5; i++)
        {
            var starValue = (byte)(i + 1);
            var glyph = new TextBlock
            {
                Text = "☆",
                FontSize = 14,
                Foreground = EmptyStarBrush,
                Opacity = 0.7,
                Padding = new Thickness(1, 0, 1, 0)
            };
            var btn = new Button
            {
                Content = glyph,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(1, 0, 1, 0),
                MinWidth = 0,
                MinHeight = 0
            };
            ToolTipService.SetToolTip(btn, $"Set rating to {starValue} star{(starValue == 1 ? "" : "s")}");
            btn.Tapped += (_, e) => e.Handled = true;
            btn.DoubleTapped += (_, e) => e.Handled = true;
            btn.Click += (_, _) =>
            {
                if (_slot.MediaId <= 0) return;
                var next = _currentRating == starValue ? (byte)0 : starValue;
                _currentRating = next;
                UpdateStarVisuals();
                TileRatingChanged?.Invoke(_slot.MediaId, next);
            };
            targetArray[i] = glyph;
            panel.Children.Add(btn);
        }
    }

    /// <summary>
    /// Zero-I/O, zero-allocation fast bind used while dragging the scrollbar rapidly across thousands of photos.
    /// Displays the instant placeholder, badges, selection border, and slot-level metadata without decoding bitmaps.
    /// </summary>
    public void BindPlaceholder(
        MediaIndexSlot slot,
        bool isSelected,
        GalleryViewMode viewMode = GalleryViewMode.Thumbnails)
    {
        Reset();

        _slot = slot;
        _details = null;
        _filePath = null;
        _scheduler = null;
        _viewMode = viewMode;
        _currentRating = slot.Rating;
        _currentCaption = string.Empty;

        SetSelected(isSelected);
        ApplyViewModeLayout();

        PlaceholderIcon.Glyph = slot.MediaType switch
        {
            MediaType.Video => "\uE714",
            MediaType.RawPhoto => "\uE722",
            _ => "\uE91B"
        };
        PlaceholderIcon.Visibility = Visibility.Visible;

        RawBadge.Visibility = slot.IsRaw ? Visibility.Visible : Visibility.Collapsed;
        FlagBadge.Visibility = slot.Flag == MediaFlag.Pick ? Visibility.Visible : Visibility.Collapsed;
        VideoDurationBadge.Visibility = slot.IsVideo ? Visibility.Visible : Visibility.Collapsed;
        if (slot.IsVideo)
        {
            VideoDurationText.Text = FormatDuration(slot.DurationMs);
        }

        UpdateStarVisuals();
        UpdateCaptionVisuals();
    }

    public void BindSlot(
        MediaIndexSlot slot,
        string? filePath,
        bool isSelected,
        ViewportThumbnailScheduler scheduler,
        GalleryViewMode viewMode = GalleryViewMode.Thumbnails,
        MediaItem? details = null)
    {
        Reset();

        _slot = slot;
        _details = details;
        _filePath = filePath;
        _scheduler = scheduler;
        _viewMode = viewMode;
        _currentRating = details?.Rating ?? slot.Rating;
        _currentCaption = details?.Caption ?? string.Empty;

        SetSelected(isSelected);
        ApplyViewModeLayout();

        // Instant lightweight media-type placeholder icon while background thread generates thumbnail
        PlaceholderIcon.Glyph = slot.MediaType switch
        {
            MediaType.Video => "\uE714",
            MediaType.RawPhoto => "\uE722",
            _ => "\uE91B"
        };
        PlaceholderIcon.Visibility = Visibility.Visible;

        // Badges
        RawBadge.Visibility = slot.IsRaw ? Visibility.Visible : Visibility.Collapsed;
        FlagBadge.Visibility = slot.Flag == MediaFlag.Pick ? Visibility.Visible : Visibility.Collapsed;

        if (slot.IsVideo)
        {
            VideoDurationBadge.Visibility = Visibility.Visible;
            VideoDurationText.Text = FormatDuration(slot.DurationMs);
        }
        else
        {
            VideoDurationBadge.Visibility = Visibility.Collapsed;
        }

        UpdateStarVisuals();
        UpdateCaptionVisuals();

        if (string.IsNullOrEmpty(filePath)) return;

        // Fast path if already in L1 RAM cache
        if (scheduler.TryGetCachedThumbnailFast(slot.MediaId, out var cachedBytes))
        {
            _ = SetImageBytesAsync(cachedBytes, slot.MediaId, CancellationToken.None);
            return;
        }

        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;
        _ = LoadThumbnailAsync(slot.MediaId, filePath, slot.MediaType, scheduler, ct);
    }

    public void UpdateMetadata(MediaItem details)
    {
        if (details.MediaId != _slot.MediaId) return;
        _details = details;
        _currentRating = details.Rating;
        if (!_editingCaption)
        {
            _currentCaption = details.Caption ?? string.Empty;
        }
        ApplyViewModeLayout();
        UpdateStarVisuals();
        UpdateCaptionVisuals();
    }

    public void ReloadThumbnail()
    {
        if (_slot.MediaId <= 0 || string.IsNullOrEmpty(_filePath) || _scheduler is null) return;

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;

        if (_scheduler.TryGetCachedThumbnailFast(_slot.MediaId, out var cachedBytes))
        {
            _ = SetImageBytesAsync(cachedBytes, _slot.MediaId, CancellationToken.None);
            return;
        }

        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;
        _ = LoadThumbnailAsync(_slot.MediaId, _filePath, _slot.MediaType, _scheduler, ct);
    }

    private void ApplyViewModeLayout()
    {
        var isDetails = _viewMode == GalleryViewMode.Details;
        var isThumbWithMeta = _viewMode is not GalleryViewMode.Thumbnails and not GalleryViewMode.Details;

        // Details uses side-by-side WPG layout (Thumbnail on left with true aspect ratio, stacked metadata on right)
        ThumbColumn.Width = isDetails ? new GridLength(1.15, GridUnitType.Star) : new GridLength(1, GridUnitType.Star);
        DetailsColumn.Width = isDetails ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        ThumbImage.Stretch = isDetails ? Stretch.Uniform : Stretch.UniformToFill;
        ThumbContainer.Margin = isDetails ? new Thickness(6) : new Thickness(0);

        DetailsPanel.Visibility = isDetails ? Visibility.Visible : Visibility.Collapsed;
        FooterPanel.Visibility = isThumbWithMeta ? Visibility.Visible : Visibility.Collapsed;

        if (isDetails)
        {
            var fileName = _details?.FileName ?? (!string.IsNullOrEmpty(_filePath) ? Path.GetFileName(_filePath) : string.Empty);
            var dateTaken = _details is not null
                ? _details.DateTakenLocal
                : (_slot.DateTakenUtcTicks > 0 ? _slot.DateTakenUtc.ToLocalTime() : DateTimeOffset.MinValue);

            DetailFileName.Text = fileName;
            DetailDateTaken.Text = dateTaken > DateTimeOffset.MinValue
                ? dateTaken.ToString("g", CultureInfo.CurrentCulture)
                : string.Empty;
            DetailFileSize.Text = _details is not null ? FormatFileSizeWpg(_details.FileSize) : string.Empty;
            DetailDimensions.Text = _details is { Width: > 0, Height: > 0 }
                ? $"{_details.Width} x {_details.Height}"
                : string.Empty;
            DetailDimensions.Visibility = string.IsNullOrEmpty(DetailDimensions.Text) ? Visibility.Collapsed : Visibility.Visible;
        }
        else if (isThumbWithMeta)
        {
            FooterMetaText.Visibility = Visibility.Collapsed;
            FooterStarsPanel.Visibility = Visibility.Collapsed;
            FooterCaptionHost.Visibility = Visibility.Collapsed;

            switch (_viewMode)
            {
                case GalleryViewMode.ThumbnailsWithDateTaken:
                {
                    var dt = _details is not null
                        ? _details.DateTakenLocal
                        : (_slot.DateTakenUtcTicks > 0 ? _slot.DateTakenUtc.ToLocalTime() : DateTimeOffset.MinValue);
                    FooterMetaText.Text = dt > DateTimeOffset.MinValue ? dt.ToString("g", CultureInfo.CurrentCulture) : "Unknown date";
                    FooterMetaText.Visibility = Visibility.Visible;
                    break;
                }
                case GalleryViewMode.ThumbnailsWithDateModified:
                {
                    var mod = _details is { FileModifiedUtcTicks: > 0 }
                        ? new DateTimeOffset(_details.FileModifiedUtcTicks, TimeSpan.Zero).ToLocalTime()
                        : (_slot.DateTakenUtcTicks > 0 ? _slot.DateTakenUtc.ToLocalTime() : DateTimeOffset.MinValue);
                    FooterMetaText.Text = mod > DateTimeOffset.MinValue ? mod.ToString("g", CultureInfo.CurrentCulture) : "Unknown date";
                    FooterMetaText.Visibility = Visibility.Visible;
                    break;
                }
                case GalleryViewMode.ThumbnailsWithFileSize:
                    FooterMetaText.Text = _details is not null ? FormatFileSizeWpg(_details.FileSize) : "—";
                    FooterMetaText.Visibility = Visibility.Visible;
                    break;
                case GalleryViewMode.ThumbnailsWithImageSize:
                    FooterMetaText.Text = _details is { Width: > 0, Height: > 0 }
                        ? $"{_details.Width} x {_details.Height}"
                        : "—";
                    FooterMetaText.Visibility = Visibility.Visible;
                    break;
                case GalleryViewMode.ThumbnailsWithFileName:
                    FooterMetaText.Text = _details?.FileName ?? (!string.IsNullOrEmpty(_filePath) ? Path.GetFileName(_filePath) : string.Empty);
                    FooterMetaText.Visibility = Visibility.Visible;
                    break;
                case GalleryViewMode.ThumbnailsWithRating:
                    FooterStarsPanel.Visibility = Visibility.Visible;
                    break;
                case GalleryViewMode.ThumbnailsWithCaption:
                    FooterCaptionHost.Visibility = Visibility.Visible;
                    break;
            }
        }
    }

    private void UpdateStarVisuals()
    {
        // Hide thumbnail overlay star pill when Details or ThumbnailsWithRating already displays dedicated interactive stars
        var showOverlayBadge = _currentRating > 0 &&
                               _viewMode is not GalleryViewMode.Details and not GalleryViewMode.ThumbnailsWithRating;
        RatingBadge.Visibility = showOverlayBadge ? Visibility.Visible : Visibility.Collapsed;
        if (showOverlayBadge)
        {
            RatingText.Text = new string('★', _currentRating);
        }

        for (var i = 0; i < 5; i++)
        {
            var filled = i < _currentRating;
            var ch = filled ? "★" : "☆";
            var brush = filled ? FilledStarBrush : EmptyStarBrush;
            var opacity = filled ? 1.0 : 0.6;

            _detailStarGlyphs[i].Text = ch;
            _detailStarGlyphs[i].Foreground = brush;
            _detailStarGlyphs[i].Opacity = opacity;

            _footerStarGlyphs[i].Text = ch;
            _footerStarGlyphs[i].Foreground = brush;
            _footerStarGlyphs[i].Opacity = opacity;
        }
    }

    private void UpdateCaptionVisuals()
    {
        var hasCaption = !string.IsNullOrWhiteSpace(_currentCaption);
        var displayText = hasCaption ? _currentCaption : "Add caption";
        var style = hasCaption ? FontStyle.Normal : FontStyle.Italic;
        var opacity = hasCaption ? 0.92 : 0.55;

        DetailCaptionDisplay.Text = displayText;
        DetailCaptionDisplay.FontStyle = style;
        DetailCaptionDisplay.Opacity = opacity;

        FooterCaptionDisplay.Text = displayText;
        FooterCaptionDisplay.FontStyle = style;
        FooterCaptionDisplay.Opacity = opacity;
    }

    private void OnCaptionDisplayTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (_slot.MediaId <= 0) return;

        _editingCaption = true;
        if (_viewMode == GalleryViewMode.Details)
        {
            DetailCaptionDisplay.Visibility = Visibility.Collapsed;
            DetailCaptionEdit.Text = _currentCaption;
            DetailCaptionEdit.Visibility = Visibility.Visible;
            DetailCaptionEdit.Focus(FocusState.Programmatic);
            DetailCaptionEdit.SelectAll();
        }
        else if (_viewMode == GalleryViewMode.ThumbnailsWithCaption)
        {
            FooterCaptionDisplay.Visibility = Visibility.Collapsed;
            FooterCaptionEdit.Text = _currentCaption;
            FooterCaptionEdit.Visibility = Visibility.Visible;
            FooterCaptionEdit.Focus(FocusState.Programmatic);
            FooterCaptionEdit.SelectAll();
        }
    }

    private void OnInteractiveElementTapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;

    private void OnCaptionEditKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            CommitCaptionEdit(sender as TextBox);
        }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            CancelCaptionEdit();
        }
    }

    private void OnCaptionEditLostFocus(object sender, RoutedEventArgs e)
    {
        if (_editingCaption)
        {
            CommitCaptionEdit(sender as TextBox);
        }
    }

    private void CommitCaptionEdit(TextBox? box)
    {
        if (!_editingCaption) return;
        _editingCaption = false;
        var newCaption = (box?.Text ?? string.Empty).Trim();

        DetailCaptionEdit.Visibility = Visibility.Collapsed;
        DetailCaptionDisplay.Visibility = Visibility.Visible;
        FooterCaptionEdit.Visibility = Visibility.Collapsed;
        FooterCaptionDisplay.Visibility = Visibility.Visible;

        if (!string.Equals(newCaption, _currentCaption, StringComparison.Ordinal))
        {
            _currentCaption = newCaption;
            UpdateCaptionVisuals();
            if (_slot.MediaId > 0)
            {
                TileCaptionChanged?.Invoke(_slot.MediaId, newCaption);
            }
        }
    }

    private void CancelCaptionEdit()
    {
        _editingCaption = false;
        DetailCaptionEdit.Visibility = Visibility.Collapsed;
        DetailCaptionDisplay.Visibility = Visibility.Visible;
        FooterCaptionEdit.Visibility = Visibility.Collapsed;
        FooterCaptionDisplay.Visibility = Visibility.Visible;
    }

    public void SetSelected(bool isSelected)
    {
        RootBorder.BorderBrush = isSelected ? SelectedBrush : DefaultBorderBrush;
    }

    public void Reset()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;

        _spriteCts?.Cancel();
        _spriteCts?.Dispose();
        _spriteCts = null;

        _details = null;
        _spriteLoaded = false;
        _isPointerOver = false;
        CancelCaptionEdit();
        PlaceholderIcon.Visibility = Visibility.Visible;
        ThumbImage.Source = null;
        HoverSpriteImage.Source = null;
        HoverSpriteHost.Visibility = Visibility.Collapsed;
        ScrubTrack.Visibility = Visibility.Collapsed;
    }

    private async Task LoadThumbnailAsync(
        int mediaId,
        string filePath,
        MediaType mediaType,
        ViewportThumbnailScheduler scheduler,
        CancellationToken ct)
    {
        try
        {
            // Direct async call (L2 packfile reads + BelowNormal worker pool — no extra threadpool Task.Run wrapper!)
            var bytes = await scheduler.GetThumbnailWebpAsync(mediaId, filePath, mediaType, 320, ct).ConfigureAwait(false);

            if (ct.IsCancellationRequested || bytes is null) return;

            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (!ct.IsCancellationRequested && _slot.MediaId == mediaId)
                {
                    _ = SetImageBytesAsync(bytes, mediaId, ct);
                }
            });
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task SetImageBytesAsync(byte[] bytes, int expectedMediaId, CancellationToken ct)
    {
        try
        {
            if (ct.IsCancellationRequested || _slot.MediaId != expectedMediaId) return;

            using var ras = new InMemoryRandomAccessStream();
            await ras.WriteAsync(bytes.AsBuffer());
            ras.Seek(0);

            if (ct.IsCancellationRequested || _slot.MediaId != expectedMediaId) return;

            var bmp = new BitmapImage
            {
                DecodePixelWidth = 320,
                DecodePixelType = DecodePixelType.Logical
            };
            await bmp.SetSourceAsync(ras);

            if (!ct.IsCancellationRequested && _slot.MediaId == expectedMediaId)
            {
                ThumbImage.Source = bmp;
                PlaceholderIcon.Visibility = Visibility.Collapsed;
            }
        }
        catch { }
    }

    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        if (e.Handled || _editingCaption) return;
        var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        TileSelected?.Invoke(_slot.MediaId, ctrl, shift);
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (e.Handled || _editingCaption) return;
        TileActivated?.Invoke(_slot.MediaId);
    }

    private void OnThumbPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isPointerOver = true;
        if (!_slot.IsVideo || _spriteLoaded || _scheduler is null || string.IsNullOrEmpty(_filePath)) return;

        _spriteCts?.Cancel();
        _spriteCts?.Dispose();
        _spriteCts = new CancellationTokenSource();
        var ct = _spriteCts.Token;
        var mediaId = _slot.MediaId;
        var path = _filePath;
        var scheduler = _scheduler;

        _ = LoadHoverSpriteAsync(mediaId, path, scheduler, ct);
    }

    private async Task LoadHoverSpriteAsync(int mediaId, string path, ViewportThumbnailScheduler scheduler, CancellationToken ct)
    {
        try
        {
            var bytes = await scheduler.GetVideoHoverSpriteWebpAsync(mediaId, path, HoverSpriteFrames, 240, 135, ct);
            if (ct.IsCancellationRequested || bytes is null || _slot.MediaId != mediaId) return;

            using var ras = new InMemoryRandomAccessStream();
            await ras.WriteAsync(bytes.AsBuffer());
            ras.Seek(0);

            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(ras);

            if (!ct.IsCancellationRequested && _slot.MediaId == mediaId)
            {
                HoverSpriteImage.Source = bmp;
                _spriteLoaded = true;
                if (_isPointerOver)
                {
                    HoverSpriteHost.Visibility = Visibility.Visible;
                    ScrubTrack.Visibility = Visibility.Visible;
                }
            }
        }
        catch { }
    }

    private void OnThumbPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var w = ThumbContainer.ActualWidth;
        var h = ThumbContainer.ActualHeight;
        if (!_slot.IsVideo || !_spriteLoaded || w <= 0 || h <= 0) return;

        var pos = e.GetCurrentPoint(ThumbContainer).Position;
        var ratio = Math.Clamp(pos.X / w, 0.0, 0.999);
        var frameIdx = (int)(ratio * HoverSpriteFrames);

        HoverSpriteHost.Visibility = Visibility.Visible;
        HoverSpriteHost.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, w, h) };
        HoverSpriteImage.Width = w * HoverSpriteFrames;
        HoverSpriteImage.Height = h;
        Canvas.SetLeft(HoverSpriteImage, -frameIdx * w);

        ScrubTrack.Visibility = Visibility.Visible;
        ScrubIndicator.Width = w * ratio;
    }

    private void OnThumbPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerOver = false;
        HoverSpriteHost.Visibility = Visibility.Collapsed;
        ScrubTrack.Visibility = Visibility.Collapsed;
    }

    private static string FormatDuration(int durationMs)
    {
        if (durationMs <= 0) return "VIDEO";
        var ts = TimeSpan.FromMilliseconds(durationMs);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes}:{ts.Seconds:D2}";
    }

    private static string FormatFileSizeWpg(long bytes) => bytes switch
    {
        <= 0 => string.Empty,
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):F2} MB",
        _ => $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB"
    };
}
