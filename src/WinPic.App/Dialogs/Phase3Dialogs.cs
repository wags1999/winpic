using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinPic.App.ViewModels;
using WinPic.Core.Models;

namespace WinPic.App.Dialogs;

public static class Phase3Dialogs
{
    public static async Task ShowBatchExportDialogAsync(
        Window owner,
        XamlRoot xamlRoot,
        MainViewModel vm,
        IReadOnlyList<MediaItem> items,
        PhotoEditRecipe? overrideSingleRecipe = null)
    {
        var photos = items.Where(i => i.MediaType != MediaType.Video).ToList();
        if (photos.Count == 0)
        {
            var info = new ContentDialog
            {
                Title = "Batch Export",
                Content = "Please select one or more photos to export.",
                CloseButtonText = "OK",
                XamlRoot = xamlRoot
            };
            await info.ShowAsync();
            return;
        }

        var defaultFolder = Path.GetDirectoryName(photos[0].FilePath)
                            ?? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);

        var folderBox = new TextBox
        {
            Text = defaultFolder,
            IsReadOnly = false,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var browseBtn = new Button { Content = "Browse..." };
        browseBtn.Click += async (_, _) =>
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(owner);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            var picked = await picker.PickSingleFolderAsync();
            if (picked is not null)
            {
                folderBox.Text = picked.Path;
            }
        };

        var folderRow = new Grid { ColumnSpacing = 8 };
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(folderBox, 0);
        Grid.SetColumn(browseBtn, 1);
        folderRow.Children.Add(folderBox);
        folderRow.Children.Add(browseBtn);

        var formatCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        formatCombo.Items.Add(new ComboBoxItem { Content = "JPEG (.jpg) — Best compatibility", Tag = MediaConvertFormat.Jpeg });
        formatCombo.Items.Add(new ComboBoxItem { Content = "PNG (.png) — Lossless", Tag = MediaConvertFormat.Png });
        formatCombo.Items.Add(new ComboBoxItem { Content = "WebP (.webp) — Modern compact", Tag = MediaConvertFormat.Webp });
        formatCombo.Items.Add(new ComboBoxItem { Content = "TIFF (.tiff) — Archival", Tag = MediaConvertFormat.Tiff });
        formatCombo.Items.Add(new ComboBoxItem { Content = "BMP (.bmp) — Uncompressed", Tag = MediaConvertFormat.Bmp });
        formatCombo.SelectedIndex = 0;

        var qualityLabel = new TextBlock { Text = "Quality: 92%", FontSize = 12 };
        var qualitySlider = new Slider { Minimum = 60, Maximum = 100, Value = 92, StepFrequency = 1 };
        qualitySlider.ValueChanged += (_, _) => qualityLabel.Text = $"Quality: {(int)qualitySlider.Value}%";

        formatCombo.SelectionChanged += (_, _) =>
        {
            var fmt = (formatCombo.SelectedItem as ComboBoxItem)?.Tag as MediaConvertFormat? ?? MediaConvertFormat.Jpeg;
            qualitySlider.IsEnabled = fmt is MediaConvertFormat.Jpeg or MediaConvertFormat.Webp;
        };

        var sizeCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        sizeCombo.Items.Add(new ComboBoxItem { Content = "Original Resolution", Tag = 0 });
        sizeCombo.Items.Add(new ComboBoxItem { Content = "4K UHD (3840 px max edge)", Tag = 3840 });
        sizeCombo.Items.Add(new ComboBoxItem { Content = "QHD (2560 px max edge)", Tag = 2560 });
        sizeCombo.Items.Add(new ComboBoxItem { Content = "Full HD (1920 px max edge)", Tag = 1920 });
        sizeCombo.Items.Add(new ComboBoxItem { Content = "Web / Email (1280 px max edge)", Tag = 1280 });
        sizeCombo.SelectedIndex = 0;

        var suffixBox = new TextBox
        {
            Header = "Filename Suffix (optional)",
            Text = overrideSingleRecipe is not null ? "_edited" : "_export",
            PlaceholderText = "e.g. _web or leave empty"
        };

        var applyEditsCheck = new CheckBox
        {
            Content = "Apply non-destructive photo edits",
            IsChecked = true
        };
        var preserveExifCheck = new CheckBox
        {
            Content = "Preserve EXIF, Date Taken & GPS metadata",
            IsChecked = true
        };

