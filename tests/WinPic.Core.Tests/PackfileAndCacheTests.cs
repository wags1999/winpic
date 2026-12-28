using WinPic.Core.Caching;
using WinPic.Core.Models;
using WinPic.Storage;
using Xunit;

namespace WinPic.Core.Tests;

public sealed class PackfileAndCacheTests : IDisposable
{
    private readonly string _tempDir;

    public PackfileAndCacheTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "WinPicPack_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task PackfileStore_SupportsConcurrentReadsAndVariants()
    {
        using var store = new PackfileThumbnailStore(_tempDir);
        await store.InitializeAsync();

        var thumbData = Enumerable.Range(0, 4096).Select(i => (byte)(i % 251)).ToArray();
        var spriteData = Enumerable.Range(0, 12000).Select(i => (byte)((i * 7) % 251)).ToArray();

        await store.WriteAsync(42, CacheVariant.GridThumb, thumbData);
        await store.WriteAsync(42, CacheVariant.VideoHoverSprite, spriteData);

        var readTasks = Enumerable.Range(0, 16).Select(async i =>
        {
            var variant = i % 2 == 0 ? CacheVariant.GridThumb : CacheVariant.VideoHoverSprite;
            var expected = i % 2 == 0 ? thumbData : spriteData;
            var actual = await store.TryReadAsync(42, variant);
            Assert.NotNull(actual);
            Assert.Equal(expected, actual);
        });

        await Task.WhenAll(readTasks);

        var stats = await store.GetStatsAsync();
        Assert.Equal(2, stats.EntryCount);
        Assert.Equal(thumbData.Length + spriteData.Length, stats.TotalBytes);

        await store.DeleteAsync(42);
        Assert.Null(await store.TryReadAsync(42, CacheVariant.GridThumb));
    }

    [Fact]
    public void BoundedLruCache_EnforcesByteBudgetAndLruOrder()
    {
        var evicted = new List<string>();
        using var cache = new BoundedLruCache<int, string>(maxBytes: 100, onEvict: evicted.Add);

        cache.Set(1, "A", 40);
        cache.Set(2, "B", 40);
        // Touch key 1 so key 2 becomes LRU
        Assert.True(cache.TryGet(1, out var v1));
        Assert.Equal("A", v1);

        // Adding 40 bytes pushes total to 120 -> must evict LRU key 2 ("B")
        cache.Set(3, "C", 40);

        Assert.Equal(80, cache.CurrentBytes);
        Assert.True(cache.TryGet(1, out _));
        Assert.False(cache.TryGet(2, out _));
        Assert.True(cache.TryGet(3, out _));
        Assert.Single(evicted);
        Assert.Equal("B", evicted[0]);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tempDir, true); } catch { }
    }
}
