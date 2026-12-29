// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Storage/Indexing/JournalIndexStore.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Incremental SQLite index caching parsed Elite Dangerous Journal file metrics.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using HUDnopy.Services;
using HUDnopy.Storage.Sqlite;
using Microsoft.Data.Sqlite;

namespace HUDnopy.Storage.Indexing;

/// <summary>
/// Persisted per-journal analytics summary cached incrementally in SQLite.
/// </summary>
public sealed record IndexedJournalFileRecord(
    string SourceKey,
    string FileName,
    string CommanderFid,
    long FileLength,
    long LastWriteUtcTicks,
    long? EarliestUtcTicks,
    long? LatestUtcTicks,
    int Jumps,
    double TotalLy,
    int MissionsCompleted,
    long BountiesAndSales,
    int OrganicsCount,
    string ElwBodiesJson,
    string WwBodiesJson,
    string AwBodiesJson,
    string UniqueSystemsJson,
    double MaxJumpLy,
    string MaxJumpSystem,
    double MaxGravityG,
    string MaxGravityBody,
    long MaxSinglePayout,
    string MaxPayoutLabel,
    double FarthestSolLy,
    string FarthestSolSystem,
    string SystemVisitsJson,
    string HeatmapCellsJson,
    bool HasTrophyData,
    bool HasExpeditionData = true);

/// <summary>
/// Incremental SQLite WAL index storing per-journal expedition and trophy summaries
/// keyed by <c>(source_key, file_length, last_write_ticks)</c> so historical scans skip unchanged files across restarts.
/// </summary>
public sealed class JournalIndexStore : IDisposable
{
    public const string DatabaseFileName = "journal-index.db";

    private static readonly SqliteMigration[] Migrations =
    [
        new(1, """
            CREATE TABLE IF NOT EXISTS journal_files (
                source_key          TEXT    PRIMARY KEY,
                file_name           TEXT    NOT NULL,
                commander_fid       TEXT    NOT NULL,
                file_length         INTEGER NOT NULL,
                last_write_ticks    INTEGER NOT NULL,
                earliest_utc_ticks  INTEGER,
                latest_utc_ticks    INTEGER,
                jumps               INTEGER NOT NULL,
                total_ly            REAL    NOT NULL,
                missions_completed  INTEGER NOT NULL,
                bounties_and_sales  INTEGER NOT NULL,
                organics_count      INTEGER NOT NULL,
                elw_bodies_json     TEXT    NOT NULL,
                ww_bodies_json      TEXT    NOT NULL,
                aw_bodies_json      TEXT    NOT NULL,
                unique_systems_json TEXT    NOT NULL,
                max_jump_ly         REAL    NOT NULL,
                max_jump_system     TEXT    NOT NULL,
                max_gravity_g       REAL    NOT NULL,
                max_gravity_body    TEXT    NOT NULL,
                max_single_payout   INTEGER NOT NULL,
                max_payout_label    TEXT    NOT NULL,
                farthest_sol_ly     REAL    NOT NULL,
                farthest_sol_system TEXT    NOT NULL,
                system_visits_json  TEXT    NOT NULL,
                heatmap_cells_json  TEXT    NOT NULL,
                has_trophy_data     INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS ix_journal_files_fid ON journal_files(commander_fid);
            """)
    ];

    private readonly HudnopyDatabase _db;

    /// <summary>Gets the full filesystem path to the underlying SQLite database.</summary>
    public string DbPath => _db.DbPath;

    /// <summary>Gets whether this store has been disposed.</summary>
    public bool IsDisposed => _db.IsDisposed;

    public JournalIndexStore(string? dbPath = null)
    {
        string targetPath = string.IsNullOrWhiteSpace(dbPath)
            ? Path.Combine(HttpClientHeaderDefaults.GetLocalDataPath("Storage"), DatabaseFileName)
            : dbPath;
        _db = new HudnopyDatabase(targetPath, Migrations);
    }

