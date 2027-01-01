namespace WinPic.Core.Services;

public enum CropAspectPreset
{
    Free = 0,
    Original = 1,
    Print4x6 = 2,
    Print5x7 = 3,
    Print8x10 = 4,
    Square1x1 = 5,
    Letter85x11 = 6,
    Print11x14 = 7,
    Widescreen16x9 = 8
}

public enum CropDragHandle
{
    None = 0,
    Move = 1,
    DrawNew = 2,
    NorthWest = 3,
    North = 4,
    NorthEast = 5,
    East = 6,
    SouthEast = 7,
    South = 8,
    SouthWest = 9,
    West = 10
}

public readonly record struct NormalizedCropRect(float X, float Y, float W, float H)
{
    public static NormalizedCropRect Full => new(0f, 0f, 1f, 1f);

    public float Right => X + W;
    public float Bottom => Y + H;
    public float CenterX => X + W * 0.5f;
    public float CenterY => Y + H * 0.5f;

    public bool IsFull =>
        Math.Abs(X) < 0.001f &&
        Math.Abs(Y) < 0.001f &&
        Math.Abs(W - 1f) < 0.001f &&
        Math.Abs(H - 1f) < 0.001f;
}

/// <summary>
/// Pure-math helper for interactive on-photo crop drawing, moving, edge/corner resizing,
/// print-size aspect-ratio locking, and Portrait/Landscape orientation rotation.
/// All aspect ratios are evaluated in actual image-pixel proportions so a 4x6 crop on any
/// photo produces an exact 4:6 (or 6:4) output pixel ratio.
/// </summary>
public static class CropRectangleHelper
{
    private const double MinCropFraction = 0.04;

    /// <summary>
    /// Returns the base (landscape, W >= H) width/height aspect ratio for a print preset,
    /// or null for Freeform. For Original, uses the photo's own aspect ratio.
    /// </summary>
    public static double? GetTargetAspectRatio(
        CropAspectPreset preset,
        bool isPortrait,
        double imageWidth,
        double imageHeight)
    {
        double? landscapeRatio = preset switch
        {
            CropAspectPreset.Free => null,
            CropAspectPreset.Original => Math.Max(imageWidth, imageHeight) / Math.Max(1.0, Math.Min(imageWidth, imageHeight)),
            CropAspectPreset.Print4x6 => 6.0 / 4.0,
            CropAspectPreset.Print5x7 => 7.0 / 5.0,
            CropAspectPreset.Print8x10 => 10.0 / 8.0,
            CropAspectPreset.Square1x1 => 1.0,
            CropAspectPreset.Letter85x11 => 11.0 / 8.5,
            CropAspectPreset.Print11x14 => 14.0 / 11.0,
            CropAspectPreset.Widescreen16x9 => 16.0 / 9.0,
            _ => null
        };

        if (!landscapeRatio.HasValue) return null;
        if (Math.Abs(landscapeRatio.Value - 1.0) < 0.0001) return 1.0;

        return isPortrait ? (1.0 / landscapeRatio.Value) : landscapeRatio.Value;
    }

    public static string GetPresetDisplayLabel(CropAspectPreset preset, bool isPortrait)
    {
        return preset switch
        {
            CropAspectPreset.Free => "Freeform",
            CropAspectPreset.Original => isPortrait ? "Original (Portrait)" : "Original (Landscape)",
            CropAspectPreset.Print4x6 => isPortrait ? "4 × 6 (Portrait)" : "6 × 4 (Landscape)",
            CropAspectPreset.Print5x7 => isPortrait ? "5 × 7 (Portrait)" : "7 × 5 (Landscape)",
            CropAspectPreset.Print8x10 => isPortrait ? "8 × 10 (Portrait)" : "10 × 8 (Landscape)",
            CropAspectPreset.Square1x1 => "Square (1 × 1)",
            CropAspectPreset.Letter85x11 => isPortrait ? "8.5 × 11 (Portrait)" : "11 × 8.5 (Landscape)",
            CropAspectPreset.Print11x14 => isPortrait ? "11 × 14 (Portrait)" : "14 × 11 (Landscape)",
            CropAspectPreset.Widescreen16x9 => isPortrait ? "9 × 16 (Portrait)" : "16 × 9 (Landscape)",
            _ => "Freeform"
        };
    }

