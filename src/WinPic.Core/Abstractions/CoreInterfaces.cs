using WinPic.Core.Models;

namespace WinPic.Core.Abstractions;

public interface ICatalogRepository
{
    Task InitializeAsync(CancellationToken ct = default);

    // Folders
    Task<FolderNode> AddOrUpdateWatchedFolderAsync(string path, CancellationToken ct = default);
    Task RemoveWatchedFolderAsync(int folderId, CancellationToken ct = default);
    Task RenameOrMoveFolderPathAsync(int folderId, string newFullPath, int? newParentFolderId = null, CancellationToken ct = default);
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
    Task DeleteMediaByIdsAsync(IReadOnlyList<int> mediaIds, CancellationToken ct = default);
    Task<int> PruneMissingFilesInFolderAsync(int folderId, IReadOnlySet<string> existingFileNames, CancellationToken ct = default);

    // Queries
    Task<MediaIndexSlot[]> QueryIndexSlotsAsync(MediaQuery query, CancellationToken ct = default);
    Task<IReadOnlyList<MediaGroupBucket>> QueryGroupedSlotsAsync(
        MediaQuery query,
        MediaGroupBy groupBy,
        SortDirection groupDirection,
        CancellationToken ct = default);
    Task<MediaItem?> GetMediaByIdAsync(int mediaId, CancellationToken ct = default);
    Task<IReadOnlyDictionary<int, MediaItem>> GetMediaBatchByIdsAsync(IReadOnlyList<int> mediaIds, CancellationToken ct = default);
    Task<LibraryStats> GetLibraryStatsAsync(CancellationToken ct = default);

    // Quick Mutations (Phase 1 & 2 Inspector / Batch Operations)
    Task SetRatingAsync(IReadOnlyList<int> mediaIds, byte rating, CancellationToken ct = default);
    Task SetFlagAsync(IReadOnlyList<int> mediaIds, MediaFlag flag, CancellationToken ct = default);
    Task SetCaptionAsync(int mediaId, string caption, CancellationToken ct = default);
    Task SetLocationAsync(IReadOnlyList<int> mediaIds, string locationName, double? latitude, double? longitude, CancellationToken ct = default);
    Task AdjustDateTakenAsync(IReadOnlyList<int> mediaIds, TimeSpan? offset, DateTimeOffset? fixedDateUtc, CancellationToken ct = default);
    Task AddTagAsync(IReadOnlyList<int> mediaIds, string tagName, CancellationToken ct = default);
    Task RemoveTagAsync(IReadOnlyList<int> mediaIds, string tagName, CancellationToken ct = default);
    Task<IReadOnlyList<(string Name, int Count)>> GetAllTagsAsync(CancellationToken ct = default);
    Task<IReadOnlyList<TagNode>> GetTagHierarchyAsync(CancellationToken ct = default);

    // Metadata Sync & Import Support (Phase 2)
    Task<IReadOnlyList<MediaItem>> GetDirtyMetadataItemsAsync(int limit, CancellationToken ct = default);
    Task<int> GetDirtyMetadataCountAsync(CancellationToken ct = default);
    Task MarkMetadataSyncedAsync(int mediaId, long? updatedFileModifiedUtcTicks, CancellationToken ct = default);
    Task<bool> HasMatchingFileAsync(string fileName, long fileSize, CancellationToken ct = default);

    // Smart Import Suggestion Signals (Calendar, People Embeddings, Historical Geo/Date/Tag Co-Occurrence)
    Task UpsertCalendarEventsAsync(IReadOnlyList<CalendarEventItem> events, CancellationToken ct = default);
    Task<IReadOnlyList<CalendarEventItem>> QueryOverlappingCalendarEventsAsync(long startUtcTicks, long endUtcTicks, CancellationToken ct = default);
    Task<int> GetCalendarEventCountAsync(CancellationToken ct = default);
    Task<IReadOnlyList<NearbyMediaSummary>> QueryNearbyTaggedMediaAsync(double latitude, double longitude, double radiusKm = 2.0, CancellationToken ct = default);
    Task<IReadOnlyList<(string FolderName, IReadOnlyList<string> Tags)>> QueryHistoricalSameDayEventsAsync(int month, int day, int excludeYear, CancellationToken ct = default);
    Task<IReadOnlyList<(string TagName, int CoOccurrenceCount)>> QueryCoOccurringTagsAsync(IReadOnlyList<string> seedTags, int limit = 8, CancellationToken ct = default);
    Task<IReadOnlyList<PersonEmbeddingRecord>> GetPeopleEmbeddingsAsync(CancellationToken ct = default);
    Task UpsertPersonEmbeddingAsync(string displayName, float[] centroidEmbedding, CancellationToken ct = default);

