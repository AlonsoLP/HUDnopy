// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Platform/SpanshSystemData.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Models for Spansh system intelligence and enrichment states.
// -----------------------------------------------------------------------------

namespace HUDnopy.Models;

/// <summary>
/// Models for Spansh system intelligence and enrichment states.
/// </summary>
public enum SpanshSystemDataStatus
{
    Disabled,
    WaitingForSystem,
    Loading,
    Ready,
    Error
}

public sealed record SpanshSystemDataState(
    SpanshSystemDataStatus Status,
    SpanshSystemSnapshot? Snapshot,
    bool IsStale);

public sealed class SpanshSystemSnapshot
{
    public int SchemaVersion { get; set; }
    public ulong Id64 { get; set; }
    public string Name { get; set; } = "";
    public int BodyCount { get; set; }
    public int StationCount { get; set; }
    public string Allegiance { get; set; } = "";
    public string Government { get; set; } = "";
    public string Economy { get; set; } = "";
    public string Security { get; set; } = "";
    public long Population { get; set; }
    public string PowerInfo { get; set; } = "";
    public DateTimeOffset FetchedAtUtc { get; set; }
    public List<SpanshBodySummary> Bodies { get; set; } = new();
    public List<SpanshStationSummary> Stations { get; set; } = new();
}

public sealed record SpanshBodySummary(
    string Name,
    string Type,
    double? DistanceToArrival,
    bool? IsLandable,
    int? BodyId = null,
    double? SurfaceGravity = null,
    double? SurfaceTemperature = null,
    string? AtmosphereType = null,
    bool HasRings = false,
    List<ExplorationParentRef>? Parents = null,
    List<string>? BeltNames = null,
    List<string>? StationNames = null);

public sealed record SpanshStationSummary(
    string Name,
    string Type,
    string BodyName,
    double? DistanceToArrival,
    string ControllingFaction);

public sealed record SpanshBodyDisplay(
    string Name,
    string Type,
    string ArrivalDistance,
    string Landable);

public sealed record SpanshStationDisplay(
    string Name,
    string Type,
    string BodyName,
    string ArrivalDistance,
    string ControllingFaction);

public sealed record SpanshSystemDisplay(
    string Title,
    string Status,
    string Summary,
    string Updated,
    string SourceNote,
    string BodiesTitle,
    string StationsTitle,
    string EmptyBodies,
    string EmptyStations,
    string BodyHeader,
    string TypeHeader,
    string ArrivalHeader,
    string LandableHeader,
    string StationHeader,
    string StationBodyHeader,
    string FactionHeader,
    IReadOnlyList<SpanshBodyDisplay> Bodies,
    IReadOnlyList<SpanshStationDisplay> Stations);