    /// <summary>
    /// Fits the largest centered rectangle of the given target pixel aspect ratio inside the image.
    /// </summary>
    public static NormalizedCropRect FitCentered(
        double imgW,
        double imgH,
        double? targetAspect,
        double fillFraction = 1.0)
    {
        imgW = Math.Max(1.0, imgW);
        imgH = Math.Max(1.0, imgH);
        fillFraction = Math.Clamp(fillFraction, 0.1, 1.0);

        if (!targetAspect.HasValue || targetAspect.Value <= 0)
        {
            var pad = (1.0 - fillFraction) * 0.5;
            return new NormalizedCropRect((float)pad, (float)pad, (float)fillFraction, (float)fillFraction);
        }

        var r = targetAspect.Value;
        double pxW, pxH;
        if (imgW / imgH > r)
        {
            pxH = imgH * fillFraction;
            pxW = pxH * r;
        }
        else
        {
            pxW = imgW * fillFraction;
            pxH = pxW / r;
        }

        return FromPixelRect(imgW, imgH, (imgW - pxW) * 0.5, (imgH - pxH) * 0.5, pxW, pxH);
    }

    /// <summary>
    /// Re-constrains an existing rectangle around its current center to match the target aspect ratio.
    /// </summary>
    public static NormalizedCropRect ConstrainAroundCenter(
        double imgW,
        double imgH,
        NormalizedCropRect current,
        double? targetAspect)
    {
        imgW = Math.Max(1.0, imgW);
        imgH = Math.Max(1.0, imgH);

        if (!targetAspect.HasValue || targetAspect.Value <= 0)
        {
            return ClampRect(current);
        }

        var r = targetAspect.Value;
        var curW = current.W * imgW;
        var curH = current.H * imgH;
        var cx = current.CenterX * imgW;
        var cy = current.CenterY * imgH;

        // Preserve approximate area while switching aspect ratio
        var area = Math.Max(1.0, curW * curH);
        var newW = Math.Sqrt(area * r);
        var newH = newW / r;

        // Shrink uniformly if larger than image bounds
        if (newW > imgW)
        {
            newW = imgW;
            newH = newW / r;
        }
        if (newH > imgH)
        {
            newH = imgH;
            newW = newH * r;
        }

        var minPx = Math.Max(1.0, Math.Min(imgW, imgH) * MinCropFraction);
        if (newW < minPx || newH < minPx)
        {
            if (r >= 1.0)
            {
                newH = Math.Min(minPx, imgH);
                newW = Math.Min(newH * r, imgW);
                newH = newW / r;
            }
            else
            {
                newW = Math.Min(minPx, imgW);
                newH = Math.Min(newW / r, imgH);
                newW = newH * r;
            }
        }

        var x = Math.Clamp(cx - newW * 0.5, 0.0, imgW - newW);
        var y = Math.Clamp(cy - newH * 0.5, 0.0, imgH - newH);
        return FromPixelRect(imgW, imgH, x, y, newW, newH);
    }

    /// <summary>
    /// Rotates the crop box between Portrait and Landscape around its current center.
    /// If targetAspect is null (Freeform), swaps the visual pixel width and height of the current box.
    /// </summary>
    public static NormalizedCropRect RotateOrientation(
        double imgW,
        double imgH,
        NormalizedCropRect current,
        double? newTargetAspect)
    {
        imgW = Math.Max(1.0, imgW);
        imgH = Math.Max(1.0, imgH);

        if (newTargetAspect.HasValue && newTargetAspect.Value > 0)
        {
            return ConstrainAroundCenter(imgW, imgH, current, newTargetAspect.Value);
        }

        // Freeform: swap pixel width & height around center
        var curPxW = current.W * imgW;
        var curPxH = current.H * imgH;
        var swappedRatio = curPxH / Math.Max(1.0, curPxW);
        return ConstrainAroundCenter(imgW, imgH, current, swappedRatio);
    }

