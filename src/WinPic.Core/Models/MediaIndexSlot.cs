using System.Runtime.InteropServices;

namespace WinPic.Core.Models;

/// <summary>
/// Ultra-compact value type representing a single item in the virtualized gallery grid.
/// At 32 bytes per item, 100,000 items consume only ~3.2 MB of contiguous RAM with zero GC pointer overhead.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly record struct MediaIndexSlot(
    int MediaId,
    int FolderId,
    long DateTakenUtcTicks,
    int DurationMs,
    ushort AspectRatioThousandths,
    MediaType MediaType,
    byte Rating,
    MediaFlag Flag,
    bool HasHoverSprite,
    bool HasEdits)
{
    public float AspectRatio => AspectRatioThousandths == 0 ? 1.333f : AspectRatioThousandths / 1000f;
    public DateTimeOffset DateTakenUtc => DateTakenUtcTicks > 0 ? new DateTimeOffset(DateTakenUtcTicks, TimeSpan.Zero) : DateTimeOffset.MinValue;
    public bool IsVideo => MediaType == MediaType.Video;
    public bool IsRaw => MediaType == MediaType.RawPhoto;

    public static ushort EncodeAspectRatio(int width, int height)
    {
        if (width <= 0 || height <= 0) return 1333;
        var ratio = Math.Clamp((double)width / height, 0.2, 10.0);
        return (ushort)Math.Round(ratio * 1000.0);
    }
}
