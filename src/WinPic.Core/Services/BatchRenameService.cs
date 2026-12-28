using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using WinPic.Core.Abstractions;
using WinPic.Core.Models;

namespace WinPic.Core.Services;

/// <summary>
/// Pattern-based batch file renamer with collision detection, companion .xmp sidecar renaming,
/// and catalog move synchronization so ratings, tags, and captions are always preserved.
/// Supported tokens: {Date}, {Date:format}, {Time}, {Time:format}, {OrigName}, {Event}, {Camera}, {Seq}, {Seq:000}.
/// </summary>
public sealed partial class BatchRenameService
{
    private static readonly HashSet<char> InvalidFileNameChars = [.. Path.GetInvalidFileNameChars()];

    [GeneratedRegex(@"\{(?<token>[A-Za-z]+)(?::(?<fmt>[^}]+))?\}", RegexOptions.Compiled)]
    private static partial Regex TokenRegex();

    private readonly ICatalogRepository _catalog;

    public BatchRenameService(ICatalogRepository catalog)
    {
        _catalog = catalog;
    }

    public IReadOnlyList<RenamePreviewItem> BuildPreview(
        IReadOnlyList<MediaItem> items,
        string pattern,
        string eventName = "",
        int startNumber = 1)
    {
        var results = new List<RenamePreviewItem>(items.Count);
        var plannedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sourcePaths = new HashSet<string>(items.Select(i => i.FilePath), StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var seq = startNumber + i;
            var baseName = FormatFileNameBase(item, pattern, eventName, seq);
            var ext = Path.GetExtension(item.FileName);
            var newName = baseName + ext;
            var newPath = Path.Combine(item.FolderPath, newName);

            var collidesInBatch = !plannedTargets.Add(newPath);
            var collidesOnDisk = !string.Equals(item.FilePath, newPath, StringComparison.OrdinalIgnoreCase)
                                 && !sourcePaths.Contains(newPath)
                                 && File.Exists(newPath);

            results.Add(new RenamePreviewItem(
                item.MediaId,
                item.FilePath,
                item.FileName,
                newName,
                newPath,
                collidesInBatch || collidesOnDisk));
        }

        return results;
    }

    public async Task<RenameResult> ExecuteRenameAsync(
        IReadOnlyList<RenamePreviewItem> plan,
        CancellationToken ct = default)
    {
        var renamed = 0;
        var skipped = 0;
        var errors = 0;

        // Filter actionable non-conflicting items
        var actionable = plan
            .Where(p => !p.HasConflict && !string.Equals(p.OriginalPath, p.NewPath, StringComparison.Ordinal))
            .ToList();

        skipped += plan.Count - actionable.Count;
        if (actionable.Count == 0)
        {
            return new RenameResult(0, skipped, 0);
        }

        // Phase 1: Move to temporary sibling names to avoid swap/case-only rename collisions
        var staged = new List<(RenamePreviewItem Item, string TempPath, string? SidecarOrig, string? SidecarTemp)>(actionable.Count);
        foreach (var item in actionable)
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(item.OriginalPath))
            {
                errors++;
                continue;
            }

            try
            {
                var dir = Path.GetDirectoryName(item.OriginalPath) ?? string.Empty;
                var tempPath = Path.Combine(dir, $".winpic_ren_{Guid.NewGuid():N}{Path.GetExtension(item.OriginalPath)}");
                File.Move(item.OriginalPath, tempPath);

                string? scOrig = null, scTemp = null;
                var candidateSidecar = Path.ChangeExtension(item.OriginalPath, ".xmp");
                if (File.Exists(candidateSidecar))
                {
                    scOrig = candidateSidecar;
                    scTemp = tempPath + ".xmp";
                    File.Move(scOrig, scTemp);
                }

                staged.Add((item, tempPath, scOrig, scTemp));
            }
            catch
            {
                errors++;
            }
        }

        // Phase 2: Move temp files to final target names & update SQLite catalog
        foreach (var (item, tempPath, _, scTemp) in staged)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                File.Move(tempPath, item.NewPath);
                if (scTemp is not null && File.Exists(scTemp))
                {
                    var newSidecar = Path.ChangeExtension(item.NewPath, ".xmp");
                    if (!File.Exists(newSidecar))
                    {
                        File.Move(scTemp, newSidecar);
                    }
                }

                var ntfsId = StorageHardwareDetector.TryGetNtfsFileId(item.NewPath);
                await _catalog.TryMoveMediaAsync(item.OriginalPath, item.NewPath, ntfsId, ct).ConfigureAwait(false);
                renamed++;
            }
            catch
            {
                // Attempt rollback to original name if phase 2 failed
                try
                {
                    if (File.Exists(tempPath) && !File.Exists(item.OriginalPath))
                    {
                        File.Move(tempPath, item.OriginalPath);
                    }
                }
                catch { }
                errors++;
            }
        }

        return new RenameResult(renamed, skipped, errors);
    }

    public static string FormatFileNameBase(MediaItem item, string pattern, string eventName, int sequenceNumber)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            pattern = "{OrigName}";
        }

        var localDt = item.DateTakenLocal;
        var origBase = Path.GetFileNameWithoutExtension(item.FileName);
        var cleanEvent = SanitizeSegment(eventName);
        var cleanCamera = SanitizeSegment(item.CameraMakeModel);

        var rendered = TokenRegex().Replace(pattern, match =>
        {
            var token = match.Groups["token"].Value;
            var fmt = match.Groups["fmt"].Success ? match.Groups["fmt"].Value : null;

            return token.ToUpperInvariant() switch
            {
                "DATE" => localDt.ToString(string.IsNullOrEmpty(fmt) ? "yyyy-MM-dd" : fmt, CultureInfo.InvariantCulture),
                "TIME" => localDt.ToString(string.IsNullOrEmpty(fmt) ? "HHmmss" : fmt, CultureInfo.InvariantCulture),
                "ORIGNAME" => origBase,
                "EVENT" => cleanEvent,
                "CAMERA" => cleanCamera,
                "SEQ" => sequenceNumber.ToString(string.IsNullOrEmpty(fmt) ? "000" : fmt, CultureInfo.InvariantCulture),
                _ => match.Value
            };
        });

        var sanitized = SanitizeSegment(rendered).Trim('_', '-', ' ');
        return string.IsNullOrWhiteSpace(sanitized) ? origBase : sanitized;
    }

    private static string SanitizeSegment(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input.Trim())
        {
            if (!InvalidFileNameChars.Contains(ch))
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }
}
