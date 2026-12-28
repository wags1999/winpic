using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.System;
using WinPic.App.ViewModels;
using WinPic.Core.Models;

namespace WinPic.App.Controls;

public sealed partial class SlideshowOverlay : UserControl
{
    private MainViewModel? _vm;
    private int[] _playlist = [];
    private int _currentPos = -1;
    private bool _isPlaying;
    private bool _useImageA = true;
    private bool _hasVisibleSlide;
    private SlideshowTheme _theme = SlideshowTheme.PanAndZoom;
    private int _intervalSeconds = 5;
    private bool _loop = true;

    private readonly DispatcherTimer _slideTimer = new();
    private readonly DispatcherTimer _hudHideTimer = new();
    private CancellationTokenSource? _loadCts;
    private Storyboard? _sbA;
    private Storyboard? _sbB;
    private Storyboard? _fadeOutSb;

    public event EventHandler? ExitRequested;

    public SlideshowOverlay()
    {
        InitializeComponent();

        _slideTimer.Tick += (_, _) => _ = AdvanceAsync(1);
        _hudHideTimer.Interval = TimeSpan.FromSeconds(3.5);
        _hudHideTimer.Tick += (_, _) =>
        {
            TopHud.Visibility = Visibility.Collapsed;
            BottomHud.Visibility = Visibility.Collapsed;
            _hudHideTimer.Stop();
        };
    }

    public async Task StartAsync(MainViewModel vm, int[] mediaIds)
    {
        if (mediaIds.Length == 0) return;

        _vm = vm;
        var settings = vm.SettingsService.Current;
        _theme = settings.SlideshowTheme;
        _intervalSeconds = Math.Clamp(settings.SlideshowIntervalSeconds, 2, 60);
        _loop = settings.SlideshowLoop;

        _playlist = settings.SlideshowShuffle
            ? mediaIds.OrderBy(_ => Random.Shared.Next()).ToArray()
            : [.. mediaIds];

        ThemeCombo.SelectedIndex = (int)_theme;
        SpeedCombo.SelectedIndex = _intervalSeconds switch
        {
            <= 3 => 0,
            <= 5 => 1,
            <= 8 => 2,
            _ => 3
        };
        ShuffleToggle.IsChecked = settings.SlideshowShuffle;

        _slideTimer.Interval = TimeSpan.FromSeconds(_intervalSeconds);
        _currentPos = 0;
        _useImageA = true;
        _hasVisibleSlide = false;
        _isPlaying = true;
        UpdatePlayPauseIcon();
        ShowHudTemporarily();

        SlideImageA.Opacity = 0;
        SlideImageB.Opacity = 0;

        Visibility = Visibility.Visible;
        Focus(FocusState.Programmatic);

        await ShowSlideAtAsync(0);
    }

    public void Stop()
    {
        _isPlaying = false;
        _hasVisibleSlide = false;
        _slideTimer.Stop();
        _hudHideTimer.Stop();
        StopAllStoryboards();
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;

        DetachVideoEndedHandler();
        SlideVideoPlayer.Source = null;
        SlideImageA.Source = null;
        SlideImageB.Source = null;
        SlideImageA.Opacity = 0;
        SlideImageB.Opacity = 0;
        Visibility = Visibility.Collapsed;
    }

    private void StopAllStoryboards()
    {
        _sbA?.Stop();
        _sbB?.Stop();
        _fadeOutSb?.Stop();
        _sbA = null;
        _sbB = null;
        _fadeOutSb = null;
    }

