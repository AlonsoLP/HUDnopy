// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Storage/Repositories/SessionLedgerRepository.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: SQLite repository for archived session ledger profitability history.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using HUDnopy.Models;
using Microsoft.Data.Sqlite;

namespace HUDnopy.Storage.Repositories;

/// <summary>
/// Persists archived <see cref="SessionLedgerHistoryEntry"/> rows inside
/// <see cref="CommanderHistoryDatabase"/> without dropping sessions after the 30-row UI window.
/// </summary>
public sealed class SessionLedgerRepository
{
    public const string StoreKey = "session_ledger_history";
    public const int MaxPersistedSessions = 5000;

    private readonly CommanderHistoryDatabase _db;

    /// <summary>Creates a repository backed by <paramref name="db"/>.</summary>
    public SessionLedgerRepository(CommanderHistoryDatabase db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    /// <summary>Returns whether at least one archived session exists in SQLite.</summary>
    public bool HasAnyRows()
    {
        return _db.Database.WithRead(static conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM session_ledger_history LIMIT 1);";
            return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
        });
    }

    /// <summary>Returns the total count of archived sessions stored in SQLite.</summary>
    public int GetCount()
    {
        return _db.Database.WithRead(static conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM session_ledger_history;";
            return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        });
    }

    /// <summary>
    /// Loads the most recent <paramref name="maxSessions"/> entries ordered chronologically
    /// (oldest first, newest last) to match the ledger's in-memory list semantics.
    /// </summary>
    public List<SessionLedgerHistoryEntry> LoadHistory(int maxSessions = MaxPersistedSessions)
    {
        int limit = Math.Clamp(maxSessions, 1, MaxPersistedSessions);
        return _db.Database.WithRead(conn =>
        {
            var list = new List<SessionLedgerHistoryEntry>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT started_utc_ticks, ended_utc_ticks, duration_minutes,
                       total_net_credits, credits_per_hour, rare_materials_collected, top_activity
                FROM (
                    SELECT id, started_utc_ticks, ended_utc_ticks, duration_minutes,
                           total_net_credits, credits_per_hour, rare_materials_collected, top_activity
                    FROM session_ledger_history
                    ORDER BY ended_utc_ticks DESC, id DESC
                    LIMIT @limit
                )
                ORDER BY ended_utc_ticks ASC, id ASC;
                """;
            cmd.Parameters.AddWithValue("@limit", limit);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                double dur = reader.GetDouble(2);
                list.Add(new SessionLedgerHistoryEntry
                {
                    StartedAtUtc = CommanderHistoryDatabase.TicksToUtcDateTimeOffset(reader.GetInt64(0)),
                    EndedAtUtc = CommanderHistoryDatabase.TicksToUtcDateTimeOffset(reader.GetInt64(1)),
                    DurationMinutes = double.IsFinite(dur) ? Math.Max(0.0, dur) : 0.0,
                    TotalNetCredits = reader.GetInt64(3),
                    CreditsPerHour = reader.GetInt64(4),
                    RareMaterialsCollected = Math.Max(0, reader.GetInt32(5)),
                    TopActivity = reader.GetString(6)
                });
            }
            return list;
        });
    }

    /// <summary>Appends a single archived session entry and trims rows beyond <see cref="MaxPersistedSessions"/>.</summary>
    public void AppendSession(SessionLedgerHistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _db.Database.WithWrite((conn, tx) =>
        {
            using (var ins = CreateInsertCommand(conn, tx))
            {
                BindEntry(ins, entry);
                ins.ExecuteNonQuery();
            }

            TrimExcessLocked(conn, tx);
        });
    }

    /// <summary>Atomically replaces all stored session history entries with <paramref name="entries"/>.</summary>
    public void ReplaceAll(IEnumerable<SessionLedgerHistoryEntry> entries, string? recordLegacyMigrationFromFile = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        _db.Database.WithWrite((conn, tx) =>
        {
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM session_ledger_history;";
                del.ExecuteNonQuery();
            }

            using var ins = CreateInsertCommand(conn, tx);
            int count = 0;
            foreach (var entry in entries)
            {
                if (entry is null)
                    continue;
                BindEntry(ins, entry);
                ins.ExecuteNonQuery();
                count++;
            }

            TrimExcessLocked(conn, tx);

            if (recordLegacyMigrationFromFile is not null)
                _db.RecordLegacyMigration(conn, tx, StoreKey, recordLegacyMigrationFromFile, Math.Min(count, MaxPersistedSessions));
        });
    }

    private static void TrimExcessLocked(SqliteConnection conn, SqliteTransaction tx)
    {
        using var trim = conn.CreateCommand();
        trim.Transaction = tx;
        trim.CommandText = """
            DELETE FROM session_ledger_history
            WHERE id NOT IN (
                SELECT id FROM session_ledger_history
                ORDER BY ended_utc_ticks DESC, id DESC
                LIMIT @maxRows
            );
            """;
        trim.Parameters.AddWithValue("@maxRows", MaxPersistedSessions);
        trim.ExecuteNonQuery();
    }

    private static SqliteCommand CreateInsertCommand(SqliteConnection conn, SqliteTransaction tx)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO session_ledger_history (
                started_utc_ticks, ended_utc_ticks, duration_minutes,
                total_net_credits, credits_per_hour, rare_materials_collected, top_activity
            ) VALUES (
                @startTicks, @endTicks, @duration,
                @netCredits, @crPerHour, @rareMats, @topActivity
            );
            """;
        cmd.Parameters.Add("@startTicks", SqliteType.Integer);
        cmd.Parameters.Add("@endTicks", SqliteType.Integer);
        cmd.Parameters.Add("@duration", SqliteType.Real);
        cmd.Parameters.Add("@netCredits", SqliteType.Integer);
        cmd.Parameters.Add("@crPerHour", SqliteType.Integer);
        cmd.Parameters.Add("@rareMats", SqliteType.Integer);
        cmd.Parameters.Add("@topActivity", SqliteType.Text);
        cmd.Prepare();
        return cmd;
    }

    private static void BindEntry(SqliteCommand cmd, SessionLedgerHistoryEntry entry)
    {
        var start = entry.StartedAtUtc == default ? DateTimeOffset.UtcNow : entry.StartedAtUtc.ToUniversalTime();
        var end = entry.EndedAtUtc == default ? DateTimeOffset.UtcNow : entry.EndedAtUtc.ToUniversalTime();
        double dur = double.IsFinite(entry.DurationMinutes) ? Math.Max(0.0, entry.DurationMinutes) : 0.0;

        cmd.Parameters["@startTicks"].Value = start.UtcTicks;
        cmd.Parameters["@endTicks"].Value = end.UtcTicks;
        cmd.Parameters["@duration"].Value = dur;
        cmd.Parameters["@netCredits"].Value = entry.TotalNetCredits;
        cmd.Parameters["@crPerHour"].Value = entry.CreditsPerHour;
        cmd.Parameters["@rareMats"].Value = Math.Max(0, entry.RareMaterialsCollected);
        cmd.Parameters["@topActivity"].Value = string.IsNullOrWhiteSpace(entry.TopActivity) ? "General" : entry.TopActivity.Trim();
    }
}
