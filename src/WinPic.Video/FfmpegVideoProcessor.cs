using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using SkiaSharp;
using Windows.Storage;
using Windows.Storage.FileProperties;
using WinPic.Core.Abstractions;
using WinPic.Core.Models;

namespace WinPic.Video;

/// <summary>
/// Video metadata, thumbnail, and 12-frame hover-scrubbing sprite generator.
/// Uses FFmpeg/FFprobe when available (for universal MKV/HEVC/AV1/ProRes support and fast keyframe sprites),
/// with automatic Windows Shell / Media Foundation fallback so videos work out of the box on any Windows machine.
/// </summary>
public sealed class FfmpegVideoProcessor : IVideoProcessor
{
    private readonly string? _ffmpegPath;
    private readonly string? _ffprobePath;

    public bool IsFfmpegAvailable => !string.IsNullOrEmpty(_ffmpegPath) && !string.IsNullOrEmpty(_ffprobePath);

    public FfmpegVideoProcessor()
    {
        _ffmpegPath = LocateExecutable("ffmpeg.exe");
        _ffprobePath = LocateExecutable("ffprobe.exe");
    }

    public async Task<ExtractedMetadata?> ProbeVideoMetadataAsync(string filePath, CancellationToken ct = default)
    {
        if (!File.Exists(filePath)) return null;

        if (!string.IsNullOrEmpty(_ffprobePath))
        {
            var probed = await ProbeWithFfprobeAsync(filePath, ct).ConfigureAwait(false);
            if (probed is not null) return probed;
        }

        return await ProbeWithWindowsPropertiesAsync(filePath, ct).ConfigureAwait(false);
    }

    public async Task<byte[]?> ExtractThumbnailWebpAsync(string filePath, int maxEdgePx, CancellationToken ct = default)
    {
        if (!File.Exists(filePath)) return null;

        if (!string.IsNullOrEmpty(_ffmpegPath))
        {
            var webp = await ExtractThumbWithFfmpegAsync(filePath, maxEdgePx, ct).ConfigureAwait(false);
            if (webp is { Length: > 0 }) return webp;
        }

        return await ExtractThumbWithWindowsShellAsync(filePath, maxEdgePx, ct).ConfigureAwait(false);
    }

    public async Task<byte[]?> ExtractHoverSpriteWebpAsync(
        string filePath,
        int frameCount,
        int tileWidth,
        int tileHeight,
        CancellationToken ct = default)
    {
        if (!File.Exists(filePath) || string.IsNullOrEmpty(_ffmpegPath)) return null;

        frameCount = Math.Clamp(frameCount, 4, 16);
        var meta = await ProbeVideoMetadataAsync(filePath, ct).ConfigureAwait(false);
        var durationSec = meta is { DurationMs: > 1000 } ? meta.DurationMs / 1000.0 : 10.0;
        var fps = Math.Max(0.05, frameCount / Math.Max(1.0, durationSec));

        // Single FFmpeg pass generating a horizontal tile sprite directly into JPEG stdout (100% native WIC compatible)
        var vf = $"fps={fps.ToString("F4", CultureInfo.InvariantCulture)},scale={tileWidth}:{tileHeight}:force_original_aspect_ratio=decrease,pad={tileWidth}:{tileHeight}:(ow-iw)/2:(oh-ih)/2:black,tile={frameCount}x1";
        var args = $"-hide_banner -loglevel error -skip_frame nokey -i \"{filePath}\" -frames:v 1 -vf \"{vf}\" -c:v mjpeg -q:v 5 -f image2pipe pipe:1";

        return await RunProcessCaptureStdoutAsync(_ffmpegPath, args, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
    }

    public async Task<(bool Success, string? Error)> ConvertVideoToMp4Async(string inputPath, string outputPath, CancellationToken ct = default)
    {
        if (!File.Exists(inputPath)) return (false, "Source video not found.");
        if (string.IsNullOrEmpty(_ffmpegPath))
        {
            return (false, "FFmpeg was not found on PATH. Install FFmpeg (e.g. 'winget install Gyan.FFmpeg') to convert videos to MP4.");
        }

        var tmpPath = outputPath + ".winpic_conv.mp4";
        try
        {
            var args = $"-y -hide_banner -loglevel error -i \"{inputPath}\" -c:v libx264 -preset medium -crf 20 -pix_fmt yuv420p -c:a aac -b:a 192k -movflags +faststart \"{tmpPath}\"";
            var (ok, err) = await RunProcessStatusAsync(_ffmpegPath, args, TimeSpan.FromMinutes(15), ct).ConfigureAwait(false);
            if (!ok || !File.Exists(tmpPath) || new FileInfo(tmpPath).Length == 0)
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                return (false, string.IsNullOrWhiteSpace(err) ? "FFmpeg conversion failed." : err.Trim());
            }

            File.Move(tmpPath, outputPath, overwrite: false);
            try { File.SetLastWriteTimeUtc(outputPath, File.GetLastWriteTimeUtc(inputPath)); } catch { }
            return (true, null);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            return (false, ex.Message);
        }
    }

