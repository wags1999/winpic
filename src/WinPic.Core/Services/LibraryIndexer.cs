using System.Collections.Frozen;
using System.IO.Enumeration;
using System.Threading.Channels;
using WinPic.Core.Abstractions;
using WinPic.Core.Models;

namespace WinPic.Core.Services;

/// <summary>
/// Two-stage asynchronous Channel pipeline:
/// Stage 1: Fast FileSystemEnumerable discovery + batched SQLite stub upserts (gallery appears immediately).
/// Stage 2: Storage-aware parallel metadata extraction (EXIF/XMP/IPTC/Video) + batched FTS5 commits.
/// </summary>
public sealed class LibraryIndexer : ILibraryIndexer
{
    private static readonly FrozenSet<string> SkippedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "$RECYCLE.BIN",
        "System Volume Information",
        ".git",
        ".vs",
        ".winpic_originals",
        "node_modules",
        "__MACOSX"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly ICatalogRepository _catalog;
    private readonly IMetadataReader _metadataReader;
    private readonly SemaphoreSlim _scanLock = new(1, 1);

    private int _discoveredCount;
    private int _processedCount;
    private int _totalQueued;
    private long _lastProgressReportTick;
    private long _lastCatalogNotifyTick;
    private bool _firstBatchNotified;

    public event EventHandler<IndexingProgress>? ProgressChanged;
    public event EventHandler? CatalogUpdated;

    public IndexingProgress CurrentProgress { get; private set; } = new("Idle", 0, 0, 0, false);

    public LibraryIndexer(ICatalogRepository catalog, IMetadataReader metadataReader)
    {
        _catalog = catalog;
        _metadataReader = metadataReader;
    }

    public async Task ScanAllWatchedFoldersAsync(CancellationToken ct = default)
    {
        var folders = await _catalog.GetFoldersAsync(ct).ConfigureAwait(false);
        var roots = folders.Where(f => f.IsWatchedRoot).ToList();
        foreach (var root in roots)
        {
            if (Directory.Exists(root.Path))
            {
                await ScanFolderAsync(root.Path, ct).ConfigureAwait(false);
            }
        }
    }

