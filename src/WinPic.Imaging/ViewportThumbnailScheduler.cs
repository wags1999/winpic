using System.Collections.Concurrent;
using SkiaSharp;
using WinPic.Core.Abstractions;
using WinPic.Core.Caching;
using WinPic.Core.Models;

namespace WinPic.Imaging;

/// <summary>
/// Viewport-prioritized LIFO thumbnail scheduler with L1 RAM LRU -> L2 sharded .wpcache -> Parallel Decode Pool.
/// Newest visible tiles preempt scrolled-past items; canceled requests are dropped immediately.
/// </summary>
public sealed class ViewportThumbnailScheduler : IDisposable
{
    private sealed record DecodeWorkItem(
        int MediaId,
        string FilePath,
        MediaType MediaType,
        int MaxEdgePx,
        TaskCompletionSource<byte[]?> Tcs,
        CancellationToken Ct);

    private readonly IThumbnailCacheStore _l2Cache;
    private readonly IImageDecoder _decoder;
    private readonly IVideoProcessor? _videoProcessor;
    private readonly BoundedLruCache<int, byte[]> _l1GridCache;
    private readonly BoundedLruCache<int, byte[]> _l1SpriteCache;
    private readonly ConcurrentStack<DecodeWorkItem> _lifoStack = new();
    private readonly ConcurrentDictionary<int, byte> _checkedLowResUpgradeIds = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Thread[] _workerThreads;
    private int _queuedApprox;
    private bool _disposed;

    public ViewportThumbnailScheduler(
        IThumbnailCacheStore l2Cache,
        IImageDecoder decoder,
        IVideoProcessor? videoProcessor = null,
        long l1GridBudgetBytes = 256L * 1024 * 1024,
        long l1SpriteBudgetBytes = 96L * 1024 * 1024)
    {
        _l2Cache = l2Cache;
        _decoder = decoder;
        _videoProcessor = videoProcessor;
        _l1GridCache = new BoundedLruCache<int, byte[]>(l1GridBudgetBytes);
        _l1SpriteCache = new BoundedLruCache<int, byte[]>(l1SpriteBudgetBytes);

        // Dedicated BelowNormal priority background threads so thumbnail generation never starves the UI thread
        var workerCount = Math.Clamp(Environment.ProcessorCount / 3, 2, 3);
        _workerThreads = new Thread[workerCount];
        for (var i = 0; i < workerCount; i++)
        {
            var t = new Thread(() => WorkerLoopAsync().GetAwaiter().GetResult())
            {
                Name = $"WinPic-ThumbWorker-{i}",
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal
            };
            t.Start();
            _workerThreads[i] = t;
        }
    }

    public bool TryGetCachedThumbnailFast(int mediaId, out byte[] bytes)
        => _l1GridCache.TryGet(mediaId, out bytes);

    public async Task InvalidateAsync(int mediaId, CancellationToken ct = default)
    {
        _l1GridCache.Remove(mediaId);
        _l1SpriteCache.Remove(mediaId);
        try
        {
            await _l2Cache.DeleteAsync(mediaId, ct).ConfigureAwait(false);
        }
        catch { }
    }

    public async Task UpdateCachedThumbnailAsync(int mediaId, byte[] encodedBytes, CancellationToken ct = default)
    {
        if (_disposed || encodedBytes.Length == 0) return;
        _l1GridCache.Set(mediaId, encodedBytes, encodedBytes.Length);
        try
        {
            await _l2Cache.WriteAsync(mediaId, CacheVariant.GridThumb, encodedBytes, ct).ConfigureAwait(false);
        }
        catch { }
    }

