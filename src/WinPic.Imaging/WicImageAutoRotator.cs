using Windows.Graphics.Imaging;
using WinPic.Core.Abstractions;
using WinPic.Core.Models;

namespace WinPic.Imaging;

/// <summary>
/// Auto-rotates photos during import according to their EXIF Orientation tag using native WIC transcoding
/// (preserving EXIF, GPS, DateTaken, and camera metadata while resetting Orientation to Normal = 1).
/// Performs writes atomically via a sibling temp file and File.Replace.
/// </summary>
public sealed class WicImageAutoRotator : IImageAutoRotator
{
    public async Task<bool> AutoRotateFileIfNeededAsync(string filePath, MediaType mediaType, CancellationToken ct = default)
    {
        if (mediaType != MediaType.Photo || !File.Exists(filePath)) return false;

        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext is not (".jpg" or ".jpeg" or ".jpe" or ".jfif" or ".png" or ".tif" or ".tiff"))
        {
            return false; // Skip HEIC/RAW/GIF where lossless WIC transcode encoder may not be installed
        }

        var tmpPath = filePath + ".winpic_rot.tmp";
        var originalModUtc = File.GetLastWriteTimeUtc(filePath);

        try
        {
            ushort orientation = 1;
            using (var readFs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, useAsync: true))
            using (var inRas = readFs.AsRandomAccessStream())
            {
                var decoder = await BitmapDecoder.CreateAsync(inRas).AsTask(ct).ConfigureAwait(false);
                var props = await decoder.BitmapProperties.GetPropertiesAsync(["System.Photo.Orientation"]).AsTask(ct).ConfigureAwait(false);
                if (props.TryGetValue("System.Photo.Orientation", out var orientProp) && orientProp?.Value is ushort o)
                {
                    orientation = o;
                }

                if (orientation <= 1 || orientation > 8)
                {
                    return false; // Already upright
                }

                using var writeFs = new FileStream(tmpPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 65536, useAsync: true);
                using var outRas = writeFs.AsRandomAccessStream();

                var encoder = await BitmapEncoder.CreateForTranscodingAsync(outRas, decoder).AsTask(ct).ConfigureAwait(false);
                ApplyOrientationTransform(encoder.BitmapTransform, orientation);

                // Reset EXIF orientation tag to Normal (1) so viewers don't double-rotate!
                var resetProps = new BitmapPropertySet
                {
                    ["System.Photo.Orientation"] = new BitmapTypedValue((ushort)1, Windows.Foundation.PropertyType.UInt16)
                };
                await encoder.BitmapProperties.SetPropertiesAsync(resetProps).AsTask(ct).ConfigureAwait(false);
                await encoder.FlushAsync().AsTask(ct).ConfigureAwait(false);
            }

            if (File.Exists(tmpPath) && new FileInfo(tmpPath).Length > 0)
            {
                File.SetLastWriteTimeUtc(tmpPath, originalModUtc);
                File.Replace(tmpPath, filePath, destinationBackupFileName: null);
                return true;
            }
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        }

        return false;
    }

    private static void ApplyOrientationTransform(BitmapTransform transform, ushort exifOrientation)
    {
        switch (exifOrientation)
        {
            case 2: // Flip Horizontal
                transform.Flip = BitmapFlip.Horizontal;
                break;
            case 3: // Rotate 180
                transform.Rotation = BitmapRotation.Clockwise180Degrees;
                break;
            case 4: // Flip Vertical
                transform.Flip = BitmapFlip.Vertical;
                break;
            case 5: // Transpose (Flip H + Rotate 270 CW)
                transform.Flip = BitmapFlip.Horizontal;
                transform.Rotation = BitmapRotation.Clockwise270Degrees;
                break;
            case 6: // Rotate 90 CW
                transform.Rotation = BitmapRotation.Clockwise90Degrees;
                break;
            case 7: // Transverse (Flip H + Rotate 90 CW)
                transform.Flip = BitmapFlip.Horizontal;
                transform.Rotation = BitmapRotation.Clockwise90Degrees;
                break;
            case 8: // Rotate 270 CW (90 CCW)
                transform.Rotation = BitmapRotation.Clockwise270Degrees;
                break;
        }
    }
}
