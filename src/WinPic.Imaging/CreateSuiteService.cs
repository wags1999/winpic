using System.Runtime.InteropServices;
using SkiaSharp;
using WinPic.Core.Abstractions;
using WinPic.Core.Models;

namespace WinPic.Imaging;

/// <summary>
/// Phase 4 Computational Photography "Create" Suite:
/// - Auto Collage (Grid, Hero+Strip, Polaroid Board, Blended Mosaic) with face-aware smart cropping
/// - Panorama Stitcher (multi-scale overlap alignment, gain compensation, cosine seam feathering, auto-crop)
/// - Photo Fuse (auto-aligned burst/group photo region swapping with boundary color matching & soft feather blending)
/// </summary>
public sealed class CreateSuiteService : ICreateSuiteService
{
    private readonly IImageDecoder _decoder;

    public CreateSuiteService(IImageDecoder decoder)
    {
        _decoder = decoder;
    }

    // ─── 1. AUTO COLLAGE ───

    public async Task<(DecodedImageBuffer? Result, string? Error)> CreateCollageAsync(
        IReadOnlyList<(string FilePath, MediaType MediaType, string Caption, IReadOnlyList<FaceRegionItem>? Faces)> inputs,
        CollageOptions options,
        CancellationToken ct = default)
    {
        var validInputs = inputs.Where(i => i.MediaType != MediaType.Video && File.Exists(i.FilePath)).Take(16).ToList();
        if (validInputs.Count == 0) return (null, "Select at least one photo to create a collage.");

        var canvasW = Math.Clamp(options.CanvasWidth, 600, 6000);
        var canvasH = Math.Clamp(options.CanvasHeight, 600, 6000);
        var spacing = Math.Clamp(options.SpacingPx, 0, 80);
        var cornerR = Math.Clamp(options.CornerRadiusPx, 0, 48);
        var bgColor = SKColor.TryParse(options.BackgroundHex, out var parsed) ? parsed : new SKColor(24, 24, 27);

        var decodedBitmaps = new List<(SKBitmap Bmp, string Caption, IReadOnlyList<FaceRegionItem>? Faces)>();
        try
        {
            var decodeEdge = Math.Clamp(Math.Max(canvasW, canvasH), 1000, 2400);
            foreach (var item in validInputs)
            {
                ct.ThrowIfCancellationRequested();
                var buf = await _decoder.DecodeBgraAsync(item.FilePath, item.MediaType, decodeEdge, ct).ConfigureAwait(false);
                if (buf is not null)
                {
                    decodedBitmaps.Add((BufferToSkBitmap(buf), item.Caption, item.Faces));
                }
            }

            if (decodedBitmaps.Count == 0) return (null, "Could not decode any of the selected photos.");

            using var outBmp = new SKBitmap(canvasW, canvasH, SKColorType.Bgra8888, SKAlphaType.Premul);
            using (var canvas = new SKCanvas(outBmp))
            {
                canvas.Clear(bgColor);

                var topOffset = spacing;
                if (!string.IsNullOrWhiteSpace(options.TitleText))
                {
                    var titleH = Math.Max(48, canvasH / 16);
                    using var titleFont = new SKFont(SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold), titleH * 0.56f);
                    using var titlePaint = new SKPaint
                    {
                        Color = IsDarkColor(bgColor) ? SKColors.White : new SKColor(24, 24, 27),
                        IsAntialias = true
                    };
                    canvas.DrawText(options.TitleText.Trim(), canvasW * 0.5f, spacing + titleH * 0.68f, SKTextAlign.Center, titleFont, titlePaint);
                    topOffset += titleH + spacing / 2;
                }

                var workRect = new SKRect(spacing, topOffset, canvasW - spacing, canvasH - spacing);

                if (options.Layout == CollageLayoutMode.PolaroidBoard)
                {
                    DrawPolaroidBoard(canvas, workRect, decodedBitmaps, options);
                }
                else if (options.Layout == CollageLayoutMode.BlendedMosaic)
                {
                    DrawBlendedMosaic(canvas, workRect, decodedBitmaps, options);
                }
                else
                {
                    var cells = ComputeCollageCells(workRect, decodedBitmaps.Count, options.Layout, spacing);
                    for (var i = 0; i < Math.Min(cells.Count, decodedBitmaps.Count); i++)
                    {
                        var (bmp, caption, faces) = decodedBitmaps[i];
                        var cell = cells[i];
                        DrawFaceAwareCell(canvas, bmp, cell, cornerR, options.FaceAwareCrop ? faces : null);

                        if (options.ShowCaptions && !string.IsNullOrWhiteSpace(caption))
                        {
                            DrawCellCaptionBanner(canvas, cell, caption, cornerR);
                        }
                    }
                }
            }

            return (SkBitmapToBuffer(outBmp), null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return (null, $"Collage error: {ex.Message}");
        }
        finally
        {
            foreach (var (bmp, _, _) in decodedBitmaps) bmp.Dispose();
        }
    }

