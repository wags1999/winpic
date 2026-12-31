using System.Text;
using WinPic.AI.Geo;
using WinPic.AI.Ollama;
using WinPic.AI.Onnx;
using WinPic.AI.Signals;
using WinPic.Core.Abstractions;
using WinPic.Core.Models;

namespace WinPic.AI;

/// <summary>
/// Unified multi-signal Smart Import Suggestion Engine fusing:
/// 1) iCloud Calendar / .ics overlapping events
/// 2) Offline GPS reverse geocoding
/// 3) Previous media library history (nearby GPS, same-day prior years, holidays, tag co-occurrence)
/// 4) Local ONNX DirectML Face Recognition (known people)
/// 5) Local ONNX DirectML CLIP zero-shot visual tagging against the user's own tags
/// 6) Optional local Ollama VLM for rich human-style event titles &amp; tags
/// </summary>
public sealed class ImportSuggestionOrchestrator : IImportSuggestionService
{
    private readonly ICatalogRepository _catalog;
    private readonly IMetadataReader _metadataReader;
    private readonly ISettingsService _settings;
    private readonly OfflineReverseGeocoder _geocoder;
    private readonly HistoricalLibrarySignalProvider _history;
    private readonly OnnxFaceRecognitionService _faceService;
    private readonly OnnxClipVisionService _clipService;
    private readonly OllamaVisionClient _ollamaClient;

    public ImportSuggestionOrchestrator(
        ICatalogRepository catalog,
        IMetadataReader metadataReader,
        ISettingsService settings,
        OfflineReverseGeocoder geocoder,
        HistoricalLibrarySignalProvider history,
        OnnxFaceRecognitionService faceService,
        OnnxClipVisionService clipService,
        OllamaVisionClient ollamaClient)
    {
        _catalog = catalog;
        _metadataReader = metadataReader;
        _settings = settings;
        _geocoder = geocoder;
        _history = history;
        _faceService = faceService;
        _clipService = clipService;
        _ollamaClient = ollamaClient;
    }

