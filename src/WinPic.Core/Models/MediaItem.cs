using System.ComponentModel;

namespace WinPic.Core.Models;

public sealed class MediaItem
{
    public int MediaId { get; set; }
    public int FolderId { get; set; }
    public string FolderPath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string FilePath => string.IsNullOrEmpty(FolderPath) ? FileName : Path.Combine(FolderPath, FileName);
    public string Extension { get; set; } = string.Empty;
    public MediaType MediaType { get; set; }

    public long FileSize { get; set; }
    public long FileModifiedUtcTicks { get; set; }
    public long DateTakenUtcTicks { get; set; }

    public int Width { get; set; }
    public int Height { get; set; }
    public ushort Orientation { get; set; } = 1;
    public int DurationMs { get; set; }

    public byte Rating { get; set; }
    public MediaFlag Flag { get; set; }
    public string Caption { get; set; } = string.Empty;

    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public string LocationName { get; set; } = string.Empty;

    public string CameraMakeModel { get; set; } = string.Empty;
    public string LensModel { get; set; } = string.Empty;
    public string ExposureSummary { get; set; } = string.Empty;
    public string VideoCodec { get; set; } = string.Empty;
    public string AudioCodec { get; set; } = string.Empty;
    public double FrameRate { get; set; }
    public int BitrateKbps { get; set; }

    public long NtfsFileId { get; set; }
    public long PerceptualHash { get; set; }
    public bool MetadataExtracted { get; set; }
    public bool HasHoverSprite { get; set; }
    public bool HasEdits { get; set; }
    public bool MetadataDirty { get; set; }

    public IReadOnlyList<string> Tags { get; set; } = [];

    public DateTimeOffset DateTakenLocal =>
        DateTakenUtcTicks > 0
            ? new DateTimeOffset(DateTakenUtcTicks, TimeSpan.Zero).ToLocalTime()
            : new DateTimeOffset(FileModifiedUtcTicks, TimeSpan.Zero).ToLocalTime();

    public string FormattedDuration
    {
        get
        {
            if (DurationMs <= 0) return string.Empty;
            var ts = TimeSpan.FromMilliseconds(DurationMs);
            return ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                : $"{ts.Minutes}:{ts.Seconds:D2}";
        }
    }

    public string FormattedDimensions => Width > 0 && Height > 0 ? $"{Width} × {Height}" : "Unknown";

    public string FormattedFileSize => FileSize switch
    {
        < 1024 => $"{FileSize} B",
        < 1024 * 1024 => $"{FileSize / 1024.0:F1} KB",
        < 1024L * 1024 * 1024 => $"{FileSize / (1024.0 * 1024.0):F1} MB",
        _ => $"{FileSize / (1024.0 * 1024.0 * 1024.0):F2} GB"
    };

    public MediaIndexSlot ToIndexSlot() => new(
        MediaId,
        FolderId,
        DateTakenUtcTicks > 0 ? DateTakenUtcTicks : FileModifiedUtcTicks,
        DurationMs,
        MediaIndexSlot.EncodeAspectRatio(Width, Height),
        MediaType,
        Rating,
        Flag,
        HasHoverSprite,
        HasEdits);
}

public sealed class FolderNode : INotifyPropertyChanged
{
    private string _path = string.Empty;
    private string _name = string.Empty;
    private int _depth;
    private bool _hasChildren;
    private bool _isExpanded = true;
    private int _itemCount;

    public event PropertyChangedEventHandler? PropertyChanged;

    public int FolderId { get; set; }

    public string Path
    {
        get => _path;
        set
        {
            if (_path != value)
            {
                _path = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Path)));
            }
        }
    }

    public string Name
    {
        get => _name;
        set
        {
            if (_name != value)
            {
                _name = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
            }
        }
    }

    public int? ParentFolderId { get; set; }
    public bool IsWatchedRoot { get; set; }

    public int Depth
    {
        get => _depth;
        set
        {
            if (_depth != value)
            {
                _depth = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Depth)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IndentPixels)));
            }
        }
    }

    public bool HasChildren
    {
        get => _hasChildren;
        set
        {
            if (_hasChildren != value)
            {
                _hasChildren = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasChildren)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ExpandGlyph)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChevronOpacity)));
            }
        }
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded != value)
            {
                _isExpanded = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ExpandGlyph)));
            }
        }
    }

    public double IndentPixels => _depth * 16.0;
    public string ExpandGlyph => !_hasChildren ? string.Empty : (_isExpanded ? "\uE70D" : "\uE76C");
    public double ChevronOpacity => _hasChildren ? 0.78 : 0.0;

    public int ItemCount
    {
        get => _itemCount;
        set
        {
            if (_itemCount != value)
            {
                _itemCount = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ItemCount)));
            }
        }
    }

    public long LastScannedUtcTicks { get; set; }
}

public sealed class MediaQuery
{
    public string? SearchText { get; init; }
    public int? FolderId { get; init; }
    public bool IncludeSubfolders { get; init; } = true;
    public MediaType? MediaTypeFilter { get; init; }
    public byte? MinRating { get; init; }
    public bool OnlyUnrated { get; init; }
    public MediaFlag? FlagFilter { get; init; }
    public long? DateFromUtcTicks { get; init; }
    public long? DateToUtcTicks { get; init; }
    public string? TagFilter { get; init; }
    public IReadOnlyList<string>? RequiredTags { get; init; }
    public TagFilterLogic TagLogic { get; init; } = TagFilterLogic.And;
    public IReadOnlyList<string>? ExcludedTags { get; init; }
    public MediaSortField SortField { get; init; } = MediaSortField.DateTaken;
    public SortDirection SortDirection { get; init; } = SortDirection.Descending;
    public MediaGroupBy GroupBy { get; init; } = MediaGroupBy.Auto;
}

public sealed record LibraryStats(
    int TotalItems,
    int PhotoCount,
    int VideoCount,
    int RawCount,
    int FlaggedCount,
    int FavoritesCount,
    long TotalSizeBytes);