    // Phase 3: Non-Destructive Edit Recipes
    Task<PhotoEditRecipe?> GetEditRecipeAsync(int mediaId, CancellationToken ct = default);
    Task SaveEditRecipeAsync(int mediaId, PhotoEditRecipe? recipe, CancellationToken ct = default);

    // Phase 4: People & Face Regions
    Task<IReadOnlyList<FaceRegionItem>> GetFaceRegionsForMediaAsync(int mediaId, CancellationToken ct = default);
    Task SaveDetectedFacesForMediaAsync(int mediaId, IReadOnlyList<FaceRegionItem> faces, CancellationToken ct = default);
    Task<FaceRegionItem> AddManualFaceRegionAsync(int mediaId, float x, float y, float w, float h, string? personName, CancellationToken ct = default);
    Task AssignFacesToPersonAsync(IReadOnlyList<int> faceIds, string displayName, CancellationToken ct = default);
    Task RemoveFaceRegionAsync(int faceId, bool deleteRegion, CancellationToken ct = default);
    Task<IReadOnlyList<PersonSummary>> GetPeopleSummariesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<FaceRegionItem>> GetUnconfirmedFaceRegionsAsync(int limit = 20000, CancellationToken ct = default);
    Task<IReadOnlyList<FaceRegionItem>> GetUnconfirmedFacesForPersonAsync(int personId, int limit = 25000, CancellationToken ct = default);
    Task ClearUnconfirmedSuggestionsForPersonAsync(int personId, CancellationToken ct = default);
    Task ClearFaceSuggestionsAsync(IReadOnlyList<int> faceIds, CancellationToken ct = default);
    Task DeleteFaceRegionsAsync(IReadOnlyList<int> faceIds, CancellationToken ct = default);
    Task SetPersonBirthDateAsync(int personId, long? birthUtcTicks, CancellationToken ct = default);
    Task BulkUpdateUnconfirmedFaceSuggestionsAsync(IReadOnlyList<(int FaceId, int? PersonId)> updates, CancellationToken ct = default);
    Task RenamePersonAsync(int personId, string newDisplayName, CancellationToken ct = default);
    Task MergePeopleAsync(int sourcePersonId, int targetPersonId, CancellationToken ct = default);
    Task DeletePersonAsync(int personId, CancellationToken ct = default);
    Task<IReadOnlyList<(int MediaId, string FilePath, MediaType MediaType, long DateTakenUtcTicks)>> GetUnscannedPhotosForFacesAsync(int limit = 500, CancellationToken ct = default);
    Task<int> GetUnscannedPhotoCountForFacesAsync(CancellationToken ct = default);
    Task ResetFaceScanStateAsync(CancellationToken ct = default);
}

public interface IImportSuggestionService
{
    Task<ImportGroupSuggestions> GenerateSuggestionsAsync(
        ImportSessionGroup group,
        Func<ImportFileCandidate, CancellationToken, Task<byte[]?>> thumbnailLoader,
        CancellationToken ct = default,
        Func<ImportFileCandidate, CancellationToken, Task<byte[]?>>? headerLoader = null);
}

public interface IMetadataWriter
{
    Task<(bool Success, long? NewFileModifiedUtcTicks, string? Message)> WriteMetadataAsync(
        MediaItem item,
        MetadataWritePolicy policy,
        bool preserveFileModifiedTime,
        CancellationToken ct = default,
        IReadOnlyList<FaceRegionItem>? faceRegions = null);
}

