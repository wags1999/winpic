using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using WinPic.App.ViewModels;
using WinPic.Core.Models;

namespace WinPic.App.Dialogs;

public static class Phase4Dialogs
{
    private sealed class CursorAwareGrid : Grid
    {
        public void SetWaitCursor(bool isWaiting)
        {
            ProtectedCursor = isWaiting
                ? InputSystemCursor.Create(InputSystemCursorShape.Wait)
                : null;
        }
    }

    private static async Task<WriteableBitmap> BufferToWriteableBitmapAsync(DecodedImageBuffer buffer)
    {
        var wb = new WriteableBitmap(buffer.Width, buffer.Height);
        using var stream = wb.PixelBuffer.AsStream();
        await stream.WriteAsync(buffer.BgraPixels);
        wb.Invalidate();
        return wb;
    }

    private static async Task<BitmapImage?> BytesToBitmapImageAsync(byte[]? bytes)
    {
        if (bytes is not { Length: > 0 }) return null;
        try
        {
            using var ras = new InMemoryRandomAccessStream();
            await ras.WriteAsync(bytes.AsBuffer());
            ras.Seek(0);
            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(ras);
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static ContentDialog ConfigureWideDialog(ContentDialog dialog, double maxWidth = 940)
    {
        dialog.Resources["ContentDialogMaxWidth"] = maxWidth;
        dialog.Resources["ContentDialogMaxHeight"] = 860.0;
        dialog.MaxWidth = maxWidth;
        return dialog;
    }

    private static void AttachFaceTooltip(FrameworkElement target, string? mediaFilePath, long dateTakenUtcTicks = 0, float? confidence = null)
    {
        if (string.IsNullOrWhiteSpace(mediaFilePath)) return;

        var lines = new List<string>(2) { mediaFilePath };
        var metaParts = new List<string>(2);
        if (dateTakenUtcTicks > 0)
        {
            try
            {
                var dt = new DateTime(dateTakenUtcTicks, DateTimeKind.Utc).ToLocalTime();
                metaParts.Add($"Taken: {dt:yyyy-MM-dd h:mm tt}");
            }
            catch { }
        }
        if (confidence.HasValue && confidence.Value > 0f)
        {
            metaParts.Add($"Match: {confidence.Value:P0}");
        }
        if (metaParts.Count > 0)
        {
            lines.Add(string.Join("  ·  ", metaParts));
        }

        ToolTipService.SetToolTip(target, string.Join(Environment.NewLine, lines));
    }

    private static bool TryParseBirthDateInput(string input, out long? utcTicks)
    {
        utcTicks = null;
        var trimmed = input?.Trim() ?? string.Empty;
        if (trimmed.Length == 0) return true;

        if (trimmed.Length == 4 && int.TryParse(trimmed, out var year) && year >= 1850 && year <= 2150)
        {
            utcTicks = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
            return true;
        }

        if (DateTime.TryParse(trimmed, out var parsed) && parsed.Year >= 1850 && parsed.Year <= 2150)
        {
            utcTicks = new DateTime(parsed.Year, parsed.Month, parsed.Day, 0, 0, 0, DateTimeKind.Utc).Ticks;
            return true;
        }

        return false;
    }

    private static string FormatShortDate(long utcTicks)
    {
        if (utcTicks <= 0) return string.Empty;
        try
        {
            return new DateTime(utcTicks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd");
        }
        catch
        {
            return string.Empty;
        }
    }

    // ─── 1. PEOPLE HUB (ONNX Face Detection, Clustering, Naming, Merging & Filtering) ───

    public static async Task ShowPeopleHubOverlayAsync(
        Grid hostContainer,
        MainViewModel vm,
        Action<string> onFilterByPerson)
    {
        var statusText = new TextBlock
        {
            Text = vm.PeopleService.IsFaceAiReady
                ? "Local ONNX Face AI ready (DirectML / CPU). Scan photos to detect & cluster faces 100% offline."
                : "Face AI models not yet downloaded. Open Organize → Settings → Smart Import AI to download Face Recognition models (~18 MB), or tag faces manually in Single-Photo Viewer.",
            FontSize = 12,
            Opacity = 0.85,
            TextWrapping = TextWrapping.Wrap
        };

        var scanProgress = new ProgressBar { Minimum = 0, Maximum = 100, Value = 0, Visibility = Visibility.Collapsed };
        var scanBtn = new Button
        {
            Content = "Scan New Photos for Faces",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            IsEnabled = vm.PeopleService.IsFaceAiReady
        };
        ToolTipService.SetToolTip(
            scanBtn,
            "Scans only photos that have not been scanned for faces yet.\nExisting people, confirmed tags, and ignored faces are untouched.");

        var rescanBtn = new Button
        {
            Content = "Re-scan All Photos",
            IsEnabled = vm.PeopleService.IsFaceAiReady
        };
        ToolTipService.SetToolTip(
            rescanBtn,
            "Safe full-library face re-scan:\n" +
            "• Kept: All confirmed people, confirmed face tags, and People/... photo tags remain intact (your photo files are not modified).\n" +
            "• Refreshed: Unconfirmed face groups and previously ignored faces are re-detected and re-matched against your latest Named People.\n" +
            "• Tip: Use 'Scan New Photos for Faces' for newly added photos; use this if you want to bring back ignored faces or refresh suggestions after confirming more people.");
        var stopScanBtn = new Button
        {
            Content = "Stop",
            Visibility = Visibility.Collapsed
        };

        var namedPeoplePanel = new StackPanel { Spacing = 8 };
        var clustersPanel = new StackPanel { Spacing = 8 };
        var avatarCache = new Dictionary<string, BitmapImage>(StringComparer.OrdinalIgnoreCase);
        using var avatarDecodeGate = new SemaphoreSlim(6, 6);
        IReadOnlyList<PersonSummary> cachedPeople = Array.Empty<PersonSummary>();
        var clustersDirty = true;
        var clustersLoadedOnce = false;
        var closeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void CloseOverlay()
        {
            closeTcs.TrySetResult();
        }

        void LoadFaceAvatar(Image targetImg, string? path, float rx, float ry, float rw, float rh, int sizePx, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(path) || rw <= 0.01f) return;
            var cacheKey = $"{path}|{rx:F3}|{ry:F3}|{rw:F3}|{rh:F3}|{sizePx}";
            if (avatarCache.TryGetValue(cacheKey, out var cached))
            {
                targetImg.Source = cached;
                return;
            }

            _ = Task.Run(async () =>
            {
                if (ct.IsCancellationRequested) return;
                var acquired = false;
                try
                {
                    await avatarDecodeGate.WaitAsync(ct).ConfigureAwait(false);
                    acquired = true;
                    if (ct.IsCancellationRequested) return;
                    var bytes = await vm.PeopleService.CropFaceThumbnailJpegAsync(path, rx, ry, rw, rh, sizePx, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested || bytes is not { Length: > 0 }) return;
                    targetImg.DispatcherQueue.TryEnqueue(async () =>
                    {
                        if (ct.IsCancellationRequested) return;
                        var bmp = await BytesToBitmapImageAsync(bytes);
                        if (bmp is not null)
                        {
                            avatarCache[cacheKey] = bmp;
                            if (!ct.IsCancellationRequested)
                            {
                                targetImg.Source = bmp;
                            }
                        }
                    });
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                finally
                {
                    if (acquired)
                    {
                        try { avatarDecodeGate.Release(); } catch (ObjectDisposedException) { }
                    }
                }
            }, ct);
        }

        // ─── Interactive Review Faces View (Full-Window Responsive Workspace) ───
        var mainHubView = new Grid { RowSpacing = 10 };
        mainHubView.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Status
        mainHubView.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Scan buttons
        mainHubView.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Progress bar
        mainHubView.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Pivot fills remaining space

        var reviewView = new Grid { RowSpacing = 8, Visibility = Visibility.Collapsed };
        reviewView.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Header
        reviewView.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Filter + Sort
        reviewView.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Select + Pagination
        reviewView.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Face Grid fills remaining space!
        reviewView.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Action Bar

        var reviewBackBtn = new Button { Content = "← Back to People Hub", FontSize = 12 };
        var reviewTitleText = new TextBlock { FontWeight = FontWeights.SemiBold, FontSize = 15, VerticalAlignment = VerticalAlignment.Center };
        var reviewSubtitleText = new TextBlock { FontSize = 11, Opacity = 0.75, VerticalAlignment = VerticalAlignment.Center };

        var reviewHeaderGrid = new Grid { ColumnSpacing = 12 };
        reviewHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        reviewHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(reviewBackBtn, 0);
        reviewHeaderGrid.Children.Add(reviewBackBtn);
        var reviewTitleStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        reviewTitleStack.Children.Add(reviewTitleText);
        reviewTitleStack.Children.Add(reviewSubtitleText);
        Grid.SetColumn(reviewTitleStack, 1);
        reviewHeaderGrid.Children.Add(reviewTitleStack);
        Grid.SetRow(reviewHeaderGrid, 0);
        reviewView.Children.Add(reviewHeaderGrid);

        var reviewFilterBox = new TextBox
        {
            PlaceholderText = "Filter by folder, path, filename, or year (e.g. 2025 or Baby)...",
            FontSize = 12
        };
        var reviewSortCombo = new ComboBox { Width = 225, FontSize = 12 };
        reviewSortCombo.Items.Add("Date Taken (Newest First)");
        reviewSortCombo.Items.Add("Date Taken (Oldest First)");
        reviewSortCombo.Items.Add("Confidence (Highest First)");
        reviewSortCombo.Items.Add("Confidence (Lowest First)");
        reviewSortCombo.Items.Add("Folder / Path (A → Z)");
        reviewSortCombo.Items.Add("Folder / Path (Z → A)");
        reviewSortCombo.SelectedIndex = 0;

        var reviewFilterRow = new Grid { ColumnSpacing = 10 };
        reviewFilterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        reviewFilterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(reviewFilterBox, 0);
        Grid.SetColumn(reviewSortCombo, 1);
        reviewFilterRow.Children.Add(reviewFilterBox);
        reviewFilterRow.Children.Add(reviewSortCombo);
        Grid.SetRow(reviewFilterRow, 1);
        reviewView.Children.Add(reviewFilterRow);

        var selectPageBtn = new Button { Content = "Select Page", FontSize = 11, Padding = new Thickness(8, 4, 8, 4) };
        var selectNoneBtn = new Button { Content = "Select None", FontSize = 11, Padding = new Thickness(8, 4, 8, 4) };
        var invertPageBtn = new Button { Content = "Invert Page", FontSize = 11, Padding = new Thickness(8, 4, 8, 4) };
        var prevPageBtn = new Button { Content = "◀ Prev", FontSize = 11, Padding = new Thickness(8, 4, 8, 4) };
        var nextPageBtn = new Button { Content = "Next ▶", FontSize = 11, Padding = new Thickness(8, 4, 8, 4) };
        var pageInfoText = new TextBlock { FontSize = 11, Opacity = 0.8, VerticalAlignment = VerticalAlignment.Center };

        var reviewSelectRow = new Grid { ColumnSpacing = 8 };
        reviewSelectRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        reviewSelectRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        reviewSelectRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var selBtnsPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        selBtnsPanel.Children.Add(selectPageBtn);
        selBtnsPanel.Children.Add(selectNoneBtn);
        selBtnsPanel.Children.Add(invertPageBtn);
        Grid.SetColumn(selBtnsPanel, 0);
        reviewSelectRow.Children.Add(selBtnsPanel);

        pageInfoText.HorizontalAlignment = HorizontalAlignment.Center;
        Grid.SetColumn(pageInfoText, 1);
        reviewSelectRow.Children.Add(pageInfoText);

        var pageSizeCombo = new ComboBox { Width = 106, FontSize = 11 };
        pageSizeCombo.Items.Add("60 / page");
        pageSizeCombo.Items.Add("120 / page");
        pageSizeCombo.Items.Add("240 / page");
        pageSizeCombo.SelectedIndex = 1; // Default 120 / page for full-window grid

        var pageNavPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        pageNavPanel.Children.Add(pageSizeCombo);
        pageNavPanel.Children.Add(prevPageBtn);
        pageNavPanel.Children.Add(nextPageBtn);
        Grid.SetColumn(pageNavPanel, 2);
        reviewSelectRow.Children.Add(pageNavPanel);
        Grid.SetRow(reviewSelectRow, 2);
        reviewView.Children.Add(reviewSelectRow);

        var reviewGridPanel = new StackPanel { Spacing = 8 };
        var reviewScrollViewer = new ScrollViewer
        {
            Content = reviewGridPanel,
            Padding = new Thickness(2, 4, 12, 8),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            IsTabStop = true,
            UseSystemFocusVisuals = false
        };
        Grid.SetRow(reviewScrollViewer, 3);
        reviewView.Children.Add(reviewScrollViewer);

        var confirmSelectedBtn = new Button
        {
            Content = "Confirm Selected",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            FontSize = 12,
            IsEnabled = false
        };

        // Click-only DropDownButton + Flyout for assigning selected faces to another person (never pops up on tab focus!)
        var assignDropBtn = new DropDownButton
        {
            Content = "Assign to...",
            FontSize = 12,
            IsEnabled = false
        };
        var assignFlyout = new Flyout();
        var assignFlyoutRoot = new StackPanel { Spacing = 8, Width = 250 };
        var assignPeopleListPanel = new StackPanel { Spacing = 4 };
        var assignPeopleScroll = new ScrollViewer
        {
            Content = assignPeopleListPanel,
            MaxHeight = 220,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        var assignNewPersonBox = new TextBox
        {
            PlaceholderText = "Or type a new person name...",
            FontSize = 12
        };
        var assignNewPersonBtn = new Button
        {
            Content = "Create & Assign",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        assignFlyoutRoot.Children.Add(new TextBlock
        {
            Text = "Assign selected faces to:",
            FontWeight = FontWeights.SemiBold,
            FontSize = 12
        });
        assignFlyoutRoot.Children.Add(assignPeopleScroll);
        assignFlyoutRoot.Children.Add(new Border
        {
            Height = 1,
            Background = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            Margin = new Thickness(0, 2, 0, 2)
        });
        assignFlyoutRoot.Children.Add(assignNewPersonBox);
        assignFlyoutRoot.Children.Add(assignNewPersonBtn);
        assignFlyout.Content = assignFlyoutRoot;
        assignDropBtn.Flyout = assignFlyout;

        var clearSelectedBtn = new Button
        {
            Content = "Clear Selected",
            FontSize = 12,
            IsEnabled = false
        };
        ToolTipService.SetToolTip(clearSelectedBtn, "Remove this person suggestion from selected faces (keeps them as unconfirmed)");

        var deleteSelectedBtn = new Button
        {
            Content = "Remove Face",
            FontSize = 12,
            IsEnabled = false
        };
        ToolTipService.SetToolTip(deleteSelectedBtn, "Delete false-positive face detection(s) from the catalog");

        var bulkMoreBtn = new DropDownButton { Content = "Bulk Actions", FontSize = 12 };
        var bulkMoreMenu = new MenuFlyout();
        var confirmAllFilteredMi = new MenuFlyoutItem { Text = "Confirm All Matching Filter" };
        var clearAllFilteredMi = new MenuFlyoutItem { Text = "Clear All Matching Filter" };
        bulkMoreMenu.Items.Add(confirmAllFilteredMi);
        bulkMoreMenu.Items.Add(clearAllFilteredMi);
        bulkMoreBtn.Flyout = bulkMoreMenu;

        var reviewActionBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        reviewActionBar.Children.Add(confirmSelectedBtn);
        reviewActionBar.Children.Add(assignDropBtn);
        reviewActionBar.Children.Add(clearSelectedBtn);
        reviewActionBar.Children.Add(deleteSelectedBtn);
        reviewActionBar.Children.Add(bulkMoreBtn);
        Grid.SetRow(reviewActionBar, 4);
        reviewView.Children.Add(reviewActionBar);

        // State for the active Review Faces session (columns adapt dynamically to window width!)
        int reviewPageSize = 120;
        int reviewColumns = 8;
        string? reviewTargetPersonName = null;
        var reviewAllFaces = new List<FaceRegionItem>();
        var reviewFilteredFaces = new List<FaceRegionItem>();
        var reviewSelectedIds = new HashSet<int>();
        var reviewTileBorders = new Dictionary<int, (Border CardBorder, Border CheckBadge)>();
        var reviewCurrentPage = 0;
        var reviewFocusIdx = -1;
        var reviewAnchorIdx = -1;
        HashSet<int>? reviewShiftBaseSelection = null;
        var reviewMutated = false;
        var assignFlyoutOpen = false;
        CancellationTokenSource? reviewPageCts = null;
        Func<Task>? returnToPeopleHubAsync = null;

        var accentBrush = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
        var cardBgBrush = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"];
        var cardStrokeBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"];
        var focusBorderBrush = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
        var focusedCardBgBrush = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];

        assignFlyout.Opened += (_, _) => assignFlyoutOpen = true;
        assignFlyout.Closed += (_, _) =>
        {
            assignFlyoutOpen = false;
            if (reviewView.Visibility == Visibility.Visible)
            {
                reviewScrollViewer.Focus(FocusState.Programmatic);
            }
        };

        async Task AssignSelectedFacesToNameAsync(string targetName)
        {
            var clean = targetName.Trim();
            if (clean.Length == 0 || reviewSelectedIds.Count == 0) return;
            assignFlyout.Hide();
            var ids = reviewSelectedIds.ToArray();
            await vm.AssignFacesToPersonAsync(ids, clean);
            RemoveHandledFacesFromReview(ids);
            cachedPeople = await vm.GetPeopleSummariesAsync();
        }

        assignFlyout.Opening += (_, _) =>
        {
            assignPeopleListPanel.Children.Clear();
            assignNewPersonBox.Text = string.Empty;

            var others = cachedPeople
                .Where(p => !string.Equals(p.DisplayName, reviewTargetPersonName, StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (others.Count == 0)
            {
                assignPeopleListPanel.Children.Add(new TextBlock
                {
                    Text = "No other named people yet. Type a new name below.",
                    FontSize = 11,
                    Opacity = 0.7,
                    TextWrapping = TextWrapping.Wrap
                });
            }
            else
            {
                foreach (var p in others)
                {
                    var personName = p.DisplayName;
                    var personBtn = new Button
                    {
                        Content = $"{personName} ({p.ConfirmedCount:N0} confirmed)",
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Left,
                        FontSize = 12,
                        Padding = new Thickness(8, 5, 8, 5)
                    };
                    personBtn.Click += async (_, _) => await AssignSelectedFacesToNameAsync(personName);
                    assignPeopleListPanel.Children.Add(personBtn);
                }
            }
        };

        assignNewPersonBtn.Click += async (_, _) => await AssignSelectedFacesToNameAsync(assignNewPersonBox.Text);
        assignNewPersonBox.KeyDown += async (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                e.Handled = true;
                await AssignSelectedFacesToNameAsync(assignNewPersonBox.Text);
            }
        };

        void UpdateReviewActionButtons()
        {
            var selCount = reviewSelectedIds.Count;
            var filtCount = reviewFilteredFaces.Count;
            var hasTarget = !string.IsNullOrWhiteSpace(reviewTargetPersonName);

            confirmSelectedBtn.Visibility = hasTarget ? Visibility.Visible : Visibility.Collapsed;
            confirmSelectedBtn.Content = selCount > 0
                ? $"Confirm {selCount:N0} as {reviewTargetPersonName}"
                : $"Confirm as {reviewTargetPersonName}";
            confirmSelectedBtn.IsEnabled = hasTarget && selCount > 0;

            assignDropBtn.Content = selCount > 0 ? $"Assign to... ({selCount:N0})" : "Assign to...";
            assignDropBtn.IsEnabled = selCount > 0;

            clearSelectedBtn.Content = selCount > 0 ? $"Clear ({selCount:N0})" : "Clear";
            clearSelectedBtn.IsEnabled = selCount > 0;

            deleteSelectedBtn.Content = selCount > 0 ? $"Remove ({selCount:N0})" : "Remove";
            deleteSelectedBtn.IsEnabled = selCount > 0;

            confirmAllFilteredMi.Visibility = hasTarget ? Visibility.Visible : Visibility.Collapsed;
            confirmAllFilteredMi.Text = $"Confirm All {filtCount:N0} Matching Filter as {reviewTargetPersonName}";
            confirmAllFilteredMi.IsEnabled = hasTarget && filtCount > 0;
            clearAllFilteredMi.Text = $"Clear All {filtCount:N0} Matching Filter";
            clearAllFilteredMi.IsEnabled = filtCount > 0;

            var totalPages = Math.Max(1, (filtCount + reviewPageSize - 1) / reviewPageSize);
            var startNum = filtCount == 0 ? 0 : (reviewCurrentPage * reviewPageSize) + 1;
            var endNum = Math.Min(filtCount, (reviewCurrentPage + 1) * reviewPageSize);
            pageInfoText.Text = $"{selCount:N0} selected  ·  Page {reviewCurrentPage + 1} of {totalPages}  ({startNum:N0}–{endNum:N0} of {filtCount:N0})";
            prevPageBtn.IsEnabled = reviewCurrentPage > 0;
            nextPageBtn.IsEnabled = reviewCurrentPage + 1 < totalPages;
        }

        int ComputeReviewColumns(double availableWidth)
        {
            // Each tile is ~118px wide + 8px spacing = 126px per column
            var usable = availableWidth > 200 ? availableWidth - 18 : 960;
            return Math.Clamp((int)Math.Floor((usable + 8) / 126.0), 4, 24);
        }

        void UpdateTileVisualState(int faceId)
        {
            if (!reviewTileBorders.TryGetValue(faceId, out var pair)) return;
            var isSelected = reviewSelectedIds.Contains(faceId);
            var isFocused = reviewFocusIdx >= 0 &&
                            reviewFocusIdx < reviewFilteredFaces.Count &&
                            reviewFilteredFaces[reviewFocusIdx].FaceId == faceId;

            if (isSelected)
            {
                pair.CardBorder.BorderBrush = accentBrush;
                pair.CardBorder.BorderThickness = new Thickness(isFocused ? 3 : 2.5);
                pair.CardBorder.Background = isFocused ? focusedCardBgBrush : cardBgBrush;
            }
            else if (isFocused)
            {
                pair.CardBorder.BorderBrush = focusBorderBrush;
                pair.CardBorder.BorderThickness = new Thickness(2.5);
                pair.CardBorder.Background = focusedCardBgBrush;
            }
            else
            {
                pair.CardBorder.BorderBrush = cardStrokeBrush;
                pair.CardBorder.BorderThickness = new Thickness(1);
                pair.CardBorder.Background = cardBgBrush;
            }
            pair.CheckBadge.Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed;
        }

        void BringFocusedTileIntoView()
        {
            if (reviewFocusIdx < 0 || reviewFocusIdx >= reviewFilteredFaces.Count) return;
            var fid = reviewFilteredFaces[reviewFocusIdx].FaceId;
            if (reviewTileBorders.TryGetValue(fid, out var pair))
            {
                pair.CardBorder.StartBringIntoView();
            }
        }

        void RenderReviewPage(bool resetScroll = true, bool selectCurrentPage = false)
        {
            reviewPageCts?.Cancel();
            reviewPageCts?.Dispose();
            reviewPageCts = new CancellationTokenSource();
            var pageCt = reviewPageCts.Token;

            reviewGridPanel.Children.Clear();
            reviewTileBorders.Clear();

            var widthForCols = reviewScrollViewer.ViewportWidth > 0
                ? reviewScrollViewer.ViewportWidth
                : (reviewScrollViewer.ActualWidth > 0 ? reviewScrollViewer.ActualWidth : hostContainer.ActualWidth - 40);
            reviewColumns = ComputeReviewColumns(widthForCols);

            var totalPages = Math.Max(1, (reviewFilteredFaces.Count + reviewPageSize - 1) / reviewPageSize);
            if (reviewCurrentPage >= totalPages) reviewCurrentPage = totalPages - 1;
            if (reviewCurrentPage < 0) reviewCurrentPage = 0;

            reviewTitleText.Text = !string.IsNullOrWhiteSpace(reviewTargetPersonName)
                ? $"Review Suggested Faces for {reviewTargetPersonName} ({reviewAllFaces.Count:N0} remaining)"
                : $"Review Unconfirmed Face Cluster ({reviewAllFaces.Count:N0} remaining)";

            if (reviewFilteredFaces.Count == 0)
            {
                reviewSelectedIds.Clear();
                reviewGridPanel.Children.Add(new TextBlock
                {
                    Text = reviewAllFaces.Count == 0
                        ? "All faces in this review list have been handled!"
                        : "No faces match your current filter text.",
                    FontSize = 13,
                    Opacity = 0.75,
                    Margin = new Thickness(8, 24, 8, 8),
                    HorizontalAlignment = HorizontalAlignment.Center
                });
                UpdateReviewActionButtons();
                return;
            }

            var startIdx = reviewCurrentPage * reviewPageSize;
            var endIdx = Math.Min(reviewFilteredFaces.Count, startIdx + reviewPageSize);

            if (selectCurrentPage)
            {
                reviewSelectedIds.Clear();
                for (var i = startIdx; i < endIdx; i++)
                {
                    reviewSelectedIds.Add(reviewFilteredFaces[i].FaceId);
                }
                reviewShiftBaseSelection = null;
            }

            StackPanel? currentRow = null;
            for (var idx = startIdx; idx < endIdx; idx++)
            {
                if ((idx - startIdx) % reviewColumns == 0)
                {
                    currentRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                    reviewGridPanel.Children.Add(currentRow);
                }

                var face = reviewFilteredFaces[idx];
                var capturedIdx = idx;
                var capturedFace = face;
                var isSelected = reviewSelectedIds.Contains(face.FaceId);

                var thumbContainer = new Grid { Width = 104, Height = 104 };
                var imgClip = new Border
                {
                    Width = 104,
                    Height = 104,
                    CornerRadius = new CornerRadius(6),
                    Background = new SolidColorBrush(Colors.Black)
                };
                var img = new Image { Stretch = Stretch.UniformToFill };
                imgClip.Child = img;
                thumbContainer.Children.Add(imgClip);

                var checkBadge = new Border
                {
                    Width = 22,
                    Height = 22,
                    CornerRadius = new CornerRadius(11),
                    Background = accentBrush,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 4, 4, 0),
                    Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed,
                    Child = new TextBlock
                    {
                        Text = "✓",
                        FontSize = 12,
                        FontWeight = FontWeights.Bold,
                        Foreground = new SolidColorBrush(Colors.White),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                thumbContainer.Children.Add(checkBadge);

                var dateStr = FormatShortDate(face.DateTakenUtcTicks);
                var folderLabel = Path.GetFileName(Path.GetDirectoryName(face.MediaFilePath) ?? string.Empty);
                var captionLine = !string.IsNullOrEmpty(dateStr)
                    ? $"{dateStr} · {face.Confidence:P0}"
                    : $"{face.Confidence:P0}";

                var tileContent = new StackPanel { Spacing = 3, Width = 104 };
                tileContent.Children.Add(thumbContainer);
                tileContent.Children.Add(new TextBlock
                {
                    Text = captionLine,
                    FontSize = 10,
                    Opacity = 0.85,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                tileContent.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrEmpty(folderLabel) ? Path.GetFileName(face.MediaFilePath) : folderLabel,
                    FontSize = 10,
                    Opacity = 0.62,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });

                var tileCard = new Border
                {
                    Background = cardBgBrush,
                    BorderBrush = cardStrokeBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(5),
                    Child = tileContent
                };
                AttachFaceTooltip(tileCard, face.MediaFilePath, face.DateTakenUtcTicks, face.Confidence);

                tileCard.PointerPressed += (_, _) =>
                {
                    reviewScrollViewer.Focus(FocusState.Programmatic);
                    var prevFocusId = reviewFocusIdx >= 0 && reviewFocusIdx < reviewFilteredFaces.Count
                        ? reviewFilteredFaces[reviewFocusIdx].FaceId
                        : -1;

                    var shiftDown = Microsoft.UI.Input.InputKeyboardSource
                        .GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift)
                        .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

                    if (shiftDown && reviewAnchorIdx >= 0 && reviewAnchorIdx < reviewFilteredFaces.Count)
                    {
                        var lo = Math.Min(reviewAnchorIdx, capturedIdx);
                        var hi = Math.Max(reviewAnchorIdx, capturedIdx);
                        var selectTarget = !reviewSelectedIds.Contains(capturedFace.FaceId);
                        for (var r = lo; r <= hi; r++)
                        {
                            var rfid = reviewFilteredFaces[r].FaceId;
                            if (selectTarget) reviewSelectedIds.Add(rfid);
                            else reviewSelectedIds.Remove(rfid);
                            UpdateTileVisualState(rfid);
                        }
                        reviewShiftBaseSelection = null;
                    }
                    else
                    {
                        if (!reviewSelectedIds.Add(capturedFace.FaceId))
                        {
                            reviewSelectedIds.Remove(capturedFace.FaceId);
                        }
                        reviewAnchorIdx = capturedIdx;
                        reviewShiftBaseSelection = null;
                    }

                    reviewFocusIdx = capturedIdx;
                    if (prevFocusId >= 0) UpdateTileVisualState(prevFocusId);
                    UpdateTileVisualState(capturedFace.FaceId);
                    UpdateReviewActionButtons();
                };

                reviewTileBorders[face.FaceId] = (tileCard, checkBadge);
                UpdateTileVisualState(face.FaceId);
                LoadFaceAvatar(img, face.MediaFilePath, face.RectX, face.RectY, face.RectW, face.RectH, 128, pageCt);
                currentRow!.Children.Add(tileCard);
            }

            if (resetScroll)
            {
                reviewScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
            }
            UpdateReviewActionButtons();
        }

        reviewScrollViewer.SizeChanged += (_, args) =>
        {
            if (reviewView.Visibility != Visibility.Visible || reviewFilteredFaces.Count == 0) return;
            var nextCols = ComputeReviewColumns(args.NewSize.Width);
            if (nextCols != reviewColumns)
            {
                RenderReviewPage(resetScroll: false);
            }
        };

        void ApplyReviewFilterAndSort(bool resetPage = true)
        {
            var q = reviewFilterBox.Text.Trim();
            IEnumerable<FaceRegionItem> seq = reviewAllFaces;
            if (q.Length > 0)
            {
                seq = seq.Where(f =>
                    f.MediaFilePath.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    FormatShortDate(f.DateTakenUtcTicks).Contains(q, StringComparison.OrdinalIgnoreCase));
            }

            seq = reviewSortCombo.SelectedIndex switch
            {
                0 => seq.OrderByDescending(f => f.DateTakenUtcTicks).ThenByDescending(f => f.Confidence),
                1 => seq.OrderBy(f => f.DateTakenUtcTicks == 0 ? long.MaxValue : f.DateTakenUtcTicks).ThenByDescending(f => f.Confidence),
                2 => seq.OrderByDescending(f => f.Confidence).ThenByDescending(f => f.DateTakenUtcTicks),
                3 => seq.OrderBy(f => f.Confidence).ThenByDescending(f => f.DateTakenUtcTicks),
                4 => seq.OrderBy(f => f.MediaFilePath, StringComparer.OrdinalIgnoreCase),
                5 => seq.OrderByDescending(f => f.MediaFilePath, StringComparer.OrdinalIgnoreCase),
                _ => seq
            };

            reviewFilteredFaces = seq.ToList();
            // Keep only selections that still exist in reviewAllFaces
            var validIds = new HashSet<int>(reviewAllFaces.Select(f => f.FaceId));
            reviewSelectedIds.IntersectWith(validIds);
            reviewShiftBaseSelection = null;
            if (resetPage)
            {
                reviewCurrentPage = 0;
                reviewFocusIdx = reviewFilteredFaces.Count > 0 ? 0 : -1;
                reviewAnchorIdx = reviewFocusIdx;
            }
            else if (reviewFilteredFaces.Count == 0)
            {
                reviewFocusIdx = -1;
                reviewAnchorIdx = -1;
            }
            else
            {
                reviewFocusIdx = Math.Clamp(reviewFocusIdx, 0, reviewFilteredFaces.Count - 1);
                reviewAnchorIdx = reviewFocusIdx;
            }
            RenderReviewPage(resetScroll: true, selectCurrentPage: true);
        }

        void MoveReviewFocus(int targetIdx, bool extendSelectionWithShift)
        {
            if (reviewFilteredFaces.Count == 0) return;

            var prevIdx = reviewFocusIdx;
            var prevFaceId = prevIdx >= 0 && prevIdx < reviewFilteredFaces.Count
                ? reviewFilteredFaces[prevIdx].FaceId
                : -1;

            var nextIdx = Math.Clamp(targetIdx, 0, reviewFilteredFaces.Count - 1);

            if (extendSelectionWithShift)
            {
                if (reviewAnchorIdx < 0 || reviewAnchorIdx >= reviewFilteredFaces.Count)
                {
                    reviewAnchorIdx = prevIdx >= 0 && prevIdx < reviewFilteredFaces.Count ? prevIdx : nextIdx;
                }
                if (reviewShiftBaseSelection is null)
                {
                    // Snapshot prior selections so backing up with Shift+Arrow cleanly unselects overshoot
                    // without losing any earlier unrelated faces the user already checked!
                    reviewShiftBaseSelection = new HashSet<int>(reviewSelectedIds);
                }

                var affectedIds = new HashSet<int>(reviewSelectedIds);
                reviewSelectedIds.Clear();
                reviewSelectedIds.UnionWith(reviewShiftBaseSelection);

                var lo = Math.Min(reviewAnchorIdx, nextIdx);
                var hi = Math.Max(reviewAnchorIdx, nextIdx);
                for (var i = lo; i <= hi; i++)
                {
                    var fid = reviewFilteredFaces[i].FaceId;
                    reviewSelectedIds.Add(fid);
                    affectedIds.Add(fid);
                }

                reviewFocusIdx = nextIdx;
                var targetPage = nextIdx / reviewPageSize;
                if (targetPage != reviewCurrentPage)
                {
                    reviewCurrentPage = targetPage;
                    RenderReviewPage(resetScroll: false);
                }
                else
                {
                    if (prevFaceId >= 0) affectedIds.Add(prevFaceId);
                    affectedIds.Add(reviewFilteredFaces[nextIdx].FaceId);
                    foreach (var fid in affectedIds) UpdateTileVisualState(fid);
                    UpdateReviewActionButtons();
                }
                BringFocusedTileIntoView();
                return;
            }

            // Plain arrow navigation: move cursor without discarding existing selections
            reviewShiftBaseSelection = null;
            reviewFocusIdx = nextIdx;
            reviewAnchorIdx = nextIdx;

            var nextPage = nextIdx / reviewPageSize;
            if (nextPage != reviewCurrentPage)
            {
                reviewCurrentPage = nextPage;
                RenderReviewPage(resetScroll: false, selectCurrentPage: true);
            }
            else
            {
                if (prevFaceId >= 0) UpdateTileVisualState(prevFaceId);
                UpdateTileVisualState(reviewFilteredFaces[nextIdx].FaceId);
                UpdateReviewActionButtons();
            }
            BringFocusedTileIntoView();
        }

        void RemoveHandledFacesFromReview(IReadOnlyCollection<int> handledIds)
        {
            var set = new HashSet<int>(handledIds);
            reviewAllFaces.RemoveAll(f => set.Contains(f.FaceId));
            reviewSelectedIds.ExceptWith(set);
            reviewMutated = true;
            clustersDirty = true;

            if (reviewAllFaces.Count == 0 && returnToPeopleHubAsync is not null)
            {
                _ = returnToPeopleHubAsync();
                return;
            }

            ApplyReviewFilterAndSort(resetPage: false);
            reviewScrollViewer.Focus(FocusState.Programmatic);
        }

        void OpenReviewSession(string? targetPersonName, IReadOnlyList<FaceRegionItem> faces)
        {
            reviewTargetPersonName = targetPersonName;
            reviewAllFaces = faces.ToList();
            reviewSelectedIds.Clear();
            reviewFocusIdx = reviewAllFaces.Count > 0 ? 0 : -1;
            reviewAnchorIdx = reviewFocusIdx;
            reviewShiftBaseSelection = null;
            reviewCurrentPage = 0;
            reviewMutated = false;
            reviewFilterBox.Text = string.Empty;
            reviewSubtitleText.Text = "Click or use Arrow keys + Spacebar to select (Shift+Click or Shift+Arrows for a range). Sort by Date or filter by year/folder to separate look-alikes.";

            mainHubView.Visibility = Visibility.Collapsed;
            reviewView.Visibility = Visibility.Visible;
            ApplyReviewFilterAndSort(resetPage: true);
            reviewScrollViewer.Focus(FocusState.Programmatic);
        }

        reviewFilterBox.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter || e.Key == Windows.System.VirtualKey.Escape)
            {
                e.Handled = true;
                reviewScrollViewer.Focus(FocusState.Programmatic);
            }
        };

        reviewFilterBox.TextChanged += (_, _) => ApplyReviewFilterAndSort(resetPage: true);
        reviewSortCombo.SelectionChanged += (_, _) => ApplyReviewFilterAndSort(resetPage: true);
        pageSizeCombo.SelectionChanged += (_, _) =>
        {
            reviewPageSize = pageSizeCombo.SelectedIndex switch
            {
                0 => 60,
                2 => 240,
                _ => 120
            };
            reviewCurrentPage = 0;
            if (reviewView.Visibility == Visibility.Visible)
            {
                RenderReviewPage(resetScroll: true, selectCurrentPage: true);
            }
        };

        selectPageBtn.Click += (_, _) =>
        {
            var startIdx = reviewCurrentPage * reviewPageSize;
            var endIdx = Math.Min(reviewFilteredFaces.Count, startIdx + reviewPageSize);
            for (var i = startIdx; i < endIdx; i++)
            {
                var fid = reviewFilteredFaces[i].FaceId;
                reviewSelectedIds.Add(fid);
                UpdateTileVisualState(fid);
            }
            reviewShiftBaseSelection = null;
            UpdateReviewActionButtons();
            reviewScrollViewer.Focus(FocusState.Programmatic);
        };

        selectNoneBtn.Click += (_, _) =>
        {
            var prev = reviewSelectedIds.ToArray();
            reviewSelectedIds.Clear();
            foreach (var fid in prev) UpdateTileVisualState(fid);
            reviewShiftBaseSelection = null;
            UpdateReviewActionButtons();
            reviewScrollViewer.Focus(FocusState.Programmatic);
        };

        invertPageBtn.Click += (_, _) =>
        {
            var startIdx = reviewCurrentPage * reviewPageSize;
            var endIdx = Math.Min(reviewFilteredFaces.Count, startIdx + reviewPageSize);
            for (var i = startIdx; i < endIdx; i++)
            {
                var fid = reviewFilteredFaces[i].FaceId;
                if (!reviewSelectedIds.Add(fid)) reviewSelectedIds.Remove(fid);
                UpdateTileVisualState(fid);
            }
            reviewShiftBaseSelection = null;
            UpdateReviewActionButtons();
            reviewScrollViewer.Focus(FocusState.Programmatic);
        };

        prevPageBtn.Click += (_, _) =>
        {
            if (reviewCurrentPage > 0)
            {
                reviewCurrentPage--;
                reviewFocusIdx = reviewCurrentPage * reviewPageSize;
                reviewAnchorIdx = reviewFocusIdx;
                reviewShiftBaseSelection = null;
                RenderReviewPage(resetScroll: true, selectCurrentPage: true);
                reviewScrollViewer.Focus(FocusState.Programmatic);
            }
        };

        nextPageBtn.Click += (_, _) =>
        {
            var totalPages = Math.Max(1, (reviewFilteredFaces.Count + reviewPageSize - 1) / reviewPageSize);
            if (reviewCurrentPage + 1 < totalPages)
            {
                reviewCurrentPage++;
                reviewFocusIdx = reviewCurrentPage * reviewPageSize;
                reviewAnchorIdx = reviewFocusIdx;
                reviewShiftBaseSelection = null;
                RenderReviewPage(resetScroll: true, selectCurrentPage: true);
                reviewScrollViewer.Focus(FocusState.Programmatic);
            }
        };

        confirmSelectedBtn.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(reviewTargetPersonName) || reviewSelectedIds.Count == 0) return;
            var ids = reviewSelectedIds.ToArray();
            confirmSelectedBtn.IsEnabled = false;
            await vm.AssignFacesToPersonAsync(ids, reviewTargetPersonName);
            RemoveHandledFacesFromReview(ids);
        };

        clearSelectedBtn.Click += async (_, _) =>
        {
            if (reviewSelectedIds.Count == 0) return;
            var ids = reviewSelectedIds.ToArray();
            clearSelectedBtn.IsEnabled = false;
            await vm.ClearFaceSuggestionsAsync(ids);
            RemoveHandledFacesFromReview(ids);
        };

        deleteSelectedBtn.Click += async (_, _) =>
        {
            if (reviewSelectedIds.Count == 0) return;
            var ids = reviewSelectedIds.ToArray();
            deleteSelectedBtn.IsEnabled = false;
            await vm.DeleteFaceRegionsAsync(ids);
            RemoveHandledFacesFromReview(ids);
        };

        confirmAllFilteredMi.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(reviewTargetPersonName) || reviewFilteredFaces.Count == 0) return;
            var ids = reviewFilteredFaces.Select(f => f.FaceId).ToArray();
            await vm.AssignFacesToPersonAsync(ids, reviewTargetPersonName);
            RemoveHandledFacesFromReview(ids);
        };

