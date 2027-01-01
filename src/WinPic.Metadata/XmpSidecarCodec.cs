using System.Globalization;
using System.Xml.Linq;
using WinPic.Core.Models;

namespace WinPic.Metadata;

/// <summary>
/// Reads and atomically writes standards-compliant Adobe/Lightroom/Windows Photo Gallery XMP sidecars (.xmp).
/// Supports xmp:Rating, MicrosoftPhoto:RatingPercent, dc:description, dc:subject,
/// lr:hierarchicalSubject, MicrosoftPhoto:LastKeywordXMP, exif:DateTimeOriginal, and location/GPS fields.
/// </summary>
public static class XmpSidecarCodec
{
    private static readonly XNamespace NsX = "adobe:ns:meta/";
    private static readonly XNamespace NsRdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace NsXmp = "http://ns.adobe.com/xap/1.0/";
    private static readonly XNamespace NsDc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace NsLr = "http://ns.adobe.com/lightroom/1.0/";
    private static readonly XNamespace NsMp = "http://ns.microsoft.com/photo/1.0/";
    private static readonly XNamespace NsExif = "http://ns.adobe.com/exif/1.0/";
    private static readonly XNamespace NsIptcCore = "http://iptc.org/std/Iptc4xmpCore/1.0/xmlns/";
    private static readonly XNamespace NsMp12 = "http://ns.microsoft.com/photo/1.2/";
    private static readonly XNamespace NsMpri = "http://ns.microsoft.com/photo/1.2/t/RegionInfo#";
    private static readonly XNamespace NsMpReg = "http://ns.microsoft.com/photo/1.2/t/Region#";
    private static readonly XNamespace NsMwgRs = "http://www.metadataworkinggroup.com/schemas/regions/";
    private static readonly XNamespace NsStArea = "http://ns.adobe.com/xmp/sType/Area#";
    private static readonly XNamespace NsStDim = "http://ns.adobe.com/xap/1.0/sType/Dimensions#";
    private static readonly XNamespace NsXml = "http://www.w3.org/XML/1998/namespace";

    public static string GetSidecarPath(string mediaFilePath)
        => Path.ChangeExtension(mediaFilePath, ".xmp");

    public static string? FindExistingSidecarPath(string mediaFilePath)
    {
        var changed = Path.ChangeExtension(mediaFilePath, ".xmp");
        if (File.Exists(changed)) return changed;

        var appended = mediaFilePath + ".xmp";
        if (File.Exists(appended)) return appended;

        return null;
    }

    public static void WriteSidecarAtomic(MediaItem item, IReadOnlyList<FaceRegionItem>? faceRegions = null)
    {
        var sidecarPath = GetSidecarPath(item.FilePath);
        var ratingPercent = StarsToRatingPercent(item.Rating);

        var desc = new XElement(NsRdf + "Description",
            new XAttribute(NsRdf + "about", ""),
            new XAttribute(XNamespace.Xmlns + "xmp", NsXmp),
            new XAttribute(XNamespace.Xmlns + "dc", NsDc),
            new XAttribute(XNamespace.Xmlns + "lr", NsLr),
            new XAttribute(XNamespace.Xmlns + "MicrosoftPhoto", NsMp),
            new XAttribute(XNamespace.Xmlns + "exif", NsExif),
            new XAttribute(XNamespace.Xmlns + "Iptc4xmpCore", NsIptcCore),
            new XAttribute(XNamespace.Xmlns + "MP", NsMp12),
            new XAttribute(XNamespace.Xmlns + "MPRI", NsMpri),
            new XAttribute(XNamespace.Xmlns + "MPReg", NsMpReg),
            new XAttribute(XNamespace.Xmlns + "mwg-rs", NsMwgRs),
            new XAttribute(XNamespace.Xmlns + "stArea", NsStArea),
            new XAttribute(XNamespace.Xmlns + "stDim", NsStDim));

        if (item.Rating > 0)
        {
            desc.Add(new XAttribute(NsXmp + "Rating", item.Rating));
            desc.Add(new XAttribute(NsMp + "RatingPercent", ratingPercent));
        }

        if (item.DateTakenUtcTicks > 0)
        {
            var dt = new DateTimeOffset(item.DateTakenUtcTicks, TimeSpan.Zero).ToLocalTime();
            desc.Add(new XAttribute(NsExif + "DateTimeOriginal", dt.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture)));
        }

