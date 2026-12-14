// -----------------------------------------------------------------------------
// Project:     HUDnopy â€” Elite Dangerous Telemetry HUD & Copilot
// File:        Services/Operations/FleetAndEngineering/RebuyAuditService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Automated insurance and rebuy safety auditor checking liquid credits
//              against official ship Rebuy cost and onboard cargo value at risk.
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Threading;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Monitors ship rebuy cost, liquid credit safety multiplier, and onboard cargo value at risk.
/// </summary>
public sealed class RebuyAuditService : IDisposable
{
    private static readonly TimeSpan AlertCooldown = TimeSpan.FromMinutes(3);

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly Lock _syncLock = new();

    private RebuyAuditSnapshot _current = RebuyAuditSnapshot.Empty;
    private string _lastAlertKey = "";
    private DateTimeOffset _lastAlertUtc = DateTimeOffset.MinValue;
    private int _disposed;

    public RebuyAuditSnapshot Current => Volatile.Read(ref _current);

    /// <summary>
    /// Raised outside internal locks whenever the rebuy audit snapshot updates.
    /// </summary>
    public event Action<RebuyAuditSnapshot>? SnapshotUpdated;

    /// <summary>
    /// Raised outside internal locks when a live economic/loadout event triggers a discrete rebuy risk warning.
    /// </summary>
    public event Action<RebuyAuditSnapshot>? RiskDetected;

    public RebuyAuditService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));

        _fileWatcher.StateUpdated += OnShipStateUpdated;
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
        Reevaluate(allowAlert: false);
    }

    /// <summary>
    /// Evaluates insurance coverage ratio and risk classification from liquid credits, rebuy cost, and safety multiplier.
    /// </summary>
    public static RebuyAuditSnapshot Evaluate(
        long credits,
        long rebuyCost,
        int minSafeMultiplier,
        long cargoValueAtRisk,
        DateTimeOffset? nowUtc = null) =>
        Evaluate(credits, rebuyCost, minSafeMultiplier, cargoValueAtRisk, 0, 0, 0, null, nowUtc);

    /// <summary>
    /// Evaluates insurance coverage and full at-risk capital (rebuy + cargo + cartography + exobiology + bounties)
    /// alongside high-G planetary landing warnings.
    /// </summary>
    public static RebuyAuditSnapshot Evaluate(
        long credits,
        long rebuyCost,
        int minSafeMultiplier,
        long cargoValueAtRisk,
        long cartographyAtRisk,
        long exobiologyAtRisk,
        long bountiesAtRisk,
        double? approachGravityG,
        DateTimeOffset? nowUtc = null)
    {
        int safeMult = Math.Clamp(minSafeMultiplier, 1, 10);
        DateTimeOffset ts = nowUtc ?? DateTimeOffset.UtcNow;

        long safeRebuy = Math.Max(0, rebuyCost);
        long safeCargo = Math.Max(0, cargoValueAtRisk);
        long safeCarto = Math.Max(0, cartographyAtRisk);
        long safeExo = Math.Max(0, exobiologyAtRisk);
        long safeBounties = Math.Max(0, bountiesAtRisk);
        long totalAtRisk = safeRebuy + safeCargo + safeCarto + safeExo + safeBounties;
        bool highGravWarn = approachGravityG is >= 1.5 && totalAtRisk >= 10_000_000;

        string gravSuffix = highGravWarn
            ? string.Create(CultureInfo.InvariantCulture, $" Â· âš  High-G ({approachGravityG!.Value:0.0}G)")
            : "";
        string atRiskSummary = totalAtRisk > 0
            ? string.Create(CultureInfo.InvariantCulture,
                $"At-Risk Capital: {totalAtRisk:N0} CR (Carto {safeCarto:N0} Â· Exo {safeExo:N0} Â· Bounties {safeBounties:N0} Â· Cargo {safeCargo:N0} Â· Rebuy {safeRebuy:N0}){gravSuffix}")
            : "At-Risk Capital: 0 CR";

        if (safeRebuy <= 0)
        {
            return new RebuyAuditSnapshot(
                Math.Max(0, credits),
                0,
                0,
                safeMult,
                safeCargo,
                "unknown",
                "Waiting for Loadout rebuy cost.",
                ts,
                safeCarto,
                safeExo,
                safeBounties,
                totalAtRisk,
                highGravWarn,
                atRiskSummary);
        }

        double rawRatio = (double)Math.Max(0, credits) / safeRebuy;
        double ratio = Math.Round(rawRatio, 2);
        string risk = credits < safeRebuy
            ? "critical"
            : (rawRatio < safeMult ? "warning" : "safe");

        string cargoSuffix = safeCargo > 0
            ? string.Create(CultureInfo.InvariantCulture, $" Â· Cargo at risk: {safeCargo:N0} CR")
            : "";
        string summary = string.Create(
            CultureInfo.InvariantCulture,
            $"Rebuy: {safeRebuy:N0} CR Â· Coverage: {ratio:0.0}x (target {safeMult}x){cargoSuffix}");

        return new RebuyAuditSnapshot(
            Math.Max(0, credits),
            safeRebuy,
            ratio,
            safeMult,
            safeCargo,
            risk,
            summary,
            ts,
            safeCarto,
            safeExo,
            safeBounties,
            totalAtRisk,
            highGravWarn,
            atRiskSummary);
    }

    public RebuyAuditSnapshot Reevaluate(bool allowAlert = false)
    {
        var state = _fileWatcher.State;
        int minMult;
        lock (ConfigService.StateSyncRoot)
            minMult = _configService.Current.RebuySafetyMultiplier;

        RebuyAuditSnapshot snap;
        bool shouldAlert = false;
        bool snapshotChanged;

        lock (_syncLock)
        {
            var prev = _current;
            snap = Evaluate(
                state.Credits,
                state.ShipRebuyCost,
                minMult,
                state.CargoValueAtRiskCredits,
                state.UnsoldCartographyCredits,
                state.UnsoldExobiologyCredits,
                state.CombatSession.PendingCredits,
                state.ApproachBodyGravityG);
            snapshotChanged = (snap with { UpdatedAtUtc = prev.UpdatedAtUtc }) != prev;
            if (snapshotChanged)
                Volatile.Write(ref _current, snap);

            if (allowAlert && snap.RiskLevel is "warning" or "critical")
            {
                string alertKey = $"{snap.RiskLevel}|{state.ShipId ?? 0}";
                DateTimeOffset now = DateTimeOffset.UtcNow;
                if (!string.Equals(alertKey, _lastAlertKey, StringComparison.Ordinal) ||
                    (now - _lastAlertUtc) >= AlertCooldown)
                {
                    _lastAlertKey = alertKey;
                    _lastAlertUtc = now;
                    shouldAlert = true;
                }
            }
        }

        if (Volatile.Read(ref _disposed) == 0)
        {
            if (snapshotChanged)
                SnapshotUpdated?.Invoke(snap);
            if (shouldAlert)
                RiskDetected?.Invoke(snap);
        }
        return snap;
    }

    private void OnShipStateUpdated(ShipState _)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        Reevaluate(allowAlert: false);
    }

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            gameEvent.IsHistorical ||
            gameEvent.IsReplay ||
            _fileWatcher.IsReplayMode)
        {
            return;
        }

        if (gameEvent.EventType is "MarketBuy" or "ModuleBuy" or "ShipyardBuy" or "MissionAccepted" or "Loadout" or "ShipyardSwap" or "Undocked")
            Reevaluate(allowAlert: true);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
    }
}
