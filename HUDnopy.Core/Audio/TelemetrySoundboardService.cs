// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Audio/TelemetrySoundboardService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Subtle non-verbal cockpit acoustic telemetry soundboard (fuel full,
//              critical hull <=30%, high-value scan, FSD cooldown ready, docking)
//              synthesized cleanly via NAudio without blocking voice TTS.
// -----------------------------------------------------------------------------

using System;
using System.Text.Json;
using System.Threading;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Emits short, clean commercial/sci-fi instrument cues for discrete cockpit state transitions.
/// </summary>
public sealed class TelemetrySoundboardService : IDisposable
{
    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _watcher;
    private readonly IGameEventSource _eventHub;
    private readonly AlertSoundService? _alertSounds;
    private readonly Lock _sync = new();

    private bool _hasBaselineState;
    private bool _lastReplayMode;
    private bool _wasFuelFull;
    private bool _hullCriticalArmed = true;
    private bool _highGCreakArmed = true;
    private bool _prevFsdCooldown;
    private DateTimeOffset _lastFuelCueUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastScoopActiveUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastHighGCueUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastNeutronCueUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastThermalCueUtc = DateTimeOffset.MinValue;
    private string _lastCuePlayed = "";
    private string _pendingJumpStarClass = "";
    private SoundboardSnapshot _currentSnapshot = SoundboardSnapshot.Empty;
    private int _disposed;

    /// <summary>Raised outside locks whenever a soundboard cue triggers (even in headless tests).</summary>
    public event Action<string>? CuePlayed;

    /// <summary>Raised outside locks when soundboard settings or last-played cue changes.</summary>
    public event Action<SoundboardSnapshot>? SnapshotUpdated;

    /// <summary>Latest immutable soundboard snapshot.</summary>
    public SoundboardSnapshot CurrentSnapshot => Volatile.Read(ref _currentSnapshot);

    /// <summary>
    /// Initializes the telemetry soundboard and subscribes to state/journal feeds.
    /// </summary>
    public TelemetrySoundboardService(
        ConfigService configService,
        EliteFileWatcherService watcher,
        IGameEventSource eventHub,
        AlertSoundService? alertSounds)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _watcher = watcher ?? throw new ArgumentNullException(nameof(watcher));
        _eventHub = eventHub ?? throw new ArgumentNullException(nameof(eventHub));
        _alertSounds = alertSounds;

        var (enabled, gainPercent) = ReadConfigSnapshot();
        lock (_sync)
            _currentSnapshot = BuildSnapshotLocked(enabled, gainPercent);

