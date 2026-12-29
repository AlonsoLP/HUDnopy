// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Telemetry/EliteFileWatcherService.Snapshots.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Disk file stamp readers for Elite snapshot JSON files and EDSM shipyard HTTP fallback.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Disk file stamp readers for Elite snapshot JSON files and EDSM shipyard HTTP fallback.
/// </summary>
public partial class EliteFileWatcherService
{
    private const long MaxSnapshotJsonFileBytes = 32L * 1024 * 1024;

    private void ReadStatusJson(string path, bool folderAlreadyVerified = false) =>
        TryReadStampedSnapshot(path, root => _engine.ApplyStatusJson(root), captureKind: "Status", folderAlreadyVerified: folderAlreadyVerified);

    private void ReadNavRouteJson(string path, bool folderAlreadyVerified = false)
    {
        if (!ShouldReadSnapshotFile(path, out var fileStamp, folderAlreadyVerified)) return;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            bool hadStamp = _snapshotFileStamps.ContainsKey(path);
            bool writtenInSession = _sessionStartUtc != DateTime.MinValue && fileStamp.LastWriteUtcTicks >= _sessionStartUtc.Ticks;
            bool emitUpdate = _hasCompletedInitialJournalLoad && (hadStamp || writtenInSession);
            if (_engine.ApplyNavRouteJson(doc.RootElement))
            {
                MarkSnapshotFileRead(path);
                if (emitUpdate)
                    QueueSnapshotPublish("NavRoute", doc.RootElement.Clone());
            }
            else
            {
                _pendingSnapshotStamps.Remove(path);
            }
        }
        catch
        {
            _pendingSnapshotStamps.Remove(path);
        }
    }

    private void ReadCargoJson(string path, bool folderAlreadyVerified = false) =>
        TryReadStampedSnapshot(path, root => _engine.ApplyCargoJson(root), captureKind: "Cargo", folderAlreadyVerified: folderAlreadyVerified);

    private void ReadMarketJson(string path, bool folderAlreadyVerified = false) =>
        TryReadStampedPublishableSnapshot(path, "Market", root => _engine.ApplyMarketJson(root), folderAlreadyVerified);

    private void ReadOutfittingJson(string path, bool folderAlreadyVerified = false) =>
        TryReadStampedPublishableSnapshot(path, "Outfitting", root => _engine.ApplyOutfittingJson(root), folderAlreadyVerified);

    private void ReadShipyardJson(string path, bool folderAlreadyVerified = false) =>
        TryReadStampedPublishableSnapshot(path, "Shipyard", root => _engine.ApplyShipyardJson(root), folderAlreadyVerified);

    private void ReadModulesInfoJson(string path, bool folderAlreadyVerified = false) =>
        TryReadStampedSnapshot(path, root => _engine.ApplyModulesInfoJson(root), folderAlreadyVerified: folderAlreadyVerified);

    private void ReadBackpackJson(string path, bool folderAlreadyVerified = false) =>
        TryReadStampedSnapshot(path, root => _engine.ApplyBackpackJson(root), folderAlreadyVerified: folderAlreadyVerified);

    private void ReadShipLockerJson(string path, bool folderAlreadyVerified = false) =>
        TryReadStampedSnapshot(path, root => _engine.ApplyShipLockerJson(root), folderAlreadyVerified: folderAlreadyVerified);

    private void ReadCarrierMaterialsJson(string path, bool folderAlreadyVerified = false) =>
        TryReadStampedPublishableSnapshot(path, "FCMaterials", root => _engine.ApplyCarrierMaterialsJson(root), folderAlreadyVerified);

    private void TryReadStampedSnapshot(string path, Func<JsonElement, bool> apply, string? captureKind = null, bool folderAlreadyVerified = false)
    {
        if (!ShouldReadSnapshotFile(path, out _, folderAlreadyVerified)) return;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            if (apply(doc.RootElement))
            {
                MarkSnapshotFileRead(path);
                if (captureKind is not null && RawSnapshotCaptured is not null && _activeBatch is { } batch)
                    (batch.RawCaptures ??= new()).Add((captureKind, doc.RootElement.GetRawText()));
            }
            else
                _pendingSnapshotStamps.Remove(path);
        }
        catch
        {
            _pendingSnapshotStamps.Remove(path);
        }
    }

    private void TryReadStampedSnapshot(string path, Action<JsonElement> apply, string? captureKind = null, bool folderAlreadyVerified = false) =>
        TryReadStampedSnapshot(path, root => { apply(root); return true; }, captureKind, folderAlreadyVerified);

    private void TryReadStampedPublishableSnapshot(string path, string snapshotName, Action<JsonElement> apply, bool folderAlreadyVerified = false)
    {
        if (!ShouldReadSnapshotFile(path, out var fileStamp, folderAlreadyVerified)) return;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            bool hadStamp = _snapshotFileStamps.ContainsKey(path);
            bool writtenInSession = _sessionStartUtc != DateTime.MinValue && fileStamp.LastWriteUtcTicks >= _sessionStartUtc.Ticks;
            bool emitUpdate = _hasCompletedInitialJournalLoad && (hadStamp || writtenInSession);
            // Apply state first and update stamp BEFORE queueing SnapshotFileUpdated so state & stamps stay consistent.
            apply(doc.RootElement);
            MarkSnapshotFileRead(path);
            if (emitUpdate)
                QueueSnapshotPublish(snapshotName, doc.RootElement.Clone());
        }
        catch
        {
            _pendingSnapshotStamps.Remove(path);
        }
    }

    private void QueueSnapshotPublish(string snapshotName, JsonElement root)
    {
        if (_activeBatch is { } batch)
            (batch.SnapshotUpdates ??= new List<(string, JsonElement)>()).Add((snapshotName, root));
        else
        {
            SyncPublishedStateSnapshot();
            InvokeSnapshotFileUpdated(snapshotName, root);
        }
    }

    /// <summary>
    /// Workaround for the Elite Dangerous Odyssey Shipyard.json bug where PriceList contains 0 or only 1 ship.
    /// Automatically fetches the full station shipyard catalog from EDSM's public API once per docked station.
    /// </summary>
    private bool IsEdsmShipyardLookupPausedByPrivacy()
    {
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            return cfg.StreamerPrivacyEnabled &&
                   string.Equals(StreamerPrivacyService.NormalizeScope(cfg.StreamerPrivacyScope), "global", StringComparison.Ordinal) &&
                   cfg.StreamerPrivacyHideLocation;
        }
    }

    private void TryEnsureEdsmShipyardFallback()
    {
        var st = _engine.RawState;
        if (!st.Docked ||
            string.IsNullOrWhiteSpace(st.CurrentSystem) ||
            string.IsNullOrWhiteSpace(st.StationName))
        {
            return;
        }

        string system = st.CurrentSystem.Trim();
        string station = st.StationName.Trim();

        // Local Shipyard.json already has a valid multi-ship catalog for this exact station
        if (st.Shipyard.Available &&
            st.Shipyard.Items.Count > 1 &&
            string.Equals(st.Shipyard.StationName, station, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!ReadConfig(static c => c.EnableEdsmSync) || IsEdsmShipyardLookupPausedByPrivacy())
            return;

        string key = $"{system}|{station}";
        if (string.Equals(_lastEdsmShipyardLookupKey, key, StringComparison.OrdinalIgnoreCase))
            return;
        _lastEdsmShipyardLookupKey = key;
        CancellationToken ct = _pollLifetimeToken;

        _ = Task.Run(async () =>
        {
            try
            {
                if (ct.IsCancellationRequested ||
                    Volatile.Read(ref _disposed) != 0 ||
                    Volatile.Read(ref _isReplayMode) != 0 ||
                    IsEdsmShipyardLookupPausedByPrivacy())
                    return;

                var (snapshot, transientFailure) = await FetchEdsmShipyardInternalAsync(system, station, ct);
                if (ct.IsCancellationRequested ||
                    Volatile.Read(ref _disposed) != 0 ||
                    Volatile.Read(ref _isReplayMode) != 0)
                    return;

                if (snapshot is null)
                {
                    if (transientFailure)
                    {
                        lock (_refreshLock)
                        {
                            if (string.Equals(_lastEdsmShipyardLookupKey, key, StringComparison.OrdinalIgnoreCase))
                                _lastEdsmShipyardLookupKey = "";
                        }
                    }
                    return;
                }

                PendingDispatchBatch? batch = null;
                lock (_refreshLock)
                {
                    if (ct.IsCancellationRequested ||
                        Volatile.Read(ref _disposed) != 0 ||
                        Volatile.Read(ref _isReplayMode) != 0 ||
                        !ReadConfig(static c => c.EnableEdsmSync) ||
                        IsEdsmShipyardLookupPausedByPrivacy())
                    {
                        return;
                    }
                    if (_engine.TryApplyEdsmShipyardFallback(system, station, snapshot))
                    {
                        batch = new PendingDispatchBatch();
                        PreparePublishLocked(batch);
                    }
                }
                if (batch is not null)
                    DispatchPendingEvents(batch);
            }
            catch (OperationCanceledException)
            {
                // Clean shutdown
            }
            catch (Exception ex)
            {
                lock (_refreshLock)
                {
                    if (string.Equals(_lastEdsmShipyardLookupKey, key, StringComparison.OrdinalIgnoreCase))
                        _lastEdsmShipyardLookupKey = "";
                }
                AppDiagnosticsLogger.Warn("FileWatcher.Shipyard", $"EDSM shipyard fallback failed for '{station}': {ex.Message}");
            }
        });
    }

    /// <summary>
    /// Fetches a station's shipyard catalog from EDSM's public API (shared by Watcher fallback and COVAS AI).
    /// </summary>
    internal static async Task<ShipyardSnapshot?> FetchEdsmShipyardAsync(string system, string station, CancellationToken ct = default) =>
        (await FetchEdsmShipyardInternalAsync(system, station, ct)).Snapshot;

    private static async Task<(ShipyardSnapshot? Snapshot, bool TransientFailure)> FetchEdsmShipyardInternalAsync(
        string system,
        string station,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(system) || string.IsNullOrWhiteSpace(station))
            return (null, false);

        try
        {
            string url = $"https://www.edsm.net/api-system-v1/stations/shipyard?systemName={Uri.EscapeDataString(system.Trim())}&stationName={Uri.EscapeDataString(station.Trim())}";
            using var resp = await EdsmShipyardHttp.GetAsync(url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (null, (int)resp.StatusCode is >= 500 or 408 or 429);

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 2 * 1024 * 1024, ct).ConfigureAwait(false);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("ships", out var shipsProp) ||
                shipsProp.ValueKind != JsonValueKind.Array)
                return (null, false);

            var items = new List<ShipyardItem>();
            foreach (var ship in shipsProp.EnumerateArray())
            {
                string name = TelemetryStateEngine.ReadJsonString(ship, "name");
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                long price = TelemetryStateEngine.ReadJsonInt64(ship, "baseValue")
                    ?? TelemetryStateEngine.ReadJsonInt64(ship, "price")
                    ?? TelemetryStateEngine.ReadJsonInt64(ship, "ShipPrice")
                    ?? 0;
                items.Add(new ShipyardItem
                {
                    ShipType = name,
                    DisplayName = name,
                    ShipPrice = price
                });
            }

            if (items.Count == 0)
                return (null, false);

            var snap = new ShipyardSnapshot
            {
                Timestamp = TelemetryStateEngine.ReadJsonTimestamp(root, "updateTime") ?? DateTimeOffset.UtcNow,
                MarketId = TelemetryStateEngine.ReadJsonInt64(root, "marketId"),
                DataSource = "EDSM",
                StationName = station.Trim(),
                StarSystem = system.Trim(),
                Items = items.OrderBy(static i => i.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList()
            };
            return (snap, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (null, true);
        }
    }

    private bool ShouldReadSnapshotFile(string path, out (long Length, long LastWriteUtcTicks) stampOut, bool folderAlreadyVerified = false)
    {
        stampOut = default;
        try
        {
            var info = new FileInfo(path);
            bool isReparse = folderAlreadyVerified
                ? JournalEventHelpers.IsFileInfoReparsePoint(info)
                : JournalEventHelpers.HasReparsePointInPath(path);
            if (!info.Exists || isReparse)
            {
                _snapshotFileStamps.Remove(path);
                _pendingSnapshotStamps.Remove(path);
                return false;
            }

            var current = (info.Length, info.LastWriteTimeUtc.Ticks);
            if (info.Length > MaxSnapshotJsonFileBytes)
            {
                _snapshotFileStamps[path] = current;
                _pendingSnapshotStamps.Remove(path);
                return false;
            }

            if (_snapshotFileStamps.TryGetValue(path, out var stamp) &&
                stamp.Length == current.Length &&
                stamp.LastWriteUtcTicks == current.Ticks)
            {
                return false;
            }

            _pendingSnapshotStamps[path] = current;
            stampOut = current;
            return true;
        }
        catch (IOException)
        {
            _pendingSnapshotStamps.Remove(path);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void MarkSnapshotFileRead(string path)
    {
        if (_pendingSnapshotStamps.Remove(path, out var captured))
        {
            _snapshotFileStamps[path] = captured;
        }
        else
        {
            var info = new FileInfo(path);
            if (info.Exists)
                _snapshotFileStamps[path] = (info.Length, info.LastWriteTimeUtc.Ticks);
        }
        _engine.StateDirty = true;
    }

    private static bool IsHandledSnapshotFileName(string fileName) =>
        fileName.Equals("Status.json", StringComparison.OrdinalIgnoreCase) ||
        fileName.Equals("NavRoute.json", StringComparison.OrdinalIgnoreCase) ||
        fileName.Equals("Cargo.json", StringComparison.OrdinalIgnoreCase) ||
        fileName.Equals("Market.json", StringComparison.OrdinalIgnoreCase) ||
        fileName.Equals("Outfitting.json", StringComparison.OrdinalIgnoreCase) ||
        fileName.Equals("Shipyard.json", StringComparison.OrdinalIgnoreCase) ||
        fileName.Equals("ModulesInfo.json", StringComparison.OrdinalIgnoreCase) ||
        fileName.Equals("Backpack.json", StringComparison.OrdinalIgnoreCase) ||
        fileName.Equals("ShipLocker.json", StringComparison.OrdinalIgnoreCase) ||
        fileName.Equals("FCMaterials.json", StringComparison.OrdinalIgnoreCase);

    internal void SyncMarketColonisationNeeds(bool force = false) =>
        _engine.SyncMarketColonisationNeeds(force);

    internal static string NormalizeCommodityKey(string raw) =>
        TelemetryStateEngine.NormalizeCommodityKey(raw);

    internal static bool CommodityMatches(string? a1, string? a2, string? b1, string? b2 = null) =>
        TelemetryStateEngine.CommodityMatches(a1, a2, b1, b2);
}