    /// <summary>
    /// Draws a new crop rectangle from an anchor point to the current pointer position,
    /// optionally constrained to targetAspect in image-pixel space.
    /// </summary>
    public static NormalizedCropRect DrawFromAnchor(
        double imgW,
        double imgH,
        double anchorXNorm,
        double anchorYNorm,
        double curXNorm,
        double curYNorm,
        double? targetAspect)
    {
        imgW = Math.Max(1.0, imgW);
        imgH = Math.Max(1.0, imgH);

        var ax = Math.Clamp(anchorXNorm, 0.0, 1.0) * imgW;
        var ay = Math.Clamp(anchorYNorm, 0.0, 1.0) * imgH;
        var cx = Math.Clamp(curXNorm, 0.0, 1.0) * imgW;
        var cy = Math.Clamp(curYNorm, 0.0, 1.0) * imgH;

        var dx = cx - ax;
        var dy = cy - ay;
        var signX = dx >= 0 ? 1.0 : -1.0;
        var signY = dy >= 0 ? 1.0 : -1.0;

        var availW = signX > 0 ? (imgW - ax) : ax;
        var availH = signY > 0 ? (imgH - ay) : ay;
        var minPx = Math.Max(1.0, Math.Min(imgW, imgH) * MinCropFraction);

        double w, h;
        if (!targetAspect.HasValue || targetAspect.Value <= 0)
        {
            w = Math.Clamp(Math.Abs(dx), Math.Min(minPx, availW), availW);
            h = Math.Clamp(Math.Abs(dy), Math.Min(minPx, availH), availH);
        }
        else
        {
            var r = targetAspect.Value;
            var maxW = Math.Min(availW, availH * r);
            if (maxW < 1e-4)
            {
                return FromPixelRect(imgW, imgH, ax, ay, Math.Min(minPx, imgW), Math.Min(minPx, imgH));
            }

            // Follow whichever axis the user dragged further along
            var desiredW = Math.Max(Math.Abs(dx), Math.Abs(dy) * r);
            var minW = r >= 1.0 ? minPx * r : minPx;
            w = Math.Clamp(desiredW, Math.Min(minW, maxW), maxW);
            h = w / r;
        }

        var left = signX > 0 ? ax : (ax - w);
        var top = signY > 0 ? ay : (ay - h);
        return FromPixelRect(imgW, imgH, left, top, w, h);
    }

    public static NormalizedCropRect Move(NormalizedCropRect start, double dxNorm, double dyNorm)
    {
        var nx = Math.Clamp(start.X + dxNorm, 0.0, 1.0 - start.W);
        var ny = Math.Clamp(start.Y + dyNorm, 0.0, 1.0 - start.H);
        return new NormalizedCropRect((float)nx, (float)ny, start.W, start.H);
    }