        clearAllFilteredMi.Click += async (_, _) =>
        {
            if (reviewFilteredFaces.Count == 0) return;
            var ids = reviewFilteredFaces.Select(f => f.FaceId).ToArray();
            await vm.ClearFaceSuggestionsAsync(ids);
            RemoveHandledFacesFromReview(ids);
        };

        async Task RefreshNamedPeopleAsync()
        {
            namedPeoplePanel.Children.Clear();

            var people = await vm.GetPeopleSummariesAsync();
            cachedPeople = people;
            if (people.Count == 0)
            {
                namedPeoplePanel.Children.Add(new TextBlock
                {
                    Text = "No named people yet. Scan your library below or open any photo in Viewer mode and click 'Faces' to tag people.",
                    FontSize = 12,
                    Opacity = 0.7,
                    TextWrapping = TextWrapping.Wrap
                });
                return;
            }

            foreach (var person in people)
            {
                var card = new Border
                {
                    Background = cardBgBrush,
                    BorderBrush = cardStrokeBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 8, 10, 8)
                };

                var row = new Grid { ColumnSpacing = 12 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var avatarBorder = new Border
                {
                    Width = 48,
                    Height = 48,
                    CornerRadius = new CornerRadius(24),
                    Background = new SolidColorBrush(Colors.DimGray)
                };
                var avatarImg = new Image { Stretch = Stretch.UniformToFill };
                avatarBorder.Child = avatarImg;
                AttachFaceTooltip(avatarBorder, person.SampleMediaPath);
                LoadFaceAvatar(avatarImg, person.SampleMediaPath, person.SampleRectX, person.SampleRectY, person.SampleRectW, person.SampleRectH, 96);
                Grid.SetColumn(avatarBorder, 0);
                row.Children.Add(avatarBorder);

                var capturedPerson = person;
                var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
                infoStack.Children.Add(new TextBlock { Text = person.DisplayName, FontWeight = FontWeights.SemiBold, FontSize = 14 });
                var suggestedCount = Math.Max(0, person.FaceCount - person.ConfirmedCount);

                var birthFlyout = new Flyout();
                var birthPanel = new StackPanel { Spacing = 8, Width = 260 };
                var birthBox = new TextBox
                {
                    PlaceholderText = "Year or date (e.g. 2025 or 2025-03-14)",
                    Text = capturedPerson.FormattedBirthDate ?? string.Empty
                };
                var birthErrText = new TextBlock
                {
                    FontSize = 11,
                    Foreground = new SolidColorBrush(Colors.OrangeRed),
                    Visibility = Visibility.Collapsed
                };
                var birthBtnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                var birthSaveBtn = new Button
                {
                    Content = "Save & Re-match",
                    Style = (Style)Application.Current.Resources["AccentButtonStyle"],
                    FontSize = 12
                };
                var birthClearBtn = new Button
                {
                    Content = "Clear",
                    FontSize = 12,
                    IsEnabled = capturedPerson.BirthUtcTicks.HasValue
                };

                var birthLink = new HyperlinkButton
                {
                    Content = string.IsNullOrEmpty(capturedPerson.FormattedBirthDate)
                        ? "Add birth date..."
                        : $"Born {capturedPerson.FormattedBirthDate}",
                    FontSize = 11,
                    Padding = new Thickness(0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                ToolTipService.SetToolTip(
                    birthLink,
                    "Click to set or edit birth year/date (e.g. 2025 or 2025-03-14) so photos taken before they were born are never suggested for them.");

                async Task SaveBirthDateAsync(string rawInput)
                {
                    if (!TryParseBirthDateInput(rawInput, out var parsedTicks))
                    {
                        birthErrText.Text = "Enter a 4-digit year (e.g. 2025) or date (e.g. 2025-03-14).";
                        birthErrText.Visibility = Visibility.Visible;
                        return;
                    }
                    birthErrText.Visibility = Visibility.Collapsed;
                    birthFlyout.Hide();

                    try
                    {
                        await vm.SetPersonBirthDateAsync(capturedPerson.PersonId, parsedTicks);

                        // Update hyperlink immediately so the user sees the saved birth date right away before re-matching finishes!
                        capturedPerson.BirthUtcTicks = parsedTicks;
                        var formatted = capturedPerson.FormattedBirthDate;
                        birthLink.Content = string.IsNullOrEmpty(formatted) ? "Add birth date..." : $"Born {formatted}";
                        birthBox.Text = formatted ?? string.Empty;
                        birthClearBtn.IsEnabled = parsedTicks.HasValue;

                        statusText.Text = string.IsNullOrEmpty(formatted)
                            ? $"Cleared birth date for {capturedPerson.DisplayName}. Refreshing date-aware suggestions..."
                            : $"Saved birth date (Born {formatted}) for {capturedPerson.DisplayName}. Refreshing date-aware suggestions...";

                        var updatedCount = await vm.RematchUnconfirmedSuggestionsAsync();
                        statusText.Text = updatedCount > 0
                            ? $"Saved birth date for {capturedPerson.DisplayName} and refined {updatedCount:N0} face suggestion(s)."
                            : $"Saved birth date for {capturedPerson.DisplayName}.";
                        clustersDirty = true;
                        await RefreshNamedPeopleAsync();
                    }
                    catch (Exception ex)
                    {
                        statusText.Text = $"Could not update birth date for {capturedPerson.DisplayName}: {ex.Message}";
                    }
                }

                birthSaveBtn.Click += async (_, _) => await SaveBirthDateAsync(birthBox.Text);
                birthClearBtn.Click += async (_, _) => await SaveBirthDateAsync(string.Empty);
                birthBox.KeyDown += async (_, e) =>
                {
                    if (e.Key == Windows.System.VirtualKey.Enter)
                    {
                        e.Handled = true;
                        await SaveBirthDateAsync(birthBox.Text);
                    }
                };

                birthBtnRow.Children.Add(birthSaveBtn);
                birthBtnRow.Children.Add(birthClearBtn);
                birthPanel.Children.Add(new TextBlock
                {
                    Text = $"Birth year or date for {capturedPerson.DisplayName}:",
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 12
                });
                birthPanel.Children.Add(new TextBlock
                {
                    Text = "Photos taken before this date will never be suggested for this person, helping separate parents' and children's baby photos.",
                    FontSize = 11,
                    Opacity = 0.76,
                    TextWrapping = TextWrapping.Wrap
                });
                birthPanel.Children.Add(birthBox);
                birthPanel.Children.Add(birthErrText);
                birthPanel.Children.Add(birthBtnRow);
                birthFlyout.Content = birthPanel;

                Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase.SetAttachedFlyout(birthLink, birthFlyout);
                birthLink.Click += (_, _) => Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase.ShowAttachedFlyout(birthLink);

                var metaSubRow = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    VerticalAlignment = VerticalAlignment.Center
                };
                metaSubRow.Children.Add(new TextBlock
                {
                    Text = suggestedCount > 0
                        ? $"{person.ConfirmedCount:N0} confirmed · {suggestedCount:N0} suggested ({person.FaceCount:N0} total)"
                        : $"{person.ConfirmedCount:N0} confirmed face(s)",
                    FontSize = 11,
                    Opacity = 0.72,
                    VerticalAlignment = VerticalAlignment.Center
                });
                metaSubRow.Children.Add(new TextBlock
                {
                    Text = "·",
                    FontSize = 11,
                    Opacity = 0.55,
                    VerticalAlignment = VerticalAlignment.Center
                });
                metaSubRow.Children.Add(birthLink);

                infoStack.Children.Add(metaSubRow);
                Grid.SetColumn(infoStack, 1);
                row.Children.Add(infoStack);

                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };

                if (suggestedCount > 0)
                {
                    var reviewBtn = new Button
                    {
                        Content = $"Review Suggested ({suggestedCount:N0})",
                        Style = (Style)Application.Current.Resources["AccentButtonStyle"],
                        FontSize = 12
                    };
                    reviewBtn.Click += async (_, _) =>
                    {
                        reviewBtn.IsEnabled = false;
                        try
                        {
                            var faces = await vm.GetUnconfirmedFacesForPersonAsync(capturedPerson.PersonId);
                            OpenReviewSession(capturedPerson.DisplayName, faces);
                        }
                        finally
                        {
                            reviewBtn.IsEnabled = true;
                        }
                    };
                    actions.Children.Add(reviewBtn);
                }

                var viewBtn = new Button { Content = "View Photos", FontSize = 12 };
                viewBtn.Click += (_, _) =>
                {
                    CloseOverlay();
                    onFilterByPerson(capturedPerson.DisplayName);
                };

                var renameBox = new TextBox { PlaceholderText = "New name", Text = capturedPerson.DisplayName, Width = 140 };
                var renameBtn = new Button { Content = "Rename", FontSize = 12 };
                var renameFlyout = new Flyout();
                var renamePanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                var renameSaveBtn = new Button { Content = "Save", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
                renameSaveBtn.Click += async (_, _) =>
                {
                    if (string.IsNullOrWhiteSpace(renameBox.Text)) return;
                    renameFlyout.Hide();
                    await vm.RenamePersonAsync(capturedPerson.PersonId, renameBox.Text.Trim());
                    clustersDirty = true;
                    await RefreshNamedPeopleAsync();
                };
                renamePanel.Children.Add(renameBox);
                renamePanel.Children.Add(renameSaveBtn);
                renameFlyout.Content = renamePanel;
                renameBtn.Flyout = renameFlyout;

                actions.Children.Add(viewBtn);
                actions.Children.Add(renameBtn);

                if (people.Count > 1)
                {
                    var mergeBtn = new DropDownButton { Content = "Merge", FontSize = 12 };
                    var mergeMenu = new MenuFlyout();
                    foreach (var other in people.Where(o => o.PersonId != capturedPerson.PersonId))
                    {
                        var target = other;
                        var mi = new MenuFlyoutItem { Text = $"Merge into {target.DisplayName}" };
                        mi.Click += async (_, _) =>
                        {
                            await vm.MergePeopleAsync(capturedPerson.PersonId, target.PersonId);
                            clustersDirty = true;
                            await RefreshNamedPeopleAsync();
                        };
                        mergeMenu.Items.Add(mi);
                    }
                    mergeBtn.Flyout = mergeMenu;
                    actions.Children.Add(mergeBtn);
                }

                var delBtn = new Button { Content = "✕", FontSize = 11, Padding = new Thickness(7, 4, 7, 4) };
                ToolTipService.SetToolTip(delBtn, "Remove person");
                delBtn.Click += async (_, _) =>
                {
                    await vm.DeletePersonAsync(capturedPerson.PersonId);
                    clustersDirty = true;
                    await RefreshNamedPeopleAsync();
                };
                actions.Children.Add(delBtn);

                Grid.SetColumn(actions, 2);
                row.Children.Add(actions);

                card.Child = row;
                namedPeoplePanel.Children.Add(card);
            }
        }

        int visibleClusterLimit = 40;
        CancellationTokenSource? clustersCts = null;
        IReadOnlyList<FaceClusterSummary> cachedClusters = Array.Empty<FaceClusterSummary>();
        var clusterRefreshSeq = 0;

        var clusterFilterCombo = new ComboBox { Width = 240, FontSize = 12 };
        clusterFilterCombo.Items.Add("Suggested + 3+ faces (Recommended)");
        clusterFilterCombo.Items.Add("Suggested + 5+ faces");
        clusterFilterCombo.Items.Add("Suggested + 2+ faces");
        clusterFilterCombo.Items.Add("Suggested matches only");
        clusterFilterCombo.Items.Add("All groups (including single faces)");
        clusterFilterCombo.SelectedIndex = 0;

        var clusterSummaryText = new TextBlock
        {
            FontSize = 12,
            Opacity = 0.78,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var ignoreSingletonsBtn = new Button
        {
            Content = "Ignore 1-Face Detections",
            FontSize = 11,
            Padding = new Thickness(10, 5, 10, 5),
            Visibility = Visibility.Collapsed
        };
        var ignoreSingletonsFlyout = new Flyout();
        var ignoreSingletonsPanel = new StackPanel { Spacing = 8, Width = 280 };
        var ignoreSingletonsNote = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var confirmIgnoreSingletonsBtn = new Button
        {
            Content = "Ignore All Single Faces",
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            FontSize = 12
        };
        ignoreSingletonsPanel.Children.Add(ignoreSingletonsNote);
        ignoreSingletonsPanel.Children.Add(new TextBlock
        {
            Text = "Removes one-off unconfirmed crowd/background face detections from People Hub. Your photos and named people are never modified.",
            FontSize = 11,
            Opacity = 0.76,
            TextWrapping = TextWrapping.Wrap
        });
        ignoreSingletonsPanel.Children.Add(confirmIgnoreSingletonsBtn);
        ignoreSingletonsFlyout.Content = ignoreSingletonsPanel;
        ignoreSingletonsBtn.Flyout = ignoreSingletonsFlyout;

        IReadOnlyList<FaceClusterSummary> GetFilteredClusters(IReadOnlyList<FaceClusterSummary> all)
        {
            return clusterFilterCombo.SelectedIndex switch
            {
                0 => all.Where(c => !string.IsNullOrWhiteSpace(c.SuggestedPersonName) || c.Count >= 3).ToList(),
                1 => all.Where(c => !string.IsNullOrWhiteSpace(c.SuggestedPersonName) || c.Count >= 5).ToList(),
                2 => all.Where(c => !string.IsNullOrWhiteSpace(c.SuggestedPersonName) || c.Count >= 2).ToList(),
                3 => all.Where(c => !string.IsNullOrWhiteSpace(c.SuggestedPersonName)).ToList(),
                _ => all
            };
        }

        void RenderClusterCards(IReadOnlyList<FaceClusterSummary> allClusters, CancellationToken ct)
        {
            clustersPanel.Children.Clear();
            var filtered = GetFilteredClusters(allClusters);
            var suggestedCount = filtered.Count(c => !string.IsNullOrWhiteSpace(c.SuggestedPersonName));
            var hiddenGroupCount = Math.Max(0, allClusters.Count - filtered.Count);
            var singletons = allClusters.Where(c => string.IsNullOrWhiteSpace(c.SuggestedPersonName) && c.Count == 1).ToList();

            clusterSummaryText.Text = allClusters.Count == 0
                ? string.Empty
                : hiddenGroupCount > 0
                    ? $"Showing {filtered.Count:N0} group(s) ({suggestedCount:N0} suggested) · {hiddenGroupCount:N0} small/one-off group(s) hidden"
                    : $"Showing all {filtered.Count:N0} group(s) ({suggestedCount:N0} suggested)";

            if (singletons.Count > 0)
            {
                ignoreSingletonsBtn.Content = $"Ignore 1-Face Detections ({singletons.Count:N0})";
                ignoreSingletonsNote.Text = $"Ignore all {singletons.Count:N0} single-face unknown detections?";
                confirmIgnoreSingletonsBtn.Content = $"Ignore {singletons.Count:N0} Single Faces";
                ignoreSingletonsBtn.Visibility = Visibility.Visible;
            }
            else
            {
                ignoreSingletonsBtn.Visibility = Visibility.Collapsed;
            }

            if (allClusters.Count == 0)
            {
                clustersPanel.Children.Add(new TextBlock
                {
                    Text = "No unconfirmed faces waiting for review. Click 'Scan New Photos for Faces' to discover people in your photos.",
                    FontSize = 12,
                    Opacity = 0.7,
                    TextWrapping = TextWrapping.Wrap
                });
                return;
            }

            if (filtered.Count == 0)
            {
                clustersPanel.Children.Add(new TextBlock
                {
                    Text = $"No face groups match the current filter ({allClusters.Count:N0} smaller/unsuggested group(s) hidden). Choose a wider option in the Show dropdown above to view them.",
                    FontSize = 12,
                    Opacity = 0.75,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 12, 0, 0)
                });
                return;
            }

            foreach (var cluster in filtered.Take(visibleClusterLimit))
            {
                var card = new Border
                {
                    Background = cardBgBrush,
                    BorderBrush = cardStrokeBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 8, 10, 8)
                };

                var cardStack = new StackPanel { Spacing = 8 };

                // Top row: cluster summary + Review + Name All controls
                var topRow = new Grid { ColumnSpacing = 12 };
                topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var metaStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
                metaStack.Children.Add(new TextBlock
                {
                    Text = cluster.Count == 1 ? "1 face detected" : $"Cluster of {cluster.Count:N0} similar faces",
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 13
                });
                metaStack.Children.Add(new TextBlock
                {
                    Text = !string.IsNullOrWhiteSpace(cluster.SuggestedPersonName)
                        ? $"Suggested match: {cluster.SuggestedPersonName} ({cluster.SuggestedConfidence:P0})"
                        : $"Sample: {Path.GetFileName(cluster.RepresentativeFace.MediaFilePath)}",
                    FontSize = 11,
                    Opacity = 0.72
                });
                Grid.SetColumn(metaStack, 0);
                topRow.Children.Add(metaStack);

                var assignRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                var capturedCluster = cluster;
                var capturedCard = card;

                if (cluster.Count > 1)
                {
                    var reviewClusterBtn = new Button { Content = "Review...", FontSize = 12 };
                    ToolTipService.SetToolTip(reviewClusterBtn, "Review faces individually and choose which ones to confirm, reassign, or clear");
                    reviewClusterBtn.Click += (_, _) =>
                    {
                        OpenReviewSession(capturedCluster.SuggestedPersonName, capturedCluster.Faces);
                    };
                    assignRow.Children.Add(reviewClusterBtn);
                }

                var nameInput = new TextBox
                {
                    Width = 155,
                    PlaceholderText = "Who is this?",
                    Text = cluster.SuggestedPersonName ?? string.Empty
                };
                var confirmBtn = new Button
                {
                    Content = cluster.Count == 1 ? "Confirm" : $"Name All ({cluster.Count:N0})",
                    Style = (Style)Application.Current.Resources["AccentButtonStyle"],
                    FontSize = 12
                };
                confirmBtn.Click += async (_, _) =>
                {
                    var name = nameInput.Text.Trim();
                    if (string.IsNullOrWhiteSpace(name)) return;
                    confirmBtn.IsEnabled = false;
                    var ids = capturedCluster.Faces.Select(f => f.FaceId).ToArray();
                    await vm.AssignFacesToPersonAsync(ids, name);

                    // Instant UI update: remove just this card instead of re-clustering & re-decoding all remaining thumbnails!
                    clustersPanel.Children.Remove(capturedCard);
                    cachedClusters = cachedClusters.Where(c => !ReferenceEquals(c, capturedCluster)).ToArray();
                    if (clustersPanel.Children.Count == 0)
                    {
                        clustersDirty = true;
                        await RefreshClustersAsync();
                    }
                    await RefreshNamedPeopleAsync();
                };
                var ignoreBtn = new Button
                {
                    Content = "Ignore",
                    FontSize = 12
                };
                ToolTipService.SetToolTip(
                    ignoreBtn,
                    "Ignore this person — removes these unconfirmed face suggestions so they won't show up again (photos are never modified)");

                async Task ExecuteIgnoreClusterAsync()
                {
                    ignoreBtn.IsEnabled = false;
                    confirmBtn.IsEnabled = false;
                    var ids = capturedCluster.Faces.Select(f => f.FaceId).ToArray();
                    await vm.DeleteFaceRegionsAsync(ids);

                    clustersPanel.Children.Remove(capturedCard);
                    cachedClusters = cachedClusters.Where(c => !ReferenceEquals(c, capturedCluster)).ToArray();
                    if (!clustersPanel.Children.OfType<Border>().Any())
                    {
                        RenderClusterCards(cachedClusters, ct);
                    }
                    if (!string.IsNullOrWhiteSpace(capturedCluster.SuggestedPersonName))
                    {
                        await RefreshNamedPeopleAsync();
                    }
                }

                if (cluster.Count >= 50)
                {
                    // Guard large clusters against an accidental click with a lightweight confirmation flyout
                    var ignoreFlyout = new Flyout();
                    var flyPanel = new StackPanel { Spacing = 8, Width = 260 };
                    flyPanel.Children.Add(new TextBlock
                    {
                        Text = $"Ignore all {cluster.Count:N0} face suggestions in this group?",
                        FontWeight = FontWeights.SemiBold,
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap
                    });
                    flyPanel.Children.Add(new TextBlock
                    {
                        Text = "These unconfirmed suggestions will be removed from People Hub. Your photos will not be modified.",
                        FontSize = 11,
                        Opacity = 0.78,
                        TextWrapping = TextWrapping.Wrap
                    });
                    var confirmIgnoreBtn = new Button
                    {
                        Content = $"Ignore All ({cluster.Count:N0})",
                        Style = (Style)Application.Current.Resources["AccentButtonStyle"],
                        FontSize = 12
                    };
                    confirmIgnoreBtn.Click += async (_, _) =>
                    {
                        ignoreFlyout.Hide();
                        await ExecuteIgnoreClusterAsync();
                    };
                    flyPanel.Children.Add(confirmIgnoreBtn);
                    ignoreFlyout.Content = flyPanel;
                    ignoreBtn.Flyout = ignoreFlyout;
                }
                else
                {
                    ignoreBtn.Click += async (_, _) => await ExecuteIgnoreClusterAsync();
                }

                assignRow.Children.Add(nameInput);
                assignRow.Children.Add(confirmBtn);
                assignRow.Children.Add(ignoreBtn);
                Grid.SetColumn(assignRow, 1);
                topRow.Children.Add(assignRow);

                // Bottom row: wide multi-sample face thumbnail strip (up to 20 diverse faces with full path + filename tooltips!)
                var samples = cluster.SampleFaces.Count > 0 ? cluster.SampleFaces : new[] { cluster.RepresentativeFace };
                var shownSamples = samples.Take(20).ToList();
                var thumbStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                foreach (var sampleFace in shownSamples)
                {
                    var faceBox = new Border
                    {
                        Width = 56,
                        Height = 56,
                        CornerRadius = new CornerRadius(6),
                        Background = new SolidColorBrush(Colors.Black)
                    };
                    var faceImg = new Image { Stretch = Stretch.UniformToFill };
                    faceBox.Child = faceImg;
                    AttachFaceTooltip(faceBox, sampleFace.MediaFilePath, sampleFace.DateTakenUtcTicks, sampleFace.Confidence);
                    LoadFaceAvatar(faceImg, sampleFace.MediaFilePath, sampleFace.RectX, sampleFace.RectY, sampleFace.RectW, sampleFace.RectH, 112, ct);
                    thumbStrip.Children.Add(faceBox);
                }

                if (cluster.Count > shownSamples.Count)
                {
                    var hiddenCount = cluster.Count - shownSamples.Count;
                    var moreFacesBtn = new Button
                    {
                        Content = $"+{hiddenCount:N0}\nmore",
                        Height = 56,
                        MinWidth = 56,
                        FontSize = 11,
                        Padding = new Thickness(8, 4, 8, 4)
                    };
                    ToolTipService.SetToolTip(moreFacesBtn, $"Open Review view to inspect all {cluster.Count:N0} faces in this cluster");
                    moreFacesBtn.Click += (_, _) =>
                    {
                        OpenReviewSession(capturedCluster.SuggestedPersonName, capturedCluster.Faces);
                    };
                    thumbStrip.Children.Add(moreFacesBtn);
                }

                var thumbStripScroll = new ScrollViewer
                {
                    Content = thumbStrip,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Padding = new Thickness(0, 0, 0, 2)
                };

                cardStack.Children.Add(topRow);
                cardStack.Children.Add(thumbStripScroll);
                card.Child = cardStack;
                clustersPanel.Children.Add(card);
            }

            if (filtered.Count > visibleClusterLimit)
            {
                var remainingClusters = filtered.Count - visibleClusterLimit;
                var loadMoreBtn = new Button
                {
                    Content = $"Show More Clusters ({remainingClusters:N0} more)...",
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                loadMoreBtn.Click += (_, _) =>
                {
                    visibleClusterLimit += 40;
                    RenderClusterCards(cachedClusters, ct);
                };
                clustersPanel.Children.Add(loadMoreBtn);
            }
        }

        clusterFilterCombo.SelectionChanged += (_, _) =>
        {
            if (!clustersLoadedOnce) return;
            visibleClusterLimit = 40;
            RenderClusterCards(cachedClusters, clustersCts?.Token ?? default);
        };

        confirmIgnoreSingletonsBtn.Click += async (_, _) =>
        {
            ignoreSingletonsFlyout.Hide();
            var singletons = cachedClusters
                .Where(c => string.IsNullOrWhiteSpace(c.SuggestedPersonName) && c.Count == 1)
                .ToList();
            if (singletons.Count == 0) return;

            var ids = singletons.SelectMany(c => c.Faces).Select(f => f.FaceId).ToArray();
            ignoreSingletonsBtn.IsEnabled = false;
            try
            {
                await vm.DeleteFaceRegionsAsync(ids);
                var removedSet = new HashSet<FaceClusterSummary>(singletons);
                cachedClusters = cachedClusters.Where(c => !removedSet.Contains(c)).ToArray();
                RenderClusterCards(cachedClusters, clustersCts?.Token ?? default);
            }
            finally
            {
                ignoreSingletonsBtn.IsEnabled = true;
            }
        };

        async Task RefreshClustersAsync()
        {
            clustersCts?.Cancel();
            clustersCts?.Dispose();
            clustersCts = new CancellationTokenSource();
            var ct = clustersCts.Token;
            var mySeq = ++clusterRefreshSeq;

            clustersDirty = false;
            clustersLoadedOnce = true;

            clustersPanel.Children.Clear();
            var loadingPanel = new StackPanel
            {
                Spacing = 10,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 48, 0, 24)
            };
            loadingPanel.Children.Add(new ProgressRing
            {
                IsActive = true,
                Width = 36,
                Height = 36,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            loadingPanel.Children.Add(new TextBlock
            {
                Text = "Loading & grouping unconfirmed faces...",
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            loadingPanel.Children.Add(new TextBlock
            {
                Text = "Clustering face embeddings in the background. This may take a few seconds on large libraries.",
                FontSize = 12,
                Opacity = 0.72,
                HorizontalAlignment = HorizontalAlignment.Center
            });
            clustersPanel.Children.Add(loadingPanel);

            try
            {
                var clusters = await vm.PeopleService.GetUnconfirmedClustersAsync(ct: ct);
                if (ct.IsCancellationRequested || mySeq != clusterRefreshSeq) return;
                cachedClusters = clusters;
                RenderClusterCards(clusters, ct);
            }
            catch (OperationCanceledException)
            {
                // Cancelled when closing People Hub or starting a newer refresh
            }
        }

        var pivot = new Pivot
        {
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        pivot.Items.Add(new PivotItem
        {
            Header = "Named People",
            Content = new ScrollViewer { Content = namedPeoplePanel, Padding = new Thickness(0, 8, 12, 12) }
        });
        var clusterFilterBar = new Grid
        {
            ColumnSpacing = 10,
            Margin = new Thickness(0, 8, 12, 6)
        };
        clusterFilterBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        clusterFilterBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        clusterFilterBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        clusterFilterBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var showLbl = new TextBlock { Text = "Show:", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.85 };
        Grid.SetColumn(showLbl, 0);
        clusterFilterBar.Children.Add(showLbl);
        Grid.SetColumn(clusterFilterCombo, 1);
        clusterFilterBar.Children.Add(clusterFilterCombo);
        Grid.SetColumn(clusterSummaryText, 2);
        clusterFilterBar.Children.Add(clusterSummaryText);
        Grid.SetColumn(ignoreSingletonsBtn, 3);
        clusterFilterBar.Children.Add(ignoreSingletonsBtn);

        var clustersTabContent = new Grid();
        clustersTabContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        clustersTabContent.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(clusterFilterBar, 0);
        clustersTabContent.Children.Add(clusterFilterBar);
        var clustersScroll = new ScrollViewer { Content = clustersPanel, Padding = new Thickness(0, 4, 12, 12) };
        Grid.SetRow(clustersScroll, 1);
        clustersTabContent.Children.Add(clustersScroll);

        pivot.Items.Add(new PivotItem
        {
            Header = "Unknown & Suggested Faces",
            Content = clustersTabContent
        });
        pivot.SelectionChanged += async (_, _) =>
        {
            if (pivot.SelectedIndex == 1 && (clustersDirty || !clustersLoadedOnce))
            {
                await RefreshClustersAsync();
            }
        };

        returnToPeopleHubAsync = async () =>
        {
            reviewPageCts?.Cancel();
            reviewView.Visibility = Visibility.Collapsed;
            mainHubView.Visibility = Visibility.Visible;
            if (reviewMutated)
            {
                reviewMutated = false;
                await RefreshNamedPeopleAsync();
                if (pivot.SelectedIndex == 1)
                {
                    await RefreshClustersAsync();
                }
            }
        };

        reviewBackBtn.Click += async (_, _) => await returnToPeopleHubAsync();

        async Task RefreshHubAsync()
        {
            await RefreshNamedPeopleAsync();
            if (pivot.SelectedIndex == 1)
            {
                await RefreshClustersAsync();
            }
            else
            {
                clustersDirty = true;
            }
        }

        CancellationTokenSource? scanCts = null;
        var scanning = false;

        async Task RunScanAsync(bool resetAllFirst)
        {
            if (scanning) return;
            vm.CancelAutoFaceScan();
            scanning = true;
            scanCts?.Dispose();
            scanCts = new CancellationTokenSource();
            var ct = scanCts.Token;

            scanBtn.IsEnabled = false;
            rescanBtn.IsEnabled = false;
            stopScanBtn.Visibility = Visibility.Visible;
            scanProgress.Visibility = Visibility.Visible;
            scanProgress.IsIndeterminate = false;
            scanProgress.Value = 0;

            try
            {
                var progress = new Progress<FaceScanProgress>(p =>
                {
                    scanProgress.Maximum = Math.Max(1, p.Total);
                    scanProgress.Value = p.Scanned;
                    if (p.Total == 0)
                    {
                        statusText.Text = "All photos in your library have already been scanned. Click 'Re-scan All Photos' to scan again.";
                    }
                    else
                    {
                        var rateStr = p.PhotosPerSecond > 0.05 ? $"{p.PhotosPerSecond:F1} photos/sec" : "measuring speed...";
                        var etaStr = p.EstimatedRemaining.HasValue ? $"~{FormatEta(p.EstimatedRemaining.Value)} remaining" : "estimating time...";
                        statusText.Text = $"Scanning {p.Scanned:N0} / {p.Total:N0} ({p.FacesDetected:N0} faces · {vm.PeopleService.ActiveProvider}) · {rateStr} · {etaStr} — {p.CurrentFileName}";
                    }
                });

                var (scanned, found, decodeFailed) = await vm.PeopleService.ScanLibraryPendingAsync(progress, resetAllFirst, ct);
                var diag = vm.PeopleService.LastDiagnosticError;
                if (!string.IsNullOrEmpty(diag))
                {
                    statusText.Text = $"Scanned {scanned:N0} photos ({found:N0} faces). Diagnostic note: {diag}";
                }
                else if (scanned == 0)
                {
                    statusText.Text = "All photos in your library have already been scanned. Click 'Re-scan All Photos' to scan again.";
                }
                else if (decodeFailed > 0)
                {
                    statusText.Text = $"Finished scanning {scanned:N0} photos — found {found:N0} faces ({decodeFailed:N0} could not be decoded). Provider: {vm.PeopleService.ActiveProvider}.";
                }
                else
                {
                    statusText.Text = $"Finished scanning {scanned:N0} photos — found {found:N0} faces ({vm.PeopleService.ActiveProvider}).";
                }

                await RefreshHubAsync();
            }
            catch (OperationCanceledException)
            {
                statusText.Text = "Face scan stopped.";
                await RefreshHubAsync();
            }
            finally
            {
                scanning = false;
                scanBtn.IsEnabled = vm.PeopleService.IsFaceAiReady;
                rescanBtn.IsEnabled = vm.PeopleService.IsFaceAiReady;
                stopScanBtn.Visibility = Visibility.Collapsed;
                scanProgress.Visibility = Visibility.Collapsed;
            }
        }

        scanBtn.Click += (_, _) => _ = RunScanAsync(resetAllFirst: false);
        rescanBtn.Click += (_, _) => _ = RunScanAsync(resetAllFirst: true);
        stopScanBtn.Click += (_, _) => scanCts?.Cancel();

        var rematchBtn = new Button
        {
            Content = "Re-match Suggestions"
        };
        ToolTipService.SetToolTip(
            rematchBtn,
            "Instantly refreshes all unconfirmed face suggestions using your latest confirmed people, 5-year eras, and birth dates (does not re-scan photo files).");
        rematchBtn.Click += async (_, _) =>
        {
            rematchBtn.IsEnabled = false;
            try
            {
                statusText.Text = "Re-matching unconfirmed face suggestions using photo dates, 5-year eras, and birth dates...";
                var updatedCount = await vm.RematchUnconfirmedSuggestionsAsync();
                statusText.Text = updatedCount > 0
                    ? $"Re-match complete — refined {updatedCount:N0} face suggestion(s)."
                    : "Re-match complete — all suggestions are already up to date.";
                clustersDirty = true;
                await RefreshHubAsync();
            }
            finally
            {
                rematchBtn.IsEnabled = true;
            }
        };

        var actionBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center
        };
        actionBar.Children.Add(scanBtn);
        actionBar.Children.Add(rescanBtn);
        actionBar.Children.Add(rematchBtn);
        actionBar.Children.Add(stopScanBtn);

        Grid.SetRow(statusText, 0);
        mainHubView.Children.Add(statusText);
        Grid.SetRow(actionBar, 1);
        mainHubView.Children.Add(actionBar);
        Grid.SetRow(scanProgress, 2);
        mainHubView.Children.Add(scanProgress);
        Grid.SetRow(pivot, 3);
        mainHubView.Children.Add(pivot);

        // Top workspace header bar with Close button (takes full MainWindow gallery workspace and resizes dynamically!)
        var topBar = new Grid
        {
            Padding = new Thickness(18, 12, 18, 10),
            BorderBrush = cardStrokeBrush,
            BorderThickness = new Thickness(0, 0, 0, 1)
        };
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var headerTitle = new TextBlock
        {
            Text = "People Hub — Face Recognition & Tagging",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(headerTitle, 0);
        topBar.Children.Add(headerTitle);

        var closeOverlayBtn = new Button
        {
            Content = "Close People Hub",
            FontSize = 12,
            Padding = new Thickness(12, 6, 12, 6)
        };
        closeOverlayBtn.Click += (_, _) => CloseOverlay();
        Grid.SetColumn(closeOverlayBtn, 1);
        topBar.Children.Add(closeOverlayBtn);

        var bodyGrid = new Grid { Padding = new Thickness(18, 12, 18, 14) };
        bodyGrid.Children.Add(mainHubView);
        bodyGrid.Children.Add(reviewView);

        var shell = new CursorAwareGrid();
        shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        shell.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(topBar, 0);
        shell.Children.Add(topBar);
        Grid.SetRow(bodyGrid, 1);
        shell.Children.Add(bodyGrid);

        shell.PreviewKeyDown += (_, e) =>
        {
            if (reviewView.Visibility != Visibility.Visible || assignFlyoutOpen || reviewFilteredFaces.Count == 0)
            {
                return;
            }

            var focused = FocusManager.GetFocusedElement(hostContainer.XamlRoot);
            if (focused is TextBox or AutoSuggestBox ||
                reviewSortCombo.IsDropDownOpen ||
                pageSizeCombo.IsDropDownOpen)
            {
                return;
            }

            var shiftDown = Microsoft.UI.Input.InputKeyboardSource
                .GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            var ctrlDown = Microsoft.UI.Input.InputKeyboardSource
                .GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

            var pageStart = reviewCurrentPage * reviewPageSize;
            var pageEnd = Math.Min(reviewFilteredFaces.Count - 1, pageStart + reviewPageSize - 1);
            var currentIdx = reviewFocusIdx >= 0 && reviewFocusIdx < reviewFilteredFaces.Count
                ? reviewFocusIdx
                : pageStart;

            switch (e.Key)
            {
                case Windows.System.VirtualKey.Left:
                    e.Handled = true;
                    MoveReviewFocus(reviewFocusIdx < 0 ? pageStart : currentIdx - 1, shiftDown);
                    break;

                case Windows.System.VirtualKey.Right:
                    e.Handled = true;
                    MoveReviewFocus(reviewFocusIdx < 0 ? pageStart : currentIdx + 1, shiftDown);
                    break;

                case Windows.System.VirtualKey.Up:
                    e.Handled = true;
                    MoveReviewFocus(reviewFocusIdx < 0 ? pageStart : currentIdx - reviewColumns, shiftDown);
                    break;

                case Windows.System.VirtualKey.Down:
                    e.Handled = true;
                    MoveReviewFocus(reviewFocusIdx < 0 ? pageStart : currentIdx + reviewColumns, shiftDown);
                    break;

                case Windows.System.VirtualKey.Home:
                    e.Handled = true;
                    MoveReviewFocus(ctrlDown ? 0 : pageStart, shiftDown);
                    break;

                case Windows.System.VirtualKey.End:
                    e.Handled = true;
                    MoveReviewFocus(ctrlDown ? reviewFilteredFaces.Count - 1 : pageEnd, shiftDown);
                    break;

                case Windows.System.VirtualKey.Space:
                    // Don't hijack Spacebar if user intentionally tabbed to a ComboBox
                    if (focused is ComboBox) return;
                    e.Handled = true;
                    reviewScrollViewer.Focus(FocusState.Programmatic);
                    if (reviewFocusIdx < 0 || reviewFocusIdx >= reviewFilteredFaces.Count)
                    {
                        reviewFocusIdx = pageStart;
                    }
                    var toggleId = reviewFilteredFaces[reviewFocusIdx].FaceId;
                    if (!reviewSelectedIds.Add(toggleId))
                    {
                        reviewSelectedIds.Remove(toggleId);
                    }
                    reviewAnchorIdx = reviewFocusIdx;
                    reviewShiftBaseSelection = null;
                    UpdateTileVisualState(toggleId);
                    UpdateReviewActionButtons();
                    BringFocusedTileIntoView();
                    break;

                case Windows.System.VirtualKey.A when ctrlDown:
                    e.Handled = true;
                    for (var i = pageStart; i <= pageEnd; i++)
                    {
                        var fid = reviewFilteredFaces[i].FaceId;
                        reviewSelectedIds.Add(fid);
                        UpdateTileVisualState(fid);
                    }
                    reviewShiftBaseSelection = null;
                    UpdateReviewActionButtons();
                    break;
            }
        };

        shell.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Escape)
            {
                var focused = FocusManager.GetFocusedElement(hostContainer.XamlRoot);
                if (focused is TextBox) return;
                e.Handled = true;
                if (reviewView.Visibility == Visibility.Visible)
                {
                    reviewPageCts?.Cancel();
                    reviewView.Visibility = Visibility.Collapsed;
                    mainHubView.Visibility = Visibility.Visible;
                    if (reviewMutated)
                    {
                        _ = RefreshHubAsync();
                    }
                }
                else
                {
                    CloseOverlay();
                }
            }
        };

        void OnHostUnloaded(object sender, RoutedEventArgs e) => CloseOverlay();
        hostContainer.Unloaded += OnHostUnloaded;

        vm.BeginPeopleHubSession();
        hostContainer.Children.Clear();
        hostContainer.Children.Add(shell);
        hostContainer.Visibility = Visibility.Visible;
        try
        {
            await RefreshNamedPeopleAsync();
            await closeTcs.Task;
        }
        finally
        {
            hostContainer.Unloaded -= OnHostUnloaded;

            // Show immediate Wait cursor & "Closing..." indicator while cancelling background work and finalizing session
            shell.SetWaitCursor(true);
            closeOverlayBtn.IsEnabled = false;
            closeOverlayBtn.Content = "Closing...";

            scanCts?.Cancel();
            scanCts?.Dispose();
            reviewPageCts?.Cancel();
            reviewPageCts?.Dispose();
            clustersCts?.Cancel();
            clustersCts?.Dispose();

            // Allow one frame so Wait cursor + "Closing..." paint immediately before finalizing
            await Task.Delay(16);
            try
            {
                await Task.Run(() => vm.EndPeopleHubSessionAsync());
            }
            finally
            {
                shell.SetWaitCursor(false);
                hostContainer.Children.Clear();
                hostContainer.Visibility = Visibility.Collapsed;
            }
        }
    }

    // ─── 2. AUTO COLLAGE DIALOG ───

    public static async Task ShowCollageDialogAsync(
        XamlRoot xamlRoot,
        MainViewModel vm,
        IReadOnlyList<MediaItem> selectedItems)
    {
        var photos = selectedItems.Where(i => i.MediaType != MediaType.Video).Take(16).ToList();
        if (photos.Count < 2)
        {
            await ShowInfoAsync(xamlRoot, "Auto Collage", "Select 2 to 16 photos in the gallery first to create a collage.");
            return;
        }

        var previewImg = new Image { Stretch = Stretch.Uniform, MaxHeight = 460 };
        var previewBorder = new Border
        {
            Background = new SolidColorBrush(ColorHelper.FromArgb(255, 16, 16, 19)),
            CornerRadius = new CornerRadius(8),
            Height = 470,
            Child = previewImg
        };
        var busyRing = new ProgressRing { IsActive = true, Width = 28, Height = 28, Visibility = Visibility.Collapsed };
        var previewHost = new Grid();
        previewHost.Children.Add(previewBorder);
        previewHost.Children.Add(busyRing);

        var layoutCombo = new ComboBox { Header = "Layout Style", HorizontalAlignment = HorizontalAlignment.Stretch };
        layoutCombo.Items.Add(new ComboBoxItem { Content = "Auto Smart Grid", Tag = CollageLayoutMode.AutoGrid });
        layoutCombo.Items.Add(new ComboBoxItem { Content = "2 × 2 Grid", Tag = CollageLayoutMode.Grid2x2 });
        layoutCombo.Items.Add(new ComboBoxItem { Content = "3 × 2 / 2 × 3 Grid", Tag = CollageLayoutMode.Grid3x2 });
        layoutCombo.Items.Add(new ComboBoxItem { Content = "3 × 3 Grid", Tag = CollageLayoutMode.Grid3x3 });
        layoutCombo.Items.Add(new ComboBoxItem { Content = "Hero + Strip", Tag = CollageLayoutMode.HeroAndStrip });
        layoutCombo.Items.Add(new ComboBoxItem { Content = "Polaroid Board", Tag = CollageLayoutMode.PolaroidBoard });
        layoutCombo.Items.Add(new ComboBoxItem { Content = "Blended Mosaic", Tag = CollageLayoutMode.BlendedMosaic });
        layoutCombo.SelectedIndex = 0;

        // Aspect Ratio presets (common photo print sizes + screen ratios, each with Landscape & Portrait orientation!)
        var aspectPresets = new (string Label, int LandW, int LandH, bool IsSquare)[]
        {
            ("4 × 6  (3:2 / 2:3)", 3600, 2400, false),
            ("5 × 7", 3500, 2500, false),
            ("8 × 10  (5:4 / 4:5)", 3000, 2400, false),
            ("4 × 3  (Classic)", 2800, 2100, false),
            ("Square  (1:1)", 2400, 2400, true),
            ("8.5 × 11  (Letter)", 3300, 2550, false),
            ("11 × 14", 3500, 2750, false),
            ("16 × 9  (Widescreen)", 3200, 1800, false)
        };

        var aspectCombo = new ComboBox { Header = "Aspect Ratio (Print Size)", HorizontalAlignment = HorizontalAlignment.Stretch };
        for (var i = 0; i < aspectPresets.Length; i++)
        {
            aspectCombo.Items.Add(new ComboBoxItem { Content = aspectPresets[i].Label, Tag = i });
        }
        aspectCombo.SelectedIndex = 0; // Default 4x6 (3:2 / 2:3)

        var isPortrait = false;
        var accentBtnStyle = Application.Current.Resources.TryGetValue("AccentButtonStyle", out var accObj) ? accObj as Style : null;
        var defaultBtnStyle = Application.Current.Resources.TryGetValue("DefaultButtonStyle", out var defObj) ? defObj as Style : null;

        var landscapeBtn = new Button
        {
            Content = "Landscape",
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Style = accentBtnStyle
        };
        var portraitBtn = new Button
        {
            Content = "Portrait",
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Style = defaultBtnStyle
        };
        var orientGrid = new Grid { ColumnSpacing = 6 };
        orientGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        orientGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(landscapeBtn, 0);
        Grid.SetColumn(portraitBtn, 1);
        orientGrid.Children.Add(landscapeBtn);
        orientGrid.Children.Add(portraitBtn);

        var dimSummaryText = new TextBlock { FontSize = 11, Opacity = 0.72 };

        (int FullW, int FullH, int PrevW, int PrevH) GetSelectedCanvasDimensions()
        {
            var idx = Math.Clamp(aspectCombo.SelectedIndex, 0, aspectPresets.Length - 1);
            var preset = aspectPresets[idx];
            var fullW = (!preset.IsSquare && isPortrait) ? preset.LandH : preset.LandW;
            var fullH = (!preset.IsSquare && isPortrait) ? preset.LandW : preset.LandH;
            var maxEdge = Math.Max(fullW, fullH);
            var prevScale = 1120.0 / maxEdge;
            var prevW = Math.Max(600, (int)Math.Round(fullW * prevScale));
            var prevH = Math.Max(600, (int)Math.Round(fullH * prevScale));
            return (fullW, fullH, prevW, prevH);
        }

        void UpdateOrientationUi()
        {
            var idx = Math.Clamp(aspectCombo.SelectedIndex, 0, aspectPresets.Length - 1);
            var preset = aspectPresets[idx];
            landscapeBtn.IsEnabled = !preset.IsSquare;
            portraitBtn.IsEnabled = !preset.IsSquare;
            landscapeBtn.Style = (!preset.IsSquare && !isPortrait) ? accentBtnStyle : defaultBtnStyle;
            portraitBtn.Style = (!preset.IsSquare && isPortrait) ? accentBtnStyle : defaultBtnStyle;

            var (fw, fh, _, _) = GetSelectedCanvasDimensions();
            var orientLabel = preset.IsSquare ? "Square" : (isPortrait ? "Portrait" : "Landscape");
            dimSummaryText.Text = $"Output: {fw:N0} × {fh:N0} px ({orientLabel})";
        }
        UpdateOrientationUi();

        var bgCombo = new ComboBox { Header = "Background", HorizontalAlignment = HorizontalAlignment.Stretch };
        bgCombo.Items.Add(new ComboBoxItem { Content = "Dark Studio (#18181B)", Tag = "#FF18181B" });
        bgCombo.Items.Add(new ComboBoxItem { Content = "Pure White (#FFFFFF)", Tag = "#FFFFFFFF" });
        bgCombo.Items.Add(new ComboBoxItem { Content = "Pure Black (#000000)", Tag = "#FF000000" });
        bgCombo.Items.Add(new ComboBoxItem { Content = "Warm Cream (#F5F0E6)", Tag = "#FFF5F0E6" });
        bgCombo.SelectedIndex = 0;

        var titleBox = new TextBox { Header = "Optional Title", PlaceholderText = "e.g. Summer Vacation 2026" };
        var spacingSlider = new Slider { Header = "Spacing (px)", Minimum = 0, Maximum = 48, Value = 16, StepFrequency = 2 };
        var cornerSlider = new Slider { Header = "Corner Rounding (px)", Minimum = 0, Maximum = 32, Value = 10, StepFrequency = 2 };
        var faceCropCheck = new CheckBox { Content = "Face-aware smart crop (keeps faces centered)", IsChecked = true };
        var captionsCheck = new CheckBox { Content = "Show photo captions", IsChecked = false };

        var controlsCol = new StackPanel { Spacing = 8, Width = 260, Padding = new Thickness(0, 0, 8, 0) };
        controlsCol.Children.Add(layoutCombo);
        controlsCol.Children.Add(aspectCombo);
        controlsCol.Children.Add(orientGrid);
        controlsCol.Children.Add(dimSummaryText);
        controlsCol.Children.Add(bgCombo);
        controlsCol.Children.Add(titleBox);
        controlsCol.Children.Add(spacingSlider);
        controlsCol.Children.Add(cornerSlider);
        controlsCol.Children.Add(faceCropCheck);
        controlsCol.Children.Add(captionsCheck);

        var controlsScroll = new ScrollViewer
        {
            Content = controlsCol,
            MaxHeight = 470,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        var grid = new Grid { ColumnSpacing = 16, Width = 860 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(previewHost, 0);
        Grid.SetColumn(controlsScroll, 1);
        grid.Children.Add(previewHost);
        grid.Children.Add(controlsScroll);

        // Preload face regions once for face-aware smart cropping
        var inputs = new List<(string FilePath, MediaType MediaType, string Caption, IReadOnlyList<FaceRegionItem>? Faces)>(photos.Count);
        foreach (var p in photos)
        {
            var faces = await vm.GetFaceRegionsAsync(p.MediaId);
            inputs.Add((p.FilePath, p.MediaType, string.IsNullOrWhiteSpace(p.Caption) ? Path.GetFileNameWithoutExtension(p.FileName) : p.Caption, faces));
        }

        CollageOptions BuildOptions(bool fullRes)
        {
            var (fw, fh, pw, ph) = GetSelectedCanvasDimensions();
            var scale = fullRes ? (double)Math.Max(fw, fh) / Math.Max(pw, ph) : 1.0;
            return new CollageOptions
            {
                Layout = (layoutCombo.SelectedItem as ComboBoxItem)?.Tag as CollageLayoutMode? ?? CollageLayoutMode.AutoGrid,
                CanvasWidth = fullRes ? fw : pw,
                CanvasHeight = fullRes ? fh : ph,
                SpacingPx = (int)Math.Round(spacingSlider.Value * scale),
                CornerRadiusPx = (int)Math.Round(cornerSlider.Value * scale),
                BackgroundHex = (bgCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "#FF18181B",
                TitleText = titleBox.Text,
                ShowCaptions = captionsCheck.IsChecked == true,
                FaceAwareCrop = faceCropCheck.IsChecked == true
            };
        }

        CancellationTokenSource? previewCts = null;
        async Task RefreshPreviewAsync()
        {
            previewCts?.Cancel();
            previewCts?.Dispose();
            previewCts = new CancellationTokenSource();
            var ct = previewCts.Token;

            busyRing.Visibility = Visibility.Visible;
            try
            {
                var (buf, _) = await vm.CreateSuiteService.CreateCollageAsync(inputs, BuildOptions(fullRes: false), ct);
                if (!ct.IsCancellationRequested && buf is not null)
                {
                    previewImg.Source = await BufferToWriteableBitmapAsync(buf);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (!ct.IsCancellationRequested) busyRing.Visibility = Visibility.Collapsed;
            }
        }

        layoutCombo.SelectionChanged += (_, _) => _ = RefreshPreviewAsync();
        aspectCombo.SelectionChanged += (_, _) =>
        {
            UpdateOrientationUi();
            _ = RefreshPreviewAsync();
        };
        landscapeBtn.Click += (_, _) =>
        {
            if (!isPortrait) return;
            isPortrait = false;
            UpdateOrientationUi();
            _ = RefreshPreviewAsync();
        };
        portraitBtn.Click += (_, _) =>
        {
            if (isPortrait) return;
            isPortrait = true;
            UpdateOrientationUi();
            _ = RefreshPreviewAsync();
        };
        bgCombo.SelectionChanged += (_, _) => _ = RefreshPreviewAsync();
        titleBox.TextChanged += (_, _) => _ = RefreshPreviewAsync();
        spacingSlider.ValueChanged += (_, _) => _ = RefreshPreviewAsync();
        cornerSlider.ValueChanged += (_, _) => _ = RefreshPreviewAsync();
        faceCropCheck.Click += (_, _) => _ = RefreshPreviewAsync();
        captionsCheck.Click += (_, _) => _ = RefreshPreviewAsync();

        var dialog = ConfigureWideDialog(new ContentDialog
        {
            Title = $"Auto Collage ({photos.Count} photos)",
            Content = grid,
            PrimaryButtonText = "Save High-Res Collage",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot
        }, maxWidth: 940);

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                dialog.IsPrimaryButtonEnabled = false;
                busyRing.Visibility = Visibility.Visible;
                var (fullBuf, err) = await vm.CreateSuiteService.CreateCollageAsync(inputs, BuildOptions(fullRes: true));
                if (fullBuf is null)
                {
                    vm.StatusText = err ?? "Failed to create collage.";
                    args.Cancel = true;
                    dialog.IsPrimaryButtonEnabled = true;
                    return;
                }

                var destDir = Path.GetDirectoryName(photos[0].FilePath) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                var stem = string.IsNullOrWhiteSpace(titleBox.Text) ? $"Collage_{DateTime.Now:yyyyMMdd_HHmm}" : titleBox.Text.Trim();
                await vm.SaveCreatedPhotoAndIndexAsync(fullBuf, destDir, stem, photos[0]);
            }
            finally
            {
                busyRing.Visibility = Visibility.Collapsed;
                deferral.Complete();
            }
        };

        _ = RefreshPreviewAsync();
        await dialog.ShowAsync();
        previewCts?.Cancel();
        previewCts?.Dispose();
    }

    // ─── 3. PANORAMA STITCHER DIALOG ───

    public static async Task ShowPanoramaDialogAsync(
        XamlRoot xamlRoot,
        MainViewModel vm,
        IReadOnlyList<MediaItem> selectedItems)
    {
        var photos = selectedItems.Where(i => i.MediaType != MediaType.Video).Take(8).ToList();
        if (photos.Count < 2)
        {
            await ShowInfoAsync(xamlRoot, "Panorama Stitcher", "Select 2 to 8 overlapping photos in the gallery to stitch a panorama.");
            return;
        }

        var orientCombo = new ComboBox { Header = "Stitch Direction", Width = 180 };
        orientCombo.Items.Add(new ComboBoxItem { Content = "Horizontal (Left → Right)", Tag = PanoramaOrientation.Horizontal });
        orientCombo.Items.Add(new ComboBoxItem { Content = "Vertical (Top → Bottom)", Tag = PanoramaOrientation.Vertical });
        orientCombo.SelectedIndex = 0;

        var gainCheck = new CheckBox { Content = "Exposure / Gain Compensation", IsChecked = true };
        var autoCropCheck = new CheckBox { Content = "Auto-crop straight edges", IsChecked = true };
        var stitchBtn = new Button { Content = "Re-Stitch Preview" };

        var previewImg = new Image { Stretch = Stretch.Uniform, MaxHeight = 360 };
        var statusLabel = new TextBlock { Text = $"Stitching {photos.Count} photos...", FontSize = 12, Opacity = 0.85 };
        var busyRing = new ProgressRing { IsActive = true, Width = 28, Height = 28 };

        var previewHost = new Grid { Height = 370 };
        previewHost.Children.Add(new Border
        {
            Background = new SolidColorBrush(ColorHelper.FromArgb(255, 16, 16, 19)),
            CornerRadius = new CornerRadius(8),
            Child = previewImg
        });
        previewHost.Children.Add(busyRing);

        var optionsBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, VerticalAlignment = VerticalAlignment.Bottom };
        optionsBar.Children.Add(orientCombo);
        optionsBar.Children.Add(gainCheck);
        optionsBar.Children.Add(autoCropCheck);
        optionsBar.Children.Add(stitchBtn);

        var root = new StackPanel { Spacing = 12, Width = 840 };
        root.Children.Add(optionsBar);
        root.Children.Add(previewHost);
        root.Children.Add(statusLabel);

        var inputs = photos.Select(p => (p.FilePath, p.MediaType)).ToList();
        DecodedImageBuffer? stitchedBuffer = null;

        var dialog = ConfigureWideDialog(new ContentDialog
        {
            Title = $"Panorama Stitcher ({photos.Count} frames)",
            Content = root,
            PrimaryButtonText = "Save Panorama",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            XamlRoot = xamlRoot
        }, maxWidth: 940);

        async Task RunStitchAsync()
        {
            dialog.IsPrimaryButtonEnabled = false;
            stitchBtn.IsEnabled = false;
            busyRing.Visibility = Visibility.Visible;
            statusLabel.Text = $"Aligning & blending {photos.Count} overlapping photos...";

            var opts = new PanoramaOptions
            {
                Orientation = (orientCombo.SelectedItem as ComboBoxItem)?.Tag as PanoramaOrientation? ?? PanoramaOrientation.Horizontal,
                GainCompensation = gainCheck.IsChecked == true,
                AutoCropInscribed = autoCropCheck.IsChecked == true,
                MaxOutputEdgePx = 4800
            };

            var (res, err) = await vm.CreateSuiteService.StitchPanoramaAsync(inputs, opts);
            busyRing.Visibility = Visibility.Collapsed;
            stitchBtn.IsEnabled = true;

            if (res is null)
            {
                statusLabel.Text = err ?? "Could not stitch panorama.";
                return;
            }

            stitchedBuffer = res;
            previewImg.Source = await BufferToWriteableBitmapAsync(res);
            statusLabel.Text = $"Stitched panorama ready: {res.Width:N0} × {res.Height:N0} px (exposure matched & seam feathered).";
            dialog.IsPrimaryButtonEnabled = true;
        }

        stitchBtn.Click += (_, _) => _ = RunStitchAsync();

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            if (stitchedBuffer is null) { args.Cancel = true; return; }
            var deferral = args.GetDeferral();
            try
            {
                var destDir = Path.GetDirectoryName(photos[0].FilePath) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                var stem = $"{Path.GetFileNameWithoutExtension(photos[0].FileName)}_Panorama";
                await vm.SaveCreatedPhotoAndIndexAsync(stitchedBuffer, destDir, stem, photos[0]);
            }
            finally
            {
                deferral.Complete();
            }
        };

        _ = RunStitchAsync();
        await dialog.ShowAsync();
    }

    // ─── 4. PHOTO FUSE DIALOG (Auto-Align + Click-to-Swap Best Faces/Regions) ───

    public static async Task ShowPhotoFuseDialogAsync(
        XamlRoot xamlRoot,
        MainViewModel vm,
        IReadOnlyList<MediaItem> selectedItems)
    {
        var photos = selectedItems.Where(i => i.MediaType != MediaType.Video).Take(6).ToList();
        if (photos.Count < 2)
        {
            await ShowInfoAsync(xamlRoot, "Photo Fuse", "Select 2 to 6 similar shots (e.g., a family group burst) to combine the best faces & expressions.");
            return;
        }

        var baseCombo = new ComboBox { Header = "Base Photo", Width = 220 };
        for (var i = 0; i < photos.Count; i++)
        {
            baseCombo.Items.Add(new ComboBoxItem { Content = $"Frame {i + 1}: {photos[i].FileName}", Tag = i });
        }
        baseCombo.SelectedIndex = 0;

        var donorCombo = new ComboBox { Header = "Replacement Source Frame", Width = 220 };
        for (var i = 0; i < photos.Count; i++)
        {
            donorCombo.Items.Add(new ComboBoxItem { Content = $"Frame {i + 1}: {photos[i].FileName}", Tag = i });
        }
        donorCombo.SelectedIndex = Math.Min(1, photos.Count - 1);

        var radiusSlider = new Slider { Header = "Brush Region Size", Minimum = 4, Maximum = 22, Value = 10, Width = 140 };
        var undoBtn = new Button { Content = "Undo Patch", VerticalAlignment = VerticalAlignment.Bottom };
        var clearBtn = new Button { Content = "Clear All", VerticalAlignment = VerticalAlignment.Bottom };

        var previewImg = new Image { Stretch = Stretch.Uniform, MaxHeight = 420 };
        var busyRing = new ProgressRing { IsActive = true, Width = 28, Height = 28 };
        var statusText = new TextBlock
        {
            Text = "Aligning burst frames...",
            FontSize = 12,
            Opacity = 0.85,
            TextWrapping = TextWrapping.Wrap
        };

        var previewStage = new Grid
        {
            Height = 430,
            Background = new SolidColorBrush(ColorHelper.FromArgb(255, 16, 16, 19)),
            CornerRadius = new CornerRadius(8)
        };
        previewStage.Children.Add(previewImg);
        previewStage.Children.Add(busyRing);

        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        toolbar.Children.Add(baseCombo);
        toolbar.Children.Add(donorCombo);
        toolbar.Children.Add(radiusSlider);
        toolbar.Children.Add(undoBtn);
        toolbar.Children.Add(clearBtn);

        var root = new StackPanel { Spacing = 10, Width = 840 };
        root.Children.Add(toolbar);
        root.Children.Add(previewStage);
        root.Children.Add(statusText);

        var inputs = photos.Select(p => (p.FilePath, p.MediaType)).ToList();
        AlignedPhotoSet? alignedSet = null;
        DecodedImageBuffer? currentComposite = null;
        var patches = new List<PhotoFusePatch>();

        async Task RenderCompositeAsync()
        {
            if (alignedSet is null) return;
            currentComposite = await Task.Run(() => vm.CreateSuiteService.RenderPhotoFuse(alignedSet, patches));
            previewImg.Source = await BufferToWriteableBitmapAsync(currentComposite);
            statusText.Text = patches.Count == 0
                ? "Click on any face or region in the photo to seamlessly swap it from the selected Replacement Source Frame."
                : $"{patches.Count} region {(patches.Count == 1 ? "patch" : "patches")} blended seamlessly. Click again to replace another area, or Save Fused Photo.";
        }

        async Task AlignAllAsync()
        {
            busyRing.Visibility = Visibility.Visible;
            patches.Clear();
            var baseIdx = Math.Max(0, baseCombo.SelectedIndex);
            var (set, err) = await vm.CreateSuiteService.AlignPhotosForFuseAsync(inputs, baseIdx, maxEdgePx: 1400);
            busyRing.Visibility = Visibility.Collapsed;
            if (set is null)
            {
                statusText.Text = err ?? "Alignment failed.";
                return;
            }
            alignedSet = set;
            if (donorCombo.SelectedIndex == baseIdx)
            {
                donorCombo.SelectedIndex = (baseIdx + 1) % photos.Count;
            }
            await RenderCompositeAsync();
        }

        baseCombo.SelectionChanged += (_, _) => _ = AlignAllAsync();
        undoBtn.Click += (_, _) =>
        {
            if (patches.Count == 0) return;
            patches.RemoveAt(patches.Count - 1);
            _ = RenderCompositeAsync();
        };
        clearBtn.Click += (_, _) =>
        {
            patches.Clear();
            _ = RenderCompositeAsync();
        };

        previewStage.PointerPressed += (_, e) =>
        {
            if (alignedSet is null) return;
            var pt = e.GetCurrentPoint(previewImg).Position;
            var aw = previewImg.ActualWidth;
            var ah = previewImg.ActualHeight;
            if (aw <= 2 || ah <= 2 || pt.X < 0 || pt.Y < 0 || pt.X > aw || pt.Y > ah) return;

            var donorIdx = Math.Max(0, donorCombo.SelectedIndex);
            if (donorIdx == alignedSet.BaseIndex)
            {
                statusText.Text = "Choose a different Replacement Source Frame (not the Base Photo) to swap a region.";
                return;
            }

            var r = (float)(radiusSlider.Value / 100.0);
            patches.Add(new PhotoFusePatch(donorIdx, (float)(pt.X / aw), (float)(pt.Y / ah), r, r * 1.15f));
            _ = RenderCompositeAsync();
        };

        var dialog = ConfigureWideDialog(new ContentDialog
        {
            Title = $"Photo Fuse ({photos.Count} frames)",
            Content = root,
            PrimaryButtonText = "Save Fused Photo",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot
        }, maxWidth: 940);

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            if (currentComposite is null) { args.Cancel = true; return; }
            var deferral = args.GetDeferral();
            try
            {
                var destDir = Path.GetDirectoryName(photos[0].FilePath) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                var stem = $"{Path.GetFileNameWithoutExtension(photos[0].FileName)}_Fused";
                await vm.SaveCreatedPhotoAndIndexAsync(currentComposite, destDir, stem, photos[0]);
            }
            finally
            {
                deferral.Complete();
            }
        };

        _ = AlignAllAsync();
        await dialog.ShowAsync();
    }

    // ─── 5. PRINT STUDIO DIALOG (Multi-Layout Templates, Contact Sheets & High-DPI Print PDF) ───

    public static async Task ShowPrintStudioDialogAsync(
        Window owner,
        XamlRoot xamlRoot,
        MainViewModel vm,
        IReadOnlyList<MediaItem> selectedItems)
    {
        var photos = selectedItems.Where(i => i.MediaType != MediaType.Video).ToList();
        if (photos.Count == 0)
        {
            await ShowInfoAsync(xamlRoot, "Print Studio", "Select one or more photos to open Print Studio.");
            return;
        }

        // Load saved non-destructive edit recipes so printed layouts match user edits!
        var printItems = new List<(string FilePath, MediaType MediaType, string FileName, string DateText, PhotoEditRecipe? Recipe)>(photos.Count);
        foreach (var p in photos)
        {
            var recipe = await vm.GetEditRecipeAsync(p.MediaId);
            printItems.Add((p.FilePath, p.MediaType, p.FileName, p.DateTakenLocal.ToString("yyyy-MM-dd"), recipe));
        }

        var templateCombo = new ComboBox { Header = "Print Layout Template", HorizontalAlignment = HorizontalAlignment.Stretch };
        templateCombo.Items.Add(new ComboBoxItem { Content = "Full Page (1 per page)", Tag = PrintLayoutTemplate.FullPage });
        templateCombo.Items.Add(new ComboBoxItem { Content = "5 × 7 in (2 per page)", Tag = PrintLayoutTemplate.TwoUp5x7 });
        templateCombo.Items.Add(new ComboBoxItem { Content = "4 × 6 in (2 per page)", Tag = PrintLayoutTemplate.TwoUp4x6 });
        templateCombo.Items.Add(new ComboBoxItem { Content = "3.5 × 5 in (4 per page)", Tag = PrintLayoutTemplate.FourUp35x5 });
        templateCombo.Items.Add(new ComboBoxItem { Content = "Wallet 2.5 × 3.5 in (9 per page)", Tag = PrintLayoutTemplate.Wallet9Up });
        templateCombo.Items.Add(new ComboBoxItem { Content = "Contact Sheet (4 × 5 grid)", Tag = PrintLayoutTemplate.ContactSheet4x5 });
        templateCombo.Items.Add(new ComboBoxItem { Content = "Contact Sheet (5 × 7 grid)", Tag = PrintLayoutTemplate.ContactSheet5x7 });
        templateCombo.SelectedIndex = 0;

        var paperCombo = new ComboBox { Header = "Paper Size", HorizontalAlignment = HorizontalAlignment.Stretch };
        paperCombo.Items.Add(new ComboBoxItem { Content = "US Letter (8.5 × 11 in)", Tag = PrintPaperSize.Letter85x11 });
        paperCombo.Items.Add(new ComboBoxItem { Content = "4 × 6 in Photo Paper", Tag = PrintPaperSize.Photo4x6 });
        paperCombo.Items.Add(new ComboBoxItem { Content = "5 × 7 in Photo Paper", Tag = PrintPaperSize.Photo5x7 });
        paperCombo.Items.Add(new ComboBoxItem { Content = "A4 (210 × 297 mm)", Tag = PrintPaperSize.A4 });
        paperCombo.SelectedIndex = 0;

        var orientCombo = new ComboBox { Header = "Orientation", HorizontalAlignment = HorizontalAlignment.Stretch };
        orientCombo.Items.Add(new ComboBoxItem { Content = "Portrait", Tag = false });
        orientCombo.Items.Add(new ComboBoxItem { Content = "Landscape", Tag = true });
        orientCombo.SelectedIndex = 0;

        var copiesBox = new NumberBox
        {
            Header = "Copies of Each Photo",
            Value = 1,
            Minimum = 1,
            Maximum = 20,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
        };

        var fitCropCheck = new CheckBox { Content = "Fit picture to frame (crop edges)", IsChecked = true };
        var showNameCheck = new CheckBox { Content = "Print file names", IsChecked = false };
        var showDateCheck = new CheckBox { Content = "Print date taken", IsChecked = false };

        var previewImg = new Image { Stretch = Stretch.Uniform, MaxHeight = 430 };
        var busyRing = new ProgressRing { IsActive = true, Width = 26, Height = 26, Visibility = Visibility.Collapsed };
        var pageLabel = new TextBlock { Text = "Page 1 of 1", VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        var prevPageBtn = new Button { Content = "◀ Prev", FontSize = 12 };
        var nextPageBtn = new Button { Content = "Next ▶", FontSize = 12 };

        var previewBox = new Grid
        {
            Height = 440,
            Background = new SolidColorBrush(ColorHelper.FromArgb(255, 34, 34, 38)),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14)
        };
        previewBox.Children.Add(previewImg);
        previewBox.Children.Add(busyRing);

        var pageNav = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Spacing = 12 };
        pageNav.Children.Add(prevPageBtn);
        pageNav.Children.Add(pageLabel);
        pageNav.Children.Add(nextPageBtn);

        var leftCol = new StackPanel { Spacing = 8 };
        leftCol.Children.Add(previewBox);
        leftCol.Children.Add(pageNav);

        var rightCol = new StackPanel { Spacing = 8, Width = 250 };
        rightCol.Children.Add(templateCombo);
        rightCol.Children.Add(paperCombo);
        rightCol.Children.Add(orientCombo);
        rightCol.Children.Add(copiesBox);
        rightCol.Children.Add(fitCropCheck);
        rightCol.Children.Add(showNameCheck);
        rightCol.Children.Add(showDateCheck);

        var grid = new Grid { ColumnSpacing = 16, Width = 840 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(leftCol, 0);
        Grid.SetColumn(rightCol, 1);
        grid.Children.Add(leftCol);
        grid.Children.Add(rightCol);

        var currentPage = 0;

        PrintStudioOptions BuildOpts() => new()
        {
            Template = (templateCombo.SelectedItem as ComboBoxItem)?.Tag as PrintLayoutTemplate? ?? PrintLayoutTemplate.FullPage,
            PaperSize = (paperCombo.SelectedItem as ComboBoxItem)?.Tag as PrintPaperSize? ?? PrintPaperSize.Letter85x11,
            Landscape = (orientCombo.SelectedItem as ComboBoxItem)?.Tag as bool? ?? false,
            CropToFill = fitCropCheck.IsChecked == true,
            CopiesPerPhoto = double.IsNaN(copiesBox.Value) ? 1 : Math.Clamp((int)copiesBox.Value, 1, 20),
            ShowFileName = showNameCheck.IsChecked == true,
            ShowDateTaken = showDateCheck.IsChecked == true,
            Dpi = 300
        };

        CancellationTokenSource? prevCts = null;
        async Task RefreshPreviewAsync()
        {
            prevCts?.Cancel();
            prevCts?.Dispose();
            prevCts = new CancellationTokenSource();
            var ct = prevCts.Token;

            var opts = BuildOpts();
            var totalPages = Math.Max(1, vm.PrintStudioService.GetPageCount(printItems.Count, opts));
            currentPage = Math.Clamp(currentPage, 0, totalPages - 1);
            pageLabel.Text = $"Page {currentPage + 1} of {totalPages}";
            prevPageBtn.IsEnabled = currentPage > 0;
            nextPageBtn.IsEnabled = currentPage + 1 < totalPages;

            busyRing.Visibility = Visibility.Visible;
            try
            {
                var buf = await vm.PrintStudioService.RenderPreviewPageAsync(printItems, opts, currentPage, 880, ct);
                if (!ct.IsCancellationRequested && buf is not null)
                {
                    previewImg.Source = await BufferToWriteableBitmapAsync(buf);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (!ct.IsCancellationRequested) busyRing.Visibility = Visibility.Collapsed;
            }
        }

        templateCombo.SelectionChanged += (_, _) => { currentPage = 0; _ = RefreshPreviewAsync(); };
        paperCombo.SelectionChanged += (_, _) => { currentPage = 0; _ = RefreshPreviewAsync(); };
        orientCombo.SelectionChanged += (_, _) => _ = RefreshPreviewAsync();
        copiesBox.ValueChanged += (_, _) => { currentPage = 0; _ = RefreshPreviewAsync(); };
        fitCropCheck.Click += (_, _) => _ = RefreshPreviewAsync();
        showNameCheck.Click += (_, _) => _ = RefreshPreviewAsync();
        showDateCheck.Click += (_, _) => _ = RefreshPreviewAsync();
        prevPageBtn.Click += (_, _) => { if (currentPage > 0) { currentPage--; _ = RefreshPreviewAsync(); } };
        nextPageBtn.Click += (_, _) => { currentPage++; _ = RefreshPreviewAsync(); };

        var dialog = ConfigureWideDialog(new ContentDialog
        {
            Title = $"Print Studio ({photos.Count:N0} {(photos.Count == 1 ? "photo" : "photos")})",
            Content = grid,
            PrimaryButtonText = "Print (Open Print Sheet)",
            SecondaryButtonText = "Save Print PDF...",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot
        }, maxWidth: 940);

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                busyRing.Visibility = Visibility.Visible;
                var tmpPdf = Path.Combine(Path.GetTempPath(), $"WinPic_Print_{DateTime.Now:yyyyMMdd_HHmmss}.pdf");
                var (pdfPath, err) = await vm.PrintStudioService.ExportPrintPdfAsync(printItems, BuildOpts(), tmpPdf);
                if (string.IsNullOrEmpty(pdfPath))
                {
                    vm.StatusText = err ?? "Failed to generate print sheet.";
                    args.Cancel = true;
                    return;
                }

                // Open the generated 300-DPI print-ready PDF in the system print viewer / default handler
                Process.Start(new ProcessStartInfo(pdfPath) { UseShellExecute = true });
                vm.StatusText = $"Generated 300-DPI print layout ({Path.GetFileName(pdfPath)}) ready to print.";
            }
            catch (Exception ex)
            {
                vm.StatusText = $"Print error: {ex.Message}";
            }
            finally
            {
                busyRing.Visibility = Visibility.Collapsed;
                deferral.Complete();
            }
        };

        dialog.SecondaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                var picker = new FileSavePicker { SuggestedFileName = $"WinPic_Print_{DateTime.Now:yyyyMMdd}" };
                picker.FileTypeChoices.Add("Print-Ready PDF", new List<string> { ".pdf" });
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(owner));
                var file = await picker.PickSaveFileAsync();
                if (file is null) { args.Cancel = true; return; }

