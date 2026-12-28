using System.Collections.Concurrent;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinPic.App.Collections;
using WinPic.Core.Abstractions;
using WinPic.Core.Models;
using WinPic.Core.Services;
using WinPic.Imaging;

namespace WinPic.App.ViewModels;

public enum ActiveNavFilter
{
    AllMedia,
    Favorites,
    Flagged,
    Videos,
    RawPhotos,
    Folder,
    Tag
}

public enum DateRangePreset
{
    AnyTime = 0,
    Last30Days = 1,
    ThisYear = 2,
    LastYear = 3
}

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly ICatalogRepository _catalog;
    private readonly IThumbnailCacheStore _thumbCache;
    private readonly ILibraryIndexer _indexer;
    private readonly IFolderWatcherService _watcher;
    private readonly IVideoProcessor _videoProcessor;
    private readonly IMetadataSyncService _metadataSync;
    private readonly ISettingsService _settings;

    private Action<Action>? _uiDispatcher;
    private Action<Action>? _lowPriorityUiDispatcher;
    private CancellationTokenSource? _searchDebounceCts;
    private CancellationTokenSource? _queryCts;
    private CancellationTokenSource? _indexingCts;
    private readonly SemaphoreSlim _sidebarRefreshLock = new(1, 1);
    private readonly Timer _catalogRefreshTimer;
    private int _catalogRefreshPending;
    private bool _initialized;
    private bool _disposed;

    private readonly ConcurrentDictionary<int, string> _folderPathCache = new();
    private readonly ConcurrentDictionary<int, string> _mediaPathCache = new();
    private readonly HashSet<int> _selectedMediaIds = new();
    private int _selectionAnchorIndex = -1;

    public ViewportThumbnailScheduler ThumbnailScheduler { get; }
    public ViewerPreloadCache ViewerPreload { get; }
    public BatchRenameService RenameService { get; }
    public MediaImportService ImportService { get; }
    public ISettingsService SettingsService => _settings;

    public VirtualMediaSlotCollection Slots { get; } = new();
    public IReadOnlyList<FolderNode> WatchedFolders { get; private set; } = [];
    public IReadOnlyList<TagNode> TagHierarchy { get; private set; } = [];

    // Multi-facet active tag filters (AND / OR / NOT)
    public List<string> IncludedTagFilters { get; } = [];
    public List<string> ExcludedTagFilters { get; } = [];

    public event EventHandler<MediaItem?>? ViewerItemChanged;
    public event EventHandler? SlotsReloaded;
    public event EventHandler? SidebarUpdated;
    public event EventHandler? SelectionChanged;
    public event EventHandler? FiltersChanged;

    private bool _isViewerMode;
    public bool IsViewerMode { get => _isViewerMode; set => SetProperty(ref _isViewerMode, value); }

    private bool _isInspectorVisible = true;
    public bool IsInspectorVisible { get => _isInspectorVisible; set => SetProperty(ref _isInspectorVisible, value); }

    private double _tileSize = 180;
    public double TileSize { get => _tileSize; set => SetProperty(ref _tileSize, value); }

    private string _searchText = string.Empty;
    public string SearchText
    {
        get => _searchText;
        set { if (SetProperty(ref _searchText, value)) OnSearchTextChanged(value); }
    }

    private MediaSortField _sortField = MediaSortField.DateTaken;
    public MediaSortField SortField
    {
        get => _sortField;
        set { if (SetProperty(ref _sortField, value) && _initialized) _ = ExecuteQueryAsync(); }
    }

    private SortDirection _sortDirection = SortDirection.Descending;
    public SortDirection SortDirection
    {
        get => _sortDirection;
        set { if (SetProperty(ref _sortDirection, value) && _initialized) _ = ExecuteQueryAsync(); }
    }

    // Multi-Facet Filter Ribbon State
    private MediaType? _facetMediaType;
    public MediaType? FacetMediaType
    {
        get => _facetMediaType;
        set { if (SetProperty(ref _facetMediaType, value) && _initialized) TriggerFilterQuery(); }
    }

    private byte? _facetMinRating;
    public byte? FacetMinRating
    {
        get => _facetMinRating;
        set { if (SetProperty(ref _facetMinRating, value) && _initialized) TriggerFilterQuery(); }
    }

    private bool _facetOnlyUnrated;
    public bool FacetOnlyUnrated
    {
        get => _facetOnlyUnrated;
        set { if (SetProperty(ref _facetOnlyUnrated, value) && _initialized) TriggerFilterQuery(); }
    }

    private MediaFlag? _facetFlag;
    public MediaFlag? FacetFlag
    {
        get => _facetFlag;
        set { if (SetProperty(ref _facetFlag, value) && _initialized) TriggerFilterQuery(); }
    }

    private DateRangePreset _facetDateRange = DateRangePreset.AnyTime;
    public DateRangePreset FacetDateRange
    {
        get => _facetDateRange;
        set { if (SetProperty(ref _facetDateRange, value) && _initialized) TriggerFilterQuery(); }
    }

    private TagFilterLogic _facetTagLogic = TagFilterLogic.And;
    public TagFilterLogic FacetTagLogic
    {
        get => _facetTagLogic;
        set { if (SetProperty(ref _facetTagLogic, value) && _initialized) TriggerFilterQuery(); }
    }

    private ActiveNavFilter _activeFilter = ActiveNavFilter.AllMedia;
    public ActiveNavFilter ActiveFilter { get => _activeFilter; set => SetProperty(ref _activeFilter, value); }

    private int? _selectedFolderId;
    public int? SelectedFolderId { get => _selectedFolderId; set => SetProperty(ref _selectedFolderId, value); }

    private string? _selectedTagFilter;
    public string? SelectedTagFilter { get => _selectedTagFilter; set => SetProperty(ref _selectedTagFilter, value); }

    private string _activeHeaderTitle = "All Media";
    public string ActiveHeaderTitle { get => _activeHeaderTitle; set => SetProperty(ref _activeHeaderTitle, value); }

    private int _selectedMediaId;
    public int SelectedMediaId { get => _selectedMediaId; set => SetProperty(ref _selectedMediaId, value); }

    private int _selectedIndex = -1;
    public int SelectedIndex { get => _selectedIndex; set => SetProperty(ref _selectedIndex, value); }

    private int _selectedCount;
    public int SelectedCount { get => _selectedCount; set => SetProperty(ref _selectedCount, value); }

    private MediaItem? _selectedMedia;
    public MediaItem? SelectedMedia { get => _selectedMedia; set => SetProperty(ref _selectedMedia, value); }

    private string _statusText = "Ready";
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }

    private string _indexingStatusText = "Idle";
    public string IndexingStatusText { get => _indexingStatusText; set => SetProperty(ref _indexingStatusText, value); }

    private string _metadataSyncStatusText = "Metadata synced";
    public string MetadataSyncStatusText { get => _metadataSyncStatusText; set => SetProperty(ref _metadataSyncStatusText, value); }

    private bool _isIndexing;
    public bool IsIndexing { get => _isIndexing; set => SetProperty(ref _isIndexing, value); }

    private bool _isEmptyLibrary = true;
    public bool IsEmptyLibrary { get => _isEmptyLibrary; set => SetProperty(ref _isEmptyLibrary, value); }

    private LibraryStats _stats = new(0, 0, 0, 0, 0, 0, 0);
    public LibraryStats Stats { get => _stats; set => SetProperty(ref _stats, value); }

    private string _newTagInput = string.Empty;
    public string NewTagInput { get => _newTagInput; set => SetProperty(ref _newTagInput, value); }

    private string _editableCaption = string.Empty;
    public string EditableCaption { get => _editableCaption; set => SetProperty(ref _editableCaption, value); }

    public bool IsFfmpegAvailable => _videoProcessor.IsFfmpegAvailable;

    public bool HasActiveFacetFilters =>
        FacetMediaType.HasValue ||
        FacetMinRating.HasValue ||
        FacetOnlyUnrated ||
        FacetFlag.HasValue ||
        FacetDateRange != DateRangePreset.AnyTime ||
        IncludedTagFilters.Count > 0 ||
        ExcludedTagFilters.Count > 0 ||
        !string.IsNullOrWhiteSpace(SearchText);

    public MainViewModel(
        ICatalogRepository catalog,
        IThumbnailCacheStore thumbCache,
        ILibraryIndexer indexer,
        IFolderWatcherService watcher,
        IVideoProcessor videoProcessor,
        IMetadataSyncService metadataSync,
        ISettingsService settings,
        ViewportThumbnailScheduler thumbnailScheduler,
        ViewerPreloadCache viewerPreload,
        BatchRenameService renameService,
        MediaImportService importService)
    {
        _catalog = catalog;
        _thumbCache = thumbCache;
        _indexer = indexer;
        _watcher = watcher;
        _videoProcessor = videoProcessor;
        _metadataSync = metadataSync;
        _settings = settings;
        ThumbnailScheduler = thumbnailScheduler;
        ViewerPreload = viewerPreload;
        RenameService = renameService;
        ImportService = importService;

        _catalogRefreshTimer = new Timer(_ => _ = FlushCoalescedCatalogRefreshAsync(), null, Timeout.Infinite, Timeout.Infinite);

        _indexer.ProgressChanged += OnIndexerProgressChanged;
        _indexer.CatalogUpdated += OnCatalogUpdated;
        _watcher.FilesChanged += OnCatalogUpdated;
        _metadataSync.StatusChanged += OnMetadataSyncStatusChanged;
    }

    public void SetUiDispatcher(Action<Action> uiDispatcher, Action<Action>? lowPriorityDispatcher = null)
    {
        _uiDispatcher = uiDispatcher;
        _lowPriorityUiDispatcher = lowPriorityDispatcher ?? uiDispatcher;
    }

    private void PostOnUi(Action action, bool lowPriority = false)
    {
        if (_disposed) return;
        var dispatcher = lowPriority ? _lowPriorityUiDispatcher : _uiDispatcher;
        if (dispatcher is not null) dispatcher(action);
        else action();
    }

    private Task RunOnUiAsync(Action action)
    {
        if (_disposed) return Task.CompletedTask;
        if (_uiDispatcher is null)
        {
            action();
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _uiDispatcher(() =>
        {
            try
            {
                if (!_disposed) action();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    public async Task InitializeAsync()
    {
        await _settings.LoadAsync().ConfigureAwait(false);
        await _catalog.InitializeAsync().ConfigureAwait(false);
        await _thumbCache.InitializeAsync().ConfigureAwait(false);
        _initialized = true;

        await RefreshSidebarAsync().ConfigureAwait(false);
        await ExecuteQueryAsync().ConfigureAwait(false);

        var dirtyCount = await _catalog.GetDirtyMetadataCountAsync().ConfigureAwait(false);
        if (dirtyCount > 0)
        {
            _metadataSync.NotifyMetadataDirty();
        }

        var folders = await _catalog.GetFoldersAsync().ConfigureAwait(false);
        var roots = folders.Where(f => f.IsWatchedRoot).ToList();
        foreach (var root in roots)
        {
            _watcher.WatchFolder(root.Path);
        }

        if (roots.Count > 0)
        {
            StartBackgroundScan(ct => _indexer.ScanAllWatchedFoldersAsync(ct));
        }
    }

    public async Task AddWatchedFolderAsync(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;

        await _catalog.AddOrUpdateWatchedFolderAsync(folderPath).ConfigureAwait(false);
        _watcher.WatchFolder(folderPath);
        await RefreshSidebarAsync().ConfigureAwait(false);

        StartBackgroundScan(ct => _indexer.ScanFolderAsync(folderPath, ct));
    }

    private void StartBackgroundScan(Func<CancellationToken, Task> scanAction)
    {
        _indexingCts?.Cancel();
        _indexingCts?.Dispose();
        _indexingCts = new CancellationTokenSource();
        var ct = _indexingCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await scanAction(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                PostOnUi(() =>
                {
                    IsIndexing = false;
                    IndexingStatusText = $"Scan error: {ex.Message}";
                });
            }
        }, CancellationToken.None);
    }

    public async Task RemoveWatchedFolderAsync(int folderId, string folderPath)
    {
        _watcher.UnwatchFolder(folderPath);
        await _catalog.RemoveWatchedFolderAsync(folderId).ConfigureAwait(false);
        if (SelectedFolderId == folderId)
        {
            PostOnUi(() => SelectNavFilter(ActiveNavFilter.AllMedia));
        }
        await RefreshSidebarAsync().ConfigureAwait(false);
        await ExecuteQueryAsync().ConfigureAwait(false);
    }

    public void SelectNavFilter(ActiveNavFilter filter, int? folderId = null, string? tagName = null, string? title = null)
    {
        ActiveFilter = filter;
        SelectedFolderId = folderId;
        SelectedTagFilter = tagName;
        ActiveHeaderTitle = title ?? filter switch
        {
            ActiveNavFilter.Favorites => "Favorites (4+ Stars)",
            ActiveNavFilter.Flagged => "Flagged Picks",
            ActiveNavFilter.Videos => "Videos",
            ActiveNavFilter.RawPhotos => "Camera RAW",
            ActiveNavFilter.Tag => $"Tag: #{tagName}",
            _ => "All Media"
        };
        IsViewerMode = false;
        _ = ExecuteQueryAsync();
    }

    public void AddTagFilterChip(string tagPath, bool exclude = false)
    {
        var norm = tagPath.Trim();
        if (norm.Length == 0) return;

        if (exclude)
        {
            IncludedTagFilters.RemoveAll(t => t.Equals(norm, StringComparison.OrdinalIgnoreCase));
            if (!ExcludedTagFilters.Contains(norm, StringComparer.OrdinalIgnoreCase))
            {
                ExcludedTagFilters.Add(norm);
            }
        }
        else
        {
            ExcludedTagFilters.RemoveAll(t => t.Equals(norm, StringComparison.OrdinalIgnoreCase));
            if (!IncludedTagFilters.Contains(norm, StringComparer.OrdinalIgnoreCase))
            {
                IncludedTagFilters.Add(norm);
            }
        }

        TriggerFilterQuery();
    }

    public void RemoveTagFilterChip(string tagPath)
    {
        IncludedTagFilters.RemoveAll(t => t.Equals(tagPath, StringComparison.OrdinalIgnoreCase));
        ExcludedTagFilters.RemoveAll(t => t.Equals(tagPath, StringComparison.OrdinalIgnoreCase));
        TriggerFilterQuery();
    }

    public void ClearAllFacetFilters()
    {
        _facetMediaType = null;
        _facetMinRating = null;
        _facetOnlyUnrated = false;
        _facetFlag = null;
        _facetDateRange = DateRangePreset.AnyTime;
        _facetTagLogic = TagFilterLogic.And;
        IncludedTagFilters.Clear();
        ExcludedTagFilters.Clear();
        SearchText = string.Empty;

        OnPropertyChanged(nameof(FacetMediaType));
        OnPropertyChanged(nameof(FacetMinRating));
        OnPropertyChanged(nameof(FacetOnlyUnrated));
        OnPropertyChanged(nameof(FacetFlag));
        OnPropertyChanged(nameof(FacetDateRange));
        OnPropertyChanged(nameof(FacetTagLogic));
        TriggerFilterQuery();
    }

    private void TriggerFilterQuery()
    {
        FiltersChanged?.Invoke(this, EventArgs.Empty);
        _ = ExecuteQueryAsync();
    }

    private void OnSearchTextChanged(string value)
    {
        if (!_initialized) return;
        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        _searchDebounceCts = new CancellationTokenSource();
        var ct = _searchDebounceCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(120, ct).ConfigureAwait(false);
                await ExecuteQueryAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);
    }

    public async Task ExecuteQueryAsync(CancellationToken externalCt = default)
    {
        if (_disposed) return;

        var prev = Interlocked.Exchange(ref _queryCts, CancellationTokenSource.CreateLinkedTokenSource(externalCt));
        prev?.Cancel();
        prev?.Dispose();
        var ct = _queryCts!.Token;

        try
        {
            var sw = Stopwatch.StartNew();

            var effectiveMediaType = FacetMediaType ?? ActiveFilter switch
            {
                ActiveNavFilter.Videos => MediaType.Video,
                ActiveNavFilter.RawPhotos => MediaType.RawPhoto,
                _ => null
            };

            byte? effectiveMinRating = FacetOnlyUnrated
                ? null
                : (FacetMinRating ?? (ActiveFilter == ActiveNavFilter.Favorites ? (byte)4 : null));

            var effectiveFlag = FacetFlag ?? (ActiveFilter == ActiveNavFilter.Flagged ? MediaFlag.Pick : null);
            var (dateFrom, dateTo) = ResolveDateRangeTicks(FacetDateRange);

            var query = new MediaQuery
            {
                SearchText = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim(),
                FolderId = ActiveFilter == ActiveNavFilter.Folder ? SelectedFolderId : null,
                IncludeSubfolders = true,
                MediaTypeFilter = effectiveMediaType,
                MinRating = effectiveMinRating,
                OnlyUnrated = FacetOnlyUnrated,
                FlagFilter = effectiveFlag,
                DateFromUtcTicks = dateFrom,
                DateToUtcTicks = dateTo,
                TagFilter = ActiveFilter == ActiveNavFilter.Tag ? SelectedTagFilter : null,
                RequiredTags = IncludedTagFilters.Count > 0 ? IncludedTagFilters.ToArray() : null,
                TagLogic = FacetTagLogic,
                ExcludedTags = ExcludedTagFilters.Count > 0 ? ExcludedTagFilters.ToArray() : null,
                SortField = SortField,
                SortDirection = SortDirection
            };

            var slots = await _catalog.QueryIndexSlotsAsync(query, ct).ConfigureAwait(false);
            var stats = await _catalog.GetLibraryStatsAsync(ct).ConfigureAwait(false);
            sw.Stop();

            if (ct.IsCancellationRequested || _disposed) return;

            await RunOnUiAsync(() =>
            {
                if (ct.IsCancellationRequested || _disposed) return;

                Stats = stats;
                IsEmptyLibrary = stats.TotalItems == 0;
                Slots.ReplaceAll(slots);
                var selNote = SelectedCount > 1 ? $" · {SelectedCount:N0} selected" : string.Empty;
                StatusText = $"{slots.Length:N0} items shown ({stats.TotalItems:N0} total · {stats.VideoCount:N0} videos){selNote} · Query {sw.ElapsedMilliseconds} ms";
                SlotsReloaded?.Invoke(this, EventArgs.Empty);

                if (SelectedMediaId > 0)
                {
                    SelectedIndex = Slots.IndexOfMediaId(SelectedMediaId);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    private static (long? FromUtc, long? ToUtc) ResolveDateRangeTicks(DateRangePreset preset)
    {
        var now = DateTimeOffset.UtcNow;
        return preset switch
        {
            DateRangePreset.Last30Days => (now.AddDays(-30).UtcTicks, null),
            DateRangePreset.ThisYear => (new DateTimeOffset(now.Year, 1, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks, null),
            DateRangePreset.LastYear => (
                new DateTimeOffset(now.Year - 1, 1, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks,
                new DateTimeOffset(now.Year, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(-1).UtcTicks),
            _ => (null, null)
        };
    }

    public bool IsMediaSelected(int mediaId) => _selectedMediaIds.Contains(mediaId);

    public int[] GetSelectedMediaIds()
    {
        if (_selectedMediaIds.Count > 0) return [.. _selectedMediaIds];
        return SelectedMediaId > 0 ? [SelectedMediaId] : [];
    }

    public async Task<IReadOnlyList<MediaItem>> GetSelectedMediaItemsAsync()
    {
        var ids = GetSelectedMediaIds();
        if (ids.Length == 0) return [];
        var map = await _catalog.GetMediaBatchByIdsAsync(ids).ConfigureAwait(false);

        // Preserve gallery display order
        var ordered = new List<MediaItem>(ids.Length);
        var span = Slots.AsSpan();
        var idSet = new HashSet<int>(ids);
        for (var i = 0; i < span.Length; i++)
        {
            var id = span[i].MediaId;
            if (idSet.Contains(id) && map.TryGetValue(id, out var item))
            {
                ordered.Add(item);
            }
        }
        return ordered;
    }

    public async Task SelectMediaAsync(int mediaId, bool ctrlPressed = false, bool shiftPressed = false)
    {
        var clickedIndex = Slots.IndexOfMediaId(mediaId);

        if (shiftPressed && _selectionAnchorIndex >= 0 && clickedIndex >= 0)
        {
            if (!ctrlPressed) _selectedMediaIds.Clear();
            var start = Math.Min(_selectionAnchorIndex, clickedIndex);
            var end = Math.Max(_selectionAnchorIndex, clickedIndex);
            for (var i = start; i <= end && i < Slots.Count; i++)
            {
                _selectedMediaIds.Add(Slots[i].MediaId);
            }
        }
        else if (ctrlPressed)
        {
            if (!_selectedMediaIds.Remove(mediaId))
            {
                _selectedMediaIds.Add(mediaId);
            }
            _selectionAnchorIndex = clickedIndex;
        }
        else
        {
            _selectedMediaIds.Clear();
            _selectedMediaIds.Add(mediaId);
            _selectionAnchorIndex = clickedIndex;
        }

        var focusId = _selectedMediaIds.Contains(mediaId) ? mediaId : _selectedMediaIds.FirstOrDefault();
        var item = focusId > 0 ? await _catalog.GetMediaByIdAsync(focusId).ConfigureAwait(false) : null;
        if (item is not null)
        {
            _mediaPathCache[item.MediaId] = item.FilePath;
        }

        await RunOnUiAsync(() =>
        {
            SelectedMediaId = focusId;
            SelectedIndex = focusId > 0 ? Slots.IndexOfMediaId(focusId) : -1;
            SelectedCount = _selectedMediaIds.Count;
            SelectedMedia = item;
            EditableCaption = item?.Caption ?? string.Empty;
            SelectionChanged?.Invoke(this, EventArgs.Empty);

            if (IsViewerMode)
            {
                ViewerItemChanged?.Invoke(this, item);
            }
        }).ConfigureAwait(false);

        if (IsViewerMode)
        {
            await TriggerAdjacentPreloadAsync().ConfigureAwait(false);
        }
    }

    public async Task SelectAllVisibleAsync()
    {
        _selectedMediaIds.Clear();
        var span = Slots.AsSpan();
        for (var i = 0; i < span.Length; i++)
        {
            _selectedMediaIds.Add(span[i].MediaId);
        }

        var focusId = span.Length > 0 ? span[0].MediaId : 0;
        var item = focusId > 0 ? await _catalog.GetMediaByIdAsync(focusId).ConfigureAwait(false) : null;

        await RunOnUiAsync(() =>
        {
            SelectedMediaId = focusId;
            SelectedIndex = focusId > 0 ? 0 : -1;
            SelectedCount = _selectedMediaIds.Count;
            SelectedMedia = item;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }).ConfigureAwait(false);
    }

    public async Task<string?> ResolveFilePathAsync(int mediaId)
    {
        if (_mediaPathCache.TryGetValue(mediaId, out var cached)) return cached;

        var item = await _catalog.GetMediaByIdAsync(mediaId).ConfigureAwait(false);
        if (item is not null)
        {
            _mediaPathCache[mediaId] = item.FilePath;
            return item.FilePath;
        }
        return null;
    }

    public async Task OpenViewerAsync(int mediaId)
    {
        await RunOnUiAsync(() => IsViewerMode = true).ConfigureAwait(false);
        await SelectMediaAsync(mediaId).ConfigureAwait(false);
    }

    [RelayCommand]
    public void CloseViewer()
    {
        PostOnUi(() =>
        {
            IsViewerMode = false;
            ViewerItemChanged?.Invoke(this, null);
        });
    }

    [RelayCommand]
    public async Task NextItemAsync() => await MoveSelectionByOffsetAsync(1, shiftPressed: false);

    [RelayCommand]
    public async Task PreviousItemAsync() => await MoveSelectionByOffsetAsync(-1, shiftPressed: false);

    public async Task MoveSelectionByOffsetAsync(int delta, bool shiftPressed = false)
    {
        if (Slots.Count == 0) return;

        int targetIndex;
        if (SelectedIndex < 0)
        {
            targetIndex = delta >= 0 ? 0 : Slots.Count - 1;
        }
        else
        {
            targetIndex = Math.Clamp(SelectedIndex + delta, 0, Slots.Count - 1);
            if (targetIndex == SelectedIndex) return;
        }

        await SelectMediaAsync(Slots[targetIndex].MediaId, ctrlPressed: false, shiftPressed: shiftPressed);
    }

    public async Task SelectIndexAsync(int index, bool shiftPressed = false)
    {
        if (Slots.Count == 0) return;
        var clamped = Math.Clamp(index, 0, Slots.Count - 1);
        await SelectMediaAsync(Slots[clamped].MediaId, ctrlPressed: false, shiftPressed: shiftPressed);
    }

    [RelayCommand]
    public async Task SetRatingAsync(byte rating)
    {
        var ids = GetSelectedMediaIds();
        if (ids.Length == 0) return;
        await _catalog.SetRatingAsync(ids, rating).ConfigureAwait(false);
        _metadataSync.NotifyMetadataDirty();
        await RefreshSelectionAfterMutationAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    public async Task SetFlagAsync(MediaFlag flag)
    {
        var ids = GetSelectedMediaIds();
        if (ids.Length == 0) return;
        await _catalog.SetFlagAsync(ids, flag).ConfigureAwait(false);
        await RefreshSelectionAfterMutationAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    public async Task SaveCaptionAsync()
    {
        if (SelectedMediaId <= 0) return;
        await _catalog.SetCaptionAsync(SelectedMediaId, EditableCaption).ConfigureAwait(false);
        _metadataSync.NotifyMetadataDirty();
        await RefreshSelectionAfterMutationAsync(requeryGrid: false).ConfigureAwait(false);
    }

    public async Task SaveLocationAsync(string locationName, double? latitude, double? longitude)
    {
        var ids = GetSelectedMediaIds();
        if (ids.Length == 0) return;
        await _catalog.SetLocationAsync(ids, locationName, latitude, longitude).ConfigureAwait(false);
        _metadataSync.NotifyMetadataDirty();
        await RefreshSelectionAfterMutationAsync(requeryGrid: false).ConfigureAwait(false);
    }

    public async Task AdjustSelectedDateTakenAsync(TimeSpan? offset, DateTimeOffset? fixedDateUtc)
    {
        var ids = GetSelectedMediaIds();
        if (ids.Length == 0) return;
        await _catalog.AdjustDateTakenAsync(ids, offset, fixedDateUtc).ConfigureAwait(false);
        _metadataSync.NotifyMetadataDirty();
        await RefreshSelectionAfterMutationAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    public async Task AddTagToSelectedAsync()
    {
        var ids = GetSelectedMediaIds();
        if (ids.Length == 0 || string.IsNullOrWhiteSpace(NewTagInput)) return;
        var tag = NewTagInput.Trim();
        PostOnUi(() => NewTagInput = string.Empty);

        await _catalog.AddTagAsync(ids, tag).ConfigureAwait(false);
        _metadataSync.NotifyMetadataDirty();
        await RefreshSidebarAsync().ConfigureAwait(false);
        await RefreshSelectionAfterMutationAsync(requeryGrid: false).ConfigureAwait(false);
    }

    [RelayCommand]
    public async Task RemoveTagFromSelectedAsync(string tagName)
    {
        var ids = GetSelectedMediaIds();
        if (ids.Length == 0 || string.IsNullOrWhiteSpace(tagName)) return;
        await _catalog.RemoveTagAsync(ids, tagName).ConfigureAwait(false);
        _metadataSync.NotifyMetadataDirty();
        await RefreshSidebarAsync().ConfigureAwait(false);
        await RefreshSelectionAfterMutationAsync(requeryGrid: false).ConfigureAwait(false);
    }

    public async Task SyncMetadataNowAsync()
    {
        await _metadataSync.SyncNowAsync().ConfigureAwait(false);
    }

    public async Task AfterBatchRenameOrImportAsync()
    {
        _mediaPathCache.Clear();
        await RefreshSidebarAsync().ConfigureAwait(false);
        await ExecuteQueryAsync().ConfigureAwait(false);
        if (SelectedMediaId > 0)
        {
            await RefreshSelectionAfterMutationAsync(requeryGrid: false).ConfigureAwait(false);
        }
    }

    private async Task RefreshSelectionAfterMutationAsync(bool requeryGrid = true)
    {
        if (SelectedMediaId > 0)
        {
            var refreshed = await _catalog.GetMediaByIdAsync(SelectedMediaId).ConfigureAwait(false);
            await RunOnUiAsync(() =>
            {
                SelectedMedia = refreshed;
                EditableCaption = refreshed?.Caption ?? string.Empty;
            }).ConfigureAwait(false);
        }

        if (requeryGrid)
        {
            await ExecuteQueryAsync().ConfigureAwait(false);
        }
    }

    [RelayCommand]
    public void ToggleInspector() => PostOnUi(() => IsInspectorVisible = !IsInspectorVisible);

    [RelayCommand]
    public void ToggleSortDirection()
    {
        PostOnUi(() =>
        {
            SortDirection = SortDirection == SortDirection.Descending
                ? SortDirection.Ascending
                : SortDirection.Descending;
        });
    }

    [RelayCommand]
    public Task RescanAllFoldersAsync()
    {
        StartBackgroundScan(ct => _indexer.ScanAllWatchedFoldersAsync(ct));
        return Task.CompletedTask;
    }

    public async Task RefreshSidebarAsync()
    {
        if (_disposed) return;

        await _sidebarRefreshLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;

            var folders = await _catalog.GetFoldersAsync().ConfigureAwait(false);
            var tagTree = await _catalog.GetTagHierarchyAsync().ConfigureAwait(false);

            _folderPathCache.Clear();
            foreach (var f in folders)
            {
                _folderPathCache[f.FolderId] = f.Path;
            }

            await RunOnUiAsync(() =>
            {
                WatchedFolders = folders;
                TagHierarchy = tagTree;
                SidebarUpdated?.Invoke(this, EventArgs.Empty);
            }).ConfigureAwait(false);
        }
        finally
        {
            _sidebarRefreshLock.Release();
        }
    }

    private async Task TriggerAdjacentPreloadAsync()
    {
        if (SelectedIndex < 0 || Slots.Count == 0) return;

        var indices = new[] { SelectedIndex + 1, SelectedIndex - 1, SelectedIndex + 2 }
            .Where(i => i >= 0 && i < Slots.Count)
            .ToArray();

        if (indices.Length == 0) return;

        var ids = indices.Select(i => Slots[i].MediaId).ToArray();
        var batch = await _catalog.GetMediaBatchByIdsAsync(ids).ConfigureAwait(false);

        var adjacent = new List<(int, string, MediaType)>(indices.Length);
        foreach (var id in ids)
        {
            if (batch.TryGetValue(id, out var m))
            {
                _mediaPathCache[id] = m.FilePath;
                adjacent.Add((id, m.FilePath, m.MediaType));
            }
        }

        ViewerPreload.PrefetchAdjacent(adjacent);
    }

    private void OnIndexerProgressChanged(object? sender, IndexingProgress e)
    {
        PostOnUi(() =>
        {
            IsIndexing = e.IsRunning;
            IndexingStatusText = e.IsRunning
                ? $"{e.Stage} ({e.DiscoveredCount:N0} found, {e.ProcessedCount:N0}/{e.TotalQueued:N0} metadata)"
                : "Up to date";
        }, lowPriority: true);
    }

    private void OnMetadataSyncStatusChanged(object? sender, MetadataSyncStatus status)
    {
        PostOnUi(() =>
        {
            MetadataSyncStatusText = status.LastMessage ?? (status.PendingCount > 0 ? $"{status.PendingCount} pending sync" : "Metadata synced");
        }, lowPriority: true);
    }

    private void OnCatalogUpdated(object? sender, EventArgs e)
    {
        if (_disposed) return;

        var delayMs = IsIndexing && Slots.Count > 0 ? 3000 : 150;
        if (Interlocked.Exchange(ref _catalogRefreshPending, 1) == 0)
        {
            _catalogRefreshTimer.Change(delayMs, Timeout.Infinite);
        }
        else if (!IsIndexing)
        {
            _catalogRefreshTimer.Change(150, Timeout.Infinite);
        }
    }

    private async Task FlushCoalescedCatalogRefreshAsync()
    {
        if (_disposed) return;
        Interlocked.Exchange(ref _catalogRefreshPending, 0);

        try
        {
            await RefreshSidebarAsync().ConfigureAwait(false);
            await ExecuteQueryAsync().ConfigureAwait(false);
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _indexer.ProgressChanged -= OnIndexerProgressChanged;
        _indexer.CatalogUpdated -= OnCatalogUpdated;
        _watcher.FilesChanged -= OnCatalogUpdated;
        _metadataSync.StatusChanged -= OnMetadataSyncStatusChanged;

        _catalogRefreshTimer.Dispose();
        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        _queryCts?.Cancel();
        _queryCts?.Dispose();
        _indexingCts?.Cancel();
        _indexingCts?.Dispose();
        _sidebarRefreshLock.Dispose();
        _metadataSync.Dispose();
        _watcher.Dispose();
        ThumbnailScheduler.Dispose();
        ViewerPreload.Dispose();
        _thumbCache.Dispose();
    }
}