        _watcher.StateUpdated += OnStateUpdated;
        _eventHub.JournalEventReceived += OnJournalEventReceived;
    }

    /// <summary>Enables or disables the cockpit acoustic soundboard cleanly.</summary>
    public void SetEnabled(bool enabled)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        int gainPercent;
        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.EnableCockpitSoundboard = enabled;
            gainPercent = _configService.Current.CockpitSoundboardGainPercent;
        }
        _configService.Save();

        SoundboardSnapshot snap;
        lock (_sync)
        {
            snap = BuildSnapshotLocked(enabled, gainPercent);
            Volatile.Write(ref _currentSnapshot, snap);
        }
        PublishSnapshot(snap);
    }

    /// <summary>Plays a specific soundboard cue immediately for user auditioning or testing.</summary>
    public bool PreviewCue(string? cueId)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(cueId))
            return false;

        string clean = cueId.Trim().ToLowerInvariant();
        if (!IsKnownCue(clean))
            return false;

        DispatchCueAudioAndNotify(clean);
        return true;
    }

    private void OnStateUpdated(ShipState state)
    {
        if (Volatile.Read(ref _disposed) != 0 || state is null)
            return;

        var (enabled, _) = ReadConfigSnapshot();
        string? cueToTrigger = null;
        lock (_sync)
        {
            if (!state.IsGameDetected || !state.HasStatusTelemetry)
            {
                _hasBaselineState = false;
                _wasFuelFull = false;
                _hullCriticalArmed = true;
                _highGCreakArmed = true;
                _prevFsdCooldown = false;
                _lastScoopActiveUtc = DateTimeOffset.MinValue;
                return;
            }

            bool inReplay = _watcher.IsReplayMode;
            bool inShipWithFuel = state.InMainShip &&
                state.HasFuelTelemetry && state.HasFuelCapacity &&
                double.IsFinite(state.FuelMain) && double.IsFinite(state.FuelMax) && state.FuelMax > 0;
            double fuelRatio = inShipWithFuel ? state.FuelMain / state.FuelMax : 0.0;
            bool fuelFull = inShipWithFuel && fuelRatio >= 0.99;
            bool fuelBelowRearm = inShipWithFuel && fuelRatio < 0.94;
            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            if (inShipWithFuel && state.ScoopingFuel && !state.Docked)
                _lastScoopActiveUtc = nowUtc;
            bool scoopedRecently = (nowUtc - _lastScoopActiveUtc).TotalSeconds <= 10.0;
            bool hullLow = state.InMainShip && state.HasHullTelemetry &&
                double.IsFinite(state.HullHealth) && state.HullHealth > 0 && state.HullHealth <= 30.0;
            bool cooldown = state.InMainShip && state.FsdCooldown;

            bool inHighGApproach = state.InMainShip && !state.Docked && !state.Landed && !state.Supercruise &&
                state.ApproachBodyGravityG is double gVal && double.IsFinite(gVal) && gVal >= 2.0;
            bool clearHighG = !state.InMainShip || state.Docked || state.Landed || state.Supercruise ||
                !state.ApproachBodyGravityG.HasValue || !double.IsFinite(state.ApproachBodyGravityG.Value) ||
                state.ApproachBodyGravityG.Value < 1.8;

            if (inReplay)
            {
                _hasBaselineState = true;
                _lastReplayMode = true;
                _wasFuelFull = fuelFull;
                _hullCriticalArmed = !hullLow;
                _highGCreakArmed = !inHighGApproach;
                _prevFsdCooldown = cooldown;
                return;
            }

            if (!_hasBaselineState || inReplay != _lastReplayMode)
            {
                _hasBaselineState = true;
                _lastReplayMode = inReplay;
                _wasFuelFull = fuelFull;
                _hullCriticalArmed = !hullLow;
                _highGCreakArmed = !inHighGApproach;
                _prevFsdCooldown = cooldown;
                return;
            }

            if (hullLow && _hullCriticalArmed)
            {
                _hullCriticalArmed = false;
                if (enabled)
                    cueToTrigger = "hull_critical_30";
            }
            else if (state.InMainShip && state.HasHullTelemetry && double.IsFinite(state.HullHealth) && state.HullHealth > 35.0)
            {
                _hullCriticalArmed = true;
            }

            if (_prevFsdCooldown && !cooldown && state.InMainShip && enabled)
                cueToTrigger ??= "fsd_ready";
            _prevFsdCooldown = cooldown;

            if (inShipWithFuel)
            {
                if (fuelFull && !_wasFuelFull)
                {
                    _wasFuelFull = true;
                    if (!state.Docked && scoopedRecently && enabled && cueToTrigger is null &&
                        (nowUtc - _lastFuelCueUtc).TotalSeconds >= 15.0)
                    {
                        _lastFuelCueUtc = nowUtc;
                        cueToTrigger = "fuel_scoop_full";
                    }
                }
                else if (fuelBelowRearm)
                {
                    _wasFuelFull = false;
                }
            }

            if (inHighGApproach && _highGCreakArmed)
            {
                _highGCreakArmed = false;
                if (enabled && cueToTrigger is null &&
                    (nowUtc - _lastHighGCueUtc).TotalSeconds >= 45.0)
                {
                    _lastHighGCueUtc = nowUtc;
                    cueToTrigger = "high_g_creak";
                }
            }
            else if (clearHighG)
            {
                _highGCreakArmed = true;
            }
        }

        if (cueToTrigger is not null)
            DispatchCueAudioAndNotify(cueToTrigger);
    }

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (gameEvent.IsHistorical || gameEvent.IsReplay)
            return;

        // Track jump star class and resets even when disabled so enabling mid-jump stays accurate.
        if (gameEvent.EventType == "StartJump")
        {
            if (string.Equals(GetString(gameEvent.Data, "JumpType"), "Hyperspace", StringComparison.OrdinalIgnoreCase))
            {
                string sc = GetString(gameEvent.Data, "StarClass");
                lock (_sync)
                    _pendingJumpStarClass = sc;
            }
            return;
        }
        if (gameEvent.EventType is "LoadGame" or "Died" or "ShipyardSwap")
        {
            lock (_sync)
            {
                _pendingJumpStarClass = "";
                _hasBaselineState = false;
                _wasFuelFull = false;
                _hullCriticalArmed = true;
                _highGCreakArmed = true;
                _prevFsdCooldown = false;
                _lastScoopActiveUtc = DateTimeOffset.MinValue;
            }
            return;
        }

        if (!ReadConfigSnapshot().Enabled)
        {
            if (gameEvent.EventType == "FSDJump")
            {
                lock (_sync)
                    _pendingJumpStarClass = "";
            }
            return;
        }

        string? cue = null;
        switch (gameEvent.EventType)
        {
            case "Scan":
            {
                string planetClass = GetString(gameEvent.Data, "PlanetClass");
                string terraform = GetString(gameEvent.Data, "TerraformState");
                if (planetClass.Contains("Earthlike", StringComparison.OrdinalIgnoreCase) ||
                    planetClass.Contains("Water world", StringComparison.OrdinalIgnoreCase) ||
                    planetClass.Contains("Ammonia world", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(terraform, "Terraformable", StringComparison.OrdinalIgnoreCase))
                {
                    cue = "high_value_scan";
                }
                break;
            }

            case "ScanOrganic":
            {
                string scanType = GetString(gameEvent.Data, "ScanType");
                if (string.Equals(scanType, "Analyse", StringComparison.OrdinalIgnoreCase))
                    cue = "high_value_scan";
                break;
            }

            case "DockingGranted":
                cue = "docking_granted";
                break;

            case "JetConeBoost":
                lock (_sync)
                {
                    var now = DateTimeOffset.UtcNow;
                    if ((now - _lastNeutronCueUtc).TotalSeconds >= 15.0)
                    {
                        _lastNeutronCueUtc = now;
                        cue = "neutron_crackle";
                    }
                }
                break;

            case "FSDJump":
            {
                string starClass;
                lock (_sync)
                {
                    starClass = _pendingJumpStarClass;
                    _pendingJumpStarClass = "";
                    if (string.IsNullOrWhiteSpace(starClass))
                        starClass = GetString(gameEvent.Data, "StarClass");
                    if (string.Equals(starClass, "N", StringComparison.OrdinalIgnoreCase) ||
                        starClass.StartsWith("D", StringComparison.OrdinalIgnoreCase))
                    {
                        var now = DateTimeOffset.UtcNow;
                        if ((now - _lastNeutronCueUtc).TotalSeconds >= 15.0)
                        {
                            _lastNeutronCueUtc = now;
                            cue = "neutron_crackle";
                        }
                    }
                }
                break;
            }

            case "HeatWarning":
                lock (_sync)
                {
                    var now = DateTimeOffset.UtcNow;
                    if ((now - _lastThermalCueUtc).TotalSeconds >= 15.0)
                    {
                        _lastThermalCueUtc = now;
                        cue = "thermal_pulse";
                    }
                }
                break;
        }

        if (cue is not null)
            DispatchCueAudioAndNotify(cue);
    }

    private void DispatchCueAudioAndNotify(string cueId)
    {
        var (enabled, gainPercent) = ReadConfigSnapshot();
        double gain = Math.Clamp(gainPercent, 0, 100) / 100.0;
        if (gain > 0.01 && _alertSounds is not null)
        {
            switch (cueId)
            {
                case "fuel_scoop_full":
                    _alertSounds.PlayInstrumentSequence("fuel_scoop_full", [(880.0, 75), (1174.66, 110)], gapMs: 18, gainScale: gain);
                    break;
                case "hull_critical_30":
                    _alertSounds.PlayInstrumentSequence("hull_critical_30", [(311.13, 110), (261.63, 145)], gapMs: 18, gainScale: gain);
                    break;
                case "high_value_scan":
                    _alertSounds.PlayInstrumentSequence("high_value_scan", [(739.99, 75), (987.77, 110)], gapMs: 18, gainScale: gain);
                    break;
                case "fsd_ready":
                    _alertSounds.PlayInstrumentTone(659.25, 80, gain);
                    break;
                case "docking_granted":
                    _alertSounds.PlayInstrumentSequence("docking_granted", [(587.33, 80), (880.0, 105)], gapMs: 18, gainScale: gain);
                    break;
                case "high_g_creak":
                    _alertSounds.PlayInstrumentSequence("high_g_creak", [(92.5, 160), (73.42, 220)], gapMs: 28, gainScale: gain * 0.75);
                    break;
                case "neutron_crackle":
                    _alertSounds.PlayInstrumentSequence("neutron_crackle", [(1480.0, 32), (1975.5, 24), (1318.5, 40)], gapMs: 14, gainScale: gain * 0.7);
                    break;
                case "thermal_pulse":
                    _alertSounds.PlayInstrumentSequence("thermal_pulse", [(196.0, 130), (146.83, 180)], gapMs: 20, gainScale: gain * 0.85);
                    break;
            }
        }

        SoundboardSnapshot snap;
        lock (_sync)
        {
            _lastCuePlayed = cueId;
            snap = BuildSnapshotLocked(enabled, gainPercent);
            Volatile.Write(ref _currentSnapshot, snap);
        }

        foreach (var h in Delegate.EnumerateInvocationList(CuePlayed))
        {
            try { h(cueId); }
            catch (Exception ex) { AppDiagnosticsLogger.Error("TelemetrySoundboard", "Cue subscriber failed.", ex); }
        }

        PublishSnapshot(snap);
    }

    private (bool Enabled, int GainPercent) ReadConfigSnapshot()
    {
        lock (ConfigService.StateSyncRoot)
        {
            return (_configService.Current.EnableCockpitSoundboard,
                _configService.Current.CockpitSoundboardGainPercent);
        }
    }

    private SoundboardSnapshot BuildSnapshotLocked(bool enabled, int gainPercent) => new(
        Enabled: enabled,
        GainPercent: gainPercent,
        LastCuePlayed: _lastCuePlayed,
        Cues: SoundboardSnapshot.DefaultCues);

    private static bool IsKnownCue(string cueId) =>
        cueId is "fuel_scoop_full" or "hull_critical_30" or "high_value_scan" or "fsd_ready" or "docking_granted"
            or "high_g_creak" or "neutron_crackle" or "thermal_pulse";

    private static string GetString(JsonElement data, string propName)
    {
        if (data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty(propName, out var el) &&
            el.ValueKind == JsonValueKind.String)
            return el.GetString() ?? "";
        return "";
    }

    private void PublishSnapshot(SoundboardSnapshot snap)
    {
        foreach (var h in Delegate.EnumerateInvocationList(SnapshotUpdated))
        {
            try { h(snap); }
            catch (Exception ex) { AppDiagnosticsLogger.Error("TelemetrySoundboard", "Snapshot subscriber failed.", ex); }
        }
    }

    /// <summary>Unsubscribes cleanly from telemetry feeds; safe against double-dispose.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _watcher.StateUpdated -= OnStateUpdated;
        _eventHub.JournalEventReceived -= OnJournalEventReceived;
    }
}