    private async Task ShowSlideAtAsync(int index)
    {
        if (_vm is null || _playlist.Length == 0) return;

        // Keep the current slide smoothly on screen while the next slide decodes — NEVER stop its storyboard early!
        _slideTimer.Stop();
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        _currentPos = index;
        var mediaId = _playlist[index];
        await _vm.SelectMediaAsync(mediaId);
        var fullItem = _vm.SelectedMedia;

        if (ct.IsCancellationRequested || fullItem is null) return;

        // Handle Video Slide
        if (fullItem.MediaType == MediaType.Video && File.Exists(fullItem.FilePath))
        {
            UpdateHudText(index, fullItem);
            StopAllStoryboards();
            SlideImageA.Opacity = 0;
            SlideImageB.Opacity = 0;
            _hasVisibleSlide = false;

            DetachVideoEndedHandler();
            SlideVideoPlayer.Source = null;
            SlideVideoPlayer.Visibility = Visibility.Visible;

            var mp = SlideVideoPlayer.MediaPlayer;
            if (mp is null)
            {
                mp = new MediaPlayer();
                SlideVideoPlayer.SetMediaPlayer(mp);
            }
            mp.MediaEnded += OnVideoMediaEnded;
            SlideVideoPlayer.Source = MediaSource.CreateFromUri(new Uri(fullItem.FilePath));
            if (_isPlaying) mp.Play();
            return;
        }

        // Decode the incoming photo completely BEFORE touching the currently visible outgoing slide!
        var decoded = await _vm.ViewerPreload.GetOrDecodeAsync(fullItem.MediaId, fullItem.FilePath, fullItem.MediaType, 2560, ct);
        if (ct.IsCancellationRequested || decoded is null) return;

        var wb = new WriteableBitmap(decoded.Width, decoded.Height);
        using (var stream = wb.PixelBuffer.AsStream())
        {
            await stream.WriteAsync(decoded.BgraPixels, ct);
        }
        wb.Invalidate();

        if (ct.IsCancellationRequested) return;

        // Now that the new bitmap is 100% ready in memory, transition seamlessly with zero black flash
        UpdateHudText(index, fullItem);
        DetachVideoEndedHandler();
        SlideVideoPlayer.Source = null;
        SlideVideoPlayer.Visibility = Visibility.Collapsed;

        var incomingIsA = _useImageA;
        var incoming = incomingIsA ? SlideImageA : SlideImageB;
        var outgoing = incomingIsA ? SlideImageB : SlideImageA;
        var inTransform = incomingIsA ? TransformA : TransformB;
        _useImageA = !_useImageA;

        // Stop ONLY the storyboard for the hidden incoming buffer (leaving outgoing's Ken Burns glide intact!)
        if (incomingIsA) { _sbA?.Stop(); _sbA = null; }
        else { _sbB?.Stop(); _sbB = null; }

        // Put incoming strictly ON TOP of outgoing
        Canvas.SetZIndex(outgoing, 1);
        Canvas.SetZIndex(incoming, 2);

        // Reset incoming transform & bind new bitmap
        inTransform.ScaleX = 1.0;
        inTransform.ScaleY = 1.0;
        inTransform.TranslateX = 0;
        inTransform.TranslateY = 0;
        incoming.Source = wb;

        ApplySmoothTransition(incoming, outgoing, inTransform, incomingIsA);
        _hasVisibleSlide = true;

        if (_isPlaying)
        {
            _slideTimer.Start();
        }

        // Eagerly preload the next 2 slides so future transitions happen in < 16 ms
        _ = PreloadUpcomingSlidesAsync(index);
    }

    private void ApplySmoothTransition(Image incoming, Image outgoing, CompositeTransform inTransform, bool incomingIsA)
    {
        if (_theme == SlideshowTheme.Plain || !_hasVisibleSlide)
        {
            // First slide or Plain cut: show incoming immediately and cleanly hide outgoing
            _fadeOutSb?.Stop();
            _fadeOutSb = null;
            incoming.Opacity = 1.0;
            outgoing.Opacity = 0.0;

            if (_theme == SlideshowTheme.PanAndZoom)
            {
                var kb = BuildKenBurnsStoryboard(inTransform);
                StoreLayerStoryboard(incomingIsA, kb);
                kb.Begin();
            }
            return;
        }

        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
        var fadeInMs = 800;
        var fadeOutDelayMs = 220;
        var fadeOutMs = 680;

        // Stop the prior fade-out storyboard (which targeted the now-incoming hidden layer) before resetting incoming opacity
        _fadeOutSb?.Stop();
        _fadeOutSb = null;

        // 1. Incoming layer: smoothly fade 0 -> 1 on top (plus optional Ken Burns glide)
        incoming.Opacity = 0.0;
        var inSb = new Storyboard();

        var fadeIn = new DoubleAnimation
        {
            From = 0.0,
            To = 1.0,
            Duration = TimeSpan.FromMilliseconds(fadeInMs),
            EasingFunction = ease,
            FillBehavior = FillBehavior.HoldEnd
        };
        Storyboard.SetTarget(fadeIn, incoming);
        Storyboard.SetTargetProperty(fadeIn, "Opacity");
        inSb.Children.Add(fadeIn);

        if (_theme == SlideshowTheme.PanAndZoom)
        {
            AddKenBurnsAnimations(inSb, inTransform);
        }

        StoreLayerStoryboard(incomingIsA, inSb);

        // 2. Outgoing layer: stays at full opacity underneath while incoming dissolves in, then smoothly fades out
        //    (no mid-transition black dip, and portrait-over-landscape edges dissolve gracefully!)
        var outSb = new Storyboard();
        var fadeOut = new DoubleAnimation
        {
            From = 1.0,
            To = 0.0,
            BeginTime = TimeSpan.FromMilliseconds(fadeOutDelayMs),
            Duration = TimeSpan.FromMilliseconds(fadeOutMs),
            EasingFunction = ease,
            FillBehavior = FillBehavior.HoldEnd
        };
        Storyboard.SetTarget(fadeOut, outgoing);
        Storyboard.SetTargetProperty(fadeOut, "Opacity");
        outSb.Children.Add(fadeOut);
        _fadeOutSb = outSb;

        inSb.Begin();
        outSb.Begin();
    }

