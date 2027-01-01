using System.Collections.Concurrent;
using WinPic.Core.Abstractions;
using WinPic.Core.Models;

namespace WinPic.Core.Services;

/// <summary>
/// Watches root library folders for live additions, edits, renames, and deletions.
/// Uses a 400ms debounce window to absorb file-copy storms cleanly.
/// </summary>
public sealed class FolderWatcherService : IFolderWatcherService
{
    private readonly ICatalogRepository _catalog;
    private readonly IMetadataReader _metadataReader;
    private readonly ConcurrentDictionary<string, FileSystemWatcher> _watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _pendingUpserts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _pendingDeletes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<(string OldPath, string NewPath)> _pendingRenames = new();
    private readonly ConcurrentDictionary<string, long> _suppressedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _debounceTimer;
    private readonly SemaphoreSlim _flushLock = new(1, 1);
    private bool _disposed;

    public event EventHandler? FilesChanged;

    public FolderWatcherService(ICatalogRepository catalog, IMetadataReader metadataReader)
    {
        _catalog = catalog;
        _metadataReader = metadataReader;
        _debounceTimer = new Timer(_ => _ = FlushPendingAsync(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void WatchFolder(string path)
    {
        if (_disposed || !Directory.Exists(path)) return;
        var fullPath = Path.GetFullPath(path).TrimEnd('\\');

        if (_watchers.ContainsKey(fullPath)) return;

        var watcher = new FileSystemWatcher(fullPath)
        {
            IncludeSubdirectories = true,
            InternalBufferSize = 65536,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
        };

        watcher.Created += OnCreatedOrChanged;
        watcher.Changed += OnCreatedOrChanged;
        watcher.Deleted += OnDeleted;
        watcher.Renamed += OnRenamed;
        watcher.EnableRaisingEvents = true;

        if (!_watchers.TryAdd(fullPath, watcher))
        {
            watcher.Dispose();
        }
    }

    public void UnwatchFolder(string path)
    {
        var fullPath = Path.GetFullPath(path).TrimEnd('\\');
        if (_watchers.TryRemove(fullPath, out var watcher))
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
        }
    }

    public void UnwatchAll()
    {
        foreach (var key in _watchers.Keys.ToList())
        {
            UnwatchFolder(key);
        }
    }

    public void IgnorePathTemporarily(string filePath, TimeSpan? duration = null)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        try
        {
            var full = Path.GetFullPath(filePath);
            var untilTicks = DateTime.UtcNow.Add(duration ?? TimeSpan.FromSeconds(10)).Ticks;
            _suppressedPaths[full] = untilTicks;

            // Prune expired entries occasionally so dictionary never grows unbounded
            if (_suppressedPaths.Count > 512)
            {
                var now = DateTime.UtcNow.Ticks;
                foreach (var kv in _suppressedPaths)
                {
                    if (kv.Value < now) _suppressedPaths.TryRemove(kv.Key, out _);
                }
            }
        }
        catch { }
    }

    private bool IsPathSuppressed(string filePath)
    {
        if (_suppressedPaths.IsEmpty || string.IsNullOrWhiteSpace(filePath)) return false;
        try
        {
            var full = Path.GetFullPath(filePath);
            if (_suppressedPaths.TryGetValue(full, out var untilTicks))
            {
                if (DateTime.UtcNow.Ticks <= untilTicks) return true;
                _suppressedPaths.TryRemove(full, out _);
            }
        }
        catch { }
        return false;
    }

    private void OnCreatedOrChanged(object sender, FileSystemEventArgs e)
    {
        if (!MediaFileExtensions.IsSupported(e.FullPath)) return;
        if (IsPathSuppressed(e.FullPath)) return;
        _pendingDeletes.TryRemove(e.FullPath, out _);
        _pendingUpserts[e.FullPath] = 0;
        ScheduleFlush();
    }

    private void OnDeleted(object sender, FileSystemEventArgs e)
    {
        if (!MediaFileExtensions.IsSupported(e.FullPath)) return;
        if (IsPathSuppressed(e.FullPath)) return;
        _pendingUpserts.TryRemove(e.FullPath, out _);
        _pendingDeletes[e.FullPath] = 0;
        ScheduleFlush();
    }

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        if (IsPathSuppressed(e.FullPath) || IsPathSuppressed(e.OldFullPath)) return;
        if (MediaFileExtensions.IsSupported(e.OldFullPath) || MediaFileExtensions.IsSupported(e.FullPath))
        {
            _pendingRenames.Enqueue((e.OldFullPath, e.FullPath));
            ScheduleFlush();
        }
    }

