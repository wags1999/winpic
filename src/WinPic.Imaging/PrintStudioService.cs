using System.Runtime.InteropServices;
using SkiaSharp;
using WinPic.Core.Abstractions;
using WinPic.Core.Models;

namespace WinPic.Imaging;

/// <summary>
/// Phase 4 Print Studio Engine:
/// Renders Windows Photo Gallery multi-layout templates (Full Page, 5x7, 4x6, 3.5x5, Wallet 9-up, Contact Sheets)
/// with live WYSIWYG previews and high-DPI multi-page print-ready PDF generation (applying non-destructive edits).
/// </summary>
public sealed class PrintStudioService : IPrintStudioService
{
    private readonly IImageDecoder _decoder;
    private readonly IPhotoEditService _editService;

    public PrintStudioService(IImageDecoder decoder, IPhotoEditService editService)
    {
        _decoder = decoder;
        _editService = editService;
    }

    public static (float WidthIn, float HeightIn) GetPaperDimensionsInches(PrintPaperSize paperSize, bool landscape)
    {
        (float w, float h) = paperSize switch
        {
            PrintPaperSize.Photo4x6 => (4.0f, 6.0f),
            PrintPaperSize.Photo5x7 => (5.0f, 7.0f),
            PrintPaperSize.A4 => (8.27f, 11.69f),
            _ => (8.5f, 11.0f)
        };
        return landscape ? (h, w) : (w, h);
    }

    public static List<SKRect> ComputeSlotRectsInches(PrintStudioOptions options)
    {
        var (pw, ph) = GetPaperDimensionsInches(options.PaperSize, options.Landscape);
        var margin = options.PaperSize is PrintPaperSize.Photo4x6 or PrintPaperSize.Photo5x7 ? 0.15f : 0.35f;
        var gap = 0.18f;
        var usable = new SKRect(margin, margin, pw - margin, ph - margin);

        (int cols, int rows, float? fixedW, float? fixedH) = options.Template switch
        {
            PrintLayoutTemplate.FullPage => (1, 1, (float?)null, (float?)null),
            PrintLayoutTemplate.TwoUp5x7 => options.Landscape ? (2, 1, (float?)5.0f, (float?)7.0f) : (1, 2, (float?)7.0f, (float?)5.0f),
            PrintLayoutTemplate.TwoUp4x6 => options.Landscape ? (2, 1, (float?)4.0f, (float?)6.0f) : (1, 2, (float?)6.0f, (float?)4.0f),
            PrintLayoutTemplate.FourUp35x5 => (2, 2, (float?)(options.Landscape ? 5.0f : 3.5f), (float?)(options.Landscape ? 3.5f : 5.0f)),
            PrintLayoutTemplate.Wallet9Up => (3, 3, (float?)2.5f, (float?)3.5f),
            PrintLayoutTemplate.ContactSheet4x5 => options.Landscape ? (5, 4, (float?)null, (float?)null) : (4, 5, (float?)null, (float?)null),
            PrintLayoutTemplate.ContactSheet5x7 => options.Landscape ? (7, 5, (float?)null, (float?)null) : (5, 7, (float?)null, (float?)null),
            _ => (1, 1, (float?)null, (float?)null)
        };

        var slots = new List<SKRect>(cols * rows);

        if (fixedW.HasValue && fixedH.HasValue)
        {
            var cw = Math.Min(fixedW.Value, (usable.Width - gap * (cols - 1)) / cols);
            var ch = Math.Min(fixedH.Value, (usable.Height - gap * (rows - 1)) / rows);
            var totalW = cols * cw + (cols - 1) * gap;
            var totalH = rows * ch + (rows - 1) * gap;
            var startX = (pw - totalW) * 0.5f;
            var startY = (ph - totalH) * 0.5f;

            for (var r = 0; r < rows; r++)
            {
                for (var c = 0; c < cols; c++)
                {
                    var x = startX + c * (cw + gap);
                    var y = startY + r * (ch + gap);
                    slots.Add(new SKRect(x, y, x + cw, y + ch));
                }
            }
        }
        else
        {
            var cw = (usable.Width - gap * (cols - 1)) / cols;
            var ch = (usable.Height - gap * (rows - 1)) / rows;
            for (var r = 0; r < rows; r++)
            {
                for (var c = 0; c < cols; c++)
                {
                    var x = usable.Left + c * (cw + gap);
                    var y = usable.Top + r * (ch + gap);
                    slots.Add(new SKRect(x, y, x + cw, y + ch));
                }
            }
        }

        return slots;
    }

