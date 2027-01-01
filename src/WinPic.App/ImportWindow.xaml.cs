using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using WinPic.App.Controls;
using WinPic.App.ViewModels;
using WinPic.Core.Abstractions;
using WinPic.Core.Caching;
using WinPic.Core.Models;
using WinPic.Core.Services;
using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;

namespace WinPic.App;

public sealed partial class ImportWindow : Window
{
    private static readonly (TimeSpan Gap, string Label)[] GapPresets =
    [
        (TimeSpan.FromMinutes(15), "15 min"),
        (TimeSpan.FromMinutes(30), "30 min"),
        (TimeSpan.FromHours(1), "1 hour"),
        (TimeSpan.FromHours(2), "2 hours"),
        (TimeSpan.FromHours(4), "4 hours"),
        (TimeSpan.FromHours(8), "8 hours"),
        (TimeSpan.FromDays(1), "1 day"),
        (TimeSpan.FromDays(3), "3 days"),
        (TimeSpan.FromDays(7), "1 week"),
        (TimeSpan.FromDays(30), "1 month"),
        (TimeSpan.FromDays(9999), "1 group")
    ];

    private readonly MainViewModel _vm;
    private readonly IImageDecoder _imageDecoder;
    private readonly IImportSuggestionService? _suggestionService;
    private readonly BoundedLruCache<string, byte[]> _thumbBytesCache = new(64L * 1024 * 1024);
    private readonly BoundedLruCache<string, byte[]> _headerBytesCache = new(16L * 1024 * 1024);
    private readonly Dictionary<ImportSessionGroup, ImportGroupSuggestions> _suggestionsCache = new();
    private readonly Dictionary<ImportSessionGroup, Action<ImportGroupSuggestions>> _activeSuggestionRenderers = new();

    private IReadOnlyList<PortableDeviceInfo> _connectedDevices = [];
    private IReadOnlyList<ImportFileCandidate> _allCandidates = [];
    private List<ImportSessionGroup> _groups = [];
    private IDisposable? _activePortableSession;
    private string? _activePortableDeviceId;

    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _suggestionsCts;
    private CancellationTokenSource? _importCts;
    private bool _isImporting;

    // Import Options (configurable via "More options" matching Windows Photo Gallery)
    private string _destinationRoot = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
    private ImportFolderNamePattern _folderNamePattern = ImportFolderNamePattern.DateTakenPlusName;
    private ImportFileNamePattern _fileNamePattern = ImportFileNamePattern.OriginalFileName;
    private bool _skipDuplicates = true;
    private bool _autoRotatePhotos = true;
    private bool _deleteFromDeviceAfterImport;

    public ImportWindow(MainViewModel viewModel, IImageDecoder imageDecoder, IImportSuggestionService? suggestionService = null)
    {
        _vm = viewModel;
        _imageDecoder = imageDecoder;
        _suggestionService = suggestionService;
        InitializeComponent();

        SystemBackdrop = new MicaBackdrop();
        try
        {
            var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
            if (File.Exists(icoPath)) AppWindow.SetIcon(icoPath);
        }
        catch { }
        try { AppWindow.Resize(new SizeInt32(1160, 760)); } catch { }

        RefreshConnectedDevices();
        SourceModeCombo.SelectedIndex = _connectedDevices.Count > 0 ? 0 : 1;
        UpdateSourceModeUi();
        UpdateDestinationLabel();

        Closed += OnWindowClosed;

        // Auto-scan immediately if a USB phone/camera is already attached!
        if (_connectedDevices.Count > 0)
        {
            _ = ScanSelectedSourceAsync();
        }
    }

    private void RefreshConnectedDevices()
    {
        _connectedDevices = _vm.ImportService.GetConnectedPortableDevices();
        DeviceCombo.Items.Clear();
        foreach (var dev in _connectedDevices)
        {
            DeviceCombo.Items.Add(dev.DisplayName);
        }
        if (_connectedDevices.Count > 0)
        {
            DeviceCombo.SelectedIndex = 0;
        }
    }