    private Storyboard BuildKenBurnsStoryboard(CompositeTransform transform)
    {
        var sb = new Storyboard();
        AddKenBurnsAnimations(sb, transform);
        return sb;
    }

    private void AddKenBurnsAnimations(Storyboard sb, CompositeTransform transform)
    {
        // Slightly longer than slide interval + fade-out so motion never halts before dissolve finishes
        var dur = TimeSpan.FromSeconds(_intervalSeconds + 1.4);
        var zoomIn = Random.Shared.Next(2) == 0;
        var fromScale = zoomIn ? 1.0 : 1.10;
        var toScale = zoomIn ? 1.10 : 1.0;
        var panX = (Random.Shared.NextDouble() - 0.5) * 40.0;
        var panY = (Random.Shared.NextDouble() - 0.5) * 24.0;

        var animSx = new DoubleAnimation { From = fromScale, To = toScale, Duration = dur, FillBehavior = FillBehavior.HoldEnd };
        Storyboard.SetTarget(animSx, transform);
        Storyboard.SetTargetProperty(animSx, "ScaleX");
        sb.Children.Add(animSx);

        var animSy = new DoubleAnimation { From = fromScale, To = toScale, Duration = dur, FillBehavior = FillBehavior.HoldEnd };
        Storyboard.SetTarget(animSy, transform);
        Storyboard.SetTargetProperty(animSy, "ScaleY");
        sb.Children.Add(animSy);

        var animTx = new DoubleAnimation { From = -panX, To = panX, Duration = dur, FillBehavior = FillBehavior.HoldEnd };
        Storyboard.SetTarget(animTx, transform);
        Storyboard.SetTargetProperty(animTx, "TranslateX");
        sb.Children.Add(animTx);

        var animTy = new DoubleAnimation { From = -panY, To = panY, Duration = dur, FillBehavior = FillBehavior.HoldEnd };
        Storyboard.SetTarget(animTy, transform);
        Storyboard.SetTargetProperty(animTy, "TranslateY");
        sb.Children.Add(animTy);
    }

    private void StoreLayerStoryboard(bool isA, Storyboard sb)
    {
        if (isA) _sbA = sb;
        else _sbB = sb;
    }

    private void UpdateHudText(int index, MediaItem item)
    {
        SlideCounterText.Text = $"{index + 1} / {_playlist.Length}";
        SlideCaptionText.Text = !string.IsNullOrWhiteSpace(item.Caption)
            ? $"{item.Caption}  —  {item.DateTakenLocal:yyyy-MM-dd}"
            : $"{item.FileName}  —  {item.DateTakenLocal:yyyy-MM-dd}";
    }

    private async Task PreloadUpcomingSlidesAsync(int currentIndex)
    {
        if (_vm is null || _playlist.Length <= 1) return;
        try
        {
            var upcoming = new List<(int, string, MediaType)>(2);
            for (var offset = 1; offset <= Math.Min(2, _playlist.Length - 1); offset++)
            {
                var idx = (currentIndex + offset) % _playlist.Length;
                var id = _playlist[idx];
                var path = await _vm.ResolveFilePathAsync(id);
                if (!string.IsNullOrEmpty(path) && MediaFileExtensions.TryClassify(path.AsSpan(), out var mt) && mt != MediaType.Video)
                {
                    upcoming.Add((id, path, mt));
                }
            }

            if (upcoming.Count > 0)
            {
                _vm.ViewerPreload.PrefetchAdjacent(upcoming.ToArray());
            }
        }
        catch { }
    }

