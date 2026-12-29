// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Storage/Sqlite/HudnopyDatabase.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Lightweight thread-safe SQLite WAL database wrapper with connection pooling.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using HUDnopy.Models;
using HUDnopy.Services;
using Microsoft.Data.Sqlite;

namespace HUDnopy.Storage.Sqlite;

/// <summary>
/// Manages an embedded SQLite database configured for concurrent WAL reads, serialized ACID writes,
/// automatic schema migrations, and deterministic connection-pool release on disposal.
/// </summary>
public sealed class HudnopyDatabase : IDisposable
{
    private const string PragmasSql = """
        PRAGMA journal_mode = WAL;
        PRAGMA synchronous = NORMAL;
        PRAGMA busy_timeout = 5000;
        PRAGMA temp_store = MEMORY;
        PRAGMA foreign_keys = ON;
        """;

    private static readonly string[] DbFileSuffixes = ["", "-wal", "-shm", "-journal"];

    private sealed class PathLockEntry
    {
        public readonly Lock Gate = new();
        public int RefCount;
    }

    private static readonly Lock PathLocksRegistryGate = new();
    private static readonly Dictionary<string, PathLockEntry> PathWriteLocks =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static Lock AcquirePathLock(string fullPath)
    {
        lock (PathLocksRegistryGate)
        {
            if (!PathWriteLocks.TryGetValue(fullPath, out var entry))
            {
                entry = new PathLockEntry();
                PathWriteLocks[fullPath] = entry;
            }
            entry.RefCount++;
            return entry.Gate;
        }
    }

    private static void ReleasePathLock(string fullPath)
    {
        lock (PathLocksRegistryGate)
        {
            if (PathWriteLocks.TryGetValue(fullPath, out var entry) && --entry.RefCount <= 0)
                PathWriteLocks.Remove(fullPath);
        }
    }

    private readonly string _connectionString;
    private readonly Lock _writeLock;
    private readonly bool _readOnly;
    private int _disposed;

    /// <summary>Gets the full filesystem path to the primary SQLite database file.</summary>
    public string DbPath { get; }

    /// <summary>Gets the active schema version stored in <c>PRAGMA user_version</c>.</summary>
    public int SchemaVersion { get; }

    /// <summary>Gets whether this database instance has already been disposed.</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// Opens or creates the SQLite database at <paramref name="dbPath"/>, applies WAL pragmas,
    /// and runs any pending <paramref name="migrations"/>. Pass <paramref name="readOnly"/> = <see langword="true"/>
    /// for non-mutating reads (e.g. portable bundle exports).
    /// </summary>
    public HudnopyDatabase(string dbPath, IReadOnlyList<SqliteMigration>? migrations = null, bool readOnly = false)
    {
        if (string.IsNullOrWhiteSpace(dbPath))
            throw new ArgumentException("Database path cannot be empty.", nameof(dbPath));

        DbPath = Path.GetFullPath(dbPath);
        _readOnly = readOnly;
        string? dir = Path.GetDirectoryName(DbPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            if (JournalEventHelpers.HasReparsePointInPath(dir))
                throw new IOException($"Refusing to use reparse-point database directory '{dir}'.");
            if (!readOnly)
                Directory.CreateDirectory(dir);
        }

        foreach (string suffix in DbFileSuffixes)
        {
            string candidate = DbPath + suffix;
            if (JournalEventHelpers.HasReparsePointInPath(candidate))
                throw new IOException($"Refusing to open reparse-point SQLite file '{candidate}'.");
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = true,
            DefaultTimeout = 5
        };
        _connectionString = builder.ToString();
        _writeLock = AcquirePathLock(DbPath);

        try
        {
            if (readOnly)
            {
                using var conn = OpenConnection();
                SchemaVersion = SchemaMigrations.GetCurrentVersion(conn);
            }
            else
            {
                lock (_writeLock)
                {
                    using var conn = OpenConnection();
                    ApplyPragmas(conn);
                    SchemaVersion = migrations is { Count: > 0 }
                        ? SchemaMigrations.ApplyMigrations(conn, migrations)
                        : SchemaMigrations.GetCurrentVersion(conn);
                }
            }
        }
        catch
        {
            try
            {
                using var poolConn = new SqliteConnection(_connectionString);
                SqliteConnection.ClearPool(poolConn);
            }
            catch
            {
                // Best-effort pool cleanup on failed initialization.
            }
            ReleasePathLock(DbPath);
            throw;
        }
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    private static void ApplyPragmas(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = PragmasSql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Executes a read operation against a pooled WAL connection without blocking concurrent readers.
    /// </summary>
    public T WithRead<T>(Func<SqliteConnection, T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        using var conn = OpenConnection();
        using (var timeoutCmd = conn.CreateCommand())
        {
            timeoutCmd.CommandText = "PRAGMA busy_timeout = 5000;";
            timeoutCmd.ExecuteNonQuery();
        }
        return action(conn);
    }

    /// <summary>
    /// Executes a write operation serialized under an internal lock inside an explicit SQLite transaction.
    /// </summary>
    public void WithWrite(Action<SqliteConnection, SqliteTransaction> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        WithWrite<byte>((conn, tx) =>
        {
            action(conn, tx);
            return 0;
        });
    }

    /// <summary>
    /// Executes a write operation serialized under an internal lock inside an explicit SQLite transaction,
    /// rolling back automatically if an exception is thrown.
    /// </summary>
    public T WithWrite<T>(Func<SqliteConnection, SqliteTransaction, T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (_readOnly)
            throw new InvalidOperationException("Database was opened in read-only mode.");
        lock (_writeLock)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);

            using var conn = OpenConnection();
            using (var timeoutCmd = conn.CreateCommand())
            {
                timeoutCmd.CommandText = "PRAGMA busy_timeout = 5000;";
                timeoutCmd.ExecuteNonQuery();
            }

            using var tx = conn.BeginTransaction();
            T result = action(conn, tx);
            tx.Commit();
            return result;
        }
    }