    public int GetPageCount(int photoCount, PrintStudioOptions options)
    {
        if (photoCount <= 0) return 0;
        var copies = Math.Clamp(options.CopiesPerPhoto, 1, 20);
        var totalSlotsNeeded = photoCount * copies;
        var perPage = Math.Max(1, ComputeSlotRectsInches(options).Count);
        return (int)Math.Ceiling(totalSlotsNeeded / (double)perPage);
    }

    public async Task<DecodedImageBuffer?> RenderPreviewPageAsync(
        IReadOnlyList<(string FilePath, MediaType MediaType, string FileName, string DateText, PhotoEditRecipe? Recipe)> items,
        PrintStudioOptions options,
        int pageIndex,
        int previewMaxEdgePx = 960,
        CancellationToken ct = default)
    {
        var expanded = ExpandCopies(items, options.CopiesPerPhoto);
        if (expanded.Count == 0) return null;

        var slots = ComputeSlotRectsInches(options);
        var perPage = Math.Max(1, slots.Count);
        var totalPages = (int)Math.Ceiling(expanded.Count / (double)perPage);
        pageIndex = Math.Clamp(pageIndex, 0, Math.Max(0, totalPages - 1));

        var (pwIn, phIn) = GetPaperDimensionsInches(options.PaperSize, options.Landscape);
        var pxPerIn = previewMaxEdgePx / Math.Max(pwIn, phIn);
        var canvasW = Math.Max(100, (int)Math.Round(pwIn * pxPerIn));
        var canvasH = Math.Max(100, (int)Math.Round(phIn * pxPerIn));

        var pageItems = expanded.Skip(pageIndex * perPage).Take(perPage).ToList();
        var bitmaps = await DecodePageBitmapsAsync(pageItems, maxEdgePx: 900, ct).ConfigureAwait(false);

        try
        {
            using var pageBmp = new SKBitmap(canvasW, canvasH, SKColorType.Bgra8888, SKAlphaType.Premul);
            using (var canvas = new SKCanvas(pageBmp))
            {
                DrawPageContent(canvas, pwIn, phIn, pxPerIn, slots, pageItems, bitmaps, options, drawEmptyGuides: true);
            }
            return SkBitmapToBuffer(pageBmp);
        }
        finally
        {
            foreach (var b in bitmaps) b?.Dispose();
        }
    }