    private void OnVideoMediaEnded(MediaPlayer sender, object args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isPlaying) _ = AdvanceAsync(1);
        });
    }

    private void DetachVideoEndedHandler()
    {
        if (SlideVideoPlayer.MediaPlayer is { } mp)
        {
            mp.MediaEnded -= OnVideoMediaEnded;
        }
    }

    private async Task AdvanceAsync(int delta)
    {
        if (_playlist.Length == 0) return;

        var next = _currentPos + delta;
        if (next >= _playlist.Length)
        {
            if (!_loop)
            {
                _isPlaying = false;
                _slideTimer.Stop();
                UpdatePlayPauseIcon();
                return;
            }
            next = 0;
        }
        else if (next < 0)
        {
            next = _playlist.Length - 1;
        }

        await ShowSlideAtAsync(next);
    }

    private void UpdatePlayPauseIcon()
    {
        PlayPauseIcon.Glyph = _isPlaying ? "\uE769" : "\uE768";
    }

    private void ShowHudTemporarily()
    {
        TopHud.Visibility = Visibility.Visible;
        BottomHud.Visibility = Visibility.Visible;
        _hudHideTimer.Stop();
        _hudHideTimer.Start();
    }

    private void OnSurfacePointerMoved(object sender, PointerRoutedEventArgs e) => ShowHudTemporarily();

    private void OnPlayPauseClicked(object sender, RoutedEventArgs e)
    {
        _isPlaying = !_isPlaying;
        UpdatePlayPauseIcon();
        if (_isPlaying)
        {
            if (SlideVideoPlayer.Visibility == Visibility.Visible) SlideVideoPlayer.MediaPlayer?.Play();
            else _slideTimer.Start();
        }
        else
        {
            _slideTimer.Stop();
            if (SlideVideoPlayer.Visibility == Visibility.Visible) SlideVideoPlayer.MediaPlayer?.Pause();
        }
    }

    private void OnPrevClicked(object sender, RoutedEventArgs e) => _ = AdvanceAsync(-1);
    private void OnNextClicked(object sender, RoutedEventArgs e) => _ = AdvanceAsync(1);
    private void OnExitClicked(object sender, RoutedEventArgs e) => ExitRequested?.Invoke(this, EventArgs.Empty);

    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ThemeCombo.SelectedIndex >= 0)
        {
            _theme = (SlideshowTheme)ThemeCombo.SelectedIndex;
        }
    }

    private void OnSpeedChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SpeedCombo.SelectedItem is ComboBoxItem item && item.Tag is string s && int.TryParse(s, out var secs))
        {
            _intervalSeconds = secs;
            _slideTimer.Interval = TimeSpan.FromSeconds(_intervalSeconds);
        }
    }

    private void OnShuffleToggled(object sender, RoutedEventArgs e)
    {
        if (_playlist.Length <= 1) return;
        var currentId = _playlist[_currentPos];
        _playlist = _playlist.OrderBy(_ => Random.Shared.Next()).ToArray();
        _currentPos = Math.Max(0, Array.IndexOf(_playlist, currentId));
    }

    private void OnQuickRate4Clicked(object sender, RoutedEventArgs e) => _ = _vm?.SetRatingAsync(4);
    private void OnQuickRate5Clicked(object sender, RoutedEventArgs e) => _ = _vm?.SetRatingAsync(5);
    private void OnQuickPickClicked(object sender, RoutedEventArgs e) => _ = _vm?.SetFlagAsync(MediaFlag.Pick);

    private void OnSurfaceKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Escape:
                ExitRequested?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
                break;
            case VirtualKey.Space:
                OnPlayPauseClicked(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case VirtualKey.Right:
                _ = AdvanceAsync(1);
                e.Handled = true;
                break;
            case VirtualKey.Left:
                _ = AdvanceAsync(-1);
                e.Handled = true;
                break;
            case VirtualKey.Number1: _ = _vm?.SetRatingAsync(1); e.Handled = true; break;
            case VirtualKey.Number2: _ = _vm?.SetRatingAsync(2); e.Handled = true; break;
            case VirtualKey.Number3: _ = _vm?.SetRatingAsync(3); e.Handled = true; break;
            case VirtualKey.Number4: _ = _vm?.SetRatingAsync(4); e.Handled = true; break;
            case VirtualKey.Number5: _ = _vm?.SetRatingAsync(5); e.Handled = true; break;
            case VirtualKey.P: _ = _vm?.SetFlagAsync(MediaFlag.Pick); e.Handled = true; break;
            case VirtualKey.X: _ = _vm?.SetFlagAsync(MediaFlag.Reject); e.Handled = true; break;
        }
    }
}
