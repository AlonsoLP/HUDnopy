// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Operations/FleetAndEngineering/ShipAutonomyService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Real-time fuel burn EWMA tracker, loaded jump-range/remaining-jumps
//              calculator, active power draw summation, and honest thermal-mode
//              telemetry derived from Status.json and Loadout Journal events.
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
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
    private IReadOnlyList<ShipModuleItem>? _lastModulesRef;
    private int _lastModulesCount = -1;
    private double _cachedActiveMw;
    private double _cachedFsdMaxFuelPerJump = 5.0;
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
            (8, 4) => 17.8,
            (8, _) => 15.0,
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

        double main = double.IsFinite(currentFuelMain) ? Math.Max(0, currentFuelMain) : 0;
        double res = double.IsFinite(currentFuelReserve) ? Math.Max(0, currentFuelReserve) : 0;
        if (main + res <= 0.05)
            return 0;

        double safeBooster = double.IsFinite(fsdBoosterBonusLy) ? Math.Max(0, fsdBoosterBonusLy) : 0;
        double maxPerJump = double.IsFinite(fsdMaxFuelPerJump) && fsdMaxFuelPerJump > 0.1 ? fsdMaxFuelPerJump : 5.0;
        double baseRange = Math.Max(0, maxJumpRangeUnladen - safeBooster);
        double referenceMass = unladenMass + maxPerJump;
        double actualMass = unladenMass + main + res + Math.Max(0, cargoTons);

        double massRatio = referenceMass / Math.Max(1.0, actualMass);
        double partialFuelFactor = main > 0 && main < maxPerJump
            ? Math.Pow(main / maxPerJump, 1.0 / 2.35)
            : (main <= 0 ? 0 : 1.0);

        double jumpLy = baseRange * massRatio * partialFuelFactor;
        if (main >= 0.05 && safeBooster > 0)
            jumpLy += safeBooster * (main < maxPerJump ? partialFuelFactor : 1.0);

        return double.IsFinite(jumpLy) ? Math.Round(Math.Max(0, jumpLy), 2) : 0;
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

        double maxPerJump = double.IsFinite(fsdMaxFuelPerJump) && fsdMaxFuelPerJump > 0.1 ? fsdMaxFuelPerJump : 5.0;
        double remMain = double.IsFinite(currentFuelMain) ? Math.Max(0, currentFuelMain) : 0;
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
    /// Resolves total ship cargo capacity from telemetry or equipped Cargo Rack modules.
    /// </summary>
    public static int EstimateCargoCapacityTons(ShipState? state)
    {
        if (state is null)
            return 0;
        if (state.CargoCapacity > 0)
            return state.CargoCapacity;

        int cap = 0;
        foreach (var mod in state.ShipModules)
        {
            if (mod is null)
                continue;
            string item = (mod.Item ?? "").Trim();
            if (!item.Contains("cargorack", StringComparison.OrdinalIgnoreCase))
                continue;
            int idx = item.IndexOf("size", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0 && idx + 4 < item.Length && char.IsDigit(item[idx + 4]))
            {
                int sizeClass = item[idx + 4] - '0';
                if (sizeClass is >= 1 and <= 8)
                    cap += 1 << sizeClass;
            }
        }
        return cap > 0
            ? cap
            : (state.ShipModules.Count > 0 ? Math.Max(0, state.CargoUsed) : Math.Max(state.CargoUsed, 64));
    }

    /// <summary>
    /// Builds the baseline telemetry input for the interactive Jump Range Sandbox.
    /// </summary>
    public static JumpSandboxTelemetrySnapshot BuildJumpSandboxTelemetry(ShipState? state)
    {
        if (state is null)
        {
            return new JumpSandboxTelemetrySnapshot(0, 0, 0, 0, 0, 5.0, 0, 0, 64, 0);
        }

        string? fsdItem = null;
        foreach (var m in state.ShipModules)
        {
            if (m is not null && string.Equals(m.Slot, "FrameShiftDrive", StringComparison.OrdinalIgnoreCase))
            {
                fsdItem = m.Item;
                break;
            }
        }
        double maxFuelPerJump = state.FsdMaxFuelPerJumpTons > 0.1 && double.IsFinite(state.FsdMaxFuelPerJumpTons)
            ? state.FsdMaxFuelPerJumpTons
            : EstimateFsdMaxFuelPerJump(fsdItem);

        double nextRouteJump = 0;
        foreach (var wp in state.NavRoute)
        {
            if (wp is not null && !wp.IsCurrentSystem && wp.StepDistanceLy > 0)
            {
                nextRouteJump = wp.StepDistanceLy;
                break;
            }
        }

        int cargoCap = EstimateCargoCapacityTons(state);
        if (cargoCap == 0)
            cargoCap = 64;
        return new JumpSandboxTelemetrySnapshot(
            UnladenMassTons: double.IsFinite(state.UnladenMassTons) ? Math.Round(Math.Max(0, state.UnladenMassTons), 1) : 0,
            MaxJumpRangeLy: double.IsFinite(state.MaxJumpRangeLy) ? Math.Round(Math.Max(0, state.MaxJumpRangeLy), 2) : 0,
            FuelMainTons: double.IsFinite(state.FuelMain) ? Math.Round(Math.Max(0, state.FuelMain), 2) : 0,
            FuelMaxTons: double.IsFinite(state.FuelMax) ? Math.Round(Math.Max(0, state.FuelMax), 1) : 0,
            FuelReserveTons: double.IsFinite(state.FuelReservoir) ? Math.Round(Math.Max(0, state.FuelReservoir), 2) : 0,
            FsdMaxFuelPerJumpTons: Math.Round(maxFuelPerJump, 2),
            FsdBoosterBonusLy: double.IsFinite(state.FsdBoosterRangeBonusLy) ? Math.Round(Math.Max(0, state.FsdBoosterRangeBonusLy), 2) : 0,
            CurrentCargoTons: Math.Max(0, state.CargoUsed),
            CargoCapacityTons: cargoCap,
            NextRouteJumpLy: double.IsFinite(nextRouteJump) ? Math.Round(Math.Max(0, nextRouteJump), 2) : 0);
    }

    /// <summary>
    /// Simulates single-jump distance, remaining jumps, and total autonomy for hypothetical cargo, fuel, and boost.
    /// </summary>
    public static JumpSandboxSimulationResult SimulateJumpSandbox(
        JumpSandboxTelemetrySnapshot telemetry,
        int simulatedCargoTons,
        double simulatedFuelTons,
        string? boostMode = "none")
    {
        int cargo = Math.Clamp(simulatedCargoTons, 0, Math.Max(1000, telemetry.CargoCapacityTons));
        double safeSimFuel = double.IsFinite(simulatedFuelTons) ? Math.Max(0, simulatedFuelTons) : 0;
        double safeMaxFuel = double.IsFinite(telemetry.FuelMaxTons) ? Math.Max(0, telemetry.FuelMaxTons) : 0;
        double fuel = safeMaxFuel > 0
            ? Math.Clamp(safeSimFuel, 0, safeMaxFuel)
            : safeSimFuel;

        var (maxJumps, totalLy, baseSingle) = CalculateRemainingJumpsAndRange(
            telemetry.UnladenMassTons,
            telemetry.MaxJumpRangeLy,
            fuel,
            telemetry.FuelReserveTons,
            telemetry.FsdMaxFuelPerJumpTons,
            cargo,
            telemetry.FsdBoosterBonusLy);

        double boostMult = (boostMode ?? "none").Trim().ToLowerInvariant() switch
        {
            "fsd25" => 1.25,
            "fsd50" => 1.50,
            "fsd100" => 2.00,
            "neutron" => 4.00,
            _ => 1.00
        };

        double singleJump = Math.Round(baseSingle * boostMult, 2);
        double adjustedTotalLy = singleJump > 0 && singleJump > baseSingle
            ? Math.Round(totalLy + (singleJump - baseSingle), 1)
            : totalLy;
        bool reachesNext = telemetry.NextRouteJumpLy <= 0 || singleJump >= telemetry.NextRouteJumpLy;
        return new JumpSandboxSimulationResult(
            SingleJumpLy: singleJump,
            MaxJumpsRemaining: maxJumps,
            TotalRangeLy: adjustedTotalLy,
            BoostMultiplier: boostMult,
            ReachesNextRouteJump: reachesNext);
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
        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}h {mins:00}m")
            : string.Create(CultureInfo.InvariantCulture, $"{Math.Max(1, mins)}m");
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
                else if (dtSec >= 0.5 && dtSec <= 30.0 && dFuel == 0)
                {
                    // Preserve anchor across quantized 0.001t zero-drop ticks so burn rate uses real elapsed time.
                    updateBaseline = false;
                }
                else if (dtSec >= 0.5 && dtSec <= 30.0 && dFuel > 0 && dFuel <= 0.5)
                {
                    // Only ingest steady continuous consumption (ignore refueling increases & large FSD jump tank drops).
                    double instTph = dFuel / dtSec * 3600.0;
                    double alpha = Math.Clamp(dtSec / 12.0, 0.1, 0.5);
                    _ewmaBurnRateTph = _ewmaBurnRateTph <= 0
                        ? instTph
                        : (_ewmaBurnRateTph * (1.0 - alpha) + instTph * alpha);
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

            if (!ReferenceEquals(s.ShipModules, _lastModulesRef) || s.ShipModules.Count != _lastModulesCount)
            {
                _lastModulesRef = s.ShipModules;
                _lastModulesCount = s.ShipModules.Count;
                double rawMw = 0;
                string? fsdItem = null;
                foreach (var m in s.ShipModules)
                {
                    if (m is null)
                        continue;
                    if (m.On && m.PowerDrawMw > 0 && double.IsFinite(m.PowerDrawMw))
                        rawMw += m.PowerDrawMw;
                    if (fsdItem is null && string.Equals(m.Slot, "FrameShiftDrive", StringComparison.OrdinalIgnoreCase))
                        fsdItem = m.Item;
                }
                _cachedActiveMw = double.IsFinite(rawMw) ? Math.Round(rawMw, 2) : 0;
                _cachedFsdMaxFuelPerJump = EstimateFsdMaxFuelPerJump(fsdItem);
            }
            double activeMw = _cachedActiveMw;
            bool isMeasured = _accumulatedBurnSeconds >= 10.0 && double.IsFinite(_ewmaBurnRateTph) && _ewmaBurnRateTph > 0.01;
            double effectiveTph = isMeasured
                ? Math.Round(_ewmaBurnRateTph, 2)
                : Math.Round(Math.Max(activeMw > 0 ? activeMw * 0.055 : 0.8, 0.2), 2);

            double? remMinutes = s.HasFuelTelemetry && totalFuel > 0 && effectiveTph > 0.05
                ? Math.Round(totalFuel / effectiveTph * 60.0, 1)
                : null;

            double maxFuelPerJump = double.IsFinite(s.FsdMaxFuelPerJumpTons) && s.FsdMaxFuelPerJumpTons > 0.1
                ? s.FsdMaxFuelPerJumpTons
                : _cachedFsdMaxFuelPerJump;
            var (jumpsLeft, totalRangeLy, currentRangeLy) = CalculateRemainingJumpsAndRange(
                double.IsFinite(s.UnladenMassTons) ? s.UnladenMassTons : 0,
                double.IsFinite(s.MaxJumpRangeLy) ? s.MaxJumpRangeLy : 0,
                safeMain,
                safeRes,
                maxFuelPerJump,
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
        {
            foreach (var handler in Delegate.EnumerateInvocationList(SnapshotUpdated))
            {
                try { handler(snapshot); }
                catch (Exception ex) { AppDiagnosticsLogger.Warn("ShipAutonomy", $"Snapshot subscriber failed: {ex.Message}"); }
            }
        }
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
