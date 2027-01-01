using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using SkiaSharp;
using Windows.Graphics.Imaging;
using WinPic.Core.Abstractions;
using WinPic.Core.Models;

namespace WinPic.Imaging;

/// <summary>
/// High-speed non-destructive photo editing, live RGB histogram, Auto Adjust,
/// .winpic_originals backup vault, and full-resolution batch export engine.
/// Operates in parallel floating-point pixel passes for 60 FPS interactive previews and full-res exports.
/// </summary>
public sealed class PhotoEditPipelineService : IPhotoEditService
{
    private const string OriginalsVaultDirName = ".winpic_originals";

    private static readonly string[] PreservedExifKeys =
    [
        "System.Photo.DateTaken",
        "System.Photo.CameraManufacturer",
        "System.Photo.CameraModel",
        "System.GPS.Latitude",
        "System.GPS.LatitudeRef",
        "System.GPS.Longitude",
        "System.GPS.LongitudeRef",
        "System.Rating",
        "System.Title",
        "System.Keywords"
    ];

    private readonly IImageDecoder _decoder;

    public PhotoEditPipelineService(IImageDecoder decoder)
    {
        _decoder = decoder;
    }

    public (DecodedImageBuffer Rendered, HistogramData Histogram) Render(
        DecodedImageBuffer source,
        PhotoEditRecipe recipe,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        // 1. Geometry Pass (Rotate 90, Flip, Straighten with auto-zoom, Normalized Crop)
        var working = ApplyGeometry(source, recipe);
        var width = working.Width;
        var height = working.Height;
        var pixels = (byte[])working.BgraPixels.Clone();

        // 2. Retouch Pass (Red-Eye Removal & Spot Healing)
        if (recipe.RetouchOps.Count > 0)
        {
            ApplyRetouchOps(pixels, width, height, recipe.RetouchOps);
        }

        // 3. Detail Pass (Denoise / Clarity / Sharpen) if active
        if (recipe.Denoise > 0.01f)
        {
            ApplyBoxBlurBlend(pixels, width, height, radius: 1, strength: Math.Clamp(recipe.Denoise * 0.65f, 0f, 0.7f));
        }

        // 4. Parallel Float Tone + Color + Creative/B&W Preset + Vignette Pass
        var hasColorTone =
            Math.Abs(recipe.Exposure) >= 0.005f ||
            Math.Abs(recipe.Contrast) >= 0.005f ||
            Math.Abs(recipe.Highlights) >= 0.005f ||
            Math.Abs(recipe.Shadows) >= 0.005f ||
            Math.Abs(recipe.Whites) >= 0.005f ||
            Math.Abs(recipe.Blacks) >= 0.005f ||
            Math.Abs(recipe.Temperature) >= 0.005f ||
            Math.Abs(recipe.Tint) >= 0.005f ||
            Math.Abs(recipe.Vibrance) >= 0.005f ||
            Math.Abs(recipe.Saturation) >= 0.005f ||
            recipe.Preset != EditPreset.None ||
            Math.Abs(recipe.Vignette) >= 0.005f;

        if (hasColorTone)
        {
            ApplyToneColorAndVignetteParallel(pixels, width, height, recipe, ct);
        }

        if (Math.Abs(recipe.Clarity) >= 0.01f)
        {
            ApplyUnsharpMask(pixels, width, height, radius: 4, amount: recipe.Clarity * 0.55f);
        }

        if (recipe.Sharpen >= 0.01f)
        {
            ApplyUnsharpMask(pixels, width, height, radius: 1, amount: recipe.Sharpen * 1.15f);
        }

        // 5. Compute Live 256-bin RGB + Luminance Histogram
        var histogram = ComputeHistogram(pixels, width, height);
        return (new DecodedImageBuffer(pixels, width, height, width * 4), histogram);
    }

