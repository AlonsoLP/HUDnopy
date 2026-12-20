// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Tactical/CombatPostMortemModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Models for automatic combat post-mortem analysis covering shield
//              collapse, hull loss, module failure sequence, and exact cost.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Serialization;

namespace HUDnopy.Models;

/// <summary>
/// Single chronological entry captured inside the rolling 120-second combat telemetry buffer.
/// </summary>
public sealed record CombatTimelineEntry(
    DateTimeOffset TimestampUtc,
    string EventType,
    string Summary,
    string? Target = null,
    double? ValuePercent = null)
{
    [JsonIgnore]
    public string TimeDisplay => TimestampUtc.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    [JsonIgnore]
    public string ValueDisplay => ValuePercent.HasValue && double.IsFinite(ValuePercent.Value)
        ? string.Create(CultureInfo.InvariantCulture, $"{ValuePercent.Value:0}%")
        : "—";
}

/// <summary>
/// Structured post-mortem summary generated on shield collapse (ShieldState) or ship destruction (Died).
/// </summary>
public sealed record CombatPostMortemReport(
    DateTimeOffset TimestampUtc,
    string Outcome,
    string SystemName,
    string ShipName,
    string ShipType,
    string PrimaryAttacker,
    double? ShieldSurvivalSeconds,
    IReadOnlyList<string> FailedModulesOrder,
    long EstimatedLossCredits,
    long RebuyCostCredits,
    long LostCartographyCredits,
    long LostExobiologyCredits,
    long LostBountiesCredits,
    IReadOnlyList<CombatTimelineEntry> Timeline)
{
    [JsonIgnore]
    public string TimestampDisplay => TimestampUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    [JsonIgnore]
    public string ShieldSurvivalDisplay => ShieldSurvivalSeconds.HasValue && double.IsFinite(ShieldSurvivalSeconds.Value)
        ? string.Create(CultureInfo.InvariantCulture, $"{ShieldSurvivalSeconds.Value:0.0} s")
        : "—";

    [JsonIgnore]
    public string FailedModulesDisplay => FailedModulesOrder.Count > 0
        ? string.Join(" → ", FailedModulesOrder)
        : "—";

    [JsonIgnore]
    public string LossDisplay => EstimatedLossCredits > 0
        ? $"{EstimatedLossCredits.ToString("N0", ShipState.EsCulture)} CR"
        : "0 CR";

    [JsonIgnore]
    public string LocationShipDisplay => string.IsNullOrWhiteSpace(ShipType)
        ? SystemName
        : $"{SystemName} · {ShipName} ({ShipType})";
}

/// <summary>
/// Live snapshot of captured combat post-mortem reports for Desktop WPF, Web HUD, and AI Copilot.
/// </summary>
public sealed record CombatPostMortemSnapshot(
    bool HasReport,
    bool HasActiveIncident,
    int RecentEventsCount,
    string Summary,
    CombatPostMortemReport? LatestReport,
    IReadOnlyList<CombatPostMortemReport> RecentReports)
{
    public static readonly CombatPostMortemSnapshot Empty = new(
        HasReport: false,
        HasActiveIncident: false,
        RecentEventsCount: 0,
        Summary: "No combat incidents recorded",
        LatestReport: null,
        RecentReports: Array.Empty<CombatPostMortemReport>());
}
