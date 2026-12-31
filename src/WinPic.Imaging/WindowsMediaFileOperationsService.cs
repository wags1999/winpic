using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using SkiaSharp;
using Windows.Graphics.Imaging;
using WinPic.Core.Abstractions;
using WinPic.Core.Models;

namespace WinPic.Imaging;

/// <summary>
/// Safe Windows media file operations:
/// - Move to Windows Recycle Bin via Shell SHFileOperationW (FOF_ALLOWUNDO)
/// - Duplicate media (+ optional .xmp sidecar) into the same folder with collision-safe naming
/// - Convert photos (JPEG, PNG, WebP, TIFF, BMP) using WIC (with EXIF/GPS/DateTaken preservation + upright orientation)
///   with SkiaSharp fallback, and convert videos (MP4 H.264/AAC or still JPEG frame) via IVideoProcessor.
/// </summary>
public sealed class WindowsMediaFileOperationsService : IMediaFileOperationsService
{
    private const uint FoDelete = 0x0003;
    private const ushort FofSilent = 0x0004;
    private const ushort FofNoConfirmation = 0x0010;
    private const ushort FofAllowUndo = 0x0040;
    private const ushort FofNoErrorUi = 0x0400;

    private static readonly string[] PreservedWicPropertyKeys =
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
    private readonly IVideoProcessor? _videoProcessor;

    public WindowsMediaFileOperationsService(IImageDecoder decoder, IVideoProcessor? videoProcessor = null)
    {
        _decoder = decoder;
        _videoProcessor = videoProcessor;
    }

