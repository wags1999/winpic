namespace WinPic.Core.Models;

public enum TagFilterLogic : byte
{
    And = 0,
    Or = 1
}

public enum MetadataWritePolicy : byte
{
    /// <summary>
    /// Writes directly into standard image/video files (JPEG, PNG, TIFF, HEIC, MP4, MOV, WMV)
    /// using atomic temp-file swaps (Windows Explorer &amp; WPG compatible), and writes .xmp sidecars for RAW/MKV.
    /// </summary>
    EmbeddedWithRawSidecars = 0,

    /// <summary>
    /// Never modifies original media bytes; always writes standards-compliant .xmp sidecar files.
    /// </summary>
    SidecarOnly = 1,

    /// <summary>
    /// Stores tags, ratings, captions, and dates only in the local WinPic SQLite catalog.
    /// </summary>
    CatalogOnly = 2
}

public enum SlideshowTheme : byte
{
    Plain = 0,
    Crossfade = 1,
    PanAndZoom = 2
}

public sealed class TagNode
{
    public int TagId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public int? ParentTagId { get; set; }
    public int Depth { get; set; }
    public int ItemCount { get; set; }

    public string IndentedName => Depth > 0 ? $"{new string(' ', Depth * 3)}↳ {Name}" : Name;
}

public sealed class AppSettings
{
    public MetadataWritePolicy MetadataWritePolicy { get; set; } = MetadataWritePolicy.EmbeddedWithRawSidecars;
    public bool PreserveFileModifiedTime { get; set; } = true;
    public SlideshowTheme SlideshowTheme { get; set; } = SlideshowTheme.PanAndZoom;
    public int SlideshowIntervalSeconds { get; set; } = 5;
    public bool SlideshowShuffle { get; set; }
    public bool SlideshowLoop { get; set; } = true;

    // Smart Import Suggestions: iCloud Calendar & Local AI Settings
    public bool EnableSmartImportSuggestions { get; set; } = true;
    public string ICloudAppleId { get; set; } = string.Empty;
    public string ICloudCalDavServer { get; set; } = "https://caldav.icloud.com";
    public string CalendarIcsSource { get; set; } = string.Empty; // .ics URL (https/webcal) or local .ics file path
    public bool EnableOnnxLocalAi { get; set; } = true;
    public bool AutoScanFacesInBackground { get; set; } = true;
    public bool EnableOllamaVlm { get; set; }
    public string OllamaEndpoint { get; set; } = "http://localhost:11434";
    public string OllamaModel { get; set; } = "gemma3:4b";

    // Gallery View Grouping, View Mode & Layout Preferences (Windows Photo Gallery style)
    public MediaGroupBy GalleryGroupBy { get; set; } = MediaGroupBy.Auto;
    public SortDirection GalleryGroupDirection { get; set; } = SortDirection.Descending;
    public GalleryViewMode GalleryViewMode { get; set; } = GalleryViewMode.Thumbnails;
    public bool IsInspectorVisible { get; set; } = true;
    public double LeftSidebarWidth { get; set; } = 235;
}

public sealed class MediaGroupBucket
{
    public required string Key { get; init; }
    public required string Title { get; init; }
    public string? Subtitle { get; init; }
    public required MediaIndexSlot[] Slots { get; init; }
    public int Count => Slots.Length;
    public bool IsExpanded { get; set; } = true;
}

public sealed record MetadataSyncStatus(int PendingCount, bool IsSyncing, string? LastMessage = null);

public sealed record PortableDeviceInfo(
    string DeviceId,
    string FriendlyName,
    string Manufacturer,
    string Description)
{
    public string DisplayName =>
        string.IsNullOrWhiteSpace(Manufacturer) || FriendlyName.Contains(Manufacturer, StringComparison.OrdinalIgnoreCase)
            ? FriendlyName
            : $"{FriendlyName} ({Manufacturer})";
}

public enum ImportFolderNamePattern : byte
{
    DateTakenPlusName = 0,
    NamePlusDateTaken = 1,
    DateTakenOnly = 2,
    NameOnly = 3
}

public enum ImportFileNamePattern : byte
{
    OriginalFileName = 0,
    Name = 1,
    DateTakenPlusName = 2,
    NamePlusDateTaken = 3
}

