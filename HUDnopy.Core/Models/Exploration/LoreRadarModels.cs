// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Exploration/LoreRadarModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Models for 3D proximity detection of unvisited Generation Ships,
//              abandoned INRA bases, and historic Elite Dangerous lore beacons.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Serialization;

namespace HUDnopy.Models;

/// <summary>
/// Single cataloged lore landmark enriched with 3D distance from current ship StarPos and visited state.
/// </summary>
public sealed record LoreLandmarkRow(
    string Id,
    string Category,
    string Name,
    string SystemName,
    string BodyOrLocation,
    double DistanceLy,
    bool IsVisited,
    bool WithinAlertRadius,
    string LoreTeaser)
{
    [JsonIgnore]
    public string DistanceDisplay => double.IsFinite(DistanceLy) && DistanceLy < 999999.0
        ? string.Create(CultureInfo.InvariantCulture, $"{DistanceLy:0.0} LY")
        : "—";

    [JsonIgnore]
    public string StatusBadge => IsVisited
        ? "✓ Visited"
        : (WithinAlertRadius ? "📡 NEARBY (<50 LY)" : "Unvisited");
}

/// <summary>
/// Live proximity snapshot of nearby unvisited Generation Ships, INRA bases, and historic beacons.
/// </summary>
public sealed record LoreRadarSnapshot(
    double AlertRadiusLy,
    int NearbyUnvisitedCount,
    int TotalVisitedCount,
    int TotalCatalogCount,
    string AlertBanner,
    string Summary,
    IReadOnlyList<LoreLandmarkRow> NearestLandmarks)
{
    public static readonly LoreRadarSnapshot Empty = new(
        AlertRadiusLy: 50.0,
        NearbyUnvisitedCount: 0,
        TotalVisitedCount: 0,
        TotalCatalogCount: 0,
        AlertBanner: "",
        Summary: "Lore Radar: waiting for 3D system coordinates",
        NearestLandmarks: Array.Empty<LoreLandmarkRow>());
}