    public PhotoEditRecipe ComputeAutoAdjust(DecodedImageBuffer source, PhotoEditRecipe current)
    {
        var next = current.Clone();
        var data = source.BgraPixels;
        var totalPixels = source.Width * source.Height;
        if (totalPixels <= 0) return next;

        // Subsample up to ~60k pixels for instant < 2 ms analysis
        var step = Math.Max(1, totalPixels / 60_000);
        var lumaBins = new int[256];
        double sumR = 0, sumG = 0, sumB = 0, sumSat = 0;
        int sampled = 0;

        for (var p = 0; p < totalPixels; p += step)
        {
            var off = p * 4;
            var b = data[off];
            var g = data[off + 1];
            var r = data[off + 2];

            var luma = (int)Math.Clamp(0.299 * r + 0.587 * g + 0.114 * b, 0, 255);
            lumaBins[luma]++;
            sumR += r;
            sumG += g;
            sumB += b;

            var maxC = Math.Max(r, Math.Max(g, b));
            var minC = Math.Min(r, Math.Min(g, b));
            sumSat += maxC > 0 ? (double)(maxC - minC) / maxC : 0;
            sampled++;
        }

        if (sampled == 0) return next;

        // Find 1st and 99th percentile luminance + mean
        int p01 = 0, p99 = 255;
        int acc = 0;
        var lowTarget = Math.Max(1, sampled / 100);
        var highTarget = Math.Max(1, sampled - sampled / 100);
        for (var i = 0; i < 256; i++)
        {
            acc += lumaBins[i];
            if (acc >= lowTarget) { p01 = i; break; }
        }
        acc = 0;
        for (var i = 0; i < 256; i++)
        {
            acc += lumaBins[i];
            if (acc >= highTarget) { p99 = i; break; }
        }

        var meanR = sumR / sampled;
        var meanG = sumG / sampled;
        var meanB = sumB / sampled;
        var meanLuma = (0.299 * meanR + 0.587 * meanG + 0.114 * meanB) / 255.0;
        var meanSat = sumSat / sampled;

        // Exposure nudge toward balanced mid-tone (~0.46)
        var targetExposure = (0.46 - meanLuma) * 1.4;
        next.Exposure = (float)Math.Round(Math.Clamp(targetExposure, -0.85, 0.85), 2);

        // Blacks / Whites / Contrast based on dynamic range spread
        next.Blacks = (float)Math.Round(Math.Clamp(-(p01 / 255.0) * 0.65, -0.35, 0.15), 2);
        next.Whites = (float)Math.Round(Math.Clamp(((255 - p99) / 255.0) * 0.65, -0.15, 0.35), 2);
        next.Contrast = (float)Math.Round(Math.Clamp((185 - (p99 - p01)) / 240.0 * 0.35 + 0.08, 0.0, 0.35), 2);

        // Shadow lift / highlight recovery when high contrast
        next.Shadows = meanLuma < 0.42 ? 0.22f : 0.10f;
        next.Highlights = p99 > 245 ? -0.20f : -0.05f;

        // Gentle gray-world white balance correction (clamped so sunsets stay warm!)
        var avgGray = (meanR + meanG + meanB) / 3.0;
        if (avgGray > 15)
        {
            var tempBias = (meanB - meanR) / (avgGray * 2.0);
            var tintBias = (meanG - (meanR + meanB) * 0.5) / (avgGray * 2.5);
            next.Temperature = (float)Math.Round(Math.Clamp(tempBias * 0.45, -0.28, 0.28), 2);
            next.Tint = (float)Math.Round(Math.Clamp(-tintBias * 0.40, -0.20, 0.20), 2);
        }

        // Gentle vibrance boost if photo looks flat
        next.Vibrance = (float)Math.Round(meanSat < 0.35 ? 0.18 : 0.08, 2);
        next.Clarity = 0.08f;

        return next;
    }

    public bool HasOriginalBackup(string filePath)
    {
        var backup = ComputeOriginalBackupPath(filePath);
        return !string.IsNullOrEmpty(backup) && File.Exists(backup);
    }

    public string? GetOriginalBackupPath(string filePath)
    {
        var backup = ComputeOriginalBackupPath(filePath);
        return !string.IsNullOrEmpty(backup) && File.Exists(backup) ? backup : null;
    }

    public async Task<(bool Success, string? Error)> SaveOverOriginalAsync(
        string filePath,
        MediaType mediaType,
        PhotoEditRecipe recipe,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return (false, "Source photo not found.");
        }

        if (mediaType == MediaType.Video)
        {
            return (false, "Save Over Original is only supported for photos.");
        }

        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        var format = ext switch
        {
            ".jpg" or ".jpeg" or ".jpe" or ".jfif" => MediaConvertFormat.Jpeg,
            ".png" => MediaConvertFormat.Png,
            ".webp" => MediaConvertFormat.Webp,
            ".tif" or ".tiff" => MediaConvertFormat.Tiff,
            ".bmp" => MediaConvertFormat.Bmp,
            _ => (MediaConvertFormat?)null
        };

        if (format is null)
        {
            return (false, $"Cannot save directly over '{ext}' files (RAW/HEIC originals are protected). Use 'Save Recipe' or 'Export Copy' instead.");
        }

        try
        {
            // 1. WPG Safety: Back up untouched original into hidden .winpic_originals/ vault BEFORE first overwrite!
            var backupPath = ComputeOriginalBackupPath(filePath)!;
            var vaultDir = Path.GetDirectoryName(backupPath)!;
            if (!File.Exists(backupPath))
            {
                Directory.CreateDirectory(vaultDir);
                try { File.SetAttributes(vaultDir, File.GetAttributes(vaultDir) | FileAttributes.Hidden); } catch { }
                File.Copy(filePath, backupPath, overwrite: false);
            }

            // Always render from the pristine original backup so repeated Save Over Original never compounds JPEG compression loss!
            var sourceForRender = File.Exists(backupPath) ? backupPath : filePath;
            var decoded = await _decoder.DecodeBgraAsync(sourceForRender, mediaType, maxEdgePx: 12000, ct).ConfigureAwait(false);
            if (decoded is null) return (false, "Unable to decode full-resolution photo.");

            var (rendered, _) = Render(decoded, recipe, ct);
            var tmpPath = filePath + ".winpic_edit.tmp";
            var origModUtc = File.GetLastWriteTimeUtc(filePath);

            var ok = await EncodeRenderedBufferAsync(rendered, sourceForRender, tmpPath, format.Value, quality: 92, preserveExif: true, ct).ConfigureAwait(false);
            if (!ok || !File.Exists(tmpPath) || new FileInfo(tmpPath).Length == 0)
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                return (false, "Failed to encode edited photo.");
            }

