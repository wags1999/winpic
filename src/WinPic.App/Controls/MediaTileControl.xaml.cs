using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using WinPic.Core.Models;
using WinPic.Imaging;

namespace WinPic.App.Controls;

public sealed partial class MediaTileControl : UserControl
{
    private const int HoverSpriteFrames = 12;
    private static readonly SolidColorBrush SelectedBrush = new(Colors.DeepSkyBlue);
    private static readonly SolidColorBrush DefaultBorderBrush = new(Colors.Transparent);

    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _spriteCts;
    private MediaIndexSlot _slot;
    private string? _filePath;
    private ViewportThumbnailScheduler? _scheduler;
    private bool _spriteLoaded;
    private bool _isPointerOver;

    public int MediaId => _slot.MediaId;

    public event Action<int, bool, bool>? TileSelected;
    public event Action<int>? TileActivated;

    public MediaTileControl()
    {
        InitializeComponent();
    }

    public void BindSlot(
        MediaIndexSlot slot,
        string? filePath,
        bool isSelected,
        ViewportThumbnailScheduler scheduler)
    {
        Reset();

        _slot = slot;
        _filePath = filePath;
        _scheduler = scheduler;

        SetSelected(isSelected);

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

        if (slot.Rating > 0)
        {
            RatingBadge.Visibility = Visibility.Visible;
            RatingText.Text = new string('★', slot.Rating);
        }
        else
        {
            RatingBadge.Visibility = Visibility.Collapsed;
        }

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

        _spriteLoaded = false;
        _isPointerOver = false;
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
            // Keep L2 disk reads and decoding strictly on background worker threads
            var bytes = await Task.Run(
                () => scheduler.GetThumbnailWebpAsync(mediaId, filePath, mediaType, 320, ct),
                ct).ConfigureAwait(false);

            if (ct.IsCancellationRequested || bytes is null) return;

            // Paint on the UI thread at Low priority so user clicks, scrolling, and typing always preempt thumbnails
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (!ct.IsCancellationRequested && _slot.MediaId == mediaId)
                {
                    _ = SetImageBytesAsync(bytes, mediaId, ct);
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Expected when user scrolls quickly past this tile
        }
        catch
        {
            // Ignore unreadable file thumbnails
        }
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
        catch
        {
            // Ignore decode errors on corrupt or unsupported thumbnail streams
        }
    }

    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        TileSelected?.Invoke(_slot.MediaId, ctrl, shift);
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        TileActivated?.Invoke(_slot.MediaId);
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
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
        catch
        {
            // Hover sprite unavailable (e.g., FFmpeg not installed)
        }
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_slot.IsVideo || !_spriteLoaded || ActualWidth <= 0 || ActualHeight <= 0) return;

        var pos = e.GetCurrentPoint(this).Position;
        var ratio = Math.Clamp(pos.X / ActualWidth, 0.0, 0.999);
        var frameIdx = (int)(ratio * HoverSpriteFrames);

        HoverSpriteHost.Visibility = Visibility.Visible;
        HoverSpriteHost.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, ActualWidth, ActualHeight) };
        HoverSpriteImage.Width = ActualWidth * HoverSpriteFrames;
        HoverSpriteImage.Height = ActualHeight;
        Canvas.SetLeft(HoverSpriteImage, -frameIdx * ActualWidth);

        ScrubTrack.Visibility = Visibility.Visible;
        ScrubIndicator.Width = ActualWidth * ratio;
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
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
}