public sealed class ImportFileCandidate
{
    public string SourcePath { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public MediaType MediaType { get; init; }
    public long FileSize { get; init; }
    public DateTimeOffset TimestampLocal { get; init; }
    public bool IsDuplicate { get; init; }
    public string? PortableDeviceId { get; init; }
    public string? PortableObjectId { get; init; }
    public bool IsSelected { get; set; } = true;

    public ImportFileCandidate() { }

    public ImportFileCandidate(
        string sourcePath,
        string fileName,
        MediaType mediaType,
        long fileSize,
        DateTimeOffset timestampLocal,
        bool isDuplicate,
        string? portableDeviceId = null,
        string? portableObjectId = null)
    {
        SourcePath = sourcePath;
        FileName = fileName;
        MediaType = mediaType;
        FileSize = fileSize;
        TimestampLocal = timestampLocal;
        IsDuplicate = isDuplicate;
        PortableDeviceId = portableDeviceId;
        PortableObjectId = portableObjectId;
        IsSelected = !isDuplicate;
    }
}

public sealed class ImportSessionGroup
{
    public int SessionIndex { get; set; }
    public string CustomName { get; set; } = string.Empty;
    public string TagsText { get; set; } = string.Empty;
    public string SuggestedFolderName { get; set; } = string.Empty;
    public DateTimeOffset StartTimeLocal { get; set; }
    public DateTimeOffset EndTimeLocal { get; set; }
    public List<ImportFileCandidate> Files { get; } = [];
    public bool IsExpanded { get; set; }

    public bool IsSelected
    {
        get => Files.Count > 0 && Files.Any(f => f.IsSelected);
        set
        {
            foreach (var f in Files) f.IsSelected = value;
        }
    }

    public int SelectedCount => Files.Count(f => f.IsSelected);
    public int NewFileCount => Files.Count(f => !f.IsDuplicate);
    public int DuplicateCount => Files.Count(f => f.IsDuplicate);

    public string TimeRangeDisplay
    {
        get
        {
            if (Files.Count == 0) return string.Empty;
            var start = Files[0].TimestampLocal;
            var end = Files[^1].TimestampLocal;
            if (start.Date == end.Date)
            {
                return (end - start).TotalMinutes < 1
                    ? $"{start:M/d/yyyy, h:mm tt}"
                    : $"{start:M/d/yyyy, h:mm tt} to {end:h:mm tt}";
            }
            return $"{start:M/d/yyyy, h:mm tt} to {end:M/d/yyyy, h:mm tt}";
        }
    }

    public string Summary => $"{SuggestedFolderName} ({NewFileCount} new{(DuplicateCount > 0 ? $", {DuplicateCount} dupes" : "")})";

    public void RefreshTimeBounds()
    {
        if (Files.Count == 0) return;
        StartTimeLocal = Files[0].TimestampLocal;
        EndTimeLocal = Files[^1].TimestampLocal;
    }
}

public sealed class ImportOptions
{
    public required string SourceFolder { get; init; }
    public required string DestinationRoot { get; set; }
    public int SessionGapHours { get; set; } = 2;
    public TimeSpan SessionGap { get; set; } = TimeSpan.FromHours(2);
    public bool SkipDuplicates { get; set; } = true;
    public bool AutoRotatePhotos { get; set; } = true;
    public bool DeleteFromDeviceAfterImport { get; set; }
    public ImportFolderNamePattern FolderNamePattern { get; set; } = ImportFolderNamePattern.DateTakenPlusName;
    public ImportFileNamePattern FileNamePattern { get; set; } = ImportFileNamePattern.OriginalFileName;
    public bool UseRenamePattern { get; init; }
    public string RenamePattern { get; init; } = "{Date:yyyy-MM-dd}_{Event}_{Seq:000}";
    public IReadOnlyList<string> InitialTags { get; init; } = [];
}

public sealed record ImportProgress(int Completed, int Total, string CurrentFile);

public sealed record ImportResult(int ImportedCount, int SkippedDuplicates, int ErrorCount, IReadOnlyList<string> CreatedFolders);

public sealed record RenamePreviewItem(int MediaId, string OriginalPath, string OriginalName, string NewName, string NewPath, bool HasConflict);

public sealed record RenameResult(int RenamedCount, int SkippedCount, int ErrorCount);
