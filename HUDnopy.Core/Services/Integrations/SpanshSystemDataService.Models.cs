// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Integrations/SpanshSystemDataService.Models.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Immutable Spansh API response records for stations, mining rings, routes, and trade hops.
// -----------------------------------------------------------------------------

namespace HUDnopy.Services;

public sealed record SpanshServiceStationItem(
    string SystemName,
    string StationName,
    string DistanceDisplay,
    string LandingPad,
    string Detail,
    double? X = null,
    double? Y = null,
    double? Z = null);

public sealed record SpanshMiningRingItem(
    string SystemName,
    string BodyName,
    string RingName,
    string RingType,
    string DistanceDisplay,
    string Signals);

public sealed record SpanshRouteWaypoint(
    int Index,
    string SystemName,
    string DistanceDisplay,
    string Details,
    bool IsNeutron,
    bool Completed,
    double? X = null,
    double? Y = null,
    double? Z = null,
    string? StarClass = null)
{
    public string StatusDisplay => Completed ? "✓" : (IsNeutron ? "⚡" : "•");
}

public sealed record SpanshTradeHopItem(
    int Hop,
    string FromSystem,
    string FromStation,
    string ToSystem,
    string ToStation,
    string Commodity,
    string ProfitDisplay,
    string DistanceDisplay)
{
    public string RouteDisplay => $"{FromSystem} ({FromStation}) → {ToSystem} ({ToStation})";
}
