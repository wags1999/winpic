using SkiaSharp;
using WinPic.Core.Models;
using WinPic.Core.Services;
using WinPic.Metadata;
using WinPic.Storage;
using Xunit;

namespace WinPic.Core.Tests;

public sealed class Phase2FeaturesTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteCatalogRepository _repo;

    public Phase2FeaturesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "WinPicP2_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _repo = new SqliteCatalogRepository(Path.Combine(_tempDir, "catalog.db"));
    }

    [Fact]
    public async Task HierarchicalTags_AndOrNotLogic_Unrated_DateShift_AndLocationSearch_Work()
    {
        await _repo.InitializeAsync();
        var dir = Path.Combine(_tempDir, "Photos");
        Directory.CreateDirectory(dir);
        var root = await _repo.AddOrUpdateWatchedFolderAsync(dir);

        var t0 = new DateTimeOffset(2026, 5, 10, 10, 0, 0, TimeSpan.Zero);
        var stubs = new[]
        {
            new DiscoveredFileStub(root.FolderId, dir, "A.jpg", ".jpg", MediaType.Photo, 1000, t0.Ticks, 1),
            new DiscoveredFileStub(root.FolderId, dir, "B.jpg", ".jpg", MediaType.Photo, 1000, t0.AddHours(1).Ticks, 2),
            new DiscoveredFileStub(root.FolderId, dir, "C.jpg", ".jpg", MediaType.Photo, 1000, t0.AddHours(2).Ticks, 3)
        };
        var inserted = await _repo.BulkUpsertFileStubsAsync(stubs);
        var idA = inserted[0].MediaId;
        var idB = inserted[1].MediaId;
        var idC = inserted[2].MediaId;

        await _repo.AddTagAsync([idA], "Travel/Hawaii/Maui");
        await _repo.AddTagAsync([idA], "People/Family");
        await _repo.AddTagAsync([idB], "Travel/Hawaii/Kauai");
        await _repo.AddTagAsync([idC], "People/Friends");

        await _repo.SetRatingAsync([idA], 5);

        // 1. Tag hierarchy includes parent nodes with aggregate counts
        var hierarchy = await _repo.GetTagHierarchyAsync();
        var travelNode = hierarchy.FirstOrDefault(n => n.FullPath == "Travel");
        Assert.NotNull(travelNode);
        Assert.Equal(2, travelNode.ItemCount); // A + B

        // 2. Filtering by parent tag "Travel" matches both Maui and Kauai
        var travelHits = await _repo.QueryIndexSlotsAsync(new MediaQuery { RequiredTags = ["Travel"] });
        Assert.Equal(2, travelHits.Length);

        // 3. AND + NOT logic: Travel AND People => only A
        var andHits = await _repo.QueryIndexSlotsAsync(new MediaQuery
        {
            RequiredTags = ["Travel", "People"],
            TagLogic = TagFilterLogic.And
        });
        Assert.Single(andHits);
        Assert.Equal(idA, andHits[0].MediaId);

        // 4. OR + NOT logic: (Travel OR People) NOT Kauai => A and C
        var orNotHits = await _repo.QueryIndexSlotsAsync(new MediaQuery
        {
            RequiredTags = ["Travel", "People"],
            TagLogic = TagFilterLogic.Or,
            ExcludedTags = ["Travel/Hawaii/Kauai"]
        });
        Assert.Equal(2, orNotHits.Length);
        Assert.DoesNotContain(orNotHits, s => s.MediaId == idB);

        // 5. OnlyUnrated => B and C
        var unrated = await _repo.QueryIndexSlotsAsync(new MediaQuery { OnlyUnrated = true });
        Assert.Equal(2, unrated.Length);

        // 6. Batch Date Shift (+3 hours)
        await _repo.AdjustDateTakenAsync([idA, idB], TimeSpan.FromHours(3), null);
        var shiftedA = await _repo.GetMediaByIdAsync(idA);
        Assert.Equal(t0.AddHours(3).UtcTicks, shiftedA!.DateTakenUtcTicks);

        // 7. Location update + FTS5 search
        await _repo.SetLocationAsync([idA], "Honolulu, Hawaii", 21.3069, -157.8583);
        var locHits = await _repo.QueryIndexSlotsAsync(new MediaQuery { SearchText = "Honolulu" });
        Assert.Single(locHits);
        Assert.Equal(idA, locHits[0].MediaId);
    }

    [Fact]
    public async Task XmpSidecar_And_BackgroundMetadataSync_RoundTripCleanly()
    {
        await _repo.InitializeAsync();
        var dir = Path.Combine(_tempDir, "SyncTest");
        Directory.CreateDirectory(dir);

        var rawPath = Path.Combine(dir, "Shot_01.dng");
        await File.WriteAllBytesAsync(rawPath, [0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00]);

        var root = await _repo.AddOrUpdateWatchedFolderAsync(dir);
        var inserted = await _repo.BulkUpsertFileStubsAsync([
            new DiscoveredFileStub(root.FolderId, dir, "Shot_01.dng", ".dng", MediaType.RawPhoto, 8, DateTime.UtcNow.Ticks, 10)
        ]);
        var id = inserted[0].MediaId;

        await _repo.SetRatingAsync([id], 4);
        await _repo.SetCaptionAsync(id, "Alpine ridge at dawn");
        await _repo.AddTagAsync([id], "Nature/Mountains/Alps");

        var settings = new JsonSettingsService(Path.Combine(_tempDir, "settings.json"));
        await settings.SaveAsync(new AppSettings { MetadataWritePolicy = MetadataWritePolicy.SidecarOnly });

        var writer = new SafeMetadataWriter();
        using var sync = new BackgroundMetadataSyncService(_repo, writer, settings);
        await sync.SyncNowAsync();

        Assert.Equal(0, await _repo.GetDirtyMetadataCountAsync());

        var sidecarPath = XmpSidecarCodec.GetSidecarPath(rawPath);
        Assert.True(File.Exists(sidecarPath));

        // Verify FastMetadataReader merges the .xmp sidecar cleanly
        var reader = new FastMetadataReader();
        var readBack = await reader.ReadAsync(rawPath, MediaType.RawPhoto);
        Assert.Equal((byte)4, readBack.Rating);
        Assert.Equal("Alpine ridge at dawn", readBack.Caption);
        Assert.Contains("Nature/Mountains/Alps", readBack.Tags);
    }

    [Fact]
    public async Task BatchRenameService_RenamesFilesSidecarsAndPreservesCatalogMetadata()
    {
        await _repo.InitializeAsync();
        var dir = Path.Combine(_tempDir, "RenameTest");
        Directory.CreateDirectory(dir);

        var f1 = Path.Combine(dir, "DSC001.jpg");
        var f2 = Path.Combine(dir, "DSC002.jpg");
        CreateTinyJpeg(f1);
        CreateTinyJpeg(f2);
        await File.WriteAllTextAsync(Path.ChangeExtension(f1, ".xmp"), "<xmp/>");

        var root = await _repo.AddOrUpdateWatchedFolderAsync(dir);
        var dt = new DateTimeOffset(2026, 8, 1, 14, 30, 0, TimeSpan.Zero);
        var inserted = await _repo.BulkUpsertFileStubsAsync([
            new DiscoveredFileStub(root.FolderId, dir, "DSC001.jpg", ".jpg", MediaType.Photo, new FileInfo(f1).Length, dt.Ticks, 11),
            new DiscoveredFileStub(root.FolderId, dir, "DSC002.jpg", ".jpg", MediaType.Photo, new FileInfo(f2).Length, dt.AddMinutes(5).Ticks, 12)
        ]);
        await _repo.SetRatingAsync([inserted[0].MediaId], 5);
        await _repo.AddTagAsync([inserted[0].MediaId], "Trips/Italy");

        var items = (await _repo.GetMediaBatchByIdsAsync(inserted.Select(x => x.MediaId).ToArray())).Values.OrderBy(i => i.FileName).ToList();
        var renameSvc = new BatchRenameService(_repo);
        var plan = renameSvc.BuildPreview(items, "{Date:yyyy-MM-dd}_{Event}_{Seq:000}", "Rome", startNumber: 1);

        Assert.Equal(2, plan.Count);
        Assert.All(plan, p => Assert.False(p.HasConflict));
        Assert.EndsWith("_Rome_001.jpg", plan[0].NewName);

        var res = await renameSvc.ExecuteRenameAsync(plan);
        Assert.Equal(2, res.RenamedCount);
        Assert.Equal(0, res.ErrorCount);
        Assert.True(File.Exists(plan[0].NewPath));
        Assert.True(File.Exists(Path.ChangeExtension(plan[0].NewPath, ".xmp")));

        var reloaded = await _repo.GetMediaByIdAsync(inserted[0].MediaId);
        Assert.Equal(plan[0].NewName, reloaded!.FileName);
        Assert.Equal((byte)5, reloaded.Rating);
        Assert.Contains("Trips/Italy", reloaded.Tags);
    }

    [Fact]
    public async Task MediaImportService_GroupsTimeGapSessions_SkipsDuplicates_AndAppliesTags()
    {
        await _repo.InitializeAsync();
        var sdCard = Path.Combine(_tempDir, "SDCard");
        var destRoot = Path.Combine(_tempDir, "Pictures");
        Directory.CreateDirectory(sdCard);
        Directory.CreateDirectory(destRoot);

        var p1 = Path.Combine(sdCard, "IMG_100.jpg");
        var p2 = Path.Combine(sdCard, "IMG_101.jpg");
        var p3 = Path.Combine(sdCard, "IMG_200.jpg");
        CreateTinyJpeg(p1);
        CreateTinyJpeg(p2);
        CreateTinyJpeg(p3);

        var tBase = new DateTime(2026, 6, 1, 9, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(p1, tBase);
        File.SetLastWriteTimeUtc(p2, tBase.AddMinutes(15));   // Same session
        File.SetLastWriteTimeUtc(p3, tBase.AddHours(6));      // New session (> 2h gap)

        var reader = new FastMetadataReader();
        var indexer = new LibraryIndexer(_repo, reader);
        var importSvc = new MediaImportService(_repo, reader, indexer);

        var sessions = await importSvc.DiscoverSessionsAsync(sdCard, sessionGapHours: 2);
        Assert.Equal(2, sessions.Count);
        Assert.Equal(2, sessions[0].Files.Count);
        Assert.Single(sessions[1].Files);

        var result = await importSvc.ExecuteImportAsync(sessions, new ImportOptions
        {
            SourceFolder = sdCard,
            DestinationRoot = destRoot,
            SkipDuplicates = true,
            UseRenamePattern = true,
            RenamePattern = "{Event}_{Seq:000}",
            InitialTags = ["Imports/SD2026"]
        });

        Assert.Equal(3, result.ImportedCount);
        Assert.Equal(0, result.ErrorCount);
        Assert.Equal(2, result.CreatedFolders.Count);

        var tagged = await _repo.QueryIndexSlotsAsync(new MediaQuery { RequiredTags = ["Imports/SD2026"] });
        Assert.Equal(3, tagged.Length);
    }

    [Fact]
    public void PortableDeviceService_EnumeratesConnectedMtpDevicesWithoutThrowing()
    {
        var svc = new PortableDeviceService();
        var devices = svc.GetConnectedDevices();
        Assert.NotNull(devices);
    }

    [Fact]
    public async Task ImportGrouping_DynamicSlider_SplitMerge_PerGroupNamesTags_AndIndividualSelection_Work()
    {
        await _repo.InitializeAsync();
        var srcDir = Path.Combine(_tempDir, "PhoneSim");
        var destRoot = Path.Combine(_tempDir, "DestPictures");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(destRoot);

        var t0 = new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);
        var files = new List<ImportFileCandidate>();
        for (var i = 0; i < 4; i++)
        {
            var p = Path.Combine(srcDir, $"IMG_{i:D4}.jpg");
            CreateTinyJpeg(p);
            var ts = i < 2 ? t0.AddMinutes(i * 10) : t0.AddMinutes(40 + i * 5); // 30-min gap between item 1 and item 2
            files.Add(new ImportFileCandidate(p, Path.GetFileName(p), MediaType.Photo, new FileInfo(p).Length, ts, isDuplicate: false));
        }

        // 1. Dynamic time-gap grouping: 2h gap -> 1 group; 15m gap -> 2 groups
        var oneGroup = MediaImportService.GroupCandidatesByGap(files, TimeSpan.FromHours(2), newestFirst: false);
        Assert.Single(oneGroup);

        var twoGroups = MediaImportService.GroupCandidatesByGap(files, TimeSpan.FromMinutes(15), newestFirst: false);
        Assert.Equal(2, twoGroups.Count);

        // 2. Arbitrary split between photos & merge back
        Assert.True(MediaImportService.SplitGroupAt(oneGroup, 0, splitBeforeItemIndex: 2));
        Assert.Equal(2, oneGroup.Count);
        Assert.Equal(2, oneGroup[0].Files.Count);
        Assert.Equal(2, oneGroup[1].Files.Count);

        // Uncheck one individual photo in Group 0
        oneGroup[0].Files[1].IsSelected = false;
        oneGroup[0].CustomName = "Himalayas";
        oneGroup[0].TagsText = "Travel/Asia, Snow";
        oneGroup[1].CustomName = "Camp";
        oneGroup[1].TagsText = "Camping";

        Assert.Equal(@"2026-12-26 Himalayas\Himalayas 001.jpg",
            MediaImportService.FormatExamplePreview(ImportFolderNamePattern.DateTakenPlusName, ImportFileNamePattern.Name));

        var reader = new FastMetadataReader();
        var indexer = new LibraryIndexer(_repo, reader);
        var importSvc = new MediaImportService(_repo, reader, indexer);

        var res = await importSvc.ExecuteImportAsync(oneGroup, new ImportOptions
        {
            SourceFolder = srcDir,
            DestinationRoot = destRoot,
            FolderNamePattern = ImportFolderNamePattern.DateTakenPlusName,
            FileNamePattern = ImportFileNamePattern.Name,
            AutoRotatePhotos = true
        });

        // Only 3 selected (item 1 was unchecked)
        Assert.Equal(3, res.ImportedCount);
        Assert.Equal(2, res.CreatedFolders.Count);
        Assert.True(Directory.Exists(Path.Combine(destRoot, "2026-12-26 Himalayas")));
        Assert.True(File.Exists(Path.Combine(destRoot, "2026-12-26 Himalayas", "Himalayas 001.jpg")));
        Assert.True(Directory.Exists(Path.Combine(destRoot, "2026-12-26 Camp")));

        var asiaHits = await _repo.QueryIndexSlotsAsync(new MediaQuery { RequiredTags = ["Travel/Asia"] });
        Assert.Single(asiaHits);

        var campHits = await _repo.QueryIndexSlotsAsync(new MediaQuery { RequiredTags = ["Camping"] });
        Assert.Equal(2, campHits.Length);

        // 3. Merge back
        Assert.True(MediaImportService.MergeWithPreviousGroup(oneGroup, 1));
        Assert.Single(oneGroup);
        Assert.Equal(4, oneGroup[0].Files.Count);
    }

    [Fact]
    public void TagSuggestionHelper_RanksPrefixMatchesAndSupportsCommaSeparatedMultiTagAutocomplete()
    {
        var tags = new List<TagNode>
        {
            new() { Name = "Hawaii", FullPath = "Travel/Hawaii", ItemCount = 42 },
            new() { Name = "Maui", FullPath = "Travel/Hawaii/Maui", ItemCount = 15 },
            new() { Name = "Hiking", FullPath = "Outdoor/Hiking", ItemCount = 20 },
            new() { Name = "Family", FullPath = "People/Family", ItemCount = 80 }
        };

        // Single-tag inspector mode: leaf prefix match ranks first, excludes already applied tags
        var single = TagSuggestionHelper.GetSuggestions("haw", tags, alreadyAppliedTags: ["Travel/Hawaii/Maui"], commaSeparated: false);
        Assert.Single(single);
        Assert.Equal("Travel/Hawaii", single[0]);

        // Comma-separated import mode: matches active fragment after last comma & excludes earlier tags
        var multi = TagSuggestionHelper.GetSuggestions("Travel/Hawaii, fa", tags, commaSeparated: true);
        Assert.Single(multi);
        Assert.Equal("People/Family", multi[0]);

        var completed = TagSuggestionHelper.ApplyCommaSeparatedSuggestion("Travel/Hawaii, fa", "People/Family");
        Assert.Equal("Travel/Hawaii, People/Family, ", completed);
    }

    [Fact]
    public async Task GalleryGroupBy_SupportsWpgGroupingModes_AndSortOrder()
    {
        await _repo.InitializeAsync();
        var dirA = Path.Combine(_tempDir, "BeachTrip");
        var dirB = Path.Combine(_tempDir, "HomeVideos");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        var folderA = await _repo.AddOrUpdateWatchedFolderAsync(dirA);
        var folderB = await _repo.AddOrUpdateWatchedFolderAsync(dirB);

        var may2026 = new DateTimeOffset(2026, 5, 14, 15, 0, 0, TimeSpan.Zero);
        var apr2026 = new DateTimeOffset(2026, 4, 2, 9, 0, 0, TimeSpan.Zero);
        var stubs = new[]
        {
            new DiscoveredFileStub(folderA.FolderId, dirA, "IMG_1.jpg", ".jpg", MediaType.Photo, 2_500_000, may2026.Ticks, 1),
            new DiscoveredFileStub(folderA.FolderId, dirA, "IMG_2.heic", ".heic", MediaType.Photo, 6_000_000, apr2026.Ticks, 2),
            new DiscoveredFileStub(folderB.FolderId, dirB, "VID_1.mp4", ".mp4", MediaType.Video, 30_000_000, apr2026.AddHours(2).Ticks, 3)
        };
        var inserted = await _repo.BulkUpsertFileStubsAsync(stubs);
        var id1 = inserted[0].MediaId;
        var id2 = inserted[1].MediaId;
        var id3 = inserted[2].MediaId;

        await _repo.BulkUpdateMetadataAsync([
            (id1, new ExtractedMetadata { DateTakenUtcTicks = may2026.Ticks, Width = 4000, Height = 3000, CameraMakeModel = "Apple iPhone 16 Pro" }),
            (id2, new ExtractedMetadata { DateTakenUtcTicks = apr2026.Ticks, Width = 3000, Height = 4000, CameraMakeModel = "Canon EOS R5" }),
            (id3, new ExtractedMetadata { DateTakenUtcTicks = apr2026.AddHours(2).Ticks, Width = 1920, Height = 1080 })
        ]);

        await _repo.SetRatingAsync([id1], 5);
        await _repo.AddTagAsync([id1], "Travel/Beach");
        await _repo.AddTagAsync([id1, id2], "People/Emma");
        await _repo.SetLocationAsync([id1], "Maui, HI", 20.7984, -156.3319);

        var q = new MediaQuery();

        // MonthTaken descending -> May 2026 (1), April 2026 (2)
        var byMonthDesc = await _repo.QueryGroupedSlotsAsync(q, MediaGroupBy.MonthTaken, SortDirection.Descending);
        Assert.Equal(2, byMonthDesc.Count);
        Assert.Equal("2026-05", byMonthDesc[0].Key);
        Assert.Equal(1, byMonthDesc[0].Count);
        Assert.Equal("2026-04", byMonthDesc[1].Key);
        Assert.Equal(2, byMonthDesc[1].Count);

        // MonthTaken ascending -> April 2026 first
        var byMonthAsc = await _repo.QueryGroupedSlotsAsync(q, MediaGroupBy.MonthTaken, SortDirection.Ascending);
        Assert.Equal("2026-04", byMonthAsc[0].Key);

        // Orientation -> Landscape (id1, id3) & Portrait (id2)
        var byOrient = await _repo.QueryGroupedSlotsAsync(q, MediaGroupBy.Orientation, SortDirection.Descending);
        Assert.Equal(2, byOrient.Count);
        Assert.Contains(byOrient, g => g.Title == "Landscape" && g.Count == 2);
        Assert.Contains(byOrient, g => g.Title == "Portrait" && g.Count == 1);

        // FileSize -> Huge (30 MB), Large (6 MB), Medium (2.5 MB)
        var bySize = await _repo.QueryGroupedSlotsAsync(q, MediaGroupBy.FileSize, SortDirection.Descending);
        Assert.Equal(3, bySize.Count);
        Assert.StartsWith("Huge", bySize[0].Title);

        // Folder -> BeachTrip (2), HomeVideos (1)
        var byFolder = await _repo.QueryGroupedSlotsAsync(q, MediaGroupBy.Folder, SortDirection.Ascending);
        Assert.Equal(2, byFolder.Count);
        Assert.Equal("BeachTrip", byFolder[0].Title);
        Assert.Equal(2, byFolder[0].Count);

        // Camera -> Apple iPhone 16 Pro, Canon EOS R5, Unknown Camera
        var byCam = await _repo.QueryGroupedSlotsAsync(q, MediaGroupBy.Camera, SortDirection.Descending);
        Assert.Equal(3, byCam.Count);
        Assert.Contains(byCam, g => g.Title == "Apple iPhone 16 Pro");
        Assert.Contains(byCam, g => g.Title == "Unknown Camera");

        // People -> Emma (2), No People Tagged (1)
        var byPeople = await _repo.QueryGroupedSlotsAsync(q, MediaGroupBy.People, SortDirection.Descending);
        Assert.Equal(2, byPeople.Count);
        Assert.Contains(byPeople, g => g.Title == "Emma" && g.Count == 2);
        Assert.Contains(byPeople, g => g.Title == "No People Tagged" && g.Count == 1);

        // Geotag -> Maui, HI (1), No Geotag (2)
        var byGeo = await _repo.QueryGroupedSlotsAsync(q, MediaGroupBy.Geotag, SortDirection.Descending);
        Assert.Equal(2, byGeo.Count);
        Assert.Contains(byGeo, g => g.Title == "Maui, HI" && g.Count == 1);

        // Settings persistence for GalleryViewMode & GalleryGroupBy
        var settingsPath = Path.Combine(_tempDir, "view_settings.json");
        var settingsSvc = new JsonSettingsService(settingsPath);
        await settingsSvc.SaveAsync(new AppSettings
        {
            GalleryGroupBy = MediaGroupBy.MonthTaken,
            GalleryGroupDirection = SortDirection.Ascending,
            GalleryViewMode = GalleryViewMode.Details,
            IsInspectorVisible = false
        });
        var reloaded = new JsonSettingsService(settingsPath);
        await reloaded.LoadAsync();
        Assert.Equal(MediaGroupBy.MonthTaken, reloaded.Current.GalleryGroupBy);
        Assert.Equal(SortDirection.Ascending, reloaded.Current.GalleryGroupDirection);
        Assert.Equal(GalleryViewMode.Details, reloaded.Current.GalleryViewMode);
        Assert.False(reloaded.Current.IsInspectorVisible);
    }

    [Fact]
    public async Task MediaFileOperations_DuplicateAndConvertFormats_PreserveOriginalsAndProduceValidOutputs()
    {
        var dir = Path.Combine(_tempDir, "Ops");
        Directory.CreateDirectory(dir);

        // Create a real PNG source photo + companion .xmp sidecar
        var pngPath = Path.Combine(dir, "Sunset.png");
        using (var bmp = new SKBitmap(96, 64, SKColorType.Bgra8888, SKAlphaType.Premul))
        {
            using (var canvas = new SKCanvas(bmp)) canvas.Clear(SKColors.Coral);
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            await using var fs = File.OpenWrite(pngPath);
            data.SaveTo(fs);
        }
        await File.WriteAllTextAsync(pngPath + ".xmp", "<x:xmpmeta/>");

        var ops = new WinPic.Imaging.WindowsMediaFileOperationsService(new WinPic.Imaging.WicSkiaImageDecoder());

        // 1. Duplicate twice -> "Sunset - Copy.png" and "Sunset - Copy (2).png" + .xmp sidecars
        var (dup1, dupErr1) = await ops.DuplicateFileAsync(pngPath);
        Assert.Null(dupErr1);
        Assert.NotNull(dup1);
        Assert.Equal("Sunset - Copy.png", Path.GetFileName(dup1));
        Assert.True(File.Exists(dup1));
        Assert.True(File.Exists(dup1 + ".xmp"));

        var (dup2, dupErr2) = await ops.DuplicateFileAsync(pngPath);
        Assert.Null(dupErr2);
        Assert.Equal("Sunset - Copy (2).png", Path.GetFileName(dup2));

        // 2. Convert non-JPEG PNG -> JPEG (.jpg), keeping original untouched
        var (jpg1, jpgErr1) = await ops.ConvertFileAsync(pngPath, MediaType.Photo, MediaConvertFormat.Jpeg);
        Assert.Null(jpgErr1);
        Assert.NotNull(jpg1);
        Assert.Equal("Sunset.jpg", Path.GetFileName(jpg1));
        Assert.True(File.Exists(pngPath));
        Assert.True(File.Exists(jpg1));
        using (var decodedJpg = SKBitmap.Decode(jpg1))
        {
            Assert.NotNull(decodedJpg);
            Assert.Equal(96, decodedJpg.Width);
            Assert.Equal(64, decodedJpg.Height);
        }

        // Converting again must not overwrite Sunset.jpg -> creates Sunset (2).jpg
        var (jpg2, jpgErr2) = await ops.ConvertFileAsync(pngPath, MediaType.Photo, MediaConvertFormat.Jpeg);
        Assert.Null(jpgErr2);
        Assert.Equal("Sunset (2).jpg", Path.GetFileName(jpg2));

        // 3. Additional conversions: WebP, TIFF, BMP, and JPEG -> PNG
        var (webpPath, webpErr) = await ops.ConvertFileAsync(pngPath, MediaType.Photo, MediaConvertFormat.Webp);
        Assert.Null(webpErr);
        Assert.Equal("Sunset.webp", Path.GetFileName(webpPath));
        Assert.NotNull(SKBitmap.Decode(webpPath!));

        var (tiffPath, tiffErr) = await ops.ConvertFileAsync(pngPath, MediaType.Photo, MediaConvertFormat.Tiff);
        Assert.Null(tiffErr);
        Assert.Equal("Sunset.tiff", Path.GetFileName(tiffPath));
        Assert.True(new FileInfo(tiffPath!).Length > 0);

        var (bmpPath, bmpErr) = await ops.ConvertFileAsync(pngPath, MediaType.Photo, MediaConvertFormat.Bmp);
        Assert.Null(bmpErr);
        Assert.Equal("Sunset.bmp", Path.GetFileName(bmpPath));
        Assert.NotNull(SKBitmap.Decode(bmpPath!));

        var (backToPng, pngErr) = await ops.ConvertFileAsync(jpg1, MediaType.Photo, MediaConvertFormat.Png);
        Assert.Null(pngErr);
        Assert.Equal("Sunset (2).png", Path.GetFileName(backToPng)); // Sunset.png already exists!
        Assert.NotNull(SKBitmap.Decode(backToPng!));
    }

    [Fact]
    public void GalleryRowBuilder_BuildsExactRows_HandlesCollapsedGroups_AndBinarySearchesScrollOffsets()
    {
        var g1Slots = Enumerable.Range(1, 7).Select(i => new MediaIndexSlot(i, 1, DateTimeOffset.UtcNow.Ticks, 0, 1333, MediaType.Photo, 0, MediaFlag.None, false, false)).ToArray();
        var g2Slots = Enumerable.Range(8, 12).Select(i => new MediaIndexSlot(i, 1, DateTimeOffset.UtcNow.Ticks, 0, 1333, MediaType.Photo, 0, MediaFlag.None, false, false)).ToArray();
        var g3Slots = Enumerable.Range(20, 3).Select(i => new MediaIndexSlot(i, 1, DateTimeOffset.UtcNow.Ticks, 0, 1333, MediaType.Photo, 0, MediaFlag.None, false, false)).ToArray();

        var groups = new List<MediaGroupBucket>
        {
            new() { Key = "2026-05", Title = "May 2026", Slots = g1Slots, IsExpanded = true },
            new() { Key = "2026-04", Title = "April 2026", Slots = g2Slots, IsExpanded = false }, // collapsed!
            new() { Key = "2026-03", Title = "March 2026", Slots = g3Slots, IsExpanded = true }
        };

        // 4 columns: g1 -> 1 header + 2 strips (4+3), g2 collapsed -> 1 header + 0 strips, g3 -> 1 header + 1 strip (3) = 6 rows
        var rows = GalleryRowBuilder.BuildRows(isGrouped: true, groups, ReadOnlySpan<MediaIndexSlot>.Empty, columnCount: 4, tileHeight: 180);
        Assert.Equal(6, rows.Count);
        Assert.Equal(GalleryRowKind.GroupHeader, rows[0].Kind);
        Assert.Equal("May 2026", rows[0].Group!.Title);
        Assert.Equal(4, rows[1].SlotCount);
        Assert.Equal(3, rows[2].SlotCount);
        Assert.Equal(GalleryRowKind.GroupHeader, rows[3].Kind);
        Assert.Equal("April 2026", rows[3].Group!.Title);
        Assert.Equal(GalleryRowKind.GroupHeader, rows[4].Kind);
        Assert.Equal("March 2026", rows[4].Group!.Title);
        Assert.Equal(3, rows[5].SlotCount);

        // Verify strictly monotonic TopY and exact O(log N) FindRowIndexAtOffset
        for (var i = 1; i < rows.Count; i++)
        {
            Assert.True(rows[i].TopY > rows[i - 1].TopY);
        }

        Assert.Equal(0, GalleryRowBuilder.FindRowIndexAtOffset(rows, 0));
        Assert.Equal(5, GalleryRowBuilder.FindRowIndexAtOffset(rows, rows[5].TopY + 10));
        Assert.Equal("March 2026", rows[GalleryRowBuilder.FindRowIndexAtOffset(rows, rows[4].TopY)].Group!.Title);
    }

    private static void CreateTinyJpeg(string path)
    {
        using var bmp = new SKBitmap(64, 48, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var c = new SKCanvas(bmp)) c.Clear(SKColors.CornflowerBlue);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Jpeg, 80);
        using var fs = File.OpenWrite(path);
        data.SaveTo(fs);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tempDir, true); } catch { }
    }
}