    private void UpdateSourceModeUi()
    {
        var isDevice = SourceModeCombo.SelectedIndex == 0;
        DeviceSourceRow.Visibility = isDevice ? Visibility.Visible : Visibility.Collapsed;
        FolderSourceRow.Visibility = isDevice ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateDestinationLabel()
    {
        var rotText = _autoRotatePhotos ? "Auto-rotate ON" : "Auto-rotate OFF";
        DestinationPreviewText.Text = $"Import to: {_destinationRoot}  ·  {rotText}";
    }

    private void OnSourceModeChanged(object sender, SelectionChangedEventArgs e) => UpdateSourceModeUi();

    private void OnRefreshDevicesClicked(object sender, RoutedEventArgs e)
    {
        RefreshConnectedDevices();
        ScanStatusText.Text = _connectedDevices.Count > 0
            ? $"Found {_connectedDevices.Count} device(s)."
            : "No USB device found. Unlock phone and tap Trust.";
    }

    private async void OnBrowseFolderClicked(object sender, RoutedEventArgs e)
    {
        var path = await PickFolderAsync();
        if (!string.IsNullOrEmpty(path))
        {
            FolderPathBox.Text = path;
            await ScanSelectedSourceAsync();
        }
    }

    private async void OnScanClicked(object sender, RoutedEventArgs e)
    {
        await ScanSelectedSourceAsync();
    }

    private async Task ScanSelectedSourceAsync()
    {
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = new CancellationTokenSource();
        var ct = _scanCts.Token;

        ReleasePortableSession();
        _thumbBytesCache.Clear();
        _headerBytesCache.Clear();
        _suggestionsCache.Clear();
        _activeSuggestionRenderers.Clear();
        CancelSuggestionsBatch();

        var isDevice = SourceModeCombo.SelectedIndex == 0;
        string sourceLabel;
        string sourceKey;

        if (isDevice)
        {
            if (DeviceCombo.SelectedIndex < 0 || DeviceCombo.SelectedIndex >= _connectedDevices.Count)
            {
                ScanStatusText.Text = "Connect a phone/camera and click Refresh.";
                return;
            }
            var dev = _connectedDevices[DeviceCombo.SelectedIndex];
            sourceLabel = dev.DisplayName;
            sourceKey = dev.DeviceId;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(FolderPathBox.Text) || !Directory.Exists(FolderPathBox.Text))
            {
                ScanStatusText.Text = "Choose a valid folder or SD card first.";
                return;
            }
            sourceLabel = Path.GetFileName(FolderPathBox.Text);
            sourceKey = FolderPathBox.Text;
        }

        ScanRing.IsActive = true;
        ScanRing.Visibility = Visibility.Visible;
        ScanDeviceBtn.IsEnabled = false;
        ScanFolderBtn.IsEnabled = false;
        ImportBtn.IsEnabled = false;
        ScanStatusText.Text = $"Scanning {sourceLabel}...";
        EmptyHintTitle.Text = $"Scanning {sourceLabel}...";

        try
        {
            var progress = new Progress<string>(msg => ScanStatusText.Text = msg);
            _allCandidates = isDevice
                ? await _vm.ImportService.DiscoverDeviceCandidatesAsync(sourceKey, progress, ct)
                : await _vm.ImportService.DiscoverFolderCandidatesAsync(sourceKey, progress, ct);

            if (ct.IsCancellationRequested) return;

            if (isDevice && _allCandidates.Count > 0)
            {
                _activePortableDeviceId = sourceKey;
                _activePortableSession = _vm.ImportService.TryOpenPortableSession(sourceKey);
            }

            RebuildGroupsFromSlider();

            ScanStatusText.Text = _allCandidates.Count > 0
                ? $"Ready ({_allCandidates.Count:N0} items)"
                : "No photos or videos found.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ScanStatusText.Text = $"Scan error: {ex.Message}";
            EmptyHintTitle.Text = $"Unable to scan {sourceLabel}: {ex.Message}";
        }
        finally
        {
            ScanRing.IsActive = false;
            ScanRing.Visibility = Visibility.Collapsed;
            ScanDeviceBtn.IsEnabled = true;
            ScanFolderBtn.IsEnabled = true;
        }
    }

    private void RebuildGroupsFromSlider()
    {
        var idx = Math.Clamp((int)GroupGapSlider.Value, 0, GapPresets.Length - 1);
        var (gap, label) = GapPresets[idx];
        GroupGapLabel.Text = label;

        _suggestionsCache.Clear();
        _groups = MediaImportService.GroupCandidatesByGap(_allCandidates, gap, newestFirst: true);
        RefreshGroupsListView(restartSuggestions: true);
    }

    private void RefreshGroupsListView(bool restartSuggestions = false)
    {
        _activeSuggestionRenderers.Clear();
        GroupsListView.ItemsSource = null;

        if (_groups.Count == 0)
        {
            EmptyScanHint.Visibility = Visibility.Visible;
            GroupsListView.Visibility = Visibility.Collapsed;
            CancelSuggestionsBatch();
        }
        else
        {
            EmptyScanHint.Visibility = Visibility.Collapsed;
            GroupsListView.Visibility = Visibility.Visible;
            GroupsListView.ItemsSource = _groups.ToList();

            if (restartSuggestions)
            {
                StartBatchSuggestionsGeneration();
            }
        }

        UpdateSelectionSummary();
    }

    private void UpdateSelectionSummary()
    {
        var selectedItems = _groups.Sum(g => g.SelectedCount);
        var selectedGroups = _groups.Count(g => g.SelectedCount > 0);
        var totalItems = _allCandidates.Count;
        var hasGroups = _groups.Count > 0;

        ExpandAllBtn.IsEnabled = hasGroups;
        CollapseAllBtn.IsEnabled = hasGroups;

        if (totalItems == 0)
        {
            SelectionSummaryText.Text = "No items loaded yet.";
            SelectAllCheckBox.IsChecked = false;
            ImportBtn.IsEnabled = false;
            return;
        }

        SelectionSummaryText.Text = $"{selectedItems:N0} items selected in {selectedGroups:N0} groups (of {totalItems:N0} total)";
        ImportBtn.IsEnabled = !_isImporting && selectedItems > 0;

        if (selectedItems == 0) SelectAllCheckBox.IsChecked = false;
        else if (selectedItems == totalItems) SelectAllCheckBox.IsChecked = true;
        else SelectAllCheckBox.IsChecked = null;
    }

