namespace WinPic.Core.Models;

// ─── People & Face Regions ───

public sealed class FaceRegionItem
{
    public int FaceId { get; set; }
    public int MediaId { get; set; }
    public int? PersonId { get; set; }
    public string PersonName { get; set; } = string.Empty;
    public float RectX { get; set; } // normalized 0..1 top-left
    public float RectY { get; set; }
    public float RectW { get; set; }
    public float RectH { get; set; }
    public float Confidence { get; set; }
    public bool IsConfirmed { get; set; }
    public float[]? Embedding { get; set; }
    public string MediaFilePath { get; set; } = string.Empty;
    public long DateTakenUtcTicks { get; set; }

    public string DisplayLabel =>
        !string.IsNullOrWhiteSpace(PersonName)
            ? (IsConfirmed ? PersonName : $"{PersonName}?")
            : "Unknown Face";
}

public sealed class PersonSummary
{
    public int PersonId { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public int FaceCount { get; set; }
    public int ConfirmedCount { get; set; }
    public long? BirthUtcTicks { get; set; }
    public string? SampleMediaPath { get; set; }
    public float SampleRectX { get; set; }
    public float SampleRectY { get; set; }
    public float SampleRectW { get; set; }
    public float SampleRectH { get; set; }

    public string? FormattedBirthDate
    {
        get
        {
            if (!BirthUtcTicks.HasValue || BirthUtcTicks.Value <= 0) return null;
            try
            {
                var dt = new DateTime(BirthUtcTicks.Value, DateTimeKind.Utc);
                return dt.Month == 1 && dt.Day == 1
                    ? dt.Year.ToString()
                    : dt.ToString("yyyy-MM-dd");
            }
            catch
            {
                return null;
            }
        }
    }
}

public sealed class FaceClusterSummary
{
    public int ClusterId { get; init; }
    public required IReadOnlyList<FaceRegionItem> Faces { get; init; }
    public required FaceRegionItem RepresentativeFace { get; init; }
    public IReadOnlyList<FaceRegionItem> SampleFaces { get; init; } = [];
    public string? SuggestedPersonName { get; init; }
    public float SuggestedConfidence { get; init; }
    public int Count => Faces.Count;
}

public sealed record FaceScanProgress(
    int Scanned,
    int Total,
    int FacesDetected,
    string CurrentFileName,
    double PhotosPerSecond = 0,
    TimeSpan? EstimatedRemaining = null);

public sealed record DetectedFaceWithEmbedding(
    float RectX,
    float RectY,
    float RectW,
    float RectH,
    float Confidence,
    float[]? Embedding);

// ─── Computational Photography "Create" Suite ───

public enum CollageLayoutMode : byte
{
    AutoGrid = 0,
    Grid2x2 = 1,
    Grid3x2 = 2,
    Grid3x3 = 3,
    HeroAndStrip = 4,
    PolaroidBoard = 5,
    BlendedMosaic = 6
}

public sealed class CollageOptions
{
    public CollageLayoutMode Layout { get; init; } = CollageLayoutMode.AutoGrid;
    public int CanvasWidth { get; init; } = 2400;
    public int CanvasHeight { get; init; } = 1800;
    public int SpacingPx { get; init; } = 16;
    public int CornerRadiusPx { get; init; } = 10;
    public string BackgroundHex { get; init; } = "#FF18181B";
    public bool ShowCaptions { get; init; }
    public string TitleText { get; init; } = string.Empty;
    public bool FaceAwareCrop { get; init; } = true;
}

public enum PanoramaOrientation : byte
{
    Auto = 0,
    Horizontal = 1,
    Vertical = 2
}

public sealed class PanoramaOptions
{
    public PanoramaOrientation Orientation { get; init; } = PanoramaOrientation.Horizontal;
    public int MaxOutputEdgePx { get; init; } = 6000;
    public float FeatherWidthFraction { get; init; } = 0.35f;
    public bool GainCompensation { get; init; } = true;
    public bool AutoCropInscribed { get; init; } = true;
}

public sealed record PhotoFusePatch(
    int DonorIndex,
    float Cx,
    float Cy,
    float Rx,
    float Ry);

public sealed class AlignedPhotoSet
{
    public required int BaseIndex { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required IReadOnlyList<DecodedImageBuffer> AlignedFrames { get; init; }
    public required IReadOnlyList<(int Dx, int Dy)> Offsets { get; init; }
}

// ─── Print Studio ───

public enum PrintLayoutTemplate : byte
{
    FullPage = 0,
    TwoUp5x7 = 1,
    TwoUp4x6 = 2,
    FourUp35x5 = 3,
    Wallet9Up = 4,
    ContactSheet4x5 = 5,
    ContactSheet5x7 = 6
}

public enum PrintPaperSize : byte
{
    Letter85x11 = 0,
    Photo4x6 = 1,
    Photo5x7 = 2,
    A4 = 3
}

public sealed class PrintStudioOptions
{
    public PrintLayoutTemplate Template { get; init; } = PrintLayoutTemplate.FullPage;
    public PrintPaperSize PaperSize { get; init; } = PrintPaperSize.Letter85x11;
    public bool Landscape { get; init; }
    public bool CropToFill { get; init; } = true;
    public int CopiesPerPhoto { get; init; } = 1;
    public bool ShowFileName { get; init; }
    public bool ShowDateTaken { get; init; }
    public int Dpi { get; init; } = 300;
}