        var progressPanel = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed };
        var progressBar = new ProgressBar { Minimum = 0, Maximum = photos.Count, Value = 0 };
        var progressText = new TextBlock { FontSize = 12, Opacity = 0.85 };
        progressPanel.Children.Add(progressBar);
        progressPanel.Children.Add(progressText);

        var root = new StackPanel { Spacing = 10, MinWidth = 460 };
        root.Children.Add(new TextBlock { Text = "Destination Folder", FontSize = 12, Opacity = 0.8 });
        root.Children.Add(folderRow);
        root.Children.Add(new TextBlock { Text = "Output Format", FontSize = 12, Opacity = 0.8 });
        root.Children.Add(formatCombo);
        root.Children.Add(qualityLabel);
        root.Children.Add(qualitySlider);
        root.Children.Add(new TextBlock { Text = "Resize Dimensions", FontSize = 12, Opacity = 0.8 });
        root.Children.Add(sizeCombo);
        root.Children.Add(suffixBox);
        root.Children.Add(applyEditsCheck);
        root.Children.Add(preserveExifCheck);
        root.Children.Add(progressPanel);

        var dialog = new ContentDialog
        {
            Title = photos.Count == 1 ? $"Export Photo — {photos[0].FileName}" : $"Batch Export & Resize ({photos.Count:N0} photos)",
            Content = root,
            PrimaryButtonText = "Export",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot
        };

        using var cts = new CancellationTokenSource();
        var exporting = false;

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            if (exporting) return;
            var destDir = folderBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(destDir))
            {
                args.Cancel = true;
                return;
            }

            exporting = true;
            var deferral = args.GetDeferral();
            try
            {
                dialog.IsPrimaryButtonEnabled = false;
                progressPanel.Visibility = Visibility.Visible;
                progressText.Text = "Starting export...";

                var format = (formatCombo.SelectedItem as ComboBoxItem)?.Tag as MediaConvertFormat? ?? MediaConvertFormat.Jpeg;
                var maxEdge = (sizeCombo.SelectedItem as ComboBoxItem)?.Tag as int? ?? 0;

                var options = new BatchExportOptions
                {
                    DestinationFolder = destDir,
                    Format = format,
                    Quality = (int)qualitySlider.Value,
                    MaxEdgePx = maxEdge,
                    ApplyNonDestructiveEdits = applyEditsCheck.IsChecked == true,
                    PreserveMetadata = preserveExifCheck.IsChecked == true,
                    FileNameSuffix = suffixBox.Text.Trim()
                };

                if (overrideSingleRecipe is not null && photos.Count == 1)
                {
                    progressBar.IsIndeterminate = true;
                    progressText.Text = $"Exporting {photos[0].FileName}...";
                    var recipeToUse = options.ApplyNonDestructiveEdits ? overrideSingleRecipe : null;
                    var (outPath, err) = await vm.PhotoEditService.ExportEditedPhotoAsync(
                        photos[0].FilePath,
                        photos[0].MediaType,
                        recipeToUse,
                        options,
                        cts.Token);

                    if (string.IsNullOrEmpty(outPath))
                    {
                        progressBar.IsIndeterminate = false;
                        progressText.Text = $"Export failed: {err}";
                        dialog.IsPrimaryButtonEnabled = true;
                        exporting = false;
                        args.Cancel = true;
                    }
                    else
                    {
                        vm.StatusText = $"Exported photo to {outPath}";
                    }
                }
                else
                {
                    var progress = new Progress<(int Done, int Total, string FileName)>(p =>
                    {
                        progressBar.Maximum = Math.Max(1, p.Total);
                        progressBar.Value = p.Done;
                        progressText.Text = p.Done < p.Total
                            ? $"Exporting {p.Done + 1}/{p.Total}: {p.FileName}"
                            : $"Finished exporting {p.Total} photo(s).";
                    });

                    var (okCount, failCount, lastErr) = await vm.BatchExportPhotosAsync(photos, options, progress, cts.Token);
                    if (okCount == 0 && failCount > 0)
                    {
                        progressText.Text = $"Export failed: {lastErr}";
                        dialog.IsPrimaryButtonEnabled = true;
                        exporting = false;
                        args.Cancel = true;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                args.Cancel = true;
            }
            finally
            {
                deferral.Complete();
            }
        };

        dialog.CloseButtonClick += (_, _) =>
        {
            if (exporting) cts.Cancel();
        };

        await dialog.ShowAsync();
    }

    public static async Task ShowVideoTrimDialogAsync(
        XamlRoot xamlRoot,
        MainViewModel vm,
        MediaItem videoItem,
        double? currentPlaybackSeconds = null)
    {
        if (videoItem.MediaType != MediaType.Video) return;

        var totalSeconds = videoItem.DurationMs > 0
            ? Math.Max(0.5, videoItem.DurationMs / 1000.0)
            : 60.0;

        var initStart = currentPlaybackSeconds.HasValue && currentPlaybackSeconds.Value > 0 && currentPlaybackSeconds.Value < totalSeconds - 0.5
            ? Math.Round(currentPlaybackSeconds.Value, 1)
            : 0.0;
        var initEnd = Math.Round(totalSeconds, 1);

        var startSlider = new Slider
        {
            Minimum = 0,
            Maximum = Math.Max(0.5, totalSeconds - 0.2),
            StepFrequency = 0.1,
            Value = initStart
        };
        var endSlider = new Slider
        {
            Minimum = 0.2,
            Maximum = totalSeconds,
            StepFrequency = 0.1,
            Value = initEnd
        };

        var startText = new TextBlock { FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        var endText = new TextBlock { FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        var clipSummary = new TextBlock { FontSize = 12, Opacity = 0.85 };

        bool updating = false;
        void RefreshLabels()
        {
            var s = startSlider.Value;
            var e = endSlider.Value;
            startText.Text = $"Start: {FormatTime(s)}";
            endText.Text = $"End: {FormatTime(e)}";
            var len = Math.Max(0, e - s);
            clipSummary.Text = $"Trimmed clip length: {FormatTime(len)}  (Original: {FormatTime(totalSeconds)})";
        }

        startSlider.ValueChanged += (_, _) =>
        {
            if (updating) return;
            updating = true;
            if (startSlider.Value >= endSlider.Value - 0.2)
            {
                endSlider.Value = Math.Min(totalSeconds, startSlider.Value + 0.2);
            }
            RefreshLabels();
            updating = false;
        };

        endSlider.ValueChanged += (_, _) =>
        {
            if (updating) return;
            updating = true;
            if (endSlider.Value <= startSlider.Value + 0.2)
            {
                startSlider.Value = Math.Max(0, endSlider.Value - 0.2);
            }
            RefreshLabels();
            updating = false;
        };

        RefreshLabels();

        var losslessCheck = new CheckBox
        {
            Content = "Lossless Stream Copy (instant, zero re-encoding — cuts at nearest keyframe)",
            IsChecked = true
        };
        var modeHint = new TextBlock
        {
            Text = "Uncheck for frame-accurate H.264 / AAC re-encoding. The original video is always preserved untouched.",
            FontSize = 11,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap
        };

        var busyPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Visibility = Visibility.Collapsed
        };
        busyPanel.Children.Add(new ProgressRing { IsActive = true, Width = 20, Height = 20 });
        var busyLabel = new TextBlock { Text = "Trimming video with FFmpeg...", VerticalAlignment = VerticalAlignment.Center };
        busyPanel.Children.Add(busyLabel);

        var root = new StackPanel { Spacing = 10, MinWidth = 460 };
        if (!vm.IsFfmpegAvailable)
        {
            root.Children.Add(new InfoBar
            {
                IsOpen = true,
                IsClosable = false,
                Severity = InfoBarSeverity.Warning,
                Title = "FFmpeg Required",
                Message = "Install FFmpeg on PATH (or place ffmpeg.exe in %LocalAppData%\\WinPic\\ffmpeg) to trim videos."
            });
        }

        if (currentPlaybackSeconds.HasValue && currentPlaybackSeconds.Value >= 0)
        {
            var cur = Math.Clamp(currentPlaybackSeconds.Value, 0, totalSeconds);
            var quickRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var setStartBtn = new Button { Content = $"Set Start ({FormatTime(cur)})", FontSize = 12 };
            var setEndBtn = new Button { Content = $"Set End ({FormatTime(cur)})", FontSize = 12 };
            setStartBtn.Click += (_, _) => startSlider.Value = Math.Min(cur, Math.Max(0, totalSeconds - 0.2));
            setEndBtn.Click += (_, _) => endSlider.Value = Math.Max(cur, 0.2);
            quickRow.Children.Add(setStartBtn);
            quickRow.Children.Add(setEndBtn);
            root.Children.Add(quickRow);
        }

        root.Children.Add(startText);
        root.Children.Add(startSlider);
        root.Children.Add(endText);
        root.Children.Add(endSlider);
        root.Children.Add(clipSummary);
        root.Children.Add(losslessCheck);
        root.Children.Add(modeHint);
        root.Children.Add(busyPanel);

        var dialog = new ContentDialog
        {
            Title = $"Trim Video — {videoItem.FileName}",
            Content = root,
            PrimaryButtonText = "Save Trimmed Copy",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = vm.IsFfmpegAvailable,
            XamlRoot = xamlRoot
        };

        using var cts = new CancellationTokenSource();
        var running = false;

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            if (running) return;
            running = true;
            var deferral = args.GetDeferral();
            try
            {
                dialog.IsPrimaryButtonEnabled = false;
                busyPanel.Visibility = Visibility.Visible;
                busyLabel.Text = losslessCheck.IsChecked == true
                    ? "Trimming video (lossless stream copy)..."
                    : "Trimming & re-encoding video (frame-accurate)...";

                var (outPath, err) = await vm.TrimVideoAsync(
                    videoItem,
                    startSlider.Value,
                    endSlider.Value,
                    losslessCheck.IsChecked == true,
                    cts.Token);

                if (string.IsNullOrEmpty(outPath))
                {
                    busyPanel.Visibility = Visibility.Collapsed;
                    clipSummary.Text = $"Trim failed: {err}";
                    dialog.IsPrimaryButtonEnabled = true;
                    running = false;
                    args.Cancel = true;
                }
            }
            catch (OperationCanceledException)
            {
                args.Cancel = true;
            }
            finally
            {
                deferral.Complete();
            }
        };

        dialog.CloseButtonClick += (_, _) =>
        {
            if (running) cts.Cancel();
        };

        await dialog.ShowAsync();
    }

    private static string FormatTime(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 100}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 100}";
    }
}
