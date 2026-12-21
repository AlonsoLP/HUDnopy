// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Storage/Repositories/CommanderHistoryRepository.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: SQLite repository covering Buckyball docking personal bests,
//              combat post-mortem reports, and commander field notes.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using HUDnopy.Models;
using HUDnopy.Services;
using Microsoft.Data.Sqlite;

namespace HUDnopy.Storage.Repositories;

/// <summary>
/// Persists Buckyball docking personal bests, combat post-mortem reports, and field notes
/// inside <see cref="CommanderHistoryDatabase"/>.
/// </summary>
public sealed class CommanderHistoryRepository
{
    public const string BuckyballStoreKey = "buckyball_pbs";
    public const string CombatPostMortemStoreKey = "combat_postmortem_reports";
    public const string FieldNotesStoreKey = "field_notes";

    private static readonly JsonSerializerOptions JsonOptions = new();

    private readonly CommanderHistoryDatabase _db;

    /// <summary>Creates a repository backed by <paramref name="db"/>.</summary>
    public CommanderHistoryRepository(CommanderHistoryDatabase db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    // -------------------------------------------------------------------------
    // Buckyball Docking Personal Bests
    // -------------------------------------------------------------------------

    /// <summary>Returns whether at least one Buckyball personal best row exists.</summary>
    public bool HasAnyBuckyballPbs() => TableHasRows("buckyball_pbs");

    /// <summary>Loads all stored docking personal best records.</summary>
    public List<DockingPersonalBest> LoadBuckyballPbs()
    {
        return _db.Database.WithRead(static conn =>
        {
            var list = new List<DockingPersonalBest>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT ship_type, station_type, best_station_name, best_system_name,
                       best_docking_seconds, achieved_utc_ticks
                FROM buckyball_pbs
                ORDER BY ship_type ASC, station_type ASC;
                """;

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                double secs = reader.GetDouble(4);
                if (!double.IsFinite(secs) || secs <= 0)
                    continue;

                list.Add(new DockingPersonalBest(
                    ShipType: reader.GetString(0),
                    StationType: reader.GetString(1),
                    BestStationName: reader.GetString(2),
                    BestSystemName: reader.GetString(3),
                    BestDockingSeconds: secs,
                    AchievedUtc: CommanderHistoryDatabase.TicksToUtcDateTimeOffset(reader.GetInt64(5))));
            }
            return list;
        });
    }

    /// <summary>Atomically replaces all stored Buckyball docking personal bests.</summary>
    public void ReplaceAllBuckyballPbs(IEnumerable<DockingPersonalBest> items, string? recordLegacyMigrationFromFile = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        _db.Database.WithWrite((conn, tx) =>
        {
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM buckyball_pbs;";
                del.ExecuteNonQuery();
            }

            using var ins = CreateBuckyballUpsertCommand(conn, tx);
            int count = 0;
            foreach (var item in items)
            {
                if (item is null ||
                    string.IsNullOrWhiteSpace(item.ShipType) ||
                    string.IsNullOrWhiteSpace(item.StationType) ||
                    !double.IsFinite(item.BestDockingSeconds) ||
                    item.BestDockingSeconds <= 0)
                {
                    continue;
                }

                BindBuckyballPb(ins, item);
                ins.ExecuteNonQuery();
                count++;
            }

            if (recordLegacyMigrationFromFile is not null)
                _db.RecordLegacyMigration(conn, tx, BuckyballStoreKey, recordLegacyMigrationFromFile, count);
        });
    }

    /// <summary>Inserts or updates a single Buckyball docking personal best.</summary>
    public void UpsertBuckyballPb(DockingPersonalBest item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (string.IsNullOrWhiteSpace(item.ShipType) ||
            string.IsNullOrWhiteSpace(item.StationType) ||
            !double.IsFinite(item.BestDockingSeconds) ||
            item.BestDockingSeconds <= 0)
        {
            return;
        }

        _db.Database.WithWrite((conn, tx) =>
        {
            using var cmd = CreateBuckyballUpsertCommand(conn, tx);
            BindBuckyballPb(cmd, item);
            cmd.ExecuteNonQuery();
        });
    }

    private static SqliteCommand CreateBuckyballUpsertCommand(SqliteConnection conn, SqliteTransaction tx)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR REPLACE INTO buckyball_pbs (
                ship_key, station_key, ship_type, station_type,
                best_docking_seconds, best_station_name, best_system_name, achieved_utc_ticks
            ) VALUES (
                @shipKey, @stationKey, @shipType, @stationType,
                @bestSecs, @stationName, @systemName, @achievedTicks
            );
            """;
        cmd.Parameters.Add("@shipKey", SqliteType.Text);
        cmd.Parameters.Add("@stationKey", SqliteType.Text);
        cmd.Parameters.Add("@shipType", SqliteType.Text);
        cmd.Parameters.Add("@stationType", SqliteType.Text);
        cmd.Parameters.Add("@bestSecs", SqliteType.Real);
        cmd.Parameters.Add("@stationName", SqliteType.Text);
        cmd.Parameters.Add("@systemName", SqliteType.Text);
        cmd.Parameters.Add("@achievedTicks", SqliteType.Integer);
        cmd.Prepare();
        return cmd;
    }

    private static void BindBuckyballPb(SqliteCommand cmd, DockingPersonalBest item)
    {
        string ship = item.ShipType.Trim();
        string station = item.StationType.Trim();
        cmd.Parameters["@shipKey"].Value = ship.ToUpperInvariant();
        cmd.Parameters["@stationKey"].Value = station.ToUpperInvariant();
        cmd.Parameters["@shipType"].Value = ship;
        cmd.Parameters["@stationType"].Value = station;
        cmd.Parameters["@bestSecs"].Value = item.BestDockingSeconds;
        cmd.Parameters["@stationName"].Value = string.IsNullOrWhiteSpace(item.BestStationName) ? "—" : item.BestStationName.Trim();
        cmd.Parameters["@systemName"].Value = string.IsNullOrWhiteSpace(item.BestSystemName) ? "—" : item.BestSystemName.Trim();
        cmd.Parameters["@achievedTicks"].Value = item.AchievedUtc.UtcTicks;
    }

    // -------------------------------------------------------------------------
    // Combat Post-Mortem Reports
    // -------------------------------------------------------------------------

    /// <summary>Returns whether at least one combat post-mortem report exists.</summary>
    public bool HasAnyCombatPostMortems() => TableHasRows("combat_postmortem_reports");

    /// <summary>
    /// Loads up to <paramref name="maxReports"/> post-mortem reports preserving insertion order
    /// (newest report first at index 0).
    /// </summary>
    public List<CombatPostMortemReport> LoadCombatPostMortems(int maxReports)
    {
        int limit = Math.Max(1, maxReports);
        return _db.Database.WithRead(conn =>
        {
            var list = new List<CombatPostMortemReport>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT payload_json
                FROM combat_postmortem_reports
                ORDER BY seq ASC
                LIMIT @limit;
                """;
            cmd.Parameters.AddWithValue("@limit", limit);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                try
                {
                    string json = reader.GetString(0);
                    var raw = JsonSerializer.Deserialize<CombatPostMortemReport>(json, JsonOptions);
                    if (raw is null)
                        continue;
                    list.Add(SanitizePostMortem(raw));
                }
                catch (Exception ex)
                {
                    AppDiagnosticsLogger.Warn("CombatPostMortem", $"Skipping corrupt SQLite post-mortem row: {ex.Message}");
                }
            }
            return list;
        });
    }

    /// <summary>Atomically replaces all stored combat post-mortem reports.</summary>
    public void ReplaceAllCombatPostMortems(IEnumerable<CombatPostMortemReport> reports, string? recordLegacyMigrationFromFile = null)
    {
        ArgumentNullException.ThrowIfNull(reports);
        _db.Database.WithWrite((conn, tx) =>
        {
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM combat_postmortem_reports;";
                del.ExecuteNonQuery();
            }

            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO combat_postmortem_reports (
                    recorded_utc_ticks, outcome, system_name, ship_name,
                    primary_attacker, estimated_loss_credits, payload_json
                ) VALUES (
                    @ticks, @outcome, @system, @ship,
                    @attacker, @loss, @payload
                );
                """;
            ins.Parameters.Add("@ticks", SqliteType.Integer);
            ins.Parameters.Add("@outcome", SqliteType.Text);
            ins.Parameters.Add("@system", SqliteType.Text);
            ins.Parameters.Add("@ship", SqliteType.Text);
            ins.Parameters.Add("@attacker", SqliteType.Text);
            ins.Parameters.Add("@loss", SqliteType.Integer);
            ins.Parameters.Add("@payload", SqliteType.Text);
            ins.Prepare();

            int count = 0;
            foreach (var report in reports)
            {
                if (report is null)
                    continue;
                var clean = SanitizePostMortem(report);
                ins.Parameters["@ticks"].Value = clean.TimestampUtc.UtcTicks;
                ins.Parameters["@outcome"].Value = clean.Outcome;
                ins.Parameters["@system"].Value = clean.SystemName;
                ins.Parameters["@ship"].Value = clean.ShipName;
                ins.Parameters["@attacker"].Value = clean.PrimaryAttacker;
                ins.Parameters["@loss"].Value = clean.EstimatedLossCredits;
                ins.Parameters["@payload"].Value = JsonSerializer.Serialize(clean, JsonOptions);
                ins.ExecuteNonQuery();
                count++;
            }

            if (recordLegacyMigrationFromFile is not null)
                _db.RecordLegacyMigration(conn, tx, CombatPostMortemStoreKey, recordLegacyMigrationFromFile, count);
        });
    }

    private static CombatPostMortemReport SanitizePostMortem(CombatPostMortemReport r)
    {
        double? shieldSec = r.ShieldSurvivalSeconds is double ds && double.IsFinite(ds) && ds >= 0 ? ds : null;
        var failed = r.FailedModulesOrder is null
            ? new List<string>()
            : r.FailedModulesOrder.Where(static m => !string.IsNullOrWhiteSpace(m)).ToList();
        var tl = r.Timeline is null
            ? new List<CombatTimelineEntry>()
            : r.Timeline.Where(static t => t is not null).ToList();
        return r with
        {
            Outcome = string.IsNullOrWhiteSpace(r.Outcome) ? "Incident" : r.Outcome,
            SystemName = string.IsNullOrWhiteSpace(r.SystemName) ? "—" : r.SystemName,
            ShipName = string.IsNullOrWhiteSpace(r.ShipName) ? "—" : r.ShipName,
            ShipType = r.ShipType ?? "",
            PrimaryAttacker = string.IsNullOrWhiteSpace(r.PrimaryAttacker) ? "Unknown Hostile" : r.PrimaryAttacker,
            ShieldSurvivalSeconds = shieldSec,
            FailedModulesOrder = failed,
            EstimatedLossCredits = Math.Max(0, r.EstimatedLossCredits),
            RebuyCostCredits = Math.Max(0, r.RebuyCostCredits),
            LostCartographyCredits = Math.Max(0, r.LostCartographyCredits),
            LostExobiologyCredits = Math.Max(0, r.LostExobiologyCredits),
            LostBountiesCredits = Math.Max(0, r.LostBountiesCredits),
            Timeline = tl
        };
    }

    // -------------------------------------------------------------------------
    // Field Notes
    // -------------------------------------------------------------------------

    /// <summary>Returns whether at least one field note exists.</summary>
    public bool HasAnyFieldNotes() => TableHasRows("field_notes");

    /// <summary>Loads field notes ordered newest first.</summary>
    public List<FieldNotePersistedItem> LoadFieldNotes(int maxNotes)
    {
        int limit = Math.Max(1, maxNotes);
        return _db.Database.WithRead(conn =>
        {
            var list = new List<FieldNotePersistedItem>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, created_utc_ticks, star_system, body_name, latitude, longitude, note_text
                FROM field_notes
                ORDER BY created_utc_ticks DESC
                LIMIT @limit;
                """;
            cmd.Parameters.AddWithValue("@limit", limit);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                double? lat = reader.IsDBNull(4) ? null : reader.GetDouble(4);
                double? lon = reader.IsDBNull(5) ? null : reader.GetDouble(5);
                if (lat is double la && !double.IsFinite(la)) lat = null;
                if (lon is double lo && !double.IsFinite(lo)) lon = null;

                list.Add(new FieldNotePersistedItem
                {
                    Id = reader.GetString(0),
                    CreatedUtc = CommanderHistoryDatabase.TicksToUtcDateTimeOffset(reader.GetInt64(1)),
                    StarSystem = reader.GetString(2),
                    BodyName = reader.GetString(3),
                    Latitude = lat,
                    Longitude = lon,
                    NoteText = reader.GetString(6)
                });
            }
            return list;
        });
    }

    /// <summary>Inserts or updates a single field note and trims oldest rows beyond <paramref name="maxNotes"/>.</summary>
    public void InsertFieldNote(FieldNotePersistedItem item, int maxNotes)
    {
        ArgumentNullException.ThrowIfNull(item);
        int limit = Math.Max(1, maxNotes);
        _db.Database.WithWrite((conn, tx) =>
        {
            using (var cmd = CreateFieldNoteUpsertCommand(conn, tx))
            {
                BindFieldNote(cmd, item);
                cmd.ExecuteNonQuery();
            }

            using var trim = conn.CreateCommand();
            trim.Transaction = tx;
            trim.CommandText = """
                DELETE FROM field_notes
                WHERE id NOT IN (
                    SELECT id FROM field_notes
                    ORDER BY created_utc_ticks DESC
                    LIMIT @maxRows
                );
                """;
            trim.Parameters.AddWithValue("@maxRows", limit);
            trim.ExecuteNonQuery();
        });
    }

    /// <summary>Deletes a single field note by ID and returns whether a row was removed.</summary>
    public bool DeleteFieldNote(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        return _db.Database.WithWrite((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM field_notes WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", id.Trim());
            return cmd.ExecuteNonQuery() > 0;
        });
    }

    /// <summary>Atomically replaces all stored field notes, trimming to the newest <paramref name="maxNotes"/> rows.</summary>
    public void ReplaceAllFieldNotes(
        IEnumerable<FieldNotePersistedItem> notes,
        string? recordLegacyMigrationFromFile = null,
        int maxNotes = 500)
    {
        ArgumentNullException.ThrowIfNull(notes);
        int limit = Math.Max(1, maxNotes);
        _db.Database.WithWrite((conn, tx) =>
        {
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM field_notes;";
                del.ExecuteNonQuery();
            }

            using var ins = CreateFieldNoteUpsertCommand(conn, tx);
            int count = 0;
            foreach (var note in notes)
            {
                if (note is null || string.IsNullOrWhiteSpace(note.NoteText))
                    continue;
                BindFieldNote(ins, note);
                ins.ExecuteNonQuery();
                count++;
            }

            if (count > limit)
            {
                using var trim = conn.CreateCommand();
                trim.Transaction = tx;
                trim.CommandText = """
                    DELETE FROM field_notes
                    WHERE id NOT IN (
                        SELECT id FROM field_notes
                        ORDER BY created_utc_ticks DESC
                        LIMIT @maxRows
                    );
                    """;
                trim.Parameters.AddWithValue("@maxRows", limit);
                trim.ExecuteNonQuery();
            }

            if (recordLegacyMigrationFromFile is not null)
            {
                using var countCmd = conn.CreateCommand();
                countCmd.Transaction = tx;
                countCmd.CommandText = "SELECT COUNT(*) FROM field_notes;";
                int persistedCount = Convert.ToInt32(countCmd.ExecuteScalar());
                _db.RecordLegacyMigration(conn, tx, FieldNotesStoreKey, recordLegacyMigrationFromFile, persistedCount);
            }
        });
    }

    private static SqliteCommand CreateFieldNoteUpsertCommand(SqliteConnection conn, SqliteTransaction tx)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR REPLACE INTO field_notes (
                id, created_utc_ticks, star_system, body_name, latitude, longitude, note_text
            ) VALUES (
                @id, @ticks, @system, @body, @lat, @lon, @text
            );
            """;
        cmd.Parameters.Add("@id", SqliteType.Text);
        cmd.Parameters.Add("@ticks", SqliteType.Integer);
        cmd.Parameters.Add("@system", SqliteType.Text);
        cmd.Parameters.Add("@body", SqliteType.Text);
        cmd.Parameters.Add("@lat", SqliteType.Real);
        cmd.Parameters.Add("@lon", SqliteType.Real);
        cmd.Parameters.Add("@text", SqliteType.Text);
        cmd.Prepare();
        return cmd;
    }

    private static void BindFieldNote(SqliteCommand cmd, FieldNotePersistedItem note)
    {
        cmd.Parameters["@id"].Value = string.IsNullOrWhiteSpace(note.Id) ? Guid.NewGuid().ToString("N")[..12] : note.Id.Trim();
        cmd.Parameters["@ticks"].Value = note.CreatedUtc.UtcTicks;
        cmd.Parameters["@system"].Value = string.IsNullOrWhiteSpace(note.StarSystem) ? "Unknown System" : note.StarSystem.Trim();
        cmd.Parameters["@body"].Value = note.BodyName ?? "";
        cmd.Parameters["@lat"].Value = note.Latitude is double la && double.IsFinite(la) ? la : DBNull.Value;
        cmd.Parameters["@lon"].Value = note.Longitude is double lo && double.IsFinite(lo) ? lo : DBNull.Value;
        cmd.Parameters["@text"].Value = note.NoteText;
    }

    private bool TableHasRows(string tableName)
    {
        return _db.Database.WithRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT EXISTS(SELECT 1 FROM \"{tableName}\" LIMIT 1);";
            return Convert.ToInt64(cmd.ExecuteScalar()) != 0;
        });
    }
}
