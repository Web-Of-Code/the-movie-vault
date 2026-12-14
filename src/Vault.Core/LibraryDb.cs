using Microsoft.Data.Sqlite;

namespace Vault.Core;

/// <summary>One indexed file. <see cref="RelativePath"/> is relative to its pack's folder.</summary>
public sealed record LibraryItem(
    string PackId,
    string RelativePath,
    string EntryId,
    MediaKind Kind,
    int? Season,
    int? Episode,
    int? EpisodeEnd,
    string? Edition,
    long Size,
    DateTime ModifiedUtc);

/// <summary>A file in a pack's media folders that matched no pack entry.</summary>
public sealed record UnmatchedFile(string PackId, string RelativePath, string Reason);

public sealed record WatchProgress(
    string PackId,
    string RelativePath,
    long PositionMs,
    long DurationMs,
    bool Watched,
    DateTime UpdatedUtc)
{
    /// <summary>Started and not at the end (rewatching a watched title counts too). Before 95%: offer Resume.</summary>
    public bool InProgress => PositionMs > 0 && (DurationMs <= 0 || PositionMs < DurationMs * 0.95);
}

public sealed record SyncResult(int Added, int Updated, int Removed, int Unmatched);

/// <summary>
/// The vault database. The items and unmatched tables are an index that a rescan can rebuild.
/// The progress table is the only precious data. It is keyed by pack id and relative path,
/// so it survives a pack being removed and added back, or the vault moving to another drive.
/// </summary>
public sealed class LibraryDb
{
    /// <summary>The schema this build writes. A vault whose database has a lower number needs republishing.</summary>
    public const int SchemaVersion = 1;
    private readonly string _connectionString;

    public LibraryDb(string databasePath) : this(databasePath, readOnly: false)
    {
    }

    /// <summary>
    /// Opens a vault database. Read-only opens an existing database without creating or changing anything (another
    /// vault's database, or one on a write-protected card); its write methods then throw <see cref="SqliteException"/>.
    /// </summary>
    public LibraryDb(string databasePath, bool readOnly)
    {
        if (readOnly)
        {
            if (!File.Exists(databasePath))
                throw new FileNotFoundException("No vault database.", databasePath);
            _connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString();
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false,
        }.ToString();

        using SqliteConnection connection = Open();
        Execute(connection, "PRAGMA journal_mode=WAL");
        Execute(connection, """
            CREATE TABLE IF NOT EXISTS meta (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS items (
                pack_id TEXT NOT NULL,
                rel_path TEXT NOT NULL,
                entry_id TEXT NOT NULL,
                kind INTEGER NOT NULL,
                season INTEGER,
                episode INTEGER,
                episode_end INTEGER,
                edition TEXT,
                size INTEGER NOT NULL,
                mtime_ticks INTEGER NOT NULL,
                PRIMARY KEY (pack_id, rel_path)
            );
            CREATE INDEX IF NOT EXISTS items_entry ON items (pack_id, entry_id);
            CREATE TABLE IF NOT EXISTS unmatched (
                pack_id TEXT NOT NULL,
                rel_path TEXT NOT NULL,
                reason TEXT NOT NULL,
                PRIMARY KEY (pack_id, rel_path)
            );
            CREATE TABLE IF NOT EXISTS progress (
                pack_id TEXT NOT NULL,
                rel_path TEXT NOT NULL,
                position_ms INTEGER NOT NULL,
                duration_ms INTEGER NOT NULL,
                watched INTEGER NOT NULL,
                updated_ticks INTEGER NOT NULL,
                PRIMARY KEY (pack_id, rel_path)
            );
            """);
        Execute(connection, $"INSERT OR IGNORE INTO meta (key, value) VALUES ('schema', '{SchemaVersion}')");
    }

    /// <summary>The schema number stored in a vault database, or null when it is missing or unreadable. Changes nothing.</summary>
    public static int? ReadSchemaVersion(string databasePath)
    {
        if (!File.Exists(databasePath))
            return null;
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString());
            connection.Open();
            using SqliteCommand select = connection.CreateCommand();
            select.CommandText = "SELECT value FROM meta WHERE key = 'schema'";
            return select.ExecuteScalar() is string value && int.TryParse(value, out int version) ? version : null;
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    /// <summary>Replaces a pack's index with what a scan found, in one transaction.</summary>
    public SyncResult SyncPack(string packId, IReadOnlyCollection<LibraryItem> items, IReadOnlyCollection<UnmatchedFile> unmatched)
    {
        using SqliteConnection connection = Open();
        using SqliteTransaction transaction = connection.BeginTransaction();

        var existing = new Dictionary<string, (long Size, long Mtime, string EntryId)>(StringComparer.Ordinal);
        using (SqliteCommand select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT rel_path, size, mtime_ticks, entry_id FROM items WHERE pack_id = $pack";
            select.Parameters.AddWithValue("$pack", packId);
            using SqliteDataReader reader = select.ExecuteReader();
            while (reader.Read())
                existing[reader.GetString(0)] = (reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3));
        }

