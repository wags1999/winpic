using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using WinPic.App.ViewModels;
using WinPic.Core.Models;

namespace WinPic.App.Dialogs;

public static class Phase2Dialogs
{
    public static async Task ShowBatchRenameDialogAsync(
        Window owner,
        XamlRoot xamlRoot,
        MainViewModel vm,
        IReadOnlyList<MediaItem> selectedItems)
    {
        if (selectedItems.Count == 0) return;

        var patternBox = new TextBox
        {
            Header = "Pattern ({Date:yyyy-MM-dd}, {Time:HHmmss}, {Event}, {OrigName}, {Camera}, {Seq:000})",
            Text = "{Date:yyyy-MM-dd}_{Event}_{Seq:000}"
        };
        var eventBox = new TextBox
        {
            Header = "Event Name (optional)",
            PlaceholderText = "e.g. SummerTrip"
        };
        var startNumBox = new NumberBox
        {
            Header = "Start Number",
            Value = 1,
            Minimum = 0,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            Width = 140
        };

        var previewList = new ListView { Height = 240, SelectionMode = ListViewSelectionMode.None };
        var conflictSummary = new TextBlock { FontSize = 12, Opacity = 0.85 };
        IReadOnlyList<RenamePreviewItem> currentPlan = [];

        void RefreshPreview()
        {
            var start = double.IsNaN(startNumBox.Value) ? 1 : (int)startNumBox.Value;
            currentPlan = vm.RenameService.BuildPreview(selectedItems, patternBox.Text, eventBox.Text, start);
            previewList.ItemsSource = currentPlan.Select(p =>
                p.HasConflict
                    ? $"[CONFLICT] {p.OriginalName}  →  {p.NewName}"
                    : $"{p.OriginalName}  →  {p.NewName}").ToList();
            var conflicts = currentPlan.Count(p => p.HasConflict);
            conflictSummary.Text = conflicts > 0
                ? $"{conflicts} naming conflict(s) detected (conflicting items will be skipped)."
                : $"Ready to rename {currentPlan.Count} item(s). Companion .xmp sidecars and catalog tags will be preserved.";
        }

        patternBox.TextChanged += (_, _) => RefreshPreview();
        eventBox.TextChanged += (_, _) => RefreshPreview();
        startNumBox.ValueChanged += (_, _) => RefreshPreview();
        RefreshPreview();

        var panel = new StackPanel { Spacing = 10, MinWidth = 540 };
        panel.Children.Add(patternBox);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        eventBox.Width = 360;
        row.Children.Add(eventBox);
        row.Children.Add(startNumBox);
        panel.Children.Add(row);
        panel.Children.Add(new TextBlock { Text = "Preview", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        panel.Children.Add(previewList);
        panel.Children.Add(conflictSummary);

        var dialog = new ContentDialog
        {
            Title = $"Batch Rename ({selectedItems.Count} selected)",
            Content = panel,
            PrimaryButtonText = "Rename Files",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            var result = await vm.RenameService.ExecuteRenameAsync(currentPlan);
            await vm.AfterBatchRenameOrImportAsync();
            vm.StatusText = $"Batch rename complete: {result.RenamedCount} renamed, {result.SkippedCount} skipped, {result.ErrorCount} errors.";
        }
    }

    public static async Task ShowAdjustDateDialogAsync(
        XamlRoot xamlRoot,
        MainViewModel vm,
        int selectedCount)
    {
        if (selectedCount == 0) return;

        var modeRadio = new RadioButtons { Header = "Adjustment Mode", SelectedIndex = 0 };
        modeRadio.Items.Add("Shift by relative offset (fix wrong camera clock / timezone)");
        modeRadio.Items.Add("Set fixed date and time");

        var daysBox = new NumberBox { Header = "Days", Value = 0, Minimum = -3650, Maximum = 3650, Width = 110, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        var hoursBox = new NumberBox { Header = "Hours", Value = 0, Minimum = -24, Maximum = 24, Width = 110, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        var minsBox = new NumberBox { Header = "Minutes", Value = 0, Minimum = -60, Maximum = 60, Width = 110, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        var offsetPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        offsetPanel.Children.Add(daysBox);
        offsetPanel.Children.Add(hoursBox);
        offsetPanel.Children.Add(minsBox);

        var datePicker = new DatePicker { Header = "New Date", SelectedDate = DateTimeOffset.Now };
        var timePicker = new TimePicker { Header = "New Time", SelectedTime = DateTime.Now.TimeOfDay };
        var fixedPanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        fixedPanel.Children.Add(datePicker);
        fixedPanel.Children.Add(timePicker);

        modeRadio.SelectionChanged += (_, _) =>
        {
            var isFixed = modeRadio.SelectedIndex == 1;
            offsetPanel.Visibility = isFixed ? Visibility.Collapsed : Visibility.Visible;
            fixedPanel.Visibility = isFixed ? Visibility.Visible : Visibility.Collapsed;
        };

        var root = new StackPanel { Spacing = 12, MinWidth = 420 };
        root.Children.Add(modeRadio);
        root.Children.Add(offsetPanel);
        root.Children.Add(fixedPanel);
        root.Children.Add(new TextBlock
        {
            Text = "Updated timestamps are saved in the catalog and queued for EXIF/XMP metadata sync.",
            FontSize = 12,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap
        });

        var dialog = new ContentDialog
        {
            Title = $"Adjust Date Taken ({selectedCount} item{(selectedCount == 1 ? "" : "s")})",
            Content = root,
            PrimaryButtonText = "Apply",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            if (modeRadio.SelectedIndex == 0)
            {
                var d = double.IsNaN(daysBox.Value) ? 0 : (int)daysBox.Value;
                var h = double.IsNaN(hoursBox.Value) ? 0 : (int)hoursBox.Value;
                var m = double.IsNaN(minsBox.Value) ? 0 : (int)minsBox.Value;
                var offset = new TimeSpan(d, h, m, 0);
                if (offset != TimeSpan.Zero)
                {
                    await vm.AdjustSelectedDateTakenAsync(offset, null);
                    vm.StatusText = $"Shifted Date Taken by {d}d {h}h {m}m across {selectedCount} item(s).";
                }
            }
            else if (datePicker.SelectedDate.HasValue)
            {
                var date = datePicker.SelectedDate.Value.Date;
                var time = timePicker.SelectedTime ?? TimeSpan.Zero;
                var fixedLocal = new DateTimeOffset(date + time, DateTimeOffset.Now.Offset);
                await vm.AdjustSelectedDateTakenAsync(null, fixedLocal.ToUniversalTime());
                vm.StatusText = $"Updated Date Taken to {fixedLocal:yyyy-MM-dd HH:mm} across {selectedCount} item(s).";
            }
        }
    }

    public static async Task ShowSettingsDialogAsync(XamlRoot xamlRoot, MainViewModel vm)
    {
        var current = vm.SettingsService.Current;

        var policyCombo = new ComboBox { Header = "Metadata Write Policy", HorizontalAlignment = HorizontalAlignment.Stretch };
        policyCombo.Items.Add("Embedded in JPEG/HEIC/MP4 + .xmp Sidecars for RAW (Recommended)");
        policyCombo.Items.Add("Non-invasive .xmp Sidecar Files Only (Never Modify Media Bytes)");
        policyCombo.Items.Add("Catalog Only (SQLite Only — Manual Sync)");
        policyCombo.SelectedIndex = (int)current.MetadataWritePolicy;

        var preserveModCheck = new CheckBox
        {
            Content = "Preserve original file Modified Date when embedding metadata",
            IsChecked = current.PreserveFileModifiedTime
        };

        var themeCombo = new ComboBox { Header = "Default Slideshow Theme", HorizontalAlignment = HorizontalAlignment.Stretch };
        themeCombo.Items.Add("Plain (Instant Cut)");
        themeCombo.Items.Add("Crossfade");
        themeCombo.Items.Add("Pan & Zoom (Ken Burns)");
        themeCombo.SelectedIndex = (int)current.SlideshowTheme;

        var intervalBox = new NumberBox
        {
            Header = "Default Slideshow Interval (seconds)",
            Value = current.SlideshowIntervalSeconds,
            Minimum = 2,
            Maximum = 60,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
        };

        var shuffleCheck = new CheckBox { Content = "Shuffle slideshow order by default", IsChecked = current.SlideshowShuffle };
        var loopCheck = new CheckBox { Content = "Loop slideshow continuously", IsChecked = current.SlideshowLoop };

        var panel = new StackPanel { Spacing = 12, MinWidth = 460 };
        panel.Children.Add(policyCombo);
        panel.Children.Add(preserveModCheck);
        panel.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Microsoft.UI.Colors.Gray) { Opacity = 0.25 } });
        panel.Children.Add(themeCombo);
        panel.Children.Add(intervalBox);
        panel.Children.Add(shuffleCheck);
        panel.Children.Add(loopCheck);

        var dialog = new ContentDialog
        {
            Title = "WinPic Settings",
            Content = panel,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            var updated = new AppSettings
            {
                MetadataWritePolicy = (MetadataWritePolicy)Math.Clamp(policyCombo.SelectedIndex, 0, 2),
                PreserveFileModifiedTime = preserveModCheck.IsChecked ?? true,
                SlideshowTheme = (SlideshowTheme)Math.Clamp(themeCombo.SelectedIndex, 0, 2),
                SlideshowIntervalSeconds = double.IsNaN(intervalBox.Value) ? 5 : Math.Clamp((int)intervalBox.Value, 2, 60),
                SlideshowShuffle = shuffleCheck.IsChecked ?? false,
                SlideshowLoop = loopCheck.IsChecked ?? true
            };
            await vm.SettingsService.SaveAsync(updated);
            vm.StatusText = "Settings saved.";
        }
    }

    public static async Task ShowImportWizardAsync(Window owner, XamlRoot xamlRoot, MainViewModel vm)
    {
        var connectedDevices = vm.ImportService.GetConnectedPortableDevices();

        var sourceModeCombo = new ComboBox
        {
            Header = "Import From",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        sourceModeCombo.Items.Add("Connected Device (iPhone / Android / USB Camera)");
        sourceModeCombo.Items.Add("Folder / SD Card (Drive Letter)");

        var deviceCombo = new ComboBox
        {
            PlaceholderText = "No USB phone or camera detected",
            Width = 350
        };
        var refreshDevicesBtn = new Button { Content = "Refresh" };
        var scanDeviceBtn = new Button { Content = "Scan Device" };

        var sourceBox = new TextBox { PlaceholderText = "Select SD card or folder...", Width = 350 };
        var browseSourceBtn = new Button { Content = "Browse..." };
        var scanFolderBtn = new Button { Content = "Scan Folder" };

        var deviceRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        deviceRow.Children.Add(deviceCombo);
        deviceRow.Children.Add(refreshDevicesBtn);
        deviceRow.Children.Add(scanDeviceBtn);

        var folderRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        folderRow.Children.Add(sourceBox);
        folderRow.Children.Add(browseSourceBtn);
        folderRow.Children.Add(scanFolderBtn);

        var deviceTipText = new TextBlock
        {
            Text = "Tip: Unlock your iPhone and tap 'Trust This Computer' if it doesn't appear, then click Refresh.",
            FontSize = 11,
            Opacity = 0.65,
            TextWrapping = TextWrapping.Wrap
        };

        void PopulateDevices()
        {
            connectedDevices = vm.ImportService.GetConnectedPortableDevices();
            deviceCombo.Items.Clear();
            foreach (var d in connectedDevices)
            {
                deviceCombo.Items.Add(d.DisplayName);
            }
            if (connectedDevices.Count > 0)
            {
                deviceCombo.SelectedIndex = 0;
                deviceTipText.Visibility = Visibility.Collapsed;
            }
            else
            {
                deviceTipText.Visibility = Visibility.Visible;
            }
        }

        PopulateDevices();

        // Auto-select Connected Device tab if an iPhone/camera is plugged in; otherwise Folder/SD Card
        sourceModeCombo.SelectedIndex = connectedDevices.Count > 0 ? 0 : 1;

        void UpdateSourceModeVisibility()
        {
            var isDevice = sourceModeCombo.SelectedIndex == 0;
            deviceRow.Visibility = isDevice ? Visibility.Visible : Visibility.Collapsed;
            deviceTipText.Visibility = isDevice && connectedDevices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            folderRow.Visibility = isDevice ? Visibility.Collapsed : Visibility.Visible;
        }
        sourceModeCombo.SelectionChanged += (_, _) => UpdateSourceModeVisibility();
        UpdateSourceModeVisibility();

        var destBox = new TextBox
        {
            Text = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Width = 380
        };
        var gapBox = new NumberBox
        {
            Header = "Group Gap (hrs)",
            Value = 2,
            Minimum = 1,
            Maximum = 48,
            Width = 130,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
        };
        var skipDupsCheck = new CheckBox { Content = "Skip duplicates already in library", IsChecked = true };
        var useRenameCheck = new CheckBox { Content = "Rename imported files using pattern:", IsChecked = false };
        var renamePatternBox = new TextBox { Text = "{Date:yyyy-MM-dd}_{Event}_{Seq:000}", IsEnabled = false };
        useRenameCheck.Checked += (_, _) => renamePatternBox.IsEnabled = true;
        useRenameCheck.Unchecked += (_, _) => renamePatternBox.IsEnabled = false;

        var tagsBox = new TextBox
        {
            Header = "Apply Initial Tags (comma-separated, supports hierarchy like Travel/Hawaii)",
            PlaceholderText = "e.g. Vacation/2026, Family"
        };

        var statusLabel = new TextBlock
        {
            Text = connectedDevices.Count > 0
                ? $"Detected {connectedDevices[0].DisplayName}. Click 'Scan Device' to group photos & videos."
                : "Choose a connected USB device or folder/SD card, then click Scan.",
            FontSize = 12,
            Opacity = 0.85,
            TextWrapping = TextWrapping.Wrap
        };
        var sessionsPanel = new StackPanel { Spacing = 6 };
        var sessionsScroll = new ScrollViewer { Height = 155, Content = sessionsPanel };
        var progressBar = new ProgressBar { Visibility = Visibility.Collapsed, Minimum = 0, Maximum = 100 };

        IReadOnlyList<ImportSessionGroup> discoveredSessions = [];

        async Task<string?> PickFolderAsync()
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(owner));
            var picked = await picker.PickSingleFolderAsync();
            return picked?.Path;
        }

        void RenderDiscoveredSessions(IReadOnlyList<ImportSessionGroup> sessions)
        {
            sessionsPanel.Children.Clear();
            discoveredSessions = sessions;
            if (sessions.Count == 0)
            {
                statusLabel.Text = "No supported photos or videos found. (If using an iPhone, ensure it is unlocked and trusted.)";
                return;
            }

            var totalFiles = sessions.Sum(s => s.Files.Count);
            var totalNew = sessions.Sum(s => s.NewFileCount);
            statusLabel.Text = $"Found {totalFiles:N0} items across {sessions.Count} event group(s) ({totalNew:N0} new).";

            foreach (var session in sessions)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                var cb = new CheckBox { IsChecked = session.IsSelected, MinWidth = 28 };
                cb.Checked += (_, _) => session.IsSelected = true;
                cb.Unchecked += (_, _) => session.IsSelected = false;

                var folderNameBox = new TextBox { Text = session.SuggestedFolderName, Width = 220 };
                folderNameBox.TextChanged += (_, _) => session.SuggestedFolderName = folderNameBox.Text;

                var info = new TextBlock
                {
                    Text = $"{session.NewFileCount} new" + (session.DuplicateCount > 0 ? $" ({session.DuplicateCount} dupes)" : ""),
                    VerticalAlignment = VerticalAlignment.Center,
                    Opacity = 0.75,
                    FontSize = 12
                };

                row.Children.Add(cb);
                row.Children.Add(folderNameBox);
                row.Children.Add(info);
                sessionsPanel.Children.Add(row);
            }
        }

        refreshDevicesBtn.Click += (_, _) =>
        {
            PopulateDevices();
            UpdateSourceModeVisibility();
            statusLabel.Text = connectedDevices.Count > 0
                ? $"Found {connectedDevices.Count} connected device(s)."
                : "No USB phones or cameras detected. Unlock device and tap 'Trust', then click Refresh.";
        };

        scanDeviceBtn.Click += async (_, _) =>
        {
            if (deviceCombo.SelectedIndex < 0 || deviceCombo.SelectedIndex >= connectedDevices.Count)
            {
                statusLabel.Text = "Please connect and select a USB device first.";
                return;
            }

            var device = connectedDevices[deviceCombo.SelectedIndex];
            scanDeviceBtn.IsEnabled = false;
            statusLabel.Text = $"Scanning {device.DisplayName} via USB (MTP/WPD)...";
            sessionsPanel.Children.Clear();

            try
            {
                var gap = double.IsNaN(gapBox.Value) ? 2 : (int)gapBox.Value;
                var scanProgress = new Progress<string>(msg => statusLabel.Text = $"{device.DisplayName}: {msg}");
                var sessions = await vm.ImportService.DiscoverDeviceSessionsAsync(device.DeviceId, gap, scanProgress);
                RenderDiscoveredSessions(sessions);
            }
            catch (Exception ex)
            {
                statusLabel.Text = $"Unable to read {device.DisplayName}: {ex.Message} (Ensure device is unlocked.)";
            }
            finally
            {
                scanDeviceBtn.IsEnabled = true;
            }
        };

        browseSourceBtn.Click += async (_, _) =>
        {
            var path = await PickFolderAsync();
            if (!string.IsNullOrEmpty(path)) sourceBox.Text = path;
        };

        var browseDestBtn = new Button { Content = "Browse..." };
        browseDestBtn.Click += async (_, _) =>
        {
            var path = await PickFolderAsync();
            if (!string.IsNullOrEmpty(path)) destBox.Text = path;
        };

        scanFolderBtn.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(sourceBox.Text) || !Directory.Exists(sourceBox.Text))
            {
                statusLabel.Text = "Please choose a valid existing source folder.";
                return;
            }

