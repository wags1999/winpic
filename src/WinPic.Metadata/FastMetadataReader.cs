using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MetadataExtractor;
using MetadataExtractor.Formats.Avi;
using MetadataExtractor.Formats.Bmp;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.Gif;
using MetadataExtractor.Formats.Iptc;
using MetadataExtractor.Formats.Jpeg;
using MetadataExtractor.Formats.Png;
using MetadataExtractor.Formats.QuickTime;
using MetadataExtractor.Formats.WebP;
using MetadataExtractor.Formats.Xmp;
using MetadataExtractor.IO;
using WinPic.Core.Abstractions;
using WinPic.Core.Models;

namespace WinPic.Metadata;

public sealed class FastMetadataReader : IMetadataReader
{
    private readonly IVideoProcessor? _videoProcessor;

    public FastMetadataReader(IVideoProcessor? videoProcessor = null)
    {
        _videoProcessor = videoProcessor;
    }

    public async Task<ExtractedMetadata> ReadAsync(string filePath, MediaType mediaType, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!File.Exists(filePath))
        {
            return new ExtractedMetadata();
        }

        if (mediaType == MediaType.Video)
        {
            var videoMeta = await ReadVideoMetadataAsync(filePath, ct).ConfigureAwait(false);
            return MergeSidecarIfPresent(filePath, videoMeta);
        }

