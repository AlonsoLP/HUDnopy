// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Storage/Repositories/CommanderHistoryDatabase.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Shared per-commander SQLite WAL database (hudnopy-history.db)
//              storing tactical encounters, session ledger history, Buckyball
//              personal bests, combat post-mortems, and field notes.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using HUDnopy.Services;
using HUDnopy.Storage.Sqlite;
using Microsoft.Data.Sqlite;

namespace HUDnopy.Storage.Repositories;

/// <summary>
/// Manages the unified per-commander SQLite WAL history database (<c>hudnopy-history.db</c>)
/// and provides schema migrations plus non-destructive legacy JSON backup helpers.
/// </summary>
public sealed class CommanderHistoryDatabase : IDisposable
{
    public const string DatabaseFileName = "hudnopy-history.db";
    public const int CurrentSchemaVersion = 1;

    private static readonly IReadOnlyList<SqliteMigration> Migrations =
    [
        new(1, """
            CREATE TABLE IF NOT EXISTS legacy_migrations (
                store_key          TEXT PRIMARY KEY,
                source_file        TEXT NOT NULL,
                migrated_utc_ticks INTEGER NOT NULL,
                imported_rows      INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS tactical_encounters (
                pilot_key              TEXT PRIMARY KEY COLLATE NOCASE,
                pilot_name             TEXT NOT NULL,
                is_commander           INTEGER NOT NULL DEFAULT 0,
                last_ship              TEXT NOT NULL DEFAULT '',
                last_faction           TEXT NOT NULL DEFAULT '',
                last_system            TEXT NOT NULL DEFAULT '',
                times_seen             INTEGER NOT NULL DEFAULT 0,
                interdictions_by_pilot INTEGER NOT NULL DEFAULT 0,
                kills_of_pilot         INTEGER NOT NULL DEFAULT 0,
                watchlist_tag          TEXT NOT NULL DEFAULT '',
                watchlist_notes        TEXT NOT NULL DEFAULT '',
                first_seen_utc_ticks   INTEGER NOT NULL,
                last_seen_utc_ticks    INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_tactical_encounters_last_seen
                ON tactical_encounters (last_seen_utc_ticks DESC);
            CREATE INDEX IF NOT EXISTS idx_tactical_encounters_watchlist
                ON tactical_encounters (watchlist_tag)
                WHERE watchlist_tag <> '';

            CREATE TABLE IF NOT EXISTS session_ledger_history (
                id                       INTEGER PRIMARY KEY AUTOINCREMENT,
                started_utc_ticks        INTEGER NOT NULL,
                ended_utc_ticks          INTEGER NOT NULL,
                duration_minutes         REAL NOT NULL,
                total_net_credits        INTEGER NOT NULL,
                credits_per_hour         INTEGER NOT NULL,
                rare_materials_collected INTEGER NOT NULL,
                top_activity             TEXT NOT NULL DEFAULT 'General'
            );
            CREATE INDEX IF NOT EXISTS idx_session_ledger_ended
                ON session_ledger_history (ended_utc_ticks DESC, id DESC);

            CREATE TABLE IF NOT EXISTS buckyball_pbs (
                ship_key             TEXT NOT NULL,
                station_key          TEXT NOT NULL,
                ship_type            TEXT NOT NULL,
                station_type         TEXT NOT NULL,
                best_docking_seconds REAL NOT NULL,
                best_station_name    TEXT NOT NULL DEFAULT '—',
                best_system_name     TEXT NOT NULL DEFAULT '—',
                achieved_utc_ticks   INTEGER NOT NULL,
                PRIMARY KEY (ship_key, station_key)
            );

            CREATE TABLE IF NOT EXISTS combat_postmortem_reports (
                seq                    INTEGER PRIMARY KEY AUTOINCREMENT,
                recorded_utc_ticks     INTEGER NOT NULL,
                outcome                TEXT NOT NULL,
                system_name            TEXT NOT NULL,
                ship_name              TEXT NOT NULL,
                primary_attacker       TEXT NOT NULL,
                estimated_loss_credits INTEGER NOT NULL,
                payload_json           TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_combat_postmortem_recorded
                ON combat_postmortem_reports (recorded_utc_ticks DESC, seq DESC);

            CREATE TABLE IF NOT EXISTS field_notes (
                id                TEXT PRIMARY KEY COLLATE NOCASE,
                created_utc_ticks INTEGER NOT NULL,
                star_system       TEXT NOT NULL,
                body_name         TEXT NOT NULL DEFAULT '',
                latitude          REAL NULL,
                longitude         REAL NULL,
                note_text         TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_field_notes_created
                ON field_notes (created_utc_ticks DESC);
            CREATE INDEX IF NOT EXISTS idx_field_notes_system
                ON field_notes (star_system COLLATE NOCASE);
            """)
    ];

