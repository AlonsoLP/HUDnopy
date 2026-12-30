// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Operations/FleetAndEngineering/RebuyAuditService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Automated insurance and rebuy safety auditor checking liquid credits
//              against official ship Rebuy cost and onboard cargo value at risk.
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Threading;
using HUDnopy.Localization;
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
    private RebuyInputKey? _lastInputs;
    private string _lastAlertKey = "";
    private DateTimeOffset _lastAlertUtc = DateTimeOffset.MinValue;
    private int _disposed;

    private readonly record struct RebuyInputKey(
        long Credits,
        long RebuyCost,
        int MinMult,
        long CargoValue,
        long CartoValue,
        long ExoValue,
        long BountiesValue,
        double GravityG,
        string Language);

    public RebuyAuditSnapshot Current => Volatile.Read(ref _current);

    public RebuyAuditSnapshot GetSnapshot(bool hideCredits)
    {
        var snap = Volatile.Read(ref _current);
        if (!hideCredits)
            return snap;
        return snap with
        {
            Credits = 0,
            RebuyCost = 0,
            CoverageRatio = 0,
            CargoValueAtRisk = 0,
            CartographyAtRisk = 0,
            ExobiologyAtRisk = 0,
            BountiesAtRisk = 0,
            TotalAtRiskCredits = 0,
            SummaryText = StreamerPrivacyService.RedactedTag,
            AtRiskSummary = StreamerPrivacyService.RedactedTag
        };
    }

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
        DateTimeOffset? nowUtc = null,
        string? language = null)
    {
        var ops = OperationsTranslations.ForLanguage(string.IsNullOrWhiteSpace(language) ? "en-GB" : language);
        int safeMult = Math.Clamp(minSafeMultiplier, 1, 10);
        DateTimeOffset ts = nowUtc ?? DateTimeOffset.UtcNow;

        long safeRebuy = Math.Max(0, rebuyCost);
        long safeCargo = Math.Max(0, cargoValueAtRisk);
        long safeCarto = Math.Max(0, cartographyAtRisk);
        long safeExo = Math.Max(0, exobiologyAtRisk);
        long safeBounties = Math.Max(0, bountiesAtRisk);
        long totalAtRisk = SaturatingAdd(safeRebuy, safeCargo, safeCarto, safeExo, safeBounties);
        bool highGravWarn = approachGravityG is double g && double.IsFinite(g) && g >= 1.5 && totalAtRisk >= 10_000_000;

        string gravSuffix = highGravWarn
            ? string.Format(CultureInfo.InvariantCulture, ops["rebuyHighGravSuffixFmt"], approachGravityG!.Value.ToString("0.0", CultureInfo.InvariantCulture))
            : "";
        string atRiskSummary = totalAtRisk > 0
            ? string.Format(
                CultureInfo.InvariantCulture,
                ops["rebuyAtRiskDetailFmt"],
                totalAtRisk.ToString("N0", CultureInfo.InvariantCulture),
                safeCarto.ToString("N0", CultureInfo.InvariantCulture),
                safeExo.ToString("N0", CultureInfo.InvariantCulture),
                safeBounties.ToString("N0", CultureInfo.InvariantCulture),
                safeCargo.ToString("N0", CultureInfo.InvariantCulture),
                safeRebuy.ToString("N0", CultureInfo.InvariantCulture),
                gravSuffix)
            : ops["rebuyAtRiskZeroMsg"];

        if (safeRebuy <= 0)
        {
            return new RebuyAuditSnapshot(
                Math.Max(0, credits),
                0,
                0,
                safeMult,
                safeCargo,
                "unknown",
                ops["rebuyWaitingLoadoutMsg"],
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
            ? string.Format(CultureInfo.InvariantCulture, ops["rebuyCargoSuffixFmt"], safeCargo.ToString("N0", CultureInfo.InvariantCulture))
            : "";
        string summary = string.Format(
            CultureInfo.InvariantCulture,
            ops["rebuyCoverageSummaryFmt"],
            safeRebuy.ToString("N0", CultureInfo.InvariantCulture),
            ratio.ToString("0.0", CultureInfo.InvariantCulture),
            safeMult,
            cargoSuffix);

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

    public void RefreshForLanguage()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        Reevaluate(allowAlert: false);
    }

    public RebuyAuditSnapshot Reevaluate(bool allowAlert = false)
    {
        var state = _fileWatcher.State;
        int minMult;
        string lang;
        lock (ConfigService.StateSyncRoot)
        {
            minMult = _configService.Current.RebuySafetyMultiplier;
            lang = _configService.Current.InterfaceLanguage;
        }

        RebuyAuditSnapshot snap;
        bool shouldAlert = false;
        bool snapshotChanged;

        lock (_syncLock)
        {
            double gravKey = state.ApproachBodyGravityG is double g && double.IsFinite(g) ? g : double.NaN;
            var key = new RebuyInputKey(
                state.Credits,
                state.ShipRebuyCost,
                minMult,
                state.CargoValueAtRiskCredits,
                state.UnsoldCartographyCredits,
                state.UnsoldExobiologyCredits,
                state.CombatSession.PendingCredits,
                gravKey,
                lang);
            if (!allowAlert && _lastInputs.HasValue && _lastInputs.Value.Equals(key))
                return _current;

            _lastInputs = key;
            var prev = _current;
            snap = Evaluate(
                state.Credits,
                state.ShipRebuyCost,
                minMult,
                state.CargoValueAtRiskCredits,
                state.UnsoldCartographyCredits,
                state.UnsoldExobiologyCredits,
                state.CombatSession.PendingCredits,
                state.ApproachBodyGravityG,
                language: lang);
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
            {
                foreach (var handler in Delegate.EnumerateInvocationList(SnapshotUpdated))
                {
                    try { handler(snap); }
                    catch (Exception ex) { AppDiagnosticsLogger.Warn("RebuyAudit", $"Snapshot subscriber failed: {ex.Message}"); }
                }
            }
            if (shouldAlert)
            {
                foreach (var handler in Delegate.EnumerateInvocationList(RiskDetected))
                {
                    try { handler(snap); }
                    catch (Exception ex) { AppDiagnosticsLogger.Warn("RebuyAudit", $"RiskDetected subscriber failed: {ex.Message}"); }
                }
            }
        }
        return snap;
    }

    private static long SaturatingAdd(long a, long b, long c, long d, long e) =>
        JournalEventHelpers.SaturatingAdd(a, b, c, d, e);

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
