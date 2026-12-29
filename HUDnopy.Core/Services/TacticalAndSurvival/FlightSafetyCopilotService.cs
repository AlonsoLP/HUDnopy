// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/TacticalAndSurvival/FlightSafetyCopilotService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Real-time Supercruise Overdrive (SCO) fuel-burn / jump-reserve
//              monitor and SRV auto-dismiss / fuel / cargo safety copilot.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Snapshot of live Supercruise Overdrive (SCO) fuel consumption and jump-reserve runway.
/// </summary>
public sealed record ScoMonitorSnapshot(
    bool Active,
    double BurnRateTonsPerSec,
    double NextJumpReserveTons,
    double? SecondsToEmpty,
    double? SecondsToJumpReserve,
    bool ReserveWarningActive)
{
    public static ScoMonitorSnapshot Inactive { get; } = new(false, 0, 0, null, null, false);
}

/// <summary>
/// Snapshot of live SRV distance to landed ship, fuel percentage, and cargo transfer reminder state.
/// </summary>
public sealed record SrvCopilotSnapshot(
    bool Active,
    bool ShipDismissedInOrbit,
    double? DistanceToShipMeters,
    double? BearingToShipDegrees,
    double SrvFuelPercent,
    int SrvCargoTons,
    bool NearAutoDismissWarning,
    bool ImminentAutoDismissCritical,
    bool LowFuelWarning,
    bool CargoTransferReminder)
{
    public static SrvCopilotSnapshot Inactive { get; } = new(false, false, null, null, -1, 0, false, false, false, false);
}

/// <summary>
/// Computes real-time SCO fuel burn runway and SRV auto-dismiss safety telemetry purely from
/// local <see cref="ShipState"/> snapshots (zero network activity).
/// </summary>
public sealed class FlightSafetyCopilotService
{
    private const double ScoWindowMaxSeconds = 6.0;
    private const double ScoMinWindowSeconds = 0.5;
    private const double ScoMinFuelDropTons = 0.01;
    private const double ScoReserveWarningSeconds = 15.0;

    internal const double SrvWarningDistanceMeters = 1700.0;
    internal const double SrvCriticalDistanceMeters = 1920.0;
    internal const double SrvCargoReminderDistanceMeters = 60.0;
    internal const double SrvDefaultTankTons = 0.45;
    internal const double SrvLowFuelPercent = 25.0;

    private readonly Lock _lock = new();
    private readonly List<(DateTimeOffset TimestampUtc, double FuelTons)> _scoSamples = new(16);
    private volatile bool _hasScoSamples;
    private ScoMonitorSnapshot _currentSco = ScoMonitorSnapshot.Inactive;
    private SrvCopilotSnapshot _currentSrv = SrvCopilotSnapshot.Inactive;

    /// <summary>Latest thread-safe SCO monitor snapshot.</summary>
    public ScoMonitorSnapshot CurrentSco => Volatile.Read(ref _currentSco);

    /// <summary>Latest thread-safe SRV copilot snapshot.</summary>
    public SrvCopilotSnapshot CurrentSrv => Volatile.Read(ref _currentSrv);

    /// <summary>
    /// Evaluates both SCO fuel-burn runway and SRV return safety from the supplied telemetry snapshot.
    /// </summary>
    public (ScoMonitorSnapshot Sco, SrvCopilotSnapshot Srv) Evaluate(ShipState state, DateTimeOffset nowUtc)
    {
        var sco = EvaluateSco(state, nowUtc);
        var srv = EvaluateSrv(state);
        Volatile.Write(ref _currentSco, sco);
        Volatile.Write(ref _currentSrv, srv);
        return (sco, srv);
    }

    /// <summary>Clears rolling SCO samples and resets both snapshots to inactive.</summary>
    public void Reset()
    {
        if (_hasScoSamples)
        {
            lock (_lock)
            {
                _scoSamples.Clear();
                _hasScoSamples = false;
            }
        }
        Volatile.Write(ref _currentSco, ScoMonitorSnapshot.Inactive);
        Volatile.Write(ref _currentSrv, SrvCopilotSnapshot.Inactive);
    }