        if (!string.IsNullOrWhiteSpace(item.LocationName))
        {
            desc.Add(new XAttribute(NsIptcCore + "Location", item.LocationName.Trim()));
        }

        if (item.Latitude.HasValue && item.Longitude.HasValue)
        {
            desc.Add(new XAttribute(NsExif + "GPSLatitude", item.Latitude.Value.ToString("F6", CultureInfo.InvariantCulture)));
            desc.Add(new XAttribute(NsExif + "GPSLongitude", item.Longitude.Value.ToString("F6", CultureInfo.InvariantCulture)));
        }

        if (!string.IsNullOrWhiteSpace(item.Caption))
        {
            desc.Add(new XElement(NsDc + "description",
                new XElement(NsRdf + "Alt",
                    new XElement(NsRdf + "li",
                        new XAttribute(NsXml + "lang", "x-default"),
                        item.Caption.Trim()))));
        }

        if (item.Tags.Count > 0)
        {
            var leafTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var lrTags = new List<string>(item.Tags.Count);
            var wpgTags = new List<string>(item.Tags.Count);

            foreach (var tag in item.Tags)
            {
                var normalized = tag.Trim().Replace('|', '/');
                if (normalized.Length == 0) continue;
                wpgTags.Add(normalized);
                lrTags.Add(normalized.Replace('/', '|'));
                var leaf = normalized.Split('/')[^1];
                leafTags.Add(leaf);
            }

            desc.Add(new XElement(NsDc + "subject",
                new XElement(NsRdf + "Bag", leafTags.Select(t => new XElement(NsRdf + "li", t)))));

            desc.Add(new XElement(NsLr + "hierarchicalSubject",
                new XElement(NsRdf + "Bag", lrTags.Select(t => new XElement(NsRdf + "li", t)))));

            desc.Add(new XElement(NsMp + "LastKeywordXMP",
                new XElement(NsRdf + "Bag", wpgTags.Select(t => new XElement(NsRdf + "li", t)))));
        }

