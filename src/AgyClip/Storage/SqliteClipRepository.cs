using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Services;
using Microsoft.Data.Sqlite;

namespace AgyClip.Storage;

public sealed class SqliteClipRepository : IClipRepository
{
    private static readonly JsonSerializerOptions SettingsJsonOptions = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private readonly object _lock = new();
    private readonly string _dbPath;
    private readonly string _connectionString;
    private SqliteConnection? _persistentConn;
    private bool _disposed;

    public string DatabasePath => _dbPath;

    public SqliteClipRepository(string dbPath)
    {
        _dbPath = Path.GetFullPath(dbPath);
        var dir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        };
        _connectionString = builder.ToString();
    }

    public void Initialize()
    {
        lock (_lock)
        {
            var conn = GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = DELETE;
                PRAGMA synchronous = NORMAL;
                PRAGMA foreign_keys = ON;

                CREATE TABLE IF NOT EXISTS apps (
                    app_key      TEXT PRIMARY KEY,
                    display_name TEXT NOT NULL,
                    exe_path     TEXT,
                    icon_png     BLOB,
                    profile_key  TEXT NOT NULL,
                    last_seen_at INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS clip_items (
                    id            INTEGER PRIMARY KEY AUTOINCREMENT,
                    app_key       TEXT NOT NULL,
                    profile_key   TEXT NOT NULL,
                    content_type  INTEGER NOT NULL,
                    title         TEXT,
                    note          TEXT,
                    preview_text  TEXT NOT NULL,
                    plain_text    TEXT,
                    thumbnail_png BLOB,
                    meta_json     TEXT,
                    content_hash  TEXT NOT NULL,
                    pin_scope     INTEGER NOT NULL DEFAULT 0,
                    pin_order     INTEGER NOT NULL DEFAULT 0,
                    total_bytes   INTEGER NOT NULL DEFAULT 0,
                    created_at    INTEGER NOT NULL,
                    updated_at    INTEGER NOT NULL,
                    use_count     INTEGER NOT NULL DEFAULT 0,
                    is_favorite   INTEGER NOT NULL DEFAULT 0,
                    sort_order    INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS clip_formats (
                    id          INTEGER PRIMARY KEY AUTOINCREMENT,
                    item_id     INTEGER NOT NULL REFERENCES clip_items(id) ON DELETE CASCADE,
                    format_id   INTEGER NOT NULL,
                    format_name TEXT NOT NULL,
                    is_custom   INTEGER NOT NULL DEFAULT 0,
                    raw_data    BLOB NOT NULL
                );

                CREATE TABLE IF NOT EXISTS settings (
                    key   TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_items_profile_updated
                    ON clip_items(profile_key, pin_scope DESC, updated_at DESC);
                CREATE INDEX IF NOT EXISTS idx_items_hash
                    ON clip_items(profile_key, content_hash);
                CREATE INDEX IF NOT EXISTS idx_items_pin
                    ON clip_items(pin_scope, updated_at DESC);
                CREATE INDEX IF NOT EXISTS idx_formats_item
                    ON clip_formats(item_id);
                """;
            cmd.ExecuteNonQuery();

            // Ensure is_favorite column exists for databases created before v1.2.0
            EnsureFavoriteColumnExists(conn);

            // Ensure sort_order column exists and is populated for databases created before v1.10.0
            EnsureSortOrderColumnExists(conn);

            // Ensure built-in global app record exists
            EnsureGlobalAppExists(conn);
        }
    }

    private static void EnsureSortOrderColumnExists(SqliteConnection conn)
    {
        if (!TableHasColumn(conn, "clip_items", "sort_order"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE clip_items ADD COLUMN sort_order INTEGER NOT NULL DEFAULT 0;";
            alter.ExecuteNonQuery();
        }

        using (var idx = conn.CreateCommand())
        {
            idx.CommandText = "CREATE INDEX IF NOT EXISTS idx_items_sort_order ON clip_items(sort_order ASC, id ASC);";
            idx.ExecuteNonQuery();
        }

        // Backfill any uninitialized rows (sort_order = 0) in chronological ascending order
        var idsToBackfill = new List<long>();
        long currentMax = 0;
        using (var maxCmd = conn.CreateCommand())
        {
            maxCmd.CommandText = "SELECT COALESCE(MAX(sort_order), 0) FROM clip_items WHERE sort_order != 0;";
            var scalar = maxCmd.ExecuteScalar();
            if (scalar is long m) currentMax = m;
        }
        using (var readCmd = conn.CreateCommand())
        {
            readCmd.CommandText = "SELECT id FROM clip_items WHERE sort_order = 0 ORDER BY created_at ASC, id ASC;";
            using var r = readCmd.ExecuteReader();
            while (r.Read())
                idsToBackfill.Add(r.GetInt64(0));
        }
        if (idsToBackfill.Count > 0)
        {
            using var tx = conn.BeginTransaction();
            using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = "UPDATE clip_items SET sort_order = $order WHERE id = $id;";
            var pOrder = upd.Parameters.Add("$order", SqliteType.Integer);
            var pId = upd.Parameters.Add("$id", SqliteType.Integer);
            long nextOrder = Math.Max(0, currentMax);
            foreach (var id in idsToBackfill)
            {
                nextOrder += 1000;
                pOrder.Value = nextOrder;
                pId.Value = id;
                upd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    private static void EnsureFavoriteColumnExists(SqliteConnection conn)
    {
        if (!TableHasColumn(conn, "clip_items", "is_favorite"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE clip_items ADD COLUMN is_favorite INTEGER NOT NULL DEFAULT 0;";
            alter.ExecuteNonQuery();
        }

        using var idx = conn.CreateCommand();
        idx.CommandText = "CREATE INDEX IF NOT EXISTS idx_items_favorite ON clip_items(is_favorite, updated_at DESC);";
        idx.ExecuteNonQuery();
    }

    private static bool TableHasColumn(SqliteConnection conn, string tableName, string columnName)
    {
        using var pragma = conn.CreateCommand();
        pragma.CommandText = $"PRAGMA table_info({tableName});";
        using var r = pragma.ExecuteReader();
        while (r.Read())
        {
            if (string.Equals(r.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void EnsureGlobalAppExists(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO apps (app_key, display_name, exe_path, icon_png, profile_key, last_seen_at)
            VALUES ($key, $name, NULL, NULL, $key, $now);
            """;
        cmd.Parameters.AddWithValue("$key", AppProfile.GlobalKey);
        cmd.Parameters.AddWithValue("$name", "全局通用");
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection GetConnection()
    {
        if (_persistentConn is not null && _persistentConn.State == System.Data.ConnectionState.Open)
            return _persistentConn;

        _persistentConn?.Dispose();
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 3000; PRAGMA temp_store = MEMORY; PRAGMA cache_size = -2000;";
        pragma.ExecuteNonQuery();
        _persistentConn = conn;
        return conn;
    }

    private void ClosePersistentConnection()
    {
        if (_persistentConn is not null)
        {
            try { _persistentConn.Close(); _persistentConn.Dispose(); } catch { }
            _persistentConn = null;
        }
    }

    public void UpsertApp(AppProfile app)
    {
        lock (_lock)
        {
            var conn = GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO apps (app_key, display_name, exe_path, icon_png, profile_key, last_seen_at)
                VALUES ($appKey, $displayName, $exePath, $iconPng, $profileKey, $lastSeenAt)
                ON CONFLICT(app_key) DO UPDATE SET
                    display_name = excluded.display_name,
                    exe_path = COALESCE(excluded.exe_path, apps.exe_path),
                    icon_png = COALESCE(excluded.icon_png, apps.icon_png),
                    last_seen_at = excluded.last_seen_at;
                """;
            cmd.Parameters.AddWithValue("$appKey", app.AppKey.ToLowerInvariant());
            cmd.Parameters.AddWithValue("$displayName", app.DisplayName);
            cmd.Parameters.AddWithValue("$exePath", (object?)app.ExePath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$iconPng", (object?)app.IconPng ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$profileKey", app.ProfileKey.ToLowerInvariant());
            cmd.Parameters.AddWithValue("$lastSeenAt", app.LastSeenAtUtc > 0 ? app.LastSeenAtUtc : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.ExecuteNonQuery();
        }
    }

    public List<AppProfile> GetAllApps()
    {
        lock (_lock)
        {
            var conn = GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT app_key, display_name, exe_path, icon_png, profile_key, last_seen_at
                FROM apps
                ORDER BY CASE WHEN app_key = '__global__' THEN 0 ELSE 1 END, last_seen_at DESC;
                """;
            using var reader = cmd.ExecuteReader();
            var list = new List<AppProfile>();
            while (reader.Read())
            {
                list.Add(new AppProfile
                {
                    AppKey = reader.GetString(0),
                    DisplayName = reader.GetString(1),
                    ExePath = reader.IsDBNull(2) ? null : reader.GetString(2),
                    IconPng = reader.IsDBNull(3) ? null : (byte[])reader[3],
                    ProfileKey = reader.GetString(4),
                    LastSeenAtUtc = reader.GetInt64(5)
                });
            }
            return list;
        }
    }

    public AppProfile? GetApp(string appKey)
    {
        lock (_lock)
        {
            var conn = GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT app_key, display_name, exe_path, icon_png, profile_key, last_seen_at
                FROM apps WHERE app_key = $appKey;
                """;
            cmd.Parameters.AddWithValue("$appKey", appKey.ToLowerInvariant());
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            return new AppProfile
            {
                AppKey = reader.GetString(0),
                DisplayName = reader.GetString(1),
                ExePath = reader.IsDBNull(2) ? null : reader.GetString(2),
                IconPng = reader.IsDBNull(3) ? null : (byte[])reader[3],
                ProfileKey = reader.GetString(4),
                LastSeenAtUtc = reader.GetInt64(5)
            };
        }
    }

    public void SetAppProfileMapping(string appKey, string newProfileKey)
    {
        var normalizedApp = appKey.Trim().ToLowerInvariant();
        var normalizedProfile = string.IsNullOrWhiteSpace(newProfileKey) ? normalizedApp : newProfileKey.Trim().ToLowerInvariant();

        lock (_lock)
        {
            var conn = GetConnection();
            using var tx = conn.BeginTransaction();

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE apps SET profile_key = $profileKey WHERE app_key = $appKey;";
                cmd.Parameters.AddWithValue("$profileKey", normalizedProfile);
                cmd.Parameters.AddWithValue("$appKey", normalizedApp);
                cmd.ExecuteNonQuery();
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE clip_items SET profile_key = $profileKey WHERE app_key = $appKey AND pin_scope != 2;";
                cmd.Parameters.AddWithValue("$profileKey", normalizedProfile);
                cmd.Parameters.AddWithValue("$appKey", normalizedApp);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public long SaveCapturedItem(
        ClipItem item,
        IReadOnlyList<ClipFormatData> formats,
        int maxHistoryPerApp = 150,
        int maxGlobalHistory = 1500)
    {
        if (formats.Count == 0)
            throw new ArgumentException("At least one clipboard format must be provided.", nameof(formats));

        var now = item.UpdatedAtUtc > 0 ? item.UpdatedAtUtc : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        item.UpdatedAtUtc = now;
        if (item.CreatedAtUtc <= 0) item.CreatedAtUtc = now;
        item.AppKey = item.AppKey.ToLowerInvariant();
        item.ProfileKey = item.ProfileKey.ToLowerInvariant();

        lock (_lock)
        {
            var conn = GetConnection();
            using var tx = conn.BeginTransaction();

            // Deduplicate within same profile_key
            long? existingId = null;
            using (var findCmd = conn.CreateCommand())
            {
                findCmd.Transaction = tx;
                findCmd.CommandText = """
                    SELECT id FROM clip_items
                    WHERE profile_key = $profileKey AND content_hash = $hash
                    ORDER BY pin_scope DESC, updated_at DESC
                    LIMIT 1;
                    """;
                findCmd.Parameters.AddWithValue("$profileKey", item.ProfileKey);
                findCmd.Parameters.AddWithValue("$hash", item.ContentHash);
                var scalar = findCmd.ExecuteScalar();
                if (scalar is long id)
                    existingId = id;
            }

            long itemId;
            if (existingId.HasValue)
            {
                itemId = existingId.Value;
                using var updCmd = conn.CreateCommand();
                updCmd.Transaction = tx;
                updCmd.CommandText = """
                    UPDATE clip_items
                    SET updated_at = $now,
                        preview_text = $preview,
                        plain_text = COALESCE($plainText, plain_text),
                        thumbnail_png = COALESCE($thumb, thumbnail_png),
                        meta_json = COALESCE($meta, meta_json),
                        total_bytes = $totalBytes
                    WHERE id = $id;
                    """;
                updCmd.Parameters.AddWithValue("$now", now);
                updCmd.Parameters.AddWithValue("$preview", item.PreviewText);
                updCmd.Parameters.AddWithValue("$plainText", (object?)item.PlainText ?? DBNull.Value);
                updCmd.Parameters.AddWithValue("$thumb", (object?)item.ThumbnailPng ?? DBNull.Value);
                updCmd.Parameters.AddWithValue("$meta", (object?)item.MetaJson ?? DBNull.Value);
                updCmd.Parameters.AddWithValue("$totalBytes", item.TotalBytes);
                updCmd.Parameters.AddWithValue("$id", itemId);
                updCmd.ExecuteNonQuery();

                using var delFmt = conn.CreateCommand();
                delFmt.Transaction = tx;
                delFmt.CommandText = "DELETE FROM clip_formats WHERE item_id = $id;";
                delFmt.Parameters.AddWithValue("$id", itemId);
                delFmt.ExecuteNonQuery();

                InsertFormats(conn, tx, itemId, formats);
            }
            else
            {
                itemId = InsertItemWithFormats(conn, tx, item, formats);
            }

            EnforceHistoryLimits(conn, tx, item.ProfileKey, maxHistoryPerApp, maxGlobalHistory);

            tx.Commit();
            item.Id = itemId;
            return itemId;
        }
    }

    public long CreateManualSnippet(
        string text,
        string? title,
        string? note,
        string appKey,
        string profileKey,
        PinScope pinScope)
    {
        var item = ClipContentHelper.BuildManualTextItem(text, title, note, appKey, profileKey, pinScope, out var formats);

        lock (_lock)
        {
            var conn = GetConnection();
            using var tx = conn.BeginTransaction();
            var id = InsertItemWithFormats(conn, tx, item, formats);
            tx.Commit();
            return id;
        }
    }

    private static long InsertItemWithFormats(
        SqliteConnection conn,
        SqliteTransaction tx,
        ClipItem item,
        IReadOnlyList<ClipFormatData> formats)
    {
        if (item.SortOrder <= 0)
            item.SortOrder = GetMaxSortOrder(conn, tx) + 1000;

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO clip_items (
                app_key, profile_key, content_type, title, note, preview_text, plain_text,
                thumbnail_png, meta_json, content_hash, pin_scope, pin_order, total_bytes,
                created_at, updated_at, use_count, is_favorite, sort_order
            )
            VALUES (
                $appKey, $profileKey, $contentType, $title, $note, $preview, $plainText,
                $thumb, $meta, $hash, $pinScope, $pinOrder, $totalBytes,
                $createdAt, $updatedAt, $useCount, $isFavorite, $sortOrder
            );
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$appKey", item.AppKey.ToLowerInvariant());
        cmd.Parameters.AddWithValue("$profileKey", item.ProfileKey.ToLowerInvariant());
        cmd.Parameters.AddWithValue("$contentType", (int)item.ContentType);
        cmd.Parameters.AddWithValue("$title", (object?)item.Title ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$note", (object?)item.Note ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$preview", item.PreviewText);
        cmd.Parameters.AddWithValue("$plainText", (object?)item.PlainText ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$thumb", (object?)item.ThumbnailPng ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$meta", (object?)item.MetaJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$hash", item.ContentHash);
        cmd.Parameters.AddWithValue("$pinScope", (int)item.PinScope);
        cmd.Parameters.AddWithValue("$pinOrder", item.PinOrder);
        cmd.Parameters.AddWithValue("$totalBytes", item.TotalBytes);
        cmd.Parameters.AddWithValue("$createdAt", item.CreatedAtUtc);
        cmd.Parameters.AddWithValue("$updatedAt", item.UpdatedAtUtc);
        cmd.Parameters.AddWithValue("$useCount", item.UseCount);
        cmd.Parameters.AddWithValue("$isFavorite", item.IsFavorite ? 1 : 0);
        cmd.Parameters.AddWithValue("$sortOrder", item.SortOrder);

        var itemId = (long)cmd.ExecuteScalar()!;
        InsertFormats(conn, tx, itemId, formats);
        return itemId;
    }

    private static long GetMaxSortOrder(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COALESCE(MAX(sort_order), 0) FROM clip_items;";
        return cmd.ExecuteScalar() is long val ? val : 0;
    }

    private static long GetMinSortOrder(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COALESCE(MIN(sort_order), 0) FROM clip_items;";
        return cmd.ExecuteScalar() is long val ? val : 0;
    }

    private static void InsertFormats(
        SqliteConnection conn,
        SqliteTransaction tx,
        long itemId,
        IReadOnlyList<ClipFormatData> formats)
    {
        using var fmtCmd = conn.CreateCommand();
        fmtCmd.Transaction = tx;
        fmtCmd.CommandText = """
            INSERT INTO clip_formats (item_id, format_id, format_name, is_custom, raw_data)
            VALUES ($itemId, $formatId, $formatName, $isCustom, $rawData);
            """;

        var pItemId = fmtCmd.Parameters.Add("$itemId", SqliteType.Integer);
        var pFormatId = fmtCmd.Parameters.Add("$formatId", SqliteType.Integer);
        var pFormatName = fmtCmd.Parameters.Add("$formatName", SqliteType.Text);
        var pIsCustom = fmtCmd.Parameters.Add("$isCustom", SqliteType.Integer);
        var pRawData = fmtCmd.Parameters.Add("$rawData", SqliteType.Blob);

        foreach (var fmt in formats)
        {
            pItemId.Value = itemId;
            pFormatId.Value = (long)fmt.FormatId;
            pFormatName.Value = fmt.FormatName ?? string.Empty;
            pIsCustom.Value = fmt.IsCustom ? 1 : 0;
            pRawData.Value = fmt.RawData;
            fmtCmd.ExecuteNonQuery();
        }
    }

    private static void EnforceHistoryLimits(
        SqliteConnection conn,
        SqliteTransaction tx,
        string profileKey,
        int maxPerApp,
        int maxGlobal)
    {
        if (maxPerApp > 0)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                DELETE FROM clip_items
                WHERE id IN (
                    SELECT id FROM clip_items
                    WHERE profile_key = $profileKey AND pin_scope = 0 AND is_favorite = 0
                    ORDER BY updated_at DESC
                    LIMIT -1 OFFSET $limit
                );
                """;
            cmd.Parameters.AddWithValue("$profileKey", profileKey);
            cmd.Parameters.AddWithValue("$limit", maxPerApp);
            cmd.ExecuteNonQuery();
        }

        if (maxGlobal > 0)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                DELETE FROM clip_items
                WHERE id IN (
                    SELECT id FROM clip_items
                    WHERE pin_scope = 0 AND is_favorite = 0
                    ORDER BY updated_at DESC
                    LIMIT -1 OFFSET $limit
                );
                """;
            cmd.Parameters.AddWithValue("$limit", maxGlobal);
            cmd.ExecuteNonQuery();
        }
    }

    public List<ClipItem> QueryItems(
        ViewScopeMode mode,
        string? activeProfileKey,
        string? searchKeyword = null,
        ClipContentType? typeFilter = null,
        int limit = 250,
        bool favoritesOnly = false)
    {
        lock (_lock)
        {
            var conn = GetConnection();
            using var cmd = conn.CreateCommand();

            var conditions = new List<string>();
            if (favoritesOnly)
            {
                conditions.Add("is_favorite = 1");
            }
            else
            {
                switch (mode)
                {
                    case ViewScopeMode.CurrentApp:
                        var profile = string.IsNullOrWhiteSpace(activeProfileKey)
                            ? AppProfile.GlobalKey
                            : activeProfileKey.ToLowerInvariant();
                        conditions.Add("profile_key = $profileKey");
                        cmd.Parameters.AddWithValue("$profileKey", profile);
                        break;

                    case ViewScopeMode.AllHistory:
                        break;
                }
            }

            if (typeFilter.HasValue)
            {
                if (typeFilter.Value == ClipContentType.Text)
                {
                    // Grouping Text + Code together under text filter for user convenience
                    conditions.Add("content_type IN (0, 1)");
                }
                else if (typeFilter.Value == ClipContentType.Custom)
                {
                    // Grouping RichText + Custom binary formats together under "富文本/其他"
                    conditions.Add("content_type IN (4, 5)");
                }
                else
                {
                    conditions.Add("content_type = $typeFilter");
                    cmd.Parameters.AddWithValue("$typeFilter", (int)typeFilter.Value);
                }
            }

            if (!string.IsNullOrWhiteSpace(searchKeyword))
            {
                conditions.Add("(IFNULL(title,'') LIKE $kw OR IFNULL(plain_text,'') LIKE $kw OR preview_text LIKE $kw OR IFNULL(note,'') LIKE $kw OR app_key LIKE $kw)");
                cmd.Parameters.AddWithValue("$kw", $"%{searchKeyword.Trim()}%");
            }

            var whereClause = conditions.Count > 0 ? $"WHERE {string.Join(" AND ", conditions)}" : string.Empty;
            const string orderClause = "ORDER BY sort_order ASC, created_at ASC, id ASC";

            cmd.CommandText = $"""
                SELECT id, app_key, profile_key, content_type, title, note, preview_text,
                       CASE WHEN plain_text IS NOT NULL AND LENGTH(plain_text) > 700 THEN SUBSTR(plain_text, 1, 700) ELSE plain_text END,
                       thumbnail_png, meta_json, content_hash, pin_scope, pin_order, total_bytes,
                       created_at, updated_at, use_count, is_favorite, sort_order
                FROM clip_items
                {whereClause}
                {orderClause}
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$limit", limit);

            using var reader = cmd.ExecuteReader();
            var list = new List<ClipItem>();
            while (reader.Read())
            {
                list.Add(ReadClipItem(reader));
            }
            return list;
        }
    }

    public ClipItem? GetItemById(long id)
    {
        lock (_lock)
        {
            var conn = GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, app_key, profile_key, content_type, title, note, preview_text, plain_text,
                       thumbnail_png, meta_json, content_hash, pin_scope, pin_order, total_bytes,
                       created_at, updated_at, use_count, is_favorite, sort_order
                FROM clip_items
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", id);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadClipItem(reader) : null;
        }
    }

    public List<ClipFormatData> GetFormatsForItem(long itemId)
    {
        lock (_lock)
        {
            var conn = GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, item_id, format_id, format_name, is_custom, raw_data
                FROM clip_formats
                WHERE item_id = $itemId
                ORDER BY id ASC;
                """;
            cmd.Parameters.AddWithValue("$itemId", itemId);
            using var reader = cmd.ExecuteReader();
            var formats = new List<ClipFormatData>();
            while (reader.Read())
            {
                formats.Add(new ClipFormatData
                {
                    Id = reader.GetInt64(0),
                    ItemId = reader.GetInt64(1),
                    FormatId = (uint)reader.GetInt64(2),
                    FormatName = reader.GetString(3),
                    IsCustom = reader.GetInt32(4) != 0,
                    RawData = (byte[])reader[5]
                });
            }
            return formats;
        }
    }

    public void UpdateItem(
        long id,
        string? title,
        string? note,
        string? newPlainText = null,
        PinScope? newPinScope = null,
        string? newProfileKey = null)
    {
        lock (_lock)
        {
            var conn = GetConnection();
            using var tx = conn.BeginTransaction();

            var existing = GetItemByIdInTx(conn, tx, id);
            if (existing is null) return;

            var pinScope = newPinScope ?? existing.PinScope;
            var profileKey = string.IsNullOrWhiteSpace(newProfileKey)
                ? existing.ProfileKey
                : newProfileKey.Trim().ToLowerInvariant();
            var plainText = existing.PlainText;
            var previewText = existing.PreviewText;
            var contentHash = existing.ContentHash;
            var contentType = existing.ContentType;
            var totalBytes = existing.TotalBytes;
            var metaJson = existing.MetaJson;

            bool textModified = newPlainText is not null &&
                                (existing.ContentType == ClipContentType.Text || existing.ContentType == ClipContentType.Code) &&
                                !string.Equals(newPlainText, existing.PlainText, StringComparison.Ordinal);

            if (textModified && newPlainText is not null)
            {
                var payload = ClipContentHelper.BuildTextPayload(newPlainText);
                plainText = newPlainText;
                previewText = payload.PreviewText;
                contentHash = payload.ContentHash;
                contentType = payload.ContentType;
                totalBytes = payload.TotalBytes;
                metaJson = payload.MetaJson;

                using var delFmt = conn.CreateCommand();
                delFmt.Transaction = tx;
                delFmt.CommandText = "DELETE FROM clip_formats WHERE item_id = $id;";
                delFmt.Parameters.AddWithValue("$id", id);
                delFmt.ExecuteNonQuery();

                InsertFormats(conn, tx, id, payload.Formats);
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE clip_items
                    SET title = $title,
                        note = $note,
                        plain_text = $plainText,
                        preview_text = $preview,
                        content_hash = $hash,
                        content_type = $contentType,
                        pin_scope = $pinScope,
                        profile_key = $profileKey,
                        total_bytes = $totalBytes,
                        meta_json = $metaJson,
                        updated_at = $now
                    WHERE id = $id;
                    """;
                cmd.Parameters.AddWithValue("$title", string.IsNullOrWhiteSpace(title) ? DBNull.Value : title.Trim());
                cmd.Parameters.AddWithValue("$note", string.IsNullOrWhiteSpace(note) ? DBNull.Value : note.Trim());
                cmd.Parameters.AddWithValue("$plainText", (object?)plainText ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$preview", previewText);
                cmd.Parameters.AddWithValue("$hash", contentHash);
                cmd.Parameters.AddWithValue("$contentType", (int)contentType);
                cmd.Parameters.AddWithValue("$pinScope", (int)pinScope);
                cmd.Parameters.AddWithValue("$profileKey", profileKey);
                cmd.Parameters.AddWithValue("$totalBytes", totalBytes);
                cmd.Parameters.AddWithValue("$metaJson", (object?)metaJson ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public bool ReplaceItemContent(long id, ClipItem newContent, IReadOnlyList<ClipFormatData> formats)
    {
        if (formats.Count == 0)
            return false;

        lock (_lock)
        {
            var conn = GetConnection();
            using var tx = conn.BeginTransaction();

            var existing = GetItemByIdInTx(conn, tx, id);
            if (existing is null)
                return false;

            using (var delFmt = conn.CreateCommand())
            {
                delFmt.Transaction = tx;
                delFmt.CommandText = "DELETE FROM clip_formats WHERE item_id = $id;";
                delFmt.Parameters.AddWithValue("$id", id);
                delFmt.ExecuteNonQuery();
            }

            InsertFormats(conn, tx, id, formats);

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE clip_items
                    SET content_type = $contentType,
                        preview_text = $preview,
                        plain_text = $plainText,
                        thumbnail_png = $thumb,
                        meta_json = $metaJson,
                        content_hash = $hash,
                        total_bytes = $totalBytes,
                        updated_at = $now
                    WHERE id = $id;
                    """;
                cmd.Parameters.AddWithValue("$contentType", (int)newContent.ContentType);
                cmd.Parameters.AddWithValue("$preview", newContent.PreviewText);
                cmd.Parameters.AddWithValue("$plainText", (object?)newContent.PlainText ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$thumb", (object?)newContent.ThumbnailPng ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$metaJson", (object?)newContent.MetaJson ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$hash", newContent.ContentHash);
                cmd.Parameters.AddWithValue("$totalBytes", newContent.TotalBytes);
                cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
            return true;
        }
    }

    public long DuplicateItemToProfile(long sourceItemId, string targetAppKey, string targetProfileKey, PinScope pinScope)
    {
        var item = GetItemById(sourceItemId) ?? throw new InvalidOperationException("Item not found.");
        var formats = GetFormatsForItem(sourceItemId);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var clone = new ClipItem
        {
            AppKey = targetAppKey.ToLowerInvariant(),
            ProfileKey = targetProfileKey.ToLowerInvariant(),
            ContentType = item.ContentType,
            Title = item.Title,
            Note = item.Note,
            PreviewText = item.PreviewText,
            PlainText = item.PlainText,
            ThumbnailPng = item.ThumbnailPng,
            MetaJson = item.MetaJson,
            ContentHash = item.ContentHash,
            PinScope = pinScope,
            PinOrder = item.PinOrder,
            TotalBytes = item.TotalBytes,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            UseCount = 0
        };

        return SaveCapturedItem(clone, formats, maxHistoryPerApp: 0, maxGlobalHistory: 0);
    }

    public void SetPinScope(long id, PinScope scope)
    {
        lock (_lock)
        {
            var conn = GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE clip_items SET pin_scope = $scope, updated_at = $now WHERE id = $id;";
            cmd.Parameters.AddWithValue("$scope", (int)scope);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    public void SetFavorite(long id, bool isFavorite)
    {
        lock (_lock)
        {
            var conn = GetConnection();
            using var cmd = conn.CreateCommand();
            // Intentionally preserve updated_at and sort_order so toggling favorite never shifts item order
            cmd.CommandText = "UPDATE clip_items SET is_favorite = $fav WHERE id = $id;";
            cmd.Parameters.AddWithValue("$fav", isFavorite ? 1 : 0);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    public void ReorderItems(IReadOnlyList<long> orderedItemIds)
    {
        if (orderedItemIds.Count < 2)
            return;

        lock (_lock)
        {
            var conn = GetConnection();
            using var tx = conn.BeginTransaction();

            // Reuse existing sort_order slots for the visible subset so items in other apps/views stay untouched
            var slots = new List<long>(orderedItemIds.Count);
            using (var readCmd = conn.CreateCommand())
            {
                readCmd.Transaction = tx;
                readCmd.CommandText = "SELECT sort_order FROM clip_items WHERE id = $id;";
                var pId = readCmd.Parameters.Add("$id", SqliteType.Integer);
                foreach (var id in orderedItemIds)
                {
                    pId.Value = id;
                    if (readCmd.ExecuteScalar() is long s)
                        slots.Add(s);
                }
            }

            if (slots.Count != orderedItemIds.Count)
            {
                tx.Rollback();
                return;
            }

            slots.Sort();
            for (int i = 1; i < slots.Count; i++)
            {
                if (slots[i] <= slots[i - 1])
                    slots[i] = slots[i - 1] + 1000;
            }

            using (var updCmd = conn.CreateCommand())
            {
                updCmd.Transaction = tx;
                updCmd.CommandText = "UPDATE clip_items SET sort_order = $order WHERE id = $id;";
                var pOrder = updCmd.Parameters.Add("$order", SqliteType.Integer);
                var pId = updCmd.Parameters.Add("$id", SqliteType.Integer);
                for (int i = 0; i < orderedItemIds.Count; i++)
                {
                    pOrder.Value = slots[i];
                    pId.Value = orderedItemIds[i];
                    updCmd.ExecuteNonQuery();
                }
            }

            tx.Commit();
        }
    }

    public void MoveItemToTop(long id)
    {
        lock (_lock)
        {
            var conn = GetConnection();
            using var tx = conn.BeginTransaction();
            var existing = GetItemByIdInTx(conn, tx, id);
            if (existing is null) return;

            long minOrder = GetMinSortOrder(conn, tx);
            long newOrder = minOrder - 1000;
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE clip_items SET sort_order = $order WHERE id = $id;";
                cmd.Parameters.AddWithValue("$order", newOrder);
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public void MoveItemToBottom(long id)
    {
        lock (_lock)
        {
            var conn = GetConnection();
            using var tx = conn.BeginTransaction();
            var existing = GetItemByIdInTx(conn, tx, id);
            if (existing is null) return;

            long maxOrder = GetMaxSortOrder(conn, tx);
            long newOrder = maxOrder + 1000;
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE clip_items SET sort_order = $order WHERE id = $id;";
                cmd.Parameters.AddWithValue("$order", newOrder);
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public void IncrementUseCount(long id)
    {
        lock (_lock)
        {
            var conn = GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE clip_items SET use_count = use_count + 1 WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    public void DeleteItem(long id)
    {
        lock (_lock)
        {
            var conn = GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM clip_items WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    public int ClearUnpinnedHistory(string? profileKey = null)
    {
        lock (_lock)
        {
            var conn = GetConnection();
            using var cmd = conn.CreateCommand();
            if (string.IsNullOrWhiteSpace(profileKey))
            {
                cmd.CommandText = "DELETE FROM clip_items WHERE pin_scope = 0 AND is_favorite = 0;";
            }
            else
            {
                cmd.CommandText = "DELETE FROM clip_items WHERE pin_scope = 0 AND is_favorite = 0 AND profile_key = $profileKey;";
                cmd.Parameters.AddWithValue("$profileKey", profileKey.ToLowerInvariant());
            }
            return cmd.ExecuteNonQuery();
        }
    }

    public AppSettings LoadSettings()
    {
        lock (_lock)
        {
            var conn = GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM settings WHERE key = 'app_settings';";
            var json = cmd.ExecuteScalar() as string;
            if (string.IsNullOrWhiteSpace(json))
                return new AppSettings();

            try
            {
                return JsonSerializer.Deserialize<AppSettings>(json, SettingsJsonOptions) ?? new AppSettings();
            }
            catch
            {
                return new AppSettings();
            }
        }
    }

    public void SaveSettings(AppSettings settings)
    {
        var json = JsonSerializer.Serialize(settings, SettingsJsonOptions);
        const int maxAttempts = 4;
        lock (_lock)
        {
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                try
                {
                    var conn = GetConnection();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = """
                        INSERT INTO settings (key, value) VALUES ('app_settings', $val)
                        ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                        """;
                    cmd.Parameters.AddWithValue("$val", json);
                    cmd.ExecuteNonQuery();
                    return;
                }
                catch (SqliteException ex)
                {
                    if (attempt == maxAttempts - 1)
                    {
                        AppLogger.LogError("SqliteClipRepository.SaveSettings", ex);
                        throw;
                    }
                    Thread.Sleep(40);
                }
            }
        }
    }

    public (long TotalItems, long PinnedItems, long DatabaseFileBytes) GetStats()
    {
        lock (_lock)
        {
            var conn = GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*), COALESCE(SUM(CASE WHEN pin_scope > 0 THEN 1 ELSE 0 END), 0) FROM clip_items;";
            using var reader = cmd.ExecuteReader();
            long total = 0, pinned = 0;
            if (reader.Read())
            {
                total = reader.GetInt64(0);
                pinned = reader.GetInt64(1);
            }

            long fileSize = File.Exists(_dbPath) ? new FileInfo(_dbPath).Length : 0;
            return (total, pinned, fileSize);
        }
    }

    public void ExportSingleFileBackup(string destinationPath)
    {
        var fullDest = Path.GetFullPath(destinationPath);
        if (string.Equals(fullDest, _dbPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("导出路径不能与当前数据库文件相同。");

        var destDir = Path.GetDirectoryName(fullDest);
        if (!string.IsNullOrEmpty(destDir))
            Directory.CreateDirectory(destDir);

        lock (_lock)
        {
            if (File.Exists(fullDest))
                File.Delete(fullDest);

            var conn = GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "VACUUM INTO $dest;";
            cmd.Parameters.AddWithValue("$dest", fullDest);
            cmd.ExecuteNonQuery();
        }
    }

    public int ImportBackup(string sourcePath, bool merge)
    {
        var fullSrc = Path.GetFullPath(sourcePath);
        if (!File.Exists(fullSrc))
            throw new FileNotFoundException("备份文件不存在。", fullSrc);

        ValidateBackupSchema(fullSrc);

        if (!merge)
        {
            lock (_lock)
            {
                ClosePersistentConnection();
                SqliteConnection.ClearAllPools();
                var walPath = _dbPath + "-wal";
                var shmPath = _dbPath + "-shm";
                if (File.Exists(walPath)) File.Delete(walPath);
                if (File.Exists(shmPath)) File.Delete(shmPath);
                File.Copy(fullSrc, _dbPath, overwrite: true);
            }
            Initialize();
            return (int)GetStats().TotalItems;
        }

        // Merge items from source DB without duplicating existing (profile_key, content_hash)
        int importedCount = 0;
        lock (_lock)
        {
            var srcConnStr = new SqliteConnectionStringBuilder
            {
                DataSource = fullSrc,
                Mode = SqliteOpenMode.ReadOnly
            }.ToString();

            using var srcConn = new SqliteConnection(srcConnStr);
            srcConn.Open();

            var dstConn = GetConnection();
            using var tx = dstConn.BeginTransaction();

            // Merge apps
            using (var appRead = srcConn.CreateCommand())
            {
                appRead.CommandText = "SELECT app_key, display_name, exe_path, icon_png, profile_key, last_seen_at FROM apps;";
                using var r = appRead.ExecuteReader();
                while (r.Read())
                {
                    using var insApp = dstConn.CreateCommand();
                    insApp.Transaction = tx;
                    insApp.CommandText = """
                        INSERT OR IGNORE INTO apps (app_key, display_name, exe_path, icon_png, profile_key, last_seen_at)
                        VALUES ($k, $n, $e, $i, $p, $t);
                        """;
                    insApp.Parameters.AddWithValue("$k", r.GetString(0));
                    insApp.Parameters.AddWithValue("$n", r.GetString(1));
                    insApp.Parameters.AddWithValue("$e", r.IsDBNull(2) ? DBNull.Value : r.GetString(2));
                    insApp.Parameters.AddWithValue("$i", r.IsDBNull(3) ? DBNull.Value : (byte[])r[3]);
                    insApp.Parameters.AddWithValue("$p", r.GetString(4));
                    insApp.Parameters.AddWithValue("$t", r.GetInt64(5));
                    insApp.ExecuteNonQuery();
                }
            }

            // Merge clip items & formats
            bool srcHasFavorite = TableHasColumn(srcConn, "clip_items", "is_favorite");
            bool srcHasSortOrder = TableHasColumn(srcConn, "clip_items", "sort_order");
            using (var itemRead = srcConn.CreateCommand())
            {
                string favCol = srcHasFavorite ? "is_favorite" : "0";
                string orderExpr = srcHasSortOrder ? "ORDER BY sort_order ASC, created_at ASC, id ASC" : "ORDER BY created_at ASC, id ASC";
                itemRead.CommandText = $"""
                    SELECT id, app_key, profile_key, content_type, title, note, preview_text, plain_text,
                           thumbnail_png, meta_json, content_hash, pin_scope, pin_order, total_bytes,
                           created_at, updated_at, use_count, {favCol}, 0
                    FROM clip_items
                    {orderExpr};
                    """;
                using var r = itemRead.ExecuteReader();
                while (r.Read())
                {
                    var item = ReadClipItem(r);

                    using var existsCmd = dstConn.CreateCommand();
                    existsCmd.Transaction = tx;
                    existsCmd.CommandText = "SELECT 1 FROM clip_items WHERE profile_key = $p AND content_hash = $h LIMIT 1;";
                    existsCmd.Parameters.AddWithValue("$p", item.ProfileKey);
                    existsCmd.Parameters.AddWithValue("$h", item.ContentHash);
                    if (existsCmd.ExecuteScalar() is not null)
                        continue;

                    var fmts = new List<ClipFormatData>();
                    using (var fmtRead = srcConn.CreateCommand())
                    {
                        fmtRead.CommandText = "SELECT format_id, format_name, is_custom, raw_data FROM clip_formats WHERE item_id = $id;";
                        fmtRead.Parameters.AddWithValue("$id", item.Id);
                        using var fr = fmtRead.ExecuteReader();
                        while (fr.Read())
                        {
                            fmts.Add(new ClipFormatData
                            {
                                FormatId = (uint)fr.GetInt64(0),
                                FormatName = fr.GetString(1),
                                IsCustom = fr.GetInt32(2) != 0,
                                RawData = (byte[])fr[3]
                            });
                        }
                    }

                    if (fmts.Count > 0)
                    {
                        InsertItemWithFormats(dstConn, tx, item, fmts);
                        importedCount++;
                    }
                }
            }

            tx.Commit();
        }

        return importedCount;
    }

    private static void ValidateBackupSchema(string dbFilePath)
    {
        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = dbFilePath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString();

        using var conn = new SqliteConnection(connStr);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name IN ('apps','clip_items','clip_formats');";
        using var reader = cmd.ExecuteReader();
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) tables.Add(reader.GetString(0));

        if (!tables.Contains("apps") || !tables.Contains("clip_items") || !tables.Contains("clip_formats"))
            throw new InvalidDataException("所选文件不是有效的 502Clip 备份数据库。");
    }

    public void CheckpointToSingleFile()
    {
        lock (_lock)
        {
            try
            {
                var conn = GetConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode = DELETE;";
                cmd.ExecuteNonQuery();
            }
            catch
            {
                // Best effort on shutdown
            }
            finally
            {
                ClosePersistentConnection();
                SqliteConnection.ClearAllPools();
            }
        }
    }

    private static ClipItem? GetItemByIdInTx(SqliteConnection conn, SqliteTransaction tx, long id)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT id, app_key, profile_key, content_type, title, note, preview_text, plain_text,
                   thumbnail_png, meta_json, content_hash, pin_scope, pin_order, total_bytes,
                   created_at, updated_at, use_count, is_favorite, sort_order
            FROM clip_items WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadClipItem(reader) : null;
    }

    private static ClipItem ReadClipItem(SqliteDataReader reader)
    {
        return new ClipItem
        {
            Id = reader.GetInt64(0),
            AppKey = reader.GetString(1),
            ProfileKey = reader.GetString(2),
            ContentType = (ClipContentType)reader.GetInt32(3),
            Title = reader.IsDBNull(4) ? null : reader.GetString(4),
            Note = reader.IsDBNull(5) ? null : reader.GetString(5),
            PreviewText = reader.GetString(6),
            PlainText = reader.IsDBNull(7) ? null : reader.GetString(7),
            ThumbnailPng = reader.IsDBNull(8) ? null : (byte[])reader[8],
            MetaJson = reader.IsDBNull(9) ? null : reader.GetString(9),
            ContentHash = reader.GetString(10),
            PinScope = (PinScope)reader.GetInt32(11),
            PinOrder = reader.GetInt32(12),
            TotalBytes = reader.GetInt64(13),
            CreatedAtUtc = reader.GetInt64(14),
            UpdatedAtUtc = reader.GetInt64(15),
            UseCount = reader.GetInt32(16),
            IsFavorite = reader.FieldCount > 17 && !reader.IsDBNull(17) && reader.GetInt32(17) != 0,
            SortOrder = reader.FieldCount > 18 && !reader.IsDBNull(18) ? reader.GetInt64(18) : 0
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CheckpointToSingleFile();
    }
}
