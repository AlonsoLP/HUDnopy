// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Operations/UnlockRoadmapModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Models for scoring unlock progress across Bubble/Colonia/Odyssey
//              Engineers and Guardian/Human Tech Broker modules.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;

namespace HUDnopy.Models;

/// <summary>
/// Single Engineer or Tech Broker unlock milestone cross-referenced against inventory and EngineerProgress.
/// </summary>
public sealed record UnlockRoadmapRow(
    string Id,
    string Category,
    string TargetName,
    string RegionOrBroker,
    string StatusBadge,
    double CompletionPercent,
    bool IsUnlocked,
    bool ReadyNow,
    string RequirementsDisplay,
    string MissingDisplay,
    string PrereqDisplay)
{
    public string CompletionDisplay => double.IsFinite(CompletionPercent)
        ? string.Create(CultureInfo.InvariantCulture, $"{CompletionPercent:0}%")
        : "—";
}

/// <summary>
/// Complete unlock roadmap snapshot covering curated Engineers and Tech Broker recipes.
/// </summary>
public sealed record UnlockRoadmapSnapshot(
    int TotalTracked,
    int UnlockedCount,
    int ReadyToUnlockCount,
    int NearCompletionCount,
    string NextRecommendedAction,
    string Summary,
    IReadOnlyList<UnlockRoadmapRow> Rows)
{
    public static readonly UnlockRoadmapSnapshot Empty = new(
        TotalTracked: 0,
        UnlockedCount: 0,
        ReadyToUnlockCount: 0,
        NearCompletionCount: 0,
        NextRecommendedAction: "—",
        Summary: "No telemetry loaded yet",
        Rows: Array.Empty<UnlockRoadmapRow>());
}
