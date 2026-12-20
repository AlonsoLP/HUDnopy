// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Exploration/PrecisionNavigationModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Immutable models for synchronized planetary Lat/Lon navigation,
//              orbital approach / Glide Helper telemetry, and persistent Route Feeder.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;

namespace HUDnopy.Models;

/// <summary>
/// Live synchronized snapshot for planetary surface bearing guidance and orbital Glide Helper metrics.
/// </summary>
public sealed record PlanetaryNavigationSnapshot(
    bool HasTarget,
    double? TargetLatitude,
    double? TargetLongitude,
    string TargetLabel,
    bool VoiceGuidanceEnabled,
    bool GlideAudioEnabled,
    bool HasSurfaceTelemetry,
    double? BearingDegrees,
    double? TurnDeltaDegrees,
    double? DistanceMeters,
    string SteeringArrow,
    string CompassTape,
    string DistanceDisplay,
    string ApproachPhase,
    double VerticalSpeedMps,
    double HorizontalSpeedMps,
    double FlightPathAngleDeg,
    double? RequiredGlideAngleDeg,
    string GlideStatus,
    string GlideAdvice,
    string SummaryText)
{
    public static PlanetaryNavigationSnapshot Empty { get; } = new(
        false,
        null,
        null,
        "",
        false,
        false,
        false,
        null,
        null,
        null,
        "",
        "",
        "—",
        "idle",
        0,
        0,
        0,
        null,
        "off",
        "Standby",
        "No surface target");
}

/// <summary>
/// Single star system entry queued in the universal clipboard / Spansh Route Feeder.
/// </summary>
public sealed record RouteFeederItem(
    int Index,
    string SystemName,
    double DistanceLy,
    string Details,
    bool Completed,
    string TargetBodies = "",
    bool IsNeutron = false,
    double? X = null,
    double? Y = null,
    double? Z = null,
    string? StarClass = null)
{
    public string StatusDisplay => Completed ? "✓" : "○";
    public string DistanceDisplay => double.IsFinite(DistanceLy) && DistanceLy > 0
        ? $"{DistanceLy.ToString("0.0", CultureInfo.InvariantCulture)} Ly"
        : "—";
}

/// <summary>
/// Live synchronized snapshot of the persistent Route Feeder queue.
/// </summary>
public sealed record RouteFeederSnapshot(
    string SourceName,
    bool AutoCopyEnabled,
    bool VoiceAnnounceEnabled,
    int TotalCount,
    int CompletedCount,
    int RemainingCount,
    int CurrentIndex,
    string NextSystemName,
    string NextDetails,
    string LastCopiedSystem,
    string StatusMessage,
    IReadOnlyList<RouteFeederItem> Items)
{
    public static RouteFeederSnapshot Empty { get; } = new(
        "",
        true,
        false,
        0,
        0,
        0,
        0,
        "",
        "",
        "",
        "No active route loaded.",
        Array.Empty<RouteFeederItem>());
}
