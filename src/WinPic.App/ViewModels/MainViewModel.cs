using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinPic.App.Collections;
using WinPic.Core.Abstractions;
using WinPic.Core.Caching;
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
    private readonly IMediaFileOperationsService _fileOps;
    private readonly IMetadataReader _metadataReader;
    private readonly IImageDecoder _imageDecoder;
    private readonly IPhotoEditService _photoEditService;
    private readonly ICreateSuiteService _createSuiteService;
    private readonly IPrintStudioService _printStudioService;
    private readonly IPeopleTaggingService _peopleService;

    private Action<Action>? _uiDispatcher;
    private Action<Action>? _lowPriorityUiDispatcher;
    private CancellationTokenSource? _searchDebounceCts;
    private CancellationTokenSource? _queryCts;
    private CancellationTokenSource? _indexingCts;
    private readonly SemaphoreSlim _sidebarRefreshLock = new(1, 1);
    private readonly SemaphoreSlim _autoFaceScanLock = new(1, 1);
    private readonly Timer _catalogRefreshTimer;
    private readonly Timer _autoFaceScanTimer;
    private CancellationTokenSource? _autoFaceScanCts;
    private int _catalogRefreshPending;
    private long _suppressWatcherRefreshUntilTicks;
    private bool _isPeopleHubSessionActive;
    private bool _peopleHubHasPendingChanges;
    private bool _deferredCatalogRefreshWhileModal;
    private bool _initialized;
    private bool _disposed;

    private readonly ConcurrentDictionary<int, string> _folderPathCache = new();
    private readonly ConcurrentDictionary<int, string> _mediaPathCache = new();
    private readonly BoundedLruCache<int, MediaItem> _mediaDetailsCache = new(4000);
    private readonly HashSet<int> _selectedMediaIds = new();
    private int _selectionAnchorIndex = -1;
    private int _selectionSeq;

    public ViewportThumbnailScheduler ThumbnailScheduler { get; }
    public ViewerPreloadCache ViewerPreload { get; }
    public BatchRenameService RenameService { get; }
    public MediaImportService ImportService { get; }
    public ISettingsService SettingsService => _settings;
    public IImageDecoder ImageDecoder => _imageDecoder;
    public IPhotoEditService PhotoEditService => _photoEditService;
    public ICreateSuiteService CreateSuiteService => _createSuiteService;
    public IPrintStudioService PrintStudioService => _printStudioService;
    public IPeopleTaggingService PeopleService => _peopleService;
    public IVideoProcessor VideoProcessor => _videoProcessor;

    private PhotoEditRecipe? _copiedEditRecipe;
    public PhotoEditRecipe? CopiedEditRecipe
    {
        get => _copiedEditRecipe;
        set
        {
            if (SetProperty(ref _copiedEditRecipe, value))
            {
                OnPropertyChanged(nameof(HasCopiedEditRecipe));
            }
        }
    }

    public bool HasCopiedEditRecipe => _copiedEditRecipe is not null && !_copiedEditRecipe.IsIdentity;

    public VirtualMediaSlotCollection Slots { get; } = new();
    public IReadOnlyList<MediaGroupBucket> Groups { get; private set; } = [];
    public IReadOnlyList<FolderNode> WatchedFolders { get; private set; } = [];
    public ObservableCollection<FolderNode> VisibleFolders { get; } = new();
    public IReadOnlyList<TagNode> TagHierarchy { get; private set; } = [];

    private readonly HashSet<string> _collapsedGroupKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> _collapsedFolderIds = new();

    public FolderNode? ClipboardFolder { get; private set; }
    public bool ClipboardIsCut { get; private set; }
    public bool HasClipboardFolder => ClipboardFolder is not null;

    // Multi-facet active tag filters (AND / OR / NOT)
    public List<string> IncludedTagFilters { get; } = [];
    public List<string> ExcludedTagFilters { get; } = [];

    public event EventHandler<MediaItem?>? ViewerItemChanged;
    public event EventHandler? SlotsReloaded;
    public event EventHandler? SidebarUpdated;
    public event EventHandler? SelectionChanged;
    public event EventHandler? FiltersChanged;
    public event EventHandler? GroupOptionsChanged;
    public event EventHandler? ViewModeChanged;
    public event EventHandler<MediaItem>? MediaDetailsUpdated;
    public event EventHandler<int>? MediaThumbnailInvalidated;

    private bool _isViewerMode;
    public bool IsViewerMode { get => _isViewerMode; set => SetProperty(ref _isViewerMode, value); }

    private bool _isInspectorVisible = true;
    public bool IsInspectorVisible
    {
        get => _isInspectorVisible;
        set
        {
            if (SetProperty(ref _isInspectorVisible, value) && _initialized)
            {
                _ = PersistInspectorVisibilityAsync();
            }
        }
    }

    private double _leftSidebarWidth = 235;
    public double LeftSidebarWidth
    {
        get => _leftSidebarWidth;
        set => SetProperty(ref _leftSidebarWidth, Math.Clamp(value, 150, 520));
    }

    public async Task SaveLeftSidebarWidthAsync(double width)
    {
        LeftSidebarWidth = width;
        if (!_initialized) return;
        try
        {
            var cur = _settings.Current;
            cur.LeftSidebarWidth = _leftSidebarWidth;
            await _settings.SaveAsync(cur).ConfigureAwait(false);
        }
        catch { }
    }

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

    private MediaGroupBy _groupBy = MediaGroupBy.Auto;
    public MediaGroupBy GroupBy
    {
        get => _groupBy;
        set
        {
            if (SetProperty(ref _groupBy, value))
            {
                _collapsedGroupKeys.Clear();
                OnPropertyChanged(nameof(IsGroupedMode));
                GroupOptionsChanged?.Invoke(this, EventArgs.Empty);
                if (_initialized)
                {
                    _ = PersistGroupSettingsAndQueryAsync();
                }
            }
        }
    }

    private SortDirection _groupDirection = SortDirection.Descending;
    public SortDirection GroupDirection
    {
        get => _groupDirection;
        set
        {
            if (SetProperty(ref _groupDirection, value))
            {
                GroupOptionsChanged?.Invoke(this, EventArgs.Empty);
                if (_initialized)
                {
                    _ = PersistGroupSettingsAndQueryAsync();
                }
            }
        }
    }

    public bool IsGroupedMode => _groupBy != MediaGroupBy.None;

    private GalleryViewMode _viewMode = GalleryViewMode.Thumbnails;
    public GalleryViewMode ViewMode
    {
        get => _viewMode;
        set
        {
            if (SetProperty(ref _viewMode, value))
            {
                ViewModeChanged?.Invoke(this, EventArgs.Empty);
                if (_initialized)
                {
                    _ = PersistViewModeSettingAsync();
                }
            }
        }
    }

    public static string GetViewModeDisplayName(GalleryViewMode mode) => mode switch
    {
        GalleryViewMode.Thumbnails => "Thumbnails",
        GalleryViewMode.ThumbnailsWithDateTaken => "Thumbnails with date taken",
        GalleryViewMode.ThumbnailsWithDateModified => "Thumbnails with date modified",
        GalleryViewMode.ThumbnailsWithFileSize => "Thumbnails with file size",
        GalleryViewMode.ThumbnailsWithImageSize => "Thumbnails with image size",
        GalleryViewMode.ThumbnailsWithRating => "Thumbnails with rating",
        GalleryViewMode.ThumbnailsWithCaption => "Thumbnails with caption",
        GalleryViewMode.ThumbnailsWithFileName => "Thumbnails with file name",
        GalleryViewMode.Details => "Details",
        _ => "Thumbnails"
    };

    public static string GetViewModeShortLabel(GalleryViewMode mode) => mode switch
    {
        GalleryViewMode.Thumbnails => "Thumbnails",
        GalleryViewMode.ThumbnailsWithDateTaken => "Date taken",
        GalleryViewMode.ThumbnailsWithDateModified => "Date modified",
        GalleryViewMode.ThumbnailsWithFileSize => "File size",
        GalleryViewMode.ThumbnailsWithImageSize => "Image size",
        GalleryViewMode.ThumbnailsWithRating => "Rating",
        GalleryViewMode.ThumbnailsWithCaption => "Caption",
        GalleryViewMode.ThumbnailsWithFileName => "File name",
        GalleryViewMode.Details => "Details",
        _ => "Thumbnails"
    };

    public static string GetGroupByDisplayName(MediaGroupBy groupBy) => groupBy switch
    {
        MediaGroupBy.Auto => "Auto",
        MediaGroupBy.DateTaken => "Date taken",
        MediaGroupBy.MonthTaken => "Month taken",
        MediaGroupBy.YearTaken => "Year taken",
        MediaGroupBy.TimeTaken => "Time taken",
        MediaGroupBy.FileSize => "File size",
        MediaGroupBy.ImageSize => "Image size",
        MediaGroupBy.Orientation => "Orientation",
        MediaGroupBy.FileType => "File type",
        MediaGroupBy.MediaType => "Media type",
        MediaGroupBy.Rating => "Rating",
        MediaGroupBy.Flag => "Flag",
        MediaGroupBy.Folder => "Folder",
        MediaGroupBy.Tag => "Tag",
        MediaGroupBy.People => "People",
        MediaGroupBy.Geotag => "Geotag",
        MediaGroupBy.Camera => "Camera",
        _ => "None"
    };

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

    private bool _isLoadingLibrary = true;
    public bool IsLoadingLibrary { get => _isLoadingLibrary; set => SetProperty(ref _isLoadingLibrary, value); }

    private bool _isEmptyLibrary;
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
        IMediaFileOperationsService fileOps,
        IMetadataReader metadataReader,
        IImageDecoder imageDecoder,
        IPhotoEditService photoEditService,
        ICreateSuiteService createSuiteService,
        IPrintStudioService printStudioService,
        IPeopleTaggingService peopleService,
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
        _fileOps = fileOps;
        _metadataReader = metadataReader;
        _imageDecoder = imageDecoder;
        _photoEditService = photoEditService;
        _createSuiteService = createSuiteService;
        _printStudioService = printStudioService;
        _peopleService = peopleService;
        ThumbnailScheduler = thumbnailScheduler;
        ViewerPreload = viewerPreload;
        RenameService = renameService;
        ImportService = importService;

        _catalogRefreshTimer = new Timer(_ => _ = FlushCoalescedCatalogRefreshAsync(), null, Timeout.Infinite, Timeout.Infinite);
        _autoFaceScanTimer = new Timer(_ => _ = RunAutoFaceScanAsync(), null, Timeout.Infinite, Timeout.Infinite);

        _indexer.ProgressChanged += OnIndexerProgressChanged;
        _indexer.CatalogUpdated += OnCatalogUpdated;
        _watcher.FilesChanged += OnCatalogUpdated;
        _metadataSync.StatusChanged += OnMetadataSyncStatusChanged;
        _metadataSync.FileWriting += OnMetadataSyncFileWriting;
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
        try
        {
            await _settings.LoadAsync().ConfigureAwait(false);
            _groupBy = _settings.Current.GalleryGroupBy;
            _groupDirection = _settings.Current.GalleryGroupDirection;
            _viewMode = _settings.Current.GalleryViewMode;
            _isInspectorVisible = _settings.Current.IsInspectorVisible;
            _leftSidebarWidth = Math.Clamp(_settings.Current.LeftSidebarWidth > 0 ? _settings.Current.LeftSidebarWidth : 235, 150, 520);
            await _catalog.InitializeAsync().ConfigureAwait(false);
            await _thumbCache.InitializeAsync().ConfigureAwait(false);
            _initialized = true;
            PostOnUi(() =>
            {
                OnPropertyChanged(nameof(GroupBy));
                OnPropertyChanged(nameof(GroupDirection));
                OnPropertyChanged(nameof(IsGroupedMode));
                OnPropertyChanged(nameof(ViewMode));
                OnPropertyChanged(nameof(IsInspectorVisible));
                OnPropertyChanged(nameof(LeftSidebarWidth));
                GroupOptionsChanged?.Invoke(this, EventArgs.Empty);
                ViewModeChanged?.Invoke(this, EventArgs.Empty);
            });

            await RefreshSidebarAsync().ConfigureAwait(false);
            await ExecuteQueryAsync().ConfigureAwait(false);
        }
        finally
        {
            await RunOnUiAsync(() => IsLoadingLibrary = false).ConfigureAwait(false);
        }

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
        Volatile.Write(ref _suppressWatcherRefreshUntilTicks, DateTime.UtcNow.AddSeconds(2).Ticks);
        _watcher.UnwatchFolder(folderPath);
        await _catalog.RemoveWatchedFolderAsync(folderId).ConfigureAwait(false);
        if (ClipboardFolder is not null && IsFolderPathEqualOrChild(folderPath, ClipboardFolder.Path))
        {
            ClipboardFolder = null;
        }
        if (SelectedFolderId.HasValue &&
            (_folderPathCache.TryGetValue(SelectedFolderId.Value, out var selPath)
                ? IsFolderPathEqualOrChild(folderPath, selPath)
                : SelectedFolderId == folderId))
        {
            PostOnUi(() => SelectNavFilter(ActiveNavFilter.AllMedia));
        }
        _mediaPathCache.Clear();
        _mediaDetailsCache.Clear();
        await RefreshSidebarAsync().ConfigureAwait(false);
        await ExecuteQueryAsync().ConfigureAwait(false);
        PostOnUi(() => StatusText = $"Removed '{Path.GetFileName(folderPath.TrimEnd('\\', '/'))}' from WinPic library (files on disk were not deleted).");
    }

    public void ToggleFolderExpanded(int folderId)
    {
        if (!_collapsedFolderIds.Remove(folderId))
        {
            _collapsedFolderIds.Add(folderId);
        }
        RebuildVisibleFoldersAndNotify();
    }

    public void SetFolderExpanded(int folderId, bool expanded)
    {
        if (expanded) _collapsedFolderIds.Remove(folderId);
        else _collapsedFolderIds.Add(folderId);
        RebuildVisibleFoldersAndNotify();
    }

    public void ExpandAllFolders()
    {
        _collapsedFolderIds.Clear();
        RebuildVisibleFoldersAndNotify();
    }

    public void CollapseAllFolders()
    {
        _collapsedFolderIds.Clear();
        foreach (var f in WatchedFolders)
        {
            if (f.HasChildren)
            {
                _collapsedFolderIds.Add(f.FolderId);
            }
        }
        RebuildVisibleFoldersAndNotify();
    }

    public void CutFolder(FolderNode folder)
    {
        ClipboardFolder = folder;
        ClipboardIsCut = true;
        StatusText = $"Cut folder '{folder.Name}'. Right-click a destination folder and choose Paste to move it.";
    }

    public void CopyFolder(FolderNode folder)
    {
        ClipboardFolder = folder;
        ClipboardIsCut = false;
        StatusText = $"Copied folder '{folder.Name}'. Right-click a destination folder and choose Paste to duplicate it.";
    }

    public async Task<(bool Success, string? Error)> CreateSubfolderAsync(FolderNode parentFolder, string newFolderName)
    {
        Volatile.Write(ref _suppressWatcherRefreshUntilTicks, DateTime.UtcNow.AddSeconds(2).Ticks);
        var (newPath, err) = await _fileOps.CreateSubdirectoryAsync(parentFolder.Path, newFolderName).ConfigureAwait(false);
        if (string.IsNullOrEmpty(newPath)) return (false, err);

        await _catalog.GetOrCreateFolderIdAsync(newPath, parentFolder.FolderId, isWatchedRoot: false).ConfigureAwait(false);
        _collapsedFolderIds.Remove(parentFolder.FolderId);
        await RefreshSidebarAsync().ConfigureAwait(false);
        PostOnUi(() => StatusText = $"Created subfolder '{Path.GetFileName(newPath)}'.");
        return (true, null);
    }

    public async Task<(bool Success, string? Error)> RenameFolderAsync(FolderNode folder, string newName)
    {
        Volatile.Write(ref _suppressWatcherRefreshUntilTicks, DateTime.UtcNow.AddSeconds(3).Ticks);
        if (folder.IsWatchedRoot)
        {
            _watcher.UnwatchFolder(folder.Path);
        }

        var (newPath, err) = await _fileOps.RenameDirectoryAsync(folder.Path, newName).ConfigureAwait(false);
        if (string.IsNullOrEmpty(newPath))
        {
            if (folder.IsWatchedRoot && Directory.Exists(folder.Path))
            {
                _watcher.WatchFolder(folder.Path);
            }
            return (false, err);
        }

        await _catalog.RenameOrMoveFolderPathAsync(folder.FolderId, newPath).ConfigureAwait(false);
        if (folder.IsWatchedRoot)
        {
            _watcher.WatchFolder(newPath);
        }

        if (ClipboardFolder?.FolderId == folder.FolderId)
        {
            ClipboardFolder = null;
        }

        _mediaPathCache.Clear();
        _mediaDetailsCache.Clear();
        ViewerPreload.Clear();
        await RefreshSidebarAsync().ConfigureAwait(false);

        if (SelectedFolderId == folder.FolderId)
        {
            var displayName = Path.GetFileName(newPath.TrimEnd('\\', '/'));
            PostOnUi(() => ActiveHeaderTitle = displayName);
        }

        await ExecuteQueryAsync().ConfigureAwait(false);
        PostOnUi(() => StatusText = $"Renamed folder to '{Path.GetFileName(newPath.TrimEnd('\\', '/'))}'.");
        return (true, null);
    }

    public async Task<(bool Success, string? Error)> PasteFolderIntoAsync(FolderNode targetFolder)
    {
        var source = ClipboardFolder;
        if (source is null) return (false, "No folder is on the clipboard.");

        Volatile.Write(ref _suppressWatcherRefreshUntilTicks, DateTime.UtcNow.AddSeconds(4).Ticks);

        if (ClipboardIsCut)
        {
            if (source.IsWatchedRoot)
            {
                _watcher.UnwatchFolder(source.Path);
            }

            var (newPath, err) = await _fileOps.MoveDirectoryAsync(source.Path, targetFolder.Path).ConfigureAwait(false);
            if (string.IsNullOrEmpty(newPath))
            {
                if (source.IsWatchedRoot && Directory.Exists(source.Path))
                {
                    _watcher.WatchFolder(source.Path);
                }
                return (false, err);
            }

            await _catalog.RenameOrMoveFolderPathAsync(source.FolderId, newPath, targetFolder.FolderId).ConfigureAwait(false);
            ClipboardFolder = null;
            ClipboardIsCut = false;
            _collapsedFolderIds.Remove(targetFolder.FolderId);

            _mediaPathCache.Clear();
            _mediaDetailsCache.Clear();
            ViewerPreload.Clear();
            await RefreshSidebarAsync().ConfigureAwait(false);
            await ExecuteQueryAsync().ConfigureAwait(false);
            PostOnUi(() => StatusText = $"Moved '{source.Name}' into '{targetFolder.Name}'.");
            return (true, null);
        }
        else
        {
            PostOnUi(() => StatusText = $"Copying '{source.Name}' into '{targetFolder.Name}'...");
            var (newPath, err) = await _fileOps.CopyDirectoryAsync(source.Path, targetFolder.Path).ConfigureAwait(false);
            if (string.IsNullOrEmpty(newPath)) return (false, err);

            await _catalog.GetOrCreateFolderIdAsync(newPath, targetFolder.FolderId, isWatchedRoot: false).ConfigureAwait(false);
            _collapsedFolderIds.Remove(targetFolder.FolderId);
            await RefreshSidebarAsync().ConfigureAwait(false);

            StartBackgroundScan(ct => _indexer.ScanFolderAsync(newPath, ct));
            PostOnUi(() => StatusText = $"Copied '{source.Name}' into '{targetFolder.Name}' and indexing contents...");
            return (true, null);
        }
    }

    public async Task<(bool Success, string? Error)> DeleteFolderToRecycleBinAsync(FolderNode folder)
    {
        Volatile.Write(ref _suppressWatcherRefreshUntilTicks, DateTime.UtcNow.AddSeconds(3).Ticks);
        if (folder.IsWatchedRoot)
        {
            _watcher.UnwatchFolder(folder.Path);
        }

        var (ok, err) = await _fileOps.MoveDirectoryToRecycleBinAsync(folder.Path).ConfigureAwait(false);
        if (!ok)
        {
            if (folder.IsWatchedRoot && Directory.Exists(folder.Path))
            {
                _watcher.WatchFolder(folder.Path);
            }
            return (false, err);
        }

        await _catalog.RemoveWatchedFolderAsync(folder.FolderId).ConfigureAwait(false);
        if (ClipboardFolder is not null && IsFolderPathEqualOrChild(folder.Path, ClipboardFolder.Path))
        {
            ClipboardFolder = null;
        }
        if (SelectedFolderId.HasValue &&
            (_folderPathCache.TryGetValue(SelectedFolderId.Value, out var selPath)
                ? IsFolderPathEqualOrChild(folder.Path, selPath)
                : SelectedFolderId == folder.FolderId))
        {
            PostOnUi(() => SelectNavFilter(ActiveNavFilter.AllMedia));
        }

        _mediaPathCache.Clear();
        _mediaDetailsCache.Clear();
        ViewerPreload.Clear();
        await RefreshSidebarAsync().ConfigureAwait(false);
        await ExecuteQueryAsync().ConfigureAwait(false);
        PostOnUi(() => StatusText = $"Moved folder '{folder.Name}' to Recycle Bin.");
        return (true, null);
    }

    private void RebuildVisibleFoldersAndNotify()
    {
        var desired = BuildVisibleFolders(WatchedFolders, _collapsedFolderIds);
        PostOnUi(() =>
        {
            SyncVisibleFoldersInPlace(desired);
            SidebarUpdated?.Invoke(this, EventArgs.Empty);
        });
    }

    private void SyncVisibleFoldersInPlace(IReadOnlyList<FolderNode> desired)
    {
        var desiredIds = new HashSet<int>(desired.Count);
        for (var i = 0; i < desired.Count; i++)
        {
            desiredIds.Add(desired[i].FolderId);
        }

        // 1. Remove collapsed/deleted rows in reverse order (leaves untouched rows above intact)
        for (var i = VisibleFolders.Count - 1; i >= 0; i--)
        {
            if (!desiredIds.Contains(VisibleFolders[i].FolderId))
            {
                VisibleFolders.RemoveAt(i);
            }
        }

        // 2. Insert newly expanded rows or update existing rows in-place (preserving ListView scroll position!)
        for (var i = 0; i < desired.Count; i++)
        {
            var src = desired[i];
            if (i < VisibleFolders.Count && VisibleFolders[i].FolderId == src.FolderId)
            {
                UpdateFolderNodeInPlace(VisibleFolders[i], src);
                continue;
            }

            var existingIdx = -1;
            for (var j = i + 1; j < VisibleFolders.Count; j++)
            {
                if (VisibleFolders[j].FolderId == src.FolderId)
                {
                    existingIdx = j;
                    break;
                }
            }

            if (existingIdx >= 0)
            {
                VisibleFolders.Move(existingIdx, i);
                UpdateFolderNodeInPlace(VisibleFolders[i], src);
            }
            else
            {
                VisibleFolders.Insert(i, src);
            }
        }
    }

    private static void UpdateFolderNodeInPlace(FolderNode target, FolderNode source)
    {
        target.Path = source.Path;
        target.Name = source.Name;
        target.ParentFolderId = source.ParentFolderId;
        target.IsWatchedRoot = source.IsWatchedRoot;
        target.Depth = source.Depth;
        target.HasChildren = source.HasChildren;
        target.IsExpanded = source.IsExpanded;
        target.ItemCount = source.ItemCount;
        target.LastScannedUtcTicks = source.LastScannedUtcTicks;
    }

    private static List<FolderNode> BuildVisibleFolders(IReadOnlyList<FolderNode> all, HashSet<int> collapsedIds)
    {
        var visible = new List<FolderNode>(all.Count);
        int? hiddenBelowDepth = null;

        for (var i = 0; i < all.Count; i++)
        {
            var f = all[i];
            if (hiddenBelowDepth.HasValue)
            {
                if (f.Depth > hiddenBelowDepth.Value) continue;
                hiddenBelowDepth = null;
            }

            var expanded = !collapsedIds.Contains(f.FolderId);
            f.IsExpanded = expanded;
            visible.Add(f);

            if (f.HasChildren && !expanded)
            {
                hiddenBelowDepth = f.Depth;
            }
        }

        return visible;
    }

    private static bool IsFolderPathEqualOrChild(string parentPath, string candidatePath)
    {
        var p = parentPath.TrimEnd('\\', '/');
        var c = candidatePath.TrimEnd('\\', '/');
        if (string.Equals(p, c, StringComparison.OrdinalIgnoreCase)) return true;
        return c.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase);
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

            MediaIndexSlot[] slots;
            IReadOnlyList<MediaGroupBucket> groups;

            if (GroupBy == MediaGroupBy.None)
            {
                slots = await _catalog.QueryIndexSlotsAsync(query, ct).ConfigureAwait(false);
                groups = [];
            }
            else
            {
                groups = await _catalog.QueryGroupedSlotsAsync(query, GroupBy, GroupDirection, ct).ConfigureAwait(false);
                var seen = new HashSet<int>();
                var flat = new List<MediaIndexSlot>(groups.Sum(g => g.Count));
                foreach (var g in groups)
                {
                    g.IsExpanded = !_collapsedGroupKeys.Contains(g.Key);
                    foreach (var s in g.Slots)
                    {
                        if (seen.Add(s.MediaId))
                        {
                            flat.Add(s);
                        }
                    }
                }
                slots = [.. flat];
            }

            var stats = await _catalog.GetLibraryStatsAsync(ct).ConfigureAwait(false);
            sw.Stop();

            if (ct.IsCancellationRequested || _disposed) return;

            await RunOnUiAsync(() =>
            {
                if (ct.IsCancellationRequested || _disposed) return;

                Stats = stats;
                IsEmptyLibrary = stats.TotalItems == 0;
                Groups = groups;
                Slots.ReplaceAll(slots);
                var selNote = SelectedCount > 1 ? $" · {SelectedCount:N0} selected" : string.Empty;
                var groupNote = groups.Count > 0 ? $" in {groups.Count:N0} {(groups.Count == 1 ? "group" : "groups")}" : string.Empty;
                StatusText = $"{slots.Length:N0} items shown{groupNote} ({stats.TotalItems:N0} total · {stats.VideoCount:N0} videos){selNote} · Query {sw.ElapsedMilliseconds} ms";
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
        var focusIndex = focusId > 0 ? Slots.IndexOfMediaId(focusId) : -1;
        var selectedCount = _selectedMediaIds.Count;
        var seq = Interlocked.Increment(ref _selectionSeq);

        // Update selection index & visuals immediately (synchronously before SQLite detail lookup)
        // so holding down arrow keys advances smoothly at full key-repeat speed without out-of-order jumps!
        await RunOnUiAsync(() =>
        {
            if (seq != Volatile.Read(ref _selectionSeq)) return;
            SelectedMediaId = focusId;
            SelectedIndex = focusIndex;
            SelectedCount = selectedCount;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }).ConfigureAwait(false);

        MediaItem? item = null;
        if (focusId > 0)
        {
            if (!_mediaDetailsCache.TryGet(focusId, out item))
            {
                item = await _catalog.GetMediaByIdAsync(focusId).ConfigureAwait(false);
                if (item is not null)
                {
                    _mediaDetailsCache.Set(focusId, item, 1);
                }
            }
            if (item is not null)
            {
                _mediaPathCache[item.MediaId] = item.FilePath;
            }
        }

        if (seq != Volatile.Read(ref _selectionSeq)) return;

        await RunOnUiAsync(() =>
        {
            if (seq != Volatile.Read(ref _selectionSeq)) return;
            SelectedMedia = item;
            EditableCaption = item?.Caption ?? string.Empty;

            if (IsViewerMode)
            {
                ViewerItemChanged?.Invoke(this, item);
            }
        }).ConfigureAwait(false);

        if (IsViewerMode && seq == Volatile.Read(ref _selectionSeq))
        {
            await TriggerAdjacentPreloadAsync().ConfigureAwait(false);
        }
    }

    private async Task PersistInspectorVisibilityAsync()
    {
        try
        {
            var cur = _settings.Current;
            cur.IsInspectorVisible = _isInspectorVisible;
            await _settings.SaveAsync(cur).ConfigureAwait(false);
        }
        catch { }
    }

    private async Task PersistViewModeSettingAsync()
    {
        try
        {
            var cur = _settings.Current;
            cur.GalleryViewMode = _viewMode;
            await _settings.SaveAsync(cur).ConfigureAwait(false);
        }
        catch { }
    }

    private async Task PersistGroupSettingsAndQueryAsync()
    {
        try
        {
            var cur = _settings.Current;
            cur.GalleryGroupBy = _groupBy;
            cur.GalleryGroupDirection = _groupDirection;
            await _settings.SaveAsync(cur).ConfigureAwait(false);
        }
        catch { }

        await ExecuteQueryAsync().ConfigureAwait(false);
    }

    public void SetGroupExpanded(MediaGroupBucket group, bool expanded)
    {
        group.IsExpanded = expanded;
        if (expanded) _collapsedGroupKeys.Remove(group.Key);
        else _collapsedGroupKeys.Add(group.Key);
    }

    public void SetAllGroupsExpanded(bool expanded)
    {
        _collapsedGroupKeys.Clear();
        foreach (var g in Groups)
        {
            g.IsExpanded = expanded;
            if (!expanded) _collapsedGroupKeys.Add(g.Key);
        }
        SlotsReloaded?.Invoke(this, EventArgs.Empty);
    }

    public async Task SelectGroupItemsAsync(MediaGroupBucket group, bool additive = false)
    {
        if (group.Slots.Length == 0) return;

        if (!additive) _selectedMediaIds.Clear();
        foreach (var s in group.Slots)
        {
            _selectedMediaIds.Add(s.MediaId);
        }

        var focusId = group.Slots[0].MediaId;
        var item = await _catalog.GetMediaByIdAsync(focusId).ConfigureAwait(false);

        await RunOnUiAsync(() =>
        {
            SelectedMediaId = focusId;
            SelectedIndex = Slots.IndexOfMediaId(focusId);
            _selectionAnchorIndex = SelectedIndex;
            SelectedCount = _selectedMediaIds.Count;
            SelectedMedia = item;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }).ConfigureAwait(false);
    }

    public async Task MoveSelectionVerticallyInGroupsAsync(int rowDelta, int columnsPerRow, bool shiftPressed = false)
    {
        if (!IsGroupedMode || Groups.Count == 0 || columnsPerRow <= 0)
        {
            await MoveSelectionByOffsetAsync(rowDelta * Math.Max(1, columnsPerRow), shiftPressed);
            return;
        }

        // Locate current selection inside expanded groups
        var expanded = Groups.Where(g => g.IsExpanded && g.Slots.Length > 0).ToList();
        if (expanded.Count == 0) return;

        int gIdx = -1, itemIdx = -1;
        if (SelectedMediaId > 0)
        {
            for (var gi = 0; gi < expanded.Count; gi++)
            {
                var slots = expanded[gi].Slots;
                for (var ii = 0; ii < slots.Length; ii++)
                {
                    if (slots[ii].MediaId == SelectedMediaId)
                    {
                        gIdx = gi;
                        itemIdx = ii;
                        break;
                    }
                }
                if (gIdx >= 0) break;
            }
        }

        if (gIdx < 0)
        {
            var first = rowDelta >= 0 ? expanded[0].Slots[0] : expanded[^1].Slots[^1];
            await SelectMediaAsync(first.MediaId, ctrlPressed: false, shiftPressed: shiftPressed);
            return;
        }

        var curSlots = expanded[gIdx].Slots;
        var curCol = itemIdx % columnsPerRow;
        var nextIdxInGroup = itemIdx + rowDelta * columnsPerRow;

        if (nextIdxInGroup >= 0 && nextIdxInGroup < curSlots.Length)
        {
            await SelectMediaAsync(curSlots[nextIdxInGroup].MediaId, ctrlPressed: false, shiftPressed: shiftPressed);
            return;
        }

        if (rowDelta > 0)
        {
            // Step down into the first row of the next expanded group at the same column (clamped)
            if (gIdx + 1 < expanded.Count)
            {
                var nextSlots = expanded[gIdx + 1].Slots;
                var target = Math.Min(curCol, nextSlots.Length - 1);
                await SelectMediaAsync(nextSlots[target].MediaId, ctrlPressed: false, shiftPressed: shiftPressed);
            }
            else if (itemIdx < curSlots.Length - 1)
            {
                // Clamp to last item in final partial row
                await SelectMediaAsync(curSlots[^1].MediaId, ctrlPressed: false, shiftPressed: shiftPressed);
            }
        }
        else if (rowDelta < 0 && gIdx > 0)
        {
            // Step up into the last row of the previous expanded group at the same column (clamped)
            var prevSlots = expanded[gIdx - 1].Slots;
            var lastRowStart = ((prevSlots.Length - 1) / columnsPerRow) * columnsPerRow;
            var target = Math.Min(lastRowStart + curCol, prevSlots.Length - 1);
            await SelectMediaAsync(prevSlots[target].MediaId, ctrlPressed: false, shiftPressed: shiftPressed);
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

        var item = await ResolveMediaItemAsync(mediaId).ConfigureAwait(false);
        return item?.FilePath;
    }

    public async Task<MediaItem?> ResolveMediaItemAsync(int mediaId)
    {
        if (_mediaDetailsCache.TryGet(mediaId, out var cached)) return cached;

        var item = await _catalog.GetMediaByIdAsync(mediaId).ConfigureAwait(false);
        if (item is not null)
        {
            _mediaPathCache[mediaId] = item.FilePath;
            _mediaDetailsCache.Set(mediaId, item, 1);
        }
        return item;
    }

    public bool TryGetCachedFilePath(int mediaId, out string? filePath)
        => _mediaPathCache.TryGetValue(mediaId, out filePath);

    public bool TryGetCachedMediaItem(int mediaId, out MediaItem? item)
        => _mediaDetailsCache.TryGet(mediaId, out item);

    /// <summary>
    /// Resolves metadata for all currently visible tiles in ONE batched SQLite query instead of N separate queries.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, MediaItem>> ResolveMediaBatchAsync(IReadOnlyList<int> mediaIds, CancellationToken ct = default)
    {
        var result = new Dictionary<int, MediaItem>(mediaIds.Count);
        var missing = new List<int>();

        foreach (var id in mediaIds)
        {
            if (id <= 0 || result.ContainsKey(id)) continue;
            if (_mediaDetailsCache.TryGet(id, out var cached))
            {
                result[id] = cached;
            }
            else
            {
                missing.Add(id);
            }
        }

        if (missing.Count > 0)
        {
            var fetched = await _catalog.GetMediaBatchByIdsAsync(missing, ct).ConfigureAwait(false);
            foreach (var (id, item) in fetched)
            {
                _mediaPathCache[id] = item.FilePath;
                _mediaDetailsCache.Set(id, item, 1);
                result[id] = item;
            }
        }

        return result;
    }

    public async Task SetSingleItemRatingAsync(int mediaId, byte rating)
    {
        if (mediaId <= 0) return;
        await _catalog.SetRatingAsync(new[] { mediaId }, rating).ConfigureAwait(false);
        _metadataSync.NotifyMetadataDirty();

        var refreshed = await _catalog.GetMediaByIdAsync(mediaId).ConfigureAwait(false);
        if (refreshed is not null)
        {
            _mediaDetailsCache.Set(mediaId, refreshed, 1);
            await RunOnUiAsync(() =>
            {
                if (SelectedMediaId == mediaId)
                {
                    SelectedMedia = refreshed;
                }
                MediaDetailsUpdated?.Invoke(this, refreshed);
            }).ConfigureAwait(false);
        }

        if (GroupBy == MediaGroupBy.Rating || SortField == MediaSortField.Rating || FacetMinRating.HasValue || FacetOnlyUnrated)
        {
            await ExecuteQueryAsync().ConfigureAwait(false);
        }
    }

    public async Task SetSingleItemCaptionAsync(int mediaId, string caption)
    {
        if (mediaId <= 0) return;
        await _catalog.SetCaptionAsync(mediaId, caption).ConfigureAwait(false);
        _metadataSync.NotifyMetadataDirty();

        var refreshed = await _catalog.GetMediaByIdAsync(mediaId).ConfigureAwait(false);
        if (refreshed is not null)
        {
            _mediaDetailsCache.Set(mediaId, refreshed, 1);
            await RunOnUiAsync(() =>
            {
                if (SelectedMediaId == mediaId)
                {
                    SelectedMedia = refreshed;
                    EditableCaption = refreshed.Caption;
                }
                MediaDetailsUpdated?.Invoke(this, refreshed);
            }).ConfigureAwait(false);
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

    public async Task<(int DeletedCount, int FailedCount, string? LastError)> DeleteMediaItemsAsync(IReadOnlyList<int> mediaIds)
    {
        if (mediaIds.Count == 0) return (0, 0, null);

        var distinctIds = mediaIds.Distinct().ToArray();
        var itemsMap = await _catalog.GetMediaBatchByIdsAsync(distinctIds).ConfigureAwait(false);
        if (itemsMap.Count == 0) return (0, 0, null);

        // Compute neighbor item to focus after deletion (so single viewer & gallery advance smoothly)
        var deletingSet = new HashSet<int>(distinctIds);
        int nextFocusId = 0;
        var currentSlots = Slots.AsSpan().ToArray();
        var anchorIdx = SelectedIndex >= 0 ? SelectedIndex : Slots.IndexOfMediaId(distinctIds[0]);
        if (anchorIdx >= 0)
        {
            for (var i = anchorIdx + 1; i < currentSlots.Length; i++)
            {
                if (!deletingSet.Contains(currentSlots[i].MediaId))
                {
                    nextFocusId = currentSlots[i].MediaId;
                    break;
                }
            }
            if (nextFocusId == 0)
            {
                for (var i = anchorIdx - 1; i >= 0; i--)
                {
                    if (!deletingSet.Contains(currentSlots[i].MediaId))
                    {
                        nextFocusId = currentSlots[i].MediaId;
                        break;
                    }
                }
            }
        }

        // INSTANT UI SHORTCUT: Remove deleted tiles from memory (Groups + Slots) immediately so the user never waits
        // for Recycle Bin Shell I/O, SQLite write locks, or FileSystemWatcher re-scans!
        var remainingSlots = currentSlots.Where(s => !deletingSet.Contains(s.MediaId)).ToArray();
        var remainingGroups = Groups.Count == 0
            ? Groups
            : Groups
                .Select(g =>
                {
                    var kept = g.Slots.Where(s => !deletingSet.Contains(s.MediaId)).ToArray();
                    return kept.Length == g.Slots.Length
                        ? g
                        : new MediaGroupBucket
                        {
                            Key = g.Key,
                            Title = g.Title,
                            Subtitle = g.Subtitle,
                            Slots = kept,
                            IsExpanded = g.IsExpanded
                        };
                })
                .Where(g => g.Count > 0)
                .ToArray();

        await RunOnUiAsync(() =>
        {
            foreach (var id in distinctIds)
            {
                _selectedMediaIds.Remove(id);
                _mediaPathCache.TryRemove(id, out _);
            }
            _mediaDetailsCache.Clear();

            Groups = remainingGroups;
            Slots.ReplaceAll(remainingSlots);
            if (remainingSlots.Length == 0 && !HasActiveFacetFilters && ActiveFilter == ActiveNavFilter.AllMedia)
            {
                IsEmptyLibrary = true;
            }
            StatusText = distinctIds.Length == 1
                ? "Moving 1 item to Recycle Bin..."
                : $"Moving {distinctIds.Length:N0} items to Recycle Bin...";
            SlotsReloaded?.Invoke(this, EventArgs.Empty);
        }).ConfigureAwait(false);

        // Advance selection / single viewer immediately while Shell Recycle Bin runs
        if (nextFocusId > 0)
        {
            await SelectMediaAsync(nextFocusId, ctrlPressed: false, shiftPressed: false).ConfigureAwait(false);
        }
        else
        {
            await RunOnUiAsync(() =>
            {
                _selectedMediaIds.Clear();
                SelectedMediaId = 0;
                SelectedIndex = -1;
                SelectedCount = 0;
                SelectedMedia = null;
                if (IsViewerMode)
                {
                    IsViewerMode = false;
                    ViewerItemChanged?.Invoke(this, null);
                }
                SelectionChanged?.Invoke(this, EventArgs.Empty);
            }).ConfigureAwait(false);
        }

        // Suppress the redundant FileSystemWatcher echo triggered by our own Recycle Bin delete
        Volatile.Write(ref _suppressWatcherRefreshUntilTicks, DateTime.UtcNow.AddSeconds(2.5).Ticks);

        // Perform actual Windows Recycle Bin moves + single-transaction SQLite primary-key delete in background
        var succeededIds = new List<int>(distinctIds.Length);
        int failed = 0;
        string? lastError = null;

        foreach (var id in distinctIds)
        {
            if (!itemsMap.TryGetValue(id, out var item)) continue;
            var (ok, err) = await _fileOps.MoveToRecycleBinAsync(item.FilePath).ConfigureAwait(false);
            if (ok)
            {
                succeededIds.Add(id);
                await _thumbCache.DeleteAsync(id).ConfigureAwait(false);
            }
            else
            {
                failed++;
                lastError = err;
            }
        }

        if (succeededIds.Count > 0)
        {
            await _catalog.DeleteMediaByIdsAsync(succeededIds).ConfigureAwait(false);
        }

        // Only re-query the full gallery if a delete failed (to restore any item that could not be recycled)
        if (failed > 0)
        {
            await ExecuteQueryAsync().ConfigureAwait(false);
        }

        // Refresh sidebar folder/tag counts quietly in the background
        _ = RefreshSidebarAsync();

        var deleted = succeededIds.Count;
        PostOnUi(() =>
        {
            StatusText = failed == 0
                ? $"Moved {deleted:N0} {(deleted == 1 ? "item" : "items")} to Recycle Bin."
                : $"Moved {deleted:N0} to Recycle Bin ({failed:N0} failed: {lastError}).";
        });

        return (deleted, failed, lastError);
    }

    public async Task<(int CreatedCount, int FailedCount, string? LastError)> DuplicateMediaItemsAsync(IReadOnlyList<int> mediaIds)
    {
        if (mediaIds.Count == 0) return (0, 0, null);

        var itemsMap = await _catalog.GetMediaBatchByIdsAsync(mediaIds).ConfigureAwait(false);
        if (itemsMap.Count == 0) return (0, 0, null);

        int created = 0, failed = 0, lastNewMediaId = 0;
        string? lastError = null;

        PostOnUi(() => StatusText = mediaIds.Count == 1 ? "Duplicating item..." : $"Duplicating {mediaIds.Count:N0} items...");

        foreach (var id in mediaIds.Distinct())
        {
            if (!itemsMap.TryGetValue(id, out var item)) continue;
            var (newPath, err) = await _fileOps.DuplicateFileAsync(item.FilePath).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(newPath))
            {
                created++;
                var newId = await IndexSingleNewFileAsync(newPath, item).ConfigureAwait(false);
                if (newId > 0) lastNewMediaId = newId;
            }
            else
            {
                failed++;
                lastError = err;
            }
        }

        _mediaDetailsCache.Clear();
        await RefreshSidebarAsync().ConfigureAwait(false);
        await ExecuteQueryAsync().ConfigureAwait(false);

        if (lastNewMediaId > 0 && !IsViewerMode)
        {
            await SelectMediaAsync(lastNewMediaId).ConfigureAwait(false);
        }

        PostOnUi(() =>
        {
            StatusText = failed == 0
                ? $"Created {created:N0} duplicate {(created == 1 ? "file" : "files")} in the same folder."
                : $"Duplicated {created:N0} ({failed:N0} failed: {lastError}).";
        });

        return (created, failed, lastError);
    }

    public async Task<(int ConvertedCount, int SkippedCount, int FailedCount, string? LastError)> ConvertMediaItemsAsync(
        IReadOnlyList<int> mediaIds,
        MediaConvertFormat targetFormat,
        double? videoPositionSeconds = null)
    {
        if (mediaIds.Count == 0) return (0, 0, 0, null);

        var itemsMap = await _catalog.GetMediaBatchByIdsAsync(mediaIds).ConfigureAwait(false);
        if (itemsMap.Count == 0) return (0, 0, 0, null);

        int converted = 0, skipped = 0, failed = 0, lastNewMediaId = 0;
        string? lastError = null;
        var formatLabel = GetConvertFormatDisplayName(targetFormat);
        var orderedIds = mediaIds.Distinct().ToArray();

        for (var i = 0; i < orderedIds.Length; i++)
        {
            var id = orderedIds[i];
            if (!itemsMap.TryGetValue(id, out var item)) continue;

            if (!IsFormatConversionApplicable(item, targetFormat))
            {
                skipped++;
                continue;
            }

            var stepNum = i + 1;
            PostOnUi(() => StatusText = $"Converting {stepNum}/{orderedIds.Length} ({item.FileName}) to {formatLabel}...");

            var (newPath, err) = await _fileOps.ConvertFileAsync(item.FilePath, item.MediaType, targetFormat, videoPositionSeconds).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(newPath))
            {
                converted++;
                var newId = await IndexSingleNewFileAsync(newPath, item).ConfigureAwait(false);
                if (newId > 0) lastNewMediaId = newId;
            }
            else
            {
                failed++;
                lastError = err;
            }
        }

        if (converted > 0)
        {
            _mediaDetailsCache.Clear();
            await RefreshSidebarAsync().ConfigureAwait(false);
            await ExecuteQueryAsync().ConfigureAwait(false);

            if (lastNewMediaId > 0 && !IsViewerMode)
            {
                await SelectMediaAsync(lastNewMediaId).ConfigureAwait(false);
            }
        }

        PostOnUi(() =>
        {
            if (converted == 0 && failed == 0 && skipped > 0)
            {
                StatusText = $"No items needed conversion to {formatLabel}.";
            }
            else if (failed == 0)
            {
                StatusText = $"Converted {converted:N0} {(converted == 1 ? "item" : "items")} to {formatLabel} (originals preserved).";
            }
            else
            {
                StatusText = $"Converted {converted:N0} to {formatLabel} ({failed:N0} failed: {lastError}).";
            }
        });

        return (converted, skipped, failed, lastError);
    }

    public static bool IsFormatConversionApplicable(MediaItem item, MediaConvertFormat format)
    {
        var ext = Path.GetExtension(item.FileName).ToLowerInvariant();
        return format switch
        {
            MediaConvertFormat.Jpeg => item.MediaType != MediaType.Video && ext is not (".jpg" or ".jpeg" or ".jpe" or ".jfif"),
            MediaConvertFormat.Png => item.MediaType != MediaType.Video && ext != ".png",
            MediaConvertFormat.Webp => item.MediaType != MediaType.Video && ext != ".webp",
            MediaConvertFormat.Tiff => item.MediaType != MediaType.Video && ext is not (".tif" or ".tiff"),
            MediaConvertFormat.Bmp => item.MediaType != MediaType.Video && ext != ".bmp",
            MediaConvertFormat.Mp4H264 => item.MediaType == MediaType.Video,
            MediaConvertFormat.VideoFrameJpeg => item.MediaType == MediaType.Video,
            _ => false
        };
    }

    public static string GetConvertFormatDisplayName(MediaConvertFormat format) => format switch
    {
        MediaConvertFormat.Jpeg => "JPEG (.jpg)",
        MediaConvertFormat.Png => "PNG (.png — Lossless)",
        MediaConvertFormat.Webp => "WebP (.webp — Compact)",
        MediaConvertFormat.Tiff => "TIFF (.tiff — Archival)",
        MediaConvertFormat.Bmp => "BMP (.bmp)",
        MediaConvertFormat.Mp4H264 => "MP4 (H.264 / AAC)",
        MediaConvertFormat.VideoFrameJpeg => "Still Frame JPEG (.jpg)",
        _ => format.ToString()
    };

    private async Task<int> IndexSingleNewFileAsync(string newFilePath, MediaItem? sourceItem)
    {
        try
        {
            if (!File.Exists(newFilePath)) return 0;
            var fi = new FileInfo(newFilePath);
            var dir = fi.DirectoryName ?? string.Empty;
            if (!MediaFileExtensions.TryClassify(fi.Name.AsSpan(), out var mediaType)) return 0;

            var folderId = sourceItem is not null && string.Equals(sourceItem.FolderPath, dir, StringComparison.OrdinalIgnoreCase)
                ? sourceItem.FolderId
                : await _catalog.GetOrCreateFolderIdAsync(dir, null, isWatchedRoot: false).ConfigureAwait(false);

            var stub = new DiscoveredFileStub(
                folderId,
                dir,
                fi.Name,
                fi.Extension.ToLowerInvariant(),
                mediaType,
                fi.Length,
                fi.LastWriteTimeUtc.Ticks,
                0);

            var inserted = await _catalog.BulkUpsertFileStubsAsync(new[] { stub }).ConfigureAwait(false);
            if (inserted.Count == 0) return 0;

            var newId = inserted[0].MediaId;
            var meta = await _metadataReader.ReadAsync(newFilePath, mediaType).ConfigureAwait(false);

            // Preserve DateTaken from source if target format (e.g. PNG/BMP/WebP) doesn't store EXIF DateTaken
            if (meta.DateTakenUtcTicks <= 0 && sourceItem is { DateTakenUtcTicks: > 0 })
            {
                meta = meta with { DateTakenUtcTicks = sourceItem.DateTakenUtcTicks };
            }

            await _catalog.BulkUpdateMetadataAsync(new[] { (newId, meta) }).ConfigureAwait(false);

            // Carry over catalog organization (rating, flag, caption, location, tags) from source item!
            if (sourceItem is not null)
            {
                if (sourceItem.Rating > 0) await _catalog.SetRatingAsync(new[] { newId }, sourceItem.Rating).ConfigureAwait(false);
                if (sourceItem.Flag != MediaFlag.None) await _catalog.SetFlagAsync(new[] { newId }, sourceItem.Flag).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(sourceItem.Caption)) await _catalog.SetCaptionAsync(newId, sourceItem.Caption).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(sourceItem.LocationName) || sourceItem.Latitude.HasValue)
                {
                    await _catalog.SetLocationAsync(new[] { newId }, sourceItem.LocationName, sourceItem.Latitude, sourceItem.Longitude).ConfigureAwait(false);
                }
                foreach (var tag in sourceItem.Tags)
                {
                    await _catalog.AddTagAsync(new[] { newId }, tag).ConfigureAwait(false);
                }
            }

            return newId;
        }
        catch
        {
            return 0;
        }
    }

    // ─── Phase 3: Non-Destructive Photo Editor, Batch Export & Video Trimming ───

    public Task<PhotoEditRecipe?> GetEditRecipeAsync(int mediaId, CancellationToken ct = default)
        => _catalog.GetEditRecipeAsync(mediaId, ct);

    public async Task SaveEditRecipeAsync(int mediaId, PhotoEditRecipe? recipe, DecodedImageBuffer? renderedPreview = null)
    {
        var effectiveRecipe = recipe is null || recipe.IsIdentity ? null : recipe.Clone();
        await _catalog.SaveEditRecipeAsync(mediaId, effectiveRecipe).ConfigureAwait(false);
        ViewerPreload.Invalidate(mediaId);
        _mediaDetailsCache.Remove(mediaId);

        if (effectiveRecipe is not null)
        {
            byte[]? thumbBytes = null;
            if (renderedPreview is not null)
            {
                thumbBytes = _photoEditService.EncodePreviewThumbnail(renderedPreview, 320, 82);
            }
            else
            {
                var item = await _catalog.GetMediaByIdAsync(mediaId).ConfigureAwait(false);
                if (item is not null && File.Exists(item.FilePath))
                {
                    var decoded = await _imageDecoder.DecodeBgraAsync(item.FilePath, item.MediaType, 480).ConfigureAwait(false);
                    if (decoded is not null)
                    {
                        var (rendered, _) = _photoEditService.Render(decoded, effectiveRecipe);
                        thumbBytes = _photoEditService.EncodePreviewThumbnail(rendered, 320, 82);
                    }
                }
            }

            if (thumbBytes is { Length: > 0 })
            {
                await ThumbnailScheduler.UpdateCachedThumbnailAsync(mediaId, thumbBytes).ConfigureAwait(false);
            }
            else
            {
                await ThumbnailScheduler.InvalidateAsync(mediaId).ConfigureAwait(false);
            }
        }
        else
        {
            await ThumbnailScheduler.InvalidateAsync(mediaId).ConfigureAwait(false);
        }

        var updated = await _catalog.GetMediaByIdAsync(mediaId).ConfigureAwait(false);
        if (updated is not null)
        {
            _mediaDetailsCache.Set(mediaId, updated, 1);
        }

        PostOnUi(() =>
        {
            if (updated is not null)
            {
                if (SelectedMediaId == mediaId)
                {
                    SelectedMedia = updated;
                }
                MediaDetailsUpdated?.Invoke(this, updated);
            }
            MediaThumbnailInvalidated?.Invoke(this, mediaId);
            StatusText = effectiveRecipe is null
                ? "Non-destructive edits cleared."
                : "Non-destructive edits saved (original untouched).";
        });
    }

    public async Task<(bool Success, string? Error)> SaveEditedOverOriginalAsync(int mediaId, PhotoEditRecipe recipe)
    {
        var item = await _catalog.GetMediaByIdAsync(mediaId).ConfigureAwait(false);
        if (item is null) return (false, "Media item not found.");

        Volatile.Write(ref _suppressWatcherRefreshUntilTicks, DateTime.UtcNow.AddSeconds(3).Ticks);
        var (ok, err) = await _photoEditService.SaveOverOriginalAsync(item.FilePath, item.MediaType, recipe).ConfigureAwait(false);
        if (!ok) return (false, err);

        // Pixels are now baked into the file (with untouched backup in .winpic_originals/), so clear the stacked recipe
        await _catalog.SaveEditRecipeAsync(mediaId, null).ConfigureAwait(false);
        await ThumbnailScheduler.InvalidateAsync(mediaId).ConfigureAwait(false);
        ViewerPreload.Invalidate(mediaId);
        _mediaDetailsCache.Remove(mediaId);

        // Refresh file size & pixel dimensions in catalog
        try
        {
            var meta = await _metadataReader.ReadAsync(item.FilePath, item.MediaType).ConfigureAwait(false);
            await _catalog.BulkUpdateMetadataAsync(new[] { (mediaId, meta) }).ConfigureAwait(false);
        }
        catch { }

        var updated = await _catalog.GetMediaByIdAsync(mediaId).ConfigureAwait(false);
        if (updated is not null)
        {
            _mediaDetailsCache.Set(mediaId, updated, 1);
        }

        PostOnUi(() =>
        {
            if (updated is not null)
            {
                if (SelectedMediaId == mediaId) SelectedMedia = updated;
                MediaDetailsUpdated?.Invoke(this, updated);
            }
            MediaThumbnailInvalidated?.Invoke(this, mediaId);
            StatusText = $"Saved changes to {item.FileName} (original safely backed up in .winpic_originals).";
        });

        return (true, null);
    }

    public async Task<(bool Success, string? Error)> RevertToOriginalAsync(int mediaId)
    {
        var item = await _catalog.GetMediaByIdAsync(mediaId).ConfigureAwait(false);
        if (item is null) return (false, "Media item not found.");

        var restoredFile = false;
        if (_photoEditService.HasOriginalBackup(item.FilePath))
        {
            Volatile.Write(ref _suppressWatcherRefreshUntilTicks, DateTime.UtcNow.AddSeconds(3).Ticks);
            var (ok, err) = await _photoEditService.RevertOriginalBackupAsync(item.FilePath).ConfigureAwait(false);
            if (!ok) return (false, err);
            restoredFile = true;

            try
            {
                var meta = await _metadataReader.ReadAsync(item.FilePath, item.MediaType).ConfigureAwait(false);
                await _catalog.BulkUpdateMetadataAsync(new[] { (mediaId, meta) }).ConfigureAwait(false);
            }
            catch { }
        }

        await _catalog.SaveEditRecipeAsync(mediaId, null).ConfigureAwait(false);
        await ThumbnailScheduler.InvalidateAsync(mediaId).ConfigureAwait(false);
        ViewerPreload.Invalidate(mediaId);
        _mediaDetailsCache.Remove(mediaId);

        var updated = await _catalog.GetMediaByIdAsync(mediaId).ConfigureAwait(false);
        if (updated is not null)
        {
            _mediaDetailsCache.Set(mediaId, updated, 1);
        }

        PostOnUi(() =>
        {
            if (updated is not null)
            {
                if (SelectedMediaId == mediaId) SelectedMedia = updated;
                MediaDetailsUpdated?.Invoke(this, updated);
            }
            MediaThumbnailInvalidated?.Invoke(this, mediaId);
            StatusText = restoredFile
                ? $"Reverted {item.FileName} to original backup."
                : $"Cleared non-destructive edits on {item.FileName}.";
        });

        return (true, null);
    }

    public async Task<bool> CopyEditRecipeFromMediaAsync(int mediaId)
    {
        var recipe = await _catalog.GetEditRecipeAsync(mediaId).ConfigureAwait(false);
        if (recipe is null || recipe.IsIdentity)
        {
            PostOnUi(() => StatusText = "This photo has no non-destructive edits to copy.");
            return false;
        }

        PostOnUi(() =>
        {
            CopiedEditRecipe = recipe.Clone();
            StatusText = "Copied photo edit settings to clipboard.";
        });
        return true;
    }

    public async Task<int> PasteCopiedEditsAsync(IReadOnlyList<int> mediaIds)
    {
        var recipe = CopiedEditRecipe;
        if (recipe is null || recipe.IsIdentity || mediaIds.Count == 0) return 0;

        var batch = await _catalog.GetMediaBatchByIdsAsync(mediaIds).ConfigureAwait(false);
        var applied = 0;

        foreach (var id in mediaIds.Distinct())
        {
            if (!batch.TryGetValue(id, out var item) || item.MediaType == MediaType.Video) continue;

            // Paste tone/color/detail/preset adjustments (excluding photo-specific retouch clicks & crop)
            var pasted = recipe.Clone();
            pasted.RetouchOps.Clear();
            await SaveEditRecipeAsync(id, pasted).ConfigureAwait(false);
            applied++;
        }

        PostOnUi(() => StatusText = $"Applied copied edits to {applied:N0} {(applied == 1 ? "photo" : "photos")}.");
        return applied;
    }

    public async Task<(int Exported, int Failed, string? LastError)> BatchExportPhotosAsync(
        IReadOnlyList<MediaItem> items,
        BatchExportOptions options,
        IProgress<(int Done, int Total, string FileName)>? progress = null,
        CancellationToken ct = default)
    {
        var photoItems = items.Where(i => i.MediaType != MediaType.Video).ToList();
        var exported = 0;
        var failed = 0;
        string? lastError = null;

        for (var i = 0; i < photoItems.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = photoItems[i];
            progress?.Report((i, photoItems.Count, item.FileName));

            PhotoEditRecipe? recipe = null;
            if (options.ApplyNonDestructiveEdits)
            {
                recipe = await _catalog.GetEditRecipeAsync(item.MediaId, ct).ConfigureAwait(false);
            }

            var (outPath, err) = await _photoEditService.ExportEditedPhotoAsync(
                item.FilePath,
                item.MediaType,
                recipe,
                options,
                ct).ConfigureAwait(false);

            if (!string.IsNullOrEmpty(outPath)) exported++;
            else
            {
                failed++;
                lastError = err;
            }
        }

        progress?.Report((photoItems.Count, photoItems.Count, "Done"));
        PostOnUi(() =>
        {
            StatusText = failed == 0
                ? $"Exported {exported:N0} {(exported == 1 ? "photo" : "photos")} to {options.DestinationFolder}"
                : $"Exported {exported:N0} photos ({failed:N0} failed: {lastError})";
        });

        return (exported, failed, lastError);
    }

    public async Task<(string? OutputPath, string? Error)> TrimVideoAsync(
        MediaItem videoItem,
        double startSeconds,
        double endSeconds,
        bool losslessStreamCopy,
        CancellationToken ct = default)
    {
        if (videoItem.MediaType != MediaType.Video)
            return (null, "Selected item is not a video.");

        var dir = Path.GetDirectoryName(videoItem.FilePath) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(videoItem.FilePath);
        var ext = losslessStreamCopy ? Path.GetExtension(videoItem.FilePath) : ".mp4";
        if (string.IsNullOrEmpty(ext)) ext = ".mp4";

        var outputPath = Path.Combine(dir, $"{stem} - Trimmed{ext}");
        var counter = 2;
        while (File.Exists(outputPath))
        {
            outputPath = Path.Combine(dir, $"{stem} - Trimmed ({counter++}){ext}");
        }

        PostOnUi(() => StatusText = losslessStreamCopy
            ? $"Trimming {videoItem.FileName} (lossless stream copy)..."
            : $"Trimming {videoItem.FileName} (frame-accurate H.264 re-encode)...");

        Volatile.Write(ref _suppressWatcherRefreshUntilTicks, DateTime.UtcNow.AddSeconds(3).Ticks);
        var (ok, err) = await _videoProcessor.TrimVideoAsync(
            videoItem.FilePath,
            outputPath,
            startSeconds,
            endSeconds,
            losslessStreamCopy,
            ct).ConfigureAwait(false);

        if (!ok)
        {
            PostOnUi(() => StatusText = $"Video trim failed: {err}");
            return (null, err);
        }

        var newId = await IndexSingleNewFileAsync(outputPath, videoItem).ConfigureAwait(false);
        _mediaDetailsCache.Clear();
        await RefreshSidebarAsync().ConfigureAwait(false);
        await ExecuteQueryAsync().ConfigureAwait(false);

        if (newId > 0 && !IsViewerMode)
        {
            await SelectMediaAsync(newId).ConfigureAwait(false);
        }

        PostOnUi(() => StatusText = $"Saved trimmed video: {Path.GetFileName(outputPath)}");
        return (outputPath, null);
    }

    // ─── Phase 4: People & Face Regions, Create Suite, Print Studio ───

    public void BeginPeopleHubSession()
    {
        _isPeopleHubSessionActive = true;
        _peopleHubHasPendingChanges = false;
        _deferredCatalogRefreshWhileModal = false;
        _catalogRefreshTimer.Change(Timeout.Infinite, Timeout.Infinite);
        Interlocked.Exchange(ref _catalogRefreshPending, 0);
        CancelAutoFaceScan();
        _metadataSync.SetPaused(true);
    }

    public void ScheduleAutoFaceScan(int delayMs = 2500)
    {
        if (_disposed || _isPeopleHubSessionActive) return;
        if (!_settings.Current.EnableOnnxLocalAi || !_settings.Current.AutoScanFacesInBackground) return;
        if (!_peopleService.IsFaceAiReady) return;

        try
        {
            _autoFaceScanTimer.Change(Math.Max(250, delayMs), Timeout.Infinite);
        }
        catch (ObjectDisposedException) { }
    }

    public void CancelAutoFaceScan()
    {
        try { _autoFaceScanTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
        var cts = Interlocked.Exchange(ref _autoFaceScanCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }
    }

    private async Task RunAutoFaceScanAsync()
    {
        if (_disposed || _isPeopleHubSessionActive) return;
        if (!_settings.Current.EnableOnnxLocalAi || !_settings.Current.AutoScanFacesInBackground) return;
        if (!_peopleService.IsFaceAiReady) return;
        if (!await _autoFaceScanLock.WaitAsync(0).ConfigureAwait(false)) return;

        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _autoFaceScanCts, cts);
        try { prev?.Cancel(); prev?.Dispose(); } catch { }
        var ct = cts.Token;

        try
        {
            var pending = await _catalog.GetUnscannedPhotoCountForFacesAsync(ct).ConfigureAwait(false);
            if (pending <= 0 || ct.IsCancellationRequested || _isPeopleHubSessionActive) return;

            var lastUiUpdateTicks = 0L;
            var progress = new Progress<FaceScanProgress>(p =>
            {
                if (ct.IsCancellationRequested || _disposed) return;
                var now = Environment.TickCount64;
                if (p.Scanned < p.Total && now - Interlocked.Read(ref lastUiUpdateTicks) < 350) return;
                Interlocked.Exchange(ref lastUiUpdateTicks, now);

                PostOnUi(() =>
                {
                    if (_disposed || ct.IsCancellationRequested) return;
                    IndexingStatusText = p.Total > 0
                        ? $"Auto face scan: {p.Scanned:N0}/{p.Total:N0} ({p.FacesDetected:N0} faces)"
                        : "Up to date";
                }, lowPriority: true);
            });

            var (scanned, facesFound, _) = await Task.Run(
                () => _peopleService.ScanLibraryPendingAsync(progress, resetAllFirst: false, ct),
                ct).ConfigureAwait(false);

            if (!ct.IsCancellationRequested && !_disposed)
            {
                PostOnUi(() =>
                {
                    if (!IsIndexing) IndexingStatusText = "Up to date";
                    if (scanned > 0)
                    {
                        StatusText = facesFound > 0
                            ? $"Auto face scan finished: found {facesFound:N0} {(facesFound == 1 ? "face" : "faces")} in {scanned:N0} new {(scanned == 1 ? "photo" : "photos")}. Open People Hub to review."
                            : $"Auto face scan finished ({scanned:N0} new {(scanned == 1 ? "photo" : "photos")} scanned).";
                    }
                }, lowPriority: true);
            }
        }
        catch (OperationCanceledException)
        {
            PostOnUi(() =>
            {
                if (!IsIndexing) IndexingStatusText = "Up to date";
            }, lowPriority: true);
        }
        catch
        {
            PostOnUi(() =>
            {
                if (!IsIndexing) IndexingStatusText = "Up to date";
            }, lowPriority: true);
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _autoFaceScanCts, null, cts), cts))
            {
                cts.Dispose();
            }
            _autoFaceScanLock.Release();
        }
    }

    public async Task EndPeopleHubSessionAsync()
    {
        _isPeopleHubSessionActive = false;
        var hadChanges = _peopleHubHasPendingChanges;
        var hadDeferredRefresh = _deferredCatalogRefreshWhileModal;
        _peopleHubHasPendingChanges = false;
        _deferredCatalogRefreshWhileModal = false;

        _metadataSync.SetPaused(false);

        if (hadChanges)
        {
            Volatile.Write(ref _suppressWatcherRefreshUntilTicks, DateTime.UtcNow.AddSeconds(5).Ticks);
            _mediaDetailsCache.Clear();
            await RefreshSidebarAsync().ConfigureAwait(false);
            await RefreshSelectionAfterMutationAsync(requeryGrid: false).ConfigureAwait(false);
            _metadataSync.NotifyMetadataDirty();
        }
        else if (hadDeferredRefresh)
        {
            await FlushCoalescedCatalogRefreshAsync().ConfigureAwait(false);
        }
    }

    public Task<IReadOnlyList<FaceRegionItem>> GetFaceRegionsAsync(int mediaId, CancellationToken ct = default)
        => _catalog.GetFaceRegionsForMediaAsync(mediaId, ct);

    public async Task<IReadOnlyList<FaceRegionItem>> ScanSinglePhotoFacesAsync(MediaItem item, CancellationToken ct = default)
    {
        var faces = await _peopleService.ScanSinglePhotoAsync(item.MediaId, item.FilePath, item.MediaType, ct).ConfigureAwait(false);
        PostOnUi(() => StatusText = faces.Count == 0
            ? $"No faces detected in {item.FileName}."
            : $"Detected {faces.Count} {(faces.Count == 1 ? "face" : "faces")} in {item.FileName}.");
        return faces;
    }

    public async Task<FaceRegionItem> AddManualFaceAsync(int mediaId, float x, float y, float w, float h, string? personName)
    {
        var created = await _catalog.AddManualFaceRegionAsync(mediaId, x, y, w, h, personName).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(personName))
        {
            _metadataSync.NotifyMetadataDirty();
            await RefreshSidebarAsync().ConfigureAwait(false);
            await RefreshSelectionAfterMutationAsync(requeryGrid: false).ConfigureAwait(false);
        }
        return created;
    }

    public async Task AssignFacesToPersonAsync(IReadOnlyList<int> faceIds, string displayName)
    {
        await _catalog.AssignFacesToPersonAsync(faceIds, displayName).ConfigureAwait(false);
        if (_isPeopleHubSessionActive)
        {
            _peopleHubHasPendingChanges = true;
            PostOnUi(() => StatusText = $"Tagged {faceIds.Count} {(faceIds.Count == 1 ? "face" : "faces")} as {displayName}.");
            return;
        }

        Volatile.Write(ref _suppressWatcherRefreshUntilTicks, DateTime.UtcNow.AddSeconds(3).Ticks);
        _metadataSync.NotifyMetadataDirty();
        await RefreshSidebarAsync().ConfigureAwait(false);
        await RefreshSelectionAfterMutationAsync(requeryGrid: false).ConfigureAwait(false);
        PostOnUi(() => StatusText = $"Tagged {faceIds.Count} {(faceIds.Count == 1 ? "face" : "faces")} as {displayName}.");
    }

    public async Task RemoveFaceRegionAsync(int faceId, bool deleteRegion)
    {
        await _catalog.RemoveFaceRegionAsync(faceId, deleteRegion).ConfigureAwait(false);
        if (_isPeopleHubSessionActive)
        {
            _peopleHubHasPendingChanges = true;
            return;
        }
        _metadataSync.NotifyMetadataDirty();
    }

    public Task<IReadOnlyList<PersonSummary>> GetPeopleSummariesAsync(CancellationToken ct = default)
        => _catalog.GetPeopleSummariesAsync(ct);

    public Task<IReadOnlyList<FaceRegionItem>> GetUnconfirmedFacesForPersonAsync(int personId, int limit = 25000, CancellationToken ct = default)
        => _catalog.GetUnconfirmedFacesForPersonAsync(personId, limit, ct);

    public async Task ClearUnconfirmedSuggestionsForPersonAsync(int personId)
    {
        await _catalog.ClearUnconfirmedSuggestionsForPersonAsync(personId).ConfigureAwait(false);
        if (_isPeopleHubSessionActive)
        {
            _peopleHubHasPendingChanges = true;
        }
        PostOnUi(() => StatusText = "Cleared unconfirmed face suggestions.");
    }

    public async Task ClearFaceSuggestionsAsync(IReadOnlyList<int> faceIds)
    {
        if (faceIds.Count == 0) return;
        await _catalog.ClearFaceSuggestionsAsync(faceIds).ConfigureAwait(false);
        if (_isPeopleHubSessionActive)
        {
            _peopleHubHasPendingChanges = true;
        }
        PostOnUi(() => StatusText = $"Cleared {faceIds.Count:N0} face {(faceIds.Count == 1 ? "suggestion" : "suggestions")}.");
    }

    public async Task DeleteFaceRegionsAsync(IReadOnlyList<int> faceIds)
    {
        if (faceIds.Count == 0) return;
        await _catalog.DeleteFaceRegionsAsync(faceIds).ConfigureAwait(false);
        if (_isPeopleHubSessionActive)
        {
            _peopleHubHasPendingChanges = true;
        }
        PostOnUi(() => StatusText = $"Removed {faceIds.Count:N0} face {(faceIds.Count == 1 ? "detection" : "detections")}.");
    }

    public async Task SetPersonBirthDateAsync(int personId, long? birthUtcTicks)
    {
        await _catalog.SetPersonBirthDateAsync(personId, birthUtcTicks).ConfigureAwait(false);
        if (_isPeopleHubSessionActive)
        {
            _peopleHubHasPendingChanges = true;
        }
    }

    public async Task<int> RematchUnconfirmedSuggestionsAsync(CancellationToken ct = default)
    {
        var updated = await _peopleService.RematchAllUnconfirmedSuggestionsAsync(ct).ConfigureAwait(false);
        PostOnUi(() => StatusText = updated == 0
            ? "Face suggestions are already up to date with your latest people and dates."
            : $"Refined {updated:N0} face {(updated == 1 ? "suggestion" : "suggestions")} using photo dates and birth dates.");
        return updated;
    }

    public async Task RenamePersonAsync(int personId, string newDisplayName)
    {
        await _catalog.RenamePersonAsync(personId, newDisplayName).ConfigureAwait(false);
        if (_isPeopleHubSessionActive)
        {
            _peopleHubHasPendingChanges = true;
            PostOnUi(() => StatusText = $"Renamed person to '{newDisplayName}'.");
            return;
        }

        Volatile.Write(ref _suppressWatcherRefreshUntilTicks, DateTime.UtcNow.AddSeconds(3).Ticks);
        _metadataSync.NotifyMetadataDirty();
        await RefreshSidebarAsync().ConfigureAwait(false);
        PostOnUi(() => StatusText = $"Renamed person to '{newDisplayName}'.");
    }

    public async Task MergePeopleAsync(int sourcePersonId, int targetPersonId)
    {
        await _catalog.MergePeopleAsync(sourcePersonId, targetPersonId).ConfigureAwait(false);
        if (_isPeopleHubSessionActive)
        {
            _peopleHubHasPendingChanges = true;
            PostOnUi(() => StatusText = "Merged people and updated face centroids.");
            return;
        }

        Volatile.Write(ref _suppressWatcherRefreshUntilTicks, DateTime.UtcNow.AddSeconds(3).Ticks);
        _metadataSync.NotifyMetadataDirty();
        await RefreshSidebarAsync().ConfigureAwait(false);
        PostOnUi(() => StatusText = "Merged people and updated face centroids.");
    }

    public async Task DeletePersonAsync(int personId)
    {
        await _catalog.DeletePersonAsync(personId).ConfigureAwait(false);
        if (_isPeopleHubSessionActive)
        {
            _peopleHubHasPendingChanges = true;
            PostOnUi(() => StatusText = "Removed person from People Hub.");
            return;
        }

        await RefreshSidebarAsync().ConfigureAwait(false);
        PostOnUi(() => StatusText = "Removed person from People Hub.");
    }

    public void FilterGalleryByPerson(string personDisplayName)
    {
        if (string.IsNullOrWhiteSpace(personDisplayName)) return;
        IsViewerMode = false;
        IncludedTagFilters.Clear();
        ExcludedTagFilters.Clear();
        IncludedTagFilters.Add($"People/{personDisplayName.Trim()}");
        ActiveHeaderTitle = $"Person: {personDisplayName.Trim()}";
        TriggerFilterQuery();
    }

    public async Task<(string? OutputPath, string? Error)> SaveCreatedPhotoAndIndexAsync(
        DecodedImageBuffer buffer,
        string destinationFolder,
        string fileStem,
        MediaItem? referenceSource = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(destinationFolder);
        var outPath = WindowsMediaFileOperationsService.GenerateUniquePath(destinationFolder, fileStem, ".jpg");

        Volatile.Write(ref _suppressWatcherRefreshUntilTicks, DateTime.UtcNow.AddSeconds(3).Ticks);
        var (savedPath, err) = await _createSuiteService.SaveBufferAsJpegAsync(buffer, outPath, quality: 92, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(savedPath)) return (null, err);

        var newId = await IndexSingleNewFileAsync(savedPath, referenceSource).ConfigureAwait(false);
        _mediaDetailsCache.Clear();
        await RefreshSidebarAsync().ConfigureAwait(false);
        await ExecuteQueryAsync().ConfigureAwait(false);

        if (newId > 0 && !IsViewerMode)
        {
            await SelectMediaAsync(newId).ConfigureAwait(false);
        }

        PostOnUi(() => StatusText = $"Saved {Path.GetFileName(savedPath)} and added to library.");
        return (savedPath, null);
    }

    public async Task RefreshThumbnailsAsync(IReadOnlyList<int> mediaIds)
    {
        if (mediaIds.Count == 0) return;
        var distinct = mediaIds.Distinct().ToArray();

        foreach (var id in distinct)
        {
            await ThumbnailScheduler.InvalidateAsync(id).ConfigureAwait(false);
        }

        await RunOnUiAsync(() =>
        {
            foreach (var id in distinct)
            {
                MediaThumbnailInvalidated?.Invoke(this, id);
            }
            StatusText = distinct.Length == 1
                ? "Refreshed thumbnail."
                : $"Refreshed {distinct.Length:N0} thumbnails.";
        }).ConfigureAwait(false);
    }

    public async Task AfterBatchRenameOrImportAsync()
    {
        _mediaPathCache.Clear();
        _mediaDetailsCache.Clear();
        await RefreshSidebarAsync().ConfigureAwait(false);
        await ExecuteQueryAsync().ConfigureAwait(false);
        if (SelectedMediaId > 0)
        {
            await RefreshSelectionAfterMutationAsync(requeryGrid: false).ConfigureAwait(false);
        }
        ScheduleAutoFaceScan(1500);
    }

    private async Task RefreshSelectionAfterMutationAsync(bool requeryGrid = true)
    {
        var selectedIds = GetSelectedMediaIds();
        if (selectedIds.Length > 0)
        {
            var batch = await _catalog.GetMediaBatchByIdsAsync(selectedIds).ConfigureAwait(false);
            foreach (var kv in batch)
            {
                _mediaDetailsCache.Set(kv.Key, kv.Value, 1);
            }
            var primary = SelectedMediaId > 0 ? batch.GetValueOrDefault(SelectedMediaId) : null;
            await RunOnUiAsync(() =>
            {
                if (SelectedMediaId > 0)
                {
                    SelectedMedia = primary;
                    EditableCaption = primary?.Caption ?? string.Empty;
                }
                foreach (var item in batch.Values)
                {
                    MediaDetailsUpdated?.Invoke(this, item);
                }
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
                SyncVisibleFoldersInPlace(BuildVisibleFolders(folders, _collapsedFolderIds));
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

        if (!e.IsRunning && e.DiscoveredCount > 0)
        {
            ScheduleAutoFaceScan(2500);
        }
    }

    private void OnMetadataSyncFileWriting(object? sender, string filePath)
    {
        _watcher.IgnorePathTemporarily(filePath, TimeSpan.FromSeconds(12));
        Volatile.Write(ref _suppressWatcherRefreshUntilTicks, DateTime.UtcNow.AddSeconds(5).Ticks);
    }

    private void OnMetadataSyncStatusChanged(object? sender, MetadataSyncStatus status)
    {
        // Suppress FileSystemWatcher gallery refreshes caused by our own background XMP/EXIF writes
        if (status.IsSyncing || status.PendingCount > 0)
        {
            Volatile.Write(ref _suppressWatcherRefreshUntilTicks, DateTime.UtcNow.AddSeconds(5).Ticks);
        }

        PostOnUi(() =>
        {
            MetadataSyncStatusText = status.LastMessage ?? (status.PendingCount > 0 ? $"{status.PendingCount} pending sync" : "Metadata synced");
        }, lowPriority: true);
    }

    private void OnCatalogUpdated(object? sender, EventArgs e)
    {
        if (_disposed) return;
        if (_isPeopleHubSessionActive)
        {
            _deferredCatalogRefreshWhileModal = true;
            return;
        }
        if (ReferenceEquals(sender, _watcher) &&
            (_metadataSync.CurrentStatus.IsSyncing || DateTime.UtcNow.Ticks < Volatile.Read(ref _suppressWatcherRefreshUntilTicks)))
        {
            return;
        }

        if (ReferenceEquals(sender, _watcher))
        {
            ScheduleAutoFaceScan(3000);
        }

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

        if (_isPeopleHubSessionActive)
        {
            _deferredCatalogRefreshWhileModal = true;
            return;
        }

        try
        {
            _mediaDetailsCache.Clear();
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
        _metadataSync.FileWriting -= OnMetadataSyncFileWriting;

        _catalogRefreshTimer.Dispose();
        CancelAutoFaceScan();
        _autoFaceScanTimer.Dispose();
        _autoFaceScanLock.Dispose();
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
        _mediaDetailsCache.Dispose();
    }
}
