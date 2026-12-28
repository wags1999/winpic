using System.Collections.Frozen;

namespace WinPic.Core.Models;

public static class MediaFileExtensions
{
    private static readonly FrozenSet<string> PhotoExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif",
        ".png", ".bmp", ".dib",
        ".tif", ".tiff",
        ".webp", ".heic", ".heif", ".hif",
        ".avif", ".jxl", ".ico", ".wdp", ".hdp", ".jxr"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> AnimatedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".gif", ".apng"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> RawExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".dng", ".cr2", ".cr3", ".crw",
        ".nef", ".nrw",
        ".arw", ".srf", ".sr2",
        ".orf", ".raf", ".rw2", ".pef", ".srw", ".x3f", ".3fr"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> VideoExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".mkv",
        ".avi", ".wmv", ".asf",
        ".webm", ".mts", ".m2ts", ".ts",
        ".3gp", ".3g2", ".mpg", ".mpeg", ".flv", ".ogv"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static bool TryClassify(ReadOnlySpan<char> pathOrExtension, out MediaType mediaType)
    {
        var ext = Path.GetExtension(pathOrExtension);
        if (ext.IsEmpty)
        {
            mediaType = default;
            return false;
        }

        var extStr = ext.ToString();
        if (PhotoExtensions.Contains(extStr))
        {
            mediaType = MediaType.Photo;
            return true;
        }
        if (VideoExtensions.Contains(extStr))
        {
            mediaType = MediaType.Video;
            return true;
        }
        if (RawExtensions.Contains(extStr))
        {
            mediaType = MediaType.RawPhoto;
            return true;
        }
        if (AnimatedExtensions.Contains(extStr))
        {
            mediaType = MediaType.AnimatedImage;
            return true;
        }

        mediaType = default;
        return false;
    }

    public static bool IsSupported(string path) => TryClassify(path.AsSpan(), out _);
}
