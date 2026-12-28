using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinPic.App.Collections;
using WinPic.Core.Abstractions;
using WinPic.Core.Models;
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

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly ICatalogRepository _catalog;
    private readonly IThumbnailCacheStore _thumbCache;
    private readonly ILibraryIndexer _indexer;
    private readonly IFolderWatcherService _watcher;
    private readonly IVideoProcessor _videoProcessor;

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

    public ViewportThumbnailScheduler ThumbnailScheduler { get; }
    public ViewerPreloadCache ViewerPreload { get; }
    public VirtualMediaSlotCollection Slots { get; } = new();
    public IReadOnlyList<FolderNode> WatchedFolders { get; private set; } = [];
    public IReadOnlyList<TagSummary> AllTags { get; private set; } = [];

    public event EventHandler<MediaItem?>? ViewerItemChanged;
    public event EventHandler? SlotsReloaded;
    public event EventHandler? SidebarUpdated;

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

    private MediaItem? _selectedMedia;
    public MediaItem? SelectedMedia { get => _selectedMedia; set => SetProperty(ref _selectedMedia, value); }

    private string _statusText = "Ready";
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }

    private string _indexingStatusText = "Idle";
    public string IndexingStatusText { get => _indexingStatusText; set => SetProperty(ref _indexingStatusText, value); }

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

    public MainViewModel(
        ICatalogRepository catalog,
        IThumbnailCacheStore thumbCache,
        ILibraryIndexer indexer,
        IFolderWatcherService watcher,
        IVideoProcessor videoProcessor,
        ViewportThumbnailScheduler thumbnailScheduler,
        ViewerPreloadCache viewerPreload)
    {
        _catalog = catalog;
        _thumbCache = thumbCache;
        _indexer = indexer;
        _watcher = watcher;
        _videoProcessor = videoProcessor;
        ThumbnailScheduler = thumbnailScheduler;
        ViewerPreload = viewerPreload;

        _catalogRefreshTimer = new Timer(_ => _ = FlushCoalescedCatalogRefreshAsync(), null, Timeout.Infinite, Timeout.Infinite);

        _indexer.ProgressChanged += OnIndexerProgressChanged;
        _indexer.CatalogUpdated += OnCatalogUpdated;
        _watcher.FilesChanged += OnCatalogUpdated;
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
        if (dispatcher is not null)
        {
            dispatcher(action);
        }
        else
        {
            action();
        }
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
        await _catalog.InitializeAsync().ConfigureAwait(false);
        await _thumbCache.InitializeAsync().ConfigureAwait(false);
        _initialized = true;

        await RefreshSidebarAsync().ConfigureAwait(false);
        await ExecuteQueryAsync().ConfigureAwait(false);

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
            catch (OperationCanceledException)
            {
                // Expected when a new scan supersedes an older scan or window closes
            }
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

        CancellationTokenSource linkedCts;
        var prev = Interlocked.Exchange(ref _queryCts, CancellationTokenSource.CreateLinkedTokenSource(externalCt));
        prev?.Cancel();
        prev?.Dispose();
        linkedCts = _queryCts!;
        var ct = linkedCts.Token;

        try
        {
            var sw = Stopwatch.StartNew();

            var query = new MediaQuery
            {
                SearchText = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim(),
                FolderId = ActiveFilter == ActiveNavFilter.Folder ? SelectedFolderId : null,
                IncludeSubfolders = true,
                MediaTypeFilter = ActiveFilter switch
                {
                    ActiveNavFilter.Videos => MediaType.Video,
                    ActiveNavFilter.RawPhotos => MediaType.RawPhoto,
                    _ => null
                },
                MinRating = ActiveFilter == ActiveNavFilter.Favorites ? (byte)4 : null,
                FlagFilter = ActiveFilter == ActiveNavFilter.Flagged ? MediaFlag.Pick : null,
                TagFilter = ActiveFilter == ActiveNavFilter.Tag ? SelectedTagFilter : null,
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
                StatusText = $"{slots.Length:N0} items shown ({stats.TotalItems:N0} total · {stats.VideoCount:N0} videos) · Query {sw.ElapsedMilliseconds} ms";
                SlotsReloaded?.Invoke(this, EventArgs.Empty);

                if (SelectedMediaId > 0)
                {
                    SelectedIndex = Slots.IndexOfMediaId(SelectedMediaId);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer query
        }
    }

    public async Task<string?> ResolveFilePathAsync(int mediaId)
    {
        if (_mediaPathCache.TryGetValue(mediaId, out var cached))
        {
            return cached;
        }

        var item = await _catalog.GetMediaByIdAsync(mediaId).ConfigureAwait(false);
        if (item is not null)
        {
            _mediaPathCache[mediaId] = item.FilePath;
            return item.FilePath;
        }
        return null;
    }

    public async Task SelectMediaAsync(int mediaId)
    {
        var item = await _catalog.GetMediaByIdAsync(mediaId).ConfigureAwait(false);
        if (item is not null)
        {
            _mediaPathCache[mediaId] = item.FilePath;
        }

        await RunOnUiAsync(() =>
        {
            SelectedMediaId = mediaId;
            SelectedIndex = Slots.IndexOfMediaId(mediaId);
            SelectedMedia = item;
            EditableCaption = item?.Caption ?? string.Empty;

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
    public async Task NextItemAsync()
    {
        if (Slots.Count == 0) return;
        var next = SelectedIndex + 1;
        if (next < Slots.Count)
        {
            await SelectMediaAsync(Slots[next].MediaId);
        }
    }

    [RelayCommand]
    public async Task PreviousItemAsync()
    {
        if (Slots.Count == 0) return;
        var prev = SelectedIndex - 1;
        if (prev >= 0)
        {
            await SelectMediaAsync(Slots[prev].MediaId);
        }
    }

    [RelayCommand]
    public async Task SetRatingAsync(byte rating)
    {
        if (SelectedMediaId <= 0) return;
        await _catalog.SetRatingAsync((int[])[SelectedMediaId], rating).ConfigureAwait(false);
        await SelectMediaAsync(SelectedMediaId).ConfigureAwait(false);
        await ExecuteQueryAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    public async Task SetFlagAsync(MediaFlag flag)
    {
        if (SelectedMediaId <= 0) return;
        await _catalog.SetFlagAsync((int[])[SelectedMediaId], flag).ConfigureAwait(false);
        await SelectMediaAsync(SelectedMediaId).ConfigureAwait(false);
        await ExecuteQueryAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    public async Task SaveCaptionAsync()
    {
        if (SelectedMediaId <= 0) return;
        await _catalog.SetCaptionAsync(SelectedMediaId, EditableCaption).ConfigureAwait(false);
        await SelectMediaAsync(SelectedMediaId).ConfigureAwait(false);
    }

    [RelayCommand]
    public async Task AddTagToSelectedAsync()
    {
        if (SelectedMediaId <= 0 || string.IsNullOrWhiteSpace(NewTagInput)) return;
        var tag = NewTagInput.Trim();
        PostOnUi(() => NewTagInput = string.Empty);

        await _catalog.AddTagAsync((int[])[SelectedMediaId], tag).ConfigureAwait(false);
        await RefreshSidebarAsync().ConfigureAwait(false);
        await SelectMediaAsync(SelectedMediaId).ConfigureAwait(false);
    }

    [RelayCommand]
    public async Task RemoveTagFromSelectedAsync(string tagName)
    {
        if (SelectedMediaId <= 0 || string.IsNullOrWhiteSpace(tagName)) return;
        await _catalog.RemoveTagAsync((int[])[SelectedMediaId], tagName).ConfigureAwait(false);
        await RefreshSidebarAsync().ConfigureAwait(false);
        await SelectMediaAsync(SelectedMediaId).ConfigureAwait(false);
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
            var tags = await _catalog.GetAllTagsAsync().ConfigureAwait(false);

            _folderPathCache.Clear();
            foreach (var f in folders)
            {
                _folderPathCache[f.FolderId] = f.Path;
            }

            await RunOnUiAsync(() =>
            {
                WatchedFolders = folders;
                AllTags = tags.Select(t => new TagSummary(t.Name, t.Count)).ToArray();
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

    private void OnCatalogUpdated(object? sender, EventArgs e)
    {
        if (_disposed) return;

        // While actively indexing large folders, refresh grid/sidebar gently (every 3s) so scrolling stays butter-smooth;
        // once indexing finishes (IsIndexing == false), flush almost immediately (150ms).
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
        catch
        {
            // Prevent unobserved timer exceptions
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _indexer.ProgressChanged -= OnIndexerProgressChanged;
        _indexer.CatalogUpdated -= OnCatalogUpdated;
        _watcher.FilesChanged -= OnCatalogUpdated;

        _catalogRefreshTimer.Dispose();
        _searchDebounceCts?.Cancel();
        _searchDebounceCts?.Dispose();
        _queryCts?.Cancel();
        _queryCts?.Dispose();
        _indexingCts?.Cancel();
        _indexingCts?.Dispose();
        _sidebarRefreshLock.Dispose();
        _watcher.Dispose();
        ThumbnailScheduler.Dispose();
        ViewerPreload.Dispose();
        _thumbCache.Dispose();
    }
}

public sealed record TagSummary(string Name, int Count);
