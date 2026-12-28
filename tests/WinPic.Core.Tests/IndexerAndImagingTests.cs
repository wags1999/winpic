using SkiaSharp;
using WinPic.Core.Models;
using WinPic.Core.Services;
using WinPic.Imaging;
using WinPic.Metadata;
using WinPic.Storage;
using Xunit;

namespace WinPic.Core.Tests;

public sealed class IndexerAndImagingTests : IDisposable
{
    private readonly string _tempDir;

    public IndexerAndImagingTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "WinPicPipe_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task EndToEnd_IndexRealImages_DecodeThumbnails_AndPreloadViewer()
    {
        var photosDir = Path.Combine(_tempDir, "Photos");
        Directory.CreateDirectory(photosDir);

        // Create 5 real JPEG/PNG test images
        for (var i = 0; i < 5; i++)
        {
            var ext = i % 2 == 0 ? ".jpg" : ".png";
            var format = i % 2 == 0 ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png;
            var path = Path.Combine(photosDir, $"Sample_{i:D2}{ext}");
            CreateSyntheticImage(path, 800 + i * 50, 600, format, new SKColor((byte)(40 * i), 120, 200));
        }

        var repo = new SqliteCatalogRepository(Path.Combine(_tempDir, "catalog.db"));
        await repo.InitializeAsync();

        using var packfile = new PackfileThumbnailStore(Path.Combine(_tempDir, "cache"));
        await packfile.InitializeAsync();

        var metadataReader = new FastMetadataReader();
        var indexer = new LibraryIndexer(repo, metadataReader);

        await indexer.ScanFolderAsync(photosDir);

        var slots = await repo.QueryIndexSlotsAsync(new MediaQuery { SortField = MediaSortField.FileName, SortDirection = SortDirection.Ascending });
        Assert.Equal(5, slots.Length);

        var first = await repo.GetMediaByIdAsync(slots[0].MediaId);
        Assert.NotNull(first);
        Assert.Equal(800, first.Width);
        Assert.Equal(600, first.Height);
        Assert.True(first.MetadataExtracted);

        // Test ViewportThumbnailScheduler L1 + L2 packfile persistence
        var decoder = new WicSkiaImageDecoder();
        using var scheduler = new ViewportThumbnailScheduler(packfile, decoder);

        var thumbBytes = await scheduler.GetThumbnailWebpAsync(first.MediaId, first.FilePath, first.MediaType, 256);
        Assert.NotNull(thumbBytes);
        Assert.True(thumbBytes.Length > 100);
        Assert.True(scheduler.TryGetCachedThumbnailFast(first.MediaId, out _));

        // Give fire-and-forget L2 write a moment, then verify packfile hit
        await Task.Delay(150);
        var l2Hit = await packfile.TryReadAsync(first.MediaId, CacheVariant.GridThumb);
        Assert.NotNull(l2Hit);
        Assert.Equal(thumbBytes, l2Hit);

        // Test ViewerPreloadCache
        using var preloader = new ViewerPreloadCache(decoder);
        var decoded = await preloader.GetOrDecodeAsync(first.MediaId, first.FilePath, first.MediaType, 1024);
        Assert.NotNull(decoded);
        Assert.Equal(800, decoded.Width);
        Assert.Equal(600, decoded.Height);
        Assert.True(preloader.TryGetPreloaded(first.MediaId, out _));
    }

    private static void CreateSyntheticImage(string path, int width, int height, SKEncodedImageFormat format, SKColor color)
    {
        using var bmp = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(color);
            using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true };
            canvas.DrawCircle(width / 2f, height / 2f, Math.Min(width, height) / 4f, paint);
        }
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(format, 85);
        using var fs = File.OpenWrite(path);
        data.SaveTo(fs);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tempDir, true); } catch { }
    }
}