    public async Task<(bool Success, string? Error)> ExtractStillFrameJpegAsync(
        string inputPath,
        string outputPath,
        double? positionSeconds = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(inputPath)) return (false, "Source video not found.");

        try
        {
            if (!string.IsNullOrEmpty(_ffmpegPath))
            {
                var pos = Math.Max(0, positionSeconds ?? 1.0);
                var ts = pos.ToString("F3", CultureInfo.InvariantCulture);
                var args = $"-y -hide_banner -loglevel error -ss {ts} -i \"{inputPath}\" -frames:v 1 -q:v 2 \"{outputPath}\"";
                var (ok, _) = await RunProcessStatusAsync(_ffmpegPath, args, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                if (ok && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0)
                {
                    try { File.SetLastWriteTimeUtc(outputPath, File.GetLastWriteTimeUtc(inputPath)); } catch { }
                    return (true, null);
                }

                // Fallback to t=0 for very short videos
                if (pos > 0)
                {
                    args = $"-y -hide_banner -loglevel error -ss 0 -i \"{inputPath}\" -frames:v 1 -q:v 2 \"{outputPath}\"";
                    (ok, _) = await RunProcessStatusAsync(_ffmpegPath, args, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                    if (ok && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0)
                    {
                        try { File.SetLastWriteTimeUtc(outputPath, File.GetLastWriteTimeUtc(inputPath)); } catch { }
                        return (true, null);
                    }
                }
            }

            // Windows Shell high-res fallback if FFmpeg isn't installed
            var fallbackBytes = await ExtractThumbWithWindowsShellAsync(inputPath, 1920, ct).ConfigureAwait(false);
            if (fallbackBytes is { Length: > 0 })
            {
                await File.WriteAllBytesAsync(outputPath, fallbackBytes, ct).ConfigureAwait(false);
                try { File.SetLastWriteTimeUtc(outputPath, File.GetLastWriteTimeUtc(inputPath)); } catch { }
                return (true, null);
            }

            return (false, "Could not extract a frame from this video.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Success, string? Error)> TrimVideoAsync(
        string inputPath,
        string outputPath,
        double startSeconds,
        double endSeconds,
        bool losslessStreamCopy = true,
        CancellationToken ct = default)
    {
        if (!File.Exists(inputPath)) return (false, "Source video not found.");
        if (string.IsNullOrEmpty(_ffmpegPath))
        {
            return (false, "FFmpeg was not found on PATH. Install FFmpeg (e.g. 'winget install Gyan.FFmpeg') to trim videos.");
        }
        if (endSeconds <= startSeconds + 0.1)
        {
            return (false, "End time must be after start time.");
        }

        var ext = Path.GetExtension(outputPath);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".mp4";
        var tmpPath = outputPath + ".winpic_trim" + ext;
        var startStr = Math.Max(0, startSeconds).ToString("F3", CultureInfo.InvariantCulture);
        var durationStr = (endSeconds - Math.Max(0, startSeconds)).ToString("F3", CultureInfo.InvariantCulture);

        try
        {
            var args = losslessStreamCopy
                ? $"-y -hide_banner -loglevel error -ss {startStr} -i \"{inputPath}\" -t {durationStr} -c copy -map 0 -avoid_negative_ts make_zero \"{tmpPath}\""
                : $"-y -hide_banner -loglevel error -ss {startStr} -i \"{inputPath}\" -t {durationStr} -c:v libx264 -preset medium -crf 19 -pix_fmt yuv420p -c:a aac -b:a 192k -movflags +faststart \"{tmpPath}\"";

            var (ok, err) = await RunProcessStatusAsync(_ffmpegPath, args, TimeSpan.FromMinutes(10), ct).ConfigureAwait(false);
            if (!ok || !File.Exists(tmpPath) || new FileInfo(tmpPath).Length == 0)
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                return (false, string.IsNullOrWhiteSpace(err) ? "FFmpeg trim failed." : err.Trim());
            }

            File.Move(tmpPath, outputPath, overwrite: false);
            try { File.SetLastWriteTimeUtc(outputPath, File.GetLastWriteTimeUtc(inputPath)); } catch { }
            return (true, null);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            return (false, ex.Message);
        }
    }

    private static async Task<(bool Ok, string StdErr)> RunProcessStatusAsync(string exePath, string args, TimeSpan timeout, CancellationToken ct)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            }
        };

