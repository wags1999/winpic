using WinPic.AI;
using WinPic.AI.Calendar;
using WinPic.AI.Geo;
using WinPic.AI.Ollama;
using WinPic.AI.Onnx;
using WinPic.AI.Signals;
using WinPic.Core.Abstractions;
using WinPic.Core.Models;
using WinPic.Metadata;
using WinPic.Storage;
using Xunit;

namespace WinPic.Core.Tests;

public sealed class SmartImportSuggestionsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteCatalogRepository _repo;

    public SmartImportSuggestionsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "WinPicAI_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _repo = new SqliteCatalogRepository(Path.Combine(_tempDir, "catalog.db"));
    }

    [Fact]
    public void IcsCalendarParser_ParsesUtc_AllDay_EscapedText_LineFolding_AndYearlyRrule()
    {
        var ics = """
            BEGIN:VCALENDAR
            VERSION:2.0
            BEGIN:VEVENT
            UID:evt-soccer-1
            DTSTART:20260615T150000Z
            DTEND:20260615T170000Z
            SUMMARY:Emma's Soccer Tournament\, Fin
             als
            LOCATION:Central Park\, Field 4
            END:VEVENT
            BEGIN:VEVENT
            UID:evt-bday-1
            DTSTART;VALUE=DATE:20200812
            DTEND;VALUE=DATE:20200813
            SUMMARY:Mom's Birthday
            RRULE:FREQ=YEARLY
            END:VEVENT
            END:VCALENDAR
            """;

        var events = IcsCalendarParser.Parse(ics, "Family");

        var soccer = events.FirstOrDefault(e => e.EventUid == "evt-soccer-1");
        Assert.NotNull(soccer);
        Assert.Equal("Emma's Soccer Tournament, Finals", soccer.Summary);
        Assert.Equal("Central Park, Field 4", soccer.Location);
        Assert.False(soccer.IsAllDay);

        // Yearly recurring event should expand into recent/current years as well as original year
        var bdayInstances = events.Where(e => e.Summary == "Mom's Birthday").ToList();
        Assert.True(bdayInstances.Count >= 3, $"Expected yearly RRULE expansion, got {bdayInstances.Count}");
        Assert.All(bdayInstances, b => Assert.True(b.IsAllDay));
    }

    [Fact]
    public async Task ICloudCalendarService_SyncFromLocalIcs_CachesAndQueriesWithOverlapCushion()
    {
        await _repo.InitializeAsync();

        var icsPath = Path.Combine(_tempDir, "family_cal.ics");
        await File.WriteAllTextAsync(icsPath, """
            BEGIN:VCALENDAR
            VERSION:2.0
            BEGIN:VEVENT
            UID:hawaii-luau
            DTSTART:20260704T200000Z
            DTEND:20260704T230000Z
            SUMMARY:Maui Sunset Luau
            LOCATION:Wailea Beach, Maui
            END:VEVENT
            END:VCALENDAR
            """);

        using var calService = new ICloudCalendarService(_repo, _tempDir);
        var (count, msg) = await calService.SyncFromIcsSourceAsync(icsPath);

        Assert.Equal(1, count);
        Assert.Contains("Cached 1", msg);
        Assert.Equal(1, await _repo.GetCalendarEventCountAsync());

        // Photos taken 20 minutes before event start should still match via 45-min cushion
        var photoStart = new DateTimeOffset(2026, 7, 4, 19, 40, 0, TimeSpan.Zero);
        var photoEnd = new DateTimeOffset(2026, 7, 4, 21, 15, 0, TimeSpan.Zero);
        var overlapping = await _repo.QueryOverlappingCalendarEventsAsync(photoStart.UtcTicks, photoEnd.UtcTicks);

        Assert.Single(overlapping);
        Assert.Equal("Maui Sunset Luau", overlapping[0].Summary);
        Assert.Equal("Wailea Beach, Maui", overlapping[0].Location);
    }

    [Fact]
    public void OfflineReverseGeocoder_MatchesMajorCities_AndRejectsMiddleOfOcean()
    {
        var geocoder = new OfflineReverseGeocoder(_tempDir);

        var honolulu = geocoder.FindNearestPlace(21.2793, -157.8292); // Waikiki Beach
        Assert.NotNull(honolulu);
        Assert.Equal("Honolulu", honolulu.City);
        Assert.Equal("HI", honolulu.Region);

        var paris = geocoder.FindNearestPlace(48.8584, 2.2945); // Eiffel Tower
        Assert.NotNull(paris);
        Assert.Equal("Paris", paris.City);

        var ocean = geocoder.FindNearestPlace(0.0, -140.0); // Middle of Pacific
        Assert.Null(ocean);
    }

    [Fact]
    public async Task HistoricalLibrarySignalProvider_And_Orchestrator_FuseCalendarHistoryAndHolidays()
    {
        await _repo.InitializeAsync();

        // Seed previous year's Christmas photos near a location with tags
        var prevDir = Path.Combine(_tempDir, "2025-12-25 Grandma's House");
        Directory.CreateDirectory(prevDir);
        var folder = await _repo.AddOrUpdateWatchedFolderAsync(prevDir);
        var prevDate = new DateTimeOffset(2025, 12, 25, 11, 0, 0, TimeSpan.Zero);

        var stubs = new[]
        {
            new DiscoveredFileStub(folder.FolderId, prevDir, "IMG_1.jpg", ".jpg", MediaType.Photo, 2000, prevDate.Ticks, 1),
            new DiscoveredFileStub(folder.FolderId, prevDir, "IMG_2.jpg", ".jpg", MediaType.Photo, 2000, prevDate.AddMinutes(5).Ticks, 2)
        };
        var inserted = await _repo.BulkUpsertFileStubsAsync(stubs);
        var ids = inserted.Select(i => i.MediaId).ToArray();
        await _repo.AddTagAsync(ids, "People/Family");
        await _repo.AddTagAsync(ids, "Holidays/Christmas");
        await _repo.SetLocationAsync(ids, "Chicago", 41.8781, -87.6298);

        // Seed a calendar event for 2026-12-25
        var groupStart = new DateTimeOffset(2026, 12, 25, 10, 30, 0, TimeSpan.Zero);
        var groupEnd = new DateTimeOffset(2026, 12, 25, 13, 0, 0, TimeSpan.Zero);
        await _repo.UpsertCalendarEventsAsync([
            new CalendarEventItem(
                "xmas-2026",
                "Family",
                "Christmas Morning Brunch",
                "Grandma's House, Chicago",
                groupStart.UtcTicks,
                groupEnd.UtcTicks,
                IsAllDay: false)
        ]);

        // Also test SQLite People embedding storage roundtrip
        var sampleEmbedding = new float[] { 0.1f, 0.2f, 0.3f, 0.9f };
        await _repo.UpsertPersonEmbeddingAsync("Grandma", sampleEmbedding);
        var people = await _repo.GetPeopleEmbeddingsAsync();
        Assert.Single(people);
        Assert.Equal("Grandma", people[0].DisplayName);
        Assert.Equal(sampleEmbedding.Length, people[0].CentroidEmbedding.Length);
        Assert.Equal(0.9f, people[0].CentroidEmbedding[3], precision: 4);

        // Build orchestrator with fresh settings & empty models dir (verifies graceful skip when ONNX/Ollama absent)
        var settings = new JsonSettingsService(Path.Combine(_tempDir, "settings.json"));
        await settings.LoadAsync();
        var modelMgr = new OnnxModelManager(Path.Combine(_tempDir, "Models"));
        var geocoder = new OfflineReverseGeocoder(modelMgr.ModelsDirectory);
        var history = new HistoricalLibrarySignalProvider(_repo);
        using var faceSvc = new OnnxFaceRecognitionService(modelMgr, _repo);
        using var clipSvc = new OnnxClipVisionService(modelMgr);
        using var ollama = new OllamaVisionClient();

        var orchestrator = new ImportSuggestionOrchestrator(
            _repo,
            new FastMetadataReader(),
            settings,
            geocoder,
            history,
            faceSvc,
            clipSvc,
            ollama);

        var candidate = new ImportFileCandidate(
            sourcePath: Path.Combine(_tempDir, "nonexistent_phone_photo.jpg"),
            fileName: "IMG_9001.JPG",
            mediaType: MediaType.Photo,
            fileSize: 3_000_000,
            timestampLocal: groupStart,
            isDuplicate: false);

        var group = new ImportSessionGroup
        {
            SessionIndex = 1,
            StartTimeLocal = groupStart,
            EndTimeLocal = groupEnd,
            SuggestedFolderName = "2026-12-25"
        };
        group.Files.Add(candidate);

        var suggestions = await orchestrator.GenerateSuggestionsAsync(
            group,
            (_, _) => Task.FromResult<byte[]?>(null));

        // Top name suggestion should be the overlapping iCloud/ICS Calendar event!
        Assert.NotEmpty(suggestions.NameSuggestions);
        Assert.Equal("Christmas Morning Brunch", suggestions.NameSuggestions[0].Text);
        Assert.Equal(SuggestionSource.Calendar, suggestions.NameSuggestions[0].Source);

        // Historical same-day folder ("Grandma's House") or Christmas holiday should also appear
        Assert.Contains(suggestions.NameSuggestions, n => n.Text.Contains("Grandma", StringComparison.OrdinalIgnoreCase) || n.Text.Contains("Christmas", StringComparison.OrdinalIgnoreCase));

        // Tags should include Holidays/Christmas and People/Family mined from prior year + holiday detector
        Assert.Contains(suggestions.TagSuggestions, t => t.Text.Equals("Holidays/Christmas", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(suggestions.TagSuggestions, t => t.Text.Equals("People/Family", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PortableDevice_HeaderGpsExtraction_ProducesCityAndPlaceSuggestions()
    {
        await _repo.InitializeAsync();

        // Build a synthetic truncated HEIC-like header containing ISO 6709 / embedded EXIF GPS for San Francisco (+37.7749, -122.4194)
        var reader = new FastMetadataReader();
        var isoHeader = System.Text.Encoding.Latin1.GetBytes("ftypheic....\0\0©xyz+37.7749-122.4194+015.00/mdat...");
        var (lat, lon) = reader.TryExtractGpsFromHeaderBytes(isoHeader);
        Assert.NotNull(lat);
        Assert.NotNull(lon);
        Assert.InRange(lat!.Value, 37.77, 37.78);
        Assert.InRange(lon!.Value, -122.42, -122.41);

        var settings = new JsonSettingsService(Path.Combine(_tempDir, "settings_usb.json"));
        await settings.LoadAsync();
        var modelMgr = new OnnxModelManager(Path.Combine(_tempDir, "Models_usb"));
        var geocoder = new OfflineReverseGeocoder(modelMgr.ModelsDirectory);
        var history = new HistoricalLibrarySignalProvider(_repo);
        using var faceSvc = new OnnxFaceRecognitionService(modelMgr, _repo);
        using var clipSvc = new OnnxClipVisionService(modelMgr);
        using var ollama = new OllamaVisionClient();

        var orchestrator = new ImportSuggestionOrchestrator(
            _repo, reader, settings, geocoder, history, faceSvc, clipSvc, ollama);

        var usbTime = new DateTimeOffset(2026, 8, 10, 14, 0, 0, TimeSpan.Zero);
        var group = new ImportSessionGroup
        {
            SessionIndex = 1,
            StartTimeLocal = usbTime,
            EndTimeLocal = usbTime.AddMinutes(30),
            SuggestedFolderName = "2026-08-10"
        };
        group.Files.Add(new ImportFileCandidate(
            sourcePath: "wpd://iphone-1/o1234",
            fileName: "IMG_4321.HEIC",
            mediaType: MediaType.Photo,
            fileSize: 3_500_000,
            timestampLocal: usbTime,
            isDuplicate: false,
            portableDeviceId: "iphone-1",
            portableObjectId: "o1234"));

        var suggestions = await orchestrator.GenerateSuggestionsAsync(
            group,
            thumbnailLoader: (_, _) => Task.FromResult<byte[]?>(null),
            ct: CancellationToken.None,
            headerLoader: (_, _) => Task.FromResult<byte[]?>(isoHeader));

        Assert.Contains(suggestions.NameSuggestions, n => n.Text == "San Francisco" && n.Source == SuggestionSource.Geolocation);
        Assert.Contains(suggestions.TagSuggestions, t => t.Text == "Places/CA/San Francisco" && t.Source == SuggestionSource.Geolocation);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); } catch { }
    }
}