    public async Task<ImportGroupSuggestions> GenerateSuggestionsAsync(
        ImportSessionGroup group,
        Func<ImportFileCandidate, CancellationToken, Task<byte[]?>> thumbnailLoader,
        CancellationToken ct = default,
        Func<ImportFileCandidate, CancellationToken, Task<byte[]?>>? headerLoader = null)
    {
        if (group.Files.Count == 0)
        {
            return new ImportGroupSuggestions([], []);
        }

        var cfg = _settings.Current;
        var allNames = new List<SuggestionChip>();
        var allTags = new List<SuggestionChip>();
        var contextSummary = new StringBuilder();
        contextSummary.AppendLine($"Date/Time: {group.TimeRangeDisplay} ({group.Files.Count} items)");

        // 1. iCloud / .ics Calendar Signal (highest precision for event names!)
        var calEvents = await _catalog.QueryOverlappingCalendarEventsAsync(
            group.StartTimeLocal.UtcTicks,
            group.EndTimeLocal.UtcTicks,
            ct).ConfigureAwait(false);

        foreach (var ev in calEvents.Take(3))
        {
            var conf = ev.IsAllDay ? 0.84f : 0.96f;
            allNames.Add(new SuggestionChip(ev.Summary, SuggestionSource.Calendar, conf, $"Calendar: {ev.CalendarName}"));
            contextSummary.AppendLine($"Calendar Event: {ev.Summary}" + (string.IsNullOrEmpty(ev.Location) ? "" : $" @ {ev.Location}"));

            if (!string.IsNullOrWhiteSpace(ev.Location))
            {
                var shortLoc = ev.Location.Split(',')[0].Trim();
                if (shortLoc.Length >= 2)
                {
                    allTags.Add(new SuggestionChip(shortLoc, SuggestionSource.Calendar, 0.80f, "Calendar event location"));
                }
            }
        }

        // 2. GPS Coordinates + Offline Reverse Geocoding (supports BOTH local files AND USB iPhone/Android via headerLoader!)
        var (lat, lon) = await TryExtractGroupCoordinatesAsync(group, headerLoader, ct).ConfigureAwait(false);
        if (lat.HasValue && lon.HasValue)
        {
            var place = _geocoder.FindNearestPlace(lat.Value, lon.Value);
            if (place is not null)
            {
                allNames.Add(new SuggestionChip(place.City, SuggestionSource.Geolocation, 0.80f, $"Near {place.ShortLabel} ({place.DistanceKm:F0} km)"));
                var placeTag = string.IsNullOrEmpty(place.Region)
                    ? $"Places/{place.Country}/{place.City}"
                    : $"Places/{place.Region}/{place.City}";
                allTags.Add(new SuggestionChip(placeTag, SuggestionSource.Geolocation, 0.82f, $"GPS near {place.ShortLabel}"));
                contextSummary.AppendLine($"GPS Location: {place.ShortLabel}");
            }
        }

        // 3. Previous Media Library History (nearby GPS, prior-year same date, holidays, co-occurring tags)
        var (histNames, histTags) = await _history.AnalyzeAsync(
            group.StartTimeLocal,
            lat,
            lon,
            allTags.Select(t => t.Text).ToArray(),
            ct).ConfigureAwait(false);

        allNames.AddRange(histNames);
        allTags.AddRange(histTags);

        // Fetch up to 3 representative thumbnails for local ML / VLM signals (only when ONNX or Ollama is enabled)
        var shouldRunOnnx = cfg.EnableOnnxLocalAi && (_faceService.IsReady || _clipService.IsReady);
        var shouldRunOllama = cfg.EnableOllamaVlm && !string.IsNullOrWhiteSpace(cfg.OllamaModel);

        if (shouldRunOnnx || shouldRunOllama)
        {
            var sampleThumbnails = await LoadRepresentativeThumbnailsAsync(group, thumbnailLoader, maxSamples: 3, ct).ConfigureAwait(false);
            var userTags = (await _catalog.GetTagHierarchyAsync(ct).ConfigureAwait(false))
                .Select(t => t.FullPath)
                .ToArray();

            // 4. Local ONNX Face Recognition (DirectML GPU / CPU)
            if (cfg.EnableOnnxLocalAi && _faceService.IsReady && sampleThumbnails.Count > 0)
            {
                var peopleChips = await _faceService.RecognizeKnownPeopleAsync(sampleThumbnails, ct: ct).ConfigureAwait(false);
                allTags.AddRange(peopleChips);
                if (peopleChips.Count > 0)
                {
                    var namedPeople = peopleChips
                        .Where(p => p.Text.StartsWith("People/", StringComparison.OrdinalIgnoreCase))
                        .Select(p => p.Text["People/".Length..])
                        .ToList();
                    foreach (var personName in namedPeople.Take(2))
                    {
                        allNames.Add(new SuggestionChip(personName, SuggestionSource.FaceRecognition, 0.68f, "Recognized person in group"));
                    }
                    contextSummary.AppendLine("Recognized People: " + string.Join(", ", peopleChips.Select(p => p.Text.Split('/')[^1])));
                }
            }

            // 5. Local ONNX CLIP Zero-Shot Vision Tagger (DirectML GPU / CPU)
            if (cfg.EnableOnnxLocalAi && _clipService.IsReady && sampleThumbnails.Count > 0)
            {
                var visualTags = await _clipService.SuggestVisualTagsAsync(sampleThumbnails, userTags, maxTags: 5, ct).ConfigureAwait(false);
                allTags.AddRange(visualTags);
                if (visualTags.Count > 0)
                {
                    // Offer top visual scene as a gentle fallback Name suggestion if no calendar/location name beats it
                    var topScene = visualTags[0];
                    var sceneLeaf = topScene.Text.Split('/')[^1].Trim();
                    if (sceneLeaf.Length >= 3)
                    {
                        allNames.Add(new SuggestionChip(sceneLeaf, SuggestionSource.OnnxVision, 0.58f, topScene.Reason));
                    }
                    contextSummary.AppendLine("Visual Scenes: " + string.Join(", ", visualTags.Select(v => v.Text)));
                }
            }

            // 6. Optional Local Ollama VLM (fuses thumbnails + calendar + location + people + user's tag style)
            if (shouldRunOllama && sampleThumbnails.Count > 0)
            {
                var (vlmNames, vlmTags) = await _ollamaClient.GenerateSuggestionsAsync(
                    cfg.OllamaEndpoint,
                    cfg.OllamaModel,
                    sampleThumbnails,
                    contextSummary.ToString(),
                    userTags,
                    ct).ConfigureAwait(false);
                allNames.AddRange(vlmNames);
                allTags.AddRange(vlmTags);
            }
        }

        // Deduplicate & rank cleanly
        var finalNames = DeduplicateAndRank(allNames, maxCount: 4);
        var finalTags = DeduplicateAndRank(allTags, maxCount: 8);

        return new ImportGroupSuggestions(finalNames, finalTags);
    }