        proc.Start();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        try
        {
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var err = await errTask.ConfigureAwait(false);
            return (proc.ExitCode == 0, err);
        }
        catch
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }
    }

    private async Task<byte[]?> ExtractThumbWithFfmpegAsync(string filePath, int maxEdgePx, CancellationToken ct)
    {
        var vf = $"scale='min({maxEdgePx},iw)':'min({maxEdgePx},ih)':force_original_aspect_ratio=decrease";
        // Seek 1 second in to avoid black intro frames; fallback to 0s for sub-second clips
        var args = $"-hide_banner -loglevel error -ss 00:00:01 -i \"{filePath}\" -frames:v 1 -vf \"{vf}\" -c:v mjpeg -q:v 4 -f image2pipe pipe:1";
        var bytes = await RunProcessCaptureStdoutAsync(_ffmpegPath!, args, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);

        if (bytes is null or { Length: 0 })
        {
            args = $"-hide_banner -loglevel error -ss 0 -i \"{filePath}\" -frames:v 1 -vf \"{vf}\" -c:v mjpeg -q:v 4 -f image2pipe pipe:1";
            bytes = await RunProcessCaptureStdoutAsync(_ffmpegPath!, args, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
        }

        return bytes;
    }

    private static async Task<byte[]?> ExtractThumbWithWindowsShellAsync(string filePath, int maxEdgePx, CancellationToken ct)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(filePath).AsTask(ct).ConfigureAwait(false);
            using var thumb = await file.GetThumbnailAsync(ThumbnailMode.VideosView, (uint)Math.Max(128, maxEdgePx)).AsTask(ct).ConfigureAwait(false);
            if (thumb is null || thumb.Size == 0) return null;

            using var stream = thumb.AsStreamForRead();
            using var skBitmap = SKBitmap.Decode(stream);
            if (skBitmap is null) return null;

            using var img = SKImage.FromBitmap(skBitmap);
            using var data = img.Encode(SKEncodedImageFormat.Jpeg, 82);
            return data?.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static async Task<ExtractedMetadata?> ProbeWithWindowsPropertiesAsync(string filePath, CancellationToken ct)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(filePath).AsTask(ct).ConfigureAwait(false);
            var props = await file.Properties.GetVideoPropertiesAsync().AsTask(ct).ConfigureAwait(false);

            return new ExtractedMetadata
            {
                Width = (int)props.Width,
                Height = (int)props.Height,
                DurationMs = (int)Math.Clamp(props.Duration.TotalMilliseconds, 0, int.MaxValue),
                BitrateKbps = (int)(props.Bitrate / 1000),
                Rating = props.Rating > 0 ? (byte)Math.Clamp((props.Rating + 12) / 25, 1, 5) : null,
                Caption = string.IsNullOrWhiteSpace(props.Title) ? null : props.Title,
                Latitude = props.Latitude,
                Longitude = props.Longitude,
                Tags = props.Keywords.Count > 0 ? props.Keywords.ToArray() : []
            };
        }
        catch
        {
            return null;
        }
    }

    private async Task<ExtractedMetadata?> ProbeWithFfprobeAsync(string filePath, CancellationToken ct)
    {
        var args = $"-v quiet -print_format json -show_format -show_streams \"{filePath}\"";
        var jsonBytes = await RunProcessCaptureStdoutAsync(_ffprobePath!, args, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
        if (jsonBytes is null or { Length: 0 }) return null;

        try
        {
            using var doc = JsonDocument.Parse(jsonBytes);
            var root = doc.RootElement;

            int width = 0, height = 0, durationMs = 0, bitrateKbps = 0;
            double fps = 0;
            string? vCodec = null, aCodec = null;
            long dateTaken = 0;

            if (root.TryGetProperty("format", out var fmt))
            {
                if (fmt.TryGetProperty("duration", out var durEl) &&
                    double.TryParse(durEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var durSec))
                {
                    durationMs = (int)Math.Clamp(durSec * 1000.0, 0, int.MaxValue);
                }

                if (fmt.TryGetProperty("bit_rate", out var brEl) &&
                    long.TryParse(brEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var br))
                {
                    bitrateKbps = (int)(br / 1000);
                }

                if (fmt.TryGetProperty("tags", out var tags) &&
                    tags.TryGetProperty("creation_time", out var ctEl) &&
                    DateTimeOffset.TryParse(ctEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
                {
                    dateTaken = dto.UtcTicks;
                }
            }

            if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var stream in streams.EnumerateArray())
                {
                    var codecType = stream.TryGetProperty("codec_type", out var ctProp) ? ctProp.GetString() : null;
                    if (codecType == "video" && vCodec is null)
                    {
                        vCodec = stream.TryGetProperty("codec_name", out var cn) ? cn.GetString()?.ToUpperInvariant() : null;
                        if (stream.TryGetProperty("width", out var w)) width = w.GetInt32();
                        if (stream.TryGetProperty("height", out var h)) height = h.GetInt32();
                        if (stream.TryGetProperty("avg_frame_rate", out var frEl))
                        {
                            fps = ParseFraction(frEl.GetString());
                        }
                    }
                    else if (codecType == "audio" && aCodec is null)
                    {
                        aCodec = stream.TryGetProperty("codec_name", out var cn) ? cn.GetString()?.ToUpperInvariant() : null;
                    }
                }
            }

            return new ExtractedMetadata
            {
                DateTakenUtcTicks = dateTaken,
                Width = width,
                Height = height,
                DurationMs = durationMs,
                VideoCodec = vCodec,
                AudioCodec = aCodec,
                FrameRate = fps,
                BitrateKbps = bitrateKbps
            };
        }
        catch
        {
            return null;
        }
    }

    private static double ParseFraction(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var parts = text.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var num) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var den) &&
            den > 0)
        {
            return Math.Round(num / den, 2);
        }
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) ? val : 0;
    }

    private static async Task<byte[]?> RunProcessCaptureStdoutAsync(
        string exePath,
        string arguments,
        TimeSpan timeout,
        CancellationToken ct)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };

        try
        {
            if (!proc.Start()) return null;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            using var ms = new MemoryStream();
            var copyTask = proc.StandardOutput.BaseStream.CopyToAsync(ms, timeoutCts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

            await Task.WhenAll(copyTask, errTask, proc.WaitForExitAsync(timeoutCts.Token)).ConfigureAwait(false);
            return proc.ExitCode == 0 ? ms.ToArray() : null;
        }
        catch
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            return null;
        }
    }

    private static string? LocateExecutable(string fileName)
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDir, fileName),
            Path.Combine(baseDir, "ffmpeg", fileName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinPic", "ffmpeg", fileName)
        };

        foreach (var c in candidates)
        {
            if (File.Exists(c)) return c;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var full = Path.Combine(dir, fileName);
                if (File.Exists(full)) return full;
            }
        }

        return null;
    }
}
