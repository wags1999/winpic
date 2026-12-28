using System.Diagnostics;
using System.Runtime.InteropServices;
using WinPic.Core.Models;
using WinPic.Storage;

Console.WriteLine("=====================================================================");
Console.WriteLine(" WinPic Phase 1 Scale & Performance Verification Harness (.NET 11)");
Console.WriteLine("=====================================================================");
Console.WriteLine($"MediaIndexSlot struct size: {Marshal.SizeOf<MediaIndexSlot>()} bytes");
Console.WriteLine();

await RunScaleBenchmarkAsync(10_000);
Console.WriteLine();
await RunScaleBenchmarkAsync(100_000);

static async Task RunScaleBenchmarkAsync(int itemCount)
{
    var tempDir = Path.Combine(Path.GetTempPath(), $"WinPicBench_{itemCount}_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);

    try
    {
        var repo = new SqliteCatalogRepository(Path.Combine(tempDir, "catalog.db"));
        await repo.InitializeAsync();

        Console.WriteLine($"--- Dataset: {itemCount:N0} Mixed Photo & Video Items ---");

        var rootDir = Path.Combine(tempDir, "Library");
        var root = await repo.AddOrUpdateWatchedFolderAsync(rootDir);

        var folderIds = new int[20];
        var folderPaths = new string[20];
        for (var f = 0; f < 20; f++)
        {
            folderPaths[f] = Path.Combine(rootDir, $"202{f % 6}_Event_{f:D2}");
            folderIds[f] = await repo.GetOrCreateFolderIdAsync(folderPaths[f], root.FolderId, isWatchedRoot: false);
        }

        // 1. Bulk Stub Ingestion Benchmark
        var swIngest = Stopwatch.StartNew();
        var baseTicks = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
        var batch = new List<DiscoveredFileStub>(2000);

        for (var i = 0; i < itemCount; i++)
        {
            var fIdx = i % folderIds.Length;
            var isVideo = i % 10 == 0;
            var isRaw = !isVideo && i % 15 == 0;
            var ext = isVideo ? ".mp4" : (isRaw ? ".dng" : ".jpg");
            var mediaType = isVideo ? MediaType.Video : (isRaw ? MediaType.RawPhoto : MediaType.Photo);
            var prefix = isVideo ? "VID" : (i % 3 == 0 ? "Sunset_Beach" : "IMG");

            batch.Add(new DiscoveredFileStub(
                folderIds[fIdx],
                folderPaths[fIdx],
                $"{prefix}_{i:D6}{ext}",
                ext,
                mediaType,
                isVideo ? 45_000_000L : 4_500_000L,
                baseTicks + i * TimeSpan.TicksPerMinute,
                100_000L + i));

            if (batch.Count == 2000)
            {
                await repo.BulkUpsertFileStubsAsync(batch);
                batch.Clear();
            }
        }
        if (batch.Count > 0) await repo.BulkUpsertFileStubsAsync(batch);
        swIngest.Stop();
        Console.WriteLine($"  Bulk Stub Upsert + FTS5:    {swIngest.ElapsedMilliseconds,6:N0} ms ({itemCount / Math.Max(0.001, swIngest.Elapsed.TotalSeconds):N0} items/sec)");

        // Rate 10% of items for favorites filter
        var favIds = Enumerable.Range(1, itemCount / 10).Select(x => x * 10).ToArray();
        await repo.SetRatingAsync(favIds, 5);

        // 2. Full Virtualized Slot Projection Benchmark
        GC.Collect();
        var memBefore = GC.GetTotalMemory(true);
        var swAll = Stopwatch.StartNew();
        var allSlots = await repo.QueryIndexSlotsAsync(new MediaQuery());
        swAll.Stop();
        var memAfter = GC.GetTotalMemory(false);
        var estimatedArrayMb = (allSlots.Length * (double)Marshal.SizeOf<MediaIndexSlot>()) / (1024 * 1024);
        Console.WriteLine($"  Full Timeline Query:        {swAll.ElapsedMilliseconds,6:N0} ms ({allSlots.Length:N0} slots, ~{estimatedArrayMb:F2} MB contiguous RAM, GC delta {(memAfter - memBefore) / (1024.0 * 1024.0):F2} MB)");

        // 3. FTS5 Instant Search Benchmark
        var swSearch = Stopwatch.StartNew();
        var searchResults = await repo.QueryIndexSlotsAsync(new MediaQuery { SearchText = "Sunset_Beach_00" });
        swSearch.Stop();
        var searchBudgetMs = itemCount <= 10_000 ? 20 : 60;
        Console.WriteLine($"  FTS5 Prefix Search:         {swSearch.ElapsedMilliseconds,6:N0} ms ({searchResults.Length:N0} hits) [Budget < {searchBudgetMs} ms]");

        // 4. Multi-Facet Video + Folder Filter Benchmark
        var swFacet = Stopwatch.StartNew();
        var videoResults = await repo.QueryIndexSlotsAsync(new MediaQuery
        {
            MediaTypeFilter = MediaType.Video,
            MinRating = 4
        });
        swFacet.Stop();
        Console.WriteLine($"  Video + 4★ Facet Query:     {swFacet.ElapsedMilliseconds,6:N0} ms ({videoResults.Length:N0} hits)");

        // 5. Packfile O(1) Random Read Benchmark (1,000 entries)
        using var packfile = new PackfileThumbnailStore(Path.Combine(tempDir, "cache"));
        await packfile.InitializeAsync();
        var fakeWebp = new byte[10_240]; // 10 KB realistic WebP grid thumbnail
        Random.Shared.NextBytes(fakeWebp);

        var swWrite = Stopwatch.StartNew();
        for (var i = 1; i <= 1000; i++)
        {
            await packfile.WriteAsync(i, CacheVariant.GridThumb, fakeWebp);
        }
        swWrite.Stop();

        var swRead = Stopwatch.StartNew();
        var readIds = Enumerable.Range(1, 1000).OrderBy(_ => Random.Shared.Next()).ToArray();
        await Parallel.ForEachAsync(readIds, new ParallelOptions { MaxDegreeOfParallelism = 6 }, async (id, ct) =>
        {
            var data = await packfile.TryReadAsync(id, CacheVariant.GridThumb, ct);
            if (data is null || data.Length != fakeWebp.Length)
            {
                throw new InvalidOperationException($"Packfile mismatch for {id}");
            }
        });
        swRead.Stop();
        Console.WriteLine($"  Packfile 1k Writes (10 KB): {swWrite.ElapsedMilliseconds,6:N0} ms");
        Console.WriteLine($"  Packfile 1k Random Reads:   {swRead.ElapsedMilliseconds,6:N0} ms ({swRead.Elapsed.TotalMilliseconds / 1000.0:F3} ms/thumb)");
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(tempDir, true); } catch { }
    }
}