    private async Task<(double? Lat, double? Lon)> TryExtractGroupCoordinatesAsync(
        ImportSessionGroup group,
        Func<ImportFileCandidate, CancellationToken, Task<byte[]?>>? headerLoader,
        CancellationToken ct)
    {
        // Prefer photos (EXIF GPS lives in the first 128 KB), fall back to videos if a group only has videos
        var photos = group.Files.Where(f => f.MediaType != MediaType.Video).ToList();
        var pool = photos.Count > 0 ? photos : group.Files;
        if (pool.Count == 0) return (null, null);

        var indices = new[] { 0, pool.Count / 2, pool.Count - 1 }.Distinct();
        foreach (var idx in indices)
        {
            ct.ThrowIfCancellationRequested();
            var candidate = pool[idx];

            // Case A: Local folder / SD card file
            if (string.IsNullOrEmpty(candidate.PortableDeviceId) && File.Exists(candidate.SourcePath))
            {
                try
                {
                    var meta = await _metadataReader.ReadAsync(candidate.SourcePath, candidate.MediaType, ct).ConfigureAwait(false);
                    if (meta.Latitude.HasValue && meta.Longitude.HasValue)
                    {
                        return (meta.Latitude, meta.Longitude);
                    }

                    // Fallback: raw EXIF/TIFF header scan (e.g. HEIC files where standard decoder misses GPS)
                    await using var fs = new FileStream(candidate.SourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, useAsync: true);
                    var buf = new byte[(int)Math.Min(131072, fs.Length)];
                    var read = await fs.ReadAsync(buf, ct).ConfigureAwait(false);
                    if (read > 16)
                    {
                        var (hLat, hLon) = _metadataReader.TryExtractGpsFromHeaderBytes(buf.AsSpan(0, read));
                        if (hLat.HasValue && hLon.HasValue) return (hLat, hLon);
                    }
                }
                catch { }
            }
            // Case B: Portable USB device (iPhone / Android / MTP Camera) -> read leading 128 KB EXIF header!
            else if (!string.IsNullOrEmpty(candidate.PortableDeviceId) && headerLoader is not null)
            {
                try
                {
                    var headerBytes = await headerLoader(candidate, ct).ConfigureAwait(false);
                    if (headerBytes is { Length: > 16 })
                    {
                        var (hLat, hLon) = _metadataReader.TryExtractGpsFromHeaderBytes(headerBytes);
                        if (hLat.HasValue && hLon.HasValue) return (hLat, hLon);
                    }
                }
                catch { }
            }
        }

        return (null, null);
    }

    private static async Task<List<byte[]>> LoadRepresentativeThumbnailsAsync(
        ImportSessionGroup group,
        Func<ImportFileCandidate, CancellationToken, Task<byte[]?>> thumbnailLoader,
        int maxSamples,
        CancellationToken ct)
    {
        var result = new List<byte[]>(maxSamples);
        if (group.Files.Count == 0) return result;

        var step = Math.Max(1, group.Files.Count / maxSamples);
        for (var i = 0; i < group.Files.Count && result.Count < maxSamples; i += step)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var bytes = await thumbnailLoader(group.Files[i], ct).ConfigureAwait(false);
                if (bytes is { Length: > 0 })
                {
                    result.Add(bytes);
                }
            }
            catch { }
        }
        return result;
    }

    private static IReadOnlyList<SuggestionChip> DeduplicateAndRank(List<SuggestionChip> raw, int maxCount)
    {
        return raw
            .Where(c => !string.IsNullOrWhiteSpace(c.Text))
            .GroupBy(c => c.Text.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.Confidence).First())
            .OrderByDescending(x => x.Confidence)
            .Take(maxCount)
            .ToArray();
    }
}
