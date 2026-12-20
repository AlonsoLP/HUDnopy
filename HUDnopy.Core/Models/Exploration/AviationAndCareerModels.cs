// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Exploration/AviationAndCareerModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Telemetry models for interactive pre-flight checklists, personal
//              career trophy records, and the 2D Milky Way galactic heatmap.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace HUDnopy.Models;

/// <summary>
/// Single pre-flight / pre-expedition checklist item with live telemetry auto-evaluation or manual/voice toggle.
/// </summary>
public sealed record FlightChecklistItemSnapshot(
    string Id,
    string Label,
    bool IsAutoEvaluated,
    bool AutoPassed,
    bool ManualChecked,
    bool IsComplete,
    string StatusDetail);

/// <summary>
/// Snapshot of the active aviation checklist profile and completion metrics.
/// </summary>
public sealed record FlightChecklistSnapshot(
    string ProfileId,
    string ProfileName,
    int CompletedCount,
    int TotalCount,
    int AutoWarningCount,
    string NextPendingLabel,
    IReadOnlyList<FlightChecklistItemSnapshot> Items,
    string StatusSummary)
{
    public static readonly FlightChecklistSnapshot Empty =
        new("standard", "Standard Departure", 0, 0, 0, "", Array.Empty<FlightChecklistItemSnapshot>(), "Ready");
}

/// <summary>
/// 1,000 × 1,000 Ly sector cell in the galactic XZ plane tracking visited star systems.
/// </summary>
public sealed record GalacticHeatmapCell(int GridX, int GridZ, int Visits);

/// <summary>
/// Single personal career milestone trophy record extracted from historical Journals.
/// </summary>
public sealed record CareerTrophyRecord(
    string Key,
    string Title,
    string ValueDisplay,
    string LocationDisplay,
    DateTimeOffset? AchievedUtc)
{
    public string DateDisplay => AchievedUtc?.ToLocalTime().ToString("yyyy-MM-dd") ?? "—";
}

/// <summary>
/// Career Trophy Room records and 2D Milky Way heatmap computed offline from Journal logs.
/// </summary>
public sealed record CareerTrophyAndHeatmapSnapshot(
    int JournalsScanned,
    int UniqueSystemsWithCoords,
    double FarthestFromSolLy,
    string FarthestSystemName,
    double MaxGravityLandedG,
    string MaxGravityBodyName,
    long LargestSinglePayoutCredits,
    string LargestPayoutSource,
    double LongestJumpLy,
    string LongestJumpSystem,
    string MostVisitedSystem,
    int MostVisitedCount,
    IReadOnlyList<CareerTrophyRecord> Trophies,
    IReadOnlyList<GalacticHeatmapCell> HeatmapCells)
{
    public static readonly CareerTrophyAndHeatmapSnapshot Empty =
        new(0, 0, 0, "", 0, "", 0, "", 0, "", "", 0, Array.Empty<CareerTrophyRecord>(), Array.Empty<GalacticHeatmapCell>());
}