        var imageMeta = ReadImageMetadata(filePath);
        return MergeSidecarIfPresent(filePath, imageMeta);
    }

    /// <summary>
    /// Extracts GPS coordinates from a leading file header slice (e.g., first 128 KB streamed from an iPhone over USB).
    /// Handles full/truncated JPEG, HEIC/HEIF (scanning for embedded "Exif\0\0" + TIFF header), and QuickTime ISO 6709 tags.
    /// </summary>
    public (double? Latitude, double? Longitude) TryExtractGpsFromHeaderBytes(ReadOnlySpan<byte> headerBytes)
    {
        if (headerBytes.Length < 16) return (null, null);

        // 1. Direct EXIF/TIFF block scan: works reliably even on truncated HEIC & JPEG headers!
        var exifMatch = TryExtractGpsFromEmbeddedExifTiff(headerBytes);
        if (exifMatch.Latitude.HasValue && exifMatch.Longitude.HasValue)
        {
            return exifMatch;
        }

        // 2. Full MetadataExtractor stream parse (covers complete thumbnails, PNG eXIf, QuickTime, etc.)
        try
        {
            using var ms = new MemoryStream(headerBytes.ToArray(), writable: false);
            var dirs = ImageMetadataReader.ReadMetadata(ms);
            var gps = dirs.OfType<GpsDirectory>().FirstOrDefault();
            if (gps?.GetGeoLocation() is { IsZero: false } geo)
            {
                return (geo.Latitude, geo.Longitude);
            }

            // Check QuickTime ISO 6709 GPS string (e.g. "+37.7749-122.4194+012.34/")
            foreach (var dir in dirs)
            {
                foreach (var tag in dir.Tags)
                {
                    if (tag.Name.Contains("GPS", StringComparison.OrdinalIgnoreCase) ||
                        tag.Name.Contains("Location", StringComparison.OrdinalIgnoreCase))
                    {
                        var parsed = TryParseIso6709(tag.Description);
                        if (parsed.Latitude.HasValue) return parsed;
                    }
                }
            }
        }
        catch
        {
            // Truncated payloads may throw after EXIF; fall through to ISO 6709 text scan
        }

        // 3. Raw ISO 6709 scan (e.g. iPhone .MOV/MP4 ©xyz atom)
        try
        {
            var ascii = Encoding.Latin1.GetString(headerBytes);
            var iso = TryParseIso6709(ascii);
            if (iso.Latitude.HasValue) return iso;
        }
        catch { }

        return (null, null);
    }

    private static (double? Latitude, double? Longitude) TryExtractGpsFromEmbeddedExifTiff(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> exifSig = "Exif\0\0"u8;
        var searchOffset = 0;

        while (searchOffset < data.Length - 14)
        {
            var idx = data[searchOffset..].IndexOf(exifSig);
            if (idx < 0) break;

            var tiffStart = searchOffset + idx + 6;
            if (tiffStart + 8 <= data.Length)
            {
                var isLittle = data[tiffStart] == (byte)'I' && data[tiffStart + 1] == (byte)'I' && data[tiffStart + 2] == 42 && data[tiffStart + 3] == 0;
                var isBig = data[tiffStart] == (byte)'M' && data[tiffStart + 1] == (byte)'M' && data[tiffStart + 2] == 0 && data[tiffStart + 3] == 42;
                if (isLittle || isBig)
                {
                    try
                    {
                        var slice = data[tiffStart..].ToArray();
                        var dirs = new ExifReader().Extract(new ByteArrayReader(slice), 0);
                        var gps = dirs.OfType<GpsDirectory>().FirstOrDefault();
                        if (gps?.GetGeoLocation() is { IsZero: false } geo)
                        {
                            return (geo.Latitude, geo.Longitude);
                        }
                    }
                    catch
                    {
                        // Continue scanning if a secondary Exif header exists
                    }
                }
            }

            searchOffset = tiffStart;
        }

        return (null, null);
    }

    private static (double? Latitude, double? Longitude) TryParseIso6709(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return (null, null);
        // Matches e.g. +37.7749-122.4194/ or +37.7749-122.4194+015.23/
        var m = Regex.Match(text, @"([+-]\d{2}\.\d{3,})([+-]\d{3}\.\d{3,})(?:[+-]\d+\.\d+)?/");
        if (m.Success &&
            double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var lat) &&
            double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var lon) &&
            lat is >= -90 and <= 90 && lon is >= -180 and <= 180 &&
            !(Math.Abs(lat) < 0.0001 && Math.Abs(lon) < 0.0001))
        {
            return (lat, lon);
        }
        return (null, null);
    }

    private static ExtractedMetadata MergeSidecarIfPresent(string filePath, ExtractedMetadata baseMeta)
    {
        var sidecar = XmpSidecarCodec.TryReadSidecar(filePath);
        if (sidecar is null) return baseMeta;

        var mergedTags = new HashSet<string>(baseMeta.Tags, StringComparer.OrdinalIgnoreCase);
        foreach (var t in sidecar.Tags) mergedTags.Add(t);

        return baseMeta with
        {
            DateTakenUtcTicks = sidecar.DateTakenUtcTicks > 0 ? sidecar.DateTakenUtcTicks : baseMeta.DateTakenUtcTicks,
            Rating = sidecar.Rating ?? baseMeta.Rating,
            Caption = !string.IsNullOrWhiteSpace(sidecar.Caption) ? sidecar.Caption : baseMeta.Caption,
            Latitude = sidecar.Latitude ?? baseMeta.Latitude,
            Longitude = sidecar.Longitude ?? baseMeta.Longitude,
            Tags = mergedTags.Count > 0 ? [.. mergedTags] : []
        };
    }

    private async Task<ExtractedMetadata> ReadVideoMetadataAsync(string filePath, CancellationToken ct)
    {
        var fastMeta = ReadQuickTimeOrAviHeader(filePath);

        if (_videoProcessor is not null && (fastMeta.Width == 0 || fastMeta.DurationMs == 0 || string.IsNullOrEmpty(fastMeta.VideoCodec)))
        {
            try
            {
                var probed = await _videoProcessor.ProbeVideoMetadataAsync(filePath, ct).ConfigureAwait(false);
                if (probed is not null)
                {
                    return new ExtractedMetadata
                    {
                        DateTakenUtcTicks = probed.DateTakenUtcTicks > 0 ? probed.DateTakenUtcTicks : fastMeta.DateTakenUtcTicks,
                        Width = probed.Width > 0 ? probed.Width : fastMeta.Width,
                        Height = probed.Height > 0 ? probed.Height : fastMeta.Height,
                        Orientation = probed.Orientation != 1 ? probed.Orientation : fastMeta.Orientation,
                        DurationMs = probed.DurationMs > 0 ? probed.DurationMs : fastMeta.DurationMs,
                        VideoCodec = probed.VideoCodec ?? fastMeta.VideoCodec,
                        AudioCodec = probed.AudioCodec ?? fastMeta.AudioCodec,
                        FrameRate = probed.FrameRate > 0 ? probed.FrameRate : fastMeta.FrameRate,
                        BitrateKbps = probed.BitrateKbps > 0 ? probed.BitrateKbps : fastMeta.BitrateKbps,
                        Latitude = probed.Latitude ?? fastMeta.Latitude,
                        Longitude = probed.Longitude ?? fastMeta.Longitude,
                        Caption = probed.Caption ?? fastMeta.Caption,
                        Tags = fastMeta.Tags.Count > 0 ? fastMeta.Tags : probed.Tags
                    };
                }
            }
            catch
            {
                // Fall back to fast header metadata
            }
        }

        return fastMeta;
    }

    private static ExtractedMetadata ReadQuickTimeOrAviHeader(string filePath)
    {
        try
        {
            var directories = ImageMetadataReader.ReadMetadata(filePath);
            long dateTaken = 0;
            int width = 0, height = 0, durationMs = 0;

            var qtHeader = directories.OfType<QuickTimeMovieHeaderDirectory>().FirstOrDefault();
            if (qtHeader is not null)
            {
                if (qtHeader.TryGetDateTime(QuickTimeMovieHeaderDirectory.TagCreated, out var created) && created.Year > 1970)
                {
                    dateTaken = DateTime.SpecifyKind(created, DateTimeKind.Utc).Ticks;
                }
                if (qtHeader.TryGetInt64(QuickTimeMovieHeaderDirectory.TagDuration, out var dur) &&
                    qtHeader.TryGetInt64(QuickTimeMovieHeaderDirectory.TagTimeScale, out var scale) &&
                    scale > 0)
                {
                    durationMs = (int)Math.Clamp(dur * 1000L / scale, 0, int.MaxValue);
                }
            }

            var qtTrack = directories.OfType<QuickTimeTrackHeaderDirectory>()
                .FirstOrDefault(d => d.TryGetInt32(QuickTimeTrackHeaderDirectory.TagWidth, out var w) && w > 0);
            if (qtTrack is not null)
            {
                qtTrack.TryGetInt32(QuickTimeTrackHeaderDirectory.TagWidth, out width);
                qtTrack.TryGetInt32(QuickTimeTrackHeaderDirectory.TagHeight, out height);
            }

            var aviDir = directories.OfType<AviDirectory>().FirstOrDefault();
            if (aviDir is not null)
            {
                if (width == 0 && aviDir.TryGetInt32(AviDirectory.TagWidth, out var aw)) width = aw;
                if (height == 0 && aviDir.TryGetInt32(AviDirectory.TagHeight, out var ah)) height = ah;
            }

            var tags = ExtractTags(directories);

            return new ExtractedMetadata
            {
                DateTakenUtcTicks = dateTaken,
                Width = width,
                Height = height,
                DurationMs = durationMs,
                Tags = tags
            };
        }
        catch
        {
            return new ExtractedMetadata();
        }
    }

    private static ExtractedMetadata ReadImageMetadata(string filePath)
    {
        try
        {
            var directories = ImageMetadataReader.ReadMetadata(filePath);

            var ifd0 = directories.OfType<ExifIfd0Directory>().FirstOrDefault();
            var subIfd = directories.OfType<ExifSubIfdDirectory>().FirstOrDefault();
            var gps = directories.OfType<GpsDirectory>().FirstOrDefault();

            // Orientation
            ushort orientation = 1;
            if (ifd0 is not null && ifd0.TryGetUInt16(ExifDirectoryBase.TagOrientation, out var o) && o is >= 1 and <= 8)
            {
                orientation = o;
            }

            // Dimensions
            var (width, height) = ExtractDimensions(directories, subIfd);
            if (orientation is 5 or 6 or 7 or 8 && width > 0 && height > 0)
            {
                (width, height) = (height, width);
            }

            // Date Taken
            long dateTakenTicks = 0;
            if (subIfd is not null &&
                (subIfd.TryGetDateTime(ExifDirectoryBase.TagDateTimeOriginal, out var dt) ||
                 subIfd.TryGetDateTime(ExifDirectoryBase.TagDateTimeDigitized, out dt)) &&
                dt.Year is >= 1970 and <= 2100)
            {
                dateTakenTicks = new DateTimeOffset(dt).UtcTicks;
            }
            else if (ifd0 is not null && ifd0.TryGetDateTime(ExifDirectoryBase.TagDateTime, out var dt0) && dt0.Year is >= 1970 and <= 2100)
            {
                dateTakenTicks = new DateTimeOffset(dt0).UtcTicks;
            }

            // Camera & Lens
            var make = ifd0?.GetDescription(ExifDirectoryBase.TagMake)?.Trim();
            var model = ifd0?.GetDescription(ExifDirectoryBase.TagModel)?.Trim();
            var camera = FormatCameraName(make, model);
            var lens = subIfd?.GetDescription(ExifDirectoryBase.TagLensModel)?.Trim();

            // Exposure summary
            var exposureParts = new List<string>(4);
            var focal = subIfd?.GetDescription(ExifDirectoryBase.TagFocalLength)?.Trim();
            var fNumber = subIfd?.GetDescription(ExifDirectoryBase.TagFNumber)?.Trim();
            var shutter = subIfd?.GetDescription(ExifDirectoryBase.TagExposureTime)?.Trim();
            var iso = subIfd?.GetDescription(ExifDirectoryBase.TagIsoEquivalent)?.Trim();
            if (!string.IsNullOrEmpty(focal)) exposureParts.Add(focal);
            if (!string.IsNullOrEmpty(fNumber)) exposureParts.Add(fNumber);
            if (!string.IsNullOrEmpty(shutter)) exposureParts.Add(shutter);
            if (!string.IsNullOrEmpty(iso)) exposureParts.Add($"ISO {iso}");
            var exposureSummary = exposureParts.Count > 0 ? string.Join(" · ", exposureParts) : null;

            // GPS
            double? lat = null, lon = null;
            if (gps?.GetGeoLocation() is { IsZero: false } geo)
            {
                lat = geo.Latitude;
                lon = geo.Longitude;
            }

            // Caption
            var iptc = directories.OfType<IptcDirectory>().FirstOrDefault();
            var caption = iptc?.GetDescription(IptcDirectory.TagCaption)?.Trim();
            if (string.IsNullOrEmpty(caption))
            {
                caption = ifd0?.GetDescription(ExifDirectoryBase.TagImageDescription)?.Trim();
            }

            // Rating (EXIF Windows Rating / RatingPercent / XMP)
            byte? rating = ExtractRating(ifd0, directories);

            // Keywords / Tags (IPTC + XMP + Windows Photo Gallery LastKeywordXMP)
            var tags = ExtractTags(directories);

            return new ExtractedMetadata
            {
                DateTakenUtcTicks = dateTakenTicks,
                Width = width,
                Height = height,
                Orientation = orientation,
                Rating = rating,
                Caption = caption,
                Latitude = lat,
                Longitude = lon,
                CameraMakeModel = camera,
                LensModel = lens,
                ExposureSummary = exposureSummary,
                Tags = tags
            };
        }
        catch
        {
            return new ExtractedMetadata();
        }
    }

    private static (int Width, int Height) ExtractDimensions(
        IReadOnlyList<MetadataExtractor.Directory> directories,
        ExifSubIfdDirectory? subIfd)
    {
        var jpeg = directories.OfType<JpegDirectory>().FirstOrDefault();
        if (jpeg is not null &&
            jpeg.TryGetInt32(JpegDirectory.TagImageWidth, out var jw) &&
            jpeg.TryGetInt32(JpegDirectory.TagImageHeight, out var jh) && jw > 0 && jh > 0)
        {
            return (jw, jh);
        }

        var png = directories.OfType<PngDirectory>().FirstOrDefault(d => d.ContainsTag(PngDirectory.TagImageWidth));
        if (png is not null &&
            png.TryGetInt32(PngDirectory.TagImageWidth, out var pw) &&
            png.TryGetInt32(PngDirectory.TagImageHeight, out var ph) && pw > 0 && ph > 0)
        {
            return (pw, ph);
        }

        var webp = directories.OfType<WebPDirectory>().FirstOrDefault();
        if (webp is not null &&
            webp.TryGetInt32(WebPDirectory.TagImageWidth, out var ww) &&
            webp.TryGetInt32(WebPDirectory.TagImageHeight, out var wh) && ww > 0 && wh > 0)
        {
            return (ww, wh);
        }

        var gif = directories.OfType<GifHeaderDirectory>().FirstOrDefault();
        if (gif is not null &&
            gif.TryGetInt32(GifHeaderDirectory.TagImageWidth, out var gw) &&
            gif.TryGetInt32(GifHeaderDirectory.TagImageHeight, out var gh) && gw > 0 && gh > 0)
        {
            return (gw, gh);
        }

        var bmp = directories.OfType<BmpHeaderDirectory>().FirstOrDefault();
        if (bmp is not null &&
            bmp.TryGetInt32(BmpHeaderDirectory.TagImageWidth, out var bw) &&
            bmp.TryGetInt32(BmpHeaderDirectory.TagImageHeight, out var bh) && bw > 0 && bh > 0)
        {
            return (bw, Math.Abs(bh));
        }

        if (subIfd is not null &&
            subIfd.TryGetInt32(ExifDirectoryBase.TagExifImageWidth, out var ew) &&
            subIfd.TryGetInt32(ExifDirectoryBase.TagExifImageHeight, out var eh) && ew > 0 && eh > 0)
        {
            return (ew, eh);
        }

        return (0, 0);
    }

    private static byte? ExtractRating(ExifIfd0Directory? ifd0, IReadOnlyList<MetadataExtractor.Directory> directories)
    {
        if (ifd0 is not null)
        {
            // EXIF Tag 0x4746 (18246) = Rating (0..5), Tag 0x4749 (18249) = RatingPercent (0..99)
            if (ifd0.TryGetInt32(0x4746, out var r) && r is >= 1 and <= 5)
            {
                return (byte)r;
            }
            if (ifd0.TryGetInt32(0x4749, out var pct) && pct > 0)
            {
                return pct switch
                {
                    >= 88 => 5,
                    >= 63 => 4,
                    >= 38 => 3,
                    >= 13 => 2,
                    _ => 1
                };
            }
        }

        foreach (var xmp in directories.OfType<XmpDirectory>())
        {
            var props = xmp.GetXmpProperties();
            if (props.TryGetValue("xmp:Rating", out var xmpRating) &&
                int.TryParse(xmpRating, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
                parsed is >= 1 and <= 5)
            {
                return (byte)parsed;
            }
        }

        return null;
    }

    private static IReadOnlyList<string> ExtractTags(IReadOnlyList<MetadataExtractor.Directory> directories)
    {
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var iptc in directories.OfType<IptcDirectory>())
        {
            var kw = iptc.GetStringArray(IptcDirectory.TagKeywords);
            if (kw is not null)
            {
                foreach (var k in kw)
                {
                    if (!string.IsNullOrWhiteSpace(k)) tags.Add(k.Trim());
                }
            }
        }

        foreach (var xmp in directories.OfType<XmpDirectory>())
        {
            foreach (var (key, value) in xmp.GetXmpProperties())
            {
                if (string.IsNullOrWhiteSpace(value)) continue;
                if (key.StartsWith("dc:subject[", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("MicrosoftPhoto:LastKeywordXMP[", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("lr:hierarchicalSubject[", StringComparison.OrdinalIgnoreCase))
                {
                    tags.Add(value.Trim());
                }
            }
        }

        return tags.Count > 0 ? [.. tags] : [];
    }

    private static string? FormatCameraName(string? make, string? model)
    {
        if (string.IsNullOrWhiteSpace(make) && string.IsNullOrWhiteSpace(model)) return null;
        if (string.IsNullOrWhiteSpace(make)) return model;
        if (string.IsNullOrWhiteSpace(model)) return make;
        return model.StartsWith(make, StringComparison.OrdinalIgnoreCase) ? model : $"{make} {model}";
    }
}
