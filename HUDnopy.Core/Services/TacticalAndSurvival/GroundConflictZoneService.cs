// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/GroundConflictZoneService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Tracks Frontline Solutions Odyssey Ground Conflict Zone (GCZ)
//              rounds, combat bond credits/hour, win/loss ratio, and relog
//              shuttle reminders.
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Text.Json;
using System.Threading;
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
    private int _disposed;

    public GroundConflictZoneSnapshot Current => Volatile.Read(ref _current);

    public event Action<GroundConflictZoneSnapshot>? SnapshotUpdated;

    public GroundConflictZoneService(EliteFileWatcherService fileWatcher, GameEventHub gameEvents)
    {
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
    }

    private void OnJournalEventReceived(GameJournalEvent ev)
    {
        if (Volatile.Read(ref _disposed) != 0 || ev.IsHistorical || ev.IsReplay || _fileWatcher.IsReplayMode)
            return;

        var state = _fileWatcher.State;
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
                _sessionStartedUtc ??= ev.Timestamp;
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
                    _sessionStartedUtc ??= ev.Timestamp;
                    _lastBondUtc = ev.Timestamp;
                    _roundKills++;
                    _roundBonds += reward;
                    _sessionKills++;
                    _sessionBonds += reward;
                    _relogReminder = false;
                    updated = true;
                }
            }
        }
        else if (ev.EventType is "BookDropship" or "Embark" or "Died" or "FSDJump" or "SupercruiseEntry" or "LoadGame")
        {
            lock (_sync)
            {
                if (_active)
                {
                    _active = false;
                    _relogReminder = false;
                    updated = true;
                }
            }
        }

        if (updated)
            PublishSnapshot(ev.Timestamp);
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
        }
        PublishSnapshot(DateTimeOffset.UtcNow);
    }

    private void PublishSnapshot(DateTimeOffset utcNow)
    {
        GroundConflictZoneSnapshot snap;
        lock (_sync)
        {
            double elapsedHours = _sessionStartedUtc.HasValue
                ? Math.Max(1.0 / 60.0, (utcNow - _sessionStartedUtc.Value).TotalHours)
                : 1.0;
            long crPerHour = _sessionBonds > 0 ? (long)Math.Round(_sessionBonds / elapsedHours) : 0;

            string status = _active
                ? (_relogReminder
                    ? string.Create(CultureInfo.InvariantCulture, $"GCZ {_settlement} · {_roundKills} kills ({_roundBonds:N0} CR) · Ready for Dropship / Relog")
                    : string.Create(CultureInfo.InvariantCulture, $"GCZ ACTIVE: {_settlement} · Round {_roundKills} kills ({_roundBonds:N0} CR)"))
                : (_rounds > 0 || _sessionBonds > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"Standby · {_wins}W/{_losses}L · {_sessionBonds:N0} CR ({crPerHour:N0} CR/h)")
                    : "Standby");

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
            SnapshotUpdated?.Invoke(snap);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
    }
}