    /// <summary>
    /// Batch-loads cached journal index rows matching <paramref name="sourceKeys"/> in chunked SQL reads.
    /// </summary>
    public Dictionary<string, IndexedJournalFileRecord> TryGetEntries(IReadOnlyList<string> sourceKeys)
    {
        var result = new Dictionary<string, IndexedJournalFileRecord>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (sourceKeys is null || sourceKeys.Count == 0 || _db.IsDisposed)
            return result;

        const int ChunkSize = 250;
        _db.WithRead(conn =>
        {
            for (int offset = 0; offset < sourceKeys.Count; offset += ChunkSize)
            {
                int count = Math.Min(ChunkSize, sourceKeys.Count - offset);
                using var cmd = conn.CreateCommand();
                var placeholders = new string[count];
                for (int i = 0; i < count; i++)
                {
                    string pName = $"@k{i.ToString(CultureInfo.InvariantCulture)}";
                    placeholders[i] = pName;
                    cmd.Parameters.AddWithValue(pName, NormalizeSourceKey(sourceKeys[offset + i]));
                }

                cmd.CommandText = $"""
                    SELECT source_key, file_name, commander_fid, file_length, last_write_ticks,
                           earliest_utc_ticks, latest_utc_ticks, jumps, total_ly, missions_completed,
                           bounties_and_sales, organics_count, elw_bodies_json, ww_bodies_json,
                           aw_bodies_json, unique_systems_json, max_jump_ly, max_jump_system,
                           max_gravity_g, max_gravity_body, max_single_payout, max_payout_label,
                           farthest_sol_ly, farthest_sol_system, system_visits_json, heatmap_cells_json,
                           has_trophy_data
                    FROM journal_files
                    WHERE source_key IN ({string.Join(", ", placeholders)});
                    """;

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var rec = new IndexedJournalFileRecord(
                        SourceKey: reader.GetString(0),
                        FileName: reader.GetString(1),
                        CommanderFid: reader.GetString(2),
                        FileLength: reader.GetInt64(3),
                        LastWriteUtcTicks: reader.GetInt64(4),
                        EarliestUtcTicks: reader.IsDBNull(5) ? null : reader.GetInt64(5),
                        LatestUtcTicks: reader.IsDBNull(6) ? null : reader.GetInt64(6),
                        Jumps: reader.GetInt32(7),
                        TotalLy: ReadFiniteDouble(reader, 8),
                        MissionsCompleted: reader.GetInt32(9),
                        BountiesAndSales: reader.GetInt64(10),
                        OrganicsCount: reader.GetInt32(11),
                        ElwBodiesJson: reader.GetString(12),
                        WwBodiesJson: reader.GetString(13),
                        AwBodiesJson: reader.GetString(14),
                        UniqueSystemsJson: reader.GetString(15),
                        MaxJumpLy: ReadFiniteDouble(reader, 16),
                        MaxJumpSystem: reader.GetString(17),
                        MaxGravityG: ReadFiniteDouble(reader, 18),
                        MaxGravityBody: reader.GetString(19),
                        MaxSinglePayout: reader.GetInt64(20),
                        MaxPayoutLabel: reader.GetString(21),
                        FarthestSolLy: ReadFiniteDouble(reader, 22),
                        FarthestSolSystem: reader.GetString(23),
                        SystemVisitsJson: reader.GetString(24),
                        HeatmapCellsJson: reader.GetString(25),
                        HasTrophyData: (reader.GetInt32(26) & 2) != 0,
                        HasExpeditionData: (reader.GetInt32(26) & 1) != 0);
                    result[rec.SourceKey] = rec;
                }
            }
            return true;
        });