    public async Task<byte[]?> GetThumbnailWebpAsync(
        int mediaId,
        string filePath,
        MediaType mediaType,
        int maxEdgePx = 320,
        CancellationToken ct = default)
    {
        if (_disposed) return null;

        // Tier 1: L1 RAM LRU (zero I/O)
        if (_l1GridCache.TryGet(mediaId, out var l1Bytes))
        {
            return l1Bytes;
        }

        // Tier 2: L2 Sharded Packfile (O(1) offset read)
        var l2Bytes = await _l2Cache.TryReadAsync(mediaId, CacheVariant.GridThumb, ct).ConfigureAwait(false);
        if (l2Bytes is { Length: > 0 })
        {
            // Self-heal legacy pixelated thumbnails (e.g. tiny 96px/160px Windows Explorer or 2005 EXIF thumbnails)
            // saved in L2 cache before our minimum-resolution guard was added.
            if (mediaType != MediaType.Video &&
                l2Bytes.Length < 12288 &&
                _checkedLowResUpgradeIds.TryAdd(mediaId, 0) &&
                IsLowResThumbnail(l2Bytes, maxEdgePx))
            {
                // Fall through to Tier 3 to re-decode a crisp thumbnail from the actual photo and overwrite L2 cache!
            }
            else
            {
                _l1GridCache.Set(mediaId, l2Bytes, l2Bytes.Length);
                return l2Bytes;
            }
        }

        // Tier 3: LIFO Viewport-Prioritized Decode Pool (bounded so giant scroll drags never accumulate dead work)
        var tcs = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));

        if (Interlocked.Increment(ref _queuedApprox) > 220)
        {
            PruneStaleWorkItems();
        }

        _lifoStack.Push(new DecodeWorkItem(mediaId, filePath, mediaType, maxEdgePx, tcs, ct));
        _signal.Release();

        return await tcs.Task.ConfigureAwait(false);
    }

    private static bool IsLowResThumbnail(byte[] encodedBytes, int targetMaxEdgePx)
    {
        try
        {
            using var ms = new MemoryStream(encodedBytes, writable: false);
            using var codec = SKCodec.Create(ms);
            if (codec is null) return false;
            var minGoodEdge = Math.Max(200, (int)(targetMaxEdgePx * 0.72));
            return Math.Max(codec.Info.Width, codec.Info.Height) < minGoodEdge;
        }
        catch
        {
            return false;
        }
    }

    private void PruneStaleWorkItems()
    {
        // Drain cancelled or oldest excess items so LIFO stack stays compact under extreme thumb-drag scrolling
        var kept = new List<DecodeWorkItem>(96);
        while (_lifoStack.TryPop(out var item))
        {
            if (item.Ct.IsCancellationRequested)
            {
                item.Tcs.TrySetCanceled(item.Ct);
                continue;
            }
            if (kept.Count < 96)
            {
                kept.Add(item);
            }
            else
            {
                item.Tcs.TrySetResult(null);
            }
        }

        for (var i = kept.Count - 1; i >= 0; i--)
        {
            _lifoStack.Push(kept[i]);
        }
        Volatile.Write(ref _queuedApprox, kept.Count);
    }

    public async Task<byte[]?> GetVideoHoverSpriteWebpAsync(
        int mediaId,
        string filePath,
        int frameCount = 12,
        int tileWidth = 240,
        int tileHeight = 135,
        CancellationToken ct = default)
    {
        if (_disposed || _videoProcessor is null) return null;

        if (_l1SpriteCache.TryGet(mediaId, out var cached))
        {
            return cached;
        }

        var l2Bytes = await _l2Cache.TryReadAsync(mediaId, CacheVariant.VideoHoverSprite, ct).ConfigureAwait(false);
        if (l2Bytes is { Length: > 0 })
        {
            _l1SpriteCache.Set(mediaId, l2Bytes, l2Bytes.Length);
            return l2Bytes;
        }

        var generated = await _videoProcessor.ExtractHoverSpriteWebpAsync(filePath, frameCount, tileWidth, tileHeight, ct).ConfigureAwait(false);
        if (generated is { Length: > 0 })
        {
            _l1SpriteCache.Set(mediaId, generated, generated.Length);
            _ = _l2Cache.WriteAsync(mediaId, CacheVariant.VideoHoverSprite, generated, CancellationToken.None);
        }

        return generated;
    }

    private async Task WorkerLoopAsync()
    {
        var shutdownToken = _shutdownCts.Token;

        while (!shutdownToken.IsCancellationRequested)
        {
            try
            {
                await _signal.WaitAsync(shutdownToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!_lifoStack.TryPop(out var item))
            {
                Volatile.Write(ref _queuedApprox, 0);
                continue;
            }
            Interlocked.Decrement(ref _queuedApprox);

            if (item.Ct.IsCancellationRequested)
            {
                item.Tcs.TrySetCanceled(item.Ct);
                continue;
            }

            // Re-check L1 in case a duplicate request already finished
            if (_l1GridCache.TryGet(item.MediaId, out var alreadyDecoded))
            {
                item.Tcs.TrySetResult(alreadyDecoded);
                continue;
            }

            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken, item.Ct);
                var encoded = await _decoder.DecodeThumbnailWebpAsync(
                    item.FilePath,
                    item.MediaType,
                    item.MaxEdgePx,
                    linked.Token).ConfigureAwait(false);

                if (encoded is { Length: > 0 })
                {
                    _l1GridCache.Set(item.MediaId, encoded, encoded.Length);
                    _ = _l2Cache.WriteAsync(item.MediaId, CacheVariant.GridThumb, encoded, CancellationToken.None);
                }

                item.Tcs.TrySetResult(encoded);
            }
            catch (OperationCanceledException)
            {
                item.Tcs.TrySetCanceled();
            }
            catch
            {
                item.Tcs.TrySetResult(null);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _shutdownCts.Cancel();
        foreach (var t in _workerThreads)
        {
            try { t.Join(TimeSpan.FromMilliseconds(500)); } catch { }
        }
        _shutdownCts.Dispose();
        _signal.Dispose();
        _l1GridCache.Dispose();
        _l1SpriteCache.Dispose();
    }
}
