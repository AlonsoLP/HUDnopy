// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Storage/Sqlite/SchemaMigrations.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Versioned SQLite schema migration runner backed by PRAGMA user_version.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace HUDnopy.Storage.Sqlite;

/// <summary>
/// Represents a single forward-only SQLite schema migration step.
/// </summary>
public readonly record struct SqliteMigration(int Version, string Sql);

/// <summary>
/// Applies ordered, idempotent SQLite schema migrations atomically using <c>PRAGMA user_version</c>.
/// </summary>
public static class SchemaMigrations
{
    /// <summary>
    /// Reads the current <c>PRAGMA user_version</c> from <paramref name="connection"/>.
    /// </summary>
    public static int GetCurrentVersion(SqliteConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        object? result = cmd.ExecuteScalar();
        return result is null or DBNull
            ? 0
            : Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Executes every migration with a version strictly greater than the current <c>PRAGMA user_version</c>.
    /// Each step executes inside a transaction so partial schema changes never persist on error.
    /// </summary>
    public static int ApplyMigrations(SqliteConnection connection, IReadOnlyList<SqliteMigration> migrations)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(migrations);

        var seenVersions = new HashSet<int>(migrations.Count);
        var ordered = new List<SqliteMigration>(migrations.Count);
        foreach (var migration in migrations)
        {
            if (migration.Version <= 0)
                throw new ArgumentException($"Migration version must be positive (got {migration.Version}).", nameof(migrations));
            if (!seenVersions.Add(migration.Version))
                throw new ArgumentException($"Duplicate migration version {migration.Version}.", nameof(migrations));
            ordered.Add(migration);
        }
        ordered.Sort(static (a, b) => a.Version.CompareTo(b.Version));

        int current = GetCurrentVersion(connection);
        foreach (var migration in ordered)
        {
            if (migration.Version <= current)
                continue;

            using var tx = connection.BeginTransaction();
            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = migration.Sql;
                cmd.ExecuteNonQuery();
            }

            using (var verCmd = connection.CreateCommand())
            {
                verCmd.Transaction = tx;
                verCmd.CommandText = $"PRAGMA user_version = {migration.Version.ToString(CultureInfo.InvariantCulture)};";
                verCmd.ExecuteNonQuery();
            }

            tx.Commit();
            current = migration.Version;
        }

        return current;
    }
}