    private ScoMonitorSnapshot EvaluateSco(ShipState state, DateTimeOffset nowUtc)
    {
        if (!state.IsGameDetected || !state.HasStatusTelemetry || !state.InMainShip || !state.SupercruiseOverdriveActive)
        {
            if (_hasScoSamples)
            {
                lock (_lock)
                {
                    _scoSamples.Clear();
                    _hasScoSamples = false;
                }
            }
            return ScoMonitorSnapshot.Inactive;
        }

        double fuelMain = state.HasFuelTelemetry && double.IsFinite(state.FuelMain) && state.FuelMain >= 0
            ? state.FuelMain
            : -1;
        double reserveTons = state.FsdMaxFuelPerJumpTons > 0 && double.IsFinite(state.FsdMaxFuelPerJumpTons)
            ? state.FsdMaxFuelPerJumpTons
            : (state.HasFuelCapacity && state.FuelMax > 0 && double.IsFinite(state.FuelMax)
                ? Math.Min(state.FuelMax * 0.25, 5.0)
                : 0.0);

        double burnRate = 0.0;
        if (fuelMain >= 0)
        {
            lock (_lock)
            {
                // Reset window if the ship refueled/scooped or clock moved backwards.
                if (_scoSamples.Count > 0)
                {
                    var last = _scoSamples[^1];
                    if (nowUtc < last.TimestampUtc || fuelMain > last.FuelTons + 0.005)
                        _scoSamples.Clear();
                }

                if (_scoSamples.Count == 0 || (nowUtc - _scoSamples[^1].TimestampUtc).TotalMilliseconds >= 100 || fuelMain < _scoSamples[^1].FuelTons)
                {
                    _scoSamples.Add((nowUtc, fuelMain));
                    _hasScoSamples = true;
                }

                // Trim samples older than the rolling window so stalled Status.json gaps never dilute burn rate.
                while (_scoSamples.Count > 1 && (nowUtc - _scoSamples[0].TimestampUtc).TotalSeconds > ScoWindowMaxSeconds)
                    _scoSamples.RemoveAt(0);
                if (_scoSamples.Count > 64)
                    _scoSamples.RemoveRange(0, _scoSamples.Count - 64);

                var first = _scoSamples[0];
                double elapsedSec = (nowUtc - first.TimestampUtc).TotalSeconds;
                double droppedTons = first.FuelTons - fuelMain;
                if (elapsedSec >= ScoMinWindowSeconds && droppedTons >= ScoMinFuelDropTons)
                {
                    double rate = droppedTons / elapsedSec;
                    if (double.IsFinite(rate) && rate > 0)
                        burnRate = Math.Round(rate, 4);
                }
            }
        }
        else if (_hasScoSamples)
        {
            lock (_lock)
            {
                _scoSamples.Clear();
                _hasScoSamples = false;
            }
        }

        double? secToEmpty = burnRate > 0 && fuelMain >= 0 ? Math.Round(fuelMain / burnRate, 1) : null;
        double? secToReserve = burnRate > 0 && fuelMain >= 0
            ? Math.Round(Math.Max(0.0, fuelMain - reserveTons) / burnRate, 1)
            : null;
        bool reserveWarning = (reserveTons > 0 && fuelMain >= 0 && fuelMain <= reserveTons) ||
                              (secToReserve.HasValue && secToReserve.Value <= ScoReserveWarningSeconds);

        return new ScoMonitorSnapshot(
            Active: true,
            BurnRateTonsPerSec: burnRate,
            NextJumpReserveTons: Math.Round(reserveTons, 2),
            SecondsToEmpty: secToEmpty,
            SecondsToJumpReserve: secToReserve,
            ReserveWarningActive: reserveWarning);
    }

    private static SrvCopilotSnapshot EvaluateSrv(ShipState state)
    {
        if (!state.IsGameDetected || !state.HasStatusTelemetry || !state.InSRV)
            return SrvCopilotSnapshot.Inactive;

        double? distMeters = null;
        double? bearingDeg = null;
        if (!state.ShipDismissedInOrbit &&
            state.HasLatLong &&
            state.PlanetRadius > 0 && double.IsFinite(state.PlanetRadius) &&
            state.LandedShipLatitude is double shipLat && double.IsFinite(shipLat) &&
            state.LandedShipLongitude is double shipLon && double.IsFinite(shipLon))
        {
            bool sameBody = string.IsNullOrWhiteSpace(state.LandedShipBodyName) ||
                            string.IsNullOrWhiteSpace(state.BodyName) ||
                            string.Equals(state.LandedShipBodyName, state.BodyName, StringComparison.OrdinalIgnoreCase);
            if (sameBody)
            {
                double rawDist = SurfaceNavigationService.CalculateDistanceMeters(
                    state.Latitude, state.Longitude, shipLat, shipLon, state.PlanetRadius);
                if (double.IsFinite(rawDist))
                {
                    distMeters = Math.Round(rawDist, 1);
                    bearingDeg = Math.Round(SurfaceNavigationService.CalculateBearingDegrees(
                        state.Latitude, state.Longitude, shipLat, shipLon), 1);
                }
            }
        }

        // Elite switches Status.json FuelMain to the SRV tank (~0.45 T Scarab / ~0.50 T Scorpion).
        // If FuelMain > 1.0 T, Status.json has not yet switched from ship fuel so report -1.
        double srvFuelPct = -1;
        if (state.HasFuelTelemetry && double.IsFinite(state.FuelMain) && state.FuelMain >= 0 && state.FuelMain <= 1.0)
        {
            double tankTons = state.HasFuelCapacity && double.IsFinite(state.FuelMax) && state.FuelMax is > 0.1 and <= 1.0
                ? state.FuelMax
                : SrvDefaultTankTons;
            srvFuelPct = Math.Round(Math.Clamp(state.FuelMain / tankTons * 100.0, 0.0, 100.0), 1);
        }

        // Scarab holds up to 4 T (Scorpion 2 T); ignore larger values indicating ship cargo has not switched yet.
        int srvCargoTons = state.CargoUsed is > 0 and <= 4 ? state.CargoUsed : 0;
        bool nearWarn = distMeters is >= SrvWarningDistanceMeters and < SrvCriticalDistanceMeters;
        bool critWarn = distMeters is >= SrvCriticalDistanceMeters;
        bool lowFuel = state.LowFuel || (srvFuelPct is >= 0 and <= SrvLowFuelPercent);
        bool cargoReminder = srvCargoTons > 0 && distMeters is <= SrvCargoReminderDistanceMeters;

        return new SrvCopilotSnapshot(
            Active: true,
            ShipDismissedInOrbit: state.ShipDismissedInOrbit,
            DistanceToShipMeters: distMeters,
            BearingToShipDegrees: bearingDeg,
            SrvFuelPercent: srvFuelPct,
            SrvCargoTons: srvCargoTons,
            NearAutoDismissWarning: nearWarn,
            ImminentAutoDismissCritical: critWarn,
            LowFuelWarning: lowFuel,
            CargoTransferReminder: cargoReminder);
    }
}
