// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Storage/Repositories/TacticalEncounterRepository.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: SQLite repository for tactical pilot encounters and watchlist tags.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using HUDnopy.Models;
using Microsoft.Data.Sqlite;

namespace HUDnopy.Storage.Repositories;

/// <summary>
/// Persists and queries <see cref="TacticalEncounterRecord"/> entries inside
/// <see cref="CommanderHistoryDatabase"/>.
/// </summary>
public sealed class TacticalEncounterRepository
{
    public const string StoreKey = "tactical_encounters";

    private readonly CommanderHistoryDatabase _db;

    /// <summary>Creates a repository backed by <paramref name="db"/>.</summary>
    public TacticalEncounterRepository(CommanderHistoryDatabase db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    /// <summary>Returns whether at least one encounter row exists in SQLite.</summary>
    public bool HasAnyRows()
    {
        return _db.Database.WithRead(static conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM tactical_encounters LIMIT 1);";
            return Convert.ToInt64(cmd.ExecuteScalar()) != 0;
        });
    }

    /// <summary>Returns the total count of stored encounter records.</summary>
    public int GetCount()
    {
        return _db.Database.WithRead(static conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM tactical_encounters;";
            return Convert.ToInt32(cmd.ExecuteScalar());
        });
    }

    /// <summary>Loads encounter records ordered by most recently seen first.</summary>
    public List<TacticalEncounterRecord> LoadAll(int maxEntries = 50_000)
    {
        int limit = Math.Max(1, maxEntries);
        return _db.Database.WithRead(conn =>
        {
            var list = new List<TacticalEncounterRecord>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT pilot_name, is_commander, last_ship, last_faction, last_system,
                       times_seen, interdictions_by_pilot, kills_of_pilot,
                       watchlist_tag, watchlist_notes, first_seen_utc_ticks, last_seen_utc_ticks
                FROM tactical_encounters
                ORDER BY last_seen_utc_ticks DESC
                LIMIT @limit;
                """;
            cmd.Parameters.AddWithValue("@limit", limit);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new TacticalEncounterRecord
                {
                    PilotName = reader.GetString(0),
                    IsCommander = reader.GetInt64(1) != 0,
                    LastShip = reader.GetString(2),
                    LastFaction = reader.GetString(3),
                    LastSystem = reader.GetString(4),
                    TimesSeen = reader.GetInt32(5),
                    InterdictionsByPilot = reader.GetInt32(6),
                    KillsOfPilot = reader.GetInt32(7),
                    WatchlistTag = reader.GetString(8),
                    WatchlistNotes = reader.GetString(9),
                    FirstSeenUtc = CommanderHistoryDatabase.TicksToUtcDateTimeOffset(reader.GetInt64(10)),
                    LastSeenUtc = CommanderHistoryDatabase.TicksToUtcDateTimeOffset(reader.GetInt64(11))
                });
            }
            return list;
        });
    }

    /// <summary>Atomically replaces all stored encounters with <paramref name="records"/>.</summary>
    public void ReplaceAll(IEnumerable<TacticalEncounterRecord> records, string? recordLegacyMigrationFromFile = null)
    {
        ArgumentNullException.ThrowIfNull(records);
        _db.Database.WithWrite((conn, tx) =>
        {
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM tactical_encounters;";
                del.ExecuteNonQuery();
            }

            using var ins = CreateUpsertCommand(conn, tx);
            int count = 0;
            foreach (var rec in records)
            {
                if (rec is null || string.IsNullOrWhiteSpace(rec.PilotName))
                    continue;
                BindRecord(ins, rec);
                ins.ExecuteNonQuery();
                count++;
            }

            if (recordLegacyMigrationFromFile is not null)
                _db.RecordLegacyMigration(conn, tx, StoreKey, recordLegacyMigrationFromFile, count);
        });
    }

    /// <summary>Inserts or updates a single encounter record.</summary>
    public void Upsert(TacticalEncounterRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (string.IsNullOrWhiteSpace(record.PilotName))
            return;

        _db.Database.WithWrite((conn, tx) =>
        {
            using var cmd = CreateUpsertCommand(conn, tx);
            BindRecord(cmd, record);
            cmd.ExecuteNonQuery();
        });
    }

    private static SqliteCommand CreateUpsertCommand(SqliteConnection conn, SqliteTransaction tx)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR REPLACE INTO tactical_encounters (
                pilot_key, pilot_name, is_commander, last_ship, last_faction, last_system,
                times_seen, interdictions_by_pilot, kills_of_pilot,
                watchlist_tag, watchlist_notes, first_seen_utc_ticks, last_seen_utc_ticks
            ) VALUES (
                @key, @name, @isCmdr, @ship, @faction, @system,
                @seen, @interdictions, @kills,
                @tag, @notes, @firstTicks, @lastTicks
            );
            """;
        cmd.Parameters.Add("@key", SqliteType.Text);
        cmd.Parameters.Add("@name", SqliteType.Text);
        cmd.Parameters.Add("@isCmdr", SqliteType.Integer);
        cmd.Parameters.Add("@ship", SqliteType.Text);
        cmd.Parameters.Add("@faction", SqliteType.Text);
        cmd.Parameters.Add("@system", SqliteType.Text);
        cmd.Parameters.Add("@seen", SqliteType.Integer);
        cmd.Parameters.Add("@interdictions", SqliteType.Integer);
        cmd.Parameters.Add("@kills", SqliteType.Integer);
        cmd.Parameters.Add("@tag", SqliteType.Text);
        cmd.Parameters.Add("@notes", SqliteType.Text);
        cmd.Parameters.Add("@firstTicks", SqliteType.Integer);
        cmd.Parameters.Add("@lastTicks", SqliteType.Integer);
        cmd.Prepare();
        return cmd;
    }

    private static void BindRecord(SqliteCommand cmd, TacticalEncounterRecord rec)
    {
        string trimmed = rec.PilotName.Trim();
        cmd.Parameters["@key"].Value = trimmed;
        cmd.Parameters["@name"].Value = trimmed;
        cmd.Parameters["@isCmdr"].Value = rec.IsCommander ? 1 : 0;
        cmd.Parameters["@ship"].Value = rec.LastShip ?? "";
        cmd.Parameters["@faction"].Value = rec.LastFaction ?? "";
        cmd.Parameters["@system"].Value = rec.LastSystem ?? "";
        cmd.Parameters["@seen"].Value = Math.Max(0, rec.TimesSeen);
        cmd.Parameters["@interdictions"].Value = Math.Max(0, rec.InterdictionsByPilot);
        cmd.Parameters["@kills"].Value = Math.Max(0, rec.KillsOfPilot);
        cmd.Parameters["@tag"].Value = rec.WatchlistTag ?? "";
        cmd.Parameters["@notes"].Value = rec.WatchlistNotes ?? "";
        cmd.Parameters["@firstTicks"].Value = rec.FirstSeenUtc.UtcTicks;
        cmd.Parameters["@lastTicks"].Value = rec.LastSeenUtc.UtcTicks;
    }
}
