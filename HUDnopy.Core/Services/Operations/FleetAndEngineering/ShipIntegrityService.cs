// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Operations/FleetAndEngineering/ShipIntegrityService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Tracks per-ship structural integrity wear accumulated during
//              supercruise travel (up to -30% hull resistance), persisted per
//              commander FID and cleared only by Repair (Wear) / Died / Reset.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Tracks ship structural integrity wear during supercruise and reminds pilots on docking when
/// integrity drops enough to require Advanced Maintenance repair (unaffected by Repair All).
/// </summary>
public sealed class ShipIntegrityService : ICommanderScopedService, IDisposable
{
    public const double MaintenanceThresholdPercent = 75.0;
    private const double WearPercentPerSupercruiseMinute = 0.40;
    private const double EstimatedLsPerSupercruiseSecond = 450.0;
    private const double WearPercentPerHyperspaceJump = 0.50;
    private const double ArrivalSupercruiseBaselineLs = 500.0;
    private const long MaxFileBytes = 1024L * 1024;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly Lock _syncLock = new();
    private readonly Lock _ioLock = new();
    private readonly Dictionary<string, ShipIntegrityRecord> _records = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _saveTimer;
    private string _uiLanguage = "en-GB";

    public string UiLanguage
    {
        get => Volatile.Read(ref _uiLanguage);
        set => Volatile.Write(ref _uiLanguage, string.IsNullOrWhiteSpace(value) ? "en-GB" : value);
    }

    private string _storagePath;
    private ShipIntegritySnapshot _current = ShipIntegritySnapshot.Empty;
    private string _lastShipKey = "";
    private bool _lastSupercruiseActive;
    private DateTimeOffset _lastTickUtc = DateTimeOffset.MinValue;
    private bool _dirty;
    private int _disposed;

    public ShipIntegritySnapshot Current => Volatile.Read(ref _current);

    public event Action<ShipIntegritySnapshot>? SnapshotUpdated;

    /// <summary>Raised outside locks when paintjob repair occurs while 0% Paintjob Trophy Guard is active.</summary>
    public event Action<string>? PaintRepairedWarningRaised;

