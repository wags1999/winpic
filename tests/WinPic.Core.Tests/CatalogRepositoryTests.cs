using WinPic.Core.Models;
using WinPic.Storage;
using Xunit;

namespace WinPic.Core.Tests;

public sealed class CatalogRepositoryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteCatalogRepository _repo;

    public CatalogRepositoryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "WinPicTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _repo = new SqliteCatalogRepository(Path.Combine(_tempDir, "catalog.db"));
    }

    [Fact]
    public async Task BulkUpsert_Metadata_FtsSearch_And_FacetFilters_WorkEndToEnd()
    {
        await _repo.InitializeAsync();

        var rootDir = Path.Combine(_tempDir, "Pictures");
        var tripDir = Path.Combine(rootDir, "2026_Hawaii");
        var root = await _repo.AddOrUpdateWatchedFolderAsync(rootDir);
        var subId = await _repo.GetOrCreateFolderIdAsync(tripDir, root.FolderId, isWatchedRoot: false);

        var baseTicks = new DateTime(2026, 7, 15, 12, 0, 0, DateTimeKind.Utc).Ticks;
        var stubs = new[]
        {
            new DiscoveredFileStub(subId, tripDir, "IMG_0001.jpg", ".jpg", MediaType.Photo, 4_200_000, baseTicks, 1001),
            new DiscoveredFileStub(subId, tripDir, "VID_0002.mp4", ".mp4", MediaType.Video, 85_000_000, baseTicks + 1000, 1002),
            new DiscoveredFileStub(root.FolderId, rootDir, "RAW_0003.dng", ".dng", MediaType.RawPhoto, 32_000_000, baseTicks + 2000, 1003)
        };

        var needsMeta = await _repo.BulkUpsertFileStubsAsync(stubs);
        Assert.Equal(3, needsMeta.Count);

        var imgId = needsMeta.First(x => x.FilePath.EndsWith("IMG_0001.jpg")).MediaId;
        var vidId = needsMeta.First(x => x.FilePath.EndsWith("VID_0002.mp4")).MediaId;

        await _repo.BulkUpdateMetadataAsync([
            (imgId, new ExtractedMetadata
            {
                DateTakenUtcTicks = baseTicks,
                Width = 6000,
                Height = 4000,
                Rating = 5,
                Caption = "Golden sunset on Waikiki beach",
                CameraMakeModel = "SONY ILCE-7M4",
                Tags = ["Beach", "Sunset", "Hawaii"]
            }),
            (vidId, new ExtractedMetadata
            {
                DateTakenUtcTicks = baseTicks + 1000,
                Width = 3840,
                Height = 2160,
                DurationMs = 45000,
                VideoCodec = "HEVC",
                FrameRate = 59.94,
                Tags = ["Hawaii", "Ocean"]
            })
        ]);

        await _repo.SetFlagAsync([imgId], MediaFlag.Pick);

        // 1. All items ordered by DateTaken DESC
        var all = await _repo.QueryIndexSlotsAsync(new MediaQuery());
        Assert.Equal(3, all.Length);

        // 2. FTS5 search by caption/camera/tag prefix
        var beachSearch = await _repo.QueryIndexSlotsAsync(new MediaQuery { SearchText = "Waikiki" });
        Assert.Single(beachSearch);
        Assert.Equal(imgId, beachSearch[0].MediaId);

        var hawaiiSearch = await _repo.QueryIndexSlotsAsync(new MediaQuery { SearchText = "Haw" });
        Assert.Equal(2, hawaiiSearch.Length);

        // 3. Videos filter
        var videos = await _repo.QueryIndexSlotsAsync(new MediaQuery { MediaTypeFilter = MediaType.Video });
        Assert.Single(videos);
        Assert.Equal(45000, videos[0].DurationMs);

        // 4. Favorites (4+ stars) & Flagged Picks
        var favs = await _repo.QueryIndexSlotsAsync(new MediaQuery { MinRating = 4 });
        Assert.Single(favs);
        Assert.Equal(imgId, favs[0].MediaId);

        var picks = await _repo.QueryIndexSlotsAsync(new MediaQuery { FlagFilter = MediaFlag.Pick });
        Assert.Single(picks);

        // 5. Folder filter with IncludeSubfolders
        var inRootWithSub = await _repo.QueryIndexSlotsAsync(new MediaQuery { FolderId = root.FolderId, IncludeSubfolders = true });
        Assert.Equal(3, inRootWithSub.Length);

        var inRootOnly = await _repo.QueryIndexSlotsAsync(new MediaQuery { FolderId = root.FolderId, IncludeSubfolders = false });
        Assert.Single(inRootOnly);

        // 6. Move / Rename preserves MediaId, Rating, and Tags
        var oldPath = Path.Combine(tripDir, "IMG_0001.jpg");
        var movedPath = Path.Combine(rootDir, "BestSunset.jpg");
        var moved = await _repo.TryMoveMediaAsync(oldPath, movedPath, 1001);
        Assert.True(moved);

        var reloaded = await _repo.GetMediaByIdAsync(imgId);
        Assert.NotNull(reloaded);
        Assert.Equal("BestSunset.jpg", reloaded.FileName);
        Assert.Equal((byte)5, reloaded.Rating);
        Assert.Contains("Sunset", reloaded.Tags);

        // 7. Prune missing files
        var pruned = await _repo.PruneMissingFilesInFolderAsync(subId, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        Assert.Equal(1, pruned); // VID_0002.mp4 pruned
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tempDir, true); } catch { }
    }
}