public interface IMetadataSyncService : IDisposable
{
    event EventHandler<MetadataSyncStatus>? StatusChanged;
    event EventHandler<string>? FileWriting;
    MetadataSyncStatus CurrentStatus { get; }
    void SetPaused(bool paused);
    void NotifyMetadataDirty();
    Task SyncNowAsync(CancellationToken ct = default);
}

public interface ISettingsService
{
    AppSettings Current { get; }
    event EventHandler<AppSettings>? SettingsChanged;
    Task LoadAsync(CancellationToken ct = default);
    Task SaveAsync(AppSettings settings, CancellationToken ct = default);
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
    (double? Latitude, double? Longitude) TryExtractGpsFromHeaderBytes(ReadOnlySpan<byte> headerBytes) => (null, null);
}

public interface IImageDecoder
{
    Task<byte[]?> DecodeThumbnailWebpAsync(string filePath, MediaType mediaType, int maxEdgePx, CancellationToken ct = default);
    Task<DecodedImageBuffer?> DecodeBgraAsync(string filePath, MediaType mediaType, int maxEdgePx, CancellationToken ct = default);
    byte[]? NormalizeEncodedThumbnailOrientation(byte[] rawEncodedBytes, int maxEdgePx = 220);
}

public interface IImageAutoRotator
{
    Task<bool> AutoRotateFileIfNeededAsync(string filePath, MediaType mediaType, CancellationToken ct = default);
}

public interface IVideoProcessor
{
    bool IsFfmpegAvailable { get; }
    Task<ExtractedMetadata?> ProbeVideoMetadataAsync(string filePath, CancellationToken ct = default);
    Task<byte[]?> ExtractThumbnailWebpAsync(string filePath, int maxEdgePx, CancellationToken ct = default);
    Task<byte[]?> ExtractHoverSpriteWebpAsync(string filePath, int frameCount, int tileWidth, int tileHeight, CancellationToken ct = default);
    Task<(bool Success, string? Error)> ConvertVideoToMp4Async(string inputPath, string outputPath, CancellationToken ct = default)
        => Task.FromResult<(bool, string?)>((false, "FFmpeg is required for video conversion."));
    Task<(bool Success, string? Error)> ExtractStillFrameJpegAsync(string inputPath, string outputPath, double? positionSeconds = null, CancellationToken ct = default)
        => Task.FromResult<(bool, string?)>((false, "Video frame extraction unavailable."));
    Task<(bool Success, string? Error)> TrimVideoAsync(string inputPath, string outputPath, double startSeconds, double endSeconds, bool losslessStreamCopy = true, CancellationToken ct = default)
        => Task.FromResult<(bool, string?)>((false, "FFmpeg is required for video trimming."));
}

public interface IPhotoEditService
{
    (DecodedImageBuffer Rendered, HistogramData Histogram) Render(DecodedImageBuffer source, PhotoEditRecipe recipe, CancellationToken ct = default);
    PhotoEditRecipe ComputeAutoAdjust(DecodedImageBuffer source, PhotoEditRecipe current);
    byte[]? EncodePreviewThumbnail(DecodedImageBuffer rendered, int maxEdgePx = 320, int quality = 82);
    bool HasOriginalBackup(string filePath);
    string? GetOriginalBackupPath(string filePath);
    Task<(bool Success, string? Error)> SaveOverOriginalAsync(string filePath, MediaType mediaType, PhotoEditRecipe recipe, CancellationToken ct = default);
    Task<(bool Success, string? Error)> RevertOriginalBackupAsync(string filePath, CancellationToken ct = default);
    Task<(string? OutputPath, string? Error)> ExportEditedPhotoAsync(
        string sourcePath,
        MediaType mediaType,
        PhotoEditRecipe? recipe,
        BatchExportOptions options,
        CancellationToken ct = default);
}

public interface ICreateSuiteService
{
    Task<(DecodedImageBuffer? Result, string? Error)> CreateCollageAsync(
        IReadOnlyList<(string FilePath, MediaType MediaType, string Caption, IReadOnlyList<FaceRegionItem>? Faces)> inputs,
        CollageOptions options,
        CancellationToken ct = default);