            scanFolderBtn.IsEnabled = false;
            statusLabel.Text = "Scanning source media and grouping into time-gap sessions...";
            sessionsPanel.Children.Clear();

            try
            {
                var gap = double.IsNaN(gapBox.Value) ? 2 : (int)gapBox.Value;
                var sessions = await vm.ImportService.DiscoverSessionsAsync(sourceBox.Text, gap);
                RenderDiscoveredSessions(sessions);
            }
            catch (Exception ex)
            {
                statusLabel.Text = $"Scan failed: {ex.Message}";
            }
            finally
            {
                scanFolderBtn.IsEnabled = true;
            }
        };

        var dstRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        dstRow.Children.Add(destBox);
        dstRow.Children.Add(browseDestBtn);

        var root = new StackPanel { Spacing = 8, MinWidth = 560 };
        root.Children.Add(sourceModeCombo);
        root.Children.Add(deviceRow);
        root.Children.Add(deviceTipText);
        root.Children.Add(folderRow);
        root.Children.Add(new TextBlock { Text = "Destination Root Folder", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        root.Children.Add(dstRow);
        root.Children.Add(gapBox);
        root.Children.Add(statusLabel);
        root.Children.Add(sessionsScroll);
        root.Children.Add(skipDupsCheck);
        root.Children.Add(useRenameCheck);
        root.Children.Add(renamePatternBox);
        root.Children.Add(tagsBox);
        root.Children.Add(progressBar);

        var dialog = new ContentDialog
        {
            Title = "Import Photos & Videos",
            Content = root,
            PrimaryButtonText = "Import Selected",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot
        };

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            if (discoveredSessions.Count == 0 || !discoveredSessions.Any(s => s.IsSelected))
            {
                args.Cancel = true;
                statusLabel.Text = "Scan a connected device or folder and select at least one session to import.";
                return;
            }

            var deferral = args.GetDeferral();
            try
            {
                progressBar.Visibility = Visibility.Visible;
                var initialTags = tagsBox.Text
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                var options = new ImportOptions
                {
                    SourceFolder = sourceModeCombo.SelectedIndex == 0
                        ? (deviceCombo.SelectedIndex >= 0 && deviceCombo.SelectedIndex < connectedDevices.Count ? connectedDevices[deviceCombo.SelectedIndex].DeviceId : string.Empty)
                        : sourceBox.Text,
                    DestinationRoot = destBox.Text,
                    SessionGapHours = double.IsNaN(gapBox.Value) ? 2 : (int)gapBox.Value,
                    SkipDuplicates = skipDupsCheck.IsChecked ?? true,
                    UseRenamePattern = useRenameCheck.IsChecked ?? false,
                    RenamePattern = renamePatternBox.Text,
                    InitialTags = initialTags
                };

                var progress = new Progress<ImportProgress>(p =>
                {
                    progressBar.Value = p.Total > 0 ? (double)p.Completed * 100.0 / p.Total : 0;
                    statusLabel.Text = $"Importing {p.Completed}/{p.Total}: {p.CurrentFile}";
                });

                var result = await vm.ImportService.ExecuteImportAsync(discoveredSessions, options, progress);
                await vm.AfterBatchRenameOrImportAsync();
                vm.StatusText = $"Import finished: {result.ImportedCount} imported, {result.SkippedDuplicates} skipped, {result.ErrorCount} errors.";
            }
            catch (Exception ex)
            {
                args.Cancel = true;
                statusLabel.Text = $"Import error: {ex.Message}";
            }
            finally
            {
                deferral.Complete();
            }
        };

        await dialog.ShowAsync();
    }
}
