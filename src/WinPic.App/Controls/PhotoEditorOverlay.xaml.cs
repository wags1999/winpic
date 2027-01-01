using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;
using WinPic.App.ViewModels;
using WinPic.Core.Models;
using WinPic.Core.Services;
using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;

namespace WinPic.App.Controls;

public sealed partial class PhotoEditorOverlay : UserControl
{
    private MainViewModel? _vm;
    private MediaItem? _item;
    private DecodedImageBuffer? _sourceProxy;
    private DecodedImageBuffer? _lastRendered;
    private WriteableBitmap? _editedBitmap;
    private WriteableBitmap? _beforeBitmap;

    private PhotoEditRecipe _workingRecipe = new();
    private EditHistoryStack _history = new();

    private bool _syncingUi;
    private bool _isBeforeAfter;
    private bool _draggingSplit;
    private double _splitRatio = 0.5;
    private RetouchOpType? _activeRetouchTool;

    // Interactive on-photo crop state
    private bool _isCropMode;
    private CropAspectPreset _cropPreset = CropAspectPreset.Free;
    private bool _cropIsPortrait;
    private NormalizedCropRect _draftCrop = NormalizedCropRect.Full;
    private CropDragHandle _activeCropDrag = CropDragHandle.None;
    private NormalizedCropRect _cropDragStartRect = NormalizedCropRect.Full;
    private Point _cropDragStartImgPt;
    private double _cropDragAnchorXNorm;
    private double _cropDragAnchorYNorm;
    private bool _cropDragMoved;

    private CancellationTokenSource? _renderCts;
    private readonly DispatcherTimer _sliderCommitTimer = new();
    private bool _pendingSliderCommit;

    public event EventHandler<bool>? Closed; // bool = savedOrChanged
    public event EventHandler<(MediaItem Item, PhotoEditRecipe Recipe)>? ExportRequested;

    public PhotoEditorOverlay()
    {
        InitializeComponent();
        _sliderCommitTimer.Interval = TimeSpan.FromMilliseconds(350);
        _sliderCommitTimer.Tick += (_, _) =>
        {
            _sliderCommitTimer.Stop();
            if (_pendingSliderCommit)
            {
                _pendingSliderCommit = false;
                _history.Commit(_workingRecipe);
                UpdateToolbarButtons();
            }
        };
    }

    public async Task OpenAsync(MainViewModel vm, MediaItem item)
    {
        if (item.MediaType == MediaType.Video) return;

        _vm = vm;
        _item = item;
        _sourceProxy = null;
        _lastRendered = null;
        _editedBitmap = null;
        _beforeBitmap = null;
        _isBeforeAfter = false;
        _draggingSplit = false;
        _splitRatio = 0.5;
        _activeRetouchTool = null;
        _isCropMode = false;
        _cropPreset = CropAspectPreset.Free;
        _cropIsPortrait = item.Height > item.Width;
        _draftCrop = NormalizedCropRect.Full;
        _activeCropDrag = CropDragHandle.None;
        ProtectedCursor = null;

        EditorTitleText.Text = item.FileName;
        EditorDimsText.Text = item.Width > 0 && item.Height > 0 ? $"{item.Width} × {item.Height}" : string.Empty;
        BackupBadge.Visibility = vm.PhotoEditService.HasOriginalBackup(item.FilePath)
            ? Visibility.Visible
            : Visibility.Collapsed;

        BeforeAfterToggle.IsChecked = false;
        BeforeImage.Visibility = Visibility.Collapsed;
        SplitOverlayGrid.Visibility = Visibility.Collapsed;
        CropToggleBtn.IsChecked = false;
        CropOverlayCanvas.Visibility = Visibility.Collapsed;
        CropActionBar.Visibility = Visibility.Collapsed;
        _syncingUi = true;
        CropAspectCombo.SelectedIndex = 0;
        _syncingUi = false;
        RedEyeToggle.IsChecked = false;
        SpotHealToggle.IsChecked = false;
        RetouchBanner.Visibility = Visibility.Collapsed;
        EditedImage.Source = null;
        BeforeImage.Source = null;

        Visibility = Visibility.Visible;
        ShowBusy("Loading photo proxy...");
        Focus(FocusState.Programmatic);

        try
        {
            var existingRecipe = await vm.GetEditRecipeAsync(item.MediaId);
            _workingRecipe = (existingRecipe ?? new PhotoEditRecipe()).Clone();
            _history.Reset(_workingRecipe);

            // Decode interactive high-res proxy (1400px max edge for crisp 60 FPS editing)
            var sourcePath = vm.PhotoEditService.GetOriginalBackupPath(item.FilePath) ?? item.FilePath;
            _sourceProxy = await Task.Run(() => vm.ImageDecoder.DecodeBgraAsync(sourcePath, item.MediaType, 1400));

            if (_sourceProxy is null)
            {
                HideBusy();
                CloseInternal(savedOrChanged: false);
                return;
            }

            // Prepare Before bitmap once
            _beforeBitmap = CreateOrUpdateBitmap(null, _sourceProxy);
            BeforeImage.Source = _beforeBitmap;

            SyncControlsFromRecipe();
            UpdateToolbarButtons();
            HideBusy();

            RequestLiveRender();
        }
        catch
        {
            HideBusy();
            CloseInternal(savedOrChanged: false);
        }
    }

    public void CloseWithoutSaving() => CloseInternal(savedOrChanged: false);

    private void CloseInternal(bool savedOrChanged)
    {
        _sliderCommitTimer.Stop();
        _pendingSliderCommit = false;
        _renderCts?.Cancel();
        _renderCts?.Dispose();
        _renderCts = null;

        EditedImage.Source = null;
        BeforeImage.Source = null;
        _editedBitmap = null;
        _beforeBitmap = null;
        _sourceProxy = null;
        _lastRendered = null;
        _isCropMode = false;
        _activeCropDrag = CropDragHandle.None;
        ProtectedCursor = null;
        Visibility = Visibility.Collapsed;

        Closed?.Invoke(this, savedOrChanged);
    }

