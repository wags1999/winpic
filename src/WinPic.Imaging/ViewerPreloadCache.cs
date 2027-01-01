using WinPic.Core.Abstractions;
using WinPic.Core.Caching;
using WinPic.Core.Models;

namespace WinPic.Imaging;

/// <summary>
/// Viewer adjacent pre-decoder: eagerly decodes N+1, N-1, N+2 into a bounded BGRA buffer cache
/// so stepping through photos in Single Viewer mode presents in < 16 ms.
/// </summary>
public sealed class ViewerPreloadCache : IDisposable
{
    private readonly IImageDecoder _decoder;
    private readonly BoundedLruCache<int, DecodedImageBuffer> _cache;
    private CancellationTokenSource? _prefetchCts;
    private readonly Lock _prefetchLock = new();

    public ViewerPreloadCache(IImageDecoder decoder, long maxBudgetBytes = 256L * 1024 * 1024)
    {
        _decoder = decoder;
        _cache = new BoundedLruCache<int, DecodedImageBuffer>(maxBudgetBytes);
    }

    public bool TryGetPreloaded(int mediaId, out DecodedImageBuffer buffer)
        => _cache.TryGet(mediaId, out buffer);

    public async Task<DecodedImageBuffer?> GetOrDecodeAsync(
        int mediaId,
        string filePath,
        MediaType mediaType,
        int maxEdgePx = 2560,
        CancellationToken ct = default)
    {
        if (_cache.TryGet(mediaId, out var existing))
        {
            return existing;
        }

        var decoded = await _decoder.DecodeBgraAsync(filePath, mediaType, maxEdgePx, ct).ConfigureAwait(false);
        if (decoded is not null)
        {
            _cache.Set(mediaId, decoded, decoded.BgraPixels.Length);
        }
        return decoded;
    }

    public void PrefetchAdjacent(
        IReadOnlyList<(int MediaId, string FilePath, MediaType MediaType)> adjacentItems,
        int maxEdgePx = 2560)
    {
        CancellationToken ct;
        lock (_prefetchLock)
        {
            _prefetchCts?.Cancel();
            _prefetchCts?.Dispose();
            _prefetchCts = new CancellationTokenSource();
            ct = _prefetchCts.Token;
        }

        _ = Task.Run(async () =>
        {
            foreach (var (mediaId, filePath, mediaType) in adjacentItems)
            {
                if (ct.IsCancellationRequested) break;
                if (mediaType == MediaType.Video) continue;
                if (_cache.TryGet(mediaId, out _)) continue;

                try
                {
                    var decoded = await _decoder.DecodeBgraAsync(filePath, mediaType, maxEdgePx, ct).ConfigureAwait(false);
                    if (decoded is not null)
                    {
                        _cache.Set(mediaId, decoded, decoded.BgraPixels.Length);
                    }
                }
                catch
                {
                    // Best-effort preload
                }
            }
        }, ct);
    }

    public void Invalidate(int mediaId) => _cache.Remove(mediaId);

    public void Clear() => _cache.Clear();

    public void Dispose()
    {
        lock (_prefetchLock)
        {
            _prefetchCts?.Cancel();
            _prefetchCts?.Dispose();
            _prefetchCts = null;
        }
        _cache.Dispose();
    }
}