    private static List<SKRect> ComputeCollageCells(SKRect bounds, int count, CollageLayoutMode layout, float spacing)
    {
        var cells = new List<SKRect>(count);
        if (count <= 0) return cells;

        if (layout == CollageLayoutMode.HeroAndStrip && count >= 2)
        {
            if (bounds.Height > bounds.Width)
            {
                // Portrait canvas: hero on top, horizontal strip across the bottom
                var heroH = bounds.Height * 0.64f - spacing * 0.5f;
                cells.Add(new SKRect(bounds.Left, bounds.Top, bounds.Right, bounds.Top + heroH));

                var stripTop = bounds.Top + heroH + spacing;
                var stripH = bounds.Bottom - stripTop;
                var stripCount = count - 1;
                var cellWStrip = (bounds.Width - spacing * (stripCount - 1)) / stripCount;
                for (var i = 0; i < stripCount; i++)
                {
                    var left = bounds.Left + i * (cellWStrip + spacing);
                    cells.Add(new SKRect(left, stripTop, left + cellWStrip, stripTop + stripH));
                }
            }
            else
            {
                // Landscape canvas: hero on left, vertical strip on the right
                var heroW = bounds.Width * 0.64f - spacing * 0.5f;
                cells.Add(new SKRect(bounds.Left, bounds.Top, bounds.Left + heroW, bounds.Bottom));

                var stripLeft = bounds.Left + heroW + spacing;
                var stripW = bounds.Right - stripLeft;
                var stripCount = count - 1;
                var cellH = (bounds.Height - spacing * (stripCount - 1)) / stripCount;
                for (var i = 0; i < stripCount; i++)
                {
                    var top = bounds.Top + i * (cellH + spacing);
                    cells.Add(new SKRect(stripLeft, top, stripLeft + stripW, top + cellH));
                }
            }
            return cells;
        }

        int cols, rows;
        switch (layout)
        {
            case CollageLayoutMode.Grid2x2: cols = 2; rows = 2; break;
            case CollageLayoutMode.Grid3x2:
                if (bounds.Height > bounds.Width) { cols = 2; rows = 3; }
                else { cols = 3; rows = 2; }
                break;
            case CollageLayoutMode.Grid3x3: cols = 3; rows = 3; break;
            default:
                cols = (int)Math.Ceiling(Math.Sqrt(count * (bounds.Width / Math.Max(1f, bounds.Height))));
                cols = Math.Clamp(cols, 1, count);
                rows = (int)Math.Ceiling(count / (double)cols);
                break;
        }

        var cellW = (bounds.Width - spacing * (cols - 1)) / cols;
        var cellHStd = (bounds.Height - spacing * (rows - 1)) / rows;

        for (var r = 0; r < rows; r++)
        {
            var remaining = count - r * cols;
            if (remaining <= 0) break;
            var rowCols = Math.Min(cols, remaining);
            // Stretch last partial row smoothly across full width in AutoGrid
            var thisRowCellW = (layout == CollageLayoutMode.AutoGrid && rowCols < cols)
                ? (bounds.Width - spacing * (rowCols - 1)) / rowCols
                : cellW;

            var top = bounds.Top + r * (cellHStd + spacing);
            for (var c = 0; c < rowCols; c++)
            {
                var left = bounds.Left + c * (thisRowCellW + spacing);
                cells.Add(new SKRect(left, top, left + thisRowCellW, top + cellHStd));
            }
        }
        return cells;
    }

