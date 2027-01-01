using System.Runtime.InteropServices.WindowsRuntime;
using SkiaSharp;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;
using WinPic.Core.Abstractions;
using WinPic.Core.Models;

namespace WinPic.Imaging;

/// <summary>
/// High-speed image decoder combining SkiaSharp (fast sub-sampled JPEG/PNG/WebP/GIF decode + WebP encoding)
/// with native Windows Imaging Component (WIC via BitmapDecoder) for HEIC, AVIF, Camera RAW, and embedded EXIF thumbnails.
/// </summary>
public sealed class WicSkiaImageDecoder : IImageDecoder
{
    private readonly IVideoProcessor? _videoProcessor;

    public WicSkiaImageDecoder(IVideoProcessor? videoProcessor = null)
    {
        _videoProcessor = videoProcessor;
    }

    public async Task<byte[]?> DecodeThumbnailWebpAsync(string filePath, MediaType mediaType, int maxEdgePx, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(filePath)) return null;

        if (mediaType == MediaType.Video)
        {
            if (_videoProcessor is not null)
            {
                return await _videoProcessor.ExtractThumbnailWebpAsync(filePath, maxEdgePx, ct).ConfigureAwait(false);
            }
            return null;
        }

        // Fast path 0: Sub-sampled SkiaSharp (libjpeg-turbo DCT 1/2, 1/4, 1/8) for standard formats.
        // Always decodes the real image (2-4ms) instead of trusting Windows Explorer's shell cache,
        // which often caches upscaled 160x120 EXIF thumbnails for older digital camera JPEGs (e.g. 2005 Kodak DCP_*.jpg)!
        if (mediaType != MediaType.RawPhoto && TryDecodeWithSkiaToWebp(filePath, maxEdgePx, out var skiaWebp))
        {
            return skiaWebp;
        }

        // Fast path 1: For HEIC / AVIF / RAW / TIFF, grab Windows Explorer's already-cached Shell thumbnail if high enough resolution
        if (maxEdgePx <= 360)
        {
            var shellCached = await TryGetWindowsCachedThumbnailJpegAsync(filePath, maxEdgePx, ct).ConfigureAwait(false);
            if (shellCached is { Length: > 0 })
            {
                return shellCached;
            }
        }