    public Task<(bool Success, string? Error)> MoveToRecycleBinAsync(string filePath, CancellationToken ct = default)
    {
        return Task.Run<(bool Success, string? Error)>(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return (false, "File no longer exists on disk.");
            }

            if (!OperatingSystem.IsWindows())
            {
                return (false, "Recycle Bin is only supported on Windows.");
            }

            // Include sibling .xmp sidecar if present so it moves to the Recycle Bin alongside the media file
            var pathsToRecycle = new List<string> { filePath };
            var sidecar = filePath + ".xmp";
            if (File.Exists(sidecar))
            {
                pathsToRecycle.Add(sidecar);
            }

            // SHFileOperationW expects a double-null-terminated string list
            var multiNull = string.Join('\0', pathsToRecycle) + "\0\0";
            var op = new ShFileOpStruct
            {
                wFunc = FoDelete,
                pFrom = multiNull,
                fFlags = FofAllowUndo | FofNoConfirmation | FofSilent | FofNoErrorUi
            };

            var res = SHFileOperationW(ref op);
            if (res == 0 && !op.fAnyOperationsAborted)
            {
                return (true, null);
            }

            return (false, $"Windows Shell could not move file to Recycle Bin (code 0x{res:X}). Ensure the file is not locked by another app.");
        }, ct);
    }

    public async Task<(string? NewFilePath, string? Error)> DuplicateFileAsync(string sourcePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            return (null, "Source file not found.");
        }

        try
        {
            var dir = Path.GetDirectoryName(sourcePath) ?? string.Empty;
            var stem = Path.GetFileNameWithoutExtension(sourcePath);
            var ext = Path.GetExtension(sourcePath);

            var destPath = GenerateUniquePath(dir, $"{stem} - Copy", ext);
            var tmpPath = destPath + ".winpic_dup.tmp";
            var origModUtc = File.GetLastWriteTimeUtc(sourcePath);

            await using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 131072, useAsync: true))
            await using (var dst = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, useAsync: true))
            {
                await src.CopyToAsync(dst, 131072, ct).ConfigureAwait(false);
            }

            File.SetLastWriteTimeUtc(tmpPath, origModUtc);
            File.Move(tmpPath, destPath, overwrite: false);

            // Duplicate sibling .xmp sidecar if present
            var srcSidecar = sourcePath + ".xmp";
            if (File.Exists(srcSidecar))
            {
                try { File.Copy(srcSidecar, destPath + ".xmp", overwrite: true); } catch { }
            }

            return (destPath, null);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    public async Task<(string? NewFilePath, string? Error)> ConvertFileAsync(
        string sourcePath,
        MediaType mediaType,
        MediaConvertFormat targetFormat,
        double? videoPositionSeconds = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            return (null, "Source file not found.");
        }

        var dir = Path.GetDirectoryName(sourcePath) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(sourcePath);

        if (targetFormat == MediaConvertFormat.Mp4H264)
        {
            if (mediaType != MediaType.Video) return (null, "MP4 conversion is only supported for videos.");
            if (_videoProcessor is null) return (null, "Video processor is unavailable.");
            var mp4Path = GenerateUniquePath(dir, stem, ".mp4");
            var (ok, err) = await _videoProcessor.ConvertVideoToMp4Async(sourcePath, mp4Path, ct).ConfigureAwait(false);
            return ok ? (mp4Path, null) : (null, err);
        }

        if (targetFormat == MediaConvertFormat.VideoFrameJpeg)
        {
            if (mediaType != MediaType.Video) return (null, "Still frame extraction is only supported for videos.");
            if (_videoProcessor is null) return (null, "Video processor is unavailable.");
            var framePath = GenerateUniquePath(dir, $"{stem} - Frame", ".jpg");
            var (ok, err) = await _videoProcessor.ExtractStillFrameJpegAsync(sourcePath, framePath, videoPositionSeconds, ct).ConfigureAwait(false);
            return ok ? (framePath, null) : (null, err);
        }

        if (mediaType == MediaType.Video)
        {
            return (null, "Choose MP4 or Still Frame (JPEG) for video files.");
        }

        var targetExt = targetFormat switch
        {
            MediaConvertFormat.Jpeg => ".jpg",
            MediaConvertFormat.Png => ".png",
            MediaConvertFormat.Webp => ".webp",
            MediaConvertFormat.Tiff => ".tiff",
            MediaConvertFormat.Bmp => ".bmp",
            _ => ".jpg"
        };

        var destPath = GenerateUniquePath(dir, stem, targetExt);
        var tmpPath = destPath + ".winpic_conv.tmp";
        var origModUtc = File.GetLastWriteTimeUtc(sourcePath);

        try
        {
            var encodedOk = false;

            // 1. Prefer native WIC encoder for JPEG, PNG, TIFF, BMP (preserves EXIF DateTaken/Camera/GPS and supports HEIC/RAW input!)
            if (targetFormat is MediaConvertFormat.Jpeg or MediaConvertFormat.Png or MediaConvertFormat.Tiff or MediaConvertFormat.Bmp)
            {
                encodedOk = await TryConvertWithWicAsync(sourcePath, tmpPath, targetFormat, ct).ConfigureAwait(false);
            }

            // 2. WebP (or fallback when WIC lacks a codec) -> full-resolution upright decode + SkiaSharp encode
            if (!encodedOk)
            {
                encodedOk = await TryConvertWithSkiaAsync(sourcePath, mediaType, tmpPath, targetFormat, ct).ConfigureAwait(false);
            }

            if (!encodedOk || !File.Exists(tmpPath) || new FileInfo(tmpPath).Length == 0)
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                return (null, $"Could not convert '{Path.GetFileName(sourcePath)}' to {targetFormat}.");
            }

            File.SetLastWriteTimeUtc(tmpPath, origModUtc);
            File.Move(tmpPath, destPath, overwrite: false);
            return (destPath, null);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            return (null, ex.Message);
        }
    }

    private static async Task<bool> TryConvertWithWicAsync(
        string sourcePath,
        string tempOutputPath,
        MediaConvertFormat targetFormat,
        CancellationToken ct)
    {
        try
        {
            await using var readFs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 131072, useAsync: true);
            using var inRas = readFs.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(inRas).AsTask(ct).ConfigureAwait(false);

            // Respect EXIF orientation so the resulting JPEG/PNG/TIFF/BMP is always upright!
            using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                new BitmapTransform(),
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(ct).ConfigureAwait(false);

            var encoderId = targetFormat switch
            {
                MediaConvertFormat.Jpeg => BitmapEncoder.JpegEncoderId,
                MediaConvertFormat.Png => BitmapEncoder.PngEncoderId,
                MediaConvertFormat.Tiff => BitmapEncoder.TiffEncoderId,
                MediaConvertFormat.Bmp => BitmapEncoder.BmpEncoderId,
                _ => BitmapEncoder.JpegEncoderId
            };

            await using var writeFs = new FileStream(tempOutputPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 131072, useAsync: true);
            using var outRas = writeFs.AsRandomAccessStream();

            BitmapEncoder encoder;
            if (targetFormat == MediaConvertFormat.Jpeg)
            {
                var encProps = new BitmapPropertySet
                {
                    ["ImageQuality"] = new BitmapTypedValue(0.92f, Windows.Foundation.PropertyType.Single)
                };
                encoder = await BitmapEncoder.CreateAsync(encoderId, outRas, encProps).AsTask(ct).ConfigureAwait(false);
            }
            else
            {
                encoder = await BitmapEncoder.CreateAsync(encoderId, outRas).AsTask(ct).ConfigureAwait(false);
            }

            encoder.SetSoftwareBitmap(softwareBitmap);

            // Copy EXIF/GPS/DateTaken metadata onto JPEG & TIFF outputs cleanly (best-effort)
            if (targetFormat is MediaConvertFormat.Jpeg or MediaConvertFormat.Tiff)
            {
                try
                {
                    var srcProps = await decoder.BitmapProperties.GetPropertiesAsync(PreservedWicPropertyKeys).AsTask(ct).ConfigureAwait(false);
                    var toWrite = new BitmapPropertySet();
                    foreach (var kv in srcProps)
                    {
                        if (kv.Value is not null)
                        {
                            toWrite[kv.Key] = kv.Value;
                        }
                    }
                    toWrite["System.Photo.Orientation"] = new BitmapTypedValue((ushort)1, Windows.Foundation.PropertyType.UInt16);
                    if (toWrite.Count > 0)
                    {
                        await encoder.BitmapProperties.SetPropertiesAsync(toWrite).AsTask(ct).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Never fail conversion if a specific EXIF property isn't writable on the target codec
                }
            }

            await encoder.FlushAsync().AsTask(ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool> TryConvertWithSkiaAsync(
        string sourcePath,
        MediaType mediaType,
        string tempOutputPath,
        MediaConvertFormat targetFormat,
        CancellationToken ct)
    {
        try
        {
            // Decode full resolution (up to 12,000 px) with EXIF orientation applied via our WIC+Skia decoder
            var decoded = await _decoder.DecodeBgraAsync(sourcePath, mediaType, maxEdgePx: 12000, ct).ConfigureAwait(false);
            if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0) return false;

            var info = new SKImageInfo(decoded.Width, decoded.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(info);
            Marshal.Copy(decoded.BgraPixels, 0, bitmap.GetPixels(), decoded.BgraPixels.Length);

            var skFormat = targetFormat switch
            {
                MediaConvertFormat.Jpeg => SKEncodedImageFormat.Jpeg,
                MediaConvertFormat.Png => SKEncodedImageFormat.Png,
                MediaConvertFormat.Webp => SKEncodedImageFormat.Webp,
                MediaConvertFormat.Bmp => SKEncodedImageFormat.Bmp,
                _ => SKEncodedImageFormat.Png
            };
            var quality = targetFormat switch
            {
                MediaConvertFormat.Jpeg => 92,
                MediaConvertFormat.Webp => 90,
                _ => 100
            };

            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(skFormat, quality);
            if (data is null) return false;

            await using var fs = new FileStream(tempOutputPath, FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true);
            data.SaveTo(fs);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string GenerateUniquePath(string directory, string baseNameWithoutExt, string extension)
    {
        var ext = extension.StartsWith('.') ? extension : "." + extension;
        var candidate = Path.Combine(directory, baseNameWithoutExt + ext);
        if (!File.Exists(candidate)) return candidate;

        for (var i = 2; i < 10_000; i++)
        {
            candidate = Path.Combine(directory, $"{baseNameWithoutExt} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }

        return Path.Combine(directory, $"{baseNameWithoutExt}_{Guid.NewGuid():N}{ext}");
    }

    public static bool IsJpegExtension(string? fileNameOrPath)
    {
        var ext = Path.GetExtension(fileNameOrPath ?? string.Empty).ToLowerInvariant();
        return ext is ".jpg" or ".jpeg" or ".jpe" or ".jfif";
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref ShFileOpStruct lpFileOp);
}
