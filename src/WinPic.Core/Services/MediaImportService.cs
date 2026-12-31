using System.Globalization;
using System.IO.Enumeration;
using System.Text;
using WinPic.Core.Abstractions;
using WinPic.Core.Models;

namespace WinPic.Core.Services;

/// <summary>
/// Full Windows Photo Gallery style import engine supporting both USB WPD/MTP devices (iPhone, Android, cameras)
/// and local folders/SD cards: dynamic time-gap regrouping, arbitrary group splitting/merging, per-group names &amp; tags,
/// individual item selection, duplicate detection, auto-rotation during import, and verified delete-after-import.
/// </summary>
public sealed class MediaImportService
{
    private static readonly HashSet<char> InvalidNameChars = [.. Path.GetInvalidFileNameChars()];

    private readonly ICatalogRepository _catalog;
    private readonly IMetadataReader _metadataReader;
    private readonly ILibraryIndexer _indexer;
    private readonly PortableDeviceService _portableDevices;
    private readonly IImageAutoRotator? _autoRotator;
    private readonly IMetadataSyncService? _metadataSync;

    public MediaImportService(
        ICatalogRepository catalog,
        IMetadataReader metadataReader,
        ILibraryIndexer indexer,
        PortableDeviceService? portableDevices = null,
        IImageAutoRotator? autoRotator = null,
        IMetadataSyncService? metadataSync = null)
    {
        _catalog = catalog;
        _metadataReader = metadataReader;
        _indexer = indexer;
        _portableDevices = portableDevices ?? new PortableDeviceService();
        _autoRotator = autoRotator;
        _metadataSync = metadataSync;
    }

    public IReadOnlyList<PortableDeviceInfo> GetConnectedPortableDevices()
        => _portableDevices.GetConnectedDevices();

