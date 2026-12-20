// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Operations/SlfCrewModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Domain models for NPC SLF crew wage auditing, combat rank
//              progression, and missing-active-pilot undock warnings.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace HUDnopy.Models;

/// <summary>
/// Persisted historical record for an NPC fighter crew member.
/// </summary>
public sealed class SlfCrewRecord
{
    public long CrewId { get; set; }
    public string Name { get; set; } = "";
    public int RankIndex { get; set; }
    public bool IsActive { get; set; }
    public bool IsFired { get; set; }
    public long TotalWagesPaid { get; set; }
    public int FighterLaunches { get; set; }
    public int FighterLosses { get; set; }
    public DateTimeOffset LastSeenUtc { get; set; }
}

/// <summary>
/// UI-ready row describing an NPC crew pilot's rank, status, and cumulative commission wages.
/// </summary>
public sealed record SlfCrewMemberRow(
    long CrewId,
    string Name,
    string RankName,
    int RankIndex,
    string StatusBadge,
    bool IsActive,
    bool IsFired,
    long TotalWagesPaid,
    string TotalWagesDisplay,
    int FighterLaunches,
    int FighterLosses,
    DateTimeOffset LastSeenUtc);

/// <summary>
/// Aggregated snapshot of SLF crew wages, active status, and undock hangar safety check.
/// </summary>
public sealed record SlfCrewSnapshot(
    bool HasFighterHangarInstalled,
    bool HasActivePilot,
    bool UndockWithoutPilotWarning,
    string WarningBanner,
    long TotalHistoricalWagesAllCrew,
    string TotalWagesDisplay,
    string ActivePilotSummary,
    int CrewCount,
    IReadOnlyList<SlfCrewMemberRow> CrewMembers)
{
    public static SlfCrewSnapshot Empty { get; } = new(
        false,
        false,
        false,
        "",
        0,
        "0 CR",
        "No NPC crew recorded yet.",
        0,
        Array.Empty<SlfCrewMemberRow>());
}