    Task<(DecodedImageBuffer? Result, string? Error)> StitchPanoramaAsync(
        IReadOnlyList<(string FilePath, MediaType MediaType)> inputs,
        PanoramaOptions options,
        CancellationToken ct = default);

    Task<(AlignedPhotoSet? Set, string? Error)> AlignPhotosForFuseAsync(
        IReadOnlyList<(string FilePath, MediaType MediaType)> inputs,
        int baseIndex,
        int maxEdgePx = 1400,
        CancellationToken ct = default);

    DecodedImageBuffer RenderPhotoFuse(AlignedPhotoSet alignedSet, IReadOnlyList<PhotoFusePatch> patches);

    Task<(string? OutputPath, string? Error)> SaveBufferAsJpegAsync(
        DecodedImageBuffer buffer,
        string outputPath,
        int quality = 92,
        CancellationToken ct = default);
}

public interface IPrintStudioService
{
    int GetPageCount(int photoCount, PrintStudioOptions options);
    Task<DecodedImageBuffer?> RenderPreviewPageAsync(
        IReadOnlyList<(string FilePath, MediaType MediaType, string FileName, string DateText, PhotoEditRecipe? Recipe)> items,
        PrintStudioOptions options,
        int pageIndex,
        int previewMaxEdgePx = 960,
        CancellationToken ct = default);

    Task<(string? PdfPath, string? Error)> ExportPrintPdfAsync(
        IReadOnlyList<(string FilePath, MediaType MediaType, string FileName, string DateText, PhotoEditRecipe? Recipe)> items,
        PrintStudioOptions options,
        string outputPdfPath,
        CancellationToken ct = default);
}

public interface IPeopleTaggingService
{
    bool IsFaceAiReady { get; }
    string? LastDiagnosticError { get; }
    string ActiveProvider { get; }
    Task<IReadOnlyList<FaceRegionItem>> ScanSinglePhotoAsync(int mediaId, string filePath, MediaType mediaType, CancellationToken ct = default);
    Task<(int Scanned, int FacesFound, int DecodeFailed)> ScanLibraryPendingAsync(IProgress<FaceScanProgress>? progress = null, bool resetAllFirst = false, CancellationToken ct = default);
    Task<IReadOnlyList<FaceClusterSummary>> GetUnconfirmedClustersAsync(float similarityThreshold = 0.52f, CancellationToken ct = default);
    Task<int> RematchAllUnconfirmedSuggestionsAsync(CancellationToken ct = default);
    Task<byte[]?> CropFaceThumbnailJpegAsync(string filePath, float rx, float ry, float rw, float rh, int sizePx = 112, CancellationToken ct = default);
}

public interface IMediaFileOperationsService
{
    Task<(bool Success, string? Error)> MoveToRecycleBinAsync(string filePath, CancellationToken ct = default);
    Task<(bool Success, string? Error)> MoveDirectoryToRecycleBinAsync(string directoryPath, CancellationToken ct = default);
    Task<(string? NewPath, string? Error)> CreateSubdirectoryAsync(string parentDirectoryPath, string newFolderName, CancellationToken ct = default);
    Task<(string? NewPath, string? Error)> RenameDirectoryAsync(string directoryPath, string newName, CancellationToken ct = default);
    Task<(string? NewPath, string? Error)> MoveDirectoryAsync(string sourceDirectoryPath, string destinationParentPath, CancellationToken ct = default);
    Task<(string? NewPath, string? Error)> CopyDirectoryAsync(string sourceDirectoryPath, string destinationParentPath, CancellationToken ct = default);
    Task<(string? NewFilePath, string? Error)> DuplicateFileAsync(string sourcePath, CancellationToken ct = default);
    Task<(string? NewFilePath, string? Error)> ConvertFileAsync(
        string sourcePath,
        MediaType mediaType,
        MediaConvertFormat targetFormat,
        double? videoPositionSeconds = null,
        CancellationToken ct = default);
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
    void IgnorePathTemporarily(string filePath, TimeSpan? duration = null);
}
