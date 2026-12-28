namespace WinPic.Core.Models;

public sealed record ExtractedMetadata
{
    public long DateTakenUtcTicks { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public ushort Orientation { get; init; } = 1;
    public int DurationMs { get; init; }

    public byte? Rating { get; init; }
    public string? Caption { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }

    public string? CameraMakeModel { get; init; }
    public string? LensModel { get; init; }
    public string? ExposureSummary { get; init; }

    public string? VideoCodec { get; init; }
    public string? AudioCodec { get; init; }
    public double FrameRate { get; init; }
    public int BitrateKbps { get; init; }

    public IReadOnlyList<string> Tags { get; init; } = [];
}

public sealed record DiscoveredFileStub(
    int FolderId,
    string FolderPath,
    string FileName,
    string Extension,
    MediaType MediaType,
    long FileSize,
    long FileModifiedUtcTicks,
    long NtfsFileId);

public sealed record IndexingProgress(
    string Stage,
    int DiscoveredCount,
    int ProcessedCount,
    int TotalQueued,
    bool IsRunning,
    string? CurrentFolder = null);

public sealed record DecodedImageBuffer(
    byte[] BgraPixels,
    int Width,
    int Height,
    int Stride);