    private void ShowBusy(string text)
    {
        BusyText.Text = text;
        BusyOverlay.Visibility = Visibility.Visible;
    }

    private void HideBusy() => BusyOverlay.Visibility = Visibility.Collapsed;

    private void SyncControlsFromRecipe()
    {
        _syncingUi = true;
        try
        {
            ExposureSlider.Value = _workingRecipe.Exposure;
            ContrastSlider.Value = Math.Round(_workingRecipe.Contrast * 100);
            HighlightsSlider.Value = Math.Round(_workingRecipe.Highlights * 100);
            ShadowsSlider.Value = Math.Round(_workingRecipe.Shadows * 100);
            WhitesSlider.Value = Math.Round(_workingRecipe.Whites * 100);
            BlacksSlider.Value = Math.Round(_workingRecipe.Blacks * 100);

            TempSlider.Value = Math.Round(_workingRecipe.Temperature * 100);
            TintSlider.Value = Math.Round(_workingRecipe.Tint * 100);
            VibranceSlider.Value = Math.Round(_workingRecipe.Vibrance * 100);
            SaturationSlider.Value = Math.Round(_workingRecipe.Saturation * 100);

            StraightenSlider.Value = Math.Round(_workingRecipe.StraightenDegrees, 1);
            ClaritySlider.Value = Math.Round(_workingRecipe.Clarity * 100);
            SharpenSlider.Value = Math.Round(_workingRecipe.Sharpen * 100);
            DenoiseSlider.Value = Math.Round(_workingRecipe.Denoise * 100);
            VignetteSlider.Value = Math.Round(_workingRecipe.Vignette * 100);

            if (!_isCropMode)
            {
                _draftCrop = new NormalizedCropRect(
                    _workingRecipe.CropX,
                    _workingRecipe.CropY,
                    _workingRecipe.CropW,
                    _workingRecipe.CropH);
            }

            PresetCombo.SelectedIndex = Math.Clamp((int)_workingRecipe.Preset, 0, PresetCombo.Items.Count - 1);

            UpdateValueReadouts();
            UpdateCropLabels();
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void UpdateValueReadouts()
    {
        ExposureValText.Text = $"{_workingRecipe.Exposure:+0.00;-0.00;0.00} EV";
        ContrastValText.Text = $"{Math.Round(_workingRecipe.Contrast * 100):+0;-0;0}";
        HighlightsValText.Text = $"{Math.Round(_workingRecipe.Highlights * 100):+0;-0;0}";
        ShadowsValText.Text = $"{Math.Round(_workingRecipe.Shadows * 100):+0;-0;0}";
        WhitesValText.Text = $"{Math.Round(_workingRecipe.Whites * 100):+0;-0;0}";
        BlacksValText.Text = $"{Math.Round(_workingRecipe.Blacks * 100):+0;-0;0}";

        TempValText.Text = $"{Math.Round(_workingRecipe.Temperature * 100):+0;-0;0}";
        TintValText.Text = $"{Math.Round(_workingRecipe.Tint * 100):+0;-0;0}";
        VibranceValText.Text = $"{Math.Round(_workingRecipe.Vibrance * 100):+0;-0;0}";
        SaturationValText.Text = $"{Math.Round(_workingRecipe.Saturation * 100):+0;-0;0}";

        StraightenValText.Text = $"{_workingRecipe.StraightenDegrees:+0.0;-0.0;0.0}°";
        ClarityValText.Text = $"{Math.Round(_workingRecipe.Clarity * 100):+0;-0;0}";
        SharpenValText.Text = $"{Math.Round(_workingRecipe.Sharpen * 100):0}";
        DenoiseValText.Text = $"{Math.Round(_workingRecipe.Denoise * 100):0}";
        VignetteValText.Text = $"{Math.Round(_workingRecipe.Vignette * 100):+0;-0;0}";

        RetouchCountText.Text = $"{_workingRecipe.RetouchOps.Count} retouch {(_workingRecipe.RetouchOps.Count == 1 ? "mark" : "marks")} applied";
    }

    private void UpdateToolbarButtons()
    {
        UndoBtn.IsEnabled = _history.CanUndo;
        RedoBtn.IsEnabled = _history.CanRedo;
        PasteEditsBtn.IsEnabled = _vm?.HasCopiedEditRecipe == true;
    }

    private void RequestLiveRender()
    {
        if (_vm is null || _sourceProxy is null) return;

        _renderCts?.Cancel();
        _renderCts?.Dispose();
        _renderCts = new CancellationTokenSource();
        var ct = _renderCts.Token;

        var snapshot = _workingRecipe.Clone();
        // While interactively drawing/adjusting crop, render the full uncropped photo under the translucent crop mask
        if (_isCropMode)
        {
            snapshot.CropX = 0f;
            snapshot.CropY = 0f;
            snapshot.CropW = 1f;
            snapshot.CropH = 1f;
        }
        var proxy = _sourceProxy;
        var editService = _vm.PhotoEditService;

        _ = Task.Run(() =>
        {
            try
            {
                var (rendered, histogram) = editService.Render(proxy, snapshot, ct);
                if (ct.IsCancellationRequested) return;

                DispatcherQueue.TryEnqueue(DispatcherQueuePriority.High, () =>
                {
                    if (ct.IsCancellationRequested || Visibility != Visibility.Visible) return;

                    _lastRendered = rendered;
                    var wb = CreateOrUpdateBitmap(_editedBitmap, rendered);
                    if (!ReferenceEquals(_editedBitmap, wb))
                    {
                        _editedBitmap = wb;
                        EditedImage.Source = wb;
                    }

                    UpdateHistogramVisual(histogram);
                    UpdateSplitVisual();
                    UpdateCropOverlayVisual();
                });
            }
            catch (OperationCanceledException) { }
            catch { }
        }, ct);
    }

    private static WriteableBitmap CreateOrUpdateBitmap(WriteableBitmap? existing, DecodedImageBuffer buffer)
    {
        var wb = existing is not null && existing.PixelWidth == buffer.Width && existing.PixelHeight == buffer.Height
            ? existing
            : new WriteableBitmap(buffer.Width, buffer.Height);

        using var stream = wb.PixelBuffer.AsStream();
        stream.Write(buffer.BgraPixels, 0, buffer.BgraPixels.Length);
        wb.Invalidate();
        return wb;
    }

    private void UpdateHistogramVisual(HistogramData hist)
    {
        const double w = 288.0;
        const double h = 74.0;
        double maxBin = Math.Max(1, hist.MaxBin);

        HistLumaPoly.Points = BuildHistogramPolygon(hist.Luma, maxBin, w, h);
        HistRedPoly.Points = BuildHistogramPolygon(hist.Red, maxBin, w, h);
        HistGreenPoly.Points = BuildHistogramPolygon(hist.Green, maxBin, w, h);
        HistBluePoly.Points = BuildHistogramPolygon(hist.Blue, maxBin, w, h);

        ShadowClipText.Text = hist.ShadowClipPercent >= 0.5 ? $"Shadows {hist.ShadowClipPercent:0.0}%" : string.Empty;
        HighlightClipText.Text = hist.HighlightClipPercent >= 0.5 ? $"Highlights {hist.HighlightClipPercent:0.0}%" : string.Empty;
    }

    private static PointCollection BuildHistogramPolygon(int[] bins, double maxBin, double width, double height)
    {
        var pts = new PointCollection { new Point(0, height) };
        var stepX = width / 255.0;
        for (var i = 0; i < 256; i++)
        {
            var norm = Math.Clamp(bins[i] / maxBin, 0.0, 1.0);
            var y = height - norm * (height - 2.0);
            pts.Add(new Point(i * stepX, y));
        }
        pts.Add(new Point(width, height));
        return pts;
    }

    // ─── Slider & Control Handlers ───

    private void OnAdjustmentSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingUi) return;

        _workingRecipe.Exposure = (float)ExposureSlider.Value;
        _workingRecipe.Contrast = (float)(ContrastSlider.Value / 100.0);
        _workingRecipe.Highlights = (float)(HighlightsSlider.Value / 100.0);
        _workingRecipe.Shadows = (float)(ShadowsSlider.Value / 100.0);
        _workingRecipe.Whites = (float)(WhitesSlider.Value / 100.0);
        _workingRecipe.Blacks = (float)(BlacksSlider.Value / 100.0);

        _workingRecipe.Temperature = (float)(TempSlider.Value / 100.0);
        _workingRecipe.Tint = (float)(TintSlider.Value / 100.0);
        _workingRecipe.Vibrance = (float)(VibranceSlider.Value / 100.0);
        _workingRecipe.Saturation = (float)(SaturationSlider.Value / 100.0);

        _workingRecipe.StraightenDegrees = (float)StraightenSlider.Value;
        _workingRecipe.Clarity = (float)(ClaritySlider.Value / 100.0);
        _workingRecipe.Sharpen = (float)(SharpenSlider.Value / 100.0);
        _workingRecipe.Denoise = (float)(DenoiseSlider.Value / 100.0);
        _workingRecipe.Vignette = (float)(VignetteSlider.Value / 100.0);

        UpdateValueReadouts();
        ScheduleSliderHistoryCommit();
        RequestLiveRender();
    }

