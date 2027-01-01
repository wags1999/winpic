using SkiaSharp;
using WinPic.AI.Onnx;
using WinPic.Core.Models;
using WinPic.Imaging;
using WinPic.Metadata;
using WinPic.Storage;
using Xunit;

namespace WinPic.Core.Tests;

public sealed class Phase4Tests
{
    private static void WritePatternPng(string path, int width, int height, Action<SKCanvas> draw)
    {
        using var bmp = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bmp))
        {
            draw(canvas);
        }
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(path);
        data.SaveTo(fs);
    }

    private static float[] MakeUnitVec(int dim, int hotIndex, float noise = 0f)
    {
        var v = new float[dim];
        v[hotIndex] = 1.0f;
        if (noise != 0f && hotIndex + 1 < dim) v[hotIndex + 1] = noise;
        double sumSq = 0;
        for (var i = 0; i < dim; i++) sumSq += v[i] * v[i];
        var norm = (float)Math.Sqrt(sumSq);
        for (var i = 0; i < dim; i++) v[i] /= norm;
        return v;
    }

    [Fact]
    public async Task SqliteCatalog_FaceRegionsPeopleCentroidsRenameAndMerge_WorkEndToEnd()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WinPic_Phase4_People_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "catalog.db");
            var repo = new SqliteCatalogRepository(dbPath);
            await repo.InitializeAsync();

            var folder = await repo.AddOrUpdateWatchedFolderAsync(tempDir);
            var inserted = await repo.BulkUpsertFileStubsAsync(new[]
            {
                new DiscoveredFileStub(folder.FolderId, tempDir, "p1.jpg", ".jpg", MediaType.Photo, 512, DateTime.UtcNow.Ticks, 0),
                new DiscoveredFileStub(folder.FolderId, tempDir, "p2.jpg", ".jpg", MediaType.Photo, 512, DateTime.UtcNow.Ticks, 0)
            });
            var m1 = inserted[0].MediaId;
            var m2 = inserted[1].MediaId;

            await repo.SaveDetectedFacesForMediaAsync(m1, new[]
            {
                new FaceRegionItem { MediaId = m1, RectX = 0.2f, RectY = 0.2f, RectW = 0.2f, RectH = 0.25f, Confidence = 0.95f, Embedding = MakeUnitVec(16, 1) }
            });
            await repo.SaveDetectedFacesForMediaAsync(m2, new[]
            {
                new FaceRegionItem { MediaId = m2, RectX = 0.3f, RectY = 0.2f, RectW = 0.2f, RectH = 0.25f, Confidence = 0.92f, Embedding = MakeUnitVec(16, 1, 0.05f) }
            });

            var faces1 = await repo.GetFaceRegionsForMediaAsync(m1);
            var faces2 = await repo.GetFaceRegionsForMediaAsync(m2);
            Assert.Single(faces1);
            Assert.Single(faces2);

            // Confirm face 1 as "Alice" and face 2 as "Alicia"
            await repo.AssignFacesToPersonAsync(new[] { faces1[0].FaceId }, "Alice");
            await repo.AssignFacesToPersonAsync(new[] { faces2[0].FaceId }, "Alicia");

            var summaries = await repo.GetPeopleSummariesAsync();
            Assert.Equal(2, summaries.Count);

            var alice = summaries.Single(p => p.DisplayName == "Alice");
            var alicia = summaries.Single(p => p.DisplayName == "Alicia");
            Assert.Equal(1, alice.ConfirmedCount);

            // Rename Alicia -> Ali, then Merge Ali into Alice
            await repo.RenamePersonAsync(alicia.PersonId, "Ali");
            await repo.MergePeopleAsync(alicia.PersonId, alice.PersonId);

            var afterMerge = await repo.GetPeopleSummariesAsync();
            Assert.Single(afterMerge);
            Assert.Equal("Alice", afterMerge[0].DisplayName);
            Assert.Equal(2, afterMerge[0].ConfirmedCount);

            // Verify People/Alice tag mirrored on media items and centroid embedding updated
            var m2Item = await repo.GetMediaByIdAsync(m2);
            Assert.NotNull(m2Item);
            Assert.Contains("People/Alice", m2Item!.Tags);

            var peopleEmbeddings = await repo.GetPeopleEmbeddingsAsync();
            Assert.Single(peopleEmbeddings);
            Assert.Equal(16, peopleEmbeddings[0].CentroidEmbedding.Length);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PeopleTaggingService_ClusterFacesByEmbedding_GroupsSimilarFacesAndMatchesKnownPerson()
    {
        var known = new[]
        {
            new PersonEmbeddingRecord(1, "Bob", MakeUnitVec(16, 4))
        };

        var unconfirmed = new[]
        {
            new FaceRegionItem { FaceId = 1, Confidence = 0.95f, Embedding = MakeUnitVec(16, 4, 0.02f) },
            new FaceRegionItem { FaceId = 2, Confidence = 0.91f, Embedding = MakeUnitVec(16, 4, 0.06f) },
            new FaceRegionItem { FaceId = 3, Confidence = 0.88f, Embedding = MakeUnitVec(16, 4, -0.04f) },
            new FaceRegionItem { FaceId = 4, Confidence = 0.90f, Embedding = MakeUnitVec(16, 10, 0.01f) },
            new FaceRegionItem { FaceId = 5, Confidence = 0.86f, Embedding = MakeUnitVec(16, 10, 0.04f) },
            new FaceRegionItem { FaceId = 6, Confidence = 0.84f, Embedding = MakeUnitVec(16, 10, -0.02f) },
            new FaceRegionItem { FaceId = 7, Confidence = 0.82f, Embedding = MakeUnitVec(16, 10, 0.03f) }
        };

        var clusters = PeopleTaggingService.ClusterFacesByEmbedding(unconfirmed, known, similarityThreshold: 0.55f);
        Assert.Equal(2, clusters.Count);
        // Suggested match (Bob, 3 faces) must sort ahead of larger unknown cluster (4 faces)
        Assert.Equal(3, clusters[0].Count);
        Assert.Equal("Bob", clusters[0].SuggestedPersonName);
        Assert.Equal(3, clusters[0].SampleFaces.Count);
        Assert.Equal(4, clusters[1].Count);
        Assert.Null(clusters[1].SuggestedPersonName);
        Assert.Equal(4, clusters[1].SampleFaces.Count);
    }

    [Fact]
    public void PeopleTaggingService_ClusterFacesByEmbedding_GroupsPreMatchedSuggestionsIntoSingleClusterWithSamples()
    {
        var known = new[]
        {
            new PersonEmbeddingRecord(7, "Andrew", MakeUnitVec(16, 2))
        };

        // Simulate 25 pre-matched unconfirmed suggestions for Andrew + 2 unknown faces
        var unconfirmed = new List<FaceRegionItem>();
        for (var i = 1; i <= 25; i++)
        {
            unconfirmed.Add(new FaceRegionItem
            {
                FaceId = i,
                MediaId = i * 10,
                PersonId = 7,
                PersonName = "Andrew",
                IsConfirmed = false,
                Confidence = 0.60f + (i * 0.015f),
                MediaFilePath = $@"C:\Photos\img_{i:D3}.jpg",
                Embedding = MakeUnitVec(16, 2, (i - 12) * 0.01f)
            });
        }
        // Also add 3 unknown (PersonId == null) faces whose embeddings match Andrew — they must merge into Andrew's SINGLE cluster!
        unconfirmed.Add(new FaceRegionItem { FaceId = 90, MediaId = 900, Confidence = 0.88f, MediaFilePath = @"C:\Photos\unk_a1.jpg", Embedding = MakeUnitVec(16, 2, 0.05f) });
        unconfirmed.Add(new FaceRegionItem { FaceId = 91, MediaId = 910, Confidence = 0.86f, MediaFilePath = @"C:\Photos\unk_a2.jpg", Embedding = MakeUnitVec(16, 2, -0.05f) });
        unconfirmed.Add(new FaceRegionItem { FaceId = 92, MediaId = 920, Confidence = 0.84f, MediaFilePath = @"C:\Photos\unk_a3.jpg", Embedding = MakeUnitVec(16, 2, 0.08f) });

        unconfirmed.Add(new FaceRegionItem { FaceId = 101, MediaId = 1010, Confidence = 0.92f, Embedding = MakeUnitVec(16, 12, 0.01f) });
        unconfirmed.Add(new FaceRegionItem { FaceId = 102, MediaId = 1020, Confidence = 0.89f, Embedding = MakeUnitVec(16, 12, 0.03f) });

        var clusters = PeopleTaggingService.ClusterFacesByEmbedding(unconfirmed, known, similarityThreshold: 0.55f);
        Assert.Equal(2, clusters.Count);
        Assert.Equal("Andrew", clusters[0].SuggestedPersonName); // Suggested clusters always sort before unsuggested ones
        Assert.Null(clusters[1].SuggestedPersonName);

        var andrewCluster = clusters[0];
        Assert.Equal(28, andrewCluster.Count);
        Assert.Equal(28, andrewCluster.Faces.Count);
        Assert.Equal(20, andrewCluster.SampleFaces.Count);

        var unknownCluster = clusters[1];
        Assert.Equal(2, unknownCluster.Count);
        Assert.Equal(2, unknownCluster.SampleFaces.Count);
    }

    [Fact]
    public async Task SqliteCatalog_UnconfirmedSuggestionsForPerson_FetchAndClear_WorkEndToEnd()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WinPic_Phase4_Suggestions_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "catalog.db");
            var repo = new SqliteCatalogRepository(dbPath);
            await repo.InitializeAsync();

            var folder = await repo.AddOrUpdateWatchedFolderAsync(tempDir);
            var inserted = await repo.BulkUpsertFileStubsAsync(new[]
            {
                new DiscoveredFileStub(folder.FolderId, tempDir, "s1.jpg", ".jpg", MediaType.Photo, 512, DateTime.UtcNow.Ticks, 0),
                new DiscoveredFileStub(folder.FolderId, tempDir, "s2.jpg", ".jpg", MediaType.Photo, 512, DateTime.UtcNow.Ticks, 0),
                new DiscoveredFileStub(folder.FolderId, tempDir, "s3.jpg", ".jpg", MediaType.Photo, 512, DateTime.UtcNow.Ticks, 0)
            });

            // Save face 1 and confirm it as "Andrew" so PersonId exists
            await repo.SaveDetectedFacesForMediaAsync(inserted[0].MediaId, new[]
            {
                new FaceRegionItem { MediaId = inserted[0].MediaId, RectX = 0.2f, RectY = 0.2f, RectW = 0.2f, RectH = 0.25f, Confidence = 0.98f, Embedding = MakeUnitVec(16, 3) }
            });
            var f1 = (await repo.GetFaceRegionsForMediaAsync(inserted[0].MediaId))[0];
            await repo.AssignFacesToPersonAsync(new[] { f1.FaceId }, "Andrew");
            var person = (await repo.GetPeopleSummariesAsync()).Single(p => p.DisplayName == "Andrew");

            // Save 2 unconfirmed suggested faces pointing to Andrew
            await repo.SaveDetectedFacesForMediaAsync(inserted[1].MediaId, new[]
            {
                new FaceRegionItem { MediaId = inserted[1].MediaId, PersonId = person.PersonId, IsConfirmed = false, RectX = 0.2f, RectY = 0.2f, RectW = 0.2f, RectH = 0.25f, Confidence = 0.91f, Embedding = MakeUnitVec(16, 3, 0.02f) }
            });
            await repo.SaveDetectedFacesForMediaAsync(inserted[2].MediaId, new[]
            {
                new FaceRegionItem { MediaId = inserted[2].MediaId, PersonId = person.PersonId, IsConfirmed = false, RectX = 0.2f, RectY = 0.2f, RectW = 0.2f, RectH = 0.25f, Confidence = 0.87f, Embedding = MakeUnitVec(16, 3, 0.04f) }
            });

            var suggested = await repo.GetUnconfirmedFacesForPersonAsync(person.PersonId);
            Assert.Equal(2, suggested.Count);
            Assert.All(suggested, f =>
            {
                Assert.Equal(person.PersonId, f.PersonId);
                Assert.False(f.IsConfirmed);
                Assert.True(f.DateTakenUtcTicks > 0);
            });

            // Selective clear of only the first suggested face leaves the second suggested face intact
            await repo.ClearFaceSuggestionsAsync(new[] { suggested[0].FaceId });
            var remainingSuggested = await repo.GetUnconfirmedFacesForPersonAsync(person.PersonId);
            Assert.Single(remainingSuggested);
            Assert.Equal(suggested[1].FaceId, remainingSuggested[0].FaceId);

            // Selective delete removes that face region completely
            await repo.DeleteFaceRegionsAsync(new[] { remainingSuggested[0].FaceId });
            Assert.Empty(await repo.GetUnconfirmedFacesForPersonAsync(person.PersonId));
            Assert.Empty(await repo.GetFaceRegionsForMediaAsync(remainingSuggested[0].MediaId));

            // Re-add one suggestion and verify ClearUnconfirmedSuggestionsForPersonAsync still works
            await repo.SaveDetectedFacesForMediaAsync(inserted[2].MediaId, new[]
            {
                new FaceRegionItem { MediaId = inserted[2].MediaId, PersonId = person.PersonId, IsConfirmed = false, RectX = 0.2f, RectY = 0.2f, RectW = 0.2f, RectH = 0.25f, Confidence = 0.87f, Embedding = MakeUnitVec(16, 3, 0.04f) }
            });
            await repo.ClearUnconfirmedSuggestionsForPersonAsync(person.PersonId);

            var suggestedAfter = await repo.GetUnconfirmedFacesForPersonAsync(person.PersonId);
            Assert.Empty(suggestedAfter);

            // Confirmed face must still belong to Andrew
            var summaries = await repo.GetPeopleSummariesAsync();
            var andrew = Assert.Single(summaries);
            Assert.Equal(1, andrew.ConfirmedCount);
            Assert.Equal(1, andrew.FaceCount);

            // Birth date + 5-year era centroids persistence
            var birth2025 = new DateTime(2025, 3, 14, 0, 0, 0, DateTimeKind.Utc).Ticks;
            await repo.SetPersonBirthDateAsync(andrew.PersonId, birth2025);
            var refreshedSummaries = await repo.GetPeopleSummariesAsync();
            Assert.Equal(birth2025, refreshedSummaries[0].BirthUtcTicks);
            Assert.Equal("2025-03-14", refreshedSummaries[0].FormattedBirthDate);

            var embeddings = await repo.GetPeopleEmbeddingsAsync();
            var rec = Assert.Single(embeddings);
            Assert.Equal(birth2025, rec.BirthUtcTicks);
            Assert.NotNull(rec.EraCentroids);
            Assert.NotEmpty(rec.EraCentroids!);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PeopleTaggingService_DateAndEraAwareMatching_SeparatesMotherAndDaughterBabyPhotos()
    {
        var babyVec = MakeUnitVec(16, 2);
        var adultSarahVec = MakeUnitVec(16, 9);
        // Sarah's overall centroid is a 50/50 blend of her 2002 baby photos and 2025 adult photos
        var blendedSarah = new float[16];
        double normSq = 0;
        for (var i = 0; i < 16; i++)
        {
            blendedSarah[i] = babyVec[i] * 0.5f + adultSarahVec[i] * 0.5f;
            normSq += blendedSarah[i] * blendedSarah[i];
        }
        var norm = (float)Math.Sqrt(normSq);
        for (var i = 0; i < 16; i++) blendedSarah[i] /= norm;

        var sarah = new PersonEmbeddingRecord(
            PersonId: 1,
            DisplayName: "Sarah",
            CentroidEmbedding: blendedSarah,
            BirthUtcTicks: new DateTime(2001, 6, 1, 0, 0, 0, DateTimeKind.Utc).Ticks,
            EraCentroids: new[]
            {
                new PersonEraCentroid(2002 / 5, babyVec, 15),
                new PersonEraCentroid(2025 / 5, adultSarahVec, 40)
            });

        var ella = new PersonEmbeddingRecord(
            PersonId: 2,
            DisplayName: "Ella",
            CentroidEmbedding: babyVec,
            BirthUtcTicks: new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks,
            EraCentroids: new[]
            {
                new PersonEraCentroid(2025 / 5, babyVec, 20)
            });

        var known = new[] { sarah, ella };
        var date2002 = new DateTime(2002, 8, 10, 0, 0, 0, DateTimeKind.Utc).Ticks;
        var date2025 = new DateTime(2025, 7, 20, 0, 0, 0, DateTimeKind.Utc).Ticks;

        // 1. A 2002 baby photo must NEVER match Ella (born 2025) — must match Sarah!
        var (pid2002, name2002, _) = PeopleTaggingService.MatchFaceToKnownPeople(babyVec, date2002, known, minThreshold: 0.50f);
        Assert.Equal(sarah.PersonId, pid2002);
        Assert.Equal("Sarah", name2002);

        // 2. A 2025 baby photo must match Ella (exact 2025 baby era beats Sarah's 2025 adult era)!
        var (pid2025, name2025, _) = PeopleTaggingService.MatchFaceToKnownPeople(babyVec, date2025, known, minThreshold: 0.50f);
        Assert.Equal(ella.PersonId, pid2025);
        Assert.Equal("Ella", name2025);

        // 3. Even a stale pre-matched 2002 photo previously assigned to Ella is evicted & re-routed to Sarah during clustering
        var staleFaces = new[]
        {
            new FaceRegionItem
            {
                FaceId = 10,
                MediaId = 100,
                PersonId = ella.PersonId,
                PersonName = "Ella",
                IsConfirmed = false,
                Confidence = 0.92f,
                DateTakenUtcTicks = date2002,
                MediaFilePath = @"C:\Photos\2002\baby.jpg",
                Embedding = babyVec
            }
        };

        var clusters = PeopleTaggingService.ClusterFacesByEmbedding(staleFaces, known, similarityThreshold: 0.52f);
        var cluster = Assert.Single(clusters);
        Assert.Equal("Sarah", cluster.SuggestedPersonName);
    }

    [Fact]
    public void XmpSidecarCodec_WritesBothWpgMpRegionInfoAndLightroomMwgRsFaceRegions()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WinPic_Phase4_Xmp_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var imgPath = Path.Combine(tempDir, "family.jpg");
            File.WriteAllBytes(imgPath, [0xFF, 0xD8, 0xFF, 0xD9]);

            var item = new MediaItem
            {
                FolderPath = tempDir,
                FileName = "family.jpg",
                Width = 4000,
                Height = 3000,
                Rating = 5,
                Tags = ["People/Alice"]
            };
            var faces = new[]
            {
                new FaceRegionItem
                {
                    PersonName = "Alice",
                    RectX = 0.25f,
                    RectY = 0.20f,
                    RectW = 0.18f,
                    RectH = 0.24f,
                    IsConfirmed = true
                }
            };

            XmpSidecarCodec.WriteSidecarAtomic(item, faces);
            var sidecarPath = XmpSidecarCodec.GetSidecarPath(imgPath);
            Assert.True(File.Exists(sidecarPath));

            var xml = File.ReadAllText(sidecarPath);
            Assert.Contains("RegionInfo", xml);
            Assert.Contains("PersonDisplayName", xml);
            Assert.Contains("Alice", xml);
            Assert.Contains("RegionList", xml);
            Assert.Contains("0.2500, 0.2000, 0.1800, 0.2400", xml);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CreateSuiteService_CollagePanoramaAndPhotoFuse_ProduceValidOutputs()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WinPic_Phase4_Create_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var decoder = new WicSkiaImageDecoder();
            var createSvc = new CreateSuiteService(decoder);

            // Create wide synthetic panorama scene (600x200) and slice into 2 overlapping halves (0..380 and 220..600)
            var leftPath = Path.Combine(tempDir, "pano_left.png");
            var rightPath = Path.Combine(tempDir, "pano_right.png");
            WritePatternPng(leftPath, 380, 200, c =>
            {
                c.Clear(new SKColor(40, 80, 140));
                using var p1 = new SKPaint { Color = SKColors.Gold };
                c.DrawCircle(300, 100, 45, p1);
                using var p2 = new SKPaint { Color = SKColors.Coral };
                c.DrawRect(80, 60, 70, 90, p2);
            });
            WritePatternPng(rightPath, 380, 200, c =>
            {
                c.Clear(new SKColor(40, 80, 140));
                using var p1 = new SKPaint { Color = SKColors.Gold };
                c.DrawCircle(80, 100, 45, p1); // Same circle shifted by 220px -> 160px overlap!
                using var p3 = new SKPaint { Color = SKColors.LimeGreen };
                c.DrawRect(240, 50, 80, 100, p3);
            });

            // 1. Auto Collage (with face-aware crop)
            var (collage, colErr) = await createSvc.CreateCollageAsync(
                new (string, MediaType, string, IReadOnlyList<FaceRegionItem>?)[]
                {
                    (leftPath, MediaType.Photo, "Left", new[] { new FaceRegionItem { RectX = 0.7f, RectY = 0.3f, RectW = 0.2f, RectH = 0.3f } }),
                    (rightPath, MediaType.Photo, "Right", null)
                },
                new CollageOptions { Layout = CollageLayoutMode.HeroAndStrip, CanvasWidth = 800, CanvasHeight = 600, ShowCaptions = true, TitleText = "Trip" });

            Assert.True(collage is not null, colErr);
            Assert.Equal(800, collage!.Width);
            Assert.Equal(600, collage.Height);

            // 1b. Portrait 2:3 (4x6 print) collage with HeroAndStrip adapting vertically
            var (portraitCollage, pColErr) = await createSvc.CreateCollageAsync(
                new (string, MediaType, string, IReadOnlyList<FaceRegionItem>?)[]
                {
                    (leftPath, MediaType.Photo, "Top", null),
                    (rightPath, MediaType.Photo, "Bottom", null)
                },
                new CollageOptions { Layout = CollageLayoutMode.HeroAndStrip, CanvasWidth = 800, CanvasHeight = 1200 });
            Assert.True(portraitCollage is not null, pColErr);
            Assert.Equal(800, portraitCollage!.Width);
            Assert.Equal(1200, portraitCollage.Height);

            // 2. Panorama Stitcher
            var (pano, panoErr) = await createSvc.StitchPanoramaAsync(
                new[] { (leftPath, MediaType.Photo), (rightPath, MediaType.Photo) },
                new PanoramaOptions { Orientation = PanoramaOrientation.Horizontal, AutoCropInscribed = true });

            Assert.True(pano is not null, panoErr);
            Assert.True(pano!.Width > 420 && pano.Width < 740, $"Expected overlapped stitched width between 420 and 740, got {pano.Width}");

            // 3. Photo Fuse: base is blue, donor has bright red circle at center -> patched center becomes red!
            var basePath = Path.Combine(tempDir, "fuse_base.png");
            var donorPath = Path.Combine(tempDir, "fuse_donor.png");
            WritePatternPng(basePath, 200, 200, c => c.Clear(new SKColor(20, 40, 200)));
            WritePatternPng(donorPath, 200, 200, c =>
            {
                c.Clear(new SKColor(20, 40, 200));
                using var red = new SKPaint { Color = new SKColor(235, 30, 30) };
                c.DrawCircle(100, 100, 30, red);
            });

            var (aligned, alignErr) = await createSvc.AlignPhotosForFuseAsync(
                new[] { (basePath, MediaType.Photo), (donorPath, MediaType.Photo) }, baseIndex: 0, maxEdgePx: 400);
            Assert.True(aligned is not null, alignErr);

            var fused = createSvc.RenderPhotoFuse(aligned!, new[] { new PhotoFusePatch(DonorIndex: 1, Cx: 0.5f, Cy: 0.5f, Rx: 0.22f, Ry: 0.22f) });
            var centerOff = (100 * fused.Width + 100) * 4;
            Assert.True(fused.BgraPixels[centerOff + 2] > 180, $"Expected donor red channel blended at center, got R={fused.BgraPixels[centerOff + 2]}");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task PrintStudioService_PaginationPreviewAndPdfExport_WorkCorrectly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WinPic_Phase4_Print_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var decoder = new WicSkiaImageDecoder();
            var editSvc = new PhotoEditPipelineService(decoder);
            var printSvc = new PrintStudioService(decoder, editSvc);

            var imgPath = Path.Combine(tempDir, "shot1.png");
            WritePatternPng(imgPath, 300, 200, c => c.Clear(SKColors.SteelBlue));

            // 5 photos * 2 copies = 10 slots -> Wallet 9-up requires 2 pages
            var walletOpts = new PrintStudioOptions { Template = PrintLayoutTemplate.Wallet9Up, CopiesPerPhoto = 2 };
            Assert.Equal(2, printSvc.GetPageCount(5, walletOpts));

            var items = new (string, MediaType, string, string, PhotoEditRecipe?)[]
            {
                (imgPath, MediaType.Photo, "shot1.png", "2026-12-31", new PhotoEditRecipe { Preset = EditPreset.BwClassic })
            };

            var preview = await printSvc.RenderPreviewPageAsync(items, new PrintStudioOptions
            {
                Template = PrintLayoutTemplate.TwoUp5x7,
                ShowFileName = true,
                ShowDateTaken = true
            }, pageIndex: 0, previewMaxEdgePx: 600);
            Assert.NotNull(preview);
            Assert.True(preview!.Width > 200 && preview.Height > 200);

            var pdfPath = Path.Combine(tempDir, "out.pdf");
            var (savedPdf, pdfErr) = await printSvc.ExportPrintPdfAsync(items, walletOpts, pdfPath);
            Assert.True(!string.IsNullOrEmpty(savedPdf), pdfErr);
            Assert.True(File.Exists(savedPdf!));

            var header = System.Text.Encoding.ASCII.GetString((await File.ReadAllBytesAsync(savedPdf!)).Take(5).ToArray());
            Assert.Equal("%PDF-", header);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
