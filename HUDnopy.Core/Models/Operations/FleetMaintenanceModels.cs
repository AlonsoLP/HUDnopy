// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Models/Operations/FleetMaintenanceModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Immutable snapshots for Stored Modules Optimizer, Ship Integrity
//              supercruise wear tracking, and Passenger/Tourism Mission Advisor.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Serialization;

namespace HUDnopy.Models;

/// <summary>
/// Annotated stored module row with duplicate detection, carrier origin, and transfer estimate.
/// </summary>
public sealed record StoredModuleRow(
    string Name,
    string DisplayName,
    string Engineering,
    string StarSystem,
    string StationName,
    bool IsCarrier,
    long BuyPrice,
    long TransferCost,
    int TransferTimeSeconds,
    bool InTransit,
    bool Hot,
    bool IsDuplicate,
    int DuplicateCount,
    bool IsUnengineeredDuplicate,
    string TransferDisplay,
    string DuplicateBadge)
{
    [JsonIgnore]
    public string PriceDisplay => BuyPrice > 0
        ? $"{BuyPrice.ToString("N0", ShipState.EsCulture)} CR"
        : "—";
}

/// <summary>
/// Summary of duplicate stored modules sharing identical module ID and engineering profile.
/// </summary>
public sealed record StoredModuleDuplicateGroup(
    string ModuleKey,
    string DisplayName,
    string Engineering,
    int Count,
    bool IsEngineered);

/// <summary>
/// Complete fleet stored-module analysis against Frontier's 200-slot cap.
/// </summary>
public sealed record StoredModulesAnalysisSnapshot(
    int TotalCount,
    int MaxSlots,
    double UsagePercent,
    int EngineeredCount,
    int UnengineeredDuplicateCount,
    int DuplicateGroupCount,
    int HotCount,
    int InTransitCount,
    string Summary,
    IReadOnlyList<StoredModuleRow> FilteredRows,
    IReadOnlyList<StoredModuleDuplicateGroup> DuplicateGroups)
{
    public static StoredModulesAnalysisSnapshot Empty { get; } = new(
        0,
        200,
        0,
        0,
        0,
        0,
        0,
        0,
        "",
        Array.Empty<StoredModuleRow>(),
        Array.Empty<StoredModuleDuplicateGroup>());
}

/// <summary>
/// Persistent per-ship structural integrity wear record accumulated from supercruise travel.
/// </summary>
public sealed record ShipIntegrityRecord(
    string ShipKey,
    string ShipLabel,
    double AccumulatedSupercruiseSeconds,
    double EstimatedSupercruiseLs,
    double EstimatedIntegrityPercent,
    DateTimeOffset LastUpdatedUtc,
    DateTimeOffset? LastRepairedUtc,
    bool ProtectZeroPaintjob = false,
    DateTimeOffset? LastPaintRepairedUtc = null);

/// <summary>
/// Live snapshot of current ship structural integrity and Advanced Maintenance reminder status.
/// </summary>
public sealed record ShipIntegritySnapshot(
    string ShipKey,
    string ShipLabel,
    double EstimatedIntegrityPercent,
    double EffectiveHullResistancePercent,
    double EstimatedSupercruiseLs,
    double AccumulatedSupercruiseMinutes,
    bool NeedsAdvancedMaintenance,
    bool DockedReminderActive,
    string StatusSummary,
    string LastRepairedDisplay,
    bool ProtectZeroPaintjob = false,
    bool PaintGuardDockedWarningActive = false,
    string PaintGuardMessage = "")
{
    public static ShipIntegritySnapshot Empty { get; } = new(
        "",
        "---",
        100.0,
        100.0,
        0,
        0,
        false,
        false,
        "100% · Hull resistance 100% (Nominal)",
        "—");
}

/// <summary>
/// Installed passenger cabin parsed from Loadout/ShipModules.
/// </summary>
public sealed record PassengerCabinItem(
    string Slot,
    string DisplayName,
    int Size,
    string CabinClass,
    int Capacity);

/// <summary>
/// Passenger missions grouped by destination system with expiry and scan-risk prioritization.
/// </summary>
public sealed record PassengerTourismStop(
    string DestinationSystem,
    string DestinationStation,
    int MissionCount,
    int PassengerCount,
    bool HasWanted,
    bool HasSecretive,
    bool HasVip,
    DateTimeOffset? EarliestExpiryUtc,
    string TimeRemainingDisplay,
    double? EstimatedDistanceLy,
    string RiskSummary)
{
    [JsonIgnore]
    public string StopsCountDisplay => string.Create(
        CultureInfo.InvariantCulture,
        $"{MissionCount} / {PassengerCount} pax");
}

/// <summary>
/// Live passenger cabin capacity, scan-risk warning, and grouped route stops.
/// </summary>
public sealed record PassengerMissionAdvisorSnapshot(
    int CabinCount,
    int TotalSeats,
    int OccupiedSeats,
    int FreeSeats,
    int ActivePassengerMissions,
    bool HasWanted,
    bool HasSecretive,
    int UrgentCount,
    string Summary,
    string RiskBanner,
    IReadOnlyList<PassengerCabinItem> Cabins,
    IReadOnlyList<PassengerTourismStop> GroupedStops)
{
    public static PassengerMissionAdvisorSnapshot Empty { get; } = new(
        0,
        0,
        0,
        0,
        0,
        false,
        false,
        0,
        "",
        "",
        Array.Empty<PassengerCabinItem>(),
        Array.Empty<PassengerTourismStop>());
}