    /// <summary>
    /// Returns the total byte size of the primary <c>.db</c> file plus any active <c>-wal</c> / <c>-shm</c> files.
    /// </summary>
    public long GetDatabaseSizeBytes()
    {
        long total = 0;
        foreach (string suffix in DbFileSuffixes)
        {
            string candidate = DbPath + suffix;
            try
            {
                var fi = new FileInfo(candidate);
                if (fi.Exists)
                    total += fi.Length;
            }
            catch
            {
                // Best-effort size probe.
            }
        }
        return total;
    }

    /// <summary>
    /// Returns diagnostic statistics for a single table using a safe identifier check.
    /// </summary>
    public SqliteStorageStats GetStats(string tableName)
    {
        long count = 0;
        if (!IsDisposed && !string.IsNullOrWhiteSpace(tableName) && IsSafeIdentifier(tableName))
        {
            try
            {
                count = WithRead(conn =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"SELECT COUNT(*) FROM \"{tableName}\";";
                    object? val = cmd.ExecuteScalar();
                    return val is null or DBNull ? 0L : Convert.ToInt64(val, CultureInfo.InvariantCulture);
                });
            }
            catch
            {
                count = 0;
            }
        }
        return new SqliteStorageStats(DbPath, SchemaVersion, GetDatabaseSizeBytes(), count);
    }

    /// <summary>
    /// Flushes WAL pages back into the main database file and truncates the WAL journal.
    /// </summary>
    public void Checkpoint()
    {
        if (_readOnly)
            return;
        lock (_writeLock)
        {
            if (IsDisposed)
                return;
            try
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                cmd.ExecuteNonQuery();
            }
            catch
            {
                // Non-fatal maintenance operation.
            }
        }
    }

    /// <summary>
    /// Idempotently clears the pooled SQLite connections for this database file so OS file locks release immediately.
    /// </summary>
    public void Dispose()
    {
        bool didDispose = false;
        lock (_writeLock)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            didDispose = true;
            try
            {
                using var conn = new SqliteConnection(_connectionString);
                SqliteConnection.ClearPool(conn);
            }
            catch
            {
                // Ensure disposal never throws.
            }
        }
        if (didDispose)
            ReleasePathLock(DbPath);
    }

    private static bool IsSafeIdentifier(string name)
    {
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_'))
                return false;
        }
        return true;
    }
}
