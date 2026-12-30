// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/TacticalAndSurvival/AfkGuardianService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Monitors live ship shields, hull integrity, SLF status, turret
//              ammo, limpets, and fuel reserve while AFK Guardian mode is armed.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Monitors critical combat/AFK survival conditions while enabled and pulses repeating alarm events
/// until explicitly acknowledged by the commander.
/// </summary>
public sealed class AfkGuardianService : IDisposable
{
    public const double DefaultFuelThresholdPercent = 15.0;
    private const int PulseIntervalMs = 8000;

    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly Func<string>? _getLanguage;
    private readonly Lock _syncLock = new();
    private readonly Timer _pulseTimer;

    private sealed record CachedAfkSnapshot(long Version, string Lang, AfkGuardianSnapshot Snapshot);

    private readonly Dictionary<string, int> _lastAmmoTotals = new(StringComparer.OrdinalIgnoreCase);
    private string _lastShipKey = "";
    private readonly List<string> _triggeredReasons = new();

    private volatile bool _enabled;
    private bool _alarmActive;
    private string _activeReason = "";
    private DateTimeOffset? _triggeredAtUtc;
    private double _fuelThresholdPercent = DefaultFuelThresholdPercent;
    private bool? _lastShieldsUp;
    private bool _fuelLowLatched;
    private int _lastLimpetCount = -1;
    private long _stateVersion;
    private CachedAfkSnapshot? _cachedSnapshot;
    private bool _timerDisposed;
    private int _disposed;

    /// <summary>Raised outside locks whenever armed state, triggers, or threshold change.</summary>
    private IReadOnlyDictionary<string, string> Fl() =>
        FlightTranslations.ForLanguage(_getLanguage?.Invoke() ?? "en-GB");

    public event Action? Changed;

    /// <summary>Raised immediately on trigger and periodically while unacknowledged.</summary>
    public event Action<string>? AlarmPulseRaised;