        // Write BOTH Windows Photo Gallery (MP:RegionInfo) and Lightroom/Modern (mwg-rs:Regions) face regions!
        var confirmedFaces = faceRegions?
            .Where(f => f.IsConfirmed && !string.IsNullOrWhiteSpace(f.PersonName))
            .ToList();
        if (confirmedFaces is { Count: > 0 })
        {
            desc.Add(new XElement(NsMp12 + "RegionInfo",
                new XAttribute(NsRdf + "parseType", "Resource"),
                new XElement(NsMpri + "Regions",
                    new XElement(NsRdf + "Bag",
                        confirmedFaces.Select(f =>
                            new XElement(NsRdf + "li",
                                new XAttribute(NsRdf + "parseType", "Resource"),
                                new XElement(NsMpReg + "Rectangle",
                                    string.Format(CultureInfo.InvariantCulture, "{0:F4}, {1:F4}, {2:F4}, {3:F4}", f.RectX, f.RectY, f.RectW, f.RectH)),
                                new XElement(NsMpReg + "PersonDisplayName", f.PersonName.Trim())))))));

            var mwgRegionEl = new XElement(NsMwgRs + "Regions",
                new XAttribute(NsRdf + "parseType", "Resource"));
            if (item.Width > 0 && item.Height > 0)
            {
                mwgRegionEl.Add(new XElement(NsMwgRs + "AppliedToDimensions",
                    new XAttribute(NsRdf + "parseType", "Resource"),
                    new XAttribute(NsStDim + "w", item.Width),
                    new XAttribute(NsStDim + "h", item.Height),
                    new XAttribute(NsStDim + "unit", "pixel")));
            }
            mwgRegionEl.Add(new XElement(NsMwgRs + "RegionList",
                new XElement(NsRdf + "Bag",
                    confirmedFaces.Select(f =>
                        new XElement(NsRdf + "li",
                            new XAttribute(NsRdf + "parseType", "Resource"),
                            new XElement(NsMwgRs + "Name", f.PersonName.Trim()),
                            new XElement(NsMwgRs + "Type", "Face"),
                            new XElement(NsMwgRs + "Area",
                                new XAttribute(NsRdf + "parseType", "Resource"),
                                new XAttribute(NsStArea + "x", (f.RectX + f.RectW * 0.5f).ToString("F4", CultureInfo.InvariantCulture)),
                                new XAttribute(NsStArea + "y", (f.RectY + f.RectH * 0.5f).ToString("F4", CultureInfo.InvariantCulture)),
                                new XAttribute(NsStArea + "w", f.RectW.ToString("F4", CultureInfo.InvariantCulture)),
                                new XAttribute(NsStArea + "h", f.RectH.ToString("F4", CultureInfo.InvariantCulture)),
                                new XAttribute(NsStArea + "unit", "normalized")))))));
            desc.Add(mwgRegionEl);
        }

        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(NsX + "xmpmeta",
                new XAttribute(XNamespace.Xmlns + "x", NsX),
                new XElement(NsRdf + "RDF",
                    new XAttribute(XNamespace.Xmlns + "rdf", NsRdf),
                    desc)));

        var tmpPath = sidecarPath + ".winpic.tmp";
        doc.Save(tmpPath);

        if (File.Exists(sidecarPath))
        {
            File.Replace(tmpPath, sidecarPath, null);
        }
        else
        {
            File.Move(tmpPath, sidecarPath);
        }
    }

    public static ExtractedMetadata? TryReadSidecar(string mediaFilePath)
    {
        var sidecarPath = FindExistingSidecarPath(mediaFilePath);
        if (sidecarPath is null) return null;

        try
        {
            var doc = XDocument.Load(sidecarPath);
            var desc = doc.Descendants(NsRdf + "Description").FirstOrDefault();
            if (desc is null) return null;

            byte? rating = null;
            var ratingAttr = desc.Attribute(NsXmp + "Rating")?.Value ?? desc.Element(NsXmp + "Rating")?.Value;
            if (int.TryParse(ratingAttr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedRating) && parsedRating is >= 1 and <= 5)
            {
                rating = (byte)parsedRating;
            }

            long dateTakenTicks = 0;
            var dateStr = desc.Attribute(NsExif + "DateTimeOriginal")?.Value ?? desc.Element(NsExif + "DateTimeOriginal")?.Value;
            if (!string.IsNullOrWhiteSpace(dateStr) &&
                DateTimeOffset.TryParse(dateStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dto))
            {
                dateTakenTicks = dto.UtcTicks;
            }

            var caption = desc.Element(NsDc + "description")?
                .Descendants(NsRdf + "li")
                .FirstOrDefault()?.Value?.Trim();

            double? lat = null, lon = null;
            var latStr = desc.Attribute(NsExif + "GPSLatitude")?.Value;
            var lonStr = desc.Attribute(NsExif + "GPSLongitude")?.Value;
            if (double.TryParse(latStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedLat) &&
                double.TryParse(lonStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedLon))
            {
                lat = parsedLat;
                lon = parsedLon;
            }

            var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Prefer hierarchical tags when present
            foreach (var li in desc.Element(NsMp + "LastKeywordXMP")?.Descendants(NsRdf + "li") ?? [])
            {
                if (!string.IsNullOrWhiteSpace(li.Value)) tags.Add(li.Value.Trim().Replace('|', '/'));
            }
            foreach (var li in desc.Element(NsLr + "hierarchicalSubject")?.Descendants(NsRdf + "li") ?? [])
            {
                if (!string.IsNullOrWhiteSpace(li.Value)) tags.Add(li.Value.Trim().Replace('|', '/'));
            }
            if (tags.Count == 0)
            {
                foreach (var li in desc.Element(NsDc + "subject")?.Descendants(NsRdf + "li") ?? [])
                {
                    if (!string.IsNullOrWhiteSpace(li.Value)) tags.Add(li.Value.Trim());
                }
            }

            return new ExtractedMetadata
            {
                DateTakenUtcTicks = dateTakenTicks,
                Rating = rating,
                Caption = string.IsNullOrEmpty(caption) ? null : caption,
                Latitude = lat,
                Longitude = lon,
                Tags = tags.Count > 0 ? [.. tags] : []
            };
        }
        catch
        {
            return null;
        }
    }

    public static uint StarsToRatingPercent(byte stars) => stars switch
    {
        1 => 1,
        2 => 25,
        3 => 50,
        4 => 75,
        >= 5 => 99,
        _ => 0
    };
}
