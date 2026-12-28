using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using WinPic.Core.Abstractions;
using WinPic.Core.Models;

namespace WinPic.Storage;

/// <summary>
/// High-performance L2 sharded binary packfile store (.wpcache) indexed by a dedicated SQLite WAL table.
/// Avoids Windows NTFS overhead of tens of thousands of loose thumbnail files and supports lock-free O(1) reads via RandomAccess.
/// </summary>
public sealed class PackfileThumbnailStore : IThumbnailCacheStore
{
    private const long MaxShardSizeBytes = 64L * 1024 * 1024; // 64 MB per shard
    private readonly string _cacheDir;
    private readonly string _indexConnString;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<int, SafeFileHandle> _readHandles = new();

    private int _activeShardId;
    private long _activeShardLength;
    private SafeFileHandle? _activeWriteHandle;
    private bool _disposed;

    public PackfileThumbnailStore(string cacheDirectory)
    {
        _cacheDir = cacheDirectory;
        Directory.CreateDirectory(_cacheDir);

        var indexDbPath = Path.Combine(_cacheDir, "thumb_index.db");
        _indexConnString = new SqliteConnectionStringBuilder
        {
            DataSource = indexDbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        }.ToString();
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_indexConnString);
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA mmap_size = 67108864;

                CREATE TABLE IF NOT EXISTS CacheEntries (
                    MediaId INTEGER NOT NULL,
                    Variant INTEGER NOT NULL,
                    ShardId INTEGER NOT NULL,
                    Offset INTEGER NOT NULL,
                    Length INTEGER NOT NULL,
                    UpdatedUtcTicks INTEGER NOT NULL,
                    PRIMARY KEY (MediaId, Variant)
                ) WITHOUT ROWID;
                """;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            await using var maxCmd = conn.CreateCommand();
            maxCmd.CommandText = "SELECT COALESCE(MAX(ShardId), 0) FROM CacheEntries;";
            _activeShardId = Convert.ToInt32(await maxCmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
            OpenActiveWriteShard(_activeShardId);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<byte[]?> TryReadAsync(int mediaId, CacheVariant variant, CancellationToken ct = default)
    {
        if (_disposed) return null;

        int shardId;
        long offset;
        int length;

        await using (var conn = new SqliteConnection(_indexConnString))
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT ShardId, Offset, Length FROM CacheEntries WHERE MediaId = @id AND Variant = @v;";
            cmd.Parameters.AddWithValue("@id", mediaId);
            cmd.Parameters.AddWithValue("@v", (int)variant);

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return null;
            }

            shardId = reader.GetInt32(0);
            offset = reader.GetInt64(1);
            length = reader.GetInt32(2);
        }

        if (length <= 0) return null;

        var handle = GetOrOpenReadHandle(shardId);
        if (handle is null || handle.IsInvalid || handle.IsClosed) return null;

        var buffer = GC.AllocateUninitializedArray<byte>(length);
        var bytesRead = await RandomAccess.ReadAsync(handle, buffer, offset, ct).ConfigureAwait(false);
        return bytesRead == length ? buffer : null;
    }

    public async Task WriteAsync(int mediaId, CacheVariant variant, ReadOnlyMemory<byte> encodedBytes, CancellationToken ct = default)
    {
        if (_disposed || encodedBytes.IsEmpty) return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return;

            if (_activeWriteHandle is null || _activeShardLength + encodedBytes.Length > MaxShardSizeBytes)
            {
                _activeShardId++;
                OpenActiveWriteShard(_activeShardId);
            }

            var writeOffset = _activeShardLength;
            await RandomAccess.WriteAsync(_activeWriteHandle!, encodedBytes, writeOffset, ct).ConfigureAwait(false);
            _activeShardLength += encodedBytes.Length;

            await using var conn = new SqliteConnection(_indexConnString);
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO CacheEntries (MediaId, Variant, ShardId, Offset, Length, UpdatedUtcTicks)
                VALUES (@id, @v, @shard, @off, @len, @ticks)
                ON CONFLICT(MediaId, Variant) DO UPDATE SET
                    ShardId = excluded.ShardId,
                    Offset = excluded.Offset,
                    Length = excluded.Length,
                    UpdatedUtcTicks = excluded.UpdatedUtcTicks;
                """;
            cmd.Parameters.AddWithValue("@id", mediaId);
            cmd.Parameters.AddWithValue("@v", (int)variant);
            cmd.Parameters.AddWithValue("@shard", _activeShardId);
            cmd.Parameters.AddWithValue("@off", writeOffset);
            cmd.Parameters.AddWithValue("@len", encodedBytes.Length);
            cmd.Parameters.AddWithValue("@ticks", DateTime.UtcNow.Ticks);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task DeleteAsync(int mediaId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_indexConnString);
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM CacheEntries WHERE MediaId = @id;";
            cmd.Parameters.AddWithValue("@id", mediaId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<(int EntryCount, long TotalBytes, int ShardCount)> GetStatsAsync(CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_indexConnString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*), COALESCE(SUM(Length), 0), COUNT(DISTINCT ShardId) FROM CacheEntries;";
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            return (r.GetInt32(0), r.GetInt64(1), r.GetInt32(2));
        }
        return (0, 0, 0);
    }

    private string GetShardPath(int shardId) => Path.Combine(_cacheDir, $"thumbs_{shardId:D4}.wpcache");

    private void OpenActiveWriteShard(int shardId)
    {
        _activeWriteHandle?.Dispose();
        var path = GetShardPath(shardId);
        _activeWriteHandle = File.OpenHandle(
            path,
            FileMode.OpenOrCreate,
            FileAccess.Write,
            FileShare.ReadWrite,
            FileOptions.Asynchronous);
        _activeShardLength = RandomAccess.GetLength(_activeWriteHandle);
    }

    private SafeFileHandle? GetOrOpenReadHandle(int shardId)
    {
        if (_readHandles.TryGetValue(shardId, out var existing) && !existing.IsInvalid && !existing.IsClosed)
        {
            return existing;
        }

        var path = GetShardPath(shardId);
        if (!File.Exists(path)) return null;

        var handle = File.OpenHandle(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            FileOptions.Asynchronous | FileOptions.RandomAccess);

        if (_readHandles.TryAdd(shardId, handle))
        {
            return handle;
        }

        handle.Dispose();
        return _readHandles.GetValueOrDefault(shardId);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _activeWriteHandle?.Dispose();
        _activeWriteHandle = null;

        foreach (var (_, handle) in _readHandles)
        {
            handle.Dispose();
        }
        _readHandles.Clear();
        _writeLock.Dispose();
    }
}