    /// <summary>Gets the underlying thread-safe SQLite WAL database handle.</summary>
    public HudnopyDatabase Database { get; }

    /// <summary>Gets the full filesystem path to this database file.</summary>
    public string DbPath => Database.DbPath;

    /// <summary>Opens or creates the commander history database at <paramref name="dbPath"/>.</summary>
    public CommanderHistoryDatabase(string dbPath, bool readOnly = false)
    {
        Database = new HudnopyDatabase(dbPath, Migrations, readOnly);
    }

    /// <summary>
    /// Resolves the SQLite database path corresponding to a legacy JSON file path.
    /// Canonical production filenames share <c>hudnopy-history.db</c> in the same directory;
    /// custom test filenames map to a dedicated sibling <c>.db</c> file to avoid collisions.
    /// </summary>
    public static string ResolveDatabasePath(string legacyJsonPath, string canonicalJsonFileName)
    {
        string fullPath = Path.GetFullPath(legacyJsonPath);
        string dir = Path.GetDirectoryName(fullPath) ?? ".";
        string fileName = Path.GetFileName(fullPath);
        if (string.Equals(fileName, canonicalJsonFileName, StringComparison.OrdinalIgnoreCase))
            return Path.Combine(dir, DatabaseFileName);

        string stem = Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrWhiteSpace(stem))
            stem = "hudnopy-history";
        return Path.Combine(dir, stem + ".db");
    }

    /// <summary>Records a completed legacy JSON import inside the active write transaction.</summary>
    public void RecordLegacyMigration(
        SqliteConnection conn,
        SqliteTransaction tx,
        string storeKey,
        string sourceFile,
        int importedRows)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR REPLACE INTO legacy_migrations (store_key, source_file, migrated_utc_ticks, imported_rows)
            VALUES (@key, @src, @ticks, @rows);
            """;
        cmd.Parameters.AddWithValue("@key", storeKey);
        cmd.Parameters.AddWithValue("@src", sourceFile);
        cmd.Parameters.AddWithValue("@ticks", DateTimeOffset.UtcNow.UtcTicks);
        cmd.Parameters.AddWithValue("@rows", importedRows);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Checks whether a legacy JSON migration marker has already been recorded for <paramref name="storeKey"/>.</summary>
    public bool HasRecordedMigration(string storeKey)
    {
        return Database.WithRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM legacy_migrations WHERE store_key = @key LIMIT 1);";
            cmd.Parameters.AddWithValue("@key", storeKey);
            return Convert.ToInt64(cmd.ExecuteScalar()) != 0;
        });
    }

    /// <summary>
    /// Safely renames a migrated legacy JSON file to <c>.json.bak</c>.
    /// Must be called only after the SQLite transaction has committed.
    /// </summary>
    public static void BackupMigratedJsonFile(string legacyJsonPath)
    {
        try
        {
            if (File.Exists(legacyJsonPath))
                File.Move(legacyJsonPath, legacyJsonPath + ".bak", overwrite: true);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("CommanderHistoryDb", $"Failed backing up migrated file '{legacyJsonPath}': {ex.Message}");
        }
    }

    /// <summary>Converts stored UTC ticks safely into a UTC <see cref="DateTimeOffset"/>.</summary>
    internal static DateTimeOffset TicksToUtcDateTimeOffset(long ticks)
    {
        long clamped = Math.Clamp(ticks, DateTimeOffset.MinValue.UtcTicks, DateTimeOffset.MaxValue.UtcTicks);
        return new DateTimeOffset(clamped, TimeSpan.Zero);
    }

    /// <summary>Releases pooled SQLite connections for this database file immediately.</summary>
    public void Dispose() => Database.Dispose();
}
