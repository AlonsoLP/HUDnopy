// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Exploration/CodexTrackerModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Models tracking Codex discoveries across all 42 Galactic Regions.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Serialization;

namespace HUDnopy.Models;

/// <summary>
/// Persisted Codex discovery entry logged from live or archived Journal CodexEntry events.
/// </summary>
public sealed record CodexDiscoveredEntry(
    string Region,
    string Category,
    string Name,
    string SystemName,
    DateTimeOffset TimestampUtc);

/// <summary>
/// Per-region Codex progress row comparing recorded discoveries against curated checklist targets.
/// </summary>
public sealed record CodexRegionProgressRow(
    string RegionName,
    int DiscoveredCount,
    int TargetChecklistCount,
    double CompletionPercent,
    string MissingHighlights,
    bool IsCurrentRegion)
{
    [JsonIgnore]
    public string RegionDisplay => IsCurrentRegion ? $"★ {RegionName}" : RegionName;

    [JsonIgnore]
    public string ProgressDisplay => double.IsFinite(CompletionPercent)
        ? string.Create(CultureInfo.InvariantCulture, $"{DiscoveredCount} ({CompletionPercent:0}%)")
        : string.Create(CultureInfo.InvariantCulture, $"{DiscoveredCount} (—)");
}

/// <summary>
/// Galactic Codex completion snapshot across all 42 sectors.
/// </summary>
public sealed record CodexTrackerSnapshot(
    string CurrentRegion,
    int TotalDiscoveredEntries,
    int RegionsVisitedCount,
    int TotalRegions,
    int HistoricalFilesScanned,
    string CurrentRegionMissingSummary,
    string Summary,
    IReadOnlyList<CodexRegionProgressRow> Regions)
{
    public static readonly CodexTrackerSnapshot Empty = new(
        CurrentRegion: "Inner Orion Spur",
        TotalDiscoveredEntries: 0,
        RegionsVisitedCount: 0,
        TotalRegions: 42,
        HistoricalFilesScanned: 0,
        CurrentRegionMissingSummary: "Lagrange Cloud, Notable Stellar Phenomena, Organic / Exobiology, Geological Site, Xenobiology / Ruins",
        Summary: "Codex Tracker: 0 entries across 0/42 regions",
        Regions: Array.Empty<CodexRegionProgressRow>());
}
