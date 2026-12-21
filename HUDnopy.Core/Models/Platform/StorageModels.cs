// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Platform/StorageModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Immutable diagnostic and telemetry DTOs for SQLite WAL/FTS5 storage.
// -----------------------------------------------------------------------------

namespace HUDnopy.Models;

/// <summary>
/// Snapshot of a single embedded SQLite database's file size and row count.
/// </summary>
public sealed record SqliteStorageStats(
    string DbPath,
    int SchemaVersion,
    long DatabaseBytes,
    long RowCount);

/// <summary>
/// Telemetry counters returned after an incremental journal indexing pass.
/// </summary>
public sealed record JournalIndexRunStats(
    int TotalFiles,
    int CacheHits,
    int ReindexedFiles,
    long DatabaseBytes);

/// <summary>
/// Combined storage statistics for the Spansh SQLite L2 system cache and FTS5 factions index.
/// </summary>
public sealed record SpanshSqliteStats(
    int SystemCount,
    long SystemPayloadBytes,
    int FactionCount,
    int PresenceCount,
    long DatabaseBytes);
