using System.Collections.Frozen;
using Windows.Storage;
using WinPic.Core.Abstractions;
using WinPic.Core.Models;

namespace WinPic.Metadata;

/// <summary>
/// Writes ratings, captions, hierarchical keywords, and dates safely back to media files or .xmp sidecars.
/// Uses atomic copy-to-temp -> Windows Shell Property write (100% Windows Explorer &amp; WPG compatible) -> verify -> File.Replace.
/// Automatically falls back to .xmp sidecars for Camera RAW, MKV/WebM, or read-only/locked files.
/// </summary>
public sealed class SafeMetadataWriter : IMetadataWriter
{
    private static readonly FrozenSet<string> EmbeddedImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif", ".tif", ".tiff", ".png", ".heic", ".heif", ".wdp", ".jxr"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> EmbeddedVideoExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".wmv", ".asf"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public async Task<(bool Success, long? NewFileModifiedUtcTicks, string? Message)> WriteMetadataAsync(
        MediaItem item,
        MetadataWritePolicy policy,
        bool preserveFileModifiedTime,
        CancellationToken ct = default,
        IReadOnlyList<FaceRegionItem>? faceRegions = null)
    {
        if (policy == MetadataWritePolicy.CatalogOnly)
        {
            return (true, null, "Catalog-only policy");
        }

        if (!File.Exists(item.FilePath))
        {
            return (false, null, "File not found");
        }

        var ext = Path.GetExtension(item.FilePath);
        var shouldUseSidecar =
            policy == MetadataWritePolicy.SidecarOnly ||
            item.MediaType == MediaType.RawPhoto ||
            (!EmbeddedImageExtensions.Contains(ext) && !EmbeddedVideoExtensions.Contains(ext));

        if (shouldUseSidecar)
        {
            try
            {
                XmpSidecarCodec.WriteSidecarAtomic(item, faceRegions);
                return (true, null, "Written to .xmp sidecar");
            }
            catch (Exception ex)
            {
                return (false, null, $"Sidecar write failed: {ex.Message}");
            }
        }

        // Atomic embedded write via temp sibling file + Windows Shell Property System
        var origInfo = new FileInfo(item.FilePath);
        if (origInfo.IsReadOnly)
        {
            // Read-only file: preserve safety by writing sidecar instead
            try
            {
                XmpSidecarCodec.WriteSidecarAtomic(item, faceRegions);
                return (true, null, "Read-only media; written to .xmp sidecar");
            }
            catch (Exception ex)
            {
                return (false, null, $"Read-only fallback failed: {ex.Message}");
            }
        }

        var tmpPath = Path.Combine(
            origInfo.DirectoryName ?? string.Empty,
            $".winpic_{Guid.NewGuid():N}{ext}");

        try
        {
            var originalModUtc = origInfo.LastWriteTimeUtc;
            File.Copy(item.FilePath, tmpPath, overwrite: true);

            var storageFile = await StorageFile.GetFileFromPathAsync(tmpPath).AsTask(ct).ConfigureAwait(false);
            if (EmbeddedImageExtensions.Contains(ext))
            {
                var props = await storageFile.Properties.GetImagePropertiesAsync().AsTask(ct).ConfigureAwait(false);
                props.Rating = XmpSidecarCodec.StarsToRatingPercent(item.Rating);
                props.Title = item.Caption ?? string.Empty;
                if (item.DateTakenUtcTicks > 0)
                {
                    props.DateTaken = new DateTimeOffset(item.DateTakenUtcTicks, TimeSpan.Zero);
                }

                props.Keywords.Clear();
                foreach (var tag in ExpandTagsForExplorer(item.Tags))
                {
                    props.Keywords.Add(tag);
                }

                await props.SavePropertiesAsync().AsTask(ct).ConfigureAwait(false);
            }
            else
            {
                var props = await storageFile.Properties.GetVideoPropertiesAsync().AsTask(ct).ConfigureAwait(false);
                props.Rating = XmpSidecarCodec.StarsToRatingPercent(item.Rating);
                props.Title = item.Caption ?? string.Empty;

                props.Keywords.Clear();
                foreach (var tag in ExpandTagsForExplorer(item.Tags))
                {
                    props.Keywords.Add(tag);
                }

                await props.SavePropertiesAsync().AsTask(ct).ConfigureAwait(false);
            }

            // Verify temp file integrity before atomic swap
            var tmpInfo = new FileInfo(tmpPath);
            if (!tmpInfo.Exists || tmpInfo.Length == 0)
            {
                throw new IOException("Temporary metadata file verification failed.");
            }

            if (preserveFileModifiedTime)
            {
                File.SetLastWriteTimeUtc(tmpPath, originalModUtc);
            }

            File.Replace(tmpPath, item.FilePath, destinationBackupFileName: null);
            var finalModTicks = new FileInfo(item.FilePath).LastWriteTimeUtc.Ticks;

            // Also mirror confirmed WPG MP:RegionInfo + Lightroom MWG-RS face regions to .xmp sidecar if present
            if (faceRegions is { Count: > 0 } && faceRegions.Any(f => f.IsConfirmed && !string.IsNullOrWhiteSpace(f.PersonName)))
            {
                try { XmpSidecarCodec.WriteSidecarAtomic(item, faceRegions); } catch { }
            }

            return (true, finalModTicks, "Embedded in file");
        }
        catch
        {
            // Clean up temp file if anything failed, and fall back safely to .xmp sidecar
            TryDeleteQuiet(tmpPath);
            try
            {
                XmpSidecarCodec.WriteSidecarAtomic(item, faceRegions);
                return (true, null, "Embedded unsupported; written to .xmp sidecar");
            }
            catch (Exception fallbackEx)
            {
                return (false, null, fallbackEx.Message);
            }
        }
    }

    private static IEnumerable<string> ExpandTagsForExplorer(IReadOnlyList<string> tags)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in tags)
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0) continue;
            if (seen.Add(trimmed)) yield return trimmed;

            // Also include leaf segment for Windows Explorer search compatibility
            var slashIdx = trimmed.LastIndexOf('/');
            if (slashIdx >= 0 && slashIdx + 1 < trimmed.Length)
            {
                var leaf = trimmed[(slashIdx + 1)..];
                if (seen.Add(leaf)) yield return leaf;
            }
        }
    }

    private static void TryDeleteQuiet(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