    public static NormalizedCropRect ResizeHandle(
        double imgW,
        double imgH,
        NormalizedCropRect start,
        CropDragHandle handle,
        double curXNorm,
        double curYNorm,
        double? targetAspect)
    {
        imgW = Math.Max(1.0, imgW);
        imgH = Math.Max(1.0, imgH);
        var minPx = Math.Max(1.0, Math.Min(imgW, imgH) * MinCropFraction);

        var left = start.X * imgW;
        var top = start.Y * imgH;
        var right = start.Right * imgW;
        var bottom = start.Bottom * imgH;
        var cx = Math.Clamp(curXNorm, 0.0, 1.0) * imgW;
        var cy = Math.Clamp(curYNorm, 0.0, 1.0) * imgH;

        switch (handle)
        {
            case CropDragHandle.NorthWest:
                return DrawFromAnchor(imgW, imgH, start.Right, start.Bottom,
                    Math.Min(cx, right - minPx) / imgW, Math.Min(cy, bottom - minPx) / imgH, targetAspect);

            case CropDragHandle.NorthEast:
                return DrawFromAnchor(imgW, imgH, start.LeftOrX(), start.Bottom,
                    Math.Max(cx, left + minPx) / imgW, Math.Min(cy, bottom - minPx) / imgH, targetAspect);

            case CropDragHandle.SouthWest:
                return DrawFromAnchor(imgW, imgH, start.Right, start.Y,
                    Math.Min(cx, right - minPx) / imgW, Math.Max(cy, top + minPx) / imgH, targetAspect);

            case CropDragHandle.SouthEast:
                return DrawFromAnchor(imgW, imgH, start.X, start.Y,
                    Math.Max(cx, left + minPx) / imgW, Math.Max(cy, top + minPx) / imgH, targetAspect);

            case CropDragHandle.North:
            case CropDragHandle.South:
            {
                var isNorth = handle == CropDragHandle.North;
                var newTop = isNorth ? Math.Clamp(cy, 0.0, bottom - minPx) : top;
                var newBottom = isNorth ? bottom : Math.Clamp(cy, top + minPx, imgH);
                var newH = newBottom - newTop;

                if (!targetAspect.HasValue || targetAspect.Value <= 0)
                {
                    return FromPixelRect(imgW, imgH, left, newTop, right - left, newH);
                }

                var r = targetAspect.Value;
                var maxHByWidth = imgW / r;
                if (newH > maxHByWidth)
                {
                    newH = maxHByWidth;
                    if (isNorth) newTop = bottom - newH;
                }
                var newW = newH * r;
                var midX = (left + right) * 0.5;
                var newLeft = Math.Clamp(midX - newW * 0.5, 0.0, imgW - newW);
                return FromPixelRect(imgW, imgH, newLeft, newTop, newW, newH);
            }

            case CropDragHandle.West:
            case CropDragHandle.East:
            {
                var isWest = handle == CropDragHandle.West;
                var newLeft = isWest ? Math.Clamp(cx, 0.0, right - minPx) : left;
                var newRight = isWest ? right : Math.Clamp(cx, left + minPx, imgW);
                var newW = newRight - newLeft;

                if (!targetAspect.HasValue || targetAspect.Value <= 0)
                {
                    return FromPixelRect(imgW, imgH, newLeft, top, newW, bottom - top);
                }

                var r = targetAspect.Value;
                var maxWByHeight = imgH * r;
                if (newW > maxWByHeight)
                {
                    newW = maxWByHeight;
                    if (isWest) newLeft = right - newW;
                }
                var newH = newW / r;
                var midY = (top + bottom) * 0.5;
                var newTop = Math.Clamp(midY - newH * 0.5, 0.0, imgH - newH);
                return FromPixelRect(imgW, imgH, newLeft, newTop, newW, newH);
            }

            default:
                return start;
        }
    }

    private static float LeftOrX(this NormalizedCropRect r) => r.X;

    private static NormalizedCropRect ClampRect(NormalizedCropRect r)
    {
        var w = Math.Clamp(r.W, (float)MinCropFraction, 1f);
        var h = Math.Clamp(r.H, (float)MinCropFraction, 1f);
        var x = Math.Clamp(r.X, 0f, 1f - w);
        var y = Math.Clamp(r.Y, 0f, 1f - h);
        return new NormalizedCropRect(x, y, w, h);
    }

    private static NormalizedCropRect FromPixelRect(double imgW, double imgH, double pxX, double pxY, double pxW, double pxH)
    {
        var w = (float)Math.Clamp(pxW / imgW, 0.01, 1.0);
        var h = (float)Math.Clamp(pxH / imgH, 0.01, 1.0);
        var x = (float)Math.Clamp(pxX / imgW, 0.0, 1.0 - w);
        var y = (float)Math.Clamp(pxY / imgH, 0.0, 1.0 - h);
        return new NormalizedCropRect(x, y, w, h);
    }
}