                busyRing.Visibility = Visibility.Visible;
                var (pdfPath, err) = await vm.PrintStudioService.ExportPrintPdfAsync(printItems, BuildOpts(), file.Path);
                vm.StatusText = !string.IsNullOrEmpty(pdfPath)
                    ? $"Saved 300-DPI Print PDF to {pdfPath}"
                    : $"Save Print PDF failed: {err}";
            }
            finally
            {
                busyRing.Visibility = Visibility.Collapsed;
                deferral.Complete();
            }
        };

        _ = RefreshPreviewAsync();
        await dialog.ShowAsync();
        prevCts?.Cancel();
        prevCts?.Dispose();
    }

    private static string FormatEta(TimeSpan remaining)
    {
        if (remaining.TotalSeconds < 1) return "< 1s";
        if (remaining.TotalHours >= 1)
            return $"{(int)remaining.TotalHours}h {remaining.Minutes}m";
        if (remaining.TotalMinutes >= 1)
            return $"{remaining.Minutes}m {remaining.Seconds}s";
        return $"{Math.Ceiling(remaining.TotalSeconds):0}s";
    }

    private static async Task ShowInfoAsync(XamlRoot xamlRoot, string title, string message)
    {
        var dlg = new ContentDialog
        {
            Title = title,
            Content = message,
            CloseButtonText = "OK",
            XamlRoot = xamlRoot
        };
        await dlg.ShowAsync();
    }
}