    public AfkGuardianService(
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents,
        Func<string>? getLanguage = null)
    {
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));
        _getLanguage = getLanguage;
        _pulseTimer = new Timer(_ => AppDiagnosticsLogger.RunSafeTimerCallback("AfkGuardian", "OnPulseTimer", OnPulseTimer), null, Timeout.Infinite, Timeout.Infinite);

        _fileWatcher.StateUpdated += OnShipStateUpdated;
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
    }

    public AfkGuardianSnapshot SetEnabled(bool enabled)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return GetSnapshot();

        List<string>? immediateReasons = null;
        string? pulseMsg = null;

        lock (_syncLock)
        {
            if (_timerDisposed)
                return GetSnapshot();

            _enabled = enabled;
            if (!enabled)
            {
                _alarmActive = false;
                _fuelLowLatched = false;
                _activeReason = "";
                _triggeredAtUtc = null;
                _triggeredReasons.Clear();
                try { _pulseTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch (ObjectDisposedException) { }
            }
            else if (!_fileWatcher.IsReplayMode)
            {
                // Baseline current ammo & shield state when arming so idle zero ammo doesn't false-fire immediately
                CaptureBaselineLocked(_fileWatcher.State);
                immediateReasons = EvaluateStateTriggersLocked(_fileWatcher.State);
                if (immediateReasons.Count > 0)
                {
                    foreach (var r in immediateReasons)
                        RaiseAlarmLocked(r);
                    pulseMsg = string.Join(" · ", immediateReasons);
                }
            }
            Interlocked.Increment(ref _stateVersion);
        }

        if (pulseMsg is not null)
            PublishAlarmPulse(pulseMsg);
        PublishChanged();
        return GetSnapshot();
    }

    public AfkGuardianSnapshot ToggleEnabled()
    {
        bool current;
        lock (_syncLock)
            current = _enabled;
        return SetEnabled(!current);
    }

    /// <summary>
    /// Disarms and resets cached ship baseline when switching active commander profile.
    /// </summary>
    public void ResetForCommanderSwitch()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_syncLock)
        {
            _enabled = false;
            _alarmActive = false;
            _fuelLowLatched = false;
            _activeReason = "";
            _triggeredAtUtc = null;
            _triggeredReasons.Clear();
            _lastShipKey = "";
            _lastShieldsUp = null;
            _lastLimpetCount = -1;
            _lastAmmoTotals.Clear();
            if (!_timerDisposed)
            {
                try { _pulseTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch (ObjectDisposedException) { }
            }
            Interlocked.Increment(ref _stateVersion);
        }
        PublishChanged();
    }

    public AfkGuardianSnapshot AcknowledgeAlarm()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return GetSnapshot();

        lock (_syncLock)
        {
            _alarmActive = false;
            _activeReason = "";
            _triggeredReasons.Clear();
            _triggeredAtUtc = null;
            if (!_timerDisposed)
            {
                try { _pulseTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch (ObjectDisposedException) { }
            }
            Interlocked.Increment(ref _stateVersion);
        }

        PublishChanged();
        return GetSnapshot();
    }

    public AfkGuardianSnapshot SetFuelThresholdPercent(double thresholdPercent)
    {
        if (Volatile.Read(ref _disposed) != 0 || !double.IsFinite(thresholdPercent))
            return GetSnapshot();

        lock (_syncLock)
        {
            _fuelThresholdPercent = Math.Clamp(Math.Round(thresholdPercent, 1), 5.0, 50.0);
            _fuelLowLatched = false;
            Interlocked.Increment(ref _stateVersion);
        }

        PublishChanged();
        return GetSnapshot();
    }

    public AfkGuardianSnapshot GetSnapshot(string? language = null)
    {
        string lang = !string.IsNullOrWhiteSpace(language) ? language : (_getLanguage?.Invoke() ?? "en-GB");
        long curVer = Volatile.Read(ref _stateVersion);
        var cached = Volatile.Read(ref _cachedSnapshot);
        if (cached is not null &&
            cached.Version == curVer &&
            string.Equals(cached.Lang, lang, StringComparison.Ordinal))
        {
            return cached.Snapshot;
        }

        var flight = FlightTranslations.ForLanguage(lang);

        bool enabled;
        bool alarm;
        string reason;
        List<string> reasonsCopy;
        DateTimeOffset? triggeredAt;
        double threshold;
        long lockedVer;
        lock (_syncLock)
        {
            enabled = _enabled;
            alarm = _alarmActive;
            reason = _activeReason;
            reasonsCopy = new List<string>(_triggeredReasons);
            triggeredAt = _triggeredAtUtc;
            threshold = _fuelThresholdPercent;
            lockedVer = Volatile.Read(ref _stateVersion);
        }

        string statusBadge;
        string summary;
        if (!enabled)
        {
            statusBadge = flight.TryGetValue("afkGuardianStandbyBadge", out var sb) ? sb : "STANDBY";
            summary = flight.TryGetValue("afkGuardianOffSummary", out var off) ? off : "AFK Guardian disabled";
        }
        else if (alarm)
        {
            statusBadge = flight.TryGetValue("afkGuardianAlarmBadge", out var ab) ? ab : "⚠ ALARM";
            string fmt = flight.TryGetValue("afkGuardianAlarmFmt", out var af) ? af : "AFK ALARM: {0}";
            summary = string.Format(CultureInfo.InvariantCulture, fmt, reason);
        }
        else
        {
            statusBadge = flight.TryGetValue("afkGuardianArmedBadge", out var ar) ? ar : "🛡 ARMED";
            string fmt = flight.TryGetValue("afkGuardianArmedFmt", out var arm)
                ? arm
                : "Armed · Monitoring shields, hull, SLF, turret ammo & fuel (<{0:0}%)";
            summary = string.Format(CultureInfo.InvariantCulture, fmt, threshold);
        }

        var snap = new AfkGuardianSnapshot(
            enabled,
            alarm,
            reason,
            reasonsCopy,
            triggeredAt,
            threshold,
            statusBadge,
            summary);
        Volatile.Write(ref _cachedSnapshot, new CachedAfkSnapshot(lockedVer, lang, snap));
        return snap;
    }

    private void OnShipStateUpdated(ShipState state)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_enabled || state is null || _fileWatcher.IsReplayMode)
            return;

        string? triggeredMsg = null;
        bool stateUpdatedAlarm = false;

        lock (_syncLock)
        {
            if (!_enabled)
                return;

            var reasons = EvaluateStateTriggersLocked(state);
            if (reasons.Count > 0)
            {
                foreach (var r in reasons)
                {
                    if (RaiseAlarmLocked(r))
                        stateUpdatedAlarm = true;
                }
                triggeredMsg = string.Join(" · ", reasons);
            }
        }

        if (stateUpdatedAlarm)
        {
            if (triggeredMsg is not null)
                PublishAlarmPulse(triggeredMsg);
            PublishChanged();
        }
    }

    private void OnJournalEventReceived(GameJournalEvent ev)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_enabled || ev.IsHistorical || ev.IsReplay || _fileWatcher.IsReplayMode || ev.Data.ValueKind != JsonValueKind.Object)
            return;

        var fl = Fl();
        string? triggerReason = null;
        switch (ev.EventType)
        {
            case "ShieldState":
            {
                if (ev.Data.TryGetProperty("ShieldsUp", out var su) && su.ValueKind == JsonValueKind.False)
                    triggerReason = fl["afkReasonShieldsOffline"];
                break;
            }
            case "HullDamage":
            {
                bool isFighter = ev.Data.TryGetProperty("Fighter", out var fProp) && fProp.ValueKind == JsonValueKind.True;
                bool playerPilot = !ev.Data.TryGetProperty("PlayerPilot", out var ppProp) || ppProp.ValueKind != JsonValueKind.False;
                if (!isFighter && playerPilot)
                    triggerReason = fl["afkReasonHullDamage"];
                break;
            }
            case "FighterDestroyed":
                triggerReason = fl["afkReasonSlfDestroyed"];
                break;
            case "Interdicted":
                triggerReason = fl["afkReasonInterdicted"];
                break;
            default:
                return;
        }

        if (string.IsNullOrWhiteSpace(triggerReason))
            return;

        bool raisedNow = false;
        lock (_syncLock)
        {
            if (!_enabled)
                return;
            raisedNow = RaiseAlarmLocked(triggerReason);
        }

        if (raisedNow)
        {
            PublishAlarmPulse(triggerReason);
            PublishChanged();
        }
    }

    private static string ResolveShipKey(ShipState state)
    {
        if (state.ShipId > 0)
            return string.Create(CultureInfo.InvariantCulture, $"id:{state.ShipId}");
        if (!string.IsNullOrWhiteSpace(state.ShipTypeInternal))
            return state.ShipTypeInternal.Trim();
        return state.ShipType?.Trim() ?? "";
    }

    private void CaptureBaselineLocked(ShipState state)
    {
        _lastShipKey = ResolveShipKey(state);
        _lastShieldsUp = state.HasStatusTelemetry && state.InMainShip ? state.ShieldsUp : null;
        _fuelLowLatched = false;
        _lastLimpetCount = state.HasLimpetController ? state.LimpetCount : -1;
        _lastAmmoTotals.Clear();
        foreach (var mod in state.ShipModules)
        {
            if (mod is null)
                continue;
            if (mod.AmmoInClip.HasValue || mod.AmmoInHopper.HasValue)
            {
                string key = !string.IsNullOrWhiteSpace(mod.Slot) ? mod.Slot : mod.Item;
                if (!string.IsNullOrWhiteSpace(key))
                    _lastAmmoTotals[key] = (mod.AmmoInClip ?? 0) + (mod.AmmoInHopper ?? 0);
            }
        }
    }

    private List<string> EvaluateStateTriggersLocked(ShipState state)
    {
        var reasons = new List<string>();
        if (!state.InMainShip || !state.HasStatusTelemetry)
            return reasons;

        var fl = Fl();
        // 1. Shields collapsed transition (True -> False) while AFK armed
        if (_lastShieldsUp == true && !state.ShieldsUp)
            reasons.Add(fl["afkReasonShieldsDropped"]);
        _lastShieldsUp = state.ShieldsUp;

        // 2. Fuel threshold / reserve tank warning with recovery hysteresis so Acknowledge silences re-triggers
        if (state.HasFuelTelemetry && state.HasFuelCapacity &&
            double.IsFinite(state.FuelMax) && state.FuelMax > 0 &&
            double.IsFinite(state.FuelMain) && double.IsFinite(state.FuelReservoir))
        {
            double pct = ((Math.Max(0, state.FuelMain) + Math.Max(0, state.FuelReservoir)) / state.FuelMax) * 100.0;
            bool isLowFuel = pct <= _fuelThresholdPercent || state.FuelMain <= 0.1;
            if (isLowFuel && !_fuelLowLatched)
            {
                _fuelLowLatched = true;
                reasons.Add(string.Format(CultureInfo.InvariantCulture, fl["afkReasonFuelCriticalFmt"], pct.ToString("0.0", CultureInfo.InvariantCulture)));
            }
            else if (!isLowFuel && pct > _fuelThresholdPercent + 2.0 && state.FuelMain > 0.2)
            {
                _fuelLowLatched = false;
            }
        }

        // Detect ship swap so weapon slots changing from ammo > 0 to 0 across ships never false-alarm.
        string currentShipKey = ResolveShipKey(state);
        bool shipSwapped = !string.IsNullOrEmpty(_lastShipKey) &&
                           !string.IsNullOrEmpty(currentShipKey) &&
                           !string.Equals(_lastShipKey, currentShipKey, StringComparison.OrdinalIgnoreCase);
        if (shipSwapped)
        {
            CaptureBaselineLocked(state);
            return reasons;
        }
        if (string.IsNullOrEmpty(_lastShipKey) && !string.IsNullOrEmpty(currentShipKey))
            _lastShipKey = currentShipKey;

        // 3. Weapon / turret ammunition exhausted transition (>0 -> 0)
        foreach (var mod in state.ShipModules)
        {
            if (mod is null || (!mod.AmmoInClip.HasValue && !mod.AmmoInHopper.HasValue))
                continue;
            string key = !string.IsNullOrWhiteSpace(mod.Slot) ? mod.Slot : mod.Item;
            if (string.IsNullOrWhiteSpace(key))
                continue;

            int total = (mod.AmmoInClip ?? 0) + (mod.AmmoInHopper ?? 0);
            bool depleted = _lastAmmoTotals.TryGetValue(key, out int prev) && prev > 0 && total == 0;
            _lastAmmoTotals[key] = total;
            if (depleted)
            {
                string modName = string.IsNullOrWhiteSpace(mod.DisplayName) ? key : mod.DisplayName;
                reasons.Add(string.Format(CultureInfo.InvariantCulture, fl["afkReasonAmmoDepletedFmt"], modName));
            }
        }

        // 4. Limpet controller supply exhausted transition (>0 -> 0)
        if (state.HasLimpetController)
        {
            bool limpetsEmpty = _lastLimpetCount > 0 && state.LimpetCount == 0;
            _lastLimpetCount = state.LimpetCount;
            if (limpetsEmpty)
                reasons.Add(fl["afkReasonLimpetsDepleted"]);
        }

        return reasons;
    }

    private bool RaiseAlarmLocked(string reason)
    {
        bool newlyAdded = false;
        if (!_triggeredReasons.Contains(reason, StringComparer.OrdinalIgnoreCase))
        {
            _triggeredReasons.Insert(0, reason);
            if (_triggeredReasons.Count > 8)
                _triggeredReasons.RemoveRange(8, _triggeredReasons.Count - 8);
            newlyAdded = true;
        }

        bool wasInactive = !_alarmActive;
        bool reasonChanged = !string.Equals(_activeReason, reason, StringComparison.Ordinal);
        _alarmActive = true;
        _activeReason = reason;
        _triggeredAtUtc ??= DateTimeOffset.UtcNow;

        if (!_timerDisposed && Volatile.Read(ref _disposed) == 0 && wasInactive)
        {
            try { _pulseTimer.Change(PulseIntervalMs, PulseIntervalMs); }
            catch (ObjectDisposedException) { }
        }

        if (wasInactive || newlyAdded || reasonChanged)
            Interlocked.Increment(ref _stateVersion);

        return wasInactive || newlyAdded;
    }

    private void OnPulseTimer()
    {
        if (Volatile.Read(ref _disposed) != 0 || _fileWatcher.IsReplayMode)
            return;

        string? msg = null;
        lock (_syncLock)
        {
            if (_enabled && _alarmActive && !string.IsNullOrWhiteSpace(_activeReason))
                msg = _activeReason;
        }

        if (msg is not null)
            PublishAlarmPulse(msg);
    }

    private void PublishChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(Changed))
        {
            try { handler(); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("AfkGuardian", $"Changed subscriber failed: {ex.Message}"); }
        }
    }

    private void PublishAlarmPulse(string msg)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(AlarmPulseRaised))
        {
            try { handler(msg); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("AfkGuardian", $"AlarmPulse subscriber failed: {ex.Message}"); }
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
            try { _pulseTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
            try { _pulseTimer.Dispose(); } catch { }
        }
    }
}