        int added = 0, updated = 0;
        using (SqliteCommand upsert = connection.CreateCommand())
        {
            upsert.Transaction = transaction;
            upsert.CommandText = """
                INSERT INTO items (pack_id, rel_path, entry_id, kind, season, episode, episode_end, edition, size, mtime_ticks)
                VALUES ($pack, $path, $entry, $kind, $season, $episode, $end, $edition, $size, $mtime)
                ON CONFLICT (pack_id, rel_path) DO UPDATE SET
                    entry_id = excluded.entry_id, kind = excluded.kind, season = excluded.season,
                    episode = excluded.episode, episode_end = excluded.episode_end, edition = excluded.edition,
                    size = excluded.size, mtime_ticks = excluded.mtime_ticks
                """;
            foreach (LibraryItem item in items)
            {
                if (existing.Remove(item.RelativePath, out var old))
                {
                    if (old.Size == item.Size && old.Mtime == item.ModifiedUtc.Ticks && old.EntryId == item.EntryId)
                        continue;
                    updated++;
                }
                else
                {
                    added++;
                }

                upsert.Parameters.Clear();
                upsert.Parameters.AddWithValue("$pack", packId);
                upsert.Parameters.AddWithValue("$path", item.RelativePath);
                upsert.Parameters.AddWithValue("$entry", item.EntryId);
                upsert.Parameters.AddWithValue("$kind", (int)item.Kind);
                upsert.Parameters.AddWithValue("$season", (object?)item.Season ?? DBNull.Value);
                upsert.Parameters.AddWithValue("$episode", (object?)item.Episode ?? DBNull.Value);
                upsert.Parameters.AddWithValue("$end", (object?)item.EpisodeEnd ?? DBNull.Value);
                upsert.Parameters.AddWithValue("$edition", (object?)item.Edition ?? DBNull.Value);
                upsert.Parameters.AddWithValue("$size", item.Size);
                upsert.Parameters.AddWithValue("$mtime", item.ModifiedUtc.Ticks);
                upsert.ExecuteNonQuery();
            }
        }

        using (SqliteCommand delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM items WHERE pack_id = $pack AND rel_path = $path";
            foreach (string gone in existing.Keys)
            {
                delete.Parameters.Clear();
                delete.Parameters.AddWithValue("$pack", packId);
                delete.Parameters.AddWithValue("$path", gone);
                delete.ExecuteNonQuery();
            }
        }

        using (SqliteCommand clear = connection.CreateCommand())
        {
            clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM unmatched WHERE pack_id = $pack";
            clear.Parameters.AddWithValue("$pack", packId);
            clear.ExecuteNonQuery();
        }
        using (SqliteCommand insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT OR REPLACE INTO unmatched (pack_id, rel_path, reason) VALUES ($pack, $path, $reason)";
            foreach (UnmatchedFile file in unmatched)
            {
                insert.Parameters.Clear();
                insert.Parameters.AddWithValue("$pack", packId);
                insert.Parameters.AddWithValue("$path", file.RelativePath);
                insert.Parameters.AddWithValue("$reason", file.Reason);
                insert.ExecuteNonQuery();
            }
        }