    private static void DrawPolaroidBoard(
        SKCanvas canvas,
        SKRect bounds,
        List<(SKBitmap Bmp, string Caption, IReadOnlyList<FaceRegionItem>? Faces)> items,
        CollageOptions options)
    {
        var cells = ComputeCollageCells(bounds, items.Count, CollageLayoutMode.AutoGrid, Math.Max(18, options.SpacingPx));
        float[] tilts = [-4.5f, 3.2f, -2.6f, 4.8f, -3.5f, 2.4f, -4.0f, 3.8f];

        for (var i = 0; i < Math.Min(cells.Count, items.Count); i++)
        {
            var (bmp, caption, faces) = items[i];
            var cell = cells[i];
            var pad = Math.Min(cell.Width, cell.Height) * 0.055f;
            var bottomChin = Math.Min(cell.Width, cell.Height) * 0.17f;

            var cardRect = new SKRect(cell.Left + pad, cell.Top + pad, cell.Right - pad, cell.Bottom - pad);
            var photoRect = new SKRect(cardRect.Left + pad, cardRect.Top + pad, cardRect.Right - pad, cardRect.Bottom - bottomChin);

            canvas.Save();
            canvas.RotateDegrees(tilts[i % tilts.Length], cardRect.MidX, cardRect.MidY);

            // Soft drop shadow + white Polaroid frame
            using var shadowPaint = new SKPaint
            {
                Color = new SKColor(0, 0, 0, 110),
                MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 10f)
            };
            canvas.DrawRect(new SKRect(cardRect.Left + 6, cardRect.Top + 8, cardRect.Right + 6, cardRect.Bottom + 8), shadowPaint);

            using var framePaint = new SKPaint { Color = new SKColor(250, 250, 248), IsAntialias = true };
            canvas.DrawRect(cardRect, framePaint);

            DrawFaceAwareCell(canvas, bmp, photoRect, 0, options.FaceAwareCrop ? faces : null);

            if (options.ShowCaptions && !string.IsNullOrWhiteSpace(caption))
            {
                using var font = new SKFont(SKTypeface.FromFamilyName("Segoe UI"), Math.Clamp(bottomChin * 0.36f, 11f, 24f));
                using var txtPaint = new SKPaint { Color = new SKColor(40, 40, 45), IsAntialias = true };
                canvas.DrawText(caption.Trim(), cardRect.MidX, cardRect.Bottom - bottomChin * 0.34f, SKTextAlign.Center, font, txtPaint);
            }

            canvas.Restore();
        }
    }

    private static void DrawBlendedMosaic(
        SKCanvas canvas,
        SKRect bounds,
        List<(SKBitmap Bmp, string Caption, IReadOnlyList<FaceRegionItem>? Faces)> items,
        CollageOptions options)
    {
        var cells = ComputeCollageCells(bounds, items.Count, CollageLayoutMode.AutoGrid, 0);
        for (var i = 0; i < Math.Min(cells.Count, items.Count); i++)
        {
            var (bmp, _, faces) = items[i];
            var cell = cells[i];
            var expand = Math.Min(cell.Width, cell.Height) * 0.08f;
            var expanded = new SKRect(
                Math.Max(bounds.Left, cell.Left - expand),
                Math.Max(bounds.Top, cell.Top - expand),
                Math.Min(bounds.Right, cell.Right + expand),
                Math.Min(bounds.Bottom, cell.Bottom + expand));

            using var layerPaint = new SKPaint();
            canvas.SaveLayer(expanded, layerPaint);
            DrawFaceAwareCell(canvas, bmp, expanded, 0, options.FaceAwareCrop ? faces : null);

            // Soft feathered elliptical fade near borders
            using var maskPaint = new SKPaint
            {
                BlendMode = SKBlendMode.DstIn,
                Shader = SKShader.CreateRadialGradient(
                    new SKPoint(expanded.MidX, expanded.MidY),
                    Math.Max(expanded.Width, expanded.Height) * 0.62f,
                    [SKColors.White, SKColors.White, new SKColor(255, 255, 255, 0)],
                    [0f, 0.72f, 1.0f],
                    SKShaderTileMode.Clamp)
            };
            canvas.DrawRect(expanded, maskPaint);
            canvas.Restore();
        }
    }

    private static void DrawFaceAwareCell(
        SKCanvas canvas,
        SKBitmap bmp,
        SKRect destRect,
        float cornerRadius,
        IReadOnlyList<FaceRegionItem>? faces)
    {
        var srcRect = ComputeFaceAwareSourceCrop(bmp.Width, bmp.Height, destRect.Width / Math.Max(1f, destRect.Height), faces);

        canvas.Save();
        if (cornerRadius > 0.5f)
        {
            using var clipPath = new SKPath();
            clipPath.AddRoundRect(destRect, cornerRadius, cornerRadius);
            canvas.ClipPath(clipPath, antialias: true);
        }
        else
        {
            canvas.ClipRect(destRect);
        }

        using var paint = new SKPaint { IsAntialias = true };
        canvas.DrawBitmap(bmp, srcRect, destRect, paint);
        canvas.Restore();
    }

    internal static SKRect ComputeFaceAwareSourceCrop(
        int srcW,
        int srcH,
        float targetAspect,
        IReadOnlyList<FaceRegionItem>? faces)
    {
        var srcAspect = srcW / (float)Math.Max(1, srcH);
        float cropW, cropH;
        if (srcAspect > targetAspect)
        {
            cropH = srcH;
            cropW = cropH * targetAspect;
        }
        else
        {
            cropW = srcW;
            cropH = cropW / Math.Max(0.05f, targetAspect);
        }

        var cx = srcW * 0.5f;
        var cy = srcH * 0.5f;
        if (faces is { Count: > 0 })
        {
            float sumX = 0, sumY = 0;
            foreach (var f in faces)
            {
                sumX += (f.RectX + f.RectW * 0.5f) * srcW;
                sumY += (f.RectY + f.RectH * 0.5f) * srcH;
            }
            cx = sumX / faces.Count;
            cy = sumY / faces.Count;
        }

        var left = Math.Clamp(cx - cropW * 0.5f, 0f, Math.Max(0f, srcW - cropW));
        var top = Math.Clamp(cy - cropH * 0.5f, 0f, Math.Max(0f, srcH - cropH));
        return new SKRect(left, top, left + cropW, top + cropH);
    }

    private static void DrawCellCaptionBanner(SKCanvas canvas, SKRect cell, string caption, float cornerR)
    {
        var bannerH = Math.Clamp(cell.Height * 0.14f, 24f, 44f);
        var bannerRect = new SKRect(cell.Left, cell.Bottom - bannerH, cell.Right, cell.Bottom);
        canvas.Save();
        if (cornerR > 0.5f)
        {
            using var clip = new SKPath();
            clip.AddRoundRect(cell, cornerR, cornerR);
            canvas.ClipPath(clip, antialias: true);
        }
        using var bg = new SKPaint { Color = new SKColor(0, 0, 0, 165) };
        canvas.DrawRect(bannerRect, bg);
        using var font = new SKFont(SKTypeface.FromFamilyName("Segoe UI"), bannerH * 0.46f);
        using var fg = new SKPaint { Color = SKColors.White, IsAntialias = true };
        canvas.DrawText(caption.Trim(), cell.Left + 10, bannerRect.Bottom - bannerH * 0.3f, SKTextAlign.Left, font, fg);
        canvas.Restore();
    }

    // ─── 2. PANORAMA STITCHER ───

    public async Task<(DecodedImageBuffer? Result, string? Error)> StitchPanoramaAsync(
        IReadOnlyList<(string FilePath, MediaType MediaType)> inputs,
        PanoramaOptions options,
        CancellationToken ct = default)
    {
        var valid = inputs.Where(i => i.MediaType != MediaType.Video && File.Exists(i.FilePath)).Take(8).ToList();
        if (valid.Count < 2) return (null, "Select at least 2 overlapping photos to stitch a panorama.");

        var frames = new List<DecodedImageBuffer>(valid.Count);
        var perFrameMax = Math.Clamp(options.MaxOutputEdgePx / Math.Max(2, valid.Count / 2 + 1), 1000, 2200);
        foreach (var (path, mediaType) in valid)
        {
            ct.ThrowIfCancellationRequested();
            var dec = await _decoder.DecodeBgraAsync(path, mediaType, perFrameMax, ct).ConfigureAwait(false);
            if (dec is not null) frames.Add(dec);
        }

        if (frames.Count < 2) return (null, "Could not decode enough photos for panorama stitching.");

        var horizontal = options.Orientation != PanoramaOrientation.Vertical;
        return await Task.Run<(DecodedImageBuffer?, string?)>(() =>
        {
            // Normalize all frames to consistent cross-axis size (height for horizontal, width for vertical)
            var normalized = NormalizePanoramaFrames(frames, horizontal);
            var n = normalized.Count;

            // Compute pairwise translation offsets (dx, dy) between frame i and frame i+1
            var cumX = new int[n];
            var cumY = new int[n];
            var gains = new float[n];
            gains[0] = 1f;

            for (var i = 0; i < n - 1; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (dx, dy, gainRatio) = FindPairwiseOverlap(normalized[i], normalized[i + 1], horizontal, ct);
                cumX[i + 1] = cumX[i] + dx;
                cumY[i + 1] = cumY[i] + dy;
                gains[i + 1] = options.GainCompensation
                    ? Math.Clamp(gains[i] * gainRatio, 0.78f, 1.28f)
                    : 1f;
            }

            // Compute global bounding box
            var minX = int.MaxValue;
            var minY = int.MaxValue;
            var maxX = int.MinValue;
            var maxY = int.MinValue;
            for (var i = 0; i < n; i++)
            {
                minX = Math.Min(minX, cumX[i]);
                minY = Math.Min(minY, cumY[i]);
                maxX = Math.Max(maxX, cumX[i] + normalized[i].Width);
                maxY = Math.Max(maxY, cumY[i] + normalized[i].Height);
            }

            var outW = maxX - minX;
            var outH = maxY - minY;
            if (outW <= 0 || outH <= 0 || (long)outW * outH > 64_000_000)
            {
                return (null, "Calculated panorama canvas size is out of bounds.");
            }

            // Accumulate weighted RGB using smooth raised-cosine feather weights inside each frame
            var accR = new float[outW * outH];
            var accG = new float[outW * outH];
            var accB = new float[outW * outH];
            var accW = new float[outW * outH];

            for (var i = 0; i < n; i++)
            {
                ct.ThrowIfCancellationRequested();
                var f = normalized[i];
                var ox = cumX[i] - minX;
                var oy = cumY[i] - minY;
                var gain = gains[i];
                var featherX = Math.Max(4f, f.Width * Math.Clamp(options.FeatherWidthFraction, 0.1f, 0.49f));
                var featherY = Math.Max(4f, f.Height * Math.Clamp(options.FeatherWidthFraction, 0.1f, 0.49f));

                for (var y = 0; y < f.Height; y++)
                {
                    var wy = horizontal
                        ? 1f
                        : ComputeCosineEdgeWeight(y, f.Height, featherY, isFirst: i == 0, isLast: i == n - 1);
                    var dstRow = (oy + y) * outW;
                    var srcRow = y * f.Width * 4;

                    for (var x = 0; x < f.Width; x++)
                    {
                        var wx = horizontal
                            ? ComputeCosineEdgeWeight(x, f.Width, featherX, isFirst: i == 0, isLast: i == n - 1)
                            : 1f;
                        var w = Math.Max(0.001f, wx * wy);
                        var srcOff = srcRow + x * 4;
                        var dstIdx = dstRow + (ox + x);

                        accB[dstIdx] += f.BgraPixels[srcOff] * gain * w;
                        accG[dstIdx] += f.BgraPixels[srcOff + 1] * gain * w;
                        accR[dstIdx] += f.BgraPixels[srcOff + 2] * gain * w;
                        accW[dstIdx] += w;
                    }
                }
            }

            var outPixels = new byte[outW * outH * 4];
            for (var p = 0; p < outW * outH; p++)
            {
                var off = p * 4;
                if (accW[p] > 0.0001f)
                {
                    var inv = 1f / accW[p];
                    outPixels[off] = (byte)Math.Clamp((int)MathF.Round(accB[p] * inv), 0, 255);
                    outPixels[off + 1] = (byte)Math.Clamp((int)MathF.Round(accG[p] * inv), 0, 255);
                    outPixels[off + 2] = (byte)Math.Clamp((int)MathF.Round(accR[p] * inv), 0, 255);
                    outPixels[off + 3] = 255;
                }
                else
                {
                    outPixels[off + 3] = 255;
                }
            }

            var result = new DecodedImageBuffer(outPixels, outW, outH, outW * 4);

            // Auto-crop inscribed rectangle (removes slight drift margin bands)
            if (options.AutoCropInscribed)
            {
                var cropTop = 0;
                var cropBottom = outH;
                var cropLeft = 0;
                var cropRight = outW;
                if (horizontal)
                {
                    for (var i = 0; i < n; i++)
                    {
                        cropTop = Math.Max(cropTop, cumY[i] - minY);
                        cropBottom = Math.Min(cropBottom, (cumY[i] - minY) + normalized[i].Height);
                    }
                }
                else
                {
                    for (var i = 0; i < n; i++)
                    {
                        cropLeft = Math.Max(cropLeft, cumX[i] - minX);
                        cropRight = Math.Min(cropRight, (cumX[i] - minX) + normalized[i].Width);
                    }
                }

                if (cropRight - cropLeft > outW * 0.5 && cropBottom - cropTop > outH * 0.5)
                {
                    result = CropBuffer(result, cropLeft, cropTop, cropRight - cropLeft, cropBottom - cropTop);
                }
            }

            if (options.MaxOutputEdgePx > 0 && Math.Max(result.Width, result.Height) > options.MaxOutputEdgePx)
            {
                result = ResizeBuffer(result, options.MaxOutputEdgePx);
            }

            return (result, null);
        }, ct).ConfigureAwait(false);
    }

    private static List<DecodedImageBuffer> NormalizePanoramaFrames(List<DecodedImageBuffer> frames, bool horizontal)
    {
        var targetAxis = horizontal
            ? frames.Min(f => f.Height)
            : frames.Min(f => f.Width);

        var list = new List<DecodedImageBuffer>(frames.Count);
        foreach (var f in frames)
        {
            if (horizontal && f.Height == targetAxis) { list.Add(f); continue; }
            if (!horizontal && f.Width == targetAxis) { list.Add(f); continue; }

            var scale = horizontal ? targetAxis / (double)f.Height : targetAxis / (double)f.Width;
            var nw = Math.Max(16, (int)Math.Round(f.Width * scale));
            var nh = Math.Max(16, (int)Math.Round(f.Height * scale));
            list.Add(ResizeExact(f, nw, nh));
        }
        return list;
    }

    private static (int Dx, int Dy, float GainRatio) FindPairwiseOverlap(
        DecodedImageBuffer leftImg,
        DecodedImageBuffer rightImg,
        bool horizontal,
        CancellationToken ct)
    {
        // Downscale to ~200px analysis resolution for fast < 15ms overlap correlation
        const int analysisEdge = 200;
        var scale = Math.Min(1.0, analysisEdge / (double)Math.Max(leftImg.Width, leftImg.Height));
        var aW = Math.Max(24, (int)Math.Round(leftImg.Width * scale));
        var aH = Math.Max(24, (int)Math.Round(leftImg.Height * scale));
        var bW = Math.Max(24, (int)Math.Round(rightImg.Width * scale));
        var bH = Math.Max(24, (int)Math.Round(rightImg.Height * scale));

        var lumaA = ToDownscaledLuma(leftImg, aW, aH);
        var lumaB = ToDownscaledLuma(rightImg, bW, bH);

        var bestScore = double.MaxValue;
        var bestDxSmall = horizontal ? (int)(aW * 0.72) : 0;
        var bestDySmall = horizontal ? 0 : (int)(aH * 0.72);
        var bestGain = 1f;

        if (horizontal)
        {
            var minDx = (int)(aW * 0.35);
            var maxDx = (int)(aW * 0.88);
            var maxDriftY = Math.Max(2, (int)(aH * 0.08));

            for (var dx = minDx; dx <= maxDx; dx += 2)
            {
                ct.ThrowIfCancellationRequested();
                var overlapW = Math.Min(aW - dx, bW);
                if (overlapW < 10) continue;

                for (var dy = -maxDriftY; dy <= maxDriftY; dy += 2)
                {
                    var yStart = Math.Max(0, dy);
                    var yEnd = Math.Min(aH, bH + dy);
                    var overlapH = yEnd - yStart;
                    if (overlapH < 10) continue;

                    double sad = 0, sumA = 0, sumB = 0;
                    var count = 0;
                    for (var y = yStart; y < yEnd; y += 2)
                    {
                        var rowA = y * aW + dx;
                        var rowB = (y - dy) * bW;
                        for (var x = 0; x < overlapW; x += 2)
                        {
                            var va = lumaA[rowA + x];
                            var vb = lumaB[rowB + x];
                            sad += Math.Abs(va - vb);
                            sumA += va;
                            sumB += vb;
                            count++;
                        }
                    }

                    if (count == 0) continue;
                    var mad = sad / count;
                    if (mad < bestScore)
                    {
                        bestScore = mad;
                        bestDxSmall = dx;
                        bestDySmall = dy;
                        bestGain = sumB > 10 ? (float)(sumA / sumB) : 1f;
                    }
                }
            }
        }
        else
        {
            var minDy = (int)(aH * 0.35);
            var maxDy = (int)(aH * 0.88);
            var maxDriftX = Math.Max(2, (int)(aW * 0.08));

            for (var dy = minDy; dy <= maxDy; dy += 2)
            {
                ct.ThrowIfCancellationRequested();
                var overlapH = Math.Min(aH - dy, bH);
                if (overlapH < 10) continue;

                for (var dx = -maxDriftX; dx <= maxDriftX; dx += 2)
                {
                    var xStart = Math.Max(0, dx);
                    var xEnd = Math.Min(aW, bW + dx);
                    var overlapW = xEnd - xStart;
                    if (overlapW < 10) continue;

                    double sad = 0, sumA = 0, sumB = 0;
                    var count = 0;
                    for (var y = 0; y < overlapH; y += 2)
                    {
                        var rowA = (y + dy) * aW;
                        var rowB = y * bW;
                        for (var x = xStart; x < xEnd; x += 2)
                        {
                            var va = lumaA[rowA + x];
                            var vb = lumaB[rowB + (x - dx)];
                            sad += Math.Abs(va - vb);
                            sumA += va;
                            sumB += vb;
                            count++;
                        }
                    }

                    if (count == 0) continue;
                    var mad = sad / count;
                    if (mad < bestScore)
                    {
                        bestScore = mad;
                        bestDxSmall = dx;
                        bestDySmall = dy;
                        bestGain = sumB > 10 ? (float)(sumA / sumB) : 1f;
                    }
                }
            }
        }

        var fullDx = (int)Math.Round(bestDxSmall / scale);
        var fullDy = (int)Math.Round(bestDySmall / scale);
        return (fullDx, fullDy, Math.Clamp(bestGain, 0.80f, 1.25f));
    }

    private static float ComputeCosineEdgeWeight(int pos, int length, float feather, bool isFirst, bool isLast)
    {
        float w = 1f;
        if (!isFirst && pos < feather)
        {
            var t = pos / feather;
            w = Math.Min(w, 0.5f * (1f - MathF.Cos(MathF.PI * t)));
        }
        if (!isLast && pos > length - 1 - feather)
        {
            var t = (length - 1 - pos) / feather;
            w = Math.Min(w, 0.5f * (1f - MathF.Cos(MathF.PI * t)));
        }
        return w;
    }

    // ─── 3. PHOTO FUSE (AUTO-ALIGN + SEAMLESS REGION SWAP) ───

    public async Task<(AlignedPhotoSet? Set, string? Error)> AlignPhotosForFuseAsync(
        IReadOnlyList<(string FilePath, MediaType MediaType)> inputs,
        int baseIndex,
        int maxEdgePx = 1400,
        CancellationToken ct = default)
    {
        var valid = inputs.Where(i => i.MediaType != MediaType.Video && File.Exists(i.FilePath)).Take(6).ToList();
        if (valid.Count < 2) return (null, "Select 2 to 6 similar photos to use Photo Fuse.");

        var decoded = new List<DecodedImageBuffer>(valid.Count);
        foreach (var (path, mediaType) in valid)
        {
            ct.ThrowIfCancellationRequested();
            var buf = await _decoder.DecodeBgraAsync(path, mediaType, maxEdgePx, ct).ConfigureAwait(false);
            if (buf is not null) decoded.Add(buf);
        }

        if (decoded.Count < 2) return (null, "Could not decode selected photos for Photo Fuse.");
        baseIndex = Math.Clamp(baseIndex, 0, decoded.Count - 1);

        return await Task.Run<(AlignedPhotoSet?, string?)>(() =>
        {
            var baseFrame = decoded[baseIndex];
            var targetW = baseFrame.Width;
            var targetH = baseFrame.Height;

            var aligned = new List<DecodedImageBuffer>(decoded.Count);
            var offsets = new List<(int Dx, int Dy)>(decoded.Count);

            for (var i = 0; i < decoded.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var cur = decoded[i];
                if (cur.Width != targetW || cur.Height != targetH)
                {
                    cur = ResizeExact(cur, targetW, targetH);
                }

                if (i == baseIndex)
                {
                    aligned.Add(cur);
                    offsets.Add((0, 0));
                    continue;
                }

                var (dx, dy) = FindSmallTranslationOffset(baseFrame, cur, ct);
                aligned.Add(ShiftBufferClamped(cur, dx, dy));
                offsets.Add((dx, dy));
            }

            return (new AlignedPhotoSet
            {
                BaseIndex = baseIndex,
                Width = targetW,
                Height = targetH,
                AlignedFrames = aligned,
                Offsets = offsets
            }, null);
        }, ct).ConfigureAwait(false);
    }

    public DecodedImageBuffer RenderPhotoFuse(AlignedPhotoSet alignedSet, IReadOnlyList<PhotoFusePatch> patches)
    {
        var baseBuf = alignedSet.AlignedFrames[alignedSet.BaseIndex];
        var w = alignedSet.Width;
        var h = alignedSet.Height;
        var result = (byte[])baseBuf.BgraPixels.Clone();

        foreach (var patch in patches)
        {
            if (patch.DonorIndex < 0 || patch.DonorIndex >= alignedSet.AlignedFrames.Count || patch.DonorIndex == alignedSet.BaseIndex)
                continue;

            var donor = alignedSet.AlignedFrames[patch.DonorIndex].BgraPixels;
            var cx = patch.Cx * w;
            var cy = patch.Cy * h;
            var rx = Math.Max(8f, patch.Rx * w);
            var ry = Math.Max(8f, patch.Ry * h);

            var x0 = Math.Max(0, (int)MathF.Floor(cx - rx));
            var x1 = Math.Min(w - 1, (int)MathF.Ceiling(cx + rx));
            var y0 = Math.Max(0, (int)MathF.Floor(cy - ry));
            var y1 = Math.Min(h - 1, (int)MathF.Ceiling(cy + ry));

            // Boundary ring color-matching (seamless exposure/tint match like Poisson cloning)
            double sumDr = 0, sumDg = 0, sumDb = 0;
            var ringSamples = 0;
            for (var y = y0; y <= y1; y++)
            {
                var ny = (y - cy) / ry;
                var nySq = ny * ny;
                var rowOff = y * w * 4;
                for (var x = x0; x <= x1; x++)
                {
                    var nx = (x - cx) / rx;
                    var distSq = nx * nx + nySq;
                    if (distSq is >= 0.68f and <= 1.0f)
                    {
                        var off = rowOff + x * 4;
                        sumDb += result[off] - donor[off];
                        sumDg += result[off + 1] - donor[off + 1];
                        sumDr += result[off + 2] - donor[off + 2];
                        ringSamples++;
                    }
                }
            }

            var corrB = ringSamples > 0 ? Math.Clamp((float)(sumDb / ringSamples), -35f, 35f) : 0f;
            var corrG = ringSamples > 0 ? Math.Clamp((float)(sumDg / ringSamples), -35f, 35f) : 0f;
            var corrR = ringSamples > 0 ? Math.Clamp((float)(sumDr / ringSamples), -35f, 35f) : 0f;

            // Smooth cosine-feathered elliptical composite
            for (var y = y0; y <= y1; y++)
            {
                var ny = (y - cy) / ry;
                var nySq = ny * ny;
                var rowOff = y * w * 4;
                for (var x = x0; x <= x1; x++)
                {
                    var nx = (x - cx) / rx;
                    var dist = MathF.Sqrt(nx * nx + nySq);
                    if (dist >= 1f) continue;

                    float alpha;
                    if (dist <= 0.58f)
                    {
                        alpha = 1f;
                    }
                    else
                    {
                        var t = (dist - 0.58f) / 0.42f;
                        alpha = 0.5f * (1f + MathF.Cos(MathF.PI * t));
                    }

                    var off = rowOff + x * 4;
                    var db = Math.Clamp(donor[off] + corrB, 0f, 255f);
                    var dg = Math.Clamp(donor[off + 1] + corrG, 0f, 255f);
                    var dr = Math.Clamp(donor[off + 2] + corrR, 0f, 255f);

                    result[off] = (byte)Math.Clamp((int)MathF.Round(result[off] * (1f - alpha) + db * alpha), 0, 255);
                    result[off + 1] = (byte)Math.Clamp((int)MathF.Round(result[off + 1] * (1f - alpha) + dg * alpha), 0, 255);
                    result[off + 2] = (byte)Math.Clamp((int)MathF.Round(result[off + 2] * (1f - alpha) + dr * alpha), 0, 255);
                }
            }
        }

        return new DecodedImageBuffer(result, w, h, w * 4);
    }

    public async Task<(string? OutputPath, string? Error)> SaveBufferAsJpegAsync(
        DecodedImageBuffer buffer,
        string outputPath,
        int quality = 92,
        CancellationToken ct = default)
    {
        try
        {
            var dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            using var bmp = BufferToSkBitmap(buffer);
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Jpeg, Math.Clamp(quality, 60, 100));
            if (data is null) return (null, "Failed to encode JPEG.");

            var tmp = outputPath + ".winpic_create.tmp";
            await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true))
            {
                data.SaveTo(fs);
                await fs.FlushAsync(ct).ConfigureAwait(false);
            }

            if (File.Exists(outputPath)) File.Replace(tmp, outputPath, null);
            else File.Move(tmp, outputPath);

            return (outputPath, null);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    // ─── Shared Pixel Helpers ───

    private static (int Dx, int Dy) FindSmallTranslationOffset(DecodedImageBuffer reference, DecodedImageBuffer candidate, CancellationToken ct)
    {
        const int smallEdge = 160;
        var scale = Math.Min(1.0, smallEdge / (double)Math.Max(reference.Width, reference.Height));
        var sw = Math.Max(24, (int)Math.Round(reference.Width * scale));
        var sh = Math.Max(24, (int)Math.Round(reference.Height * scale));

        var refLuma = ToDownscaledLuma(reference, sw, sh);
        var candLuma = ToDownscaledLuma(candidate, sw, sh);

        var maxShift = Math.Max(3, (int)(Math.Min(sw, sh) * 0.08));
        var bestMad = double.MaxValue;
        int bestDx = 0, bestDy = 0;

        for (var dy = -maxShift; dy <= maxShift; dy++)
        {
            ct.ThrowIfCancellationRequested();
            for (var dx = -maxShift; dx <= maxShift; dx++)
            {
                var x0 = Math.Max(0, dx);
                var x1 = Math.Min(sw, sw + dx);
                var y0 = Math.Max(0, dy);
                var y1 = Math.Min(sh, sh + dy);

                double sad = 0;
                var count = 0;
                for (var y = y0; y < y1; y += 2)
                {
                    var rOff = y * sw;
                    var cOff = (y - dy) * sw;
                    for (var x = x0; x < x1; x += 2)
                    {
                        sad += Math.Abs(refLuma[rOff + x] - candLuma[cOff + (x - dx)]);
                        count++;
                    }
                }
                if (count == 0) continue;
                var mad = sad / count;
                if (mad < bestMad)
                {
                    bestMad = mad;
                    bestDx = dx;
                    bestDy = dy;
                }
            }
        }

        return ((int)Math.Round(bestDx / scale), (int)Math.Round(bestDy / scale));
    }

    private static DecodedImageBuffer ShiftBufferClamped(DecodedImageBuffer src, int dx, int dy)
    {
        if (dx == 0 && dy == 0) return src;
        var w = src.Width;
        var h = src.Height;
        var dst = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            var sy = Math.Clamp(y - dy, 0, h - 1);
            var dstRow = y * w * 4;
            var srcRow = sy * w * 4;
            for (var x = 0; x < w; x++)
            {
                var sx = Math.Clamp(x - dx, 0, w - 1);
                var dOff = dstRow + x * 4;
                var sOff = srcRow + sx * 4;
                dst[dOff] = src.BgraPixels[sOff];
                dst[dOff + 1] = src.BgraPixels[sOff + 1];
                dst[dOff + 2] = src.BgraPixels[sOff + 2];
                dst[dOff + 3] = src.BgraPixels[sOff + 3];
            }
        }
        return new DecodedImageBuffer(dst, w, h, w * 4);
    }

    private static byte[] ToDownscaledLuma(DecodedImageBuffer src, int targetW, int targetH)
    {
        var resized = ResizeExact(src, targetW, targetH);
        var luma = new byte[targetW * targetH];
        var px = resized.BgraPixels;
        for (var i = 0; i < luma.Length; i++)
        {
            var off = i * 4;
            luma[i] = (byte)Math.Clamp((int)(0.114f * px[off] + 0.587f * px[off + 1] + 0.299f * px[off + 2]), 0, 255);
        }
        return luma;
    }

    private static DecodedImageBuffer CropBuffer(DecodedImageBuffer src, int x, int y, int w, int h)
    {
        var dst = new byte[w * h * 4];
        for (var row = 0; row < h; row++)
        {
            Buffer.BlockCopy(src.BgraPixels, ((y + row) * src.Width + x) * 4, dst, row * w * 4, w * 4);
        }
        return new DecodedImageBuffer(dst, w, h, w * 4);
    }

    private static DecodedImageBuffer ResizeBuffer(DecodedImageBuffer src, int maxEdge)
    {
        var scale = maxEdge / (double)Math.Max(src.Width, src.Height);
        var nw = Math.Max(1, (int)Math.Round(src.Width * scale));
        var nh = Math.Max(1, (int)Math.Round(src.Height * scale));
        return ResizeExact(src, nw, nh);
    }

    private static DecodedImageBuffer ResizeExact(DecodedImageBuffer src, int nw, int nh)
    {
        using var srcBmp = BufferToSkBitmap(src);
        using var dstBmp = srcBmp.Resize(new SKImageInfo(nw, nh, SKColorType.Bgra8888, SKAlphaType.Premul), SKSamplingOptions.Default);
        return SkBitmapToBuffer(dstBmp ?? srcBmp);
    }

    private static bool IsDarkColor(SKColor c) => (0.299 * c.Red + 0.587 * c.Green + 0.114 * c.Blue) < 128;

    private static SKBitmap BufferToSkBitmap(DecodedImageBuffer buffer)
    {
        var bmp = new SKBitmap(new SKImageInfo(buffer.Width, buffer.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        Marshal.Copy(buffer.BgraPixels, 0, bmp.GetPixels(), buffer.BgraPixels.Length);
        return bmp;
    }

    private static DecodedImageBuffer SkBitmapToBuffer(SKBitmap bmp)
    {
        var bytes = new byte[bmp.Width * bmp.Height * 4];
        Marshal.Copy(bmp.GetPixels(), bytes, 0, bytes.Length);
        return new DecodedImageBuffer(bytes, bmp.Width, bmp.Height, bmp.Width * 4);
    }
}