    private void ScheduleFlush()
    {
        if (!_disposed)
        {
            _debounceTimer.Change(400, Timeout.Infinite);
        }
    }

    private async Task FlushPendingAsync()
    {
        if (_disposed) return;
        if (!await _flushLock.WaitAsync(0).ConfigureAwait(false)) return;

        try
        {
            var changed = false;

            while (_pendingRenames.TryDequeue(out var rename))
            {
                if (MediaFileExtensions.IsSupported(rename.NewPath))
                {
                    var ntfsId = StorageHardwareDetector.TryGetNtfsFileId(rename.NewPath);
                    var moved = await _catalog.TryMoveMediaAsync(rename.OldPath, rename.NewPath, ntfsId).ConfigureAwait(false);
                    if (!moved && File.Exists(rename.NewPath))
                    {
                        _pendingUpserts[rename.NewPath] = 0;
                    }
                    changed = true;
                }
                else
                {
                    await _catalog.DeleteMediaByPathAsync(rename.OldPath).ConfigureAwait(false);
                    changed = true;
                }
            }

            foreach (var delPath in _pendingDeletes.Keys.ToList())
            {
                if (_pendingDeletes.TryRemove(delPath, out _))
                {
                    await _catalog.DeleteMediaByPathAsync(delPath).ConfigureAwait(false);
                    changed = true;
                }
            }

            var stubs = new List<DiscoveredFileStub>();
            foreach (var path in _pendingUpserts.Keys.ToList())
            {
                if (!_pendingUpserts.TryRemove(path, out _)) continue;
                if (!File.Exists(path) || !MediaFileExtensions.TryClassify(path.AsSpan(), out var mediaType)) continue;

                try
                {
                    var fi = new FileInfo(path);
                    var dir = fi.DirectoryName ?? string.Empty;
                    var folderId = await _catalog.GetOrCreateFolderIdAsync(dir, null, isWatchedRoot: false).ConfigureAwait(false);
                    var ntfsId = StorageHardwareDetector.TryGetNtfsFileId(path);
                    stubs.Add(new DiscoveredFileStub(folderId, dir, fi.Name, fi.Extension, mediaType, fi.Length, fi.LastWriteTimeUtc.Ticks, ntfsId));
                }
                catch
                {
                    // File may still be locked by writer; skip quietly
                }
            }

            if (stubs.Count > 0)
            {
                var needsMeta = await _catalog.BulkUpsertFileStubsAsync(stubs).ConfigureAwait(false);
                var metaUpdates = new List<(int, ExtractedMetadata)>(needsMeta.Count);
                foreach (var (mediaId, filePath, mediaType) in needsMeta)
                {
                    var meta = await _metadataReader.ReadAsync(filePath, mediaType).ConfigureAwait(false);
                    metaUpdates.Add((mediaId, meta));
                }
                if (metaUpdates.Count > 0)
                {
                    await _catalog.BulkUpdateMetadataAsync(metaUpdates).ConfigureAwait(false);
                }
                changed = true;
            }

            if (changed)
            {
                FilesChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        finally
        {
            _flushLock.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _debounceTimer.Dispose();
        UnwatchAll();
        _flushLock.Dispose();
    }
}
