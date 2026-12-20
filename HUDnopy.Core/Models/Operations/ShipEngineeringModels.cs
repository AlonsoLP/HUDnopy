// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Operations/ShipEngineeringModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Immutable domain models for the in-cockpit Outfitting/EDSY
//              build comparator, real-time fuel autonomy/range calculator,
//              and automated insurance/rebuy risk auditor.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace HUDnopy.Models;

/// <summary>
/// Parsed target module specification from an imported EDSY, Coriolis, or Loadout build.
/// </summary>
public sealed record OutfittingTargetModule(
    string ItemInternal,
    string DisplayName,
    string SlotHint,
    string Source);

/// <summary>
/// Station outfitting item matched against either the commander's imported target build or safe stock upgrades.
/// </summary>
public sealed record OutfittingBuildMatch(
    string OutfittingItemId,
    string ItemInternal,
    string DisplayName,
    string MatchKind, // "target" | "upgrade"
    string InstalledDisplayName,
    string SlotName,
    long BuyPrice,
    string BuyPriceDisplay,
    string Reason);

/// <summary>
/// Immutable comparison snapshot cross-referencing current station Outfitting against active ship modules and imported target build.
/// </summary>
public sealed record OutfittingComparatorSnapshot(
    string TargetBuildName,
    string TargetShipType,
    int TargetModuleCount,
    int MissingTargetCount,
    string StationName,
    string StarSystem,
    IReadOnlyList<OutfittingBuildMatch> StationMatches,
    IReadOnlyList<OutfittingTargetModule> MissingTargets,
    DateTimeOffset UpdatedAtUtc)
{
    public static OutfittingComparatorSnapshot Empty { get; } = new(
        "",
        "",
        0,
        0,
        "",
        "",
        Array.Empty<OutfittingBuildMatch>(),
        Array.Empty<OutfittingTargetModule>(),
        DateTimeOffset.MinValue);
}

/// <summary>
/// Immutable snapshot of remaining fuel autonomy time, burn rate, cargo-adjusted jump range,
/// remaining full jumps, active power draw, and honest game-reported thermal mode.
/// </summary>
public sealed record FuelAutonomySnapshot(
    double TotalFuelTons,
    double BurnRateTonsPerHour,
    bool IsMeasuredBurnRate,
    double? RemainingMinutes,
    string AutonomyDisplay,
    double CurrentJumpRangeLy,
    int MaxJumpsRemaining,
    double TotalRangeRemainingLy,
    double ActivePowerMw,
    string ThermalState,
    bool IsScooping,
    DateTimeOffset UpdatedAtUtc)
{
    public static FuelAutonomySnapshot Empty { get; } = new(
        0,
        0,
        false,
        null,
        "---",
        0,
        0,
        0,
        0,
        "Nominal",
        false,
        DateTimeOffset.MinValue);
}

/// <summary>
/// Immutable insurance and rebuy safety audit snapshot comparing liquid credits against ship rebuy cost.
/// </summary>
public sealed record RebuyAuditSnapshot(
    long Credits,
    long RebuyCost,
    double CoverageRatio,
    int MinimumSafeMultiplier,
    long CargoValueAtRisk,
    string RiskLevel, // "unknown" | "safe" | "warning" | "critical"
    string SummaryText,
    DateTimeOffset UpdatedAtUtc,
    long CartographyAtRisk = 0,
    long ExobiologyAtRisk = 0,
    long BountiesAtRisk = 0,
    long TotalAtRiskCredits = 0,
    bool HighGravityRiskWarning = false,
    string AtRiskSummary = "")
{
    public static RebuyAuditSnapshot Empty { get; } = new(
        0,
        0,
        0,
        2,
        0,
        "unknown",
        "",
        DateTimeOffset.MinValue);
}

/// <summary>
/// Live telemetry baseline powering the interactive Jump Range Sandbox simulator.
/// </summary>
public sealed record JumpSandboxTelemetrySnapshot(
    double UnladenMassTons,
    double MaxJumpRangeLy,
    double FuelMainTons,
    double FuelMaxTons,
    double FuelReserveTons,
    double FsdMaxFuelPerJumpTons,
    double FsdBoosterBonusLy,
    int CurrentCargoTons,
    int CargoCapacityTons,
    double NextRouteJumpLy);

/// <summary>
/// Computed result of simulating arbitrary cargo, fuel, and FSD boost multipliers.
/// </summary>
public sealed record JumpSandboxSimulationResult(
    double SingleJumpLy,
    int MaxJumpsRemaining,
    double TotalRangeLy,
    double BoostMultiplier,
    bool ReachesNextRouteJump);