    private void ScheduleSliderHistoryCommit()
    {
        _pendingSliderCommit = true;
        _sliderCommitTimer.Stop();
        _sliderCommitTimer.Start();
    }

    private void CommitImmediateAndRender()
    {
        _sliderCommitTimer.Stop();
        _pendingSliderCommit = false;
        _history.Commit(_workingRecipe);
        SyncControlsFromRecipe();
        UpdateToolbarButtons();
        RequestLiveRender();
    }

    private void OnPresetSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || PresetCombo.SelectedIndex < 0) return;
        _workingRecipe.Preset = (EditPreset)PresetCombo.SelectedIndex;
        CommitImmediateAndRender();
    }

    private void OnAutoAdjustClicked(object sender, RoutedEventArgs e)
    {
        if (_vm is null || _sourceProxy is null) return;
        _workingRecipe = _vm.PhotoEditService.ComputeAutoAdjust(_sourceProxy, _workingRecipe);
        CommitImmediateAndRender();
    }

    private void OnResetAllClicked(object sender, RoutedEventArgs e)
    {
        if (_isCropMode) CancelCropMode();
        _workingRecipe = new PhotoEditRecipe();
        _draftCrop = NormalizedCropRect.Full;
        _syncingUi = true;
        CropAspectCombo.SelectedIndex = 0;
        _cropPreset = CropAspectPreset.Free;
        _syncingUi = false;
        CommitImmediateAndRender();
    }

    private void OnRotateLeftClicked(object sender, RoutedEventArgs e)
    {
        _workingRecipe.Rotation90 = (_workingRecipe.Rotation90 + 270) % 360;
        CommitImmediateAndRender();
    }

    private void OnRotateRightClicked(object sender, RoutedEventArgs e)
    {
        _workingRecipe.Rotation90 = (_workingRecipe.Rotation90 + 90) % 360;
        CommitImmediateAndRender();
    }

    private void OnFlipHClicked(object sender, RoutedEventArgs e)
    {
        _workingRecipe.FlipHorizontal = !_workingRecipe.FlipHorizontal;
        CommitImmediateAndRender();
    }

    private void OnFlipVClicked(object sender, RoutedEventArgs e)
    {
        _workingRecipe.FlipVertical = !_workingRecipe.FlipVertical;
        CommitImmediateAndRender();
    }

    // ─── Interactive On-Photo Crop Tool (Print Sizes + Portrait/Landscape Rotation) ───

    private (double W, double H) GetOrientedImageDimensions()
    {
        double baseW = _sourceProxy?.Width ?? _item?.Width ?? 1000;
        double baseH = _sourceProxy?.Height ?? _item?.Height ?? 1000;
        var swapped = _workingRecipe.Rotation90 % 180 != 0;
        return swapped ? (Math.Max(1, baseH), Math.Max(1, baseW)) : (Math.Max(1, baseW), Math.Max(1, baseH));
    }

    private (double W, double H) GetFullResolutionOrientedDimensions()
    {
        double baseW = _item is { Width: > 0 } ? _item.Width : (_sourceProxy?.Width ?? 1000);
        double baseH = _item is { Height: > 0 } ? _item.Height : (_sourceProxy?.Height ?? 1000);
        var swapped = _workingRecipe.Rotation90 % 180 != 0;
        return swapped ? (Math.Max(1, baseH), Math.Max(1, baseW)) : (Math.Max(1, baseW), Math.Max(1, baseH));
    }

    private double? GetActiveTargetAspect()
    {
        var (w, h) = GetOrientedImageDimensions();
        return CropRectangleHelper.GetTargetAspectRatio(_cropPreset, _cropIsPortrait, w, h);
    }

    private void EnterCropMode()
    {
        if (_sourceProxy is null) return;

        // Turn off mutually exclusive interactive tools
        if (_isBeforeAfter)
        {
            BeforeAfterToggle.IsChecked = false;
            OnBeforeAfterToggled(BeforeAfterToggle, new RoutedEventArgs());
        }
        if (_activeRetouchTool.HasValue)
        {
            RedEyeToggle.IsChecked = false;
            SpotHealToggle.IsChecked = false;
            _activeRetouchTool = null;
            RetouchBanner.Visibility = Visibility.Collapsed;
        }

        _isCropMode = true;
        _activeCropDrag = CropDragHandle.None;
        _draftCrop = new NormalizedCropRect(
            _workingRecipe.CropX,
            _workingRecipe.CropY,
            _workingRecipe.CropW,
            _workingRecipe.CropH);

        var (w, h) = GetOrientedImageDimensions();
        if (_draftCrop.IsFull)
        {
            _cropIsPortrait = h > w;
        }
        else
        {
            _cropIsPortrait = (_draftCrop.H * h) > (_draftCrop.W * w);
        }

        CropToggleBtn.IsChecked = true;
        CropOverlayCanvas.Visibility = Visibility.Visible;
        CropActionBar.Visibility = Visibility.Visible;

        UpdateCropLabels();
        RequestLiveRender();
        DispatcherQueue.TryEnqueue(UpdateCropOverlayVisual);
    }

    private void ApplyCropAndExitMode()
    {
        if (!_isCropMode) return;

        _workingRecipe.CropX = _draftCrop.X;
        _workingRecipe.CropY = _draftCrop.Y;
        _workingRecipe.CropW = _draftCrop.W;
        _workingRecipe.CropH = _draftCrop.H;

        _isCropMode = false;
        _activeCropDrag = CropDragHandle.None;
        ProtectedCursor = null;

        CropToggleBtn.IsChecked = false;
        CropOverlayCanvas.Visibility = Visibility.Collapsed;
        CropActionBar.Visibility = Visibility.Collapsed;

        CommitImmediateAndRender();
    }

    private void CancelCropMode()
    {
        if (!_isCropMode) return;

        _isCropMode = false;
        _activeCropDrag = CropDragHandle.None;
        ProtectedCursor = null;
        _draftCrop = new NormalizedCropRect(
            _workingRecipe.CropX,
            _workingRecipe.CropY,
            _workingRecipe.CropW,
            _workingRecipe.CropH);

        CropToggleBtn.IsChecked = false;
        CropOverlayCanvas.Visibility = Visibility.Collapsed;
        CropActionBar.Visibility = Visibility.Collapsed;

        UpdateCropLabels();
        RequestLiveRender();
    }

    private void OnCropModeToggled(object sender, RoutedEventArgs e)
    {
        var isChecked = (sender as ToggleButton)?.IsChecked == true;
        if (isChecked)
        {
            if (!_isCropMode) EnterCropMode();
        }
        else
        {
            if (_isCropMode) ApplyCropAndExitMode();
        }
    }

    private void OnApplyCropClicked(object sender, RoutedEventArgs e)
    {
        ApplyCropAndExitMode();
    }

    private void OnCropAspectSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || _sourceProxy is null) return;
        if (CropAspectCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        if (!Enum.TryParse<CropAspectPreset>(tag, out var preset)) return;

        _cropPreset = preset;
        if (!_isCropMode && preset != CropAspectPreset.Free)
        {
            EnterCropMode();
        }

        var (w, h) = GetOrientedImageDimensions();
        var targetAspect = GetActiveTargetAspect();
        if (targetAspect.HasValue)
        {
            _draftCrop = _draftCrop.IsFull
                ? CropRectangleHelper.FitCentered(w, h, targetAspect, fillFraction: 0.92)
                : CropRectangleHelper.ConstrainAroundCenter(w, h, _draftCrop, targetAspect);
        }

        UpdateCropLabels();
        UpdateCropOverlayVisual();
    }

    private void OnRotateCropOrientationClicked(object sender, RoutedEventArgs e)
    {
        if (_sourceProxy is null) return;

        var wasCropMode = _isCropMode;
        if (!_isCropMode)
        {
            EnterCropMode();
        }

        var (w, h) = GetOrientedImageDimensions();
        if (_cropPreset == CropAspectPreset.Free && _draftCrop.IsFull)
        {
            // Give the user a visible crop box with opposite orientation when rotating from full image
            var target = w >= h ? (h / w) : (w / h);
            _draftCrop = CropRectangleHelper.FitCentered(w, h, target, fillFraction: 0.90);
            _cropIsPortrait = (_draftCrop.H * h) > (_draftCrop.W * w);
        }
        else
        {
            _cropIsPortrait = !_cropIsPortrait;
            var targetAspect = GetActiveTargetAspect();
            _draftCrop = CropRectangleHelper.RotateOrientation(w, h, _draftCrop, targetAspect);
        }

        UpdateCropLabels();
        UpdateCropOverlayVisual();
        if (!wasCropMode)
        {
            RequestLiveRender();
        }
    }

    private void OnResetCropClicked(object sender, RoutedEventArgs e)
    {
        _draftCrop = NormalizedCropRect.Full;
        _workingRecipe.CropX = 0f;
        _workingRecipe.CropY = 0f;
        _workingRecipe.CropW = 1f;
        _workingRecipe.CropH = 1f;

        _syncingUi = true;
        CropAspectCombo.SelectedIndex = 0;
        _cropPreset = CropAspectPreset.Free;
        _syncingUi = false;

        if (_isCropMode)
        {
            UpdateCropLabels();
            UpdateCropOverlayVisual();
        }
        else
        {
            CommitImmediateAndRender();
        }
    }

    private void UpdateCropLabels()
    {
        var label = CropRectangleHelper.GetPresetDisplayLabel(_cropPreset, _cropIsPortrait);
        var (fullW, fullH) = GetFullResolutionOrientedDimensions();
        var cropRect = _isCropMode
            ? _draftCrop
            : new NormalizedCropRect(_workingRecipe.CropX, _workingRecipe.CropY, _workingRecipe.CropW, _workingRecipe.CropH);

        var outW = Math.Max(1, (int)Math.Round(fullW * cropRect.W));
        var outH = Math.Max(1, (int)Math.Round(fullH * cropRect.H));

        RotateCropBtnText.Text = _cropPreset == CropAspectPreset.Square1x1
            ? "1 × 1"
            : (_cropIsPortrait ? "Portrait (R)" : "Landscape (R)");
        RotateCropBtn.IsEnabled = _cropPreset != CropAspectPreset.Square1x1;

        CropLiveDimsText.Text = $"{label}  ·  {outW:N0} × {outH:N0} px";
    }

    private void OnEditedImageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateSplitVisual();
        UpdateCropOverlayVisual();
    }

    private void UpdateCropOverlayVisual()
    {
        if (!_isCropMode || CropOverlayCanvas.Visibility != Visibility.Visible) return;

        var imgW = EditedImage.ActualWidth;
        var imgH = EditedImage.ActualHeight;
        if (imgW <= 2 || imgH <= 2) return;

        Point origin;
        try
        {
            origin = EditedImage.TransformToVisual(CropOverlayCanvas).TransformPoint(new Point(0, 0));
        }
        catch
        {
            return;
        }

        var left = origin.X + _draftCrop.X * imgW;
        var top = origin.Y + _draftCrop.Y * imgH;
        var rectW = Math.Max(4, _draftCrop.W * imgW);
        var rectH = Math.Max(4, _draftCrop.H * imgH);
        var right = left + rectW;
        var bottom = top + rectH;

        var imgRight = origin.X + imgW;
        var imgBottom = origin.Y + imgH;

        // 4 Outer Dimmed Mask Rectangles around the crop box
        SetRectBounds(CropMaskTop, origin.X, origin.Y, imgW, Math.Max(0, top - origin.Y));
        SetRectBounds(CropMaskBottom, origin.X, bottom, imgW, Math.Max(0, imgBottom - bottom));
        SetRectBounds(CropMaskLeft, origin.X, top, Math.Max(0, left - origin.X), rectH);
        SetRectBounds(CropMaskRight, right, top, Math.Max(0, imgRight - right), rectH);

        // White Crop Frame Border
        Canvas.SetLeft(CropFrameBorder, left);
        Canvas.SetTop(CropFrameBorder, top);
        CropFrameBorder.Width = rectW;
        CropFrameBorder.Height = rectH;

        // Rule-of-Thirds Interior Grid
        var v1 = left + rectW / 3.0;
        var v2 = left + rectW * 2.0 / 3.0;
        var h1 = top + rectH / 3.0;
        var h2 = top + rectH * 2.0 / 3.0;

        CropGridV1.X1 = v1; CropGridV1.Y1 = top; CropGridV1.X2 = v1; CropGridV1.Y2 = bottom;
        CropGridV2.X1 = v2; CropGridV2.Y1 = top; CropGridV2.X2 = v2; CropGridV2.Y2 = bottom;
        CropGridH1.X1 = left; CropGridH1.Y1 = h1; CropGridH1.X2 = right; CropGridH1.Y2 = h1;
        CropGridH2.X1 = left; CropGridH2.Y1 = h2; CropGridH2.X2 = right; CropGridH2.Y2 = h2;

        // 8 Resize Handles
        CenterOn(HandleNW, left, top);
        CenterOn(HandleNE, right, top);
        CenterOn(HandleSW, left, bottom);
        CenterOn(HandleSE, right, bottom);
        CenterOn(HandleN, (left + right) * 0.5, top);
        CenterOn(HandleS, (left + right) * 0.5, bottom);
        CenterOn(HandleW, left, (top + bottom) * 0.5);
        CenterOn(HandleE, right, (top + bottom) * 0.5);
    }

    private static void SetRectBounds(Microsoft.UI.Xaml.Shapes.Rectangle rect, double x, double y, double w, double h)
    {
        Canvas.SetLeft(rect, x);
        Canvas.SetTop(rect, y);
        rect.Width = Math.Max(0, w);
        rect.Height = Math.Max(0, h);
    }

    private static void CenterOn(FrameworkElement elem, double cx, double cy)
    {
        Canvas.SetLeft(elem, cx - elem.Width * 0.5);
        Canvas.SetTop(elem, cy - elem.Height * 0.5);
    }

    private CropDragHandle HitTestCropHandle(Point imgPt, double imgW, double imgH)
    {
        const double hitRadius = 13.0;
        var left = _draftCrop.X * imgW;
        var top = _draftCrop.Y * imgH;
        var right = _draftCrop.Right * imgW;
        var bottom = _draftCrop.Bottom * imgH;
        var midX = (left + right) * 0.5;
        var midY = (top + bottom) * 0.5;

        bool Near(double tx, double ty) => Math.Abs(imgPt.X - tx) <= hitRadius && Math.Abs(imgPt.Y - ty) <= hitRadius;

        if (Near(left, top)) return CropDragHandle.NorthWest;
        if (Near(right, top)) return CropDragHandle.NorthEast;
        if (Near(left, bottom)) return CropDragHandle.SouthWest;
        if (Near(right, bottom)) return CropDragHandle.SouthEast;

        if (Near(midX, top)) return CropDragHandle.North;
        if (Near(midX, bottom)) return CropDragHandle.South;
        if (Near(left, midY)) return CropDragHandle.West;
        if (Near(right, midY)) return CropDragHandle.East;

        // Inside the crop box -> move (unless box currently covers the entire photo, in which case draw a brand new rectangle!)
        if (!_draftCrop.IsFull && imgPt.X >= left && imgPt.X <= right && imgPt.Y >= top && imgPt.Y <= bottom)
        {
            return CropDragHandle.Move;
        }

        // Anywhere on the photo outside the box (or anywhere when full) -> draw a new rectangle!
        if (imgPt.X >= -hitRadius && imgPt.X <= imgW + hitRadius && imgPt.Y >= -hitRadius && imgPt.Y <= imgH + hitRadius)
        {
            return CropDragHandle.DrawNew;
        }

        return CropDragHandle.None;
    }

    private void UpdateCropCursorForHandle(CropDragHandle handle)
    {
        var shape = handle switch
        {
            CropDragHandle.NorthWest or CropDragHandle.SouthEast => InputSystemCursorShape.SizeNorthwestSoutheast,
            CropDragHandle.NorthEast or CropDragHandle.SouthWest => InputSystemCursorShape.SizeNortheastSouthwest,
            CropDragHandle.North or CropDragHandle.South => InputSystemCursorShape.SizeNorthSouth,
            CropDragHandle.West or CropDragHandle.East => InputSystemCursorShape.SizeWestEast,
            CropDragHandle.Move => InputSystemCursorShape.SizeAll,
            CropDragHandle.DrawNew => InputSystemCursorShape.Cross,
            _ => InputSystemCursorShape.Arrow
        };

        ProtectedCursor = InputSystemCursor.Create(shape);
    }

    // ─── Retouch Tool ───

    private void OnRedEyeToggled(object sender, RoutedEventArgs e)
    {
        if (RedEyeToggle.IsChecked == true)
        {
            if (_isCropMode) ApplyCropAndExitMode();
            SpotHealToggle.IsChecked = false;
            _activeRetouchTool = RetouchOpType.RedEye;
            RetouchBannerText.Text = "Red-Eye Removal active — click directly on red pupils in the photo";
            RetouchBanner.Visibility = Visibility.Visible;
        }
        else if (_activeRetouchTool == RetouchOpType.RedEye)
        {
            _activeRetouchTool = null;
            RetouchBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void OnSpotHealToggled(object sender, RoutedEventArgs e)
    {
        if (SpotHealToggle.IsChecked == true)
        {
            if (_isCropMode) ApplyCropAndExitMode();
            RedEyeToggle.IsChecked = false;
            _activeRetouchTool = RetouchOpType.SpotHeal;
            RetouchBannerText.Text = "Spot Healing active — click on dust spots or blemishes in the photo";
            RetouchBanner.Visibility = Visibility.Visible;
        }
        else if (_activeRetouchTool == RetouchOpType.SpotHeal)
        {
            _activeRetouchTool = null;
            RetouchBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void OnBrushSizeChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (BrushSizeValText is not null)
        {
            BrushSizeValText.Text = $"{BrushSizeSlider.Value:0.#}%";
        }
    }

    private void OnRemoveLastRetouchClicked(object sender, RoutedEventArgs e)
    {
        if (_workingRecipe.RetouchOps.Count == 0) return;
        _workingRecipe.RetouchOps.RemoveAt(_workingRecipe.RetouchOps.Count - 1);
        CommitImmediateAndRender();
    }

    private void OnClearRetouchClicked(object sender, RoutedEventArgs e)
    {
        if (_workingRecipe.RetouchOps.Count == 0) return;
        _workingRecipe.RetouchOps.Clear();
        CommitImmediateAndRender();
    }

    // ─── Before/After Split & Interactive Stage Pointer ───

    private void OnBeforeAfterToggled(object sender, RoutedEventArgs e)
    {
        if (BeforeAfterToggle.IsChecked == true && _isCropMode)
        {
            ApplyCropAndExitMode();
        }
        _isBeforeAfter = BeforeAfterToggle.IsChecked == true;
        BeforeImage.Visibility = _isBeforeAfter ? Visibility.Visible : Visibility.Collapsed;
        SplitOverlayGrid.Visibility = _isBeforeAfter ? Visibility.Visible : Visibility.Collapsed;
        UpdateSplitVisual();
    }

    private void OnPreviewStageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateSplitVisual();
        UpdateCropOverlayVisual();
    }

    private void UpdateSplitVisual()
    {
        if (!_isBeforeAfter) return;

        var stageW = PreviewStageGrid.ActualWidth;
        var stageH = PreviewStageGrid.ActualHeight;
        if (stageW <= 10 || stageH <= 10) return;

        var innerW = Math.Max(1, stageW - 40);
        var splitX = innerW * _splitRatio;
        SplitLineTransform.X = splitX;

        var imgW = BeforeImage.ActualWidth;
        var imgH = BeforeImage.ActualHeight;
        if (imgW > 1 && imgH > 1)
        {
            var imgOffsetLeft = (innerW - imgW) * 0.5;
            var clipW = Math.Clamp(splitX - imgOffsetLeft, 0, imgW);
            BeforeImage.Clip = new RectangleGeometry { Rect = new Rect(0, 0, clipW, imgH) };
        }
    }

    private static bool IsDescendantOf(DependencyObject? source, DependencyObject ancestor)
    {
        var cur = source;
        while (cur is not null)
        {
            if (ReferenceEquals(cur, ancestor)) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void OnCropActionBarPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_activeCropDrag == CropDragHandle.None)
        {
            ProtectedCursor = null;
        }
    }

    private void OnCropActionBarPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_activeCropDrag == CropDragHandle.None)
        {
            ProtectedCursor = null;
            e.Handled = true;
        }
    }

    private void OnCropActionBarPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_activeCropDrag == CropDragHandle.None)
        {
            ProtectedCursor = null;
            e.Handled = true;
        }
    }

    private void OnCropAspectDropDownOpened(object sender, object e)
    {
        ProtectedCursor = null;
    }

    private void OnPreviewPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_activeCropDrag == CropDragHandle.None)
        {
            ProtectedCursor = null;
        }
    }

    private void OnPreviewPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (IsDescendantOf(e.OriginalSource as DependencyObject, CropActionBar) ||
            IsDescendantOf(e.OriginalSource as DependencyObject, RetouchBanner) ||
            IsDescendantOf(e.OriginalSource as DependencyObject, BusyOverlay))
        {
            if (_activeCropDrag == CropDragHandle.None) ProtectedCursor = null;
            return;
        }

        var pt = e.GetCurrentPoint(PreviewStageGrid);
        if (!pt.Properties.IsLeftButtonPressed) return;

        if (_isCropMode && !CropAspectCombo.IsDropDownOpen)
        {
            var imgPt = e.GetCurrentPoint(EditedImage).Position;
            var aw = EditedImage.ActualWidth;
            var ah = EditedImage.ActualHeight;
            if (aw > 2 && ah > 2)
            {
                var handle = HitTestCropHandle(imgPt, aw, ah);
                if (handle != CropDragHandle.None)
                {
                    _activeCropDrag = handle;
                    _cropDragStartRect = _draftCrop;
                    _cropDragStartImgPt = imgPt;
                    _cropDragAnchorXNorm = Math.Clamp(imgPt.X / aw, 0.0, 1.0);
                    _cropDragAnchorYNorm = Math.Clamp(imgPt.Y / ah, 0.0, 1.0);
                    _cropDragMoved = false;
                    PreviewStageGrid.CapturePointer(e.Pointer);
                    UpdateCropCursorForHandle(handle);
                    e.Handled = true;
                    return;
                }
            }
        }

        if (_isBeforeAfter)
        {
            _draggingSplit = true;
            PreviewStageGrid.CapturePointer(e.Pointer);
            UpdateSplitFromStageX(pt.Position.X);
            e.Handled = true;
            return;
        }

        if (_activeRetouchTool.HasValue && _lastRendered is not null)
        {
            var imgPt = e.GetCurrentPoint(EditedImage).Position;
            var aw = EditedImage.ActualWidth;
            var ah = EditedImage.ActualHeight;
            if (aw > 1 && ah > 1 && imgPt.X >= 0 && imgPt.Y >= 0 && imgPt.X <= aw && imgPt.Y <= ah)
            {
                var cx = (float)(imgPt.X / aw);
                var cy = (float)(imgPt.Y / ah);
                var radius = (float)(BrushSizeSlider.Value / 100.0);
                _workingRecipe.RetouchOps.Add(new RetouchStroke(_activeRetouchTool.Value, cx, cy, radius));
                CommitImmediateAndRender();
                e.Handled = true;
            }
        }
    }

    private void OnPreviewPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_isCropMode)
        {
            if (_activeCropDrag == CropDragHandle.None &&
                (CropAspectCombo.IsDropDownOpen || IsDescendantOf(e.OriginalSource as DependencyObject, CropActionBar)))
            {
                ProtectedCursor = null;
                return;
            }

            var imgPt = e.GetCurrentPoint(EditedImage).Position;
            var aw = EditedImage.ActualWidth;
            var ah = EditedImage.ActualHeight;
            if (aw <= 2 || ah <= 2) return;

            if (_activeCropDrag == CropDragHandle.None)
            {
                UpdateCropCursorForHandle(HitTestCropHandle(imgPt, aw, ah));
                return;
            }

            var dist = double.Hypot(imgPt.X - _cropDragStartImgPt.X, imgPt.Y - _cropDragStartImgPt.Y);
            if (dist >= 4.0) _cropDragMoved = true;

            var (imgW, imgH) = GetOrientedImageDimensions();
            var targetAspect = GetActiveTargetAspect();
            var curXNorm = Math.Clamp(imgPt.X / aw, 0.0, 1.0);
            var curYNorm = Math.Clamp(imgPt.Y / ah, 0.0, 1.0);

            if (_activeCropDrag == CropDragHandle.Move)
            {
                var dx = (imgPt.X - _cropDragStartImgPt.X) / aw;
                var dy = (imgPt.Y - _cropDragStartImgPt.Y) / ah;
                _draftCrop = CropRectangleHelper.Move(_cropDragStartRect, dx, dy);
            }
            else if (_activeCropDrag == CropDragHandle.DrawNew)
            {
                if (_cropDragMoved)
                {
                    _draftCrop = CropRectangleHelper.DrawFromAnchor(
                        imgW, imgH,
                        _cropDragAnchorXNorm, _cropDragAnchorYNorm,
                        curXNorm, curYNorm,
                        targetAspect);
                }
            }
            else
            {
                _draftCrop = CropRectangleHelper.ResizeHandle(
                    imgW, imgH,
                    _cropDragStartRect,
                    _activeCropDrag,
                    curXNorm, curYNorm,
                    targetAspect);
            }

            UpdateCropLabels();
            UpdateCropOverlayVisual();
            return;
        }

        if (!_draggingSplit) return;
        var pt = e.GetCurrentPoint(PreviewStageGrid);
        UpdateSplitFromStageX(pt.Position.X);
    }

    private void OnPreviewPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_activeCropDrag != CropDragHandle.None)
        {
            if (_activeCropDrag == CropDragHandle.DrawNew && !_cropDragMoved)
            {
                // Accidental single click without drag -> keep previous crop rectangle
                _draftCrop = _cropDragStartRect;
                UpdateCropLabels();
                UpdateCropOverlayVisual();
            }
            _activeCropDrag = CropDragHandle.None;
            PreviewStageGrid.ReleasePointerCapture(e.Pointer);
            return;
        }

        if (!_draggingSplit) return;
        _draggingSplit = false;
        PreviewStageGrid.ReleasePointerCapture(e.Pointer);
    }

    private void UpdateSplitFromStageX(double stageX)
    {
        var innerW = Math.Max(1, PreviewStageGrid.ActualWidth - 40);
        _splitRatio = Math.Clamp((stageX - 20) / innerW, 0.04, 0.96);
        UpdateSplitVisual();
    }

    // ─── Undo / Redo / Copy / Paste / Revert / Save ───

    private void OnUndoClicked(object sender, RoutedEventArgs e)
    {
        var prev = _history.Undo();
        if (prev is null) return;
        _workingRecipe = prev;
        SyncControlsFromRecipe();
        UpdateToolbarButtons();
        RequestLiveRender();
    }

    private void OnRedoClicked(object sender, RoutedEventArgs e)
    {
        var next = _history.Redo();
        if (next is null) return;
        _workingRecipe = next;
        SyncControlsFromRecipe();
        UpdateToolbarButtons();
        RequestLiveRender();
    }

    private void OnCopyEditsClicked(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.CopiedEditRecipe = _workingRecipe.Clone();
        _vm.StatusText = "Copied current photo edit settings.";
        UpdateToolbarButtons();
    }

    private void OnPasteEditsClicked(object sender, RoutedEventArgs e)
    {
        if (_vm?.CopiedEditRecipe is null) return;
        var pasted = _vm.CopiedEditRecipe.Clone();
        pasted.RetouchOps.Clear();
        _workingRecipe = pasted;
        CommitImmediateAndRender();
    }

    private async void OnRevertClicked(object sender, RoutedEventArgs e)
    {
        if (_vm is null || _item is null) return;

        var hasBackup = _vm.PhotoEditService.HasOriginalBackup(_item.FilePath);
        var dlg = new ContentDialog
        {
            Title = "Revert to Original",
            Content = hasBackup
                ? $"Restore '{_item.FileName}' from its untouched backup in .winpic_originals and clear all edits?"
                : $"Clear all non-destructive edits on '{_item.FileName}'?",
            PrimaryButtonText = "Revert",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        ShowBusy("Reverting to original...");
        var (ok, err) = await _vm.RevertToOriginalAsync(_item.MediaId);
        HideBusy();

        if (!ok)
        {
            await ShowErrorAsync("Revert Failed", err ?? "Could not revert file.");
            return;
        }

        CloseInternal(savedOrChanged: true);
    }

    private void CommitPendingCropIfActive()
    {
        if (!_isCropMode) return;
        _workingRecipe.CropX = _draftCrop.X;
        _workingRecipe.CropY = _draftCrop.Y;
        _workingRecipe.CropW = _draftCrop.W;
        _workingRecipe.CropH = _draftCrop.H;
        _isCropMode = false;
        _activeCropDrag = CropDragHandle.None;
        ProtectedCursor = null;
        CropToggleBtn.IsChecked = false;
        CropOverlayCanvas.Visibility = Visibility.Collapsed;
        CropActionBar.Visibility = Visibility.Collapsed;
    }

    private async void OnSaveRecipeClicked(object sender, RoutedEventArgs e)
    {
        if (_vm is null || _item is null) return;
        var hadPendingCrop = _isCropMode;
        CommitPendingCropIfActive();
        ShowBusy("Saving non-destructive edits...");
        var previewToEncode = hadPendingCrop && _sourceProxy is not null
            ? await Task.Run(() => _vm.PhotoEditService.Render(_sourceProxy, _workingRecipe).Rendered)
            : _lastRendered;
        await _vm.SaveEditRecipeAsync(_item.MediaId, _workingRecipe, previewToEncode);
        HideBusy();
        CloseInternal(savedOrChanged: true);
    }

    private async void OnSaveOverOriginalClicked(object sender, RoutedEventArgs e)
    {
        if (_vm is null || _item is null) return;
        CommitPendingCropIfActive();

        var dlg = new ContentDialog
        {
            Title = "Save Changes to File",
            Content = $"Save your edits directly into '{_item.FileName}'?\n\nWinPic automatically saves a full-resolution untouched copy in the hidden '.winpic_originals' folder first so you can always Revert later.",
            PrimaryButtonText = "Save to File",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        ShowBusy("Rendering full-resolution photo & backing up original...");
        var (ok, err) = await _vm.SaveEditedOverOriginalAsync(_item.MediaId, _workingRecipe.Clone());
        HideBusy();

        if (!ok)
        {
            await ShowErrorAsync("Save Failed", err ?? "Failed to save edited file.");
            return;
        }

        CloseInternal(savedOrChanged: true);
    }

    private void OnExportCopyClicked(object sender, RoutedEventArgs e)
    {
        if (_item is null) return;
        var recipe = _workingRecipe.Clone();
        if (_isCropMode)
        {
            recipe.CropX = _draftCrop.X;
            recipe.CropY = _draftCrop.Y;
            recipe.CropW = _draftCrop.W;
            recipe.CropH = _draftCrop.H;
        }
        ExportRequested?.Invoke(this, (_item, recipe));
    }

    private void OnCancelClicked(object sender, RoutedEventArgs e)
    {
        CloseInternal(savedOrChanged: false);
    }

    private void OnEditorKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);

        if (e.Key == VirtualKey.Escape)
        {
            if (_isCropMode) CancelCropMode();
            else CloseInternal(savedOrChanged: false);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Enter && _isCropMode)
        {
            ApplyCropAndExitMode();
            e.Handled = true;
        }
        else if (!ctrl && e.Key == VirtualKey.C)
        {
            if (_isCropMode) ApplyCropAndExitMode();
            else EnterCropMode();
            e.Handled = true;
        }
        else if (!ctrl && e.Key == VirtualKey.R && _isCropMode)
        {
            OnRotateCropOrientationClicked(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (ctrl && e.Key == VirtualKey.Z)
        {
            OnUndoClicked(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (ctrl && e.Key == VirtualKey.Y)
        {
            OnRedoClicked(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (ctrl && e.Key == VirtualKey.S)
        {
            OnSaveRecipeClicked(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == (VirtualKey)220) // Backslash '\'
        {
            BeforeAfterToggle.IsChecked = BeforeAfterToggle.IsChecked != true;
            OnBeforeAfterToggled(BeforeAfterToggle, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private async Task ShowErrorAsync(string title, string message)
    {
        var dlg = new ContentDialog
        {
            Title = title,
            Content = message,
            CloseButtonText = "OK",
            XamlRoot = XamlRoot
        };
        await dlg.ShowAsync();
    }
}
