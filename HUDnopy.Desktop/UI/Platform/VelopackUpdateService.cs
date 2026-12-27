// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/Platform/VelopackUpdateService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Strictly opt-in Velopack 1.2 delta updater backed by GitHub
//              Releases, leaving Core 100% free of Velopack dependencies.
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Services;
using Velopack;
using Velopack.Sources;

namespace HUDnopy.UI;

/// <summary>
/// Describes a pending Velopack release update discovered from GitHub Releases.
/// </summary>
internal sealed record VelopackPendingUpdate(
    UpdateInfo Info,
    string TargetVersion,
    bool HasDelta,
    long DownloadSizeBytes,
    long FullSizeBytes);

/// <summary>
/// Result of downloading a Velopack full or delta update package.
/// </summary>
internal sealed record VelopackDownloadOutcome(bool Success, string Message);

/// <summary>
/// Wraps Velopack <see cref="UpdateManager"/> for Windows Desktop delta updates.
/// Performs zero network activity during construction or <see cref="IsInstalled"/> probes.
/// </summary>
internal static class VelopackUpdateService
{
    private static UpdateManager CreateManager()
    {
        var source = new GithubSource(HttpClientHeaderDefaults.RepositoryUrl, accessToken: null, prerelease: false);
        return new UpdateManager(source);
    }

    /// <summary>
    /// Gets whether this executable is running from a Velopack-managed installation.
    /// Never performs network I/O.
    /// </summary>
    public static bool IsInstalled => TryCreateInstalledManager() is not null;

    private static UpdateManager? TryCreateInstalledManager()
    {
        try
        {
            UpdateManager mgr = CreateManager();
            return mgr.IsInstalled ? mgr : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Checks GitHub Releases for a newer Velopack package (delta or full).
    /// Returns <see langword="null"/> when not installed via Velopack or already up to date.
    /// </summary>
    public static async Task<VelopackPendingUpdate?> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        UpdateManager? mgr = TryCreateInstalledManager();
        if (mgr is null)
            return null;

        ct.ThrowIfCancellationRequested();
        UpdateInfo? info = await mgr.CheckForUpdatesAsync().WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        if (info is null)
            return null;

        VelopackAsset target = info.TargetFullRelease;
        bool hasDelta = info.DeltasToTarget is { Length: > 0 };
        long fullBytes = Math.Max(0L, target.Size);
        long downloadBytes = hasDelta
            ? info.DeltasToTarget!.Sum(static d => Math.Max(0L, d.Size))
            : fullBytes;
        if (downloadBytes <= 0)
            downloadBytes = fullBytes;

        return new VelopackPendingUpdate(
            info,
            target.Version.ToString(),
            hasDelta,
            downloadBytes,
            fullBytes);
    }

    /// <summary>
    /// Downloads the update package (preferring binary deltas when available).
    /// </summary>
    public static async Task<VelopackDownloadOutcome> DownloadUpdatesAsync(
        VelopackPendingUpdate pending,
        Action<int>? progressPercent = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pending);

        try
        {
            UpdateManager? mgr = TryCreateInstalledManager();
            if (mgr is null)
                return new(false, "Application is not installed via Velopack.");

            await mgr.DownloadUpdatesAsync(pending.Info, progressPercent, cancelToken: ct).ConfigureAwait(false);
            string summary = FormatUpdateSizeSummary(pending.HasDelta, pending.DownloadSizeBytes, pending.FullSizeBytes);
            return new(true, $"Update v{pending.TargetVersion} ready · {summary}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.ExternalFailure("Velopack", "Delta/full update download failed", ex);
            return new(false, ex.Message);
        }
    }

    /// <summary>
    /// Stages Velopack's background updater to wait for graceful application exit, swap
    /// <c>current\</c>, and optionally relaunch HUDnopy.
    /// </summary>
    public static (bool Success, string Message) PrepareApplyOnExit(VelopackPendingUpdate pending, bool restart = true)
    {
        ArgumentNullException.ThrowIfNull(pending);

        try
        {
            UpdateManager? mgr = TryCreateInstalledManager();
            if (mgr is null)
                return (false, "Application is not installed via Velopack.");

            mgr.WaitExitThenApplyUpdates(pending.Info.TargetFullRelease, silent: false, restart: restart);
            return (true, $"Update v{pending.TargetVersion} staged to apply on exit.");
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.ExternalFailure("Velopack", "Failed to stage update on exit", ex);
            return (false, ex.Message);
        }
    }

    internal static string FormatUpdateSizeSummary(bool hasDelta, long downloadBytes, long fullBytes)
    {
        double dlMb = Math.Max(0L, downloadBytes) / (1024.0 * 1024.0);
        double fullMb = Math.Max(0L, fullBytes) / (1024.0 * 1024.0);
        return hasDelta && fullBytes > 0 && downloadBytes < fullBytes
            ? string.Create(CultureInfo.InvariantCulture, $"Velopack delta ({dlMb:F1} MB vs {fullMb:F1} MB full)")
            : string.Create(CultureInfo.InvariantCulture, $"Velopack ({fullMb:F1} MB)");
    }
}