        return result;
    }

    /// <summary>
    /// Atomically inserts or updates a batch of parsed journal file records in a single WAL transaction.
    /// </summary>
    private static string NormalizeSourceKey(string? sourceKey) =>
        string.IsNullOrEmpty(sourceKey)
            ? ""
            : (OperatingSystem.IsWindows() ? sourceKey.ToLowerInvariant() : sourceKey);

    public void UpsertEntries(IReadOnlyList<IndexedJournalFileRecord> entries)
    {
        if (entries is null || entries.Count == 0 || _db.IsDisposed)
            return;

        _db.WithWrite((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO journal_files (
                    source_key, file_name, commander_fid, file_length, last_write_ticks,
                    earliest_utc_ticks, latest_utc_ticks, jumps, total_ly, missions_completed,
                    bounties_and_sales, organics_count, elw_bodies_json, ww_bodies_json,
                    aw_bodies_json, unique_systems_json, max_jump_ly, max_jump_system,
                    max_gravity_g, max_gravity_body, max_single_payout, max_payout_label,
                    farthest_sol_ly, farthest_sol_system, system_visits_json, heatmap_cells_json,
                    has_trophy_data
                )
                VALUES (
                    @sourceKey, @fileName, @fid, @len, @mtime,
                    @earliest, @latest, @jumps, @totalLy, @missions,
                    @bounties, @organics, @elwJson, @wwJson,
                    @awJson, @sysJson, @maxJumpLy, @maxJumpSys,
                    @maxGravG, @maxGravBody, @maxPay, @maxPayLbl,
                    @farSolLy, @farSolSys, @visitsJson, @heatJson,
                    @hasTrophy
                )
                ON CONFLICT(source_key) DO UPDATE SET
                    file_name = excluded.file_name,
                    commander_fid = CASE WHEN excluded.commander_fid != '' THEN excluded.commander_fid ELSE journal_files.commander_fid END,
                    file_length = excluded.file_length,
                    last_write_ticks = excluded.last_write_ticks,
                    earliest_utc_ticks = CASE
                        WHEN journal_files.file_length = excluded.file_length AND journal_files.last_write_ticks = excluded.last_write_ticks AND (excluded.has_trophy_data & 1) = 0 AND (journal_files.has_trophy_data & 1) != 0
                        THEN journal_files.earliest_utc_ticks ELSE excluded.earliest_utc_ticks END,
                    latest_utc_ticks = CASE
                        WHEN journal_files.file_length = excluded.file_length AND journal_files.last_write_ticks = excluded.last_write_ticks AND (excluded.has_trophy_data & 1) = 0 AND (journal_files.has_trophy_data & 1) != 0
                        THEN journal_files.latest_utc_ticks ELSE excluded.latest_utc_ticks END,
                    jumps = CASE
                        WHEN journal_files.file_length = excluded.file_length AND journal_files.last_write_ticks = excluded.last_write_ticks AND (excluded.has_trophy_data & 1) = 0 AND (journal_files.has_trophy_data & 1) != 0
                        THEN journal_files.jumps ELSE excluded.jumps END,
                    total_ly = CASE
                        WHEN journal_files.file_length = excluded.file_length AND journal_files.last_write_ticks = excluded.last_write_ticks AND (excluded.has_trophy_data & 1) = 0 AND (journal_files.has_trophy_data & 1) != 0
                        THEN journal_files.total_ly ELSE excluded.total_ly END,
                    missions_completed = CASE
                        WHEN journal_files.file_length = excluded.file_length AND journal_files.last_write_ticks = excluded.last_write_ticks AND (excluded.has_trophy_data & 1) = 0 AND (journal_files.has_trophy_data & 1) != 0
                        THEN journal_files.missions_completed ELSE excluded.missions_completed END,
                    bounties_and_sales = CASE
                        WHEN journal_files.file_length = excluded.file_length AND journal_files.last_write_ticks = excluded.last_write_ticks AND (excluded.has_trophy_data & 1) = 0 AND (journal_files.has_trophy_data & 1) != 0
                        THEN journal_files.bounties_and_sales ELSE excluded.bounties_and_sales END,
                    organics_count = CASE
                        WHEN journal_files.file_length = excluded.file_length AND journal_files.last_write_ticks = excluded.last_write_ticks AND (excluded.has_trophy_data & 1) = 0 AND (journal_files.has_trophy_data & 1) != 0
                        THEN journal_files.organics_count ELSE excluded.organics_count END,
                    elw_bodies_json = CASE
                        WHEN journal_files.file_length = excluded.file_length AND journal_files.last_write_ticks = excluded.last_write_ticks AND (excluded.has_trophy_data & 1) = 0 AND (journal_files.has_trophy_data & 1) != 0
                        THEN journal_files.elw_bodies_json ELSE excluded.elw_bodies_json END,
                    ww_bodies_json = CASE
                        WHEN journal_files.file_length = excluded.file_length AND journal_files.last_write_ticks = excluded.last_write_ticks AND (excluded.has_trophy_data & 1) = 0 AND (journal_files.has_trophy_data & 1) != 0
                        THEN journal_files.ww_bodies_json ELSE excluded.ww_bodies_json END,
                    aw_bodies_json = CASE
                        WHEN journal_files.file_length = excluded.file_length AND journal_files.last_write_ticks = excluded.last_write_ticks AND (excluded.has_trophy_data & 1) = 0 AND (journal_files.has_trophy_data & 1) != 0
                        THEN journal_files.aw_bodies_json ELSE excluded.aw_bodies_json END,
                    unique_systems_json = CASE
                        WHEN journal_files.file_length = excluded.file_length AND journal_files.last_write_ticks = excluded.last_write_ticks AND (excluded.has_trophy_data & 1) = 0 AND (journal_files.has_trophy_data & 1) != 0
                        THEN journal_files.unique_systems_json ELSE excluded.unique_systems_json END,
                    max_jump_ly = CASE
                        WHEN journal_files.file_length = excluded.file_length AND journal_files.last_write_ticks = excluded.last_write_ticks AND (excluded.has_trophy_data & 2) = 0 AND (journal_files.has_trophy_data & 2) != 0
                        THEN journal_files.max_jump_ly ELSE excluded.max_jump_ly END,
                    max_jump_system = CASE
                        WHEN journal_files.file_length = excluded.file_length AND journal_files.last_write_ticks = excluded.last_write_ticks AND (excluded.has_trophy_data & 2) = 0 AND (journal_files.has_trophy_data & 2) != 0
                        THEN journal_files.max_jump_system ELSE excluded.max_jump_system END,
                    max_gravity_g = CASE
                        WHEN journal_files.file_length = excluded.file_length AND journal_files.last_write_ticks = excluded.last_write_ticks AND (excluded.has_trophy_data & 2) = 0 AND (journal_files.has_trophy_data & 2) != 0
                        THEN journal_files.max_gravity_g ELSE excluded.max_gravity_g END,
                    max_gravity_body = CASE
                        WHEN journal_files.file_length = excluded.file_length AND journal_files.last_write_ticks = excluded.last_write_ticks AND (excluded.has_trophy_data & 2) = 0 AND (journal_files.has_trophy_data & 2) != 0
                        THEN journal_files.max_gravity_body ELSE excluded.max_gravity_body END,
                    max_single_payout = CASE
                        WHEN journal_files.file_length = excluded.file_length AND journal_files.last_write_ticks = excluded.last_write_ticks AND (excluded.has_trophy_data & 2) = 0 AND (journal_files.has_trophy_data & 2) != 0
                        THEN journal_files.max_single_payout ELSE excluded.max_single_payout END,
                    max_payout_label = CASE
                        WHEN journal_files.file_length = excluded.file_length AND journal_files.last_write_ticks = excluded.last_write_ticks AND (excluded.has_trophy_data & 2) = 0 AND (journal_files.has_trophy_data & 2) != 0
                        THEN journal_files.max_payout_label ELSE excluded.max_payout_label END,
                    farthest_sol_ly = CASE
                        WHEN journal_files.file_length = excluded.file_length AND journal_files.last_write_ticks = excluded.last_write_ticks AND (excluded.has_trophy_data & 2) = 0 AND (journal_files.has_trophy_data & 2) != 0
                        THEN journal_files.farthest_sol_ly ELSE excluded.farthest_sol_ly END,
                    farthest_sol_system = CASE
                        WHEN journal_files.file_length = excluded.file_length AND journal_files.last_write_ticks = excluded.last_write_ticks AND (excluded.has_trophy_data & 2) = 0 AND (journal_files.has_trophy_data & 2) != 0
                        THEN journal_files.farthest_sol_system ELSE excluded.farthest_sol_system END,
                    system_visits_json = CASE
                        WHEN journal_files.file_length = excluded.file_length AND journal_files.last_write_ticks = excluded.last_write_ticks AND (excluded.has_trophy_data & 2) = 0 AND (journal_files.has_trophy_data & 2) != 0
                        THEN journal_files.system_visits_json ELSE excluded.system_visits_json END,
                    heatmap_cells_json = CASE
                        WHEN journal_files.file_length = excluded.file_length AND journal_files.last_write_ticks = excluded.last_write_ticks AND (excluded.has_trophy_data & 2) = 0 AND (journal_files.has_trophy_data & 2) != 0
                        THEN journal_files.heatmap_cells_json ELSE excluded.heatmap_cells_json END,
                    has_trophy_data = CASE
                        WHEN journal_files.file_length = excluded.file_length AND journal_files.last_write_ticks = excluded.last_write_ticks
                        THEN (journal_files.has_trophy_data | excluded.has_trophy_data)
                        ELSE excluded.has_trophy_data END;
                """;

            var pKey = cmd.Parameters.Add("@sourceKey", SqliteType.Text);
            var pFile = cmd.Parameters.Add("@fileName", SqliteType.Text);
            var pFid = cmd.Parameters.Add("@fid", SqliteType.Text);
            var pLen = cmd.Parameters.Add("@len", SqliteType.Integer);
            var pMtime = cmd.Parameters.Add("@mtime", SqliteType.Integer);
            var pEarliest = cmd.Parameters.Add("@earliest", SqliteType.Integer);
            var pLatest = cmd.Parameters.Add("@latest", SqliteType.Integer);
            var pJumps = cmd.Parameters.Add("@jumps", SqliteType.Integer);
            var pTotalLy = cmd.Parameters.Add("@totalLy", SqliteType.Real);
            var pMissions = cmd.Parameters.Add("@missions", SqliteType.Integer);
            var pBounties = cmd.Parameters.Add("@bounties", SqliteType.Integer);
            var pOrganics = cmd.Parameters.Add("@organics", SqliteType.Integer);
            var pElw = cmd.Parameters.Add("@elwJson", SqliteType.Text);
            var pWw = cmd.Parameters.Add("@wwJson", SqliteType.Text);
            var pAw = cmd.Parameters.Add("@awJson", SqliteType.Text);
            var pSys = cmd.Parameters.Add("@sysJson", SqliteType.Text);
            var pMaxJumpLy = cmd.Parameters.Add("@maxJumpLy", SqliteType.Real);
            var pMaxJumpSys = cmd.Parameters.Add("@maxJumpSys", SqliteType.Text);
            var pMaxGravG = cmd.Parameters.Add("@maxGravG", SqliteType.Real);
            var pMaxGravBody = cmd.Parameters.Add("@maxGravBody", SqliteType.Text);
            var pMaxPay = cmd.Parameters.Add("@maxPay", SqliteType.Integer);
            var pMaxPayLbl = cmd.Parameters.Add("@maxPayLbl", SqliteType.Text);
            var pFarSolLy = cmd.Parameters.Add("@farSolLy", SqliteType.Real);
            var pFarSolSys = cmd.Parameters.Add("@farSolSys", SqliteType.Text);
            var pVisits = cmd.Parameters.Add("@visitsJson", SqliteType.Text);
            var pHeat = cmd.Parameters.Add("@heatJson", SqliteType.Text);
            var pHasTrophy = cmd.Parameters.Add("@hasTrophy", SqliteType.Integer);
            cmd.Prepare();

            foreach (var e in entries)
            {
                if (string.IsNullOrWhiteSpace(e.SourceKey))
                    continue;
                pKey.Value = NormalizeSourceKey(e.SourceKey);
                pFile.Value = e.FileName ?? "";
                pFid.Value = e.CommanderFid ?? "";
                pLen.Value = e.FileLength;
                pMtime.Value = e.LastWriteUtcTicks;
                pEarliest.Value = e.EarliestUtcTicks.HasValue ? e.EarliestUtcTicks.Value : DBNull.Value;
                pLatest.Value = e.LatestUtcTicks.HasValue ? e.LatestUtcTicks.Value : DBNull.Value;
                pJumps.Value = e.Jumps;
                pTotalLy.Value = double.IsFinite(e.TotalLy) ? e.TotalLy : 0.0;
                pMissions.Value = e.MissionsCompleted;
                pBounties.Value = e.BountiesAndSales;
                pOrganics.Value = e.OrganicsCount;
                pElw.Value = e.ElwBodiesJson ?? "[]";
                pWw.Value = e.WwBodiesJson ?? "[]";
                pAw.Value = e.AwBodiesJson ?? "[]";
                pSys.Value = e.UniqueSystemsJson ?? "[]";
                pMaxJumpLy.Value = double.IsFinite(e.MaxJumpLy) ? e.MaxJumpLy : 0.0;
                pMaxJumpSys.Value = e.MaxJumpSystem ?? "";
                pMaxGravG.Value = double.IsFinite(e.MaxGravityG) ? e.MaxGravityG : 0.0;
                pMaxGravBody.Value = e.MaxGravityBody ?? "";
                pMaxPay.Value = e.MaxSinglePayout;
                pMaxPayLbl.Value = e.MaxPayoutLabel ?? "";
                pFarSolLy.Value = double.IsFinite(e.FarthestSolLy) ? e.FarthestSolLy : 0.0;
                pFarSolSys.Value = e.FarthestSolSystem ?? "";
                pVisits.Value = e.SystemVisitsJson ?? "{}";
                pHeat.Value = e.HeatmapCellsJson ?? "{}";
                pHasTrophy.Value = (e.HasExpeditionData ? 1 : 0) | (e.HasTrophyData ? 2 : 0);
                cmd.ExecuteNonQuery();
            }
        });
    }

    /// <summary>Returns the indexed journal row count and total SQLite database size in bytes.</summary>
    public (int FileCount, long DbBytes) GetStats()
    {
        var stats = _db.GetStats("journal_files");
        return ((int)Math.Min(int.MaxValue, stats.RowCount), stats.DatabaseBytes);
    }

    public void Dispose() => _db.Dispose();

    private static double ReadFiniteDouble(SqliteDataReader reader, int ordinal)
    {
        double val = reader.GetDouble(ordinal);
        return double.IsFinite(val) ? val : 0.0;
    }

    /// <summary>Helper serializing a string set to JSON.</summary>
    public static string SerializeStringSet(IEnumerable<string> values) =>
        JsonSerializer.Serialize(values);

    /// <summary>Helper deserializing a JSON string array into a case-insensitive <see cref="HashSet{T}"/>.</summary>
    public static HashSet<string> DeserializeStringSet(string? json)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json))
            return set;
        try
        {
            var items = JsonSerializer.Deserialize<List<string>>(json);
            if (items is not null)
            {
                foreach (string? item in items)
                {
                    if (!string.IsNullOrWhiteSpace(item))
                        set.Add(item);
                }
            }
        }
        catch
        {
            // Return empty set on corrupt row payload.
        }
        return set;
    }

    /// <summary>Helper serializing an integer dictionary to JSON.</summary>
    public static string SerializeIntMap(Dictionary<string, int> map) =>
        JsonSerializer.Serialize(map);

    /// <summary>Helper deserializing a JSON dictionary of string counts.</summary>
    public static Dictionary<string, int> DeserializeIntMap(string? json, StringComparer? comparer = null)
    {
        var result = new Dictionary<string, int>(comparer ?? StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json))
            return result;
        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, int>>(json);
            if (parsed is not null)
            {
                foreach (var kv in parsed)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value > 0)
                        result[kv.Key] = kv.Value;
                }
            }
        }
        catch
        {
            // Return empty map on corrupt row payload.
        }
        return result;
    }
}
