using WinPic.Core.Models;

namespace WinPic.Core.Abstractions;

public interface ICatalogRepository
{
    Task InitializeAsync(CancellationToken ct = default);

    // Folders
    Task<FolderNode> AddOrUpdateWatchedFolderAsync(string path, CancellationToken ct = default);
    Task RemoveWatchedFolderAsync(int folderId, CancellationToken ct = default);
    Task<int> GetOrCreateFolderIdAsync(string folderPath, int? parentFolderId, bool isWatchedRoot, CancellationToken ct = default);
    Task<IReadOnlyList<FolderNode>> GetFoldersAsync(CancellationToken ct = default);
    Task UpdateFolderScanTimeAsync(int folderId, long utcTicks, CancellationToken ct = default);

    // Bulk & incremental indexing
    Task<IReadOnlyList<(int MediaId, string FilePath, MediaType MediaType)>> BulkUpsertFileStubsAsync(
        IReadOnlyList<DiscoveredFileStub> stubs,
        CancellationToken ct = default);

    Task BulkUpdateMetadataAsync(
        IReadOnlyList<(int MediaId, ExtractedMetadata Metadata)> updates,
        CancellationToken ct = default);

    Task<IReadOnlyList<(int MediaId, string FilePath, MediaType MediaType)>> GetPendingMetadataItemsAsync(
        int limit,
        CancellationToken ct = default);

    Task MarkHoverSpriteReadyAsync(int mediaId, CancellationToken ct = default);
    Task<bool> TryMoveMediaAsync(string oldPath, string newPath, long ntfsFileId, CancellationToken ct = default);
    Task DeleteMediaByPathAsync(string filePath, CancellationToken ct = default);
    Task<int> PruneMissingFilesInFolderAsync(int folderId, IReadOnlySet<string> existingFileNames, CancellationToken ct = default);

    // Queries
    Task<MediaIndexSlot[]> QueryIndexSlotsAsync(MediaQuery query, CancellationToken ct = default);
    Task<MediaItem?> GetMediaByIdAsync(int mediaId, CancellationToken ct = default);
    Task<IReadOnlyDictionary<int, MediaItem>> GetMediaBatchByIdsAsync(IReadOnlyList<int> mediaIds, CancellationToken ct = default);
    Task<LibraryStats> GetLibraryStatsAsync(CancellationToken ct = default);

    // Quick Mutations (Phase 1 Inspector)
    Task SetRatingAsync(IReadOnlyList<int> mediaIds, byte rating, CancellationToken ct = default);
    Task SetFlagAsync(IReadOnlyList<int> mediaIds, MediaFlag flag, CancellationToken ct = default);
    Task SetCaptionAsync(int mediaId, string caption, CancellationToken ct = default);
    Task AddTagAsync(IReadOnlyList<int> mediaIds, string tagName, CancellationToken ct = default);
    Task RemoveTagAsync(IReadOnlyList<int> mediaIds, string tagName, CancellationToken ct = default);
    Task<IReadOnlyList<(string Name, int Count)>> GetAllTagsAsync(CancellationToken ct = default);
}

public interface IThumbnailCacheStore : IDisposable
{
    Task InitializeAsync(CancellationToken ct = default);
    Task<byte[]?> TryReadAsync(int mediaId, CacheVariant variant, CancellationToken ct = default);
    Task WriteAsync(int mediaId, CacheVariant variant, ReadOnlyMemory<byte> encodedBytes, CancellationToken ct = default);
    Task DeleteAsync(int mediaId, CancellationToken ct = default);
    Task<(int EntryCount, long TotalBytes, int ShardCount)> GetStatsAsync(CancellationToken ct = default);
}

public interface IMetadataReader
{
    Task<ExtractedMetadata> ReadAsync(string filePath, MediaType mediaType, CancellationToken ct = default);
}

public interface IImageDecoder
{
    Task<byte[]?> DecodeThumbnailWebpAsync(string filePath, MediaType mediaType, int maxEdgePx, CancellationToken ct = default);
    Task<DecodedImageBuffer?> DecodeBgraAsync(string filePath, MediaType mediaType, int maxEdgePx, CancellationToken ct = default);
}

public interface IVideoProcessor
{
    bool IsFfmpegAvailable { get; }
    Task<ExtractedMetadata?> ProbeVideoMetadataAsync(string filePath, CancellationToken ct = default);
    Task<byte[]?> ExtractThumbnailWebpAsync(string filePath, int maxEdgePx, CancellationToken ct = default);
    Task<byte[]?> ExtractHoverSpriteWebpAsync(string filePath, int frameCount, int tileWidth, int tileHeight, CancellationToken ct = default);
}

public interface ILibraryIndexer
{
    event EventHandler<IndexingProgress>? ProgressChanged;
    event EventHandler? CatalogUpdated;
    IndexingProgress CurrentProgress { get; }
    Task ScanFolderAsync(string rootPath, CancellationToken ct = default);
    Task ScanAllWatchedFoldersAsync(CancellationToken ct = default);
}

public interface IFolderWatcherService : IDisposable
{
    event EventHandler? FilesChanged;
    void WatchFolder(string path);
    void UnwatchFolder(string path);
    void UnwatchAll();
}
