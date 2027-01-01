using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using WinPic.Core.Abstractions;
using WinPic.Core.Models;

namespace WinPic.Storage;

public sealed class SqliteCatalogRepository : ICatalogRepository
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public SqliteCatalogRepository(string databasePath)
    {
        var dir = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        };
        _connectionString = builder.ToString();
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var pragma = conn.CreateCommand();
        pragma.CommandText = """
            PRAGMA foreign_keys = ON;
            PRAGMA busy_timeout = 5000;
            PRAGMA temp_store = MEMORY;
            PRAGMA cache_size = -65536;
            """;
        await pragma.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return conn;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA mmap_size = 268435456;

                CREATE TABLE IF NOT EXISTS Folders (
                    FolderId INTEGER PRIMARY KEY AUTOINCREMENT,
                    Path TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    Name TEXT NOT NULL,
                    ParentFolderId INTEGER NULL REFERENCES Folders(FolderId) ON DELETE CASCADE,
                    IsWatchedRoot INTEGER NOT NULL DEFAULT 0,
                    LastScannedUtcTicks INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS MediaItems (
                    MediaId INTEGER PRIMARY KEY AUTOINCREMENT,
                    FolderId INTEGER NOT NULL REFERENCES Folders(FolderId) ON DELETE CASCADE,
                    FileName TEXT NOT NULL COLLATE NOCASE,
                    Extension TEXT NOT NULL COLLATE NOCASE,
                    MediaType INTEGER NOT NULL DEFAULT 0,
                    FileSize INTEGER NOT NULL DEFAULT 0,
                    FileModifiedUtcTicks INTEGER NOT NULL DEFAULT 0,
                    DateTakenUtcTicks INTEGER NOT NULL DEFAULT 0,
                    Width INTEGER NOT NULL DEFAULT 0,
                    Height INTEGER NOT NULL DEFAULT 0,
                    Orientation INTEGER NOT NULL DEFAULT 1,
                    DurationMs INTEGER NOT NULL DEFAULT 0,
                    Rating INTEGER NOT NULL DEFAULT 0,
                    Flag INTEGER NOT NULL DEFAULT 0,
                    Caption TEXT NOT NULL DEFAULT '',
                    Latitude REAL NULL,
                    Longitude REAL NULL,
                    LocationName TEXT NOT NULL DEFAULT '',
                    CameraMakeModel TEXT NOT NULL DEFAULT '',
                    LensModel TEXT NOT NULL DEFAULT '',
                    ExposureSummary TEXT NOT NULL DEFAULT '',
                    VideoCodec TEXT NOT NULL DEFAULT '',
                    AudioCodec TEXT NOT NULL DEFAULT '',
                    FrameRate REAL NOT NULL DEFAULT 0,
                    BitrateKbps INTEGER NOT NULL DEFAULT 0,
                    NtfsFileId INTEGER NOT NULL DEFAULT 0,
                    PerceptualHash INTEGER NOT NULL DEFAULT 0,
                    MetadataExtracted INTEGER NOT NULL DEFAULT 0,
                    HasHoverSprite INTEGER NOT NULL DEFAULT 0,
                    HasEdits INTEGER NOT NULL DEFAULT 0,
                    MetadataDirty INTEGER NOT NULL DEFAULT 0,
                    UNIQUE(FolderId, FileName)
                );

                CREATE TABLE IF NOT EXISTS Tags (
                    TagId INTEGER PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    ParentTagId INTEGER NULL REFERENCES Tags(TagId) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS MediaTags (
                    MediaId INTEGER NOT NULL REFERENCES MediaItems(MediaId) ON DELETE CASCADE,
                    TagId INTEGER NOT NULL REFERENCES Tags(TagId) ON DELETE CASCADE,
                    PRIMARY KEY (MediaId, TagId)
                );

                CREATE TABLE IF NOT EXISTS CalendarEvents (
                    EventUid TEXT PRIMARY KEY,
                    CalendarName TEXT NOT NULL DEFAULT '',
                    Summary TEXT NOT NULL,
                    Location TEXT NOT NULL DEFAULT '',
                    StartUtcTicks INTEGER NOT NULL,
                    EndUtcTicks INTEGER NOT NULL,
                    IsAllDay INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS People (
                    PersonId INTEGER PRIMARY KEY AUTOINCREMENT,
                    DisplayName TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    CentroidEmbedding BLOB NOT NULL
                );

                CREATE TABLE IF NOT EXISTS EditRecipes (
                    MediaId INTEGER PRIMARY KEY REFERENCES MediaItems(MediaId) ON DELETE CASCADE,
                    RecipeJson TEXT NOT NULL,
                    UpdatedUtcTicks INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS FaceRegions (
                    FaceId INTEGER PRIMARY KEY AUTOINCREMENT,
                    MediaId INTEGER NOT NULL REFERENCES MediaItems(MediaId) ON DELETE CASCADE,
                    PersonId INTEGER NULL REFERENCES People(PersonId) ON DELETE SET NULL,
                    RectX REAL NOT NULL,
                    RectY REAL NOT NULL,
                    RectW REAL NOT NULL,
                    RectH REAL NOT NULL,
                    Confidence REAL NOT NULL DEFAULT 1.0,
                    IsConfirmed INTEGER NOT NULL DEFAULT 0,
                    Embedding BLOB NULL
                );

                CREATE INDEX IF NOT EXISTS IX_FaceRegions_Media ON FaceRegions(MediaId);
                CREATE INDEX IF NOT EXISTS IX_FaceRegions_Person ON FaceRegions(PersonId);

                CREATE INDEX IF NOT EXISTS IX_Folders_Parent ON Folders(ParentFolderId);
                CREATE INDEX IF NOT EXISTS IX_Media_DateTaken ON MediaItems(DateTakenUtcTicks DESC, MediaId);
                CREATE INDEX IF NOT EXISTS IX_Media_Folder_Date ON MediaItems(FolderId, DateTakenUtcTicks DESC);
                CREATE INDEX IF NOT EXISTS IX_Media_Rating_Flag ON MediaItems(Rating, Flag, DateTakenUtcTicks DESC);
                CREATE INDEX IF NOT EXISTS IX_Media_Type_Date ON MediaItems(MediaType, DateTakenUtcTicks DESC);
                CREATE INDEX IF NOT EXISTS IX_Media_PendingMeta ON MediaItems(MetadataExtracted) WHERE MetadataExtracted = 0;
                CREATE INDEX IF NOT EXISTS IX_Media_DirtyMeta ON MediaItems(MetadataDirty) WHERE MetadataDirty = 1;
                CREATE INDEX IF NOT EXISTS IX_Media_NtfsFileId ON MediaItems(NtfsFileId) WHERE NtfsFileId != 0;
                CREATE INDEX IF NOT EXISTS IX_Media_FileSize_Name ON MediaItems(FileName, FileSize);
                CREATE INDEX IF NOT EXISTS IX_Media_Geo ON MediaItems(Latitude, Longitude) WHERE Latitude IS NOT NULL AND Longitude IS NOT NULL;
                CREATE INDEX IF NOT EXISTS IX_MediaTags_Tag ON MediaTags(TagId, MediaId);
                CREATE INDEX IF NOT EXISTS IX_Calendar_Range ON CalendarEvents(StartUtcTicks, EndUtcTicks);

                CREATE VIRTUAL TABLE IF NOT EXISTS MediaSearchFts USING fts5(
                    FileName,
                    Caption,
                    TagsText,
                    LocationName,
                    CameraMakeModel,
                    FolderPath,
                    tokenize = 'unicode61 remove_diacritics 2'
                );
                """;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            // Non-breaking Phase 2 & Phase 4 migrations for existing databases
            await EnsureColumnExistsAsync(conn, "Tags", "ParentTagId", "INTEGER NULL", ct).ConfigureAwait(false);
            await EnsureColumnExistsAsync(conn, "MediaItems", "FacesScanned", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
            await EnsureColumnExistsAsync(conn, "People", "BirthUtcTicks", "INTEGER NULL", ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task EnsureColumnExistsAsync(
        SqliteConnection conn,
        string tableName,
        string columnName,
        string columnDef,
        CancellationToken ct)
    {
        await using var check = conn.CreateCommand();
        check.CommandText = $"PRAGMA table_info({tableName});";
        var exists = false;
        await using (var r = await check.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                if (string.Equals(r.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }
        }

        if (!exists)
        {
            await using var alter = conn.CreateCommand();
            alter.CommandText = $"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnDef};";
            await alter.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task<FolderNode> AddOrUpdateWatchedFolderAsync(string path, CancellationToken ct = default)
    {
        var normalized = NormalizePath(path);
        var id = await GetOrCreateFolderIdAsync(normalized, null, isWatchedRoot: true, ct).ConfigureAwait(false);
        return new FolderNode
        {
            FolderId = id,
            Path = normalized,
            Name = GetFolderDisplayName(normalized),
            IsWatchedRoot = true
        };
    }

    public async Task RemoveWatchedFolderAsync(int folderId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using var getPathCmd = conn.CreateCommand();
            getPathCmd.Transaction = tx;
            getPathCmd.CommandText = "SELECT Path FROM Folders WHERE FolderId = @id;";
            getPathCmd.Parameters.AddWithValue("@id", folderId);
            var rootPath = (string?)await getPathCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);

            if (rootPath is not null)
            {
                var prefix = rootPath.EndsWith('\\') ? rootPath : rootPath + "\\";
                await using var delFts = conn.CreateCommand();
                delFts.Transaction = tx;
                delFts.CommandText = """
                    DELETE FROM MediaSearchFts WHERE rowid IN (
                        SELECT m.MediaId FROM MediaItems m
                        JOIN Folders f ON f.FolderId = m.FolderId
                        WHERE f.FolderId = @id OR f.Path LIKE @prefix
                    );
                    """;
                delFts.Parameters.AddWithValue("@id", folderId);
                delFts.Parameters.AddWithValue("@prefix", prefix + "%");
                await delFts.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                await using var delFolders = conn.CreateCommand();
                delFolders.Transaction = tx;
                delFolders.CommandText = "DELETE FROM Folders WHERE FolderId = @id OR Path LIKE @prefix;";
                delFolders.Parameters.AddWithValue("@id", folderId);
                delFolders.Parameters.AddWithValue("@prefix", prefix + "%");
                await delFolders.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task RenameOrMoveFolderPathAsync(
        int folderId,
        string newFullPath,
        int? newParentFolderId = null,
        CancellationToken ct = default)
    {
        var normalizedNew = NormalizePath(newFullPath);
        var newName = GetFolderDisplayName(normalizedNew);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using var getCmd = conn.CreateCommand();
            getCmd.Transaction = tx;
            getCmd.CommandText = "SELECT Path FROM Folders WHERE FolderId = @id;";
            getCmd.Parameters.AddWithValue("@id", folderId);
            var oldPath = (string?)await getCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(oldPath))
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return;
            }

            var oldNorm = NormalizePath(oldPath);
            var oldPrefix = oldNorm.EndsWith('\\') ? oldNorm : oldNorm + "\\";
            var newPrefix = normalizedNew.EndsWith('\\') ? normalizedNew : normalizedNew + "\\";

            var descendants = new List<(int Id, string Path)>();
            await using (var descCmd = conn.CreateCommand())
            {
                descCmd.Transaction = tx;
                descCmd.CommandText = "SELECT FolderId, Path FROM Folders WHERE Path LIKE @prefix;";
                descCmd.Parameters.AddWithValue("@prefix", oldPrefix + "%");
                await using var r = await descCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    descendants.Add((r.GetInt32(0), r.GetString(1)));
                }
            }

            await using (var updSelf = conn.CreateCommand())
            {
                updSelf.Transaction = tx;
                if (newParentFolderId.HasValue)
                {
                    updSelf.CommandText = "UPDATE Folders SET Path = @path, Name = @name, ParentFolderId = @parentId WHERE FolderId = @id;";
                    updSelf.Parameters.AddWithValue("@parentId", newParentFolderId.Value);
                }
                else
                {
                    updSelf.CommandText = "UPDATE Folders SET Path = @path, Name = @name WHERE FolderId = @id;";
                }
                updSelf.Parameters.AddWithValue("@path", normalizedNew);
                updSelf.Parameters.AddWithValue("@name", newName);
                updSelf.Parameters.AddWithValue("@id", folderId);
                await updSelf.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (descendants.Count > 0)
            {
                await using var updDesc = conn.CreateCommand();
                updDesc.Transaction = tx;
                updDesc.CommandText = "UPDATE Folders SET Path = @path WHERE FolderId = @id;";
                var pPath = updDesc.Parameters.Add("@path", SqliteType.Text);
                var pId = updDesc.Parameters.Add("@id", SqliteType.Integer);

                foreach (var (descId, descPath) in descendants)
                {
                    var suffix = descPath.Length >= oldPrefix.Length ? descPath[oldPrefix.Length..] : string.Empty;
                    pPath.Value = newPrefix + suffix;
                    pId.Value = descId;
                    await updDesc.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }

            var affectedMediaIds = new List<int>();
            await using (var mediaCmd = conn.CreateCommand())
            {
                mediaCmd.Transaction = tx;
                mediaCmd.CommandText = """
                    SELECT m.MediaId FROM MediaItems m
                    JOIN Folders f ON f.FolderId = m.FolderId
                    WHERE f.FolderId = @id OR f.Path LIKE @newPrefix;
                    """;
                mediaCmd.Parameters.AddWithValue("@id", folderId);
                mediaCmd.Parameters.AddWithValue("@newPrefix", newPrefix + "%");
                await using var r = await mediaCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    affectedMediaIds.Add(r.GetInt32(0));
                }
            }

            foreach (var mid in affectedMediaIds)
            {
                await RefreshFtsRowInternalAsync(conn, tx, mid, ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<int> GetOrCreateFolderIdAsync(string folderPath, int? parentFolderId, bool isWatchedRoot, CancellationToken ct = default)
    {
        var normalized = NormalizePath(folderPath);
        var name = GetFolderDisplayName(normalized);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            return await GetOrCreateFolderIdInternalAsync(conn, null, normalized, name, parentFolderId, isWatchedRoot, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task<int> GetOrCreateFolderIdInternalAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string normalizedPath,
        string name,
        int? parentFolderId,
        bool isWatchedRoot,
        CancellationToken ct)
    {
        await using var upsert = conn.CreateCommand();
        upsert.Transaction = tx;
        upsert.CommandText = """
            INSERT INTO Folders (Path, Name, ParentFolderId, IsWatchedRoot)
            VALUES (@path, @name, @parentId, @isRoot)
            ON CONFLICT(Path) DO UPDATE SET
                IsWatchedRoot = CASE WHEN excluded.IsWatchedRoot = 1 THEN 1 ELSE Folders.IsWatchedRoot END,
                ParentFolderId = COALESCE(Folders.ParentFolderId, excluded.ParentFolderId);
            SELECT FolderId FROM Folders WHERE Path = @path;
            """;
        upsert.Parameters.AddWithValue("@path", normalizedPath);
        upsert.Parameters.AddWithValue("@name", name);
        upsert.Parameters.AddWithValue("@parentId", (object?)parentFolderId ?? DBNull.Value);
        upsert.Parameters.AddWithValue("@isRoot", isWatchedRoot ? 1 : 0);

        var result = await upsert.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(result);
    }

    public async Task<IReadOnlyList<FolderNode>> GetFoldersAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT f.FolderId, f.Path, f.Name, f.ParentFolderId, f.IsWatchedRoot, f.LastScannedUtcTicks,
                   (SELECT COUNT(*) FROM MediaItems m WHERE m.FolderId = f.FolderId) AS ItemCount
            FROM Folders f
            ORDER BY f.Path ASC;
            """;

        var raw = new List<FolderNode>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            raw.Add(new FolderNode
            {
                FolderId = reader.GetInt32(0),
                Path = reader.GetString(1),
                Name = reader.GetString(2),
                ParentFolderId = reader.IsDBNull(3) ? null : reader.GetInt32(3),
                IsWatchedRoot = reader.GetInt32(4) != 0,
                LastScannedUtcTicks = reader.GetInt64(5),
                ItemCount = reader.GetInt32(6)
            });
        }

        return BuildHierarchicalFolderList(raw);
    }

    private static List<FolderNode> BuildHierarchicalFolderList(List<FolderNode> raw)
    {
        if (raw.Count == 0) return raw;

        var byId = new Dictionary<int, FolderNode>(raw.Count);
        var byPath = new Dictionary<string, FolderNode>(raw.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var f in raw)
        {
            byId[f.FolderId] = f;
            var normPath = NormalizePath(f.Path);
            byPath[normPath] = f;
        }

        var childrenByParent = new Dictionary<int, List<FolderNode>>();
        var roots = new List<FolderNode>();

        foreach (var f in raw)
        {
            FolderNode? parent = null;
            if (f.ParentFolderId.HasValue &&
                f.ParentFolderId.Value != f.FolderId &&
                byId.TryGetValue(f.ParentFolderId.Value, out var explicitParent))
            {
                parent = explicitParent;
            }
            else
            {
                // Fallback: infer nearest ancestor folder from path so sub-folders always indent under their parent
                var probe = NormalizePath(f.Path);
                while (!string.IsNullOrEmpty(probe))
                {
                    var parentDir = Path.GetDirectoryName(probe);
                    if (string.IsNullOrEmpty(parentDir) || string.Equals(parentDir, probe, StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                    var normParent = NormalizePath(parentDir);
                    if (byPath.TryGetValue(normParent, out var ancestor) && ancestor.FolderId != f.FolderId)
                    {
                        parent = ancestor;
                        break;
                    }
                    probe = normParent;
                }
            }

            if (parent is not null)
            {
                if (!childrenByParent.TryGetValue(parent.FolderId, out var kids))
                {
                    kids = new List<FolderNode>();
                    childrenByParent[parent.FolderId] = kids;
                }
                kids.Add(f);
            }
            else
            {
                roots.Add(f);
            }
        }

        static int CompareFolders(FolderNode a, FolderNode b)
        {
            var cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
        }

        roots.Sort(CompareFolders);
        foreach (var kids in childrenByParent.Values)
        {
            kids.Sort(CompareFolders);
        }

        var ordered = new List<FolderNode>(raw.Count);
        var visited = new HashSet<int>();

        void Walk(FolderNode node, int depth)
        {
            if (!visited.Add(node.FolderId)) return;
            node.Depth = depth;
            var hasKids = childrenByParent.TryGetValue(node.FolderId, out var kids) && kids.Count > 0;
            node.HasChildren = hasKids;
            ordered.Add(node);
            if (hasKids && kids is not null)
            {
                foreach (var child in kids)
                {
                    Walk(child, depth + 1);
                }
            }
        }

        foreach (var root in roots)
        {
            Walk(root, 0);
        }

        // Safety net for any cyclical/orphaned nodes
        foreach (var f in raw)
        {
            if (!visited.Contains(f.FolderId))
            {
                Walk(f, 0);
            }
        }

        return ordered;
    }

    public async Task UpdateFolderScanTimeAsync(int folderId, long utcTicks, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE Folders SET LastScannedUtcTicks = @ticks WHERE FolderId = @id;";
            cmd.Parameters.AddWithValue("@ticks", utcTicks);
            cmd.Parameters.AddWithValue("@id", folderId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<(int MediaId, string FilePath, MediaType MediaType)>> BulkUpsertFileStubsAsync(
        IReadOnlyList<DiscoveredFileStub> stubs,
        CancellationToken ct = default)
    {
        if (stubs.Count == 0) return [];

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using var upsertCmd = conn.CreateCommand();
            upsertCmd.Transaction = tx;
            upsertCmd.CommandText = """
                INSERT INTO MediaItems (
                    FolderId, FileName, Extension, MediaType, FileSize,
                    FileModifiedUtcTicks, DateTakenUtcTicks, NtfsFileId, MetadataExtracted
                )
                VALUES (
                    @folderId, @fileName, @ext, @mediaType, @size,
                    @modTicks, @modTicks, @ntfsId, 0
                )
                ON CONFLICT(FolderId, FileName) DO UPDATE SET
                    FileSize = excluded.FileSize,
                    NtfsFileId = CASE WHEN excluded.NtfsFileId != 0 THEN excluded.NtfsFileId ELSE MediaItems.NtfsFileId END,
                    MetadataExtracted = CASE
                        WHEN MediaItems.FileModifiedUtcTicks != excluded.FileModifiedUtcTicks
                             OR MediaItems.FileSize != excluded.FileSize THEN 0
                        ELSE MediaItems.MetadataExtracted
                    END,
                    FileModifiedUtcTicks = excluded.FileModifiedUtcTicks
                RETURNING MediaId, MetadataExtracted;
                """;

            var pFolderId = upsertCmd.Parameters.Add("@folderId", SqliteType.Integer);
            var pFileName = upsertCmd.Parameters.Add("@fileName", SqliteType.Text);
            var pExt = upsertCmd.Parameters.Add("@ext", SqliteType.Text);
            var pType = upsertCmd.Parameters.Add("@mediaType", SqliteType.Integer);
            var pSize = upsertCmd.Parameters.Add("@size", SqliteType.Integer);
            var pMod = upsertCmd.Parameters.Add("@modTicks", SqliteType.Integer);
            var pNtfs = upsertCmd.Parameters.Add("@ntfsId", SqliteType.Integer);
            upsertCmd.Prepare();

            await using var ftsDel = conn.CreateCommand();
            ftsDel.Transaction = tx;
            ftsDel.CommandText = "DELETE FROM MediaSearchFts WHERE rowid = @id;";
            var pFtsDelId = ftsDel.Parameters.Add("@id", SqliteType.Integer);
            ftsDel.Prepare();

            await using var ftsIns = conn.CreateCommand();
            ftsIns.Transaction = tx;
            ftsIns.CommandText = """
                INSERT INTO MediaSearchFts (rowid, FileName, Caption, TagsText, LocationName, CameraMakeModel, FolderPath)
                VALUES (@id, @fileName, '', '', '', '', @folderPath);
                """;
            var pFtsId = ftsIns.Parameters.Add("@id", SqliteType.Integer);
            var pFtsName = ftsIns.Parameters.Add("@fileName", SqliteType.Text);
            var pFtsFolder = ftsIns.Parameters.Add("@folderPath", SqliteType.Text);
            ftsIns.Prepare();

            var needsMetadata = new List<(int MediaId, string FilePath, MediaType MediaType)>();

            foreach (var stub in stubs)
            {
                pFolderId.Value = stub.FolderId;
                pFileName.Value = stub.FileName;
                pExt.Value = stub.Extension;
                pType.Value = (int)stub.MediaType;
                pSize.Value = stub.FileSize;
                pMod.Value = stub.FileModifiedUtcTicks;
                pNtfs.Value = stub.NtfsFileId;

                await using var reader = await upsertCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var mediaId = reader.GetInt32(0);
                    var extracted = reader.GetInt32(1) != 0;
                    if (!extracted)
                    {
                        needsMetadata.Add((mediaId, Path.Combine(stub.FolderPath, stub.FileName), stub.MediaType));

                        pFtsDelId.Value = mediaId;
                        await ftsDel.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                        pFtsId.Value = mediaId;
                        pFtsName.Value = stub.FileName;
                        pFtsFolder.Value = stub.FolderPath;
                        await ftsIns.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                }
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return needsMetadata;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task BulkUpdateMetadataAsync(
        IReadOnlyList<(int MediaId, ExtractedMetadata Metadata)> updates,
        CancellationToken ct = default)
    {
        if (updates.Count == 0) return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using var updateCmd = conn.CreateCommand();
            updateCmd.Transaction = tx;
            updateCmd.CommandText = """
                UPDATE MediaItems SET
                    DateTakenUtcTicks = CASE WHEN @dateTaken > 0 THEN @dateTaken ELSE DateTakenUtcTicks END,
                    Width = CASE WHEN @w > 0 THEN @w ELSE Width END,
                    Height = CASE WHEN @h > 0 THEN @h ELSE Height END,
                    Orientation = @orient,
                    DurationMs = CASE WHEN @dur > 0 THEN @dur ELSE DurationMs END,
                    Rating = CASE WHEN @rating IS NOT NULL AND Rating = 0 THEN @rating ELSE Rating END,
                    Caption = CASE WHEN @caption != '' AND Caption = '' THEN @caption ELSE Caption END,
                    Latitude = COALESCE(@lat, Latitude),
                    Longitude = COALESCE(@lon, Longitude),
                    CameraMakeModel = @camera,
                    LensModel = @lens,
                    ExposureSummary = @exposure,
                    VideoCodec = @vcodec,
                    AudioCodec = @acodec,
                    FrameRate = @fps,
                    BitrateKbps = @bitrate,
                    MetadataExtracted = 1
                WHERE MediaId = @id;
                """;

            var pId = updateCmd.Parameters.Add("@id", SqliteType.Integer);
            var pDate = updateCmd.Parameters.Add("@dateTaken", SqliteType.Integer);
            var pW = updateCmd.Parameters.Add("@w", SqliteType.Integer);
            var pH = updateCmd.Parameters.Add("@h", SqliteType.Integer);
            var pOrient = updateCmd.Parameters.Add("@orient", SqliteType.Integer);
            var pDur = updateCmd.Parameters.Add("@dur", SqliteType.Integer);
            var pRating = updateCmd.Parameters.Add("@rating", SqliteType.Integer);
            var pCaption = updateCmd.Parameters.Add("@caption", SqliteType.Text);
            var pLat = updateCmd.Parameters.Add("@lat", SqliteType.Real);
            var pLon = updateCmd.Parameters.Add("@lon", SqliteType.Real);
            var pCamera = updateCmd.Parameters.Add("@camera", SqliteType.Text);
            var pLens = updateCmd.Parameters.Add("@lens", SqliteType.Text);
            var pExp = updateCmd.Parameters.Add("@exposure", SqliteType.Text);
            var pVCodec = updateCmd.Parameters.Add("@vcodec", SqliteType.Text);
            var pACodec = updateCmd.Parameters.Add("@acodec", SqliteType.Text);
            var pFps = updateCmd.Parameters.Add("@fps", SqliteType.Real);
            var pBitrate = updateCmd.Parameters.Add("@bitrate", SqliteType.Integer);
            updateCmd.Prepare();

            foreach (var (mediaId, m) in updates)
            {
                pId.Value = mediaId;
                pDate.Value = m.DateTakenUtcTicks;
                pW.Value = m.Width;
                pH.Value = m.Height;
                pOrient.Value = m.Orientation;
                pDur.Value = m.DurationMs;
                pRating.Value = m.Rating.HasValue ? (object)m.Rating.Value : DBNull.Value;
                pCaption.Value = m.Caption ?? string.Empty;
                pLat.Value = m.Latitude.HasValue ? (object)m.Latitude.Value : DBNull.Value;
                pLon.Value = m.Longitude.HasValue ? (object)m.Longitude.Value : DBNull.Value;
                pCamera.Value = m.CameraMakeModel ?? string.Empty;
                pLens.Value = m.LensModel ?? string.Empty;
                pExp.Value = m.ExposureSummary ?? string.Empty;
                pVCodec.Value = m.VideoCodec ?? string.Empty;
                pACodec.Value = m.AudioCodec ?? string.Empty;
                pFps.Value = m.FrameRate;
                pBitrate.Value = m.BitrateKbps;
                await updateCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                if (m.Tags.Count > 0)
                {
                    foreach (var tag in m.Tags)
                    {
                        var trimmed = tag.Trim();
                        if (trimmed.Length == 0) continue;
                        await AttachTagInternalAsync(conn, tx, mediaId, trimmed, ct).ConfigureAwait(false);
                    }
                }

                await RefreshFtsRowInternalAsync(conn, tx, mediaId, ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<(int MediaId, string FilePath, MediaType MediaType)>> GetPendingMetadataItemsAsync(
        int limit,
        CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT m.MediaId, f.Path, m.FileName, m.MediaType
            FROM MediaItems m
            JOIN Folders f ON f.FolderId = m.FolderId
            WHERE m.MetadataExtracted = 0
            LIMIT @limit;
            """;
        cmd.Parameters.AddWithValue("@limit", limit);

        var result = new List<(int, string, MediaType)>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add((
                reader.GetInt32(0),
                Path.Combine(reader.GetString(1), reader.GetString(2)),
                (MediaType)reader.GetInt32(3)));
        }
        return result;
    }

    public async Task MarkHoverSpriteReadyAsync(int mediaId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE MediaItems SET HasHoverSprite = 1 WHERE MediaId = @id;";
            cmd.Parameters.AddWithValue("@id", mediaId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<bool> TryMoveMediaAsync(string oldPath, string newPath, long ntfsFileId, CancellationToken ct = default)
    {
        var oldFolder = NormalizePath(Path.GetDirectoryName(oldPath) ?? string.Empty);
        var oldName = Path.GetFileName(oldPath);
        var newFolder = NormalizePath(Path.GetDirectoryName(newPath) ?? string.Empty);
        var newName = Path.GetFileName(newPath);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            int? mediaId = null;

            await using (var findCmd = conn.CreateCommand())
            {
                findCmd.Transaction = tx;
                findCmd.CommandText = """
                    SELECT m.MediaId
                    FROM MediaItems m
                    JOIN Folders f ON f.FolderId = m.FolderId
                    WHERE f.Path = @oldFolder AND m.FileName = @oldName
                    LIMIT 1;
                    """;
                findCmd.Parameters.AddWithValue("@oldFolder", oldFolder);
                findCmd.Parameters.AddWithValue("@oldName", oldName);
                var obj = await findCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                if (obj is not null) mediaId = Convert.ToInt32(obj);
            }

            if (mediaId is null && ntfsFileId != 0)
            {
                await using var findById = conn.CreateCommand();
                findById.Transaction = tx;
                findById.CommandText = "SELECT MediaId FROM MediaItems WHERE NtfsFileId = @ntfsId LIMIT 1;";
                findById.Parameters.AddWithValue("@ntfsId", ntfsFileId);
                var obj = await findById.ExecuteScalarAsync(ct).ConfigureAwait(false);
                if (obj is not null) mediaId = Convert.ToInt32(obj);
            }

            if (mediaId is null)
            {
                await tx.RollbackAsync(ct).ConfigureAwait(false);
                return false;
            }

            var newFolderId = await GetOrCreateFolderIdInternalAsync(
                conn, tx, newFolder, GetFolderDisplayName(newFolder), null, false, ct).ConfigureAwait(false);

            await using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = """
                    UPDATE MediaItems
                    SET FolderId = @newFolderId, FileName = @newName, Extension = @newExt
                    WHERE MediaId = @id;
                    """;
                upd.Parameters.AddWithValue("@newFolderId", newFolderId);
                upd.Parameters.AddWithValue("@newName", newName);
                upd.Parameters.AddWithValue("@newExt", Path.GetExtension(newName));
                upd.Parameters.AddWithValue("@id", mediaId.Value);
                await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await RefreshFtsRowInternalAsync(conn, tx, mediaId.Value, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task DeleteMediaByPathAsync(string filePath, CancellationToken ct = default)
    {
        var folder = NormalizePath(Path.GetDirectoryName(filePath) ?? string.Empty);
        var name = Path.GetFileName(filePath);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using var findCmd = conn.CreateCommand();
            findCmd.Transaction = tx;
            findCmd.CommandText = """
                SELECT m.MediaId FROM MediaItems m
                JOIN Folders f ON f.FolderId = m.FolderId
                WHERE f.Path = @folder AND m.FileName = @name;
                """;
            findCmd.Parameters.AddWithValue("@folder", folder);
            findCmd.Parameters.AddWithValue("@name", name);
            var obj = await findCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (obj is not null)
            {
                var id = Convert.ToInt32(obj);
                await using var delFts = conn.CreateCommand();
                delFts.Transaction = tx;
                delFts.CommandText = "DELETE FROM MediaSearchFts WHERE rowid = @id;";
                delFts.Parameters.AddWithValue("@id", id);
                await delFts.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                await using var delItem = conn.CreateCommand();
                delItem.Transaction = tx;
                delItem.CommandText = "DELETE FROM MediaItems WHERE MediaId = @id;";
                delItem.Parameters.AddWithValue("@id", id);
                await delItem.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task DeleteMediaByIdsAsync(IReadOnlyList<int> mediaIds, CancellationToken ct = default)
    {
        if (mediaIds.Count == 0) return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using var delFts = conn.CreateCommand();
            delFts.Transaction = tx;
            delFts.CommandText = "DELETE FROM MediaSearchFts WHERE rowid = @id;";
            var pFtsId = delFts.Parameters.Add("@id", SqliteType.Integer);
            delFts.Prepare();

            await using var delItem = conn.CreateCommand();
            delItem.Transaction = tx;
            delItem.CommandText = "DELETE FROM MediaItems WHERE MediaId = @id;";
            var pItemId = delItem.Parameters.Add("@id", SqliteType.Integer);
            delItem.Prepare();

            foreach (var id in mediaIds.Distinct())
            {
                pFtsId.Value = id;
                await delFts.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                pItemId.Value = id;
                await delItem.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<int> PruneMissingFilesInFolderAsync(int folderId, IReadOnlySet<string> existingFileNames, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            var toDelete = new List<int>();
            await using (var selectCmd = conn.CreateCommand())
            {
                selectCmd.Transaction = tx;
                selectCmd.CommandText = "SELECT MediaId, FileName FROM MediaItems WHERE FolderId = @folderId;";
                selectCmd.Parameters.AddWithValue("@folderId", folderId);
                await using var reader = await selectCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var name = reader.GetString(1);
                    if (!existingFileNames.Contains(name))
                    {
                        toDelete.Add(reader.GetInt32(0));
                    }
                }
            }

            if (toDelete.Count > 0)
            {
                await using var delFts = conn.CreateCommand();
                delFts.Transaction = tx;
                delFts.CommandText = "DELETE FROM MediaSearchFts WHERE rowid = @id;";
                var pFtsId = delFts.Parameters.Add("@id", SqliteType.Integer);
                delFts.Prepare();

                await using var delItem = conn.CreateCommand();
                delItem.Transaction = tx;
                delItem.CommandText = "DELETE FROM MediaItems WHERE MediaId = @id;";
                var pItemId = delItem.Parameters.Add("@id", SqliteType.Integer);
                delItem.Prepare();

                foreach (var id in toDelete)
                {
                    pFtsId.Value = id;
                    await delFts.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    pItemId.Value = id;
                    await delItem.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return toDelete.Count;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<MediaIndexSlot[]> QueryIndexSlotsAsync(MediaQuery query, CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();

        var sb = new StringBuilder("""
            SELECT m.MediaId, m.FolderId, m.DateTakenUtcTicks, m.FileModifiedUtcTicks,
                   m.DurationMs, m.Width, m.Height, m.MediaType, m.Rating, m.Flag,
                   m.HasHoverSprite, m.HasEdits
            FROM MediaItems m
            """);
        sb.AppendLine();

        AppendFilterClausesAndOrderBy(sb, cmd, query, extraJoinClause: null, alreadyJoinedFolders: false);
        cmd.CommandText = sb.ToString();

        var results = new List<MediaIndexSlot>(1024);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            results.Add(ReadSlotFromReader(reader));
        }

        return [.. results];
    }

    public async Task<IReadOnlyList<MediaGroupBucket>> QueryGroupedSlotsAsync(
        MediaQuery query,
        MediaGroupBy groupBy,
        SortDirection groupDirection,
        CancellationToken ct = default)
    {
        if (groupBy == MediaGroupBy.None)
        {
            return [];
        }

        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();

        // Fast path: groupings that only require columns already present in MediaIndexSlot
        if (groupBy is MediaGroupBy.Auto or MediaGroupBy.DateTaken or MediaGroupBy.MonthTaken
            or MediaGroupBy.YearTaken or MediaGroupBy.TimeTaken or MediaGroupBy.Orientation
            or MediaGroupBy.MediaType or MediaGroupBy.Rating or MediaGroupBy.Flag)
        {
            var slots = await QueryIndexSlotsAsync(query, ct).ConfigureAwait(false);
            if (slots.Length == 0) return [];

            var effectiveGroupBy = groupBy;
            if (groupBy == MediaGroupBy.Auto)
            {
                // Match Windows Photo Gallery "Auto": Month taken across multi-month views, Date taken for single-month / small views
                var distinctMonths = new HashSet<int>();
                for (var i = 0; i < slots.Length && distinctMonths.Count < 2; i++)
                {
                    var dt = slots[i].DateTakenUtc.ToLocalTime();
                    distinctMonths.Add(dt.Year * 100 + dt.Month);
                }
                effectiveGroupBy = distinctMonths.Count > 1 && slots.Length > 30
                    ? MediaGroupBy.MonthTaken
                    : MediaGroupBy.DateTaken;
            }

            return GroupSlotsInMemory(slots, effectiveGroupBy, groupDirection);
        }

        // Extended single-pass SQLite queries for FileSize, ImageSize, FileType, Folder, Geotag, Camera, Tag, People
        var sb = new StringBuilder();
        var alreadyJoinedFolders = false;
        string? extraJoin = null;

        switch (groupBy)
        {
            case MediaGroupBy.FileSize:
                sb.AppendLine("""
                    SELECT m.MediaId, m.FolderId, m.DateTakenUtcTicks, m.FileModifiedUtcTicks,
                           m.DurationMs, m.Width, m.Height, m.MediaType, m.Rating, m.Flag,
                           m.HasHoverSprite, m.HasEdits, m.FileSize
                    FROM MediaItems m
                    """);
                break;
            case MediaGroupBy.ImageSize:
                sb.AppendLine("""
                    SELECT m.MediaId, m.FolderId, m.DateTakenUtcTicks, m.FileModifiedUtcTicks,
                           m.DurationMs, m.Width, m.Height, m.MediaType, m.Rating, m.Flag,
                           m.HasHoverSprite, m.HasEdits
                    FROM MediaItems m
                    """);
                break;
            case MediaGroupBy.FileType:
                sb.AppendLine("""
                    SELECT m.MediaId, m.FolderId, m.DateTakenUtcTicks, m.FileModifiedUtcTicks,
                           m.DurationMs, m.Width, m.Height, m.MediaType, m.Rating, m.Flag,
                           m.HasHoverSprite, m.HasEdits, m.Extension
                    FROM MediaItems m
                    """);
                break;
            case MediaGroupBy.Folder:
                alreadyJoinedFolders = true;
                sb.AppendLine("""
                    SELECT m.MediaId, m.FolderId, m.DateTakenUtcTicks, m.FileModifiedUtcTicks,
                           m.DurationMs, m.Width, m.Height, m.MediaType, m.Rating, m.Flag,
                           m.HasHoverSprite, m.HasEdits, f.Path
                    FROM MediaItems m
                    JOIN Folders f ON f.FolderId = m.FolderId
                    """);
                break;
            case MediaGroupBy.Geotag:
                sb.AppendLine("""
                    SELECT m.MediaId, m.FolderId, m.DateTakenUtcTicks, m.FileModifiedUtcTicks,
                           m.DurationMs, m.Width, m.Height, m.MediaType, m.Rating, m.Flag,
                           m.HasHoverSprite, m.HasEdits, m.LocationName, m.Latitude
                    FROM MediaItems m
                    """);
                break;
            case MediaGroupBy.Camera:
                sb.AppendLine("""
                    SELECT m.MediaId, m.FolderId, m.DateTakenUtcTicks, m.FileModifiedUtcTicks,
                           m.DurationMs, m.Width, m.Height, m.MediaType, m.Rating, m.Flag,
                           m.HasHoverSprite, m.HasEdits, m.CameraMakeModel
                    FROM MediaItems m
                    """);
                break;
            case MediaGroupBy.Tag:
                extraJoin = "LEFT JOIN MediaTags gmt ON gmt.MediaId = m.MediaId LEFT JOIN Tags gt ON gt.TagId = gmt.TagId";
                sb.AppendLine("""
                    SELECT m.MediaId, m.FolderId, m.DateTakenUtcTicks, m.FileModifiedUtcTicks,
                           m.DurationMs, m.Width, m.Height, m.MediaType, m.Rating, m.Flag,
                           m.HasHoverSprite, m.HasEdits, gt.Name
                    FROM MediaItems m
                    """);
                break;
            case MediaGroupBy.People:
                extraJoin = "LEFT JOIN (SELECT mtp.MediaId, tp.Name FROM MediaTags mtp JOIN Tags tp ON tp.TagId = mtp.TagId WHERE tp.Name LIKE 'People/%') gt ON gt.MediaId = m.MediaId";
                sb.AppendLine("""
                    SELECT m.MediaId, m.FolderId, m.DateTakenUtcTicks, m.FileModifiedUtcTicks,
                           m.DurationMs, m.Width, m.Height, m.MediaType, m.Rating, m.Flag,
                           m.HasHoverSprite, m.HasEdits, gt.Name
                    FROM MediaItems m
                    """);
                break;
        }

        AppendFilterClausesAndOrderBy(sb, cmd, query, extraJoin, alreadyJoinedFolders);
        cmd.CommandText = sb.ToString();

        var buckets = new Dictionary<string, (string Title, string? Subtitle, string SortKey, List<MediaIndexSlot> Items)>(StringComparer.OrdinalIgnoreCase);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var slot = ReadSlotFromReader(reader);
            string key;
            string title;
            string? subtitle = null;
            string sortKey;

            switch (groupBy)
            {
                case MediaGroupBy.FileSize:
                {
                    var bytes = reader.GetInt64(12);
                    (key, title, sortKey) = bytes switch
                    {
                        >= 25L * 1024 * 1024 => ("huge", "Huge (> 25 MB)", "5"),
                        >= 5L * 1024 * 1024 => ("large", "Large (5 – 25 MB)", "4"),
                        >= 1L * 1024 * 1024 => ("medium", "Medium (1 – 5 MB)", "3"),
                        >= 100L * 1024 => ("small", "Small (100 KB – 1 MB)", "2"),
                        _ => ("tiny", "Tiny (< 100 KB)", "1")
                    };
                    break;
                }
                case MediaGroupBy.ImageSize:
                {
                    var w = reader.GetInt32(5);
                    var h = reader.GetInt32(6);
                    var mp = (long)w * h / 1_000_000.0;
                    (key, title, sortKey) = (w <= 0 || h <= 0)
                        ? ("unknown", "Unknown Size", "0")
                        : mp switch
                        {
                            >= 20.0 => ("vlarge", "Very Large (> 20 MP)", "4"),
                            >= 8.0 => ("large", "Large (8 – 20 MP)", "3"),
                            >= 2.0 => ("medium", "Medium (2 – 8 MP)", "2"),
                            _ => ("small", "Small (< 2 MP)", "1")
                        };
                    break;
                }
                case MediaGroupBy.FileType:
                {
                    var ext = reader.IsDBNull(12) ? string.Empty : reader.GetString(12).Trim().TrimStart('.').ToUpperInvariant();
                    if (string.IsNullOrEmpty(ext)) ext = "OTHER";
                    key = ext;
                    title = $".{ext} Files";
                    sortKey = ext;
                    break;
                }
                case MediaGroupBy.Folder:
                {
                    var path = reader.GetString(12);
                    var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (string.IsNullOrEmpty(name)) name = path;
                    key = path;
                    title = name;
                    subtitle = path;
                    sortKey = name;
                    break;
                }
                case MediaGroupBy.Geotag:
                {
                    var loc = reader.IsDBNull(12) ? string.Empty : reader.GetString(12).Trim();
                    var hasLat = !reader.IsDBNull(13);
                    if (!string.IsNullOrEmpty(loc))
                    {
                        key = loc;
                        title = loc;
                        sortKey = "2_" + loc;
                    }
                    else if (hasLat)
                    {
                        key = "__geo_coords";
                        title = "Geotagged (Coordinates)";
                        sortKey = "1_coords";
                    }
                    else
                    {
                        key = "__no_geo";
                        title = "No Geotag";
                        sortKey = "0_none";
                    }
                    break;
                }
                case MediaGroupBy.Camera:
                {
                    var cam = reader.IsDBNull(12) ? string.Empty : reader.GetString(12).Trim();
                    if (string.IsNullOrEmpty(cam))
                    {
                        key = "__no_cam";
                        title = "Unknown Camera";
                        sortKey = "0_none";
                    }
                    else
                    {
                        key = cam;
                        title = cam;
                        sortKey = "1_" + cam;
                    }
                    break;
                }
                case MediaGroupBy.Tag:
                {
                    var tag = reader.IsDBNull(12) ? string.Empty : reader.GetString(12).Trim();
                    if (string.IsNullOrEmpty(tag))
                    {
                        key = "__untagged";
                        title = "Untagged";
                        sortKey = "0_untagged";
                    }
                    else
                    {
                        key = tag;
                        title = tag;
                        sortKey = "1_" + tag;
                    }
                    break;
                }
                case MediaGroupBy.People:
                {
                    var tag = reader.IsDBNull(12) ? string.Empty : reader.GetString(12).Trim();
                    if (string.IsNullOrEmpty(tag))
                    {
                        key = "__no_people";
                        title = "No People Tagged";
                        sortKey = "0_none";
                    }
                    else
                    {
                        var personName = tag.StartsWith("People/", StringComparison.OrdinalIgnoreCase)
                            ? tag["People/".Length..]
                            : tag;
                        key = tag;
                        title = personName;
                        sortKey = "1_" + personName;
                    }
                    break;
                }
                default:
                    continue;
            }

            if (!buckets.TryGetValue(key, out var bucket))
            {
                bucket = (title, subtitle, sortKey, new List<MediaIndexSlot>(32));
                buckets[key] = bucket;
            }
            bucket.Items.Add(slot);
        }

        // For text-based groupings (Folder, Tag, People, Camera, FileType, Geotag), keep empty/unknown last in Ascending and natural A-Z / Z-A order
        var ordered = groupDirection == SortDirection.Ascending
            ? buckets.OrderBy(kv => kv.Value.SortKey, StringComparer.OrdinalIgnoreCase)
            : buckets.OrderByDescending(kv => kv.Value.SortKey, StringComparer.OrdinalIgnoreCase);

        return ordered
            .Select(kv => new MediaGroupBucket
            {
                Key = kv.Key,
                Title = kv.Value.Title,
                Subtitle = kv.Value.Subtitle,
                Slots = [.. kv.Value.Items],
                IsExpanded = true
            })
            .ToArray();
    }

    private static IReadOnlyList<MediaGroupBucket> GroupSlotsInMemory(
        MediaIndexSlot[] slots,
        MediaGroupBy groupBy,
        SortDirection groupDirection)
    {
        var buckets = new Dictionary<string, (string Title, string SortKey, List<MediaIndexSlot> Items)>(StringComparer.Ordinal);

        foreach (var slot in slots)
        {
            string key;
            string title;
            string sortKey;

            switch (groupBy)
            {
                case MediaGroupBy.MonthTaken:
                {
                    if (slot.DateTakenUtcTicks <= 0)
                    {
                        key = "0000-00";
                        title = "Unknown Date";
                        sortKey = "0000-00";
                    }
                    else
                    {
                        var local = slot.DateTakenUtc.ToLocalTime();
                        key = $"{local.Year:D4}-{local.Month:D2}";
                        title = local.ToString("MMMM yyyy", CultureInfo.CurrentCulture);
                        sortKey = key;
                    }
                    break;
                }
                case MediaGroupBy.DateTaken:
                {
                    if (slot.DateTakenUtcTicks <= 0)
                    {
                        key = "0000-00-00";
                        title = "Unknown Date";
                        sortKey = "0000-00-00";
                    }
                    else
                    {
                        var local = slot.DateTakenUtc.ToLocalTime();
                        key = $"{local.Year:D4}-{local.Month:D2}-{local.Day:D2}";
                        title = local.ToString("MMMM d, yyyy", CultureInfo.CurrentCulture);
                        sortKey = key;
                    }
                    break;
                }
                case MediaGroupBy.YearTaken:
                {
                    if (slot.DateTakenUtcTicks <= 0)
                    {
                        key = "0000";
                        title = "Unknown Year";
                        sortKey = "0000";
                    }
                    else
                    {
                        var yr = slot.DateTakenUtc.ToLocalTime().Year;
                        key = yr.ToString("D4", CultureInfo.InvariantCulture);
                        title = yr.ToString(CultureInfo.InvariantCulture);
                        sortKey = key;
                    }
                    break;
                }
                case MediaGroupBy.TimeTaken:
                {
                    var hr = slot.DateTakenUtcTicks > 0 ? slot.DateTakenUtc.ToLocalTime().Hour : -1;
                    (key, title, sortKey) = hr switch
                    {
                        >= 6 and < 12 => ("morning", "Morning (6 AM – 12 PM)", "4"),
                        >= 12 and < 17 => ("afternoon", "Afternoon (12 PM – 5 PM)", "3"),
                        >= 17 and < 21 => ("evening", "Evening (5 PM – 9 PM)", "2"),
                        >= 0 => ("night", "Night (9 PM – 6 AM)", "1"),
                        _ => ("unknown", "Unknown Time", "0")
                    };
                    break;
                }
                case MediaGroupBy.Orientation:
                {
                    var ar = slot.AspectRatio;
                    (key, title, sortKey) = ar > 1.05f
                        ? ("landscape", "Landscape", "3")
                        : ar < 0.95f
                            ? ("portrait", "Portrait", "2")
                            : ("square", "Square", "1");
                    break;
                }
                case MediaGroupBy.MediaType:
                {
                    (key, title, sortKey) = slot.MediaType switch
                    {
                        MediaType.Photo => ("photo", "Photos", "4"),
                        MediaType.Video => ("video", "Videos", "3"),
                        MediaType.RawPhoto => ("raw", "RAW Photos", "2"),
                        MediaType.AnimatedImage => ("anim", "Animated Images", "1"),
                        _ => ("other", "Other", "0")
                    };
                    break;
                }
                case MediaGroupBy.Rating:
                {
                    (key, title, sortKey) = slot.Rating switch
                    {
                        5 => ("5", "★★★★★ (5 Stars)", "5"),
                        4 => ("4", "★★★★ (4 Stars)", "4"),
                        3 => ("3", "★★★ (3 Stars)", "3"),
                        2 => ("2", "★★ (2 Stars)", "2"),
                        1 => ("1", "★ (1 Star)", "1"),
                        _ => ("0", "Unrated", "0")
                    };
                    break;
                }
                case MediaGroupBy.Flag:
                {
                    (key, title, sortKey) = slot.Flag switch
                    {
                        MediaFlag.Pick => ("pick", "Picked", "2"),
                        MediaFlag.None => ("none", "Unflagged", "1"),
                        MediaFlag.Reject => ("reject", "Rejected", "0"),
                        _ => ("none", "Unflagged", "1")
                    };
                    break;
                }
                default:
                    key = "all";
                    title = "All Media";
                    sortKey = "0";
                    break;
            }

            if (!buckets.TryGetValue(key, out var bucket))
            {
                bucket = (title, sortKey, new List<MediaIndexSlot>(64));
                buckets[key] = bucket;
            }
            bucket.Items.Add(slot);
        }

        var ordered = groupDirection == SortDirection.Ascending
            ? buckets.OrderBy(kv => kv.Value.SortKey, StringComparer.Ordinal)
            : buckets.OrderByDescending(kv => kv.Value.SortKey, StringComparer.Ordinal);

        return ordered
            .Select(kv => new MediaGroupBucket
            {
                Key = kv.Key,
                Title = kv.Value.Title,
                Slots = [.. kv.Value.Items],
                IsExpanded = true
            })
            .ToArray();
    }

    private static MediaIndexSlot ReadSlotFromReader(SqliteDataReader reader)
    {
        var dateTaken = reader.GetInt64(2);
        if (dateTaken <= 0) dateTaken = reader.GetInt64(3);
        var w = reader.GetInt32(5);
        var h = reader.GetInt32(6);

        return new MediaIndexSlot(
            MediaId: reader.GetInt32(0),
            FolderId: reader.GetInt32(1),
            DateTakenUtcTicks: dateTaken,
            DurationMs: reader.GetInt32(4),
            AspectRatioThousandths: MediaIndexSlot.EncodeAspectRatio(w, h),
            MediaType: (MediaType)reader.GetInt32(7),
            Rating: (byte)reader.GetInt32(8),
            Flag: (MediaFlag)reader.GetInt32(9),
            HasHoverSprite: reader.GetInt32(10) != 0,
            HasEdits: reader.GetInt32(11) != 0);
    }

    private static void AppendFilterClausesAndOrderBy(
        StringBuilder sb,
        SqliteCommand cmd,
        MediaQuery query,
        string? extraJoinClause,
        bool alreadyJoinedFolders)
    {
        var where = new List<string>();

        if (!string.IsNullOrWhiteSpace(extraJoinClause))
        {
            sb.AppendLine(extraJoinClause);
        }

        if (!string.IsNullOrWhiteSpace(query.SearchText))
        {
            var ftsExpr = BuildFtsMatchQuery(query.SearchText);
            if (!string.IsNullOrEmpty(ftsExpr))
            {
                sb.AppendLine("JOIN MediaSearchFts fts ON fts.rowid = m.MediaId");
                where.Add("MediaSearchFts MATCH @fts");
                cmd.Parameters.AddWithValue("@fts", ftsExpr);
            }
        }

        if (query.FolderId.HasValue)
        {
            if (query.IncludeSubfolders)
            {
                if (!alreadyJoinedFolders)
                {
                    sb.AppendLine("JOIN Folders f ON f.FolderId = m.FolderId");
                }
                where.Add("(m.FolderId = @folderId OR f.Path LIKE (SELECT Path || '\\%' FROM Folders WHERE FolderId = @folderId))");
            }
            else
            {
                where.Add("m.FolderId = @folderId");
            }
            cmd.Parameters.AddWithValue("@folderId", query.FolderId.Value);
        }

        if (query.MediaTypeFilter.HasValue)
        {
            where.Add("m.MediaType = @mediaType");
            cmd.Parameters.AddWithValue("@mediaType", (int)query.MediaTypeFilter.Value);
        }

        if (query.OnlyUnrated)
        {
            where.Add("m.Rating = 0");
        }
        else if (query.MinRating.HasValue)
        {
            where.Add("m.Rating >= @minRating");
            cmd.Parameters.AddWithValue("@minRating", query.MinRating.Value);
        }

        if (query.FlagFilter.HasValue)
        {
            where.Add("m.Flag = @flag");
            cmd.Parameters.AddWithValue("@flag", (int)query.FlagFilter.Value);
        }

        if (query.DateFromUtcTicks.HasValue)
        {
            where.Add("COALESCE(NULLIF(m.DateTakenUtcTicks, 0), m.FileModifiedUtcTicks) >= @dateFrom");
            cmd.Parameters.AddWithValue("@dateFrom", query.DateFromUtcTicks.Value);
        }

        if (query.DateToUtcTicks.HasValue)
        {
            where.Add("COALESCE(NULLIF(m.DateTakenUtcTicks, 0), m.FileModifiedUtcTicks) <= @dateTo");
            cmd.Parameters.AddWithValue("@dateTo", query.DateToUtcTicks.Value);
        }

        // Collect all required tags (legacy single TagFilter + Phase 2 multi-tag RequiredTags)
        var requiredTags = new List<string>();
        if (!string.IsNullOrWhiteSpace(query.TagFilter))
        {
            requiredTags.Add(NormalizeTagPath(query.TagFilter));
        }
        if (query.RequiredTags is { Count: > 0 })
        {
            foreach (var rt in query.RequiredTags)
            {
                var norm = NormalizeTagPath(rt);
                if (norm.Length > 0 && !requiredTags.Contains(norm, StringComparer.OrdinalIgnoreCase))
                {
                    requiredTags.Add(norm);
                }
            }
        }

        if (requiredTags.Count > 0)
        {
            if (query.TagLogic == TagFilterLogic.Or)
            {
                var orClauses = new List<string>(requiredTags.Count);
                for (var i = 0; i < requiredTags.Count; i++)
                {
                    var pExact = $"@reqTag{i}";
                    var pPrefix = $"@reqTagPre{i}";
                    orClauses.Add($"(t.Name = {pExact} OR t.Name LIKE {pPrefix})");
                    cmd.Parameters.AddWithValue(pExact, requiredTags[i]);
                    cmd.Parameters.AddWithValue(pPrefix, requiredTags[i] + "/%");
                }
                where.Add($"EXISTS (SELECT 1 FROM MediaTags mt JOIN Tags t ON t.TagId = mt.TagId WHERE mt.MediaId = m.MediaId AND ({string.Join(" OR ", orClauses)}))");
            }
            else
            {
                for (var i = 0; i < requiredTags.Count; i++)
                {
                    var pExact = $"@reqTag{i}";
                    var pPrefix = $"@reqTagPre{i}";
                    where.Add($"EXISTS (SELECT 1 FROM MediaTags mt JOIN Tags t ON t.TagId = mt.TagId WHERE mt.MediaId = m.MediaId AND (t.Name = {pExact} OR t.Name LIKE {pPrefix}))");
                    cmd.Parameters.AddWithValue(pExact, requiredTags[i]);
                    cmd.Parameters.AddWithValue(pPrefix, requiredTags[i] + "/%");
                }
            }
        }

        if (query.ExcludedTags is { Count: > 0 })
        {
            for (var i = 0; i < query.ExcludedTags.Count; i++)
            {
                var norm = NormalizeTagPath(query.ExcludedTags[i]);
                if (norm.Length == 0) continue;
                var pExact = $"@excTag{i}";
                var pPrefix = $"@excTagPre{i}";
                where.Add($"NOT EXISTS (SELECT 1 FROM MediaTags mt JOIN Tags t ON t.TagId = mt.TagId WHERE mt.MediaId = m.MediaId AND (t.Name = {pExact} OR t.Name LIKE {pPrefix}))");
                cmd.Parameters.AddWithValue(pExact, norm);
                cmd.Parameters.AddWithValue(pPrefix, norm + "/%");
            }
        }

        if (where.Count > 0)
        {
            sb.Append("WHERE ").AppendLine(string.Join(" AND ", where));
        }

        var dir = query.SortDirection == SortDirection.Ascending ? "ASC" : "DESC";
        var orderCol = query.SortField switch
        {
            MediaSortField.DateModified => "m.FileModifiedUtcTicks",
            MediaSortField.FileName => "m.FileName",
            MediaSortField.FileSize => "m.FileSize",
            MediaSortField.Rating => "m.Rating",
            MediaSortField.Dimensions => "(m.Width * m.Height)",
            _ => "m.DateTakenUtcTicks"
        };
        sb.Append($"ORDER BY {orderCol} {dir}, m.MediaId {dir};");
    }

    public async Task<MediaItem?> GetMediaByIdAsync(int mediaId, CancellationToken ct = default)
    {
        var map = await GetMediaBatchByIdsAsync([mediaId], ct).ConfigureAwait(false);
        return map.GetValueOrDefault(mediaId);
    }

    public async Task<IReadOnlyDictionary<int, MediaItem>> GetMediaBatchByIdsAsync(IReadOnlyList<int> mediaIds, CancellationToken ct = default)
    {
        var dict = new Dictionary<int, MediaItem>(mediaIds.Count);
        if (mediaIds.Count == 0) return dict;

        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        var idList = string.Join(',', mediaIds.Distinct());

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT m.MediaId, m.FolderId, f.Path, m.FileName, m.Extension, m.MediaType,
                       m.FileSize, m.FileModifiedUtcTicks, m.DateTakenUtcTicks,
                       m.Width, m.Height, m.Orientation, m.DurationMs,
                       m.Rating, m.Flag, m.Caption, m.Latitude, m.Longitude, m.LocationName,
                       m.CameraMakeModel, m.LensModel, m.ExposureSummary,
                       m.VideoCodec, m.AudioCodec, m.FrameRate, m.BitrateKbps,
                       m.NtfsFileId, m.PerceptualHash, m.MetadataExtracted,
                       m.HasHoverSprite, m.HasEdits, m.MetadataDirty
                FROM MediaItems m
                JOIN Folders f ON f.FolderId = m.FolderId
                WHERE m.MediaId IN ({idList});
                """;

            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var item = new MediaItem
                {
                    MediaId = r.GetInt32(0),
                    FolderId = r.GetInt32(1),
                    FolderPath = r.GetString(2),
                    FileName = r.GetString(3),
                    Extension = r.GetString(4),
                    MediaType = (MediaType)r.GetInt32(5),
                    FileSize = r.GetInt64(6),
                    FileModifiedUtcTicks = r.GetInt64(7),
                    DateTakenUtcTicks = r.GetInt64(8),
                    Width = r.GetInt32(9),
                    Height = r.GetInt32(10),
                    Orientation = (ushort)r.GetInt32(11),
                    DurationMs = r.GetInt32(12),
                    Rating = (byte)r.GetInt32(13),
                    Flag = (MediaFlag)r.GetInt32(14),
                    Caption = r.GetString(15),
                    Latitude = r.IsDBNull(16) ? null : r.GetDouble(16),
                    Longitude = r.IsDBNull(17) ? null : r.GetDouble(17),
                    LocationName = r.GetString(18),
                    CameraMakeModel = r.GetString(19),
                    LensModel = r.GetString(20),
                    ExposureSummary = r.GetString(21),
                    VideoCodec = r.GetString(22),
                    AudioCodec = r.GetString(23),
                    FrameRate = r.GetDouble(24),
                    BitrateKbps = r.GetInt32(25),
                    NtfsFileId = r.GetInt64(26),
                    PerceptualHash = r.GetInt64(27),
                    MetadataExtracted = r.GetInt32(28) != 0,
                    HasHoverSprite = r.GetInt32(29) != 0,
                    HasEdits = r.GetInt32(30) != 0,
                    MetadataDirty = r.GetInt32(31) != 0
                };
                dict[item.MediaId] = item;
            }
        }

        // Load tags for this batch
        var tagsByMedia = new Dictionary<int, List<string>>();
        await using (var tagCmd = conn.CreateCommand())
        {
            tagCmd.CommandText = $"""
                SELECT mt.MediaId, t.Name
                FROM MediaTags mt
                JOIN Tags t ON t.TagId = mt.TagId
                WHERE mt.MediaId IN ({idList})
                ORDER BY t.Name ASC;
                """;
            await using var r = await tagCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = r.GetInt32(0);
                if (!tagsByMedia.TryGetValue(id, out var list))
                {
                    list = [];
                    tagsByMedia[id] = list;
                }
                list.Add(r.GetString(1));
            }
        }

        foreach (var (id, tags) in tagsByMedia)
        {
            if (dict.TryGetValue(id, out var item))
            {
                item.Tags = tags;
            }
        }

        return dict;
    }

    public async Task<LibraryStats> GetLibraryStatsAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                COUNT(*),
                COALESCE(SUM(CASE WHEN MediaType IN (0, 3) THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN MediaType = 1 THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN MediaType = 2 THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN Flag = 1 THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN Rating >= 4 THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(FileSize), 0)
            FROM MediaItems;
            """;

        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            return new LibraryStats(
                r.GetInt32(0),
                r.GetInt32(1),
                r.GetInt32(2),
                r.GetInt32(3),
                r.GetInt32(4),
                r.GetInt32(5),
                r.GetInt64(6));
        }

        return new LibraryStats(0, 0, 0, 0, 0, 0, 0);
    }

    public async Task SetRatingAsync(IReadOnlyList<int> mediaIds, byte rating, CancellationToken ct = default)
    {
        if (mediaIds.Count == 0) return;
        rating = Math.Min((byte)5, rating);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            var idList = string.Join(',', mediaIds.Distinct());
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"UPDATE MediaItems SET Rating = @r, MetadataDirty = 1 WHERE MediaId IN ({idList});";
            cmd.Parameters.AddWithValue("@r", rating);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task SetFlagAsync(IReadOnlyList<int> mediaIds, MediaFlag flag, CancellationToken ct = default)
    {
        if (mediaIds.Count == 0) return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            var idList = string.Join(',', mediaIds.Distinct());
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"UPDATE MediaItems SET Flag = @f WHERE MediaId IN ({idList});";
            cmd.Parameters.AddWithValue("@f", (int)flag);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task SetCaptionAsync(int mediaId, string caption, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE MediaItems SET Caption = @cap, MetadataDirty = 1 WHERE MediaId = @id;";
            cmd.Parameters.AddWithValue("@cap", caption.Trim());
            cmd.Parameters.AddWithValue("@id", mediaId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            await RefreshFtsRowInternalAsync(conn, tx, mediaId, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task SetLocationAsync(IReadOnlyList<int> mediaIds, string locationName, double? latitude, double? longitude, CancellationToken ct = default)
    {
        if (mediaIds.Count == 0) return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            foreach (var id in mediaIds.Distinct())
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE MediaItems
                    SET LocationName = @loc,
                        Latitude = @lat,
                        Longitude = @lon,
                        MetadataDirty = 1
                    WHERE MediaId = @id;
                    """;
                cmd.Parameters.AddWithValue("@loc", locationName.Trim());
                cmd.Parameters.AddWithValue("@lat", latitude.HasValue ? (object)latitude.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("@lon", longitude.HasValue ? (object)longitude.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("@id", id);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                await RefreshFtsRowInternalAsync(conn, tx, id, ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task AdjustDateTakenAsync(IReadOnlyList<int> mediaIds, TimeSpan? offset, DateTimeOffset? fixedDateUtc, CancellationToken ct = default)
    {
        if (mediaIds.Count == 0 || (offset is null && fixedDateUtc is null)) return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            var idList = string.Join(',', mediaIds.Distinct());
            await using var cmd = conn.CreateCommand();
            if (fixedDateUtc.HasValue)
            {
                cmd.CommandText = $"UPDATE MediaItems SET DateTakenUtcTicks = @fixed, MetadataDirty = 1 WHERE MediaId IN ({idList});";
                cmd.Parameters.AddWithValue("@fixed", fixedDateUtc.Value.UtcTicks);
            }
            else
            {
                cmd.CommandText = $"""
                    UPDATE MediaItems
                    SET DateTakenUtcTicks = COALESCE(NULLIF(DateTakenUtcTicks, 0), FileModifiedUtcTicks) + @delta,
                        MetadataDirty = 1
                    WHERE MediaId IN ({idList});
                    """;
                cmd.Parameters.AddWithValue("@delta", offset!.Value.Ticks);
            }
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task AddTagAsync(IReadOnlyList<int> mediaIds, string tagName, CancellationToken ct = default)
    {
        var normalized = NormalizeTagPath(tagName);
        if (mediaIds.Count == 0 || normalized.Length == 0) return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            foreach (var id in mediaIds.Distinct())
            {
                await AttachTagInternalAsync(conn, tx, id, normalized, ct).ConfigureAwait(false);
                await using var dirty = conn.CreateCommand();
                dirty.Transaction = tx;
                dirty.CommandText = "UPDATE MediaItems SET MetadataDirty = 1 WHERE MediaId = @id;";
                dirty.Parameters.AddWithValue("@id", id);
                await dirty.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                await RefreshFtsRowInternalAsync(conn, tx, id, ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task RemoveTagAsync(IReadOnlyList<int> mediaIds, string tagName, CancellationToken ct = default)
    {
        var normalized = NormalizeTagPath(tagName);
        if (mediaIds.Count == 0 || normalized.Length == 0) return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            foreach (var id in mediaIds.Distinct())
            {
                await using var del = conn.CreateCommand();
                del.Transaction = tx;
                del.CommandText = """
                    DELETE FROM MediaTags
                    WHERE MediaId = @id AND TagId = (SELECT TagId FROM Tags WHERE Name = @name);
                    UPDATE MediaItems SET MetadataDirty = 1 WHERE MediaId = @id;
                    """;
                del.Parameters.AddWithValue("@id", id);
                del.Parameters.AddWithValue("@name", normalized);
                await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                await RefreshFtsRowInternalAsync(conn, tx, id, ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<(string Name, int Count)>> GetAllTagsAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT t.Name, COUNT(mt.MediaId) AS Cnt
            FROM Tags t
            JOIN MediaTags mt ON mt.TagId = t.TagId
            GROUP BY t.TagId, t.Name
            ORDER BY Cnt DESC, t.Name ASC;
            """;

        var list = new List<(string, int)>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add((r.GetString(0), r.GetInt32(1)));
        }
        return list;
    }

    public async Task<IReadOnlyList<TagNode>> GetTagHierarchyAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT t.TagId, t.Name, t.ParentTagId,
                   (SELECT COUNT(DISTINCT mt.MediaId)
                    FROM MediaTags mt
                    JOIN Tags child ON child.TagId = mt.TagId
                    WHERE child.TagId = t.TagId OR child.Name LIKE t.Name || '/%') AS TotalCount
            FROM Tags t
            ORDER BY t.Name ASC;
            """;

        var nodes = new List<TagNode>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var count = r.GetInt32(3);
            if (count <= 0) continue;

            var fullPath = r.GetString(1);
            var segments = fullPath.Split('/');
            nodes.Add(new TagNode
            {
                TagId = r.GetInt32(0),
                FullPath = fullPath,
                Name = segments[^1],
                ParentTagId = r.IsDBNull(2) ? null : r.GetInt32(2),
                Depth = segments.Length - 1,
                ItemCount = count
            });
        }
        return nodes;
    }

    public async Task<IReadOnlyList<MediaItem>> GetDirtyMetadataItemsAsync(int limit, CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        var ids = new List<int>(limit);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT MediaId FROM MediaItems WHERE MetadataDirty = 1 LIMIT @limit;";
            cmd.Parameters.AddWithValue("@limit", limit);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                ids.Add(r.GetInt32(0));
            }
        }

        if (ids.Count == 0) return [];
        var map = await GetMediaBatchByIdsAsync(ids, ct).ConfigureAwait(false);
        return ids.Where(map.ContainsKey).Select(id => map[id]).ToList();
    }

    public async Task<int> GetDirtyMetadataCountAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM MediaItems WHERE MetadataDirty = 1;";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
    }

    public async Task MarkMetadataSyncedAsync(int mediaId, long? updatedFileModifiedUtcTicks, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            if (updatedFileModifiedUtcTicks.HasValue)
            {
                cmd.CommandText = "UPDATE MediaItems SET MetadataDirty = 0, FileModifiedUtcTicks = @mod WHERE MediaId = @id;";
                cmd.Parameters.AddWithValue("@mod", updatedFileModifiedUtcTicks.Value);
            }
            else
            {
                cmd.CommandText = "UPDATE MediaItems SET MetadataDirty = 0 WHERE MediaId = @id;";
            }
            cmd.Parameters.AddWithValue("@id", mediaId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<bool> HasMatchingFileAsync(string fileName, long fileSize, CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM MediaItems WHERE FileName = @name AND FileSize = @size LIMIT 1;";
        cmd.Parameters.AddWithValue("@name", fileName);
        cmd.Parameters.AddWithValue("@size", fileSize);
        var obj = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return obj is not null;
    }

    public async Task UpsertCalendarEventsAsync(IReadOnlyList<CalendarEventItem> events, CancellationToken ct = default)
    {
        if (events.Count == 0) return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO CalendarEvents (EventUid, CalendarName, Summary, Location, StartUtcTicks, EndUtcTicks, IsAllDay)
                VALUES (@uid, @cal, @sum, @loc, @start, @end, @allDay)
                ON CONFLICT(EventUid) DO UPDATE SET
                    CalendarName = excluded.CalendarName,
                    Summary = excluded.Summary,
                    Location = excluded.Location,
                    StartUtcTicks = excluded.StartUtcTicks,
                    EndUtcTicks = excluded.EndUtcTicks,
                    IsAllDay = excluded.IsAllDay;
                """;

            var pUid = cmd.Parameters.Add("@uid", SqliteType.Text);
            var pCal = cmd.Parameters.Add("@cal", SqliteType.Text);
            var pSum = cmd.Parameters.Add("@sum", SqliteType.Text);
            var pLoc = cmd.Parameters.Add("@loc", SqliteType.Text);
            var pStart = cmd.Parameters.Add("@start", SqliteType.Integer);
            var pEnd = cmd.Parameters.Add("@end", SqliteType.Integer);
            var pAll = cmd.Parameters.Add("@allDay", SqliteType.Integer);
            cmd.Prepare();

            foreach (var ev in events)
            {
                pUid.Value = ev.EventUid;
                pCal.Value = ev.CalendarName;
                pSum.Value = ev.Summary;
                pLoc.Value = ev.Location;
                pStart.Value = ev.StartUtcTicks;
                pEnd.Value = ev.EndUtcTicks;
                pAll.Value = ev.IsAllDay ? 1 : 0;
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<CalendarEventItem>> QueryOverlappingCalendarEventsAsync(
        long startUtcTicks,
        long endUtcTicks,
        CancellationToken ct = default)
    {
        // Include a 45-minute cushion around the photo group window for arrival/departure shots
        var pad = TimeSpan.FromMinutes(45).Ticks;
        var qStart = Math.Max(0, startUtcTicks - pad);
        var qEnd = endUtcTicks + pad;

        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT EventUid, CalendarName, Summary, Location, StartUtcTicks, EndUtcTicks, IsAllDay
            FROM CalendarEvents
            WHERE StartUtcTicks <= @qEnd AND EndUtcTicks >= @qStart
            ORDER BY IsAllDay ASC, (EndUtcTicks - StartUtcTicks) ASC;
            """;
        cmd.Parameters.AddWithValue("@qStart", qStart);
        cmd.Parameters.AddWithValue("@qEnd", qEnd);

        var list = new List<CalendarEventItem>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new CalendarEventItem(
                r.GetString(0),
                r.GetString(1),
                r.GetString(2),
                r.GetString(3),
                r.GetInt64(4),
                r.GetInt64(5),
                r.GetInt32(6) != 0));
        }
        return list;
    }

    public async Task<int> GetCalendarEventCountAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM CalendarEvents;";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
    }

    public async Task<PhotoEditRecipe?> GetEditRecipeAsync(int mediaId, CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT RecipeJson FROM EditRecipes WHERE MediaId = @id;";
        cmd.Parameters.AddWithValue("@id", mediaId);
        var json = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        return PhotoEditRecipe.FromJson(json);
    }

    public async Task SaveEditRecipeAsync(int mediaId, PhotoEditRecipe? recipe, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            if (recipe is null || recipe.IsIdentity)
            {
                await using (var del = conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM EditRecipes WHERE MediaId = @id;";
                    del.Parameters.AddWithValue("@id", mediaId);
                    await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await using (var upd = conn.CreateCommand())
                {
                    upd.Transaction = tx;
                    upd.CommandText = "UPDATE MediaItems SET HasEdits = 0 WHERE MediaId = @id;";
                    upd.Parameters.AddWithValue("@id", mediaId);
                    await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }
            else
            {
                await using (var ups = conn.CreateCommand())
                {
                    ups.Transaction = tx;
                    ups.CommandText = """
                        INSERT INTO EditRecipes (MediaId, RecipeJson, UpdatedUtcTicks)
                        VALUES (@id, @json, @ts)
                        ON CONFLICT(MediaId) DO UPDATE SET
                            RecipeJson = excluded.RecipeJson,
                            UpdatedUtcTicks = excluded.UpdatedUtcTicks;
                        """;
                    ups.Parameters.AddWithValue("@id", mediaId);
                    ups.Parameters.AddWithValue("@json", recipe.ToJson());
                    ups.Parameters.AddWithValue("@ts", DateTime.UtcNow.Ticks);
                    await ups.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await using (var upd = conn.CreateCommand())
                {
                    upd.Transaction = tx;
                    upd.CommandText = "UPDATE MediaItems SET HasEdits = 1 WHERE MediaId = @id;";
                    upd.Parameters.AddWithValue("@id", mediaId);
                    await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<NearbyMediaSummary>> QueryNearbyTaggedMediaAsync(
        double latitude,
        double longitude,
        double radiusKm = 2.0,
        CancellationToken ct = default)
    {
        // Fast bounding-box prefilter in degrees (~111 km per degree of latitude)
        var latDelta = radiusKm / 111.0;
        var lonDelta = radiusKm / Math.Max(15.0, 111.0 * Math.Cos(latitude * Math.PI / 180.0));

        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT f.Name, m.LocationName,
                   COALESCE((SELECT GROUP_CONCAT(t.Name, '|') FROM MediaTags mt JOIN Tags t ON t.TagId = mt.TagId WHERE mt.MediaId = m.MediaId), ''),
                   COUNT(*) AS Cnt
            FROM MediaItems m
            JOIN Folders f ON f.FolderId = m.FolderId
            WHERE m.Latitude BETWEEN @minLat AND @maxLat
              AND m.Longitude BETWEEN @minLon AND @maxLon
            GROUP BY f.Name, m.LocationName
            ORDER BY Cnt DESC
            LIMIT 10;
            """;
        cmd.Parameters.AddWithValue("@minLat", latitude - latDelta);
        cmd.Parameters.AddWithValue("@maxLat", latitude + latDelta);
        cmd.Parameters.AddWithValue("@minLon", longitude - lonDelta);
        cmd.Parameters.AddWithValue("@maxLon", longitude + lonDelta);

        var list = new List<NearbyMediaSummary>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var tagRaw = r.GetString(2);
            var tags = string.IsNullOrEmpty(tagRaw)
                ? []
                : tagRaw.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            list.Add(new NearbyMediaSummary(r.GetString(0), r.GetString(1), tags, r.GetInt32(3)));
        }
        return list;
    }

    public async Task<IReadOnlyList<(string FolderName, IReadOnlyList<string> Tags)>> QueryHistoricalSameDayEventsAsync(
        int month,
        int day,
        int excludeYear,
        CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT f.Name, m.DateTakenUtcTicks,
                   COALESCE((SELECT GROUP_CONCAT(t.Name, '|') FROM MediaTags mt JOIN Tags t ON t.TagId = mt.TagId WHERE mt.MediaId = m.MediaId), '')
            FROM MediaItems m
            JOIN Folders f ON f.FolderId = m.FolderId
            WHERE m.DateTakenUtcTicks > 0
            ORDER BY m.DateTakenUtcTicks DESC
            LIMIT 4000;
            """;

        var matched = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var dt = new DateTimeOffset(r.GetInt64(1), TimeSpan.Zero).ToLocalTime();
            if (dt.Month == month && dt.Day == day && dt.Year != excludeYear)
            {
                var folder = r.GetString(0);
                if (!matched.TryGetValue(folder, out var tagSet))
                {
                    tagSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    matched[folder] = tagSet;
                }
                var tagRaw = r.GetString(2);
                if (!string.IsNullOrEmpty(tagRaw))
                {
                    foreach (var t in tagRaw.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        tagSet.Add(t);
                    }
                }
            }
        }

        return matched.Select(kv => (kv.Key, (IReadOnlyList<string>)kv.Value.ToArray())).ToList();
    }

    public async Task<IReadOnlyList<(string TagName, int CoOccurrenceCount)>> QueryCoOccurringTagsAsync(
        IReadOnlyList<string> seedTags,
        int limit = 8,
        CancellationToken ct = default)
    {
        if (seedTags.Count == 0) return [];

        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        var paramNames = new List<string>(seedTags.Count);
        for (var i = 0; i < seedTags.Count; i++)
        {
            var pn = $"@seed{i}";
            paramNames.Add(pn);
            cmd.Parameters.AddWithValue(pn, NormalizeTagPath(seedTags[i]));
        }

        var inClause = string.Join(',', paramNames);
        cmd.CommandText = $"""
            SELECT t2.Name, COUNT(*) AS Cnt
            FROM MediaTags mt1
            JOIN Tags t1 ON t1.TagId = mt1.TagId
            JOIN MediaTags mt2 ON mt2.MediaId = mt1.MediaId AND mt2.TagId != mt1.TagId
            JOIN Tags t2 ON t2.TagId = mt2.TagId
            WHERE t1.Name IN ({inClause})
              AND t2.Name NOT IN ({inClause})
            GROUP BY t2.TagId, t2.Name
            ORDER BY Cnt DESC
            LIMIT @limit;
            """;
        cmd.Parameters.AddWithValue("@limit", limit);

        var result = new List<(string, int)>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add((r.GetString(0), r.GetInt32(1)));
        }
        return result;
    }

    public async Task<IReadOnlyList<PersonEmbeddingRecord>> GetPeopleEmbeddingsAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);

        var peopleRows = new List<(int PersonId, string DisplayName, float[] Centroid, long? BirthUtcTicks)>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT PersonId, DisplayName, CentroidEmbedding, BirthUtcTicks FROM People ORDER BY DisplayName ASC;";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                if (r.IsDBNull(2)) continue;
                var blob = (byte[])r[2];
                if (blob.Length == 0 || blob.Length % sizeof(float) != 0) continue;
                var floats = new float[blob.Length / sizeof(float)];
                Buffer.BlockCopy(blob, 0, floats, 0, blob.Length);
                long? birthTicks = r.IsDBNull(3) ? null : r.GetInt64(3);
                peopleRows.Add((r.GetInt32(0), r.GetString(1), floats, birthTicks));
            }
        }

        // Compute per-5-year Era Centroids from confirmed faces so baby/child/adult eras stay distinct per person!
        var eraAccum = new Dictionary<(int PersonId, int EraBucket), (float[] Sum, int Count)>();
        if (peopleRows.Count > 0)
        {
            await using var eraCmd = conn.CreateCommand();
            eraCmd.CommandText = """
                SELECT fr.PersonId, fr.Embedding, COALESCE(NULLIF(m.DateTakenUtcTicks, 0), m.FileModifiedUtcTicks)
                FROM FaceRegions fr
                JOIN MediaItems m ON m.MediaId = fr.MediaId
                WHERE fr.IsConfirmed = 1
                  AND fr.PersonId IS NOT NULL
                  AND fr.Embedding IS NOT NULL
                  AND length(fr.Embedding) >= 16;
                """;
            await using var er = await eraCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await er.ReadAsync(ct).ConfigureAwait(false))
            {
                var pid = er.GetInt32(0);
                var ticks = er.IsDBNull(2) ? 0L : er.GetInt64(2);
                if (ticks <= 0) continue;
                int year;
                try { year = new DateTime(ticks, DateTimeKind.Utc).Year; }
                catch { continue; }
                if (year < 1850 || year > 2150) continue;

                var blob = (byte[])er[1];
                var vec = BytesToFloats(blob);
                if (vec.Length == 0) continue;

                var key = (pid, year / 5);
                if (!eraAccum.TryGetValue(key, out var acc))
                {
                    acc = (new float[vec.Length], 0);
                }
                if (acc.Sum.Length != vec.Length) continue;
                for (var i = 0; i < vec.Length; i++) acc.Sum[i] += vec[i];
                eraAccum[key] = (acc.Sum, acc.Count + 1);
            }
        }

        var erasByPerson = new Dictionary<int, List<PersonEraCentroid>>();
        foreach (var ((pid, eraBucket), (sum, count)) in eraAccum)
        {
            if (count <= 0) continue;
            double normSq = 0;
            for (var i = 0; i < sum.Length; i++)
            {
                sum[i] /= count;
                normSq += sum[i] * sum[i];
            }
            var norm = (float)Math.Sqrt(normSq);
            if (norm > 1e-6f)
            {
                for (var i = 0; i < sum.Length; i++) sum[i] /= norm;
            }
            if (!erasByPerson.TryGetValue(pid, out var eraList))
            {
                eraList = new List<PersonEraCentroid>();
                erasByPerson[pid] = eraList;
            }
            eraList.Add(new PersonEraCentroid(eraBucket, sum, count));
        }

        var list = new List<PersonEmbeddingRecord>(peopleRows.Count);
        foreach (var (pid, name, centroid, birthTicks) in peopleRows)
        {
            erasByPerson.TryGetValue(pid, out var eras);
            list.Add(new PersonEmbeddingRecord(pid, name, centroid, birthTicks, eras));
        }
        return list;
    }

    public async Task UpsertPersonEmbeddingAsync(string displayName, float[] centroidEmbedding, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(displayName) || centroidEmbedding.Length == 0) return;

        var blob = new byte[centroidEmbedding.Length * sizeof(float)];
        Buffer.BlockCopy(centroidEmbedding, 0, blob, 0, blob.Length);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO People (DisplayName, CentroidEmbedding)
                VALUES (@name, @emb)
                ON CONFLICT(DisplayName) DO UPDATE SET CentroidEmbedding = excluded.CentroidEmbedding;
                """;
            cmd.Parameters.AddWithValue("@name", displayName.Trim());
            cmd.Parameters.AddWithValue("@emb", blob);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task AttachTagInternalAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        int mediaId,
        string rawTagName,
        CancellationToken ct)
    {
        var normalized = NormalizeTagPath(rawTagName);
        if (normalized.Length == 0) return;

        // Create parent hierarchy nodes (e.g., "Travel" -> "Travel/Hawaii" -> "Travel/Hawaii/Maui")
        var parts = normalized.Split('/');
        int? parentId = null;
        int leafTagId = 0;
        var currentPath = string.Empty;

        foreach (var part in parts)
        {
            currentPath = currentPath.Length == 0 ? part : $"{currentPath}/{part}";
            await using var upsertTag = conn.CreateCommand();
            upsertTag.Transaction = tx;
            upsertTag.CommandText = """
                INSERT INTO Tags (Name, ParentTagId) VALUES (@name, @parentId)
                ON CONFLICT(Name) DO UPDATE SET ParentTagId = COALESCE(Tags.ParentTagId, excluded.ParentTagId);
                SELECT TagId FROM Tags WHERE Name = @name;
                """;
            upsertTag.Parameters.AddWithValue("@name", currentPath);
            upsertTag.Parameters.AddWithValue("@parentId", (object?)parentId ?? DBNull.Value);
            leafTagId = Convert.ToInt32(await upsertTag.ExecuteScalarAsync(ct).ConfigureAwait(false));
            parentId = leafTagId;
        }

        if (leafTagId > 0)
        {
            await using var link = conn.CreateCommand();
            link.Transaction = tx;
            link.CommandText = "INSERT OR IGNORE INTO MediaTags (MediaId, TagId) VALUES (@id, @tagId);";
            link.Parameters.AddWithValue("@id", mediaId);
            link.Parameters.AddWithValue("@tagId", leafTagId);
            await link.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    internal static string NormalizeTagPath(string rawTag)
    {
        if (string.IsNullOrWhiteSpace(rawTag)) return string.Empty;
        var parts = rawTag
            .Replace('|', '/')
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join('/', parts);
    }

    private static async Task RefreshFtsRowInternalAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        int mediaId,
        CancellationToken ct)
    {
        await using var del = conn.CreateCommand();
        del.Transaction = tx;
        del.CommandText = "DELETE FROM MediaSearchFts WHERE rowid = @id;";
        del.Parameters.AddWithValue("@id", mediaId);
        await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        await using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = """
            INSERT INTO MediaSearchFts (rowid, FileName, Caption, TagsText, LocationName, CameraMakeModel, FolderPath)
            SELECT m.MediaId, m.FileName, m.Caption,
                   COALESCE((SELECT GROUP_CONCAT(t.Name, ' ') FROM MediaTags mt JOIN Tags t ON t.TagId = mt.TagId WHERE mt.MediaId = m.MediaId), ''),
                   m.LocationName, m.CameraMakeModel, f.Path
            FROM MediaItems m
            JOIN Folders f ON f.FolderId = m.FolderId
            WHERE m.MediaId = @id;
            """;
        ins.Parameters.AddWithValue("@id", mediaId);
        await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal static string BuildFtsMatchQuery(string rawQuery)
    {
        var tokens = rawQuery
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var cleaned = new List<string>(tokens.Length);
        foreach (var token in tokens)
        {
            var sb = new StringBuilder(token.Length);
            foreach (var ch in token)
            {
                if (char.IsLetterOrDigit(ch) || ch == '_' || ch == '-')
                {
                    sb.Append(ch);
                }
            }
            if (sb.Length > 0)
            {
                cleaned.Add($"\"{sb}\"*");
            }
        }

        return string.Join(" AND ", cleaned);
    }

    // ─── Phase 4: People & Face Regions ───

    public async Task<IReadOnlyList<FaceRegionItem>> GetFaceRegionsForMediaAsync(int mediaId, CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT fr.FaceId, fr.MediaId, fr.PersonId, COALESCE(p.DisplayName, ''),
                   fr.RectX, fr.RectY, fr.RectW, fr.RectH, fr.Confidence, fr.IsConfirmed, fr.Embedding,
                   f.Path, m.FileName, COALESCE(NULLIF(m.DateTakenUtcTicks, 0), m.FileModifiedUtcTicks)
            FROM FaceRegions fr
            JOIN MediaItems m ON m.MediaId = fr.MediaId
            JOIN Folders f ON f.FolderId = m.FolderId
            LEFT JOIN People p ON p.PersonId = fr.PersonId
            WHERE fr.MediaId = @mediaId
            ORDER BY fr.RectX ASC;
            """;
        cmd.Parameters.AddWithValue("@mediaId", mediaId);

        var list = new List<FaceRegionItem>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(ReadFaceRegionRow(r));
        }
        return list;
    }

    public async Task SaveDetectedFacesForMediaAsync(int mediaId, IReadOnlyList<FaceRegionItem> faces, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            // Preserve user-confirmed face boxes and read their rectangles so re-scanning never duplicates confirmed faces
            var confirmedRects = new List<(double X, double Y, double W, double H)>();
            await using (var getConf = conn.CreateCommand())
            {
                getConf.Transaction = tx;
                getConf.CommandText = "SELECT RectX, RectY, RectW, RectH FROM FaceRegions WHERE MediaId = @mediaId AND IsConfirmed = 1;";
                getConf.Parameters.AddWithValue("@mediaId", mediaId);
                await using var cr = await getConf.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await cr.ReadAsync(ct).ConfigureAwait(false))
                {
                    confirmedRects.Add((cr.GetDouble(0), cr.GetDouble(1), cr.GetDouble(2), cr.GetDouble(3)));
                }
            }

            // Replace unconfirmed auto-detected faces while preserving user-confirmed ones
            await using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM FaceRegions WHERE MediaId = @mediaId AND IsConfirmed = 0;";
                del.Parameters.AddWithValue("@mediaId", mediaId);
                await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (faces.Count > 0)
            {
                await using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO FaceRegions (MediaId, PersonId, RectX, RectY, RectW, RectH, Confidence, IsConfirmed, Embedding)
                    VALUES (@mediaId, @personId, @rx, @ry, @rw, @rh, @conf, @confirmed, @emb);
                    """;
                var pMedia = ins.Parameters.Add("@mediaId", SqliteType.Integer);
                var pPerson = ins.Parameters.Add("@personId", SqliteType.Integer);
                var pRx = ins.Parameters.Add("@rx", SqliteType.Real);
                var pRy = ins.Parameters.Add("@ry", SqliteType.Real);
                var pRw = ins.Parameters.Add("@rw", SqliteType.Real);
                var pRh = ins.Parameters.Add("@rh", SqliteType.Real);
                var pConf = ins.Parameters.Add("@conf", SqliteType.Real);
                var pConfFlag = ins.Parameters.Add("@confirmed", SqliteType.Integer);
                var pEmb = ins.Parameters.Add("@emb", SqliteType.Blob);

                foreach (var face in faces)
                {
                    if (!face.IsConfirmed && OverlapsAnyConfirmedFace(face.RectX, face.RectY, face.RectW, face.RectH, confirmedRects))
                    {
                        continue;
                    }

                    pMedia.Value = mediaId;
                    pPerson.Value = face.PersonId.HasValue ? face.PersonId.Value : DBNull.Value;
                    pRx.Value = face.RectX;
                    pRy.Value = face.RectY;
                    pRw.Value = face.RectW;
                    pRh.Value = face.RectH;
                    pConf.Value = face.Confidence;
                    pConfFlag.Value = face.IsConfirmed ? 1 : 0;
                    pEmb.Value = face.Embedding is { Length: > 0 } ? FloatsToBytes(face.Embedding) : DBNull.Value;
                    await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }

            await using (var mark = conn.CreateCommand())
            {
                mark.Transaction = tx;
                mark.CommandText = "UPDATE MediaItems SET FacesScanned = 1 WHERE MediaId = @mediaId;";
                mark.Parameters.AddWithValue("@mediaId", mediaId);
                await mark.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<FaceRegionItem> AddManualFaceRegionAsync(
        int mediaId,
        float x,
        float y,
        float w,
        float h,
        string? personName,
        CancellationToken ct = default)
    {
        int newFaceId;
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO FaceRegions (MediaId, PersonId, RectX, RectY, RectW, RectH, Confidence, IsConfirmed, Embedding)
                VALUES (@mediaId, NULL, @rx, @ry, @rw, @rh, 1.0, 0, NULL);
                SELECT last_insert_rowid();
                """;
            ins.Parameters.AddWithValue("@mediaId", mediaId);
            ins.Parameters.AddWithValue("@rx", Math.Clamp(x, 0f, 1f));
            ins.Parameters.AddWithValue("@ry", Math.Clamp(y, 0f, 1f));
            ins.Parameters.AddWithValue("@rw", Math.Clamp(w, 0.02f, 1f));
            ins.Parameters.AddWithValue("@rh", Math.Clamp(h, 0.02f, 1f));
            newFaceId = Convert.ToInt32(await ins.ExecuteScalarAsync(ct).ConfigureAwait(false));

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }

        if (!string.IsNullOrWhiteSpace(personName))
        {
            await AssignFacesToPersonAsync(new[] { newFaceId }, personName.Trim(), ct).ConfigureAwait(false);
        }

        var all = await GetFaceRegionsForMediaAsync(mediaId, ct).ConfigureAwait(false);
        return all.First(f => f.FaceId == newFaceId);
    }

    public async Task AssignFacesToPersonAsync(IReadOnlyList<int> faceIds, string displayName, CancellationToken ct = default)
    {
        var cleanName = displayName?.Trim() ?? string.Empty;
        if (faceIds.Count == 0 || cleanName.Length == 0) return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            // Ensure People row exists
            await using var upsertPerson = conn.CreateCommand();
            upsertPerson.Transaction = tx;
            upsertPerson.CommandText = """
                INSERT INTO People (DisplayName, CentroidEmbedding)
                VALUES (@name, X'')
                ON CONFLICT(DisplayName) DO NOTHING;
                SELECT PersonId FROM People WHERE DisplayName = @name;
                """;
            upsertPerson.Parameters.AddWithValue("@name", cleanName);
            var personId = Convert.ToInt32(await upsertPerson.ExecuteScalarAsync(ct).ConfigureAwait(false));

            var mediaIds = new HashSet<int>();
            await using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = "UPDATE FaceRegions SET PersonId = @pid, IsConfirmed = 1 WHERE FaceId = @fid; SELECT MediaId FROM FaceRegions WHERE FaceId = @fid;";
                var pPid = upd.Parameters.Add("@pid", SqliteType.Integer);
                var pFid = upd.Parameters.Add("@fid", SqliteType.Integer);
                pPid.Value = personId;
                foreach (var fid in faceIds.Distinct())
                {
                    pFid.Value = fid;
                    var midObj = await upd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                    if (midObj is not null and not DBNull) mediaIds.Add(Convert.ToInt32(midObj));
                }
            }

            // Recompute L2-normalized centroid embedding for this person from all confirmed face embeddings
            await RecomputePersonCentroidInternalAsync(conn, tx, personId, ct).ConfigureAwait(false);

            // Mirror to hierarchical tag "People/<DisplayName>" + mark MetadataDirty for WPG/Lightroom XMP sync
            var tagPath = $"People/{cleanName}";
            foreach (var mid in mediaIds)
            {
                await AttachTagInternalAsync(conn, tx, mid, tagPath, ct).ConfigureAwait(false);
                await using var markDirty = conn.CreateCommand();
                markDirty.Transaction = tx;
                markDirty.CommandText = "UPDATE MediaItems SET MetadataDirty = 1 WHERE MediaId = @id;";
                markDirty.Parameters.AddWithValue("@id", mid);
                await markDirty.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                await RefreshFtsRowInternalAsync(conn, tx, mid, ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task RemoveFaceRegionAsync(int faceId, bool deleteRegion, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            int? oldPersonId = null;
            int mediaId = 0;
            await using (var get = conn.CreateCommand())
            {
                get.Transaction = tx;
                get.CommandText = "SELECT PersonId, MediaId FROM FaceRegions WHERE FaceId = @fid;";
                get.Parameters.AddWithValue("@fid", faceId);
                await using var r = await get.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    oldPersonId = r.IsDBNull(0) ? null : r.GetInt32(0);
                    mediaId = r.GetInt32(1);
                }
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = deleteRegion
                    ? "DELETE FROM FaceRegions WHERE FaceId = @fid;"
                    : "UPDATE FaceRegions SET PersonId = NULL, IsConfirmed = 0 WHERE FaceId = @fid;";
                cmd.Parameters.AddWithValue("@fid", faceId);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (oldPersonId.HasValue)
            {
                await RecomputePersonCentroidInternalAsync(conn, tx, oldPersonId.Value, ct).ConfigureAwait(false);
            }

            if (mediaId > 0)
            {
                await using var dirty = conn.CreateCommand();
                dirty.Transaction = tx;
                dirty.CommandText = "UPDATE MediaItems SET MetadataDirty = 1 WHERE MediaId = @id;";
                dirty.Parameters.AddWithValue("@id", mediaId);
                await dirty.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<PersonSummary>> GetPeopleSummariesAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT p.PersonId, p.DisplayName,
                   (SELECT COUNT(*) FROM FaceRegions fr WHERE fr.PersonId = p.PersonId) AS FaceCount,
                   (SELECT COUNT(*) FROM FaceRegions fr WHERE fr.PersonId = p.PersonId AND fr.IsConfirmed = 1) AS ConfirmedCount,
                   (SELECT f.Path || '\' || m.FileName
                    FROM FaceRegions fr2
                    JOIN MediaItems m ON m.MediaId = fr2.MediaId
                    JOIN Folders f ON f.FolderId = m.FolderId
                    WHERE fr2.PersonId = p.PersonId
                    ORDER BY fr2.IsConfirmed DESC, fr2.Confidence DESC
                    LIMIT 1) AS SamplePath,
                   (SELECT fr2.RectX FROM FaceRegions fr2 WHERE fr2.PersonId = p.PersonId ORDER BY fr2.IsConfirmed DESC, fr2.Confidence DESC LIMIT 1) AS Rx,
                   (SELECT fr2.RectY FROM FaceRegions fr2 WHERE fr2.PersonId = p.PersonId ORDER BY fr2.IsConfirmed DESC, fr2.Confidence DESC LIMIT 1) AS Ry,
                   (SELECT fr2.RectW FROM FaceRegions fr2 WHERE fr2.PersonId = p.PersonId ORDER BY fr2.IsConfirmed DESC, fr2.Confidence DESC LIMIT 1) AS Rw,
                   (SELECT fr2.RectH FROM FaceRegions fr2 WHERE fr2.PersonId = p.PersonId ORDER BY fr2.IsConfirmed DESC, fr2.Confidence DESC LIMIT 1) AS Rh,
                   p.BirthUtcTicks
            FROM People p
            ORDER BY ConfirmedCount DESC, FaceCount DESC, p.DisplayName ASC;
            """;

        var list = new List<PersonSummary>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new PersonSummary
            {
                PersonId = r.GetInt32(0),
                DisplayName = r.GetString(1),
                FaceCount = r.GetInt32(2),
                ConfirmedCount = r.GetInt32(3),
                SampleMediaPath = r.IsDBNull(4) ? null : r.GetString(4),
                SampleRectX = r.IsDBNull(5) ? 0f : (float)r.GetDouble(5),
                SampleRectY = r.IsDBNull(6) ? 0f : (float)r.GetDouble(6),
                SampleRectW = r.IsDBNull(7) ? 0f : (float)r.GetDouble(7),
                SampleRectH = r.IsDBNull(8) ? 0f : (float)r.GetDouble(8),
                BirthUtcTicks = r.IsDBNull(9) ? null : r.GetInt64(9)
            });
        }
        return list;
    }

    public async Task<IReadOnlyList<FaceRegionItem>> GetUnconfirmedFaceRegionsAsync(int limit = 20000, CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT fr.FaceId, fr.MediaId, fr.PersonId, COALESCE(p.DisplayName, ''),
                   fr.RectX, fr.RectY, fr.RectW, fr.RectH, fr.Confidence, fr.IsConfirmed, fr.Embedding,
                   f.Path, m.FileName, COALESCE(NULLIF(m.DateTakenUtcTicks, 0), m.FileModifiedUtcTicks)
            FROM FaceRegions fr
            JOIN MediaItems m ON m.MediaId = fr.MediaId
            JOIN Folders f ON f.FolderId = m.FolderId
            LEFT JOIN People p ON p.PersonId = fr.PersonId
            WHERE fr.IsConfirmed = 0
            ORDER BY CASE WHEN fr.PersonId IS NOT NULL THEN 0 ELSE 1 END, fr.Confidence DESC
            LIMIT @limit;
            """;
        cmd.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 50000));

        var list = new List<FaceRegionItem>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(ReadFaceRegionRow(r));
        }
        return list;
    }

    public async Task<IReadOnlyList<FaceRegionItem>> GetUnconfirmedFacesForPersonAsync(
        int personId,
        int limit = 25000,
        CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT fr.FaceId, fr.MediaId, fr.PersonId, COALESCE(p.DisplayName, ''),
                   fr.RectX, fr.RectY, fr.RectW, fr.RectH, fr.Confidence, fr.IsConfirmed, NULL,
                   f.Path, m.FileName, COALESCE(NULLIF(m.DateTakenUtcTicks, 0), m.FileModifiedUtcTicks)
            FROM FaceRegions fr
            JOIN MediaItems m ON m.MediaId = fr.MediaId
            JOIN Folders f ON f.FolderId = m.FolderId
            LEFT JOIN People p ON p.PersonId = fr.PersonId
            WHERE fr.PersonId = @pid AND fr.IsConfirmed = 0
            ORDER BY fr.Confidence DESC
            LIMIT @limit;
            """;
        cmd.Parameters.AddWithValue("@pid", personId);
        cmd.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 50000));

        var list = new List<FaceRegionItem>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(ReadFaceRegionRow(r));
        }
        return list;
    }

    public async Task ClearUnconfirmedSuggestionsForPersonAsync(int personId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE FaceRegions SET PersonId = NULL WHERE PersonId = @pid AND IsConfirmed = 0;";
            cmd.Parameters.AddWithValue("@pid", personId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task ClearFaceSuggestionsAsync(IReadOnlyList<int> faceIds, CancellationToken ct = default)
    {
        if (faceIds.Count == 0) return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE FaceRegions SET PersonId = NULL, IsConfirmed = 0 WHERE FaceId = @fid;";
                var pFid = cmd.Parameters.Add("@fid", SqliteType.Integer);
                foreach (var fid in faceIds.Distinct())
                {
                    pFid.Value = fid;
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task DeleteFaceRegionsAsync(IReadOnlyList<int> faceIds, CancellationToken ct = default)
    {
        if (faceIds.Count == 0) return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM FaceRegions WHERE FaceId = @fid;";
                var pFid = cmd.Parameters.Add("@fid", SqliteType.Integer);
                foreach (var fid in faceIds.Distinct())
                {
                    pFid.Value = fid;
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task SetPersonBirthDateAsync(int personId, long? birthUtcTicks, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE People SET BirthUtcTicks = @birth WHERE PersonId = @pid;";
            cmd.Parameters.AddWithValue("@birth", birthUtcTicks.HasValue && birthUtcTicks.Value > 0 ? birthUtcTicks.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@pid", personId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task BulkUpdateUnconfirmedFaceSuggestionsAsync(IReadOnlyList<(int FaceId, int? PersonId)> updates, CancellationToken ct = default)
    {
        if (updates.Count == 0) return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE FaceRegions SET PersonId = @pid WHERE FaceId = @fid AND IsConfirmed = 0;";
                var pPid = cmd.Parameters.Add("@pid", SqliteType.Integer);
                var pFid = cmd.Parameters.Add("@fid", SqliteType.Integer);
                foreach (var (fid, pid) in updates)
                {
                    pFid.Value = fid;
                    pPid.Value = pid.HasValue ? pid.Value : DBNull.Value;
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task RenamePersonAsync(int personId, string newDisplayName, CancellationToken ct = default)
    {
        var clean = newDisplayName?.Trim() ?? string.Empty;
        if (clean.Length == 0) return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            string? oldName = null;
            await using (var get = conn.CreateCommand())
            {
                get.Transaction = tx;
                get.CommandText = "SELECT DisplayName FROM People WHERE PersonId = @pid;";
                get.Parameters.AddWithValue("@pid", personId);
                oldName = (string?)await get.ExecuteScalarAsync(ct).ConfigureAwait(false);
            }
            if (oldName is null || string.Equals(oldName, clean, StringComparison.Ordinal))
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return;
            }

            await using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = "UPDATE People SET DisplayName = @newName WHERE PersonId = @pid;";
                upd.Parameters.AddWithValue("@newName", clean);
                upd.Parameters.AddWithValue("@pid", personId);
                await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // Rename corresponding People/<Old> tag if present
            await using (var updTag = conn.CreateCommand())
            {
                updTag.Transaction = tx;
                updTag.CommandText = "UPDATE OR IGNORE Tags SET Name = @newTag WHERE Name = @oldTag;";
                updTag.Parameters.AddWithValue("@newTag", $"People/{clean}");
                updTag.Parameters.AddWithValue("@oldTag", $"People/{oldName}");
                await updTag.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            var mediaIds = new List<int>();
            await using (var mCmd = conn.CreateCommand())
            {
                mCmd.Transaction = tx;
                mCmd.CommandText = "SELECT DISTINCT MediaId FROM FaceRegions WHERE PersonId = @pid;";
                mCmd.Parameters.AddWithValue("@pid", personId);
                await using var r = await mCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false)) mediaIds.Add(r.GetInt32(0));
            }
            foreach (var mid in mediaIds)
            {
                await using var d = conn.CreateCommand();
                d.Transaction = tx;
                d.CommandText = "UPDATE MediaItems SET MetadataDirty = 1 WHERE MediaId = @id;";
                d.Parameters.AddWithValue("@id", mid);
                await d.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                await RefreshFtsRowInternalAsync(conn, tx, mid, ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task MergePeopleAsync(int sourcePersonId, int targetPersonId, CancellationToken ct = default)
    {
        if (sourcePersonId == targetPersonId) return;

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            string? targetName = null;
            await using (var get = conn.CreateCommand())
            {
                get.Transaction = tx;
                get.CommandText = "SELECT DisplayName FROM People WHERE PersonId = @pid;";
                get.Parameters.AddWithValue("@pid", targetPersonId);
                targetName = (string?)await get.ExecuteScalarAsync(ct).ConfigureAwait(false);
            }
            if (targetName is null)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return;
            }

            var movedMediaIds = new List<int>();
            await using (var getM = conn.CreateCommand())
            {
                getM.Transaction = tx;
                getM.CommandText = "SELECT DISTINCT MediaId FROM FaceRegions WHERE PersonId = @src;";
                getM.Parameters.AddWithValue("@src", sourcePersonId);
                await using var r = await getM.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false)) movedMediaIds.Add(r.GetInt32(0));
            }

            await using (var move = conn.CreateCommand())
            {
                move.Transaction = tx;
                move.CommandText = "UPDATE FaceRegions SET PersonId = @dst, IsConfirmed = 1 WHERE PersonId = @src;";
                move.Parameters.AddWithValue("@dst", targetPersonId);
                move.Parameters.AddWithValue("@src", sourcePersonId);
                await move.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var delSrc = conn.CreateCommand())
            {
                delSrc.Transaction = tx;
                delSrc.CommandText = "DELETE FROM People WHERE PersonId = @src;";
                delSrc.Parameters.AddWithValue("@src", sourcePersonId);
                await delSrc.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await RecomputePersonCentroidInternalAsync(conn, tx, targetPersonId, ct).ConfigureAwait(false);

            foreach (var mid in movedMediaIds)
            {
                await AttachTagInternalAsync(conn, tx, mid, $"People/{targetName}", ct).ConfigureAwait(false);
                await RefreshFtsRowInternalAsync(conn, tx, mid, ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task DeletePersonAsync(int personId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using (var reset = conn.CreateCommand())
            {
                reset.Transaction = tx;
                reset.CommandText = "UPDATE FaceRegions SET PersonId = NULL, IsConfirmed = 0 WHERE PersonId = @pid;";
                reset.Parameters.AddWithValue("@pid", personId);
                await reset.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM People WHERE PersonId = @pid;";
                del.Parameters.AddWithValue("@pid", personId);
                await del.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<(int MediaId, string FilePath, MediaType MediaType, long DateTakenUtcTicks)>> GetUnscannedPhotosForFacesAsync(
        int limit = 500,
        CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT m.MediaId, f.Path, m.FileName, m.MediaType,
                   COALESCE(NULLIF(m.DateTakenUtcTicks, 0), m.FileModifiedUtcTicks)
            FROM MediaItems m
            JOIN Folders f ON f.FolderId = m.FolderId
            WHERE m.MediaType != 1 AND m.FacesScanned = 0
            ORDER BY m.DateTakenUtcTicks DESC
            LIMIT @limit;
            """;
        cmd.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 5000));

        var list = new List<(int, string, MediaType, long)>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var ticks = r.IsDBNull(4) ? 0L : r.GetInt64(4);
            list.Add((r.GetInt32(0), Path.Combine(r.GetString(1), r.GetString(2)), (MediaType)r.GetInt32(3), ticks));
        }
        return list;
    }

    public async Task<int> GetUnscannedPhotoCountForFacesAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM MediaItems WHERE MediaType != 1 AND FacesScanned = 0;";
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(result);
    }

    public async Task ResetFaceScanStateAsync(CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE MediaItems SET FacesScanned = 0;";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task RecomputePersonCentroidInternalAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        int personId,
        CancellationToken ct)
    {
        var vectors = new List<float[]>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT Embedding FROM FaceRegions WHERE PersonId = @pid AND IsConfirmed = 1 AND Embedding IS NOT NULL AND length(Embedding) >= 16;";
            cmd.Parameters.AddWithValue("@pid", personId);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var blob = (byte[])r[0];
                var vec = BytesToFloats(blob);
                if (vec.Length > 0) vectors.Add(vec);
            }
        }

        if (vectors.Count == 0) return;

        var dim = vectors[0].Length;
        var centroid = new float[dim];
        var used = 0;
        foreach (var v in vectors)
        {
            if (v.Length != dim) continue;
            for (var i = 0; i < dim; i++) centroid[i] += v[i];
            used++;
        }
        if (used == 0) return;

        double normSq = 0;
        for (var i = 0; i < dim; i++)
        {
            centroid[i] /= used;
            normSq += centroid[i] * centroid[i];
        }
        var norm = (float)Math.Sqrt(normSq);
        if (norm > 1e-6f)
        {
            for (var i = 0; i < dim; i++) centroid[i] /= norm;
        }

        await using var upd = conn.CreateCommand();
        upd.Transaction = tx;
        upd.CommandText = "UPDATE People SET CentroidEmbedding = @blob WHERE PersonId = @pid;";
        upd.Parameters.AddWithValue("@blob", FloatsToBytes(centroid));
        upd.Parameters.AddWithValue("@pid", personId);
        await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static bool OverlapsAnyConfirmedFace(
        float x,
        float y,
        float w,
        float h,
        List<(double X, double Y, double W, double H)> confirmedRects)
    {
        if (confirmedRects.Count == 0) return false;
        double ax1 = x, ay1 = y, ax2 = x + w, ay2 = y + h;
        double areaA = Math.Max(0, ax2 - ax1) * Math.Max(0, ay2 - ay1);
        if (areaA <= 1e-6) return false;

        foreach (var (bx, by, bw, bh) in confirmedRects)
        {
            double bx1 = bx, by1 = by, bx2 = bx + bw, by2 = by + bh;
            double ix = Math.Max(0, Math.Min(ax2, bx2) - Math.Max(ax1, bx1));
            double iy = Math.Max(0, Math.Min(ay2, by2) - Math.Max(ay1, by1));
            double inter = ix * iy;
            if (inter <= 0) continue;
            double areaB = Math.Max(0, bw) * Math.Max(0, bh);
            double union = areaA + areaB - inter;
            if (union > 1e-6 && (inter / union) >= 0.45)
            {
                return true;
            }
        }
        return false;
    }

    private static FaceRegionItem ReadFaceRegionRow(SqliteDataReader r)
    {
        float[]? emb = null;
        if (!r.IsDBNull(10))
        {
            var blob = (byte[])r[10];
            if (blob.Length >= 16) emb = BytesToFloats(blob);
        }

        return new FaceRegionItem
        {
            FaceId = r.GetInt32(0),
            MediaId = r.GetInt32(1),
            PersonId = r.IsDBNull(2) ? null : r.GetInt32(2),
            PersonName = r.GetString(3),
            RectX = (float)r.GetDouble(4),
            RectY = (float)r.GetDouble(5),
            RectW = (float)r.GetDouble(6),
            RectH = (float)r.GetDouble(7),
            Confidence = (float)r.GetDouble(8),
            IsConfirmed = r.GetInt32(9) != 0,
            Embedding = emb,
            MediaFilePath = Path.Combine(r.GetString(11), r.GetString(12)),
            DateTakenUtcTicks = r.FieldCount > 13 && !r.IsDBNull(13) ? r.GetInt64(13) : 0L
        };
    }

    private static byte[] FloatsToBytes(float[] floats)
    {
        var bytes = new byte[floats.Length * sizeof(float)];
        Buffer.BlockCopy(floats, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static float[] BytesToFloats(byte[] bytes)
    {
        if (bytes.Length < sizeof(float)) return [];
        var floats = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, floats, 0, floats.Length * sizeof(float));
        return floats;
    }

    private static string NormalizePath(string path)
    {
        var full = Path.GetFullPath(path);
        return full.Length > 3 ? full.TrimEnd('\\', '/') : full;
    }

    private static string GetFolderDisplayName(string normalizedPath)
    {
        var name = Path.GetFileName(normalizedPath);
        return string.IsNullOrEmpty(name) ? normalizedPath : name;
    }
}