    public ShipIntegrityService(
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents,
        string? storageFilePath = null)
    {
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));
        _storagePath = string.IsNullOrWhiteSpace(storageFilePath)
            ? HttpClientHeaderDefaults.GetRoamingDataPath("ship-integrity.json")
            : storageFilePath;
        _saveTimer = new Timer(_ => AppDiagnosticsLogger.RunSafeTimerCallback("ShipIntegrity", "FlushPendingSave", FlushPendingSave), null, Timeout.Infinite, Timeout.Infinite);

        LoadFromDisk();
        _fileWatcher.StateUpdated += OnShipStateUpdated;
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
        RebuildCurrentSnapshot(_fileWatcher.State);
    }

    public void SwitchCommanderDirectory(string? commanderDirectory, bool isInitialAdoption = false)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(commanderDirectory))
            return;

        string targetPath = Path.Combine(Path.GetFullPath(commanderDirectory.Trim()), "ship-integrity.json");
        string currentPath;
        lock (_syncLock)
            currentPath = _storagePath;

        if (string.Equals(currentPath, targetPath, PathComparison))
            return;

        FlushPendingSave();

        string? jsonToAdopt = null;
        lock (_ioLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            bool exists = File.Exists(targetPath);
            Dictionary<string, ShipIntegrityRecord>? loaded = exists ? ReadFromDisk(targetPath) : null;
            lock (_syncLock)
            {
                if (string.Equals(_storagePath, targetPath, PathComparison))
                    return;

                _storagePath = targetPath;
                _lastShipKey = "";
                _lastSupercruiseActive = false;
                _lastTickUtc = DateTimeOffset.MinValue;
                _dirty = false;
                _saveGeneration++;

                if (loaded is not null)
                {
                    _records.Clear();
                    foreach (var kv in loaded)
                        _records[kv.Key] = kv.Value;
                }
                else if (isInitialAdoption && !exists)
                {
                    if (_records.Count > 0)
                        jsonToAdopt = JsonSerializer.Serialize(_records.Values.ToList(), JsonOptions);
                }
                else
                {
                    _records.Clear();
                }
            }

            if (jsonToAdopt is not null)
            {
                try
                {
                    JournalEventHelpers.AtomicWriteUtf8File(targetPath, jsonToAdopt);
                }
                catch (Exception ex) { AppDiagnosticsLogger.Warn("ShipIntegrity", $"Failed adopting integrity state: {ex.Message}"); }
            }
        }

        var snap = RebuildCurrentSnapshot(_fileWatcher.State);
        PublishSnapshotUpdated(snap);
    }

    /// <summary>
    /// Manually marks the active ship's structural integrity as repaired to 100% (Advanced Maintenance).
    /// </summary>
    public ShipIntegritySnapshot MarkRepaired()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return Current;

        var state = _fileWatcher.State;
        ResetActiveShipRecord(state, DateTimeOffset.UtcNow);
        var snap = RebuildCurrentSnapshot(state);
        PublishSnapshotUpdated(snap);
        return snap;
    }

    /// <summary>Toggles per-ship 0% paintjob trophy protection reminding pilots not to repair paint when docked.</summary>
    public ShipIntegritySnapshot SetProtectZeroPaintjob(bool protect)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return Current;

        var state = _fileWatcher.State;
        string shipKey = ResolveShipKey(state);
        if (!string.IsNullOrEmpty(shipKey))
        {
            lock (_syncLock)
            {
                if (!_records.TryGetValue(shipKey, out var existing))
                {
                    existing = new ShipIntegrityRecord(
                        shipKey,
                        ResolveShipLabel(state),
                        0,
                        0,
                        100.0,
                        DateTimeOffset.UtcNow,
                        null);
                }

                _records[shipKey] = existing with
                {
                    ShipLabel = ResolveShipLabel(state),
                    ProtectZeroPaintjob = protect,
                    LastUpdatedUtc = DateTimeOffset.UtcNow
                };
                _dirty = true;
                _saveGeneration++;
                ScheduleSaveLocked();
            }
        }

        var snap = RebuildCurrentSnapshot(state);
        PublishSnapshotUpdated(snap);
        return snap;
    }

    /// <summary>
    /// Applies deterministic supercruise duration wear (used by automated tests without wall-clock sleeps).
    /// </summary>
    internal ShipIntegritySnapshot ApplySupercruiseWear(double minutes, double extraSupercruiseLs = 0)
    {
        if (Volatile.Read(ref _disposed) != 0 || !double.IsFinite(minutes) || minutes <= 0)
            return Current;

        var state = _fileWatcher.State;
        string shipKey = ResolveShipKey(state);
        if (string.IsNullOrEmpty(shipKey))
            return Current;

        double seconds = minutes * 60.0;
        double ls = double.IsFinite(extraSupercruiseLs) && extraSupercruiseLs > 0
            ? extraSupercruiseLs
            : seconds * EstimatedLsPerSupercruiseSecond;

        ApplyWearDelta(state, shipKey, seconds, ls, minutes * WearPercentPerSupercruiseMinute, DateTimeOffset.UtcNow);
        var snap = RebuildCurrentSnapshot(state);
        PublishSnapshotUpdated(snap);
        return snap;
    }

    private void OnShipStateUpdated(ShipState state)
    {
        if (Volatile.Read(ref _disposed) != 0 || state is null)
            return;

        if (_fileWatcher.IsReplayMode)
        {
            lock (_syncLock)
            {
                _lastSupercruiseActive = false;
                _lastTickUtc = DateTimeOffset.MinValue;
            }
            var prevReplay = Volatile.Read(ref _current);
            var idleSnap = RebuildCurrentSnapshot(state);
            if (idleSnap != prevReplay)
                PublishSnapshotUpdated(idleSnap);
            return;
        }

        string shipKey = ResolveShipKey(state);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool inSc = state.InMainShip && state.HasStatusTelemetry && state.Supercruise && !state.Docked && !state.OnFoot;

        double addSeconds = 0;
        double addLs = 0;
        double addWearPct = 0;

        lock (_syncLock)
        {
            bool sameShip = !string.IsNullOrEmpty(shipKey) &&
                            string.Equals(shipKey, _lastShipKey, StringComparison.OrdinalIgnoreCase);
            bool preserveTickAnchor = false;

            if (inSc && _lastSupercruiseActive && sameShip && _lastTickUtc > DateTimeOffset.MinValue)
            {
                double dt = (now - _lastTickUtc).TotalSeconds;
                if (dt >= 0.0 && dt < 0.5)
                {
                    // Preserve anchor so 4 Hz Status.json bursts accumulate into a >= 0.5s delta.
                    preserveTickAnchor = true;
                }
                else if (dt >= 0.5 && dt <= 60.0)
                {
                    addSeconds = dt;
                    addLs = dt * EstimatedLsPerSupercruiseSecond;
                    addWearPct = (dt / 60.0) * WearPercentPerSupercruiseMinute;
                }
            }

            _lastShipKey = shipKey;
            _lastSupercruiseActive = inSc;
            if (!preserveTickAnchor)
                _lastTickUtc = now;
        }

        if (addWearPct > 0 && !string.IsNullOrEmpty(shipKey))
            ApplyWearDelta(state, shipKey, addSeconds, addLs, addWearPct, now);

        var prev = Volatile.Read(ref _current);
        var snap = RebuildCurrentSnapshot(state);
        if (snap != prev)
            PublishSnapshotUpdated(snap);
    }

    private void OnJournalEventReceived(GameJournalEvent ev)
    {
        if (Volatile.Read(ref _disposed) != 0 || ev.IsHistorical || ev.IsReplay || _fileWatcher.IsReplayMode)
            return;

        var state = _fileWatcher.State;
        string shipKey = ResolveShipKey(state);
        DateTimeOffset evUtc = ev.Timestamp == default ? DateTimeOffset.UtcNow : ev.Timestamp.ToUniversalTime();

        if (string.Equals(ev.EventType, "FSDJump", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(shipKey))
            {
                ApplyWearDelta(state, shipKey, 1.0, ArrivalSupercruiseBaselineLs, WearPercentPerHyperspaceJump, evUtc);
                PublishSnapshotUpdated(RebuildCurrentSnapshot(state));
            }
            return;
        }

        if (string.Equals(ev.EventType, "Died", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ev.EventType, "Resurrect", StringComparison.OrdinalIgnoreCase))
        {
            ResetActiveShipRecord(state, evUtc);
            PublishSnapshotUpdated(RebuildCurrentSnapshot(state));
            return;
        }

        if (string.Equals(ev.EventType, "Repair", StringComparison.OrdinalIgnoreCase))
        {
            if (IsRepairTargetEvent(ev.Data, "wear"))
            {
                ResetActiveShipRecord(state, evUtc);
                PublishSnapshotUpdated(RebuildCurrentSnapshot(state));
            }
            if (IsRepairTargetEvent(ev.Data, "paint"))
            {
                bool wasProtected = false;
                if (!string.IsNullOrEmpty(shipKey))
                {
                    lock (_syncLock)
                    {
                        if (_records.TryGetValue(shipKey, out var existing))
                        {
                            wasProtected = existing.ProtectZeroPaintjob;
                            _records[shipKey] = existing with
                            {
                                LastPaintRepairedUtc = evUtc,
                                LastUpdatedUtc = DateTimeOffset.UtcNow
                            };
                            _dirty = true;
                            _saveGeneration++;
                            ScheduleSaveLocked();
                        }
                    }
                }
                PublishSnapshotUpdated(RebuildCurrentSnapshot(state));
                if (wasProtected)
                {
                    string lang = UiLanguage;
                    string msg = string.Format(
                        LanguageCatalog.GetCulture(lang),
                        OperationsTranslations.ForLanguage(lang)["paintGuardRepairedWarningFmt"],
                        ResolveShipLabel(state));
                    PublishPaintWarning(msg);
                }
            }
        }
    }

    private static bool IsRepairTargetEvent(JsonElement data, string token)
    {
        if (data.ValueKind != JsonValueKind.Object)
            return false;

        if (JsonElementExtensions.GetStr(data, "Item") is string item &&
            item.Contains(token, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (data.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in items.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.String &&
                    entry.GetString() is string s &&
                    s.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void ApplyWearDelta(
        ShipState state,
        string shipKey,
        double addSeconds,
        double addLs,
        double subtractIntegrityPercent,
        DateTimeOffset nowUtc)
    {
        lock (_syncLock)
        {
            if (!_records.TryGetValue(shipKey, out var existing))
            {
                existing = new ShipIntegrityRecord(
                    shipKey,
                    ResolveShipLabel(state),
                    0,
                    0,
                    100.0,
                    nowUtc,
                    null);
            }

            double nextIntegrity = Math.Clamp(existing.EstimatedIntegrityPercent - Math.Max(0, subtractIntegrityPercent), 0.0, 100.0);
            _records[shipKey] = existing with
            {
                ShipLabel = ResolveShipLabel(state),
                AccumulatedSupercruiseSeconds = existing.AccumulatedSupercruiseSeconds + Math.Max(0, addSeconds),
                EstimatedSupercruiseLs = existing.EstimatedSupercruiseLs + Math.Max(0, addLs),
                EstimatedIntegrityPercent = Math.Round(nextIntegrity, 2),
                LastUpdatedUtc = nowUtc
            };
            _dirty = true;
            _saveGeneration++;
            ScheduleSaveLocked();
        }
    }

    private void ResetActiveShipRecord(ShipState state, DateTimeOffset nowUtc)
    {
        string shipKey = ResolveShipKey(state);
        if (string.IsNullOrEmpty(shipKey))
            return;

        lock (_syncLock)
        {
            bool keepPaintGuard = _records.TryGetValue(shipKey, out var prev) && prev.ProtectZeroPaintjob;
            DateTimeOffset? keepLastPaint = prev?.LastPaintRepairedUtc;
            _records[shipKey] = new ShipIntegrityRecord(
                shipKey,
                ResolveShipLabel(state),
                0,
                0,
                100.0,
                nowUtc,
                nowUtc,
                keepPaintGuard,
                keepLastPaint);
            _dirty = true;
            _saveGeneration++;
            ScheduleSaveLocked();
        }
    }

    private ShipIntegritySnapshot RebuildCurrentSnapshot(ShipState state)
    {
        string shipKey = ResolveShipKey(state);
        string shipLabel = ResolveShipLabel(state);
        ShipIntegrityRecord? record = null;

        if (!string.IsNullOrEmpty(shipKey))
        {
            lock (_syncLock)
                _records.TryGetValue(shipKey, out record);
        }

        double rawIntegrity = record?.EstimatedIntegrityPercent ?? 100.0;
        double integrity = double.IsFinite(rawIntegrity) ? Math.Clamp(rawIntegrity, 0.0, 100.0) : 100.0;
        double hullRes = Math.Round(70.0 + (0.30 * integrity), 1);
        double rawLs = record?.EstimatedSupercruiseLs ?? 0.0;
        double ls = double.IsFinite(rawLs) ? Math.Max(0.0, rawLs) : 0.0;
        double rawSec = record?.AccumulatedSupercruiseSeconds ?? 0.0;
        double mins = (double.IsFinite(rawSec) ? Math.Max(0.0, rawSec) : 0.0) / 60.0;
        bool needsMaint = integrity <= MaintenanceThresholdPercent;
        bool dockedReminder = state.Docked && needsMaint;
        string repairedDisp = record?.LastRepairedUtc is { } rep
            ? rep.ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.InvariantCulture)
            : "—";

        string status = dockedReminder
            ? string.Create(CultureInfo.InvariantCulture, $"{integrity:0.0}% · Hull {hullRes:0.0}% · Visit Advanced Maintenance (Repair Ship Integrity)")
            : needsMaint
                ? string.Create(CultureInfo.InvariantCulture, $"{integrity:0.0}% · Hull {hullRes:0.0}% · Supercruise wear (~{ls:N0} Ls)")
                : string.Create(CultureInfo.InvariantCulture, $"{integrity:0.0}% · Hull resistance {hullRes:0.0}% (Nominal)");

        bool protectPaint = record?.ProtectZeroPaintjob == true;
        bool paintDockedWarning = protectPaint && state.Docked;
        string paintMsg = paintDockedWarning
            ? "⚠ 0% Paint Trophy Guard active — do NOT click Repair Paint in Advanced Maintenance!"
            : (protectPaint ? "🛡 0% Paint Trophy Guard active" : "");

        var snap = new ShipIntegritySnapshot(
            shipKey,
            shipLabel,
            Math.Round(integrity, 1),
            hullRes,
            Math.Round(ls, 0),
            Math.Round(mins, 1),
            needsMaint,
            dockedReminder,
            status,
            repairedDisp,
            protectPaint,
            paintDockedWarning,
            paintMsg);

        Volatile.Write(ref _current, snap);
        return snap;
    }

    private long _saveGeneration;
    private bool _timerDisposed;

    private static string ResolveShipKey(ShipState state)
    {
        if (state.ShipId is long id && id >= 0)
            return $"id:{id.ToString(CultureInfo.InvariantCulture)}";
        if (!string.IsNullOrWhiteSpace(state.ShipTypeInternal) && state.ShipTypeInternal != "---")
            return $"type:{state.ShipTypeInternal.Trim().ToLowerInvariant()}";
        if (!string.IsNullOrWhiteSpace(state.ShipType) && state.ShipType != "---")
            return $"type:{state.ShipType.Trim().ToLowerInvariant()}";
        return "";
    }

    private static string ResolveShipLabel(ShipState state)
    {
        if (!string.IsNullOrWhiteSpace(state.ShipName) && state.ShipName != "---")
            return $"{state.ShipName} ({state.ShipType})";
        return string.IsNullOrWhiteSpace(state.ShipType) ? "---" : state.ShipType;
    }

    private void ScheduleSaveLocked()
    {
        if (_timerDisposed || Volatile.Read(ref _disposed) != 0)
            return;
        try { _saveTimer.Change(750, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
    }

    private void FlushPendingSave()
    {
        lock (_ioLock)
        {
            string path;
            List<ShipIntegrityRecord> snapshotList;
            long gen;
            lock (_syncLock)
            {
                if (!_dirty)
                    return;
                path = _storagePath;
                gen = _saveGeneration;
                snapshotList = _records.Values.ToList();
            }

            try
            {
                string json = JsonSerializer.Serialize(snapshotList, JsonOptions);
                JournalEventHelpers.AtomicWriteUtf8File(path, json);
                lock (_syncLock)
                {
                    if (_saveGeneration == gen && string.Equals(_storagePath, path, PathComparison))
                        _dirty = false;
                }
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("ShipIntegrity", $"Failed saving integrity state: {ex.Message}");
            }
        }
    }

    private void LoadFromDisk()
    {
        var loaded = ReadFromDisk(_storagePath);
        if (loaded is null)
            return;

        lock (_syncLock)
        {
            _records.Clear();
            foreach (var kv in loaded)
                _records[kv.Key] = kv.Value;
        }
    }

    private static Dictionary<string, ShipIntegrityRecord>? ReadFromDisk(string path)
    {
        try
        {
            if (!File.Exists(path) || JournalEventHelpers.HasReparsePointInPath(path))
                return null;
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > MaxFileBytes)
                return null;
            string json = File.ReadAllText(path);
            var list = JsonSerializer.Deserialize<List<ShipIntegrityRecord>>(json);
            if (list is null)
                return null;
            var map = new Dictionary<string, ShipIntegrityRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in list)
            {
                if (item is null || string.IsNullOrWhiteSpace(item.ShipKey))
                    continue;
                string key = item.ShipKey.Trim();
                double sec = double.IsFinite(item.AccumulatedSupercruiseSeconds) ? Math.Max(0.0, item.AccumulatedSupercruiseSeconds) : 0.0;
                double ls = double.IsFinite(item.EstimatedSupercruiseLs) ? Math.Max(0.0, item.EstimatedSupercruiseLs) : 0.0;
                double pct = double.IsFinite(item.EstimatedIntegrityPercent) ? Math.Clamp(item.EstimatedIntegrityPercent, 0.0, 100.0) : 100.0;
                map[key] = item with
                {
                    ShipKey = key,
                    ShipLabel = string.IsNullOrWhiteSpace(item.ShipLabel) ? key : item.ShipLabel.Trim(),
                    AccumulatedSupercruiseSeconds = sec,
                    EstimatedSupercruiseLs = ls,
                    EstimatedIntegrityPercent = pct
                };
            }
            return map;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("ShipIntegrity", $"Failed loading '{Path.GetFileName(path)}': {ex.Message}");
            return null;
        }
    }

    private void PublishSnapshotUpdated(ShipIntegritySnapshot snap)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(SnapshotUpdated))
        {
            try { handler(snap); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("ShipIntegrity", $"Snapshot subscriber failed: {ex.Message}"); }
        }
    }

    private void PublishPaintWarning(string warning)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(PaintRepairedWarningRaised))
        {
            try { handler(warning); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("ShipIntegrity", $"PaintWarning subscriber failed: {ex.Message}"); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        lock (_syncLock)
        {
            _timerDisposed = true;
            try { _saveTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
        }
        FlushPendingSave();
        lock (_syncLock)
        {
            try { _saveTimer.Dispose(); } catch { }
        }
    }
}
