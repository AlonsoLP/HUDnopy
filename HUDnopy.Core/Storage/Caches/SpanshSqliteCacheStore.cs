// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Storage/Caches/SpanshSqliteCacheStore.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: SQLite WAL + FTS5 store backing Spansh L2 system cache and offline factions index.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using HUDnopy.Models;
using HUDnopy.Services;
using HUDnopy.Storage.Sqlite;
using Microsoft.Data.Sqlite;

namespace HUDnopy.Storage.Caches;

/// <summary>
/// Metadata persisted alongside the Spansh offline factions FTS5 index.
/// </summary>
public sealed record SpanshFactionsMeta(
    string? ETag,
    string? LastModified,
    DateTimeOffset? DownloadedAtUtc,
    int FactionCount,
    int PresenceCount);

/// <summary>
/// Persistent SQLite WAL store for Spansh GZip-compressed system snapshots (SQL LRU eviction)
/// and the offline factions dump indexed with SQLite FTS5 for sub-millisecond search and minimal RAM usage.
/// </summary>
public sealed class SpanshSqliteCacheStore : IDisposable
{
    public const string DatabaseFileName = "spansh-cache.db";

    private static readonly JsonSerializerOptions JsonOptions = HttpClientHeaderDefaults.CaseInsensitiveJsonOptions;

    private static readonly SqliteMigration[] Migrations =
    [
        new(1, """
            CREATE TABLE IF NOT EXISTS spansh_systems (
                id64                INTEGER PRIMARY KEY,
                name                TEXT    NOT NULL COLLATE NOCASE,
                schema_version      INTEGER NOT NULL,
                fetched_at_ticks    INTEGER NOT NULL,
                last_accessed_ticks INTEGER NOT NULL,
                payload_gz          BLOB    NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_spansh_systems_name ON spansh_systems(name);
            CREATE INDEX IF NOT EXISTS ix_spansh_systems_lru ON spansh_systems(last_accessed_ticks);

            CREATE TABLE IF NOT EXISTS spansh_factions (
                id               INTEGER PRIMARY KEY AUTOINCREMENT,
                name             TEXT    NOT NULL UNIQUE COLLATE NOCASE,
                allegiance       TEXT    NOT NULL,
                government       TEXT    NOT NULL,
                system_count     INTEGER NOT NULL,
                controlled_count INTEGER NOT NULL,
                top_systems      TEXT    NOT NULL,
                systems_json     TEXT    NOT NULL
            );

            CREATE VIRTUAL TABLE IF NOT EXISTS spansh_factions_fts USING fts5(
                name,
                content='spansh_factions',
                content_rowid='id',
                tokenize='unicode61'
            );

            CREATE TABLE IF NOT EXISTS spansh_factions_meta (
                id                  INTEGER PRIMARY KEY CHECK (id = 1),
                etag                TEXT,
                last_modified       TEXT,
                downloaded_at_ticks INTEGER,
                faction_count       INTEGER NOT NULL,
                presence_count      INTEGER NOT NULL
            );
            """),
        new(2, """
            ALTER TABLE spansh_systems ADD COLUMN payload_bytes INTEGER NOT NULL DEFAULT 0;
            UPDATE spansh_systems SET payload_bytes = LENGTH(payload_gz) WHERE payload_bytes = 0;
            CREATE INDEX IF NOT EXISTS ix_spansh_systems_lru_bytes
                ON spansh_systems(last_accessed_ticks, id64, payload_bytes);
            """)
    ];

    private const int MaxPendingLruTouches = 512;
    private readonly HudnopyDatabase _db;
    private readonly ConcurrentDictionary<long, long> _pendingLruTouches = new();

    /// <summary>Gets the full filesystem path to the underlying SQLite database.</summary>
    public string DbPath => _db.DbPath;

    /// <summary>Gets whether this store has been disposed.</summary>
    public bool IsDisposed => _db.IsDisposed;

    public SpanshSqliteCacheStore(string cacheDirectory)
    {
        if (string.IsNullOrWhiteSpace(cacheDirectory))
            throw new ArgumentException("Cache directory cannot be empty.", nameof(cacheDirectory));
        _db = new HudnopyDatabase(Path.Combine(cacheDirectory, DatabaseFileName), Migrations);
    }

