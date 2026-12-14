// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/TacticalAndSurvival/AfkGuardianService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Monitors live ship shields, hull integrity, SLF status, turret
//              ammo, limpets, and fuel reserve while AFK Guardian mode is armed.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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

    private readonly Dictionary<string, int> _lastAmmoTotals = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _triggeredReasons = new();

    private bool _enabled;
    private bool _alarmActive;
    private string _activeReason = "";
    private DateTimeOffset? _triggeredAtUtc;
    private double _fuelThresholdPercent = DefaultFuelThresholdPercent;
    private bool? _lastShieldsUp;
    private bool _fuelLowLatched;
    private int _lastLimpetCount = -1;
    private int _disposed;

    /// <summary>Raised outside locks whenever armed state, triggers, or threshold change.</summary>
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
        _pulseTimer = new Timer(_ => OnPulseTimer(), null, Timeout.Infinite, Timeout.Infinite);

        _fileWatcher.StateUpdated += OnShipStateUpdated;
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
    }

    public AfkGuardianSnapshot SetEnabled(bool enabled)
    {
        bool raisePulse = false;
        string? pulseMsg = null;

        lock (_syncLock)
        {
            _enabled = enabled;
            if (!enabled)
            {
                _alarmActive = false;
                _fuelLowLatched = false;
                _activeReason = "";
                _triggeredAtUtc = null;
                _triggeredReasons.Clear();
                _pulseTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }
            else
            {
                // Baseline current ammo & shield state when arming so idle zero ammo doesn't false-fire immediately
                CaptureBaselineLocked(_fileWatcher.State);
                if (EvaluateStateTriggerLocked(_fileWatcher.State, out string? immediateReason) && immediateReason is not null)
                {
                    RaiseAlarmLocked(immediateReason);
                    raisePulse = true;
                    pulseMsg = immediateReason;
                }
            }
        }

        if (raisePulse && pulseMsg is not null)
            AlarmPulseRaised?.Invoke(pulseMsg);
        Changed?.Invoke();
        return GetSnapshot();
    }

    public AfkGuardianSnapshot ToggleEnabled()
    {
        bool current;
        lock (_syncLock)
            current = _enabled;
        return SetEnabled(!current);
    }

    public AfkGuardianSnapshot AcknowledgeAlarm()
    {
        lock (_syncLock)
        {
            _alarmActive = false;
            _activeReason = "";
            _triggeredReasons.Clear();
            _triggeredAtUtc = null;
            _pulseTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        Changed?.Invoke();
        return GetSnapshot();
    }

    public AfkGuardianSnapshot SetFuelThresholdPercent(double thresholdPercent)
    {
        if (!double.IsFinite(thresholdPercent))
            return GetSnapshot();

        lock (_syncLock)
        {
            _fuelThresholdPercent = Math.Clamp(Math.Round(thresholdPercent, 1), 5.0, 50.0);
            _fuelLowLatched = false;
        }

        Changed?.Invoke();
        return GetSnapshot();
    }

    public AfkGuardianSnapshot GetSnapshot(string? language = null)
    {
        string lang = !string.IsNullOrWhiteSpace(language) ? language : (_getLanguage?.Invoke() ?? "en-GB");
        var flight = FlightTranslations.ForLanguage(lang);

        bool enabled;
        bool alarm;
        string reason;
        List<string> reasonsCopy;
        DateTimeOffset? triggeredAt;
        double threshold;
        lock (_syncLock)
        {
            enabled = _enabled;
            alarm = _alarmActive;
            reason = _activeReason;
            reasonsCopy = _triggeredReasons.ToList();
            triggeredAt = _triggeredAtUtc;
            threshold = _fuelThresholdPercent;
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

        return new AfkGuardianSnapshot(
            enabled,
            alarm,
            reason,
            reasonsCopy,
            triggeredAt,
            threshold,
            statusBadge,
            summary);
    }

    private void OnShipStateUpdated(ShipState state)
    {
        if (Volatile.Read(ref _disposed) != 0 || state is null || _fileWatcher.IsReplayMode)
            return;

        string? triggeredMsg = null;
        bool stateUpdatedAlarm = false;

        lock (_syncLock)
        {
            if (!_enabled)
            {
                CaptureBaselineLocked(state);
                return;
            }

            if (EvaluateStateTriggerLocked(state, out string? reason) && reason is not null)
            {
                stateUpdatedAlarm = RaiseAlarmLocked(reason);
                triggeredMsg = reason;
            }
        }

        if (stateUpdatedAlarm)
        {
            if (triggeredMsg is not null)
                AlarmPulseRaised?.Invoke(triggeredMsg);
            Changed?.Invoke();
        }
    }

    private void OnJournalEventReceived(GameJournalEvent ev)
    {
        if (Volatile.Read(ref _disposed) != 0 || ev.IsHistorical || ev.IsReplay || _fileWatcher.IsReplayMode)
            return;

        string? triggerReason = null;
        switch (ev.EventType)
        {
            case "ShieldState":
            {
                bool shieldsUp = ev.Data.TryGetProperty("ShieldsUp", out var su) &&
                                 su.ValueKind == JsonValueKind.True;
                if (!shieldsUp)
                    triggerReason = "Shields offline (ShieldState)";
                break;
            }
            case "HullDamage":
                triggerReason = "Hull taking damage";
                break;
            case "FighterDestroyed":
                triggerReason = "SLF fighter destroyed";
                break;
            case "Interdicted":
                triggerReason = "Hostile interdiction";
                break;
            default:
                return;
        }

        bool raisedNow = false;
        lock (_syncLock)
        {
            if (!_enabled || string.IsNullOrWhiteSpace(triggerReason))
                return;
            raisedNow = RaiseAlarmLocked(triggerReason);
        }

        if (raisedNow)
        {
            AlarmPulseRaised?.Invoke(triggerReason!);
            Changed?.Invoke();
        }
    }

    private void CaptureBaselineLocked(ShipState state)
    {
        _lastShieldsUp = state.HasStatusTelemetry && state.InMainShip ? state.ShieldsUp : null;
        _fuelLowLatched = false;
        _lastLimpetCount = state.HasLimpetController ? state.LimpetCount : -1;
        _lastAmmoTotals.Clear();
        foreach (var mod in state.ShipModules)
        {
            if (mod.AmmoInClip.HasValue || mod.AmmoInHopper.HasValue)
            {
                string key = !string.IsNullOrWhiteSpace(mod.Slot) ? mod.Slot : mod.Item;
                if (!string.IsNullOrWhiteSpace(key))
                    _lastAmmoTotals[key] = (mod.AmmoInClip ?? 0) + (mod.AmmoInHopper ?? 0);
            }
        }
    }

    private bool EvaluateStateTriggerLocked(ShipState state, out string? triggerReason)
    {
        triggerReason = null;
        if (!state.InMainShip || !state.HasStatusTelemetry)
            return false;

        // Evaluate all conditions and keep baselines updated even if an earlier trigger fires.

        // 1. Shields collapsed transition (True -> False) while AFK armed
        if (_lastShieldsUp == true && !state.ShieldsUp)
            triggerReason ??= "Shields dropped below safety";
        _lastShieldsUp = state.ShieldsUp;

        // 2. Fuel threshold / reserve tank warning with recovery hysteresis so Acknowledge silences re-triggers
        if (state.HasFuelTelemetry && state.HasFuelCapacity && state.FuelMax > 0)
        {
            double pct = ((state.FuelMain + state.FuelReservoir) / state.FuelMax) * 100.0;
            bool isLowFuel = pct <= _fuelThresholdPercent || state.FuelMain <= 0.1;
            if (isLowFuel && !_fuelLowLatched)
            {
                _fuelLowLatched = true;
                triggerReason ??= string.Create(CultureInfo.InvariantCulture, $"Fuel critical ({pct:0.0}% remaining)");
            }
            else if (!isLowFuel && pct > _fuelThresholdPercent + 2.0 && state.FuelMain > 0.2)
            {
                _fuelLowLatched = false;
            }
        }

        // 3. Weapon / turret ammunition exhausted transition (>0 -> 0)
        foreach (var mod in state.ShipModules)
        {
            if (!mod.AmmoInClip.HasValue && !mod.AmmoInHopper.HasValue)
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
                triggerReason ??= $"Turret/weapon ammo depleted ({modName})";
            }
        }

        // 4. Limpet controller supply exhausted transition (>0 -> 0)
        if (state.HasLimpetController)
        {
            bool limpetsEmpty = _lastLimpetCount > 0 && state.LimpetCount == 0;
            _lastLimpetCount = state.LimpetCount;
            if (limpetsEmpty)
                triggerReason ??= "Collector/limpet supply depleted";
        }

        return triggerReason is not null;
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
        _alarmActive = true;
        _activeReason = reason;
        _triggeredAtUtc ??= DateTimeOffset.UtcNow;

        if (Volatile.Read(ref _disposed) == 0 && wasInactive)
            _pulseTimer.Change(PulseIntervalMs, PulseIntervalMs);

        return wasInactive || newlyAdded;
    }

    private void OnPulseTimer()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        string? msg = null;
        lock (_syncLock)
        {
            if (_enabled && _alarmActive && !string.IsNullOrWhiteSpace(_activeReason))
                msg = _activeReason;
        }

        if (msg is not null)
            AlarmPulseRaised?.Invoke(msg);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        try { _pulseTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
        _pulseTimer.Dispose();
    }
}
