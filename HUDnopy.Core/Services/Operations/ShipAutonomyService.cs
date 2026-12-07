// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/ShipAutonomyService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Real-time fuel burn EWMA tracker, loaded jump-range/remaining-jumps
//              calculator, active power draw summation, and honest thermal-mode
//              telemetry derived from Status.json and Loadout Journal events.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Computes real-time fuel autonomy time, cargo-weighted jump range, remaining jumps,
/// and active power/thermal state from live telemetry.
/// </summary>
public sealed class ShipAutonomyService : IDisposable
{
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly Lock _syncLock = new();

    private FuelAutonomySnapshot _current = FuelAutonomySnapshot.Empty;
    private double? _prevTotalFuelTons;
    private DateTimeOffset? _prevSampleUtc;
    private double _ewmaBurnRateTph;
    private double _accumulatedBurnSeconds;
    private int _disposed;

    public FuelAutonomySnapshot Current => Volatile.Read(ref _current);

    /// <summary>
    /// Raised outside internal locks whenever the fuel autonomy snapshot updates.
    /// </summary>
    public event Action<FuelAutonomySnapshot>? SnapshotUpdated;

    public ShipAutonomyService(EliteFileWatcherService fileWatcher)
    {
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _fileWatcher.StateUpdated += OnShipStateUpdated;
        UpdateFromState(_fileWatcher.State, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Resolves FSD maximum fuel per jump in tonnes from engineered modifier or size/class table.
    /// </summary>
    public static double EstimateFsdMaxFuelPerJump(string? fsdItemId, double? engineeredOverride = null)
    {
        if (engineeredOverride.HasValue && double.IsFinite(engineeredOverride.Value) && engineeredOverride.Value > 0)
            return Math.Round(engineeredOverride.Value, 2);

        if (!OutfittingBuildComparatorService.TryParseModuleSpec(fsdItemId, out string family, out int size, out int classNum))
            return 5.0;

        bool isSco = family.Contains("overcharge", StringComparison.OrdinalIgnoreCase);
        double baseFuel = (size, classNum) switch
        {
            (2, 5) => 0.9,
            (2, _) => 0.8,
            (3, 5) => 1.8,
            (3, 4) => 1.6,
            (3, _) => 1.4,
            (4, 5) => 3.0,
            (4, 4) => 2.7,
            (4, _) => 2.2,
            (5, 5) => 5.0,
            (5, 4) => 4.5,
            (5, _) => 3.8,
            (6, 5) => 8.0,
            (6, 4) => 7.2,
            (6, _) => 6.0,
            (7, 5) => 12.8,
            (7, 4) => 11.4,
            (7, _) => 9.5,
            (8, 5) => 20.0,
            _ => 5.0
        };
        return isSco ? Math.Round(baseFuel * 1.04, 2) : baseFuel;
    }

    /// <summary>
    /// Computes single-jump range accounting for ship unladen mass, current fuel, and onboard cargo mass.
    /// </summary>
    public static double CalculateLoadedJumpRange(
        double unladenMass,
        double maxJumpRangeUnladen,
        double currentFuelMain,
        double currentFuelReserve,
        double fsdMaxFuelPerJump,
        int cargoTons,
        double fsdBoosterBonusLy)
    {
        if (!double.IsFinite(unladenMass) || unladenMass <= 0 ||
            !double.IsFinite(maxJumpRangeUnladen) || maxJumpRangeUnladen <= 0)
        {
            return 0;
        }

        double main = Math.Max(0, currentFuelMain);
        double res = Math.Max(0, currentFuelReserve);
        if (main + res <= 0.05)
            return 0;

        double maxPerJump = fsdMaxFuelPerJump > 0.1 ? fsdMaxFuelPerJump : 5.0;
        double baseRange = Math.Max(0, maxJumpRangeUnladen - Math.Max(0, fsdBoosterBonusLy));
        double referenceMass = unladenMass + maxPerJump;
        double actualMass = unladenMass + main + res + Math.Max(0, cargoTons);

        double massRatio = referenceMass / Math.Max(1.0, actualMass);
        double partialFuelFactor = main > 0 && main < maxPerJump
            ? Math.Pow(main / maxPerJump, 1.0 / 2.35)
            : (main <= 0 ? 0 : 1.0);

        double jumpLy = baseRange * massRatio * partialFuelFactor;
        if (main >= 0.05 && fsdBoosterBonusLy > 0)
            jumpLy += fsdBoosterBonusLy * (main < maxPerJump ? partialFuelFactor : 1.0);

        return Math.Round(Math.Max(0, jumpLy), 2);
    }

    /// <summary>
    /// Simulates remaining full-range jumps and total remaining distance before tank exhaustion.
    /// </summary>
    public static (int MaxJumpsRemaining, double TotalRangeRemainingLy, double CurrentJumpRangeLy)
        CalculateRemainingJumpsAndRange(
            double unladenMass,
            double maxJumpRangeUnladen,
            double currentFuelMain,
            double currentFuelReserve,
            double fsdMaxFuelPerJump,
            int cargoTons,
            double fsdBoosterBonusLy)
    {
        double nextRange = CalculateLoadedJumpRange(
            unladenMass, maxJumpRangeUnladen, currentFuelMain, currentFuelReserve, fsdMaxFuelPerJump, cargoTons, fsdBoosterBonusLy);

        double maxPerJump = fsdMaxFuelPerJump > 0.1 ? fsdMaxFuelPerJump : 5.0;
        double remMain = Math.Max(0, currentFuelMain);
        int jumps = 0;
        double totalLy = 0;

        while (remMain >= maxPerJump - 0.0001 && jumps < 100)
        {
            double stepRange = CalculateLoadedJumpRange(
                unladenMass, maxJumpRangeUnladen, remMain, currentFuelReserve, maxPerJump, cargoTons, fsdBoosterBonusLy);
            if (stepRange <= 0)
                break;
            totalLy += stepRange;
            jumps++;
            remMain -= maxPerJump;
        }

        if (remMain > 0.1)
        {
            double fractionalRange = CalculateLoadedJumpRange(
                unladenMass, maxJumpRangeUnladen, remMain, currentFuelReserve, maxPerJump, cargoTons, fsdBoosterBonusLy);
            totalLy += fractionalRange;
            if (jumps == 0 && fractionalRange > 0)
                jumps = 1;
        }

        return (jumps, Math.Round(totalLy, 1), nextRange);
    }

    /// <summary>
    /// Formats a remaining minutes duration cleanly for cockpit badges.
    /// </summary>
    public static string FormatAutonomyDuration(double? minutes)
    {
        if (!minutes.HasValue || !double.IsFinite(minutes.Value) || minutes.Value <= 0)
            return "---";
        double clamped = Math.Clamp(minutes.Value, 0, 99 * 60);
        int totalMin = (int)Math.Floor(clamped);
        int hours = totalMin / 60;
        int mins = totalMin % 60;
        return hours > 0 ? $"{hours}h {mins:00}m" : $"{Math.Max(1, mins)}m";
    }

    /// <summary>
    /// Evaluates fuel autonomy, burn rate EWMA, jump range, active power, and thermal flags from a snapshot and timestamp.
    /// </summary>
    public FuelAutonomySnapshot UpdateFromState(ShipState s, DateTimeOffset nowUtc)
    {
        if (s is null)
            return Current;

        FuelAutonomySnapshot snapshot;
        bool snapshotChanged;
        lock (_syncLock)
        {
            double safeMain = double.IsFinite(s.FuelMain) ? Math.Max(0, s.FuelMain) : 0;
            double safeRes = double.IsFinite(s.FuelReservoir) ? Math.Max(0, s.FuelReservoir) : 0;
            double totalFuel = Math.Round(safeMain + safeRes, 3);
            bool isReplay = _fileWatcher.IsReplayMode;
            bool inFlight = !isReplay && s.HasFuelTelemetry && !s.Docked && !s.Landed && !s.ScoopingFuel && !s.FsdJump && !s.OnFoot;
            bool updateBaseline = true;

            if (inFlight && _prevTotalFuelTons.HasValue && _prevSampleUtc.HasValue)
            {
                double dtSec = (nowUtc - _prevSampleUtc.Value).TotalSeconds;
                double dFuel = _prevTotalFuelTons.Value - totalFuel;
                if (dtSec >= 0 && dtSec < 0.5)
                {
                    // Preserve anchor sample so sub-500ms telemetry bursts accumulate into a valid delta.
                    updateBaseline = false;
                }
                else if (dtSec >= 0.5 && dtSec <= 30.0 && dFuel >= 0 && dFuel <= 0.5)
                {
                    // Only ingest steady continuous consumption (ignore refueling increases & large FSD jump tank drops).
                    if (dFuel > 0)
                    {
                        double instTph = dFuel / dtSec * 3600.0;
                        double alpha = Math.Clamp(dtSec / 12.0, 0.1, 0.5);
                        _ewmaBurnRateTph = _accumulatedBurnSeconds <= 0.1
                            ? instTph
                            : (_ewmaBurnRateTph * (1.0 - alpha) + instTph * alpha);
                    }
                    _accumulatedBurnSeconds += dtSec;
                }
                else if (dFuel < -0.05 || dFuel > 0.5)
                {
                    // Reset EWMA continuity across scooping/refueling or hyperspace jump fuel consumption
                    _ewmaBurnRateTph = 0;
                    _accumulatedBurnSeconds = 0;
                }
            }
            else if (!inFlight)
            {
                _ewmaBurnRateTph = 0;
                _accumulatedBurnSeconds = 0;
            }

            if (updateBaseline)
            {
                _prevTotalFuelTons = s.HasFuelTelemetry && !isReplay ? totalFuel : null;
                _prevSampleUtc = s.HasFuelTelemetry && !isReplay ? nowUtc : null;
            }

            double rawMw = s.ShipModules.Where(static m => m.On && m.PowerDrawMw > 0 && double.IsFinite(m.PowerDrawMw)).Sum(static m => m.PowerDrawMw);
            double activeMw = double.IsFinite(rawMw) ? Math.Round(rawMw, 2) : 0;
            bool isMeasured = _accumulatedBurnSeconds >= 10.0 && double.IsFinite(_ewmaBurnRateTph) && _ewmaBurnRateTph > 0.01;
            double effectiveTph = isMeasured
                ? Math.Round(_ewmaBurnRateTph, 2)
                : Math.Round(Math.Max(activeMw > 0 ? activeMw * 0.055 : 0.8, 0.2), 2);

            double? remMinutes = s.HasFuelTelemetry && totalFuel > 0 && effectiveTph > 0.05
                ? Math.Round(totalFuel / effectiveTph * 60.0, 1)
                : null;

            var (jumpsLeft, totalRangeLy, currentRangeLy) = CalculateRemainingJumpsAndRange(
                double.IsFinite(s.UnladenMassTons) ? s.UnladenMassTons : 0,
                double.IsFinite(s.MaxJumpRangeLy) ? s.MaxJumpRangeLy : 0,
                safeMain,
                safeRes,
                double.IsFinite(s.FsdMaxFuelPerJumpTons) ? s.FsdMaxFuelPerJumpTons : 0,
                Math.Max(0, s.CargoUsed),
                double.IsFinite(s.FsdBoosterRangeBonusLy) ? s.FsdBoosterRangeBonusLy : 0);

            string thermalState = s.OverHeating ? "Overheating"
                : s.SilentRunning ? "Silent Running"
                : s.SupercruiseOverdriveActive ? "SCO Overdrive"
                : s.HardpointsDeployed ? "Combat / Hardpoints"
                : s.ScoopingFuel ? "Fuel Scooping"
                : "Nominal";

            var prev = _current;
            snapshot = new FuelAutonomySnapshot(
                Math.Round(totalFuel, 2),
                s.HasFuelTelemetry ? effectiveTph : 0,
                isMeasured,
                remMinutes,
                FormatAutonomyDuration(remMinutes),
                double.IsFinite(currentRangeLy) ? currentRangeLy : 0,
                jumpsLeft,
                double.IsFinite(totalRangeLy) ? totalRangeLy : 0,
                activeMw,
                thermalState,
                s.ScoopingFuel,
                nowUtc);

            snapshotChanged = (snapshot with { UpdatedAtUtc = prev.UpdatedAtUtc }) != prev;
            if (snapshotChanged)
                Volatile.Write(ref _current, snapshot);
        }

        if (snapshotChanged && Volatile.Read(ref _disposed) == 0)
            SnapshotUpdated?.Invoke(snapshot);
        return snapshot;
    }

    private void OnShipStateUpdated(ShipState state)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        UpdateFromState(state, DateTimeOffset.UtcNow);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _fileWatcher.StateUpdated -= OnShipStateUpdated;
    }
}