    private void OnGroupGapSliderChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (GroupGapLabel is null) return;
        var idx = Math.Clamp((int)e.NewValue, 0, GapPresets.Length - 1);
        GroupGapLabel.Text = GapPresets[idx].Label;

        if (_allCandidates.Count > 0)
        {
            RebuildGroupsFromSlider();
        }
    }

    private void OnSelectAllClicked(object sender, RoutedEventArgs e)
    {
        if (_allCandidates.Count == 0) return;
        var selectAll = SelectAllCheckBox.IsChecked == true;
        foreach (var c in _allCandidates)
        {
            c.IsSelected = selectAll;
        }
        RefreshGroupsListView();
    }

    private void OnExpandAllClicked(object sender, RoutedEventArgs e)
    {
        if (_groups.Count == 0) return;
        foreach (var g in _groups)
        {
            g.IsExpanded = true;
        }
        RefreshGroupsListView(restartSuggestions: false);
    }

    private void OnCollapseAllClicked(object sender, RoutedEventArgs e)
    {
        if (_groups.Count == 0) return;
        foreach (var g in _groups)
        {
            g.IsExpanded = false;
        }
        RefreshGroupsListView(restartSuggestions: false);
    }

    private void OnGroupContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue) return;
        if (args.Item is not ImportSessionGroup group) return;
        if (args.ItemContainer.ContentTemplateRoot is not Border rootBorder) return;
        if (rootBorder.Child is not Grid host) return;

        var groupIdx = args.ItemIndex;
        BuildGroupCardVisual(host, group, groupIdx);
    }

    private void BuildGroupCardVisual(Grid host, ImportSessionGroup group, int groupIndex)
    {
        host.Children.Clear();
        host.RowDefinitions.Clear();
        host.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        host.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // --- Header Row ---
        var headerGrid = new Grid { ColumnSpacing = 12 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Checkbox
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Cover Stack
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // Name/Date/Tags
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Merge + Expand

        // 1. Group Checkbox (3-state)
        var groupCheck = new CheckBox
        {
            IsThreeState = true,
            MinWidth = 28,
            VerticalAlignment = VerticalAlignment.Center
        };
        void SyncGroupCheckbox()
        {
            var sel = group.SelectedCount;
            groupCheck.IsChecked = sel == 0 ? false : (sel == group.Files.Count ? true : null);
        }
        SyncGroupCheckbox();

        // 2. Stacked Cover Thumbnail Preview (auto-rotated!)
        var coverContainer = new Grid { Width = 86, Height = 68, VerticalAlignment = VerticalAlignment.Center };
        if (group.Files.Count > 1)
        {
            coverContainer.Children.Add(new Border
            {
                Width = 74,
                Height = 58,
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(Microsoft.UI.Colors.DimGray) { Opacity = 0.35 },
                RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5),
                RenderTransform = new RotateTransform { Angle = 5 }
            });
        }
        var coverBorder = new Border
        {
            Width = 76,
            Height = 60,
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Black) { Opacity = 0.25 }
        };
        var coverImage = new Image { Stretch = Stretch.UniformToFill };
        coverBorder.Child = coverImage;
        coverContainer.Children.Add(coverBorder);

        if (group.Files.Count > 0)
        {
            _ = LoadCoverImageAsync(group.Files[0], coverImage);
        }

        // 3. Inline Name, Date Range, and Per-Group Tags
        var infoStack = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };

        var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        nameRow.Children.Add(new FontIcon { Glyph = "\uE8B7", FontSize = 14, Opacity = 0.75, VerticalAlignment = VerticalAlignment.Center });
        var nameBox = new TextBox
        {
            PlaceholderText = "Enter a name",
            Text = group.CustomName,
            Width = 280
        };
        nameBox.TextChanged += (_, _) => group.CustomName = nameBox.Text;
        nameRow.Children.Add(nameBox);

        var dateText = new TextBlock
        {
            Text = $"{group.TimeRangeDisplay}  ·  {group.SelectedCount} of {group.Files.Count} selected",
            FontSize = 12,
            Opacity = 0.8,
            Margin = new Thickness(20, 0, 0, 0)
        };

        var tagsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        tagsRow.Children.Add(new FontIcon { Glyph = "\uE8EC", FontSize = 13, Opacity = 0.75, VerticalAlignment = VerticalAlignment.Center });
        var tagsBox = new AutoSuggestBox
        {
            PlaceholderText = "Add tags (comma-separated, e.g. Travel/Hawaii, Family)",
            Text = group.TagsText,
            Width = 340,
            UpdateTextOnSelect = false
        };
        tagsBox.TextChanged += (s, args) =>
        {
            group.TagsText = s.Text;
            if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
            {
                s.ItemsSource = TagSuggestionHelper.GetSuggestions(
                    s.Text,
                    _vm.TagHierarchy,
                    alreadyAppliedTags: null,
                    commaSeparated: true);
            }
        };
        tagsBox.QuerySubmitted += (s, args) =>
        {
            if (args.ChosenSuggestion is string chosen)
            {
                var updated = TagSuggestionHelper.ApplyCommaSeparatedSuggestion(s.Text, chosen);
                s.Text = updated;
                group.TagsText = updated;
                s.ItemsSource = null;
            }
        };
        tagsRow.Children.Add(tagsBox);

        // 3b. Name Suggestions (directly under the Name field) + per-group Working Indicator
        var nameSuggestionsHost = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Margin = new Thickness(20, 2, 0, 2),
            Visibility = Visibility.Collapsed
        };

        // 3c. Tag Suggestions (directly under the Tags field, wrapping cleanly across rows)
        var tagSuggestionsHost = new StackPanel
        {
            Spacing = 4,
            Margin = new Thickness(20, 2, 0, 0),
            Visibility = Visibility.Collapsed
        };

        infoStack.Children.Add(nameRow);
        infoStack.Children.Add(nameSuggestionsHost);
        infoStack.Children.Add(dateText);
        infoStack.Children.Add(tagsRow);
        infoStack.Children.Add(tagSuggestionsHost);

        void ShowGroupWorkingIndicator()
        {
            nameSuggestionsHost.Children.Clear();
            nameSuggestionsHost.Visibility = Visibility.Visible;
            nameSuggestionsHost.Children.Add(new ProgressRing
            {
                Width = 12,
                Height = 12,
                IsActive = true,
                VerticalAlignment = VerticalAlignment.Center
            });
            nameSuggestionsHost.Children.Add(new TextBlock
            {
                Text = "Generating suggestions...",
                FontSize = 11,
                Opacity = 0.65,
                VerticalAlignment = VerticalAlignment.Center
            });
            tagSuggestionsHost.Children.Clear();
            tagSuggestionsHost.Visibility = Visibility.Collapsed;
        }

        void RenderSuggestions(ImportGroupSuggestions s)
        {
            // Render Name suggestions directly under the Name field
            nameSuggestionsHost.Children.Clear();
            if (s.NameSuggestions.Count > 0)
            {
                nameSuggestionsHost.Visibility = Visibility.Visible;
                nameSuggestionsHost.Children.Add(new TextBlock
                {
                    Text = "Suggested names:",
                    FontSize = 11,
                    Opacity = 0.65,
                    VerticalAlignment = VerticalAlignment.Center
                });

                foreach (var nameChip in s.NameSuggestions.Take(4))
                {
                    var chip = nameChip;
                    var btn = new Button
                    {
                        Content = chip.DisplayLabel,
                        FontSize = 11,
                        Padding = new Thickness(7, 2, 7, 2)
                    };
                    ToolTipService.SetToolTip(btn, $"Set group name to \"{chip.Text}\"" + (string.IsNullOrEmpty(chip.Reason) ? "" : $"\n({chip.Reason})"));
                    btn.Click += (_, _) =>
                    {
                        nameBox.Text = chip.Text;
                        group.CustomName = chip.Text;
                    };
                    nameSuggestionsHost.Children.Add(btn);
                }
            }
            else
            {
                nameSuggestionsHost.Visibility = Visibility.Collapsed;
            }

            // Render Tag suggestions directly under the Tags field (wrapped neatly in rows of up to 4 chips)
            tagSuggestionsHost.Children.Clear();
            if (s.TagSuggestions.Count > 0)
            {
                tagSuggestionsHost.Visibility = Visibility.Visible;
                const int chipsPerRow = 4;
                var tagsToShow = s.TagSuggestions.Take(8).ToList();

                for (var r = 0; r < tagsToShow.Count; r += chipsPerRow)
                {
                    var chipRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                    if (r == 0)
                    {
                        chipRow.Children.Add(new TextBlock
                        {
                            Text = "Suggested tags:",
                            FontSize = 11,
                            Opacity = 0.65,
                            VerticalAlignment = VerticalAlignment.Center
                        });
                    }

                    foreach (var tagChip in tagsToShow.Skip(r).Take(chipsPerRow))
                    {
                        var chip = tagChip;
                        var btn = new Button
                        {
                            Content = $"+ {chip.DisplayLabel}",
                            FontSize = 11,
                            Padding = new Thickness(7, 2, 7, 2)
                        };
                        ToolTipService.SetToolTip(btn, $"Add tag \"{chip.Text}\"" + (string.IsNullOrEmpty(chip.Reason) ? "" : $"\n({chip.Reason})"));
                        btn.Click += (_, _) =>
                        {
                            var currentTags = group.TagsText.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                            if (!currentTags.Contains(chip.Text, StringComparer.OrdinalIgnoreCase))
                            {
                                var updated = string.IsNullOrWhiteSpace(group.TagsText)
                                    ? chip.Text
                                    : $"{group.TagsText.TrimEnd(' ', ',', ';')}, {chip.Text}";
                                tagsBox.Text = updated;
                                group.TagsText = updated;
                            }
                        };
                        chipRow.Children.Add(btn);
                    }

                    tagSuggestionsHost.Children.Add(chipRow);
                }
            }
            else
            {
                tagSuggestionsHost.Visibility = Visibility.Collapsed;
            }
        }

        if (_suggestionService is not null && _vm.SettingsService.Current.EnableSmartImportSuggestions)
        {
            _activeSuggestionRenderers[group] = RenderSuggestions;
            if (_suggestionsCache.TryGetValue(group, out var cachedSuggestions))
            {
                RenderSuggestions(cachedSuggestions);
            }
            else
            {
                ShowGroupWorkingIndicator();
            }
        }

        // 4. Right Controls (Merge with above + View all N items / Expand chevron)
        var rightStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        if (groupIndex > 0)
        {
            var mergeBtn = new Button
            {
                Content = "Merge ↑",
                FontSize = 11,
                Padding = new Thickness(8, 4, 8, 4)
            };
            ToolTipService.SetToolTip(mergeBtn, "Merge this group into the group above");
            mergeBtn.Click += (_, _) =>
            {
                if (MediaImportService.MergeWithPreviousGroup(_groups, groupIndex))
                {
                    _suggestionsCache.Remove(_groups[Math.Max(0, groupIndex - 1)]);
                    RefreshGroupsListView(restartSuggestions: true);
                }
            };
            rightStack.Children.Add(mergeBtn);
        }

        var toggleExpandBtn = new HyperlinkButton
        {
            Content = group.IsExpanded ? "Hide items ▲" : $"View all {group.Files.Count} items ▼",
            FontSize = 12
        };
        rightStack.Children.Add(toggleExpandBtn);

        Grid.SetColumn(groupCheck, 0);
        Grid.SetColumn(coverContainer, 1);
        Grid.SetColumn(infoStack, 2);
        Grid.SetColumn(rightStack, 3);
        headerGrid.Children.Add(groupCheck);
        headerGrid.Children.Add(coverContainer);
        headerGrid.Children.Add(infoStack);
        headerGrid.Children.Add(rightStack);

        Grid.SetRow(headerGrid, 0);
        host.Children.Add(headerGrid);

        // --- Expanded Virtualized Media Grid ---
        var expandedHost = new Border
        {
            Margin = new Thickness(34, 10, 0, 2),
            Visibility = group.IsExpanded ? Visibility.Visible : Visibility.Collapsed
        };

        var activeTiles = new List<ImportMediaTile>();

        void PopulateExpandedGrid()
        {
            if (expandedHost.Child is not null) return;

            var repeater = new ItemsRepeater
            {
                ItemsSource = group.Files,
                Layout = new UniformGridLayout
                {
                    MinItemWidth = 118,
                    MinItemHeight = 104,
                    MinRowSpacing = 4,
                    MinColumnSpacing = 4
                }
            };

            repeater.ElementPrepared += (_, e) =>
            {
                if (e.Index < 0 || e.Index >= group.Files.Count) return;
                if (e.Element is not ImportMediaTile tile) return;

                var candidate = group.Files[e.Index];
                tile.Bind(candidate, e.Index, LoadAutoRotatedThumbnailBytesAsync);
                tile.SelectionToggled += _ =>
                {
                    SyncGroupCheckbox();
                    dateText.Text = $"{group.TimeRangeDisplay}  ·  {group.SelectedCount} of {group.Files.Count} selected";
                    UpdateSelectionSummary();
                };
                tile.SplitRequested += splitIdx =>
                {
                    if (MediaImportService.SplitGroupAt(_groups, groupIndex, splitIdx))
                    {
                        _suggestionsCache.Remove(group);
                        RefreshGroupsListView(restartSuggestions: true);
                    }
                };
                activeTiles.Add(tile);
            };

            repeater.ElementClearing += (_, e) =>
            {
                if (e.Element is ImportMediaTile tile)
                {
                    activeTiles.Remove(tile);
                    tile.Reset();
                }
            };

            repeater.ItemTemplate = CreateTileTemplate();
            expandedHost.Child = repeater;
        }

        if (group.IsExpanded)
        {
            PopulateExpandedGrid();
        }

        groupCheck.Click += (_, _) =>
        {
            var check = groupCheck.IsChecked == true;
            foreach (var f in group.Files) f.IsSelected = check;
            foreach (var t in activeTiles) t.SyncCheckState();
            dateText.Text = $"{group.TimeRangeDisplay}  ·  {group.SelectedCount} of {group.Files.Count} selected";
            UpdateSelectionSummary();
        };

        toggleExpandBtn.Click += (_, _) =>
        {
            group.IsExpanded = !group.IsExpanded;
            expandedHost.Visibility = group.IsExpanded ? Visibility.Visible : Visibility.Collapsed;
            toggleExpandBtn.Content = group.IsExpanded ? "Hide items ▲" : $"View all {group.Files.Count} items ▼";
            if (group.IsExpanded)
            {
                PopulateExpandedGrid();
            }
            UpdateSelectionSummary();
        };

        Grid.SetRow(expandedHost, 1);
        host.Children.Add(expandedHost);
    }

    private static DataTemplate CreateTileTemplate()
    {
        return (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            """
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                          xmlns:controls="using:WinPic.App.Controls">
                <controls:ImportMediaTile />
            </DataTemplate>
            """);
    }

    private async Task LoadCoverImageAsync(ImportFileCandidate candidate, Image targetImage)
    {
        try
        {
            var bytes = await Task.Run(() => LoadAutoRotatedThumbnailBytesAsync(candidate, CancellationToken.None)).ConfigureAwait(false);
            if (bytes is null or { Length: 0 }) return;

            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, async () =>
            {
                try
                {
                    using var ras = new InMemoryRandomAccessStream();
                    await ras.WriteAsync(bytes.AsBuffer());
                    ras.Seek(0);
                    var bmp = new BitmapImage { DecodePixelWidth = 140, DecodePixelType = DecodePixelType.Logical };
                    await bmp.SetSourceAsync(ras);
                    targetImage.Source = bmp;
                }
                catch { }
            });
        }
        catch { }
    }

    private async Task<byte[]?> LoadAutoRotatedThumbnailBytesAsync(ImportFileCandidate candidate, CancellationToken ct)
    {
        if (_thumbBytesCache.TryGet(candidate.SourcePath, out var cached))
        {
            return cached;
        }

        byte[]? normalized = null;
        if (!string.IsNullOrEmpty(candidate.PortableDeviceId) && !string.IsNullOrEmpty(candidate.PortableObjectId))
        {
            if (_activePortableSession is not null && string.Equals(_activePortableDeviceId, candidate.PortableDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                var rawThumb = await _vm.ImportService.TryReadPortableThumbnailAsync(_activePortableSession, candidate.PortableObjectId, ct).ConfigureAwait(false);
                if (rawThumb is { Length: > 0 })
                {
                    // Auto-rotate iPhone EXIF-oriented thumbnails so portrait photos render upright!
                    normalized = _autoRotatePhotos
                        ? _imageDecoder.NormalizeEncodedThumbnailOrientation(rawThumb, 200)
                        : rawThumb;
                }
            }
        }
        else if (File.Exists(candidate.SourcePath))
        {
            normalized = await _imageDecoder.DecodeThumbnailWebpAsync(candidate.SourcePath, candidate.MediaType, 200, ct).ConfigureAwait(false);
        }

        if (normalized is { Length: > 0 })
        {
            _thumbBytesCache.Set(candidate.SourcePath, normalized, normalized.Length);
        }
        return normalized;
    }

    private async Task<byte[]?> LoadHeaderBytesAsync(ImportFileCandidate candidate, CancellationToken ct)
    {
        if (_headerBytesCache.TryGet(candidate.SourcePath, out var cached))
        {
            return cached;
        }

        byte[]? header = null;
        if (!string.IsNullOrEmpty(candidate.PortableDeviceId) && !string.IsNullOrEmpty(candidate.PortableObjectId))
        {
            if (_activePortableSession is not null && string.Equals(_activePortableDeviceId, candidate.PortableDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                header = await _vm.ImportService.TryReadPortableHeaderAsync(_activePortableSession, candidate.PortableObjectId, 131072, ct).ConfigureAwait(false);
            }
        }

        if (header is { Length: > 0 })
        {
            _headerBytesCache.Set(candidate.SourcePath, header, header.Length);
        }
        return header;
    }

    private void CancelSuggestionsBatch()
    {
        _suggestionsCts?.Cancel();
        _suggestionsCts?.Dispose();
        _suggestionsCts = null;
        SuggestionsBanner.Visibility = Visibility.Collapsed;
        SuggestionsBannerRing.IsActive = false;
        SuggestionsBannerRing.Visibility = Visibility.Collapsed;
        SuggestionsBannerDoneIcon.Visibility = Visibility.Collapsed;
    }

    private void StartBatchSuggestionsGeneration()
    {
        CancelSuggestionsBatch();

        if (_suggestionService is null || !_vm.SettingsService.Current.EnableSmartImportSuggestions || _groups.Count == 0)
        {
            return;
        }

        var groupsSnapshot = _groups.ToList();
        var total = groupsSnapshot.Count;
        var initialDone = groupsSnapshot.Count(g => _suggestionsCache.ContainsKey(g));

        SuggestionsBanner.Visibility = Visibility.Visible;
        if (initialDone >= total)
        {
            SuggestionsBannerRing.IsActive = false;
            SuggestionsBannerRing.Visibility = Visibility.Collapsed;
            SuggestionsBannerDoneIcon.Visibility = Visibility.Visible;
            SuggestionsBannerText.Text = $"Suggestions ready ({total:N0} {(total == 1 ? "group" : "groups")})";
            return;
        }

        SuggestionsBannerDoneIcon.Visibility = Visibility.Collapsed;
        SuggestionsBannerRing.Visibility = Visibility.Visible;
        SuggestionsBannerRing.IsActive = true;
        SuggestionsBannerText.Text = $"Generating suggestions ({initialDone:N0} of {total:N0} {(total == 1 ? "group" : "groups")})...";

        _suggestionsCts = new CancellationTokenSource();
        var ct = _suggestionsCts.Token;
        var pending = groupsSnapshot.Where(g => !_suggestionsCache.ContainsKey(g)).ToList();

        _ = Task.Run(async () =>
        {
            var completed = initialDone;
            using var gate = new SemaphoreSlim(2, 2);

            var tasks = pending.Select(async group =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    ImportGroupSuggestions result;
                    try
                    {
                        result = await _suggestionService.GenerateSuggestionsAsync(
                            group,
                            LoadAutoRotatedThumbnailBytesAsync,
                            ct,
                            LoadHeaderBytesAsync).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        result = new ImportGroupSuggestions([], []);
                    }

                    var nowDone = Interlocked.Increment(ref completed);
                    DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                    {
                        if (ct.IsCancellationRequested) return;

                        _suggestionsCache[group] = result;
                        if (_activeSuggestionRenderers.TryGetValue(group, out var renderer))
                        {
                            renderer(result);
                        }

                        if (nowDone >= total)
                        {
                            SuggestionsBannerRing.IsActive = false;
                            SuggestionsBannerRing.Visibility = Visibility.Collapsed;
                            SuggestionsBannerDoneIcon.Visibility = Visibility.Visible;
                            SuggestionsBannerText.Text = $"Suggestions ready ({total:N0} {(total == 1 ? "group" : "groups")})";
                        }
                        else
                        {
                            SuggestionsBannerText.Text = $"Generating suggestions ({nowDone:N0} of {total:N0} {(total == 1 ? "group" : "groups")})...";
                        }
                    });
                }
                finally
                {
                    gate.Release();
                }
            }).ToArray();

            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch { }
        }, ct);
    }

    private async void OnAiCalendarSetupClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            await WinPic.App.Dialogs.Phase2Dialogs.ShowSettingsDialogAsync(RootGrid.XamlRoot, _vm, this);
            _suggestionsCache.Clear();
            if (_groups.Count > 0)
            {
                RefreshGroupsListView(restartSuggestions: true);
            }
        }
        catch { }
    }

    private async void OnMoreOptionsClicked(object sender, RoutedEventArgs e)
    {
        var destBox = new TextBox { Text = _destinationRoot, Width = 310 };
        var browseBtn = new Button { Content = "Browse..." };
        browseBtn.Click += async (_, _) =>
        {
            var picked = await PickFolderAsync();
            if (!string.IsNullOrEmpty(picked)) destBox.Text = picked;
        };

        var folderCombo = new ComboBox { Width = 390 };
        folderCombo.Items.Add("Date Taken + Name");
        folderCombo.Items.Add("Name + Date Taken");
        folderCombo.Items.Add("Date Taken Only");
        folderCombo.Items.Add("Name Only");
        folderCombo.SelectedIndex = (int)_folderNamePattern;

        var fileCombo = new ComboBox { Width = 390 };
        fileCombo.Items.Add("Original File Name");
        fileCombo.Items.Add("Name");
        fileCombo.Items.Add("Date Taken + Name");
        fileCombo.Items.Add("Name + Date Taken");
        fileCombo.SelectedIndex = (int)_fileNamePattern;

        var exampleText = new TextBlock { FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Opacity = 0.85 };
        void RefreshExample()
        {
            var fp = (ImportFolderNamePattern)Math.Clamp(folderCombo.SelectedIndex, 0, 3);
            var np = (ImportFileNamePattern)Math.Clamp(fileCombo.SelectedIndex, 0, 3);
            exampleText.Text = MediaImportService.FormatExamplePreview(fp, np);
        }
        folderCombo.SelectionChanged += (_, _) => RefreshExample();
        fileCombo.SelectionChanged += (_, _) => RefreshExample();
        RefreshExample();

        var skipDupCheck = new CheckBox { Content = "Skip duplicates already in library", IsChecked = _skipDuplicates };
        var rotateCheck = new CheckBox { Content = "Rotate photos during import (auto-orient upright)", IsChecked = _autoRotatePhotos };
        var deleteCheck = new CheckBox { Content = "Delete files from device after verified import", IsChecked = _deleteFromDeviceAfterImport };

        var restoreDefaultsBtn = new Button { Content = "Restore defaults" };
        restoreDefaultsBtn.Click += (_, _) =>
        {
            destBox.Text = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            folderCombo.SelectedIndex = (int)ImportFolderNamePattern.DateTakenPlusName;
            fileCombo.SelectedIndex = (int)ImportFileNamePattern.OriginalFileName;
            skipDupCheck.IsChecked = true;
            rotateCheck.IsChecked = true;
            deleteCheck.IsChecked = false;
        };

        var destRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        destRow.Children.Add(destBox);
        destRow.Children.Add(browseBtn);

        var root = new StackPanel { Spacing = 10, MinWidth = 430 };
        root.Children.Add(new TextBlock { Text = "Import to:", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        root.Children.Add(destRow);
        root.Children.Add(new TextBlock { Text = "Folder name:", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        root.Children.Add(folderCombo);
        root.Children.Add(new TextBlock { Text = "File name:", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        root.Children.Add(fileCombo);
        var exRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        exRow.Children.Add(new TextBlock { Text = "Example:", FontSize = 12, Opacity = 0.7 });
        exRow.Children.Add(exampleText);
        root.Children.Add(exRow);
        root.Children.Add(new TextBlock { Text = "Other options:", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0) });
        root.Children.Add(skipDupCheck);
        root.Children.Add(rotateCheck);
        root.Children.Add(deleteCheck);
        root.Children.Add(restoreDefaultsBtn);

        var dialog = new ContentDialog
        {
            Title = "Import Options",
            Content = root,
            PrimaryButtonText = "OK",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            if (!string.IsNullOrWhiteSpace(destBox.Text)) _destinationRoot = destBox.Text.Trim();
            _folderNamePattern = (ImportFolderNamePattern)Math.Clamp(folderCombo.SelectedIndex, 0, 3);
            _fileNamePattern = (ImportFileNamePattern)Math.Clamp(fileCombo.SelectedIndex, 0, 3);
            _skipDuplicates = skipDupCheck.IsChecked ?? true;
            _autoRotatePhotos = rotateCheck.IsChecked ?? true;
            _deleteFromDeviceAfterImport = deleteCheck.IsChecked ?? false;
            UpdateDestinationLabel();
        }
    }

    private async void OnImportClicked(object sender, RoutedEventArgs e)
    {
        if (_isImporting || _groups.Count == 0) return;

        // Stop background suggestions & release preview USB session cleanly before ExecuteImportAsync opens its transfer session
        CancelSuggestionsBatch();
        ReleasePortableSession();

        _isImporting = true;
        ImportBtn.IsEnabled = false;
        ScanDeviceBtn.IsEnabled = false;
        ScanFolderBtn.IsEnabled = false;
        GroupGapSlider.IsEnabled = false;
        ImportProgressPanel.Visibility = Visibility.Visible;
        ImportProgressBar.Value = 0;
        ImportProgressText.Text = "Starting import...";

        _importCts = new CancellationTokenSource();
        var ct = _importCts.Token;

        try
        {
            var options = new ImportOptions
            {
                SourceFolder = SourceModeCombo.SelectedIndex == 0 ? (_activePortableDeviceId ?? string.Empty) : FolderPathBox.Text,
                DestinationRoot = _destinationRoot,
                SkipDuplicates = _skipDuplicates,
                AutoRotatePhotos = _autoRotatePhotos,
                DeleteFromDeviceAfterImport = _deleteFromDeviceAfterImport,
                FolderNamePattern = _folderNamePattern,
                FileNamePattern = _fileNamePattern
            };

            var progress = new Progress<ImportProgress>(p =>
            {
                ImportProgressBar.Value = p.Total > 0 ? p.Completed * 100.0 / p.Total : 0;
                ImportProgressText.Text = $"Importing {p.Completed:N0} of {p.Total:N0}: {p.CurrentFile}";
            });

            var result = await _vm.ImportService.ExecuteImportAsync(_groups, options, progress, ct);
            await _vm.AfterBatchRenameOrImportAsync();

            _vm.StatusText = $"Import complete: {result.ImportedCount:N0} imported, {result.SkippedDuplicates:N0} skipped, {result.ErrorCount:N0} errors.";
            Close();
        }
        catch (OperationCanceledException)
        {
            ImportProgressText.Text = "Import cancelled.";
        }
        catch (Exception ex)
        {
            ImportProgressText.Text = $"Import failed: {ex.Message}";
        }
        finally
        {
            _isImporting = false;
            ImportBtn.IsEnabled = true;
            ScanDeviceBtn.IsEnabled = true;
            ScanFolderBtn.IsEnabled = true;
            GroupGapSlider.IsEnabled = true;
        }
    }

    private void OnCancelClicked(object sender, RoutedEventArgs e)
    {
        _scanCts?.Cancel();
        _importCts?.Cancel();
        Close();
    }

    private async Task<string?> PickFolderAsync()
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var picked = await picker.PickSingleFolderAsync();
        return picked?.Path;
    }

    private void ReleasePortableSession()
    {
        _activePortableSession?.Dispose();
        _activePortableSession = null;
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _suggestionsCts?.Cancel();
        _suggestionsCts?.Dispose();
        _importCts?.Cancel();
        _importCts?.Dispose();
        ReleasePortableSession();
        _thumbBytesCache.Dispose();
        _headerBytesCache.Dispose();
    }
}
