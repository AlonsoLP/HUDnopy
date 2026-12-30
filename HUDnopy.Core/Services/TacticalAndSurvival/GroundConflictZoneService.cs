// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/TacticalAndSurvival/GroundConflictZoneService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Tracks Frontline Solutions Odyssey Ground Conflict Zone (GCZ)
//              rounds, combat bond credits/hour, win/loss ratio, and relog
//              shuttle reminders.
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Threading;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Tracks Odyssey Frontline Solutions Ground Conflict Zones (GCZ) from Journal events.
/// </summary>
public sealed class GroundConflictZoneService : IDisposable
{
    private static readonly TimeSpan RelogReminderThreshold = TimeSpan.FromSeconds(90);

    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly Lock _sync = new();

    private GroundConflictZoneSnapshot _current = GroundConflictZoneSnapshot.Empty;
    private bool _active;
    private string _starSystem = "";
    private string _settlement = "";
    private int _roundKills;
    private long _roundBonds;
    private int _rounds;
    private int _wins;
    private int _losses;
    private int _sessionKills;
    private long _sessionBonds;
    private DateTimeOffset? _sessionStartedUtc;
    private DateTimeOffset? _lastBondUtc;
    private bool _relogReminder;
    private volatile bool _needsRelogCheck;
    private int _disposed;

    public GroundConflictZoneSnapshot Current => Volatile.Read(ref _current);

    public GroundConflictZoneSnapshot GetSnapshot(bool hideLocation, bool hideCredits = false)
    {
        var snap = Volatile.Read(ref _current);
        if ((!hideLocation && !hideCredits) ||
            (!snap.Active &&
             snap.SessionRounds == 0 &&
             snap.SessionBondCredits == 0 &&
             snap.RoundBondCredits == 0 &&
             snap.CreditsPerHour == 0 &&
             string.IsNullOrWhiteSpace(snap.StarSystem) &&
             string.IsNullOrWhiteSpace(snap.SettlementName)))
            return snap;
        string sys = hideLocation && !string.IsNullOrWhiteSpace(snap.StarSystem) ? StreamerPrivacyService.RedactedTag : snap.StarSystem;
        string settle = hideLocation && !string.IsNullOrWhiteSpace(snap.SettlementName) ? StreamerPrivacyService.RedactedTag : snap.SettlementName;
        string status;
        if (snap.Active)
        {
            string roundCrText = hideCredits
                ? StreamerPrivacyService.RedactedTag
                : string.Create(CultureInfo.InvariantCulture, $"{snap.RoundBondCredits:N0} CR");
            status = snap.RelogReminderActive
                ? OpsLocFmt("gczRelogStatusFmt", settle, snap.RoundKills, roundCrText)
                : OpsLocFmt("gczActiveStatusFmt", settle, snap.RoundKills, roundCrText);
        }
        else if (snap.SessionRounds > 0 || snap.SessionBondCredits > 0)
        {
            string sessionCrText = hideCredits
                ? StreamerPrivacyService.RedactedTag
                : OpsLocFmt("gczCreditsWithRateFmt", snap.SessionBondCredits.ToString("N0", CultureInfo.InvariantCulture), snap.CreditsPerHour.ToString("N0", CultureInfo.InvariantCulture));
            status = OpsLocFmt("gczStandbySummaryFmt", snap.Wins, snap.Losses, sessionCrText);
        }
        else
        {
            status = snap.StatusText;
        }
        return snap with
        {
            StarSystem = sys,
            SettlementName = settle,
            RoundBondCredits = hideCredits ? 0 : snap.RoundBondCredits,
            SessionBondCredits = hideCredits ? 0 : snap.SessionBondCredits,
            CreditsPerHour = hideCredits ? 0 : snap.CreditsPerHour,
            StatusText = status
        };
    }

    public event Action<GroundConflictZoneSnapshot>? SnapshotUpdated;

    private readonly Func<string>? _getLanguage;

    private string OpsLoc(string key)
    {
        string lang = "en-GB";
        try
        {
            string? val = _getLanguage?.Invoke();
            if (!string.IsNullOrWhiteSpace(val)) lang = val;
        }
        catch { }
        return OperationsTranslations.ForLanguage(lang)[key];
    }