        transaction.Commit();
        return new SyncResult(added, updated, existing.Count, unmatched.Count);
    }

    /// <summary>Drops the index rows of packs that are no longer installed. Watch progress is kept.</summary>
    public int ForgetPacksExcept(IReadOnlyCollection<string> installedPackIds)
    {
        using SqliteConnection connection = Open();
        var stale = new List<string>();
        using (SqliteCommand select = connection.CreateCommand())
        {
            select.CommandText = "SELECT DISTINCT pack_id FROM items UNION SELECT DISTINCT pack_id FROM unmatched";
            using SqliteDataReader reader = select.ExecuteReader();
            while (reader.Read())
            {
                string id = reader.GetString(0);
                if (!installedPackIds.Contains(id))
                    stale.Add(id);
            }
        }
        foreach (string id in stale)
        {
            using SqliteCommand delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM items WHERE pack_id = $pack; DELETE FROM unmatched WHERE pack_id = $pack;";
            delete.Parameters.AddWithValue("$pack", id);
            delete.ExecuteNonQuery();
        }
        return stale.Count;
    }

    public IReadOnlyList<LibraryItem> GetItems(string packId)
    {
        using SqliteConnection connection = Open();
        using SqliteCommand select = connection.CreateCommand();
        select.CommandText = """
            SELECT rel_path, entry_id, kind, season, episode, episode_end, edition, size, mtime_ticks
            FROM items WHERE pack_id = $pack ORDER BY entry_id, season, episode, rel_path
            """;
        select.Parameters.AddWithValue("$pack", packId);
        using SqliteDataReader reader = select.ExecuteReader();
        var items = new List<LibraryItem>();
        while (reader.Read())
        {
            items.Add(new LibraryItem(
                packId,
                reader.GetString(0),
                reader.GetString(1),
                (MediaKind)reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetInt32(4),
                reader.IsDBNull(5) ? null : reader.GetInt32(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetInt64(7),
                new DateTime(reader.GetInt64(8), DateTimeKind.Utc)));
        }
        return items;
    }

    public IReadOnlyList<UnmatchedFile> GetUnmatched(string packId)
    {
        using SqliteConnection connection = Open();
        using SqliteCommand select = connection.CreateCommand();
        select.CommandText = "SELECT rel_path, reason FROM unmatched WHERE pack_id = $pack ORDER BY rel_path";
        select.Parameters.AddWithValue("$pack", packId);
        using SqliteDataReader reader = select.ExecuteReader();
        var files = new List<UnmatchedFile>();
        while (reader.Read())
            files.Add(new UnmatchedFile(packId, reader.GetString(0), reader.GetString(1)));
        return files;
    }

    /// <summary>Saves the playback position. Past 90% of the duration the file counts as watched.</summary>
    public void SaveProgress(string packId, string relativePath, long positionMs, long durationMs)
    {
        bool watched = durationMs > 0 && positionMs >= durationMs * 0.9;
        using SqliteConnection connection = Open();
        using SqliteCommand upsert = connection.CreateCommand();
        upsert.CommandText = """
            INSERT INTO progress (pack_id, rel_path, position_ms, duration_ms, watched, updated_ticks)
            VALUES ($pack, $path, $pos, $dur, $watched, $now)
            ON CONFLICT (pack_id, rel_path) DO UPDATE SET
                position_ms = excluded.position_ms, duration_ms = excluded.duration_ms,
                watched = MAX(progress.watched, excluded.watched), updated_ticks = excluded.updated_ticks
            """;
        upsert.Parameters.AddWithValue("$pack", packId);
        upsert.Parameters.AddWithValue("$path", relativePath);
        upsert.Parameters.AddWithValue("$pos", positionMs);
        upsert.Parameters.AddWithValue("$dur", durationMs);
        upsert.Parameters.AddWithValue("$watched", watched ? 1 : 0);
        upsert.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
        upsert.ExecuteNonQuery();
    }

    public WatchProgress? GetProgress(string packId, string relativePath)
    {
        using SqliteConnection connection = Open();
        using SqliteCommand select = connection.CreateCommand();
        select.CommandText = """
            SELECT position_ms, duration_ms, watched, updated_ticks FROM progress
            WHERE pack_id = $pack AND rel_path = $path
            """;
        select.Parameters.AddWithValue("$pack", packId);
        select.Parameters.AddWithValue("$path", relativePath);
        using SqliteDataReader reader = select.ExecuteReader();
        if (!reader.Read())
            return null;
        return new WatchProgress(packId, relativePath, reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2) != 0,
            new DateTime(reader.GetInt64(3), DateTimeKind.Utc));
    }

    /// <summary>Every progress row of a pack, most recently updated first.</summary>
    public IReadOnlyList<WatchProgress> GetAllProgress(string packId)
    {
        using SqliteConnection connection = Open();
        using SqliteCommand select = connection.CreateCommand();
        select.CommandText = """
            SELECT rel_path, position_ms, duration_ms, watched, updated_ticks FROM progress
            WHERE pack_id = $pack ORDER BY updated_ticks DESC
            """;
        select.Parameters.AddWithValue("$pack", packId);
        using SqliteDataReader reader = select.ExecuteReader();
        var rows = new List<WatchProgress>();
        while (reader.Read())
        {
            rows.Add(new WatchProgress(packId, reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt32(3) != 0,
                new DateTime(reader.GetInt64(4), DateTimeKind.Utc)));
        }
        return rows;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