    // -------------------------------------------------------------------------
    // L2 System Snapshot Cache (GZip BLOB + SQL LRU eviction)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Reads a GZip-compressed Spansh system snapshot by <paramref name="id64"/> and updates its LRU access timestamp.
    /// </summary>
    public bool TryGetSystem(ulong id64, out byte[] payloadGz)
    {
        long key = unchecked((long)id64);
        byte[]? found = _db.WithRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT payload_gz FROM spansh_systems WHERE id64 = @id64 LIMIT 1;";
            cmd.Parameters.AddWithValue("@id64", key);
            return cmd.ExecuteScalar() as byte[];
        });

        if (found is null || found.Length == 0)
        {
            payloadGz = [];
            return false;
        }

        // Defer LRU timestamp persistence until UpsertSystem/Dispose so cache hits remain read-only.
        long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        if (_pendingLruTouches.Count >= MaxPendingLruTouches && !_pendingLruTouches.ContainsKey(key))
            FlushPendingLruTouches();
        _pendingLruTouches[key] = nowTicks;

        payloadGz = found;
        return true;
    }

    private void FlushPendingLruTouches()
    {
        if (_pendingLruTouches.IsEmpty || _db.IsDisposed)
            return;
        try
        {
            _db.WithWrite((conn, tx) => FlushPendingLruTouchesLocked(conn, tx));
        }
        catch
        {
            // Non-fatal LRU flush failure.
        }
    }

    private void FlushPendingLruTouchesLocked(SqliteConnection conn, SqliteTransaction tx, long? skipId64 = null)
    {
        if (_pendingLruTouches.IsEmpty)
            return;

        SqliteCommand? cmd = null;
        SqliteParameter? pTs = null;
        SqliteParameter? pId = null;
        try
        {
            foreach (var key in _pendingLruTouches.Keys)
            {
                if (!_pendingLruTouches.TryRemove(key, out long ts))
                    continue;
                if (skipId64.HasValue && key == skipId64.Value)
                    continue;

                if (cmd is null)
                {
                    cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "UPDATE spansh_systems SET last_accessed_ticks = MAX(last_accessed_ticks, @ts) WHERE id64 = @id64;";
                    pTs = cmd.Parameters.Add("@ts", SqliteType.Integer);
                    pId = cmd.Parameters.Add("@id64", SqliteType.Integer);
                    cmd.Prepare();
                }

                pTs!.Value = ts;
                pId!.Value = key;
                cmd.ExecuteNonQuery();
            }
        }
        finally
        {
            cmd?.Dispose();
        }
    }

    /// <summary>
    /// Stores or replaces a GZip-compressed system snapshot and enforces row-count and total-byte LRU limits.
    /// </summary>
    public void UpsertSystem(
        ulong id64,
        string name,
        int schemaVersion,
        DateTimeOffset fetchedAtUtc,
        byte[] payloadGz,
        int maxSystems = 500,
        long maxBytes = 50L * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(payloadGz);
        long key = unchecked((long)id64);
        long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        int capSystems = Math.Max(1, maxSystems);
        long capBytes = Math.Max(1024L, maxBytes);

        _pendingLruTouches.TryRemove(key, out _);

        _db.WithWrite((conn, tx) =>
        {
            FlushPendingLruTouchesLocked(conn, tx, skipId64: key);

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO spansh_systems (id64, name, schema_version, fetched_at_ticks, last_accessed_ticks, payload_gz, payload_bytes)
                    VALUES (@id64, @name, @ver, @fetched, @accessed, @payload, @bytes)
                    ON CONFLICT(id64) DO UPDATE SET
                        name = excluded.name,
                        schema_version = excluded.schema_version,
                        fetched_at_ticks = excluded.fetched_at_ticks,
                        last_accessed_ticks = excluded.last_accessed_ticks,
                        payload_gz = excluded.payload_gz,
                        payload_bytes = excluded.payload_bytes;
                    """;
                cmd.Parameters.AddWithValue("@id64", key);
                cmd.Parameters.AddWithValue("@name", name ?? "");
                cmd.Parameters.AddWithValue("@ver", schemaVersion);
                cmd.Parameters.AddWithValue("@fetched", fetchedAtUtc.UtcTicks);
                cmd.Parameters.AddWithValue("@accessed", nowTicks);
                cmd.Parameters.AddWithValue("@payload", payloadGz);
                cmd.Parameters.AddWithValue("@bytes", payloadGz.Length);
                cmd.ExecuteNonQuery();
            }

            static (int Count, long TotalBytes) ReadQuotaStats(SqliteConnection c, SqliteTransaction t)
            {
                using var statCmd = c.CreateCommand();
                statCmd.Transaction = t;
                statCmd.CommandText = "SELECT COUNT(*), COALESCE(SUM(payload_bytes), 0) FROM spansh_systems;";
                using var reader = statCmd.ExecuteReader();
                reader.Read();
                return (reader.GetInt32(0), reader.GetInt64(1));
            }

            var (totalCount, totalBytes) = ReadQuotaStats(conn, tx);

            // Enforce count-based LRU eviction only when row quota is exceeded.
            if (totalCount > capSystems)
            {
                int deleted;
                using (var countEvict = conn.CreateCommand())
                {
                    countEvict.Transaction = tx;
                    countEvict.CommandText = """
                        DELETE FROM spansh_systems
                        WHERE id64 IN (
                            SELECT id64 FROM spansh_systems
                            ORDER BY last_accessed_ticks DESC
                            LIMIT -1 OFFSET @maxSystems
                        );
                        """;
                    countEvict.Parameters.AddWithValue("@maxSystems", capSystems);
                    deleted = countEvict.ExecuteNonQuery();
                }

                if (deleted > 0)
                    (totalCount, totalBytes) = ReadQuotaStats(conn, tx);
            }

            // Enforce total payload byte LRU eviction via covering index while keeping at least the newest row.
            if (totalBytes > capBytes && totalCount > 1)
            {
                var victims = new List<long>();
                using (var scanCmd = conn.CreateCommand())
                {
                    scanCmd.Transaction = tx;
                    scanCmd.CommandText = "SELECT id64, payload_bytes FROM spansh_systems ORDER BY last_accessed_ticks ASC;";
                    using var reader = scanCmd.ExecuteReader();
                    while (reader.Read() && totalBytes > capBytes && totalCount - victims.Count > 1)
                    {
                        victims.Add(reader.GetInt64(0));
                        totalBytes -= reader.GetInt64(1);
                    }
                }

                if (victims.Count > 0)
                {
                    using var delCmd = conn.CreateCommand();
                    delCmd.Transaction = tx;
                    var p = delCmd.Parameters.Add("@id", SqliteType.Integer);
                    delCmd.CommandText = "DELETE FROM spansh_systems WHERE id64 = @id;";
                    foreach (long victimId in victims)
                    {
                        p.Value = victimId;
                        delCmd.ExecuteNonQuery();
                    }
                }
            }
        });
    }

    /// <summary>Returns the cached system row count and combined GZip payload size in bytes.</summary>
    public (int Count, long PayloadBytes) GetSystemCacheStats() =>
        _db.WithRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*), COALESCE(SUM(payload_bytes), 0) FROM spansh_systems;";
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                return (0, 0L);
            return (reader.GetInt32(0), reader.GetInt64(1));
        });

    /// <summary>Deletes all cached Spansh system snapshots from SQLite.</summary>
    public void ClearSystems()
    {
        _pendingLruTouches.Clear();
        _db.WithWrite((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM spansh_systems;";
            cmd.ExecuteNonQuery();
        });
    }

    // -------------------------------------------------------------------------
    // Offline Factions FTS5 Index
    // -------------------------------------------------------------------------

    /// <summary>
    /// Atomically replaces all faction rows, rebuilds the FTS5 index, and updates metadata.
    /// </summary>
    public void ReplaceAllFactions(
        IReadOnlyList<SpanshFactionRecord> records,
        string? etag,
        string? lastModified,
        DateTimeOffset? downloadedAtUtc,
        int presenceCount)
    {
        ArgumentNullException.ThrowIfNull(records);

        _db.WithWrite((conn, tx) =>
        {
            using (var clearCmd = conn.CreateCommand())
            {
                clearCmd.Transaction = tx;
                clearCmd.CommandText = "DELETE FROM spansh_factions;";
                clearCmd.ExecuteNonQuery();
            }

            using (var insertCmd = conn.CreateCommand())
            {
                insertCmd.Transaction = tx;
                insertCmd.CommandText = """
                    INSERT INTO spansh_factions (
                        name, allegiance, government, system_count, controlled_count, top_systems, systems_json
                    )
                    VALUES (@name, @allegiance, @government, @sysCount, @ctrlCount, @topSys, @sysJson)
                    ON CONFLICT(name) DO UPDATE SET
                        allegiance = excluded.allegiance,
                        government = excluded.government,
                        system_count = excluded.system_count,
                        controlled_count = excluded.controlled_count,
                        top_systems = excluded.top_systems,
                        systems_json = excluded.systems_json;
                    """;

                var pName = insertCmd.Parameters.Add("@name", SqliteType.Text);
                var pAll = insertCmd.Parameters.Add("@allegiance", SqliteType.Text);
                var pGov = insertCmd.Parameters.Add("@government", SqliteType.Text);
                var pSysCount = insertCmd.Parameters.Add("@sysCount", SqliteType.Integer);
                var pCtrlCount = insertCmd.Parameters.Add("@ctrlCount", SqliteType.Integer);
                var pTopSys = insertCmd.Parameters.Add("@topSys", SqliteType.Text);
                var pSysJson = insertCmd.Parameters.Add("@sysJson", SqliteType.Text);
                insertCmd.Prepare();

                for (int i = 0; i < records.Count; i++)
                {
                    var r = records[i];
                    if (r is null || string.IsNullOrWhiteSpace(r.Name))
                        continue;

                    var systems = r.Systems ?? [];
                    pName.Value = r.Name.Trim();
                    pAll.Value = r.Allegiance ?? "";
                    pGov.Value = r.Government ?? "";
                    pSysCount.Value = r.SystemCount;
                    pCtrlCount.Value = r.ControlledCount;
                    pTopSys.Value = r.TopSystemsDisplay ?? "";
                    pSysJson.Value = JsonSerializer.Serialize(systems, JsonOptions);
                    insertCmd.ExecuteNonQuery();
                }
            }

            using (var ftsCmd = conn.CreateCommand())
            {
                ftsCmd.Transaction = tx;
                ftsCmd.CommandText = "INSERT INTO spansh_factions_fts(spansh_factions_fts) VALUES('rebuild');";
                ftsCmd.ExecuteNonQuery();
            }

            int actualFactionCount;
            using (var countCmd = conn.CreateCommand())
            {
                countCmd.Transaction = tx;
                countCmd.CommandText = "SELECT COUNT(*) FROM spansh_factions;";
                actualFactionCount = Convert.ToInt32(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            using (var metaCmd = conn.CreateCommand())
            {
                metaCmd.Transaction = tx;
                metaCmd.CommandText = """
                    INSERT INTO spansh_factions_meta (id, etag, last_modified, downloaded_at_ticks, faction_count, presence_count)
                    VALUES (1, @etag, @lastMod, @dlTicks, @facCount, @presCount)
                    ON CONFLICT(id) DO UPDATE SET
                        etag = excluded.etag,
                        last_modified = excluded.last_modified,
                        downloaded_at_ticks = excluded.downloaded_at_ticks,
                        faction_count = excluded.faction_count,
                        presence_count = excluded.presence_count;
                    """;
                metaCmd.Parameters.AddWithValue("@etag", (object?)etag ?? DBNull.Value);
                metaCmd.Parameters.AddWithValue("@lastMod", (object?)lastModified ?? DBNull.Value);
                metaCmd.Parameters.AddWithValue("@dlTicks", downloadedAtUtc.HasValue ? downloadedAtUtc.Value.UtcTicks : DBNull.Value);
                metaCmd.Parameters.AddWithValue("@facCount", actualFactionCount);
                metaCmd.Parameters.AddWithValue("@presCount", presenceCount);
                metaCmd.ExecuteNonQuery();
            }
        });
    }

    /// <summary>Returns the persisted factions dump metadata, or <c>null</c> when empty.</summary>
    public SpanshFactionsMeta? GetFactionsMeta() =>
        _db.WithRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT etag, last_modified, downloaded_at_ticks, faction_count, presence_count
                FROM spansh_factions_meta WHERE id = 1 LIMIT 1;
                """;
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                return null;
            string? etag = reader.IsDBNull(0) ? null : reader.GetString(0);
            string? lastMod = reader.IsDBNull(1) ? null : reader.GetString(1);
            DateTimeOffset? dlUtc = reader.IsDBNull(2)
                ? null
                : new DateTimeOffset(
                    Math.Clamp(reader.GetInt64(2), DateTimeOffset.MinValue.UtcTicks, DateTimeOffset.MaxValue.UtcTicks),
                    TimeSpan.Zero);
            return new SpanshFactionsMeta(etag, lastMod, dlUtc, reader.GetInt32(3), reader.GetInt32(4));
        });

    /// <summary>Updates the <c>downloaded_at_ticks</c> timestamp after an HTTP <c>304 Not Modified</c> check.</summary>
    public void UpdateFactionsMetaTimestamp(DateTimeOffset downloadedAtUtc) =>
        _db.WithWrite((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE spansh_factions_meta SET downloaded_at_ticks = @ticks WHERE id = 1;";
            cmd.Parameters.AddWithValue("@ticks", downloadedAtUtc.UtcTicks);
            cmd.ExecuteNonQuery();
        });

    /// <summary>Deletes all faction rows, clears metadata, and rebuilds the FTS5 index.</summary>
    public void ClearFactions() =>
        _db.WithWrite((conn, tx) =>
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    DELETE FROM spansh_factions;
                    DELETE FROM spansh_factions_meta;
                    INSERT INTO spansh_factions_fts(spansh_factions_fts) VALUES('rebuild');
                    """;
                cmd.ExecuteNonQuery();
            }
        });

    /// <summary>
    /// Searches factions using FTS5 with safe query tokenization and ranked results
    /// (exact → prefix → FTS5/substring, tie-broken by <c>system_count DESC, name ASC</c>).
    /// </summary>
    public List<SpanshFactionSearchRow> SearchFactions(string query, int maxResults, string updatedDisplay)
    {
        string q = (query ?? "").Trim();
        if (string.IsNullOrWhiteSpace(q))
            return [];

        int cap = Math.Clamp(maxResults, 1, 50);
        string? ftsQuery = BuildSafeFtsQuery(q);

        return _db.WithRead(conn =>
        {
            var rows = new List<SpanshFactionSearchRow>(cap);
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void ReadBucket(SqliteCommand cmd)
            {
                using var reader = cmd.ExecuteReader();
                while (reader.Read() && rows.Count < cap)
                {
                    string name = reader.GetString(0);
                    if (!seenNames.Add(name))
                        continue;
                    string allegiance = reader.GetString(1);
                    string government = reader.GetString(2);
                    rows.Add(new SpanshFactionSearchRow(
                        name,
                        string.IsNullOrWhiteSpace(allegiance) ? "—" : allegiance,
                        string.IsNullOrWhiteSpace(government) ? "—" : government,
                        reader.GetInt32(3),
                        reader.GetInt32(4),
                        reader.GetString(5),
                        updatedDisplay));
                }
            }

            // 1. Exact match
            using (var exactCmd = conn.CreateCommand())
            {
                exactCmd.CommandText = """
                    SELECT name, allegiance, government, system_count, controlled_count, top_systems
                    FROM spansh_factions
                    WHERE name = @q COLLATE NOCASE
                    ORDER BY system_count DESC, name COLLATE NOCASE ASC
                    LIMIT @cap;
                    """;
                exactCmd.Parameters.AddWithValue("@q", q);
                exactCmd.Parameters.AddWithValue("@cap", cap);
                ReadBucket(exactCmd);
            }

            // 2. Prefix match (uses unique NOCASE index/scan efficiently)
            if (rows.Count < cap)
            {
                using var prefixCmd = conn.CreateCommand();
                prefixCmd.CommandText = """
                    SELECT name, allegiance, government, system_count, controlled_count, top_systems
                    FROM spansh_factions
                    WHERE name LIKE @prefix ESCAPE '\' AND name <> @q COLLATE NOCASE
                    ORDER BY system_count DESC, name COLLATE NOCASE ASC
                    LIMIT @cap;
                    """;
                prefixCmd.Parameters.AddWithValue("@prefix", EscapeLikePattern(q) + "%");
                prefixCmd.Parameters.AddWithValue("@q", q);
                prefixCmd.Parameters.AddWithValue("@cap", cap);
                ReadBucket(prefixCmd);
            }

            // 3. FTS5 token match (fallback to parameterized LIKE when FTS5 cannot match or returns 0 hits)
            bool ftsFailed = false;
            if (rows.Count < cap && ftsQuery is not null)
            {
                try
                {
                    using var ftsCmd = conn.CreateCommand();
                    ftsCmd.CommandText = """
                        SELECT f.name, f.allegiance, f.government, f.system_count, f.controlled_count, f.top_systems
                        FROM spansh_factions_fts fts
                        INNER JOIN spansh_factions f ON f.id = fts.rowid
                        WHERE spansh_factions_fts MATCH @match
                        ORDER BY f.system_count DESC, f.name COLLATE NOCASE ASC
                        LIMIT @lim;
                        """;
                    ftsCmd.Parameters.AddWithValue("@match", ftsQuery);
                    ftsCmd.Parameters.AddWithValue("@lim", cap + seenNames.Count);
                    ReadBucket(ftsCmd);
                }
                catch (SqliteException)
                {
                    ftsFailed = true;
                }
            }

            if (rows.Count < cap && (rows.Count == 0 || ftsQuery is null || ftsFailed))
            {
                using var likeCmd = conn.CreateCommand();
                likeCmd.CommandText = """
                    SELECT name, allegiance, government, system_count, controlled_count, top_systems
                    FROM spansh_factions
                    WHERE name LIKE @pat ESCAPE '\'
                    ORDER BY system_count DESC, name COLLATE NOCASE ASC
                    LIMIT @lim;
                    """;
                likeCmd.Parameters.AddWithValue("@pat", "%" + EscapeLikePattern(q) + "%");
                likeCmd.Parameters.AddWithValue("@lim", cap + seenNames.Count);
                ReadBucket(likeCmd);
            }

            return rows;
        });
    }

    /// <summary>
    /// Finds the best faction match for <paramref name="name"/> (exact first, then prefix/contains by system count).
    /// </summary>
    public SpanshFactionRecord? FindFaction(string name)
    {
        string clean = (name ?? "").Trim();
        if (string.IsNullOrWhiteSpace(clean))
            return null;

        return _db.WithRead(conn =>
        {
            using (var exactCmd = conn.CreateCommand())
            {
                exactCmd.CommandText = """
                    SELECT name, allegiance, government, systems_json
                    FROM spansh_factions
                    WHERE name = @q COLLATE NOCASE
                    LIMIT 1;
                    """;
                exactCmd.Parameters.AddWithValue("@q", clean);
                var exact = ReadSingleFaction(exactCmd);
                if (exact is not null)
                    return exact;
            }

            using (var prefixCmd = conn.CreateCommand())
            {
                prefixCmd.CommandText = """
                    SELECT name, allegiance, government, systems_json
                    FROM spansh_factions
                    WHERE name LIKE @prefix ESCAPE '\'
                    ORDER BY system_count DESC, name COLLATE NOCASE ASC
                    LIMIT 1;
                    """;
                prefixCmd.Parameters.AddWithValue("@prefix", EscapeLikePattern(clean) + "%");
                var prefix = ReadSingleFaction(prefixCmd);
                if (prefix is not null)
                    return prefix;
            }

            using var containsCmd = conn.CreateCommand();
            containsCmd.CommandText = """
                SELECT name, allegiance, government, systems_json
                FROM spansh_factions
                WHERE name LIKE @pat ESCAPE '\'
                ORDER BY system_count DESC, name COLLATE NOCASE ASC
                LIMIT 1;
                """;
            containsCmd.Parameters.AddWithValue("@pat", "%" + EscapeLikePattern(clean) + "%");
            return ReadSingleFaction(containsCmd);
        });
    }

    /// <summary>
    /// Batch-loads factions matching exact names (case-insensitive) for BGS watchlist fallbacks.
    /// </summary>
    public Dictionary<string, SpanshFactionRecord> FindFactionsByExactNames(IReadOnlyCollection<string> names)
    {
        var result = new Dictionary<string, SpanshFactionRecord>(StringComparer.OrdinalIgnoreCase);
        if (names is null || names.Count == 0)
            return result;

        var cleanNames = names
            .Where(static n => !string.IsNullOrWhiteSpace(n))
            .Select(static n => n.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (cleanNames.Length == 0)
            return result;

        const int ChunkSize = 250;
        return _db.WithRead(conn =>
        {
            for (int offset = 0; offset < cleanNames.Length; offset += ChunkSize)
            {
                int count = Math.Min(ChunkSize, cleanNames.Length - offset);
                using var cmd = conn.CreateCommand();
                var placeholders = new string[count];
                for (int i = 0; i < count; i++)
                {
                    string paramName = $"@n{i.ToString(CultureInfo.InvariantCulture)}";
                    placeholders[i] = paramName;
                    cmd.Parameters.AddWithValue(paramName, cleanNames[offset + i]);
                }
                cmd.CommandText = $"""
                    SELECT name, allegiance, government, systems_json
                    FROM spansh_factions
                    WHERE name IN ({string.Join(", ", placeholders)});
                    """;
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var record = MaterializeFactionRecord(reader);
                    if (record is not null)
                        result[record.Name] = record;
                }
            }
            return result;
        });
    }

    /// <summary>Returns combined statistics for systems, factions, and SQLite database size.</summary>
    public SpanshSqliteStats GetStats()
    {
        var (sysCount, sysBytes) = GetSystemCacheStats();
        var meta = GetFactionsMeta();
        return new SpanshSqliteStats(
            sysCount,
            sysBytes,
            meta?.FactionCount ?? 0,
            meta?.PresenceCount ?? 0,
            _db.GetDatabaseSizeBytes());
    }

    public void Dispose()
    {
        FlushPendingLruTouches();
        _db.Dispose();
    }

    private static SpanshFactionRecord? ReadSingleFaction(SqliteCommand cmd)
    {
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? MaterializeFactionRecord(reader) : null;
    }

    private static SpanshFactionRecord? MaterializeFactionRecord(SqliteDataReader reader)
    {
        string name = reader.GetString(0);
        string allegiance = reader.GetString(1);
        string government = reader.GetString(2);
        string systemsJson = reader.GetString(3);
        List<SpanshFactionPresence>? systems;
        try
        {
            systems = JsonSerializer.Deserialize<List<SpanshFactionPresence>>(systemsJson, JsonOptions);
        }
        catch
        {
            systems = null;
        }
        return new SpanshFactionRecord
        {
            Name = name,
            Allegiance = allegiance,
            Government = government,
            Systems = systems is { Count: > 0 }
                ? systems.Where(static s => s is not null && !string.IsNullOrWhiteSpace(s.SystemName)).ToList()
                : []
        };
    }

    /// <summary>
    /// Extracts safe alphanumeric/Unicode tokens and formats an FTS5 prefix query (<c>"tok1"* AND "tok2"*</c>).
    /// Never passes raw punctuation, quotes, or FTS operators into <c>MATCH</c>.
    /// </summary>
    internal static string? BuildSafeFtsQuery(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return null;

        var tokens = new List<string>(6);
        var current = new StringBuilder();
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (char.IsLetterOrDigit(c))
            {
                current.Append(c);
            }
            else if (current.Length > 0)
            {
                tokens.Add(current.ToString());
                current.Clear();
                if (tokens.Count >= 8)
                    break;
            }
        }
        if (current.Length > 0 && tokens.Count < 8)
            tokens.Add(current.ToString());

        if (tokens.Count == 0)
            return null;

        var sb = new StringBuilder();
        for (int i = 0; i < tokens.Count; i++)
        {
            if (i > 0)
                sb.Append(" AND ");
            sb.Append('"').Append(tokens[i]).Append("\"*");
        }
        return sb.ToString();
    }

    private static string EscapeLikePattern(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
}