    public async Task ScanFolderAsync(string rootPath, CancellationToken ct = default)
    {
        if (!Directory.Exists(rootPath)) return;

        await _scanLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _discoveredCount = 0;
            _processedCount = 0;
            _totalQueued = 0;
            _lastProgressReportTick = 0;
            _lastCatalogNotifyTick = 0;
            _firstBatchNotified = false;

            var rootNode = await _catalog.AddOrUpdateWatchedFolderAsync(rootPath, ct).ConfigureAwait(false);
            var concurrency = StorageHardwareDetector.GetOptimalIoConcurrency(rootNode.Path);

            var metadataChannel = Channel.CreateBounded<(int MediaId, string FilePath, MediaType MediaType)>(
                new BoundedChannelOptions(2048)
                {
                    FullMode = BoundedChannelFullMode.Wait,
                    SingleWriter = true,
                    SingleReader = false
                });

            ReportProgress("Scanning folders...", true, rootNode.Path);

            // Start Stage 2 metadata workers immediately so they overlap with Stage 1 discovery
            var workers = Enumerable.Range(0, concurrency)
                .Select(_ => RunMetadataWorkerAsync(metadataChannel.Reader, ct))
                .ToArray();

            // Stage 1: Fast recursive folder & file discovery
            await DiscoverTreeAsync(rootNode.Path, rootNode.FolderId, metadataChannel.Writer, ct).ConfigureAwait(false);

            // Also pick up any previously unfinished metadata items
            var pending = await _catalog.GetPendingMetadataItemsAsync(5000, ct).ConfigureAwait(false);
            foreach (var item in pending)
            {
                Interlocked.Increment(ref _totalQueued);
                await metadataChannel.Writer.WriteAsync(item, ct).ConfigureAwait(false);
            }

            metadataChannel.Writer.Complete();
            await _catalog.UpdateFolderScanTimeAsync(rootNode.FolderId, DateTime.UtcNow.Ticks, ct).ConfigureAwait(false);

            ReportProgress("Extracting metadata...", true, rootNode.Path, force: true);
            await Task.WhenAll(workers).ConfigureAwait(false);

            ReportProgress("Up to date", false, null, force: true);
            CatalogUpdated?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _scanLock.Release();
        }
    }

    private async Task DiscoverTreeAsync(
        string rootPath,
        int rootFolderId,
        ChannelWriter<(int MediaId, string FilePath, MediaType MediaType)> metaWriter,
        CancellationToken ct)
    {
        var stack = new Stack<(string Path, int FolderId)>();
        stack.Push((rootPath, rootFolderId));

        var stubBatch = new List<DiscoveredFileStub>(500);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (currentDir, currentFolderId) = stack.Pop();
            var existingFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                var subDirs = new List<string>();
                var enumerable = new FileSystemEnumerable<(string Name, bool IsDir, long Length, long ModUtcTicks)>(
                    currentDir,
                    (ref FileSystemEntry entry) => (
                        entry.FileName.ToString(),
                        entry.IsDirectory,
                        entry.Length,
                        entry.LastWriteTimeUtc.UtcTicks))
                {
                    ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                    {
                        if ((entry.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0)
                        {
                            return false;
                        }
                        if (entry.IsDirectory)
                        {
                            return !SkippedDirectories.Contains(entry.FileName.ToString());
                        }
                        return MediaFileExtensions.TryClassify(entry.FileName, out _);
                    }
                };

                foreach (var entry in enumerable)
                {
                    if (entry.IsDir)
                    {
                        subDirs.Add(Path.Combine(currentDir, entry.Name));
                    }
                    else if (MediaFileExtensions.TryClassify(entry.Name.AsSpan(), out var mediaType))
                    {
                        existingFileNames.Add(entry.Name);
                        stubBatch.Add(new DiscoveredFileStub(
                            FolderId: currentFolderId,
                            FolderPath: currentDir,
                            FileName: entry.Name,
                            Extension: Path.GetExtension(entry.Name),
                            MediaType: mediaType,
                            FileSize: entry.Length,
                            FileModifiedUtcTicks: entry.ModUtcTicks,
                            NtfsFileId: 0));

                        Interlocked.Increment(ref _discoveredCount);

                        if (stubBatch.Count >= 500)
                        {
                            await FlushStubBatchAsync(stubBatch, metaWriter, ct).ConfigureAwait(false);
                        }
                    }
                }

                // Prune files deleted externally from this folder
                await _catalog.PruneMissingFilesInFolderAsync(currentFolderId, existingFileNames, ct).ConfigureAwait(false);

                foreach (var subDir in subDirs)
                {
                    var subId = await _catalog.GetOrCreateFolderIdAsync(subDir, currentFolderId, isWatchedRoot: false, ct).ConfigureAwait(false);
                    stack.Push((subDir, subId));
                }
            }
            catch (UnauthorizedAccessException)
            {
                // Skip protected folders gracefully
            }
            catch (DirectoryNotFoundException)
            {
                // Folder removed mid-scan
            }
        }

        if (stubBatch.Count > 0)
        {
            await FlushStubBatchAsync(stubBatch, metaWriter, ct).ConfigureAwait(false);
        }
    }

    private async Task FlushStubBatchAsync(
        List<DiscoveredFileStub> stubBatch,
        ChannelWriter<(int MediaId, string FilePath, MediaType MediaType)> metaWriter,
        CancellationToken ct)
    {
        var needsMeta = await _catalog.BulkUpsertFileStubsAsync(stubBatch, ct).ConfigureAwait(false);
        stubBatch.Clear();

        if (needsMeta.Count > 0)
        {
            NotifyCatalogUpdatedThrottled();
            foreach (var item in needsMeta)
            {
                Interlocked.Increment(ref _totalQueued);
                await metaWriter.WriteAsync(item, ct).ConfigureAwait(false);
            }
        }

        ReportProgress("Scanning folders...", true, null);
    }

    private async Task RunMetadataWorkerAsync(
        ChannelReader<(int MediaId, string FilePath, MediaType MediaType)> reader,
        CancellationToken ct)
    {
        var batch = new List<(int MediaId, ExtractedMetadata Metadata)>(64);

        await foreach (var (mediaId, filePath, mediaType) in reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            var meta = await _metadataReader.ReadAsync(filePath, mediaType, ct).ConfigureAwait(false);
            batch.Add((mediaId, meta));
            var done = Interlocked.Increment(ref _processedCount);

            if (batch.Count >= 64)
            {
                await _catalog.BulkUpdateMetadataAsync(batch, ct).ConfigureAwait(false);
                batch.Clear();
                ReportProgress("Extracting metadata...", true, null);
                NotifyCatalogUpdatedThrottled();
            }
        }

        if (batch.Count > 0)
        {
            await _catalog.BulkUpdateMetadataAsync(batch, ct).ConfigureAwait(false);
            batch.Clear();
        }
    }

    private void NotifyCatalogUpdatedThrottled()
    {
        var now = Environment.TickCount64;
        if (!_firstBatchNotified)
        {
            _firstBatchNotified = true;
            Volatile.Write(ref _lastCatalogNotifyTick, now);
            CatalogUpdated?.Invoke(this, EventArgs.Empty);
            return;
        }

        var prev = Volatile.Read(ref _lastCatalogNotifyTick);
        if (now - prev >= 3000 && Interlocked.CompareExchange(ref _lastCatalogNotifyTick, now, prev) == prev)
        {
            CatalogUpdated?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ReportProgress(string stage, bool isRunning, string? currentFolder, bool force = false)
    {
        var now = Environment.TickCount64;
        if (!force)
        {
            var prev = Volatile.Read(ref _lastProgressReportTick);
            if (now - prev < 200 || Interlocked.CompareExchange(ref _lastProgressReportTick, now, prev) != prev)
            {
                return;
            }
        }

        var progress = new IndexingProgress(
            stage,
            Volatile.Read(ref _discoveredCount),
            Volatile.Read(ref _processedCount),
            Volatile.Read(ref _totalQueued),
            isRunning,
            currentFolder);
        CurrentProgress = progress;
        ProgressChanged?.Invoke(this, progress);
    }
}