    public async Task<(string? PdfPath, string? Error)> ExportPrintPdfAsync(
        IReadOnlyList<(string FilePath, MediaType MediaType, string FileName, string DateText, PhotoEditRecipe? Recipe)> items,
        PrintStudioOptions options,
        string outputPdfPath,
        CancellationToken ct = default)
    {
        var expanded = ExpandCopies(items, options.CopiesPerPhoto);
        if (expanded.Count == 0) return (null, "No photos selected for printing.");

        try
        {
            var dir = Path.GetDirectoryName(outputPdfPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var slots = ComputeSlotRectsInches(options);
            var perPage = Math.Max(1, slots.Count);
            var totalPages = (int)Math.Ceiling(expanded.Count / (double)perPage);
            var (pwIn, phIn) = GetPaperDimensionsInches(options.PaperSize, options.Landscape);
            const float ptsPerIn = 72f;
            var decodeEdge = Math.Clamp(options.Dpi * 6, 1200, 3200);

            var tmpPdf = outputPdfPath + ".winpic_print.tmp";
            var pdfMetadata = new SKDocumentPdfMetadata
            {
                Title = "WinPic Print Layout",
                Creator = "WinPic",
                RasterDpi = Math.Clamp(options.Dpi, 150, 600),
                EncodingQuality = 95
            };
            using (var stream = new SKFileWStream(tmpPdf))
            using (var doc = SKDocument.CreatePdf(stream, pdfMetadata))
            {
                for (var p = 0; p < totalPages; p++)
                {
                    ct.ThrowIfCancellationRequested();
                    var pageItems = expanded.Skip(p * perPage).Take(perPage).ToList();
                    var bitmaps = await DecodePageBitmapsAsync(pageItems, decodeEdge, ct).ConfigureAwait(false);
                    try
                    {
                        using var canvas = doc.BeginPage(pwIn * ptsPerIn, phIn * ptsPerIn);
                        DrawPageContent(canvas, pwIn, phIn, ptsPerIn, slots, pageItems, bitmaps, options, drawEmptyGuides: false);
                        doc.EndPage();
                    }
                    finally
                    {
                        foreach (var b in bitmaps) b?.Dispose();
                    }
                }
                doc.Close();
            }

            if (File.Exists(outputPdfPath)) File.Replace(tmpPdf, outputPdfPath, null);
            else File.Move(tmpPdf, outputPdfPath);

            return (outputPdfPath, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return (null, $"Print PDF error: {ex.Message}");
        }
    }

    private async Task<List<SKBitmap?>> DecodePageBitmapsAsync(
        List<(string FilePath, MediaType MediaType, string FileName, string DateText, PhotoEditRecipe? Recipe)> pageItems,
        int maxEdgePx,
        CancellationToken ct)
    {
        var cache = new Dictionary<string, DecodedImageBuffer?>(StringComparer.OrdinalIgnoreCase);
        var bitmaps = new List<SKBitmap?>(pageItems.Count);

        foreach (var item in pageItems)
        {
            ct.ThrowIfCancellationRequested();
            if (!cache.TryGetValue(item.FilePath, out var buf))
            {
                buf = await _decoder.DecodeBgraAsync(item.FilePath, item.MediaType, maxEdgePx, ct).ConfigureAwait(false);
                if (buf is not null && item.Recipe is not null && !item.Recipe.IsIdentity)
                {
                    buf = _editService.Render(buf, item.Recipe, ct).Rendered;
                }
                cache[item.FilePath] = buf;
            }
            bitmaps.Add(buf is not null ? BufferToSkBitmap(buf) : null);
        }

        return bitmaps;
    }

    private static void DrawPageContent(
        SKCanvas canvas,
        float pwIn,
        float phIn,
        float unitsPerIn,
        List<SKRect> slotInches,
        List<(string FilePath, MediaType MediaType, string FileName, string DateText, PhotoEditRecipe? Recipe)> pageItems,
        List<SKBitmap?> bitmaps,
        PrintStudioOptions options,
        bool drawEmptyGuides)
    {
        canvas.Clear(SKColors.White);

        var isContactSheet = options.Template is PrintLayoutTemplate.ContactSheet4x5 or PrintLayoutTemplate.ContactSheet5x7;
        var showLabel = isContactSheet || options.ShowFileName || options.ShowDateTaken;
        var labelBandIn = showLabel ? 0.24f : 0f;

        for (var i = 0; i < slotInches.Count; i++)
        {
            var sIn = slotInches[i];
            var slotRect = new SKRect(
                sIn.Left * unitsPerIn,
                sIn.Top * unitsPerIn,
                sIn.Right * unitsPerIn,
                sIn.Bottom * unitsPerIn);

            if (i >= pageItems.Count || bitmaps[i] is null)
            {
                if (drawEmptyGuides)
                {
                    using var guidePaint = new SKPaint
                    {
                        Color = new SKColor(220, 224, 230),
                        Style = SKPaintStyle.Stroke,
                        StrokeWidth = 1f,
                        PathEffect = SKPathEffect.CreateDash([4, 4], 0)
                    };
                    canvas.DrawRect(slotRect, guidePaint);
                }
                continue;
            }

            var bmp = bitmaps[i]!;
            var photoRect = new SKRect(
                slotRect.Left,
                slotRect.Top,
                slotRect.Right,
                Math.Max(slotRect.Top + 10, slotRect.Bottom - labelBandIn * unitsPerIn));

            // Auto-orient photo 90° if slot orientation & photo orientation are opposite for optimal print fill
            SKBitmap? rotated = null;
            var drawBmp = bmp;
            var slotLandscape = photoRect.Width > photoRect.Height * 1.08f;
            var bmpLandscape = bmp.Width > bmp.Height * 1.08f;
            var slotPortrait = photoRect.Height > photoRect.Width * 1.08f;
            var bmpPortrait = bmp.Height > bmp.Width * 1.08f;
            if ((slotLandscape && bmpPortrait) || (slotPortrait && bmpLandscape))
            {
                rotated = Rotate90Cw(bmp);
                drawBmp = rotated;
            }

            try
            {
                using var skImg = SKImage.FromBitmap(drawBmp);
                var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
                using var paint = new SKPaint { IsAntialias = true };

                if (options.CropToFill && !isContactSheet)
                {
                    var srcRect = CreateSuiteService.ComputeFaceAwareSourceCrop(
                        drawBmp.Width,
                        drawBmp.Height,
                        photoRect.Width / Math.Max(1f, photoRect.Height),
                        faces: null);
                    canvas.DrawImage(skImg, srcRect, photoRect, sampling, paint);
                }
                else
                {
                    // Shrink-to-Fit (keep full image centered inside slot)
                    var scale = Math.Min(photoRect.Width / drawBmp.Width, photoRect.Height / drawBmp.Height);
                    var dw = drawBmp.Width * scale;
                    var dh = drawBmp.Height * scale;
                    var dst = new SKRect(
                        photoRect.MidX - dw * 0.5f,
                        photoRect.MidY - dh * 0.5f,
                        photoRect.MidX + dw * 0.5f,
                        photoRect.MidY + dh * 0.5f);
                    canvas.DrawImage(skImg, dst, sampling, paint);
                }

                if (drawEmptyGuides)
                {
                    using var border = new SKPaint
                    {
                        Color = new SKColor(200, 200, 205),
                        Style = SKPaintStyle.Stroke,
                        StrokeWidth = 0.75f
                    };
                    canvas.DrawRect(photoRect, border);
                }

                if (showLabel)
                {
                    var meta = pageItems[i];
                    var parts = new List<string>(2);
                    if (options.ShowFileName || isContactSheet) parts.Add(meta.FileName);
                    if (options.ShowDateTaken && !string.IsNullOrWhiteSpace(meta.DateText)) parts.Add(meta.DateText);
                    var text = string.Join(" · ", parts);

                    var fontSize = Math.Clamp(0.11f * unitsPerIn, 6.5f, 13f);
                    using var font = new SKFont(SKTypeface.FromFamilyName("Segoe UI"), fontSize);
                    using var txtPaint = new SKPaint { Color = new SKColor(55, 60, 68), IsAntialias = true };
                    canvas.DrawText(text, slotRect.MidX, slotRect.Bottom - fontSize * 0.35f, SKTextAlign.Center, font, txtPaint);
                }
            }
            finally
            {
                rotated?.Dispose();
            }
        }
    }

    private static List<(string FilePath, MediaType MediaType, string FileName, string DateText, PhotoEditRecipe? Recipe)> ExpandCopies(
        IReadOnlyList<(string FilePath, MediaType MediaType, string FileName, string DateText, PhotoEditRecipe? Recipe)> items,
        int copiesPerPhoto)
    {
        var copies = Math.Clamp(copiesPerPhoto, 1, 20);
        var list = new List<(string, MediaType, string, string, PhotoEditRecipe?)>(items.Count * copies);
        foreach (var item in items)
        {
            if (item.MediaType == MediaType.Video || !File.Exists(item.FilePath)) continue;
            for (var c = 0; c < copies; c++) list.Add(item);
        }
        return list;
    }

    private static SKBitmap Rotate90Cw(SKBitmap src)
    {
        var dst = new SKBitmap(src.Height, src.Width, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var c = new SKCanvas(dst);
        c.Translate(dst.Width, 0);
        c.RotateDegrees(90);
        c.DrawBitmap(src, 0, 0);
        return dst;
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
}
