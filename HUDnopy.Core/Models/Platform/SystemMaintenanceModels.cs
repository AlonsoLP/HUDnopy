// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Platform/SystemMaintenanceModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Immutable models for .binds profile vault & game launcher,
//              GitHub release installer downloads, and process/network health telemetry.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace HUDnopy.Models;

/// <summary>
/// Metadata for a single automatic or manual snapshot of Elite Dangerous .binds control files.
/// </summary>
public sealed record BindsBackupEntry(
    string Id,
    string Reason,
    string CreatedUtc,
    string ContentHash,
    int FileCount,
    long TotalBytes,
    string BackupDirectory,
    string PrimaryPresetName)
{
    public string DisplayLabel => string.IsNullOrWhiteSpace(PrimaryPresetName)
        ? $"{CreatedUtc} · {Reason} ({FileCount})"
        : $"{CreatedUtc} · {PrimaryPresetName} · {Reason}";
}

/// <summary>
/// Named hardware/control profile stored in the .binds vault (e.g., HOTAS, Xbox, VR).
/// </summary>
public sealed record BindsNamedProfileEntry(
    string Id,
    string Name,
    string Description,
    string CreatedUtc,
    string UpdatedUtc,
    string PrimaryPresetName,
    int FileCount,
    string ProfileDirectory)
{
    public string DisplayLabel => string.IsNullOrWhiteSpace(PrimaryPresetName)
        ? $"{Name} ({FileCount})"
        : $"{Name} [{PrimaryPresetName}]";
}

/// <summary>
/// Live snapshot of the .binds profile vault, backup ring buffer, and launcher configuration.
/// </summary>
public sealed record BindsLauncherSnapshot(
    string BindingsFolder,
    string ActivePresetName,
    bool AutoBackupEnabled,
    int BackupCount,
    int MaxBackups,
    string LastBackupUtc,
    string LastStatusMessage,
    string GameLaunchMode,
    string CustomLauncherPath,
    IReadOnlyList<BindsNamedProfileEntry> Profiles,
    IReadOnlyList<BindsBackupEntry> Backups)
{
    public static BindsLauncherSnapshot Empty { get; } = new(
        "",
        "---",
        false,
        0,
        25,
        "",
        "Standby",
        "steam",
        "",
        Array.Empty<BindsNamedProfileEntry>(),
        Array.Empty<BindsBackupEntry>());
}

/// <summary>
/// Validated target resolved for launching Elite Dangerous.
/// </summary>
public sealed record GameLaunchTargetResult(
    bool Valid,
    string Mode,
    string Target,
    bool IsUri,
    string ErrorMessage);

/// <summary>
/// Result of attempting to switch profile and launch Elite Dangerous.
/// </summary>
public sealed record GameLaunchResult(
    bool Success,
    string Message,
    string ResolvedTarget);

/// <summary>
/// Result of downloading and verifying a GitHub Releases installer asset.
/// </summary>
public sealed record UpdateDownloadResult(
    bool Success,
    string LocalFilePath,
    string Sha256,
    long BytesDownloaded,
    string Message);

/// <summary>
/// Snapshot of the Elite Dangerous process resource usage and optional Frontier server latency.
/// </summary>
public sealed record ProcessNetworkHealthSnapshot(
    bool Enabled,
    bool NetworkProbeEnabled,
    bool GameRunning,
    string ProcessName,
    int ProcessId,
    double CpuPercent,
    double WorkingSetMb,
    double PrivateMemoryMb,
    int? FrontierLatencyMs,
    string FrontierProbeEndpoint,
    string NetworkStatus,
    string SummaryText,
    string SampledAtUtc)
{
    public static ProcessNetworkHealthSnapshot Empty { get; } = new(
        false,
        false,
        false,
        "",
        0,
        0,
        0,
        0,
        null,
        "",
        "off",
        "Monitor OFF",
        "");
}

/// <summary>
/// Unified descriptor for a Journal.*.log file stored either directly on disk or inside a monthly ZIP archive.
/// </summary>
public sealed record JournalSourceEntry(
    string FileName,
    DateTimeOffset LastWriteUtc,
    long Length,
    string? DiskPath,
    string? ArchiveZipPath,
    string? ArchiveEntryName)
{
    public bool IsArchived => !string.IsNullOrEmpty(ArchiveZipPath);
}

/// <summary>
/// Summary of a monthly compressed journal archive under &lt;JournalFolder&gt;/Archive.
/// </summary>
public sealed record JournalArchiveMonthSummary(
    string FileName,
    string MonthKey,
    int EntryCount,
    long CompressedBytes,
    long UncompressedBytes,
    DateTimeOffset LastModifiedUtc)
{
    public string CompressedMbDisplay => string.Create(
        System.Globalization.CultureInfo.InvariantCulture,
        $"{CompressedBytes / (1024.0 * 1024.0):0.00} MB");

    public string UncompressedMbDisplay => string.Create(
        System.Globalization.CultureInfo.InvariantCulture,
        $"{UncompressedBytes / (1024.0 * 1024.0):0.00} MB");
}

/// <summary>
/// Dry-run preview of old journal logs eligible for monthly archival alongside existing archives.
/// </summary>
public sealed record JournalArchivePreview(
    int CandidateFileCount,
    long TotalRawBytes,
    long EstimatedCompressedBytes,
    int MonthBucketCount,
    int ExistingArchiveCount,
    long ExistingArchiveBytes,
    int RetainedRecentFiles,
    string ArchiveDirectory,
    IReadOnlyList<JournalArchiveMonthSummary> Archives)
{
    public static JournalArchivePreview Empty { get; } = new(
        0,
        0,
        0,
        0,
        0,
        0,
        0,
        "",
        Array.Empty<JournalArchiveMonthSummary>());
}

/// <summary>
/// Result of executing a journal archive or restore operation.
/// </summary>
public sealed record JournalArchiveResult(
    bool Success,
    int ArchivedFileCount,
    int CreatedOrUpdatedArchives,
    long BytesBefore,
    long BytesAfter,
    string Message);
