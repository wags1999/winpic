using WinPic.Core.Abstractions;
using WinPic.Core.Models;

namespace WinPic.Metadata;

/// <summary>
/// Debounced background service that flushes MetadataDirty items from SQLite back to embedded EXIF/XMP or .xmp sidecars.
/// </summary>
public sealed class BackgroundMetadataSyncService : IMetadataSyncService
{
    private readonly ICatalogRepository _catalog;
    private readonly IMetadataWriter _writer;
    private readonly ISettingsService _settings;
    private readonly Timer _debounceTimer;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private bool _disposed;

    public event EventHandler<MetadataSyncStatus>? StatusChanged;
    public MetadataSyncStatus CurrentStatus { get; private set; } = new(0, false, "Synced");

    public BackgroundMetadataSyncService(
        ICatalogRepository catalog,
        IMetadataWriter writer,
        ISettingsService settings)
    {
        _catalog = catalog;
        _writer = writer;
        _settings = settings;
        _debounceTimer = new Timer(_ => _ = SyncNowAsync(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void NotifyMetadataDirty()
    {
        if (_disposed) return;
        _debounceTimer.Change(1500, Timeout.Infinite);
    }

    public async Task SyncNowAsync(CancellationToken ct = default)
    {
        if (_disposed) return;
        if (!await _syncLock.WaitAsync(0, ct).ConfigureAwait(false)) return;

        try
        {
            var policy = _settings.Current.MetadataWritePolicy;
            var preserveMod = _settings.Current.PreserveFileModifiedTime;

            if (policy == MetadataWritePolicy.CatalogOnly)
            {
                var count = await _catalog.GetDirtyMetadataCountAsync(ct).ConfigureAwait(false);
                PublishStatus(new MetadataSyncStatus(count, false, "Catalog-only mode"));
                return;
            }

            while (!ct.IsCancellationRequested && !_disposed)
            {
                var dirtyItems = await _catalog.GetDirtyMetadataItemsAsync(32, ct).ConfigureAwait(false);
                if (dirtyItems.Count == 0)
                {
                    PublishStatus(new MetadataSyncStatus(0, false, "Metadata synced"));
                    break;
                }

                var totalDirty = await _catalog.GetDirtyMetadataCountAsync(ct).ConfigureAwait(false);
                PublishStatus(new MetadataSyncStatus(totalDirty, true, $"Syncing metadata ({totalDirty} remaining)..."));

                var anyProgress = false;
                foreach (var item in dirtyItems)
                {
                    if (ct.IsCancellationRequested || _disposed) break;

                    var (success, newModTicks, _) = await _writer.WriteMetadataAsync(item, policy, preserveMod, ct).ConfigureAwait(false);
                    if (success)
                    {
                        await _catalog.MarkMetadataSyncedAsync(item.MediaId, newModTicks, ct).ConfigureAwait(false);
                        anyProgress = true;
                    }
                }

                if (!anyProgress)
                {
                    var remaining = await _catalog.GetDirtyMetadataCountAsync(ct).ConfigureAwait(false);
                    PublishStatus(new MetadataSyncStatus(remaining, false, $"{remaining} file(s) pending sync"));
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled gracefully
        }
        catch (Exception ex)
        {
            PublishStatus(new MetadataSyncStatus(CurrentStatus.PendingCount, false, $"Sync paused: {ex.Message}"));
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private void PublishStatus(MetadataSyncStatus status)
    {
        CurrentStatus = status;
        StatusChanged?.Invoke(this, status);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _debounceTimer.Dispose();
        _syncLock.Dispose();
    }
}