            File.SetLastWriteTimeUtc(tmpPath, origModUtc);
            File.Replace(tmpPath, filePath, destinationBackupFileName: null);
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public Task<(bool Success, string? Error)> RevertOriginalBackupAsync(string filePath, CancellationToken ct = default)
    {
        return Task.Run<(bool Success, string? Error)>(() =>
        {
            ct.ThrowIfCancellationRequested();
            var backupPath = ComputeOriginalBackupPath(filePath);
            if (string.IsNullOrEmpty(backupPath) || !File.Exists(backupPath))
            {
                return (false, "No saved original backup exists for this file.");
            }

            try
            {
                var tmp = filePath + ".winpic_revert.tmp";
                File.Copy(backupPath, tmp, overwrite: true);
                File.SetLastWriteTimeUtc(tmp, File.GetLastWriteTimeUtc(backupPath));
                File.Replace(tmp, filePath, destinationBackupFileName: null);
                try { File.Delete(backupPath); } catch { }
                return (true, null);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }, ct);
    }

    public async Task<(string? OutputPath, string? Error)> ExportEditedPhotoAsync(
        string sourcePath,
        MediaType mediaType,
        PhotoEditRecipe? recipe,
        BatchExportOptions options,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            return (null, "Source file not found.");
        }

        if (mediaType == MediaType.Video)
        {
            return (null, "Batch photo export skips video files.");
        }

        try
        {
            Directory.CreateDirectory(options.DestinationFolder);
            var maxDecode = options.MaxEdgePx > 0 ? Math.Max(options.MaxEdgePx * 2, 2560) : 12000;
            var decoded = await _decoder.DecodeBgraAsync(sourcePath, mediaType, maxDecode, ct).ConfigureAwait(false);
            if (decoded is null) return (null, $"Unable to decode '{Path.GetFileName(sourcePath)}'.");

            var outputBuffer = (options.ApplyNonDestructiveEdits && recipe is not null && !recipe.IsIdentity)
                ? Render(decoded, recipe, ct).Rendered
                : decoded;

            if (options.MaxEdgePx > 0 && Math.Max(outputBuffer.Width, outputBuffer.Height) > options.MaxEdgePx)
            {
                outputBuffer = ResizeBuffer(outputBuffer, options.MaxEdgePx);
            }

            var targetExt = options.Format switch
            {
                MediaConvertFormat.Jpeg => ".jpg",
                MediaConvertFormat.Png => ".png",
                MediaConvertFormat.Webp => ".webp",
                MediaConvertFormat.Tiff => ".tiff",
                MediaConvertFormat.Bmp => ".bmp",
                _ => ".jpg"
            };

            var stem = Path.GetFileNameWithoutExtension(sourcePath) + (options.FileNameSuffix ?? string.Empty);
            var destPath = WindowsMediaFileOperationsService.GenerateUniquePath(options.DestinationFolder, stem, targetExt);
            var tmpPath = destPath + ".winpic_exp.tmp";

            var ok = await EncodeRenderedBufferAsync(
                outputBuffer,
                sourcePath,
                tmpPath,
                options.Format,
                Math.Clamp(options.Quality, 50, 100),
                options.PreserveMetadata,
                ct).ConfigureAwait(false);

            if (!ok || !File.Exists(tmpPath) || new FileInfo(tmpPath).Length == 0)
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                return (null, $"Failed to export '{Path.GetFileName(sourcePath)}'.");
            }

            try { File.SetLastWriteTimeUtc(tmpPath, File.GetLastWriteTimeUtc(sourcePath)); } catch { }
            File.Move(tmpPath, destPath, overwrite: false);
            return (destPath, null);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    private static string? ComputeOriginalBackupPath(string filePath)
    {
        var dir = Path.GetDirectoryName(filePath);
        var name = Path.GetFileName(filePath);
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name)) return null;
        return Path.Combine(dir, OriginalsVaultDirName, name);
    }

    private static DecodedImageBuffer ApplyGeometry(DecodedImageBuffer source, PhotoEditRecipe recipe)
    {
        var rot = ((recipe.Rotation90 % 360) + 360) % 360;
        var hasStraighten = Math.Abs(recipe.StraightenDegrees) >= 0.05f;
        var needsGeom = rot != 0 || recipe.FlipHorizontal || recipe.FlipVertical || hasStraighten || recipe.HasCrop;
        if (!needsGeom) return source;

        using var srcBmp = BufferToSkBitmap(source);

        // Step 1: 90-degree rotation + flip
        var swap = rot is 90 or 270;
        var w1 = swap ? srcBmp.Height : srcBmp.Width;
        var h1 = swap ? srcBmp.Width : srcBmp.Height;

        using var orientedBmp = new SKBitmap(w1, h1, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var c = new SKCanvas(orientedBmp))
        {
            c.Translate(w1 * 0.5f, h1 * 0.5f);
            if (recipe.FlipHorizontal) c.Scale(-1, 1);
            if (recipe.FlipVertical) c.Scale(1, -1);
            if (rot != 0) c.RotateDegrees(rot);
            c.Translate(-srcBmp.Width * 0.5f, -srcBmp.Height * 0.5f);
            c.DrawBitmap(srcBmp, 0, 0);
        }

        // Step 2: Straighten (-45..+45 deg) with inscribed auto-scale so corners never show black triangles
        SKBitmap postStraighten = orientedBmp;
        SKBitmap? ownedStraighten = null;
        if (hasStraighten)
        {
            var rad = Math.Abs(recipe.StraightenDegrees) * Math.PI / 180.0;
            var sin = Math.Sin(rad);
            var cos = Math.Cos(rad);
            var scaleX = (w1 * cos + h1 * sin) / w1;
            var scaleY = (h1 * cos + w1 * sin) / h1;
            var autoScale = (float)Math.Max(scaleX, scaleY);

            ownedStraighten = new SKBitmap(w1, h1, SKColorType.Bgra8888, SKAlphaType.Premul);
            using (var c = new SKCanvas(ownedStraighten))
            {
                c.Translate(w1 * 0.5f, h1 * 0.5f);
                c.Scale(autoScale, autoScale);
                c.RotateDegrees(recipe.StraightenDegrees);
                c.Translate(-w1 * 0.5f, -h1 * 0.5f);
                c.DrawBitmap(orientedBmp, 0, 0, new SKPaint { IsAntialias = true });
            }
            postStraighten = ownedStraighten;
        }

        try
        {
            // Step 3: Normalized Crop
            if (!recipe.HasCrop)
            {
                return SkBitmapToBuffer(postStraighten);
            }

            var cx = Math.Clamp(recipe.CropX, 0f, 0.98f);
            var cy = Math.Clamp(recipe.CropY, 0f, 0.98f);
            var cw = Math.Clamp(recipe.CropW, 0.02f, 1f - cx);
            var ch = Math.Clamp(recipe.CropH, 0.02f, 1f - cy);

            var left = (int)Math.Round(cx * postStraighten.Width);
            var top = (int)Math.Round(cy * postStraighten.Height);
            var cropW = Math.Max(4, (int)Math.Round(cw * postStraighten.Width));
            var cropH = Math.Max(4, (int)Math.Round(ch * postStraighten.Height));
            if (left + cropW > postStraighten.Width) cropW = Math.Max(4, postStraighten.Width - left);
            if (top + cropH > postStraighten.Height) cropH = Math.Max(4, postStraighten.Height - top);

            using var cropped = new SKBitmap(cropW, cropH, SKColorType.Bgra8888, SKAlphaType.Premul);
            using (var c = new SKCanvas(cropped))
            {
                c.DrawBitmap(postStraighten, new SKRect(left, top, left + cropW, top + cropH), new SKRect(0, 0, cropW, cropH));
            }
            return SkBitmapToBuffer(cropped);
        }
        finally
        {
            ownedStraighten?.Dispose();
        }
    }

    private static void ApplyRetouchOps(byte[] pixels, int width, int height, List<RetouchStroke> ops)
    {
        var minDim = Math.Min(width, height);
        foreach (var op in ops)
        {
            var cx = op.Cx * width;
            var cy = op.Cy * height;
            var rad = Math.Max(3f, op.Radius * minDim);
            var radSq = rad * rad;

            var x0 = Math.Max(0, (int)Math.Floor(cx - rad));
            var y0 = Math.Max(0, (int)Math.Floor(cy - rad));
            var x1 = Math.Min(width - 1, (int)Math.Ceiling(cx + rad));
            var y1 = Math.Min(height - 1, (int)Math.Ceiling(cy + rad));

            if (op.Type == RetouchOpType.RedEye)
            {
                for (var y = y0; y <= y1; y++)
                {
                    var dy = y - cy;
                    for (var x = x0; x <= x1; x++)
                    {
                        var dx = x - cx;
                        var distSq = dx * dx + dy * dy;
                        if (distSq > radSq) continue;

                        var off = (y * width + x) * 4;
                        float b = pixels[off] / 255f;
                        float g = pixels[off + 1] / 255f;
                        float r = pixels[off + 2] / 255f;

                        // Red-eye dominance heuristic
                        var avgGb = (g + b) * 0.5f;
                        var redness = r - Math.Max(g, b);
                        if (r > 0.20f && redness > 0.08f && r > avgGb * 1.35f)
                        {
                            var dist = MathF.Sqrt(distSq) / rad;
                            var feather = 0.5f * (1f + MathF.Cos(dist * MathF.PI));
                            var strength = Math.Clamp(feather * Math.Clamp(redness * 3.5f, 0f, 1f), 0f, 1f);

                            // Replace red pupil glow with natural dark neutral pupil
                            var dark = avgGb * 0.45f;
                            r = r * (1f - strength) + dark * strength;
                            g = g * (1f - strength) + dark * strength;
                            b = b * (1f - strength) + dark * strength;

                            pixels[off] = FloatToByte(b);
                            pixels[off + 1] = FloatToByte(g);
                            pixels[off + 2] = FloatToByte(r);
                        }
                    }
                }
            }
            else if (op.Type == RetouchOpType.SpotHeal)
            {
                // Seamless annular ring healing: blend surrounding clean texture over blemish with cosine feather
                var sampleOffsetX = (int)Math.Round(rad * 1.5f);
                var sampleOffsetY = (int)Math.Round(rad * 0.7f);
                if (cx + sampleOffsetX + rad >= width) sampleOffsetX = -sampleOffsetX;
                if (cy + sampleOffsetY + rad >= height) sampleOffsetY = -sampleOffsetY;

                var patchCopy = new byte[(x1 - x0 + 1) * (y1 - y0 + 1) * 4];
                var patchW = x1 - x0 + 1;

                for (var y = y0; y <= y1; y++)
                {
                    var dy = y - cy;
                    for (var x = x0; x <= x1; x++)
                    {
                        var dx = x - cx;
                        var distSq = dx * dx + dy * dy;
                        var dstOff = (y * width + x) * 4;
                        var pOff = ((y - y0) * patchW + (x - x0)) * 4;

                        if (distSq > radSq)
                        {
                            patchCopy[pOff] = pixels[dstOff];
                            patchCopy[pOff + 1] = pixels[dstOff + 1];
                            patchCopy[pOff + 2] = pixels[dstOff + 2];
                            patchCopy[pOff + 3] = pixels[dstOff + 3];
                            continue;
                        }

                        var sx = Math.Clamp(x + sampleOffsetX, 0, width - 1);
                        var sy = Math.Clamp(y + sampleOffsetY, 0, height - 1);
                        var srcOff = (sy * width + sx) * 4;

                        var dist = MathF.Sqrt(distSq) / rad;
                        var blend = 0.5f * (1f + MathF.Cos(dist * MathF.PI));

                        patchCopy[pOff] = FloatToByte((pixels[dstOff] * (1f - blend) + pixels[srcOff] * blend) / 255f);
                        patchCopy[pOff + 1] = FloatToByte((pixels[dstOff + 1] * (1f - blend) + pixels[srcOff + 1] * blend) / 255f);
                        patchCopy[pOff + 2] = FloatToByte((pixels[dstOff + 2] * (1f - blend) + pixels[srcOff + 2] * blend) / 255f);
                        patchCopy[pOff + 3] = pixels[dstOff + 3];
                    }
                }

                for (var y = y0; y <= y1; y++)
                {
                    Buffer.BlockCopy(patchCopy, (y - y0) * patchW * 4, pixels, (y * width + x0) * 4, patchW * 4);
                }
            }
        }
    }

    private static void ApplyToneColorAndVignetteParallel(
        byte[] pixels,
        int width,
        int height,
        PhotoEditRecipe recipe,
        CancellationToken ct)
    {
        var expMult = MathF.Pow(2f, recipe.Exposure);
        var contrastFactor = 1f + recipe.Contrast * 0.85f;
        var highlights = recipe.Highlights;
        var shadows = recipe.Shadows;
        var whites = recipe.Whites;
        var blacks = recipe.Blacks;
        var temp = recipe.Temperature;
        var tint = recipe.Tint;
        var vibrance = recipe.Vibrance;
        var sat = 1f + recipe.Saturation;
        var preset = recipe.Preset;
        var vignette = recipe.Vignette;
        var hasVignette = Math.Abs(vignette) >= 0.005f;

        var invHalfW = width > 0 ? 2f / width : 1f;
        var invHalfH = height > 0 ? 2f / height : 1f;

        Parallel.For(0, height, new ParallelOptions { CancellationToken = ct }, y =>
        {
            var ny = y * invHalfH - 1f;
            var nySq = ny * ny;
            var rowOff = y * width * 4;

            for (var x = 0; x < width; x++)
            {
                var off = rowOff + x * 4;
                float b = pixels[off] * (1f / 255f);
                float g = pixels[off + 1] * (1f / 255f);
                float r = pixels[off + 2] * (1f / 255f);

                // 1. Exposure
                r *= expMult;
                g *= expMult;
                b *= expMult;

                // 2. Temperature & Tint
                if (temp != 0f)
                {
                    r *= 1f + temp * 0.22f;
                    b *= 1f - temp * 0.22f;
                }
                if (tint != 0f)
                {
                    g *= 1f - tint * 0.16f;
                    r *= 1f + tint * 0.06f;
                    b *= 1f + tint * 0.06f;
                }

                // 3. Blacks & Whites endpoint shift
                if (blacks != 0f || whites != 0f)
                {
                    var blackShift = blacks * 0.14f;
                    var whiteScale = 1f + whites * 0.25f;
                    r = (r + blackShift) * whiteScale;
                    g = (g + blackShift) * whiteScale;
                    b = (b + blackShift) * whiteScale;
                }

                // 4. Highlights & Shadows (smooth luminance-weighted recovery/lift)
                if (highlights != 0f || shadows != 0f)
                {
                    var luma = Math.Clamp(0.299f * r + 0.587f * g + 0.114f * b, 0f, 1f);
                    var shadowMask = (1f - luma) * (1f - luma);
                    var highlightMask = luma * luma;
                    var delta = shadows * 0.38f * shadowMask + highlights * 0.35f * highlightMask;
                    r += delta;
                    g += delta;
                    b += delta;
                }

                // 5. Contrast around 0.5 midpoint
                if (contrastFactor != 1f)
                {
                    r = (r - 0.5f) * contrastFactor + 0.5f;
                    g = (g - 0.5f) * contrastFactor + 0.5f;
                    b = (b - 0.5f) * contrastFactor + 0.5f;
                }

                r = Math.Clamp(r, 0f, 1f);
                g = Math.Clamp(g, 0f, 1f);
                b = Math.Clamp(b, 0f, 1f);

                // 6. Vibrance (smart saturation) & Saturation
                if (vibrance != 0f || sat != 1f)
                {
                    var luma = 0.299f * r + 0.587f * g + 0.114f * b;
                    var maxC = Math.Max(r, Math.Max(g, b));
                    var minC = Math.Min(r, Math.Min(g, b));
                    var curSat = maxC - minC;
                    var vibBoost = vibrance * (1f - curSat) * 0.85f;
                    var totalSat = Math.Max(0f, sat + vibBoost);
                    r = luma + (r - luma) * totalSat;
                    g = luma + (g - luma) * totalSat;
                    b = luma + (b - luma) * totalSat;
                }

                // 7. Creative & B&W Presets
                if (preset != EditPreset.None)
                {
                    ApplyPreset(ref r, ref g, ref b, preset);
                }

                // 8. Radial Vignette
                if (hasVignette)
                {
                    var nx = x * invHalfW - 1f;
                    var distSq = (nx * nx + nySq) * 0.5f;
                    var vig = 1f + vignette * Math.Clamp(distSq, 0f, 1.5f) * 0.72f;
                    r *= vig;
                    g *= vig;
                    b *= vig;
                }

                pixels[off] = FloatToByte(b);
                pixels[off + 1] = FloatToByte(g);
                pixels[off + 2] = FloatToByte(r);
            }
        });
    }

    private static void ApplyPreset(ref float r, ref float g, ref float b, EditPreset preset)
    {
        switch (preset)
        {
            case EditPreset.BwClassic:
            {
                var y = 0.299f * r + 0.587f * g + 0.114f * b;
                r = g = b = y;
                break;
            }
            case EditPreset.BwHighContrast:
            {
                var y = (0.299f * r + 0.587f * g + 0.114f * b - 0.5f) * 1.38f + 0.5f;
                r = g = b = y;
                break;
            }
            case EditPreset.BwRedFilter:
            {
                var y = 0.70f * r + 0.24f * g + 0.06f * b;
                r = g = b = y;
                break;
            }
            case EditPreset.BwOrangeFilter:
            {
                var y = 0.54f * r + 0.38f * g + 0.08f * b;
                r = g = b = y;
                break;
            }
            case EditPreset.BwYellowFilter:
            {
                var y = 0.42f * r + 0.48f * g + 0.10f * b;
                r = g = b = y;
                break;
            }
            case EditPreset.Sepia:
            {
                var sr = r * 0.393f + g * 0.769f + b * 0.189f;
                var sg = r * 0.349f + g * 0.686f + b * 0.168f;
                var sb = r * 0.272f + g * 0.534f + b * 0.131f;
                r = sr; g = sg; b = sb;
                break;
            }
            case EditPreset.Vivid:
            {
                var luma = 0.299f * r + 0.587f * g + 0.114f * b;
                r = (luma + (r - luma) * 1.28f - 0.5f) * 1.12f + 0.5f;
                g = (luma + (g - luma) * 1.28f - 0.5f) * 1.12f + 0.5f;
                b = (luma + (b - luma) * 1.28f - 0.5f) * 1.12f + 0.5f;
                break;
            }
            case EditPreset.WarmFilm:
            {
                r = r * 1.07f + 0.02f;
                g = g * 1.01f + 0.01f;
                b = b * 0.90f + 0.02f;
                break;
            }
            case EditPreset.CoolCinema:
            {
                r = r * 0.93f;
                g = g * 1.01f;
                b = b * 1.10f + 0.02f;
                break;
            }
            case EditPreset.FadeVintage:
            {
                r = r * 0.86f + 0.09f;
                g = g * 0.85f + 0.08f;
                b = b * 0.82f + 0.11f;
                break;
            }
        }
    }

    private static void ApplyBoxBlurBlend(byte[] pixels, int width, int height, int radius, float strength)
    {
        var blurred = ComputeSeparableBoxBlur(pixels, width, height, radius);
        Parallel.For(0, height, y =>
        {
            var row = y * width * 4;
            for (var x = 0; x < width * 4; x += 4)
            {
                var o = row + x;
                pixels[o] = (byte)Math.Clamp((int)(pixels[o] * (1f - strength) + blurred[o] * strength), 0, 255);
                pixels[o + 1] = (byte)Math.Clamp((int)(pixels[o + 1] * (1f - strength) + blurred[o + 1] * strength), 0, 255);
                pixels[o + 2] = (byte)Math.Clamp((int)(pixels[o + 2] * (1f - strength) + blurred[o + 2] * strength), 0, 255);
            }
        });
    }

    private static void ApplyUnsharpMask(byte[] pixels, int width, int height, int radius, float amount)
    {
        var blurred = ComputeSeparableBoxBlur(pixels, width, height, radius);
        Parallel.For(0, height, y =>
        {
            var row = y * width * 4;
            for (var x = 0; x < width * 4; x += 4)
            {
                var o = row + x;
                pixels[o] = (byte)Math.Clamp((int)(pixels[o] + (pixels[o] - blurred[o]) * amount), 0, 255);
                pixels[o + 1] = (byte)Math.Clamp((int)(pixels[o + 1] + (pixels[o + 1] - blurred[o + 1]) * amount), 0, 255);
                pixels[o + 2] = (byte)Math.Clamp((int)(pixels[o + 2] + (pixels[o + 2] - blurred[o + 2]) * amount), 0, 255);
            }
        });
    }

    private static byte[] ComputeSeparableBoxBlur(byte[] src, int width, int height, int radius)
    {
        var temp = new byte[src.Length];
        var dst = new byte[src.Length];
        var win = radius * 2 + 1;

        // Horizontal pass
        Parallel.For(0, height, y =>
        {
            var row = y * width * 4;
            int sumB = 0, sumG = 0, sumR = 0;
            for (var i = -radius; i <= radius; i++)
            {
                var cx = Math.Clamp(i, 0, width - 1);
                var o = row + cx * 4;
                sumB += src[o];
                sumG += src[o + 1];
                sumR += src[o + 2];
            }

            for (var x = 0; x < width; x++)
            {
                var dstO = row + x * 4;
                temp[dstO] = (byte)(sumB / win);
                temp[dstO + 1] = (byte)(sumG / win);
                temp[dstO + 2] = (byte)(sumR / win);
                temp[dstO + 3] = src[dstO + 3];

                var remX = Math.Clamp(x - radius, 0, width - 1);
                var addX = Math.Clamp(x + radius + 1, 0, width - 1);
                var remO = row + remX * 4;
                var addO = row + addX * 4;
                sumB += src[addO] - src[remO];
                sumG += src[addO + 1] - src[remO + 1];
                sumR += src[addO + 2] - src[remO + 2];
            }
        });

        // Vertical pass
        Parallel.For(0, width, x =>
        {
            var col = x * 4;
            var stride = width * 4;
            int sumB = 0, sumG = 0, sumR = 0;
            for (var i = -radius; i <= radius; i++)
            {
                var cy = Math.Clamp(i, 0, height - 1);
                var o = cy * stride + col;
                sumB += temp[o];
                sumG += temp[o + 1];
                sumR += temp[o + 2];
            }

            for (var y = 0; y < height; y++)
            {
                var dstO = y * stride + col;
                dst[dstO] = (byte)(sumB / win);
                dst[dstO + 1] = (byte)(sumG / win);
                dst[dstO + 2] = (byte)(sumR / win);
                dst[dstO + 3] = temp[dstO + 3];

                var remY = Math.Clamp(y - radius, 0, height - 1);
                var addY = Math.Clamp(y + radius + 1, 0, height - 1);
                var remO = remY * stride + col;
                var addO = addY * stride + col;
                sumB += temp[addO] - temp[remO];
                sumG += temp[addO + 1] - temp[remO + 1];
                sumR += temp[addO + 2] - temp[remO + 2];
            }
        });

        return dst;
    }

    private static HistogramData ComputeHistogram(byte[] pixels, int width, int height)
    {
        var hist = new HistogramData();
        var total = width * height;
        if (total <= 0) return hist;

        var step = Math.Max(1, total / 80_000);
        int sampled = 0, shadowClip = 0, highlightClip = 0;

        for (var p = 0; p < total; p += step)
        {
            var o = p * 4;
            var b = pixels[o];
            var g = pixels[o + 1];
            var r = pixels[o + 2];
            var y = (int)Math.Clamp(0.299 * r + 0.587 * g + 0.114 * b, 0, 255);

            hist.Red[r]++;
            hist.Green[g]++;
            hist.Blue[b]++;
            hist.Luma[y]++;

            if (y <= 2) shadowClip++;
            else if (y >= 253) highlightClip++;
            sampled++;
        }

        // Compute max excluding extreme 0/255 spikes so mid-tone curves remain nicely readable
        var maxBin = 1;
        for (var i = 2; i < 254; i++)
        {
            if (hist.Red[i] > maxBin) maxBin = hist.Red[i];
            if (hist.Green[i] > maxBin) maxBin = hist.Green[i];
            if (hist.Blue[i] > maxBin) maxBin = hist.Blue[i];
        }
        hist.MaxBin = maxBin;
        hist.ShadowClipPercent = sampled > 0 ? shadowClip * 100.0 / sampled : 0;
        hist.HighlightClipPercent = sampled > 0 ? highlightClip * 100.0 / sampled : 0;
        return hist;
    }

    private static DecodedImageBuffer ResizeBuffer(DecodedImageBuffer src, int maxEdgePx)
    {
        var scale = (float)maxEdgePx / Math.Max(src.Width, src.Height);
        var w = Math.Max(1, (int)Math.Round(src.Width * scale));
        var h = Math.Max(1, (int)Math.Round(src.Height * scale));

        using var bmp = BufferToSkBitmap(src);
        using var resized = bmp.Resize(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        return resized is not null ? SkBitmapToBuffer(resized) : src;
    }

    private static async Task<bool> EncodeRenderedBufferAsync(
        DecodedImageBuffer buffer,
        string originalSourcePath,
        string outputPath,
        MediaConvertFormat format,
        int quality,
        bool preserveExif,
        CancellationToken ct)
    {
        // Try WIC first for JPEG/PNG/TIFF/BMP so EXIF DateTaken/Camera/GPS metadata copies natively
        if (format is MediaConvertFormat.Jpeg or MediaConvertFormat.Png or MediaConvertFormat.Tiff or MediaConvertFormat.Bmp)
        {
            try
            {
                using var swBmp = new SoftwareBitmap(BitmapPixelFormat.Bgra8, buffer.Width, buffer.Height, BitmapAlphaMode.Premultiplied);
                swBmp.CopyFromBuffer(buffer.BgraPixels.AsBuffer());

                var encoderId = format switch
                {
                    MediaConvertFormat.Jpeg => BitmapEncoder.JpegEncoderId,
                    MediaConvertFormat.Png => BitmapEncoder.PngEncoderId,
                    MediaConvertFormat.Tiff => BitmapEncoder.TiffEncoderId,
                    MediaConvertFormat.Bmp => BitmapEncoder.BmpEncoderId,
                    _ => BitmapEncoder.JpegEncoderId
                };

                await using var writeFs = new FileStream(outputPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 131072, useAsync: true);
                using var outRas = writeFs.AsRandomAccessStream();

                BitmapEncoder encoder;
                if (format == MediaConvertFormat.Jpeg)
                {
                    var props = new BitmapPropertySet
                    {
                        ["ImageQuality"] = new BitmapTypedValue(Math.Clamp(quality / 100f, 0.5f, 1.0f), Windows.Foundation.PropertyType.Single)
                    };
                    encoder = await BitmapEncoder.CreateAsync(encoderId, outRas, props).AsTask(ct).ConfigureAwait(false);
                }
                else
                {
                    encoder = await BitmapEncoder.CreateAsync(encoderId, outRas).AsTask(ct).ConfigureAwait(false);
                }

                encoder.SetSoftwareBitmap(swBmp);

                if (preserveExif && format is MediaConvertFormat.Jpeg or MediaConvertFormat.Tiff && File.Exists(originalSourcePath))
                {
                    try
                    {
                        await using var srcFs = new FileStream(originalSourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, useAsync: true);
                        using var srcRas = srcFs.AsRandomAccessStream();
                        var dec = await BitmapDecoder.CreateAsync(srcRas).AsTask(ct).ConfigureAwait(false);
                        var srcProps = await dec.BitmapProperties.GetPropertiesAsync(PreservedExifKeys).AsTask(ct).ConfigureAwait(false);
                        var toWrite = new BitmapPropertySet();
                        foreach (var kv in srcProps)
                        {
                            if (kv.Value is not null) toWrite[kv.Key] = kv.Value;
                        }
                        toWrite["System.Photo.Orientation"] = new BitmapTypedValue((ushort)1, Windows.Foundation.PropertyType.UInt16);
                        await encoder.BitmapProperties.SetPropertiesAsync(toWrite).AsTask(ct).ConfigureAwait(false);
                    }
                    catch { }
                }

                await encoder.FlushAsync().AsTask(ct).ConfigureAwait(false);
                return true;
            }
            catch
            {
                // Fall back to SkiaSharp below
            }
        }

        // SkiaSharp path (WebP or fallback)
        try
        {
            using var bmp = BufferToSkBitmap(buffer);
            using var img = SKImage.FromBitmap(bmp);
            var skFmt = format switch
            {
                MediaConvertFormat.Jpeg => SKEncodedImageFormat.Jpeg,
                MediaConvertFormat.Png => SKEncodedImageFormat.Png,
                MediaConvertFormat.Webp => SKEncodedImageFormat.Webp,
                MediaConvertFormat.Bmp => SKEncodedImageFormat.Bmp,
                _ => SKEncodedImageFormat.Jpeg
            };
            using var data = img.Encode(skFmt, quality);
            if (data is null) return false;
            await using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true);
            data.SaveTo(fs);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public byte[]? EncodePreviewThumbnail(DecodedImageBuffer rendered, int maxEdgePx = 320, int quality = 82)
    {
        try
        {
            var scaled = Math.Max(rendered.Width, rendered.Height) > maxEdgePx
                ? ResizeBuffer(rendered, maxEdgePx)
                : rendered;
            using var bmp = BufferToSkBitmap(scaled);
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Jpeg, Math.Clamp(quality, 50, 95));
            return data?.ToArray();
        }
        catch
        {
            return null;
        }
    }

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

    private static byte FloatToByte(float value)
        => (byte)Math.Clamp((int)MathF.Round(value * 255f), 0, 255);
}