    private string OpsLocFmt(string key, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, OpsLoc(key), args);

    public GroundConflictZoneService(EliteFileWatcherService fileWatcher, GameEventHub gameEvents, Func<string>? getLanguage = null)
    {
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));
        _getLanguage = getLanguage;
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
        _fileWatcher.StateUpdated += OnShipStateUpdated;
    }

    public void RefreshForLanguage()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        PublishSnapshot(DateTimeOffset.UtcNow);
    }

    private void RefreshNeedsRelogCheckLocked() =>
        _needsRelogCheck = _active && _roundKills > 0 && !_relogReminder;

    private void OnShipStateUpdated(ShipState _)
    {
        if (Volatile.Read(ref _disposed) != 0 || _fileWatcher.IsReplayMode || !_needsRelogCheck)
            return;
        EvaluateRelogReminder(DateTimeOffset.UtcNow);
    }

    private void OnJournalEventReceived(GameJournalEvent ev)
    {
        if (Volatile.Read(ref _disposed) != 0 || ev.IsHistorical || ev.IsReplay || _fileWatcher.IsReplayMode)
            return;

        var state = _fileWatcher.State;
        DateTimeOffset evUtc = ev.Timestamp == default ? DateTimeOffset.UtcNow : ev.Timestamp.ToUniversalTime();
        bool updated = false;

        if (string.Equals(ev.EventType, "DropshipDeploy", StringComparison.OrdinalIgnoreCase))
        {
            string sys = JsonElementExtensions.GetStr(ev.Data, "StarSystem")?.Trim() ?? "";
            string body = JsonElementExtensions.GetStr(ev.Data, "Body")?.Trim() ?? "";
            lock (_sync)
            {
                _active = true;
                _starSystem = !string.IsNullOrWhiteSpace(sys) ? sys : state.CurrentSystem;
                _settlement = !string.IsNullOrWhiteSpace(body) ? body : state.BodyName;
                _roundKills = 0;
                _roundBonds = 0;
                _relogReminder = false;
                _sessionStartedUtc ??= evUtc;
                RefreshNeedsRelogCheckLocked();
                updated = true;
            }
        }
        else if (string.Equals(ev.EventType, "FactionKillBond", StringComparison.OrdinalIgnoreCase))
        {
            long reward = Math.Max(0, JsonElementExtensions.GetLong(ev.Data, "Reward") ?? 0);
            bool likelyOnFoot = state.OnFoot || (_active && !state.InSRV && !state.Supercruise && !state.Docked);
            if (likelyOnFoot && reward > 0)
            {
                lock (_sync)
                {
                    if (!_active)
                    {
                        _active = true;
                        _starSystem = state.CurrentSystem;
                        _settlement = !string.IsNullOrWhiteSpace(state.StationName) ? state.StationName : state.BodyName;
                        _roundKills = 0;
                        _roundBonds = 0;
                    }
                    _sessionStartedUtc ??= evUtc;
                    _lastBondUtc = evUtc;
                    _roundKills++;
                    _roundBonds = JournalEventHelpers.SaturatingAdd(_roundBonds, reward, 0, 0);
                    _sessionKills++;
                    _sessionBonds = JournalEventHelpers.SaturatingAdd(_sessionBonds, reward, 0, 0);
                    _relogReminder = false;
                    RefreshNeedsRelogCheckLocked();
                    updated = true;
                }
            }
        }
        else if (string.Equals(ev.EventType, "BookDropship", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(ev.EventType, "Embark", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(ev.EventType, "Died", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(ev.EventType, "FSDJump", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(ev.EventType, "SupercruiseEntry", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(ev.EventType, "LoadGame", StringComparison.OrdinalIgnoreCase))
        {
            lock (_sync)
            {
                if (_active)
                {
                    _active = false;
                    _relogReminder = false;
                    RefreshNeedsRelogCheckLocked();
                    updated = true;
                }
            }
        }

        if (updated)
            PublishSnapshot(evUtc);
    }

    public void EvaluateRelogReminder(DateTimeOffset utcNow)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        bool changed = false;
        lock (_sync)
        {
            if (_active && _roundKills > 0 && _lastBondUtc.HasValue &&
                (utcNow - _lastBondUtc.Value) >= RelogReminderThreshold && !_relogReminder)
            {
                _relogReminder = true;
                RefreshNeedsRelogCheckLocked();
                changed = true;
            }
        }

        if (changed)
            PublishSnapshot(utcNow);
    }

    public void RecordRoundOutcome(bool won)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_sync)
        {
            _active = false;
            _relogReminder = false;
            _rounds++;
            if (won) _wins++;
            else _losses++;
            _roundKills = 0;
            _roundBonds = 0;
            RefreshNeedsRelogCheckLocked();
        }
        PublishSnapshot(DateTimeOffset.UtcNow);
    }

    public void ResetSession()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_sync)
        {
            _active = false;
            _starSystem = "";
            _settlement = "";
            _roundKills = 0;
            _roundBonds = 0;
            _rounds = 0;
            _wins = 0;
            _losses = 0;
            _sessionKills = 0;
            _sessionBonds = 0;
            _sessionStartedUtc = null;
            _lastBondUtc = null;
            _relogReminder = false;
            RefreshNeedsRelogCheckLocked();
        }
        PublishSnapshot(DateTimeOffset.UtcNow);
    }

    private static long SafeCreditsPerHour(long totalCredits, double elapsedHours)
    {
        if (!double.IsFinite(elapsedHours) || elapsedHours <= 0.0)
            return 0;
        double rate = totalCredits / elapsedHours;
        if (!double.IsFinite(rate))
            return 0;
        double clamped = Math.Clamp(rate, -4_000_000_000_000_000d, 4_000_000_000_000_000d);
        return (long)Math.Round(clamped);
    }

    private void PublishSnapshot(DateTimeOffset utcNow)
    {
        GroundConflictZoneSnapshot snap;
        lock (_sync)
        {
            double elapsedHours = _sessionStartedUtc.HasValue
                ? Math.Max(1.0 / 60.0, (utcNow - _sessionStartedUtc.Value).TotalHours)
                : 1.0;
            long crPerHour = _sessionBonds > 0 ? SafeCreditsPerHour(_sessionBonds, elapsedHours) : 0;

            string status = _active
                ? (_relogReminder
                    ? OpsLocFmt("gczRelogStatusFmt", _settlement, _roundKills, string.Create(CultureInfo.InvariantCulture, $"{_roundBonds:N0} CR"))
                    : OpsLocFmt("gczActiveStatusFmt", _settlement, _roundKills, string.Create(CultureInfo.InvariantCulture, $"{_roundBonds:N0} CR")))
                : (_rounds > 0 || _sessionBonds > 0
                    ? OpsLocFmt("gczStandbySummaryFmt", _wins, _losses, OpsLocFmt("gczCreditsWithRateFmt", _sessionBonds.ToString("N0", CultureInfo.InvariantCulture), crPerHour.ToString("N0", CultureInfo.InvariantCulture)))
                    : OpsLoc("webSurvivalStandby"));

            snap = new GroundConflictZoneSnapshot(
                Active: _active,
                StarSystem: _starSystem,
                SettlementName: _settlement,
                RoundKills: _roundKills,
                RoundBondCredits: _roundBonds,
                SessionRounds: _rounds,
                Wins: _wins,
                Losses: _losses,
                SessionKills: _sessionKills,
                SessionBondCredits: _sessionBonds,
                CreditsPerHour: crPerHour,
                RelogReminderActive: _relogReminder,
                StatusText: status);

            Volatile.Write(ref _current, snap);
        }

        if (Volatile.Read(ref _disposed) == 0)
        {
            foreach (var handler in Delegate.EnumerateInvocationList(SnapshotUpdated))
            {
                try { handler(snap); }
                catch (Exception ex) { AppDiagnosticsLogger.Warn("GroundCZ", $"Snapshot subscriber failed: {ex.Message}"); }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        _fileWatcher.StateUpdated -= OnShipStateUpdated;
    }
}