        // WIC path: handles HEIC, AVIF, Camera RAW, TIFF, etc.
        return await DecodeWithWicToWebpAsync(filePath, maxEdgePx, preferEmbeddedThumb: true, ct).ConfigureAwait(false);
    }

    private static async Task<byte[]?> TryGetWindowsCachedThumbnailJpegAsync(string filePath, int maxEdgePx, CancellationToken ct)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(filePath).AsTask(ct).ConfigureAwait(false);
            using var thumb = await file.GetThumbnailAsync(
                ThumbnailMode.PicturesView,
                (uint)Math.Max(160, maxEdgePx),
                ThumbnailOptions.ReturnOnlyIfCached).AsTask(ct).ConfigureAwait(false);

            if (thumb is null || thumb.Size == 0 || thumb.Type != ThumbnailType.Image)
            {
                return null;
            }

            // Reject tiny cached Windows Explorer / legacy 160x120 EXIF thumbnails (e.g. 2005 Kodak DCP_*.jpg)
            // so we fall through to crisp Skia/WIC decoding of the actual photo instead of upscaling blurry pixels!
            var minAcceptableEdge = (uint)Math.Max(220, (int)(maxEdgePx * 0.80));
            if (Math.Max(thumb.OriginalWidth, thumb.OriginalHeight) < minAcceptableEdge)
            {
                return null;
            }

            using var stream = thumb.AsStreamForRead();
            using var ms = new MemoryStream((int)thumb.Size);
            await stream.CopyToAsync(ms, ct).ConfigureAwait(false);
            var bytes = ms.ToArray();

            // Double-check actual encoded pixel dimensions (Windows sometimes reports requested size in OriginalWidth even when image is smaller)
            using var checkStream = new MemoryStream(bytes, writable: false);
            using var codec = SKCodec.Create(checkStream);
            if (codec is null || Math.Max(codec.Info.Width, codec.Info.Height) < minAcceptableEdge)
            {
                return null;
            }

            return bytes;
        }
        catch
        {
            return null;
        }
    }

    public byte[]? NormalizeEncodedThumbnailOrientation(byte[] rawEncodedBytes, int maxEdgePx = 220)
    {
        if (rawEncodedBytes.Length == 0) return null;

        try
        {
            using var ms = new MemoryStream(rawEncodedBytes, writable: false);
            using var codec = SKCodec.Create(ms);
            if (codec is null) return rawEncodedBytes;

            var origin = codec.EncodedOrigin;
            var info = codec.Info;
            var needsResize = maxEdgePx > 0 && Math.Max(info.Width, info.Height) > maxEdgePx + 16;

            // Fast pass-through if already upright and small enough
            if ((origin == SKEncodedOrigin.TopLeft || origin == SKEncodedOrigin.Default) && !needsResize)
            {
                return rawEncodedBytes;
            }

            var decodeInfo = new SKImageInfo(info.Width, info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var decoded = new SKBitmap(decodeInfo);
            if (codec.GetPixels(decodeInfo, decoded.GetPixels()) is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
            {
                return rawEncodedBytes;
            }

            SKBitmap oriented = (origin != SKEncodedOrigin.TopLeft && origin != SKEncodedOrigin.Default)
                ? ApplyExifOrientation(decoded, origin)
                : decoded.Copy();

            try
            {
                SKBitmap finalBmp = oriented;
                if (needsResize)
                {
                    var scale = (float)maxEdgePx / Math.Max(oriented.Width, oriented.Height);
                    var targetW = Math.Max(1, (int)Math.Round(oriented.Width * scale));
                    var targetH = Math.Max(1, (int)Math.Round(oriented.Height * scale));
                    var resized = oriented.Resize(new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Premul), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                    if (resized is not null)
                    {
                        oriented.Dispose();
                        finalBmp = resized;
                    }
                }

                try
                {
                    using var img = SKImage.FromBitmap(finalBmp);
                    using var data = img.Encode(SKEncodedImageFormat.Jpeg, 82);
                    return data?.ToArray() ?? rawEncodedBytes;
                }
                finally
                {
                    finalBmp.Dispose();
                }
            }
            catch
            {
                oriented.Dispose();
                return rawEncodedBytes;
            }
        }
        catch
        {
            return rawEncodedBytes;
        }
    }

    public async Task<DecodedImageBuffer?> DecodeBgraAsync(string filePath, MediaType mediaType, int maxEdgePx, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(filePath) || mediaType == MediaType.Video) return null;

        if (mediaType != MediaType.RawPhoto && TryDecodeWithSkiaToBgra(filePath, maxEdgePx, out var skiaBuffer))
        {
            return skiaBuffer;
        }

        return await DecodeWithWicToBgraAsync(filePath, maxEdgePx, ct).ConfigureAwait(false);
    }

    private static bool TryDecodeWithSkiaToWebp(string filePath, int maxEdgePx, out byte[]? webpBytes)
    {
        webpBytes = null;
        try
        {
            using var bitmap = DecodeScaledSkBitmap(filePath, maxEdgePx);
            if (bitmap is null) return false;

            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, 82);
            if (data is null) return false;

            webpBytes = data.ToArray();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryDecodeWithSkiaToBgra(string filePath, int maxEdgePx, out DecodedImageBuffer? buffer)
    {
        buffer = null;
        try
        {
            using var bitmap = DecodeScaledSkBitmap(filePath, maxEdgePx);
            if (bitmap is null) return false;

            using var bgra = EnsureBgra8888(bitmap);
            var pixelSpan = bgra.GetPixelSpan();
            var bytes = GC.AllocateUninitializedArray<byte>(pixelSpan.Length);
            pixelSpan.CopyTo(bytes);
            buffer = new DecodedImageBuffer(bytes, bgra.Width, bgra.Height, bgra.RowBytes);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static SKBitmap? DecodeScaledSkBitmap(string filePath, int maxEdgePx)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536);
        using var codec = SKCodec.Create(stream);
        if (codec is null) return null;

        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0) return null;

        var origin = codec.EncodedOrigin;
        var scale = maxEdgePx > 0 ? Math.Min(1.0f, (float)maxEdgePx / Math.Max(info.Width, info.Height)) : 1.0f;

        // Use codec native downscaling (e.g., DCT 1/2, 1/4, 1/8 for JPEGs) when possible
        var codecSize = scale < 1.0f ? codec.GetScaledDimensions(scale) : new SKSizeI(info.Width, info.Height);
        var decodeInfo = new SKImageInfo(codecSize.Width, codecSize.Height, SKColorType.Bgra8888, SKAlphaType.Premul);

        using var decoded = new SKBitmap(decodeInfo);
        var result = codec.GetPixels(decodeInfo, decoded.GetPixels());
        if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput)
        {
            return null;
        }

        // Exact final resize if codec stepped slightly above target
        var targetW = maxEdgePx > 0 ? Math.Max(1, (int)Math.Round(info.Width * scale)) : decoded.Width;
        var targetH = maxEdgePx > 0 ? Math.Max(1, (int)Math.Round(info.Height * scale)) : decoded.Height;

        SKBitmap working;
        if (decoded.Width > targetW + 2 || decoded.Height > targetH + 2)
        {
            var resizedInfo = new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Premul);
            working = decoded.Resize(resizedInfo, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)) ?? decoded.Copy();
        }
        else
        {
            working = decoded.Copy();
        }

        if (origin != SKEncodedOrigin.TopLeft && origin != SKEncodedOrigin.Default)
        {
            var oriented = ApplyExifOrientation(working, origin);
            working.Dispose();
            return oriented;
        }

        return working;
    }

    private static SKBitmap EnsureBgra8888(SKBitmap source)
    {
        if (source.ColorType == SKColorType.Bgra8888 && source.AlphaType == SKAlphaType.Premul)
        {
            return source.Copy();
        }
        var target = new SKBitmap(new SKImageInfo(source.Width, source.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(target);
        canvas.DrawBitmap(source, 0, 0);
        return target;
    }

    private static SKBitmap ApplyExifOrientation(SKBitmap src, SKEncodedOrigin origin)
    {
        var swap = origin is SKEncodedOrigin.RightTop or SKEncodedOrigin.LeftBottom or SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightBottom;
        var dstW = swap ? src.Height : src.Width;
        var dstH = swap ? src.Width : src.Height;

        var dst = new SKBitmap(new SKImageInfo(dstW, dstH, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(dst);

        switch (origin)
        {
            case SKEncodedOrigin.TopRight:
                canvas.Scale(-1, 1, dstW / 2f, 0);
                break;
            case SKEncodedOrigin.BottomRight:
                canvas.RotateDegrees(180, dstW / 2f, dstH / 2f);
                break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Scale(1, -1, 0, dstH / 2f);
                break;
            case SKEncodedOrigin.LeftTop:
                canvas.Translate(dstW, 0);
                canvas.RotateDegrees(90);
                canvas.Scale(1, -1, 0, src.Height / 2f);
                break;
            case SKEncodedOrigin.RightTop:
                canvas.Translate(dstW, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom:
                canvas.Translate(0, dstH);
                canvas.RotateDegrees(270);
                canvas.Scale(1, -1, 0, src.Height / 2f);
                break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, dstH);
                canvas.RotateDegrees(270);
                break;
        }

        canvas.DrawBitmap(src, 0, 0);
        return dst;
    }

    private static async Task<byte[]?> DecodeWithWicToWebpAsync(string filePath, int maxEdgePx, bool preferEmbeddedThumb, CancellationToken ct)
    {
        try
        {
            var bgra = await DecodeWithWicToBgraInternalAsync(filePath, maxEdgePx, preferEmbeddedThumb, ct).ConfigureAwait(false);
            if (bgra is null) return null;

            var info = new SKImageInfo(bgra.Width, bgra.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var skBitmap = new SKBitmap();
            var pinned = System.Runtime.InteropServices.GCHandle.Alloc(bgra.BgraPixels, System.Runtime.InteropServices.GCHandleType.Pinned);
            try
            {
                skBitmap.InstallPixels(info, pinned.AddrOfPinnedObject(), bgra.Stride);
                using var img = SKImage.FromBitmap(skBitmap);
                using var data = img.Encode(SKEncodedImageFormat.Jpeg, 82);
                return data?.ToArray();
            }
            finally
            {
                pinned.Free();
            }
        }
        catch
        {
            return null;
        }
    }

    private static Task<DecodedImageBuffer?> DecodeWithWicToBgraAsync(string filePath, int maxEdgePx, CancellationToken ct)
        => DecodeWithWicToBgraInternalAsync(filePath, maxEdgePx, preferEmbeddedThumb: false, ct);

    private static async Task<DecodedImageBuffer?> DecodeWithWicToBgraInternalAsync(
        string filePath,
        int maxEdgePx,
        bool preferEmbeddedThumb,
        CancellationToken ct)
    {
        try
        {
            await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, useAsync: true);
            using var ras = fs.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(ras).AsTask(ct).ConfigureAwait(false);

            // Try fast embedded EXIF/RAW thumbnail only when it is high enough resolution to stay crisp
            if (preferEmbeddedThumb && maxEdgePx <= 400)
            {
                try
                {
                    using var thumbStream = await decoder.GetThumbnailAsync().AsTask(ct).ConfigureAwait(false);
                    var thumbDecoder = await BitmapDecoder.CreateAsync(thumbStream).AsTask(ct).ConfigureAwait(false);
                    var minThumbEdge = Math.Max(240, (int)(maxEdgePx * 0.85));
                    if (Math.Max(thumbDecoder.OrientedPixelWidth, thumbDecoder.OrientedPixelHeight) >= minThumbEdge)
                    {
                        return await ExtractScaledPixelsFromDecoderAsync(thumbDecoder, maxEdgePx, ct).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // No usable embedded thumbnail; fall through to full WIC frame decode
                }
            }

            return await ExtractScaledPixelsFromDecoderAsync(decoder, maxEdgePx, ct).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<DecodedImageBuffer> ExtractScaledPixelsFromDecoderAsync(
        BitmapDecoder decoder,
        int maxEdgePx,
        CancellationToken ct)
    {
        var origW = decoder.PixelWidth;
        var origH = decoder.PixelHeight;
        var orientedW = decoder.OrientedPixelWidth;
        var orientedH = decoder.OrientedPixelHeight;

        var scale = maxEdgePx > 0 ? Math.Min(1.0, (double)maxEdgePx / Math.Max(origW, origH)) : 1.0;
        var scaledW = Math.Max(1u, (uint)Math.Round(origW * scale));
        var scaledH = Math.Max(1u, (uint)Math.Round(origH * scale));

        var transform = new BitmapTransform
        {
            ScaledWidth = scaledW,
            ScaledHeight = scaledH,
            InterpolationMode = BitmapInterpolationMode.Fant
        };

        var pixelData = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            transform,
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.ColorManageToSRgb).AsTask(ct).ConfigureAwait(false);

        var bytes = pixelData.DetachPixelData();
        var swapped = (origW != orientedW) || (origH != orientedH);
        var finalW = (int)(swapped ? scaledH : scaledW);
        var finalH = (int)(swapped ? scaledW : scaledH);

        return new DecodedImageBuffer(bytes, finalW, finalH, finalW * 4);
    }
}