    public IDisposable? TryOpenPortableSession(string deviceId)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(deviceId)) return null;
        return _portableDevices.OpenSession(deviceId);
    }

    public async Task<byte[]?> TryReadPortableThumbnailAsync(IDisposable? sessionObj, string objectId, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows() || sessionObj is not PortableDeviceSession session) return null;
        return await session.TryReadThumbnailBytesAsync(objectId, ct).ConfigureAwait(false);
    }

    public async Task<byte[]?> TryReadPortableHeaderAsync(IDisposable? sessionObj, string objectId, int maxBytes = 131072, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows() || sessionObj is not PortableDeviceSession session) return null;
        return await session.TryReadObjectHeaderBytesAsync(objectId, maxBytes, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ImportFileCandidate>> DiscoverDeviceCandidatesAsync(
        string deviceId,
        IProgress<string>? scanProgress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return [];

        var rawObjects = await Task.Run(
            () => _portableDevices.EnumerateMedia(deviceId, count => scanProgress?.Report($"Found {count:N0} items on device..."), ct),
            ct).ConfigureAwait(false);

        if (rawObjects.Count == 0) return [];

        var discovered = new List<ImportFileCandidate>(rawObjects.Count);
        foreach (var obj in rawObjects)
        {
            ct.ThrowIfCancellationRequested();
            var isDup = await _catalog.HasMatchingFileAsync(obj.FileName, obj.FileSize, ct).ConfigureAwait(false);
            discovered.Add(new ImportFileCandidate(
                sourcePath: $"wpd://{deviceId}/{obj.ObjectId}",
                fileName: obj.FileName,
                mediaType: obj.MediaType,
                fileSize: obj.FileSize,
                timestampLocal: obj.TimestampLocal,
                isDuplicate: isDup,
                portableDeviceId: obj.DeviceId,
                portableObjectId: obj.ObjectId));
        }

        return discovered;
    }

    public async Task<IReadOnlyList<ImportFileCandidate>> DiscoverFolderCandidatesAsync(
        string sourceFolder,
        IProgress<string>? scanProgress = null,
        CancellationToken ct = default)
    {
        if (!Directory.Exists(sourceFolder)) return [];

        var discovered = new List<ImportFileCandidate>();

        var files = new FileSystemEnumerable<(string FullPath, string Name, long Length, DateTimeOffset ModTime)>(
            sourceFolder,
            (ref FileSystemEntry entry) => (
                entry.ToFullPath(),
                entry.FileName.ToString(),
                entry.Length,
                entry.LastWriteTimeUtc))
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                !entry.IsDirectory &&
                (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0 &&
                MediaFileExtensions.TryClassify(entry.FileName, out _),
            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) == 0
        };

        foreach (var (fullPath, name, length, modTime) in files)
        {
            ct.ThrowIfCancellationRequested();
            if (!MediaFileExtensions.TryClassify(name.AsSpan(), out var mediaType)) continue;

            var meta = await _metadataReader.ReadAsync(fullPath, mediaType, ct).ConfigureAwait(false);
            var timestamp = meta.DateTakenUtcTicks > 0
                ? new DateTimeOffset(meta.DateTakenUtcTicks, TimeSpan.Zero).ToLocalTime()
                : modTime.ToLocalTime();

            var isDup = await _catalog.HasMatchingFileAsync(name, length, ct).ConfigureAwait(false);
            discovered.Add(new ImportFileCandidate(fullPath, name, mediaType, length, timestamp, isDup));

            if (discovered.Count % 25 == 0)
            {
                scanProgress?.Report($"Found {discovered.Count:N0} items...");
            }
        }

        return discovered;
    }

    // Convenience wrappers preserved for existing callers & unit tests
    public async Task<IReadOnlyList<ImportSessionGroup>> DiscoverDeviceSessionsAsync(
        string deviceId,
        int sessionGapHours = 2,
        IProgress<string>? scanProgress = null,
        CancellationToken ct = default)
    {
        var all = await DiscoverDeviceCandidatesAsync(deviceId, scanProgress, ct).ConfigureAwait(false);
        return GroupCandidatesByGap(all, TimeSpan.FromHours(Math.Clamp(sessionGapHours, 1, 72)), newestFirst: true);
    }

    public async Task<IReadOnlyList<ImportSessionGroup>> DiscoverSessionsAsync(
        string sourceFolder,
        int sessionGapHours = 2,
        CancellationToken ct = default)
    {
        var all = await DiscoverFolderCandidatesAsync(sourceFolder, null, ct).ConfigureAwait(false);
        return GroupCandidatesByGap(all, TimeSpan.FromHours(Math.Clamp(sessionGapHours, 1, 72)), newestFirst: false);
    }

    /// <summary>
    /// Instantly regroups discovered candidates by an arbitrary time-gap threshold (no device/disk re-scan needed).
    /// </summary>
    public static List<ImportSessionGroup> GroupCandidatesByGap(
        IReadOnlyList<ImportFileCandidate> candidates,
        TimeSpan gap,
        bool newestFirst = true)
    {
        if (candidates.Count == 0) return [];

        var sorted = candidates.OrderBy(c => c.TimestampLocal).ToList();
        var sessions = new List<ImportSessionGroup>();
        var dateCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        ImportSessionGroup? current = null;
        DateTimeOffset prevTime = default;

        foreach (var candidate in sorted)
        {
            var startNew = current is null ||
                           (gap < TimeSpan.FromDays(3650) && (candidate.TimestampLocal - prevTime) > gap);

            if (startNew)
            {
                var dateKey = candidate.TimestampLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                dateCounts.TryGetValue(dateKey, out var countForDate);
                countForDate++;
                dateCounts[dateKey] = countForDate;

                var suggested = countForDate == 1 ? dateKey : $"{dateKey}_Group{countForDate}";
                current = new ImportSessionGroup
                {
                    SessionIndex = sessions.Count + 1,
                    SuggestedFolderName = suggested,
                    StartTimeLocal = candidate.TimestampLocal,
                    EndTimeLocal = candidate.TimestampLocal
                };
                sessions.Add(current);
            }

            current!.Files.Add(candidate);
            current.EndTimeLocal = candidate.TimestampLocal;
            prevTime = candidate.TimestampLocal;
        }

        if (newestFirst)
        {
            sessions.Reverse();
        }

        ReindexGroups(sessions);
        if (sessions.Count > 0)
        {
            sessions[0].IsExpanded = true;
        }
        return sessions;
    }

    /// <summary>
    /// Splits a group arbitrarily right before <paramref name="splitBeforeItemIndex"/> into two independent groups.
    /// </summary>
    public static bool SplitGroupAt(List<ImportSessionGroup> groups, int groupIndex, int splitBeforeItemIndex)
    {
        if (groupIndex < 0 || groupIndex >= groups.Count) return false;
        var source = groups[groupIndex];
        if (splitBeforeItemIndex <= 0 || splitBeforeItemIndex >= source.Files.Count) return false;

        var rightFiles = source.Files.GetRange(splitBeforeItemIndex, source.Files.Count - splitBeforeItemIndex);
        source.Files.RemoveRange(splitBeforeItemIndex, rightFiles.Count);
        source.RefreshTimeBounds();

        var newGroup = new ImportSessionGroup
        {
            CustomName = string.IsNullOrWhiteSpace(source.CustomName) ? string.Empty : $"{source.CustomName} (Part 2)",
            TagsText = source.TagsText,
            SuggestedFolderName = rightFiles[0].TimestampLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            IsExpanded = true
        };
        newGroup.Files.AddRange(rightFiles);
        newGroup.RefreshTimeBounds();

        groups.Insert(groupIndex + 1, newGroup);
        ReindexGroups(groups);
        return true;
    }

    /// <summary>
    /// Merges group at <paramref name="groupIndex"/> into the group immediately above it.
    /// </summary>
    public static bool MergeWithPreviousGroup(List<ImportSessionGroup> groups, int groupIndex)
    {
        if (groupIndex <= 0 || groupIndex >= groups.Count) return false;
        var target = groups[groupIndex - 1];
        var merging = groups[groupIndex];

        target.Files.AddRange(merging.Files);
        target.Files.Sort((a, b) => a.TimestampLocal.CompareTo(b.TimestampLocal));
        target.RefreshTimeBounds();
        groups.RemoveAt(groupIndex);
        ReindexGroups(groups);
        return true;
    }

    public static string FormatFolderName(ImportSessionGroup group, ImportFolderNamePattern pattern)
    {
        var dateStr = group.StartTimeLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var cleanCustom = SanitizeSegment(group.CustomName);

        // Preserve explicit SuggestedFolderName when user didn't supply CustomName (legacy callers)
        if (string.IsNullOrEmpty(cleanCustom) &&
            !string.IsNullOrWhiteSpace(group.SuggestedFolderName) &&
            !string.Equals(group.SuggestedFolderName, dateStr, StringComparison.OrdinalIgnoreCase))
        {
            return SanitizeSegment(group.SuggestedFolderName);
        }

        return pattern switch
        {
            ImportFolderNamePattern.DateTakenPlusName => string.IsNullOrEmpty(cleanCustom) ? dateStr : $"{dateStr} {cleanCustom}",
            ImportFolderNamePattern.NamePlusDateTaken => string.IsNullOrEmpty(cleanCustom) ? dateStr : $"{cleanCustom} {dateStr}",
            ImportFolderNamePattern.DateTakenOnly => dateStr,
            ImportFolderNamePattern.NameOnly => string.IsNullOrEmpty(cleanCustom) ? dateStr : cleanCustom,
            _ => dateStr
        };
    }

    public static string FormatExamplePreview(ImportFolderNamePattern folderPattern, ImportFileNamePattern filePattern)
    {
        var sampleGroup = new ImportSessionGroup
        {
            CustomName = "Himalayas",
            StartTimeLocal = new DateTimeOffset(2026, 12, 26, 14, 0, 0, TimeSpan.Zero)
        };
        var folder = FormatFolderName(sampleGroup, folderPattern);
        var file = FormatTargetFileName(
            new ImportFileCandidate("IMG_4821.jpg", "IMG_4821.jpg", MediaType.Photo, 1000, sampleGroup.StartTimeLocal, false),
            sampleGroup,
            new ImportOptions { SourceFolder = "", DestinationRoot = "", FolderNamePattern = folderPattern, FileNamePattern = filePattern },
            sequenceNumber: 1);
        return $@"{folder}\{file}";
    }

    public static string FormatTargetFileName(
        ImportFileCandidate candidate,
        ImportSessionGroup group,
        ImportOptions options,
        int sequenceNumber)
    {
        var ext = Path.GetExtension(candidate.FileName);
        if (options.UseRenamePattern && !string.IsNullOrWhiteSpace(options.RenamePattern))
        {
            var pseudo = new MediaItem
            {
                FileName = candidate.FileName,
                DateTakenUtcTicks = candidate.TimestampLocal.UtcTicks
            };
            var eventLabel = !string.IsNullOrWhiteSpace(group.CustomName) ? group.CustomName : FormatFolderName(group, options.FolderNamePattern);
            return BatchRenameService.FormatFileNameBase(pseudo, options.RenamePattern, eventLabel, sequenceNumber) + ext;
        }

        var cleanName = SanitizeSegment(group.CustomName);
        var dateStr = candidate.TimestampLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        return options.FileNamePattern switch
        {
            ImportFileNamePattern.Name when !string.IsNullOrEmpty(cleanName) => $"{cleanName} {sequenceNumber:000}{ext}",
            ImportFileNamePattern.DateTakenPlusName => string.IsNullOrEmpty(cleanName)
                ? $"{dateStr} {sequenceNumber:000}{ext}"
                : $"{dateStr} {cleanName} {sequenceNumber:000}{ext}",
            ImportFileNamePattern.NamePlusDateTaken => string.IsNullOrEmpty(cleanName)
                ? $"{dateStr} {sequenceNumber:000}{ext}"
                : $"{cleanName} {dateStr} {sequenceNumber:000}{ext}",
            _ => candidate.FileName
        };
    }

    public async Task<ImportResult> ExecuteImportAsync(
        IReadOnlyList<ImportSessionGroup> sessions,
        ImportOptions options,
        IProgress<ImportProgress>? progress = null,
        CancellationToken ct = default)
    {
        var selectedCandidatesTotal = sessions.Sum(s => s.Files.Count(f => f.IsSelected));
        var completed = 0;
        var imported = 0;
        var skipped = 0;
        var errors = 0;
        var createdFolders = new List<string>();
        var importedPathToTags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        Directory.CreateDirectory(options.DestinationRoot);
        var rootFolderNode = await _catalog.AddOrUpdateWatchedFolderAsync(options.DestinationRoot, ct).ConfigureAwait(false);

        var openDeviceSessions = new Dictionary<string, IDisposable>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var session in sessions)
            {
                ct.ThrowIfCancellationRequested();
                var chosenFiles = session.Files.Where(f => f.IsSelected).ToList();
                if (chosenFiles.Count == 0) continue;

                var folderName = FormatFolderName(session, options.FolderNamePattern);
                var destDir = Path.Combine(options.DestinationRoot, folderName);
                Directory.CreateDirectory(destDir);
                if (!createdFolders.Contains(destDir, StringComparer.OrdinalIgnoreCase))
                {
                    createdFolders.Add(destDir);
                }

                // Combine global initial tags + this group's custom tags
                var groupTags = ParseTags(session.TagsText)
                    .Concat(options.InitialTags)
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var seq = 1;
                foreach (var candidate in chosenFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    completed++;
                    progress?.Report(new ImportProgress(completed, selectedCandidatesTotal, candidate.FileName));

                    if (options.SkipDuplicates && candidate.IsDuplicate)
                    {
                        skipped++;
                        continue;
                    }

                    try
                    {
                        var targetName = FormatTargetFileName(candidate, session, options, seq++);
                        var targetPath = ResolveUniquePath(destDir, targetName);
                        var isPortable = !string.IsNullOrEmpty(candidate.PortableDeviceId) && !string.IsNullOrEmpty(candidate.PortableObjectId);

                        if (isPortable && OperatingSystem.IsWindows())
                        {
                            if (!openDeviceSessions.TryGetValue(candidate.PortableDeviceId!, out var sessionObj))
                            {
                                sessionObj = _portableDevices.OpenSession(candidate.PortableDeviceId!);
                                openDeviceSessions[candidate.PortableDeviceId!] = sessionObj;
                            }

                            var wpdSession = (PortableDeviceSession)sessionObj;
                            await wpdSession.CopyObjectToFileAsync(candidate.PortableObjectId!, targetPath, ct).ConfigureAwait(false);
                            File.SetLastWriteTimeUtc(targetPath, candidate.TimestampLocal.UtcDateTime);

                            if (options.AutoRotatePhotos && _autoRotator is not null)
                            {
                                await _autoRotator.AutoRotateFileIfNeededAsync(targetPath, candidate.MediaType, ct).ConfigureAwait(false);
                            }

                            if (options.DeleteFromDeviceAfterImport && File.Exists(targetPath) && new FileInfo(targetPath).Length > 0)
                            {
                                await wpdSession.TryDeleteObjectAsync(candidate.PortableObjectId!, ct).ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            await CopyFileAsync(candidate.SourcePath, targetPath, ct).ConfigureAwait(false);
                            File.SetLastWriteTimeUtc(targetPath, File.GetLastWriteTimeUtc(candidate.SourcePath));

                            var srcSidecar = Path.ChangeExtension(candidate.SourcePath, ".xmp");
                            if (File.Exists(srcSidecar))
                            {
                                var dstSidecar = Path.ChangeExtension(targetPath, ".xmp");
                                if (!File.Exists(dstSidecar)) File.Copy(srcSidecar, dstSidecar, overwrite: false);
                            }

                            if (options.AutoRotatePhotos && _autoRotator is not null)
                            {
                                await _autoRotator.AutoRotateFileIfNeededAsync(targetPath, candidate.MediaType, ct).ConfigureAwait(false);
                            }

                            if (options.DeleteFromDeviceAfterImport && File.Exists(targetPath) && new FileInfo(targetPath).Length > 0)
                            {
                                try { File.Delete(candidate.SourcePath); } catch { }
                            }
                        }

                        if (groupTags.Count > 0)
                        {
                            importedPathToTags[targetPath] = groupTags;
                        }
                        imported++;
                    }
                    catch
                    {
                        errors++;
                    }
                }
            }
        }
        finally
        {
            foreach (var wpd in openDeviceSessions.Values)
            {
                wpd.Dispose();
            }
        }

        // Index newly imported folders into SQLite catalog
        await _indexer.ScanFolderAsync(rootFolderNode.Path, ct).ConfigureAwait(false);

        // Apply per-group & initial tags to newly imported files
        if (importedPathToTags.Count > 0)
        {
            var slots = await _catalog.QueryIndexSlotsAsync(new MediaQuery { FolderId = rootFolderNode.FolderId, IncludeSubfolders = true }, ct).ConfigureAwait(false);
            var batch = await _catalog.GetMediaBatchByIdsAsync(slots.Select(s => s.MediaId).ToArray(), ct).ConfigureAwait(false);

            var idsByTag = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in batch.Values)
            {
                if (importedPathToTags.TryGetValue(m.FilePath, out var tags))
                {
                    foreach (var tag in tags)
                    {
                        if (!idsByTag.TryGetValue(tag, out var list))
                        {
                            list = [];
                            idsByTag[tag] = list;
                        }
                        list.Add(m.MediaId);
                    }
                }
            }

            foreach (var (tag, ids) in idsByTag)
            {
                await _catalog.AddTagAsync(ids, tag, ct).ConfigureAwait(false);
            }

            _metadataSync?.NotifyMetadataDirty();
        }

        return new ImportResult(imported, skipped, errors, createdFolders);
    }

    private static void ReindexGroups(List<ImportSessionGroup> groups)
    {
        for (var i = 0; i < groups.Count; i++)
        {
            groups[i].SessionIndex = i + 1;
        }
    }

    private static IEnumerable<string> ParseTags(string tagsText)
    {
        if (string.IsNullOrWhiteSpace(tagsText)) return [];
        return tagsText.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static string SanitizeSegment(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input.Trim())
        {
            if (!InvalidNameChars.Contains(ch)) sb.Append(ch);
        }
        return sb.ToString().Trim();
    }

    private static string ResolveUniquePath(string directory, string fileName)
    {
        var candidate = Path.Combine(directory, fileName);
        if (!File.Exists(candidate)) return candidate;

        var baseName = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var i = 1; i < 10_000; i++)
        {
            candidate = Path.Combine(directory, $"{baseName}_{i}{ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(directory, $"{baseName}_{Guid.NewGuid():N}{ext}");
    }

    private static async Task CopyFileAsync(string sourcePath, string targetPath, CancellationToken ct)
    {
        await using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, useAsync: true);
        await using var dst = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, useAsync: true);
        await src.CopyToAsync(dst, 131072, ct).ConfigureAwait(false);
    }
}
