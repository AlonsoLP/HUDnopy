// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Platform/ExternalIntegrationModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Domain models for v0.3.0 external API integrations (Frontier cAPI
//              extended data, EDSM discovery intel, Inara profiles, EliteBGS
//              watchlist, Ardent Insight markets, EDAstro DSSA, and Spansh search).
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;

namespace HUDnopy.Models;

/// <summary>
/// Stored ship module retrieved from Journal StoredModules or Frontier cAPI (/profile).
/// </summary>
public sealed class StoredModuleItem
{
    public string Name { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string StarSystem { get; set; } = "";
    public string StationName { get; set; } = "";
    public long BuyPrice { get; set; }
    public string Engineering { get; set; } = "";
    public int StorageSlot { get; set; }
    public long TransferCost { get; set; }
    public int TransferTimeSeconds { get; set; }
    public bool InTransit { get; set; }
    public bool Hot { get; set; }
    public string EngineerBlueprint { get; set; } = "";
    public int EngineerLevel { get; set; }
    public string PriceDisplay => BuyPrice > 0 ? $"{BuyPrice:N0} CR" : "—";

    [JsonIgnore]
    public string TransferCostDisplay => TransferCost > 0
        ? $"{TransferCost.ToString("N0", CultureInfo.InvariantCulture)} CR"
        : "—";

    [JsonIgnore]
    public string TransferTimeDisplay => InTransit
        ? "In Transit"
        : TransferTimeSeconds > 0
            ? (TransferTimeSeconds >= 3600
                ? $"{TransferTimeSeconds / 3600}h {(TransferTimeSeconds % 3600) / 60:D2}m"
                : $"{Math.Max(1, (int)Math.Ceiling(TransferTimeSeconds / 60.0))}m")
            : "Here";

    [JsonIgnore]
    public string LocationDisplay => string.IsNullOrWhiteSpace(StationName) || StationName == "—"
        ? (string.IsNullOrWhiteSpace(StarSystem) ? "---" : StarSystem)
        : $"{StarSystem} · {StationName}";

    internal StoredModuleItem Snapshot() => (StoredModuleItem)MemberwiseClone();
}

/// <summary>
/// Active Fleet Carrier commodity market order (buy or sell) retrieved from Frontier cAPI (/fleetcarrier).
/// </summary>
public sealed class CarrierMarketOrderItem
{
    public string Commodity { get; set; } = "";
    public string OrderType { get; set; } = ""; // "Sell" | "Buy"
    public int Quantity { get; set; }
    public long Price { get; set; }
    public string PriceDisplay => $"{Price:N0} CR";

    internal CarrierMarketOrderItem Snapshot() => (CarrierMarketOrderItem)MemberwiseClone();
}

/// <summary>
/// Commander profile snapshot fetched from Inara Read API (getCommanderProfile).
/// </summary>
public sealed class InaraCommanderProfile
{
    public string CommanderName { get; set; } = "";
    public string SquadronName { get; set; } = "";
    public string SquadronRank { get; set; } = "";
    public string PreferredAllegiance { get; set; } = "";
    public string InaraUrl { get; set; } = "";
    public DateTimeOffset FetchedAtUtc { get; set; }

    internal InaraCommanderProfile Snapshot() => (InaraCommanderProfile)MemberwiseClone();
}

/// <summary>
/// EDSM discovery status, known body count, estimated scan value, and faction intel for the current system.
/// </summary>
public sealed class EdsmSystemDiscoveryIntel
{
    public string SystemName { get; set; } = "";
    public bool IsKnownInEdsm { get; set; }
    public int KnownBodiesCount { get; set; }
    public long EstimatedScanValue { get; set; }
    public string ControllingFaction { get; set; } = "";
    public List<SystemFactionItem> Factions { get; set; } = new();
    public DateTimeOffset FetchedAtUtc { get; set; }

    public string DiscoveryBadge => IsKnownInEdsm
        ? $"EDSM: {KnownBodiesCount} bodies (~{EstimatedScanValue:N0} CR)"
        : "EDSM: UNDISCOVERED / NEW SYSTEM";

    internal EdsmSystemDiscoveryIntel Snapshot() => new()
    {
        SystemName = SystemName,
        IsKnownInEdsm = IsKnownInEdsm,
        KnownBodiesCount = KnownBodiesCount,
        EstimatedScanValue = EstimatedScanValue,
        ControllingFaction = ControllingFaction,
        Factions = Factions.Select(static f => f.Snapshot()).ToList(),
        FetchedAtUtc = FetchedAtUtc
    };
}

/// <summary>
/// Watched minor faction presence entry fetched from EliteBGS v5.
/// </summary>
public sealed class EliteBgsFactionWatchItem
{
    public string FactionName { get; set; } = "";
    public string SystemName { get; set; } = "";
    public double InfluencePercent { get; set; }
    public double? PreviousInfluencePercent { get; set; }
    public string State { get; set; } = "";
    public string PreviousState { get; set; } = "";
    public string ActiveStates { get; set; } = "";
    public string PendingStates { get; set; } = "";
    public string DataSource { get; set; } = "EliteBGS";
    public DateTimeOffset UpdatedAtUtc { get; set; }

    public string InfluenceDisplay => double.IsFinite(InfluencePercent) ? $"{InfluencePercent:0.0}%" : "—";
    public double? InfluenceDeltaPercent => PreviousInfluencePercent.HasValue &&
        double.IsFinite(InfluencePercent) && double.IsFinite(PreviousInfluencePercent.Value)
        ? Math.Round(InfluencePercent - PreviousInfluencePercent.Value, 1)
        : null;
    public string InfluenceDeltaDisplay => InfluenceDeltaPercent.HasValue
        ? (InfluenceDeltaPercent.Value > 0
            ? $"+{InfluenceDeltaPercent.Value.ToString("0.0", CultureInfo.InvariantCulture)}%"
            : $"{InfluenceDeltaPercent.Value.ToString("0.0", CultureInfo.InvariantCulture)}%")
        : "—";
    public string StateTransitionDisplay =>
        !string.IsNullOrWhiteSpace(PreviousState) &&
        !string.Equals(PreviousState, State, StringComparison.OrdinalIgnoreCase)
            ? $"{PreviousState} → {State}"
            : State;

    public bool HasConflict =>
        State?.Contains("War", StringComparison.OrdinalIgnoreCase) == true ||
        State?.Contains("Election", StringComparison.OrdinalIgnoreCase) == true ||
        ActiveStates?.Contains("War", StringComparison.OrdinalIgnoreCase) == true ||
        ActiveStates?.Contains("Election", StringComparison.OrdinalIgnoreCase) == true ||
        PendingStates?.Contains("War", StringComparison.OrdinalIgnoreCase) == true ||
        PendingStates?.Contains("Election", StringComparison.OrdinalIgnoreCase) == true;

    internal EliteBgsFactionWatchItem Snapshot() => (EliteBgsFactionWatchItem)MemberwiseClone();
}

/// <summary>
/// Detected post-tick change event for a watched minor faction (conflict, state shift, or influence delta).
/// </summary>
public sealed record BgsWatchChangeEvent(
    string FactionName,
    string SystemName,
    string ChangeKind, // "conflict" | "state" | "influence"
    double PreviousInfluencePercent,
    double CurrentInfluencePercent,
    double DeltaPercent,
    string PreviousState,
    string CurrentState,
    string ActiveStates,
    string PendingStates,
    DateTimeOffset DetectedAtUtc);

/// <summary>
/// Live commodity buy/sell offer returned by the Ardent Insight v2 open market API.
/// </summary>
public sealed record ArdentMarketOfferItem(
    string Commodity,
    string Mode, // "buy" | "sell"
    string SystemName,
    string StationName,
    double DistanceLy,
    long Price,
    long Quantity,
    string MaxLandingPad,
    string UpdatedDisplay)
{
    public string DistanceDisplay => double.IsFinite(DistanceLy)
        ? $"{DistanceLy.ToString("0.0", CultureInfo.InvariantCulture)} LY"
        : "—";
    public string PriceDisplay => $"{Price:N0} CR";
    public string QuantityDisplay => $"{Quantity:N0}";
}

/// <summary>
/// Deep Space Support Array (DSSA) Fleet Carrier entry fetched from EDAstro.
/// </summary>
public sealed record DssaCarrierItem(
    string Callsign,
    string Name,
    string SystemName,
    string Region,
    string Status,
    double DistanceLy,
    double X,
    double Y,
    double Z)
{
    public string DistanceDisplay => double.IsFinite(DistanceLy)
        ? $"{DistanceLy.ToString("0.0", CultureInfo.InvariantCulture)} LY"
        : "—";
}

/// <summary>
/// Planetary body search result from Spansh (/api/bodies/search).
/// </summary>
public sealed record SpanshBodySearchItem(
    string SystemName,
    string BodyName,
    string SubType,
    double DistanceLy,
    double? GravityG,
    bool IsLandable,
    string MaterialsSummary)
{
    public string DistanceDisplay => double.IsFinite(DistanceLy)
        ? $"{DistanceLy.ToString("0.0", CultureInfo.InvariantCulture)} LY"
        : "—";
    public string GravityDisplay => GravityG.HasValue && double.IsFinite(GravityG.Value)
        ? $"{GravityG.Value.ToString("0.00", CultureInfo.InvariantCulture)} G"
        : "—";
}

/// <summary>
/// Fleet Carrier station search result from Spansh (/api/stations/search).
/// </summary>
public sealed record SpanshCarrierSearchItem(
    string Callsign,
    string SystemName,
    double DistanceLy,
    string ServicesSummary,
    string UpdatedDisplay)
{
    public string DistanceDisplay => double.IsFinite(DistanceLy)
        ? $"{DistanceLy.ToString("0.0", CultureInfo.InvariantCulture)} LY"
        : "—";
}

/// <summary>
/// Single star-system presence entry for a minor faction indexed from the Spansh factions dump.
/// </summary>
public sealed record SpanshFactionPresence(
    string SystemName,
    ulong Id64,
    double InfluencePercent,
    string State,
    bool IsControlling);

/// <summary>
/// Indexed minor faction record built from Spansh's <c>factions.json.gz</c> dump.
/// </summary>
public sealed class SpanshFactionRecord
{
    public string Name { get; set; } = "";
    public string Allegiance { get; set; } = "";
    public string Government { get; set; } = "";
    public List<SpanshFactionPresence> Systems { get; set; } = new();

    [JsonIgnore]
    public int SystemCount => Systems.Count;
    [JsonIgnore]
    public int ControlledCount => Systems.Count(static s => s.IsControlling);
    [JsonIgnore]
    public string TopSystemsDisplay => Systems.Count == 0
        ? "—"
        : string.Join(", ", Systems.Take(4).Select(static s =>
            $"{s.SystemName} ({s.InfluencePercent.ToString("0.0", CultureInfo.InvariantCulture)}%{(s.IsControlling ? " ★" : "")})"));
}

/// <summary>
/// Live status snapshot of the opt-in local Spansh factions dump index.
/// </summary>
public sealed record SpanshFactionsDumpStatus(
    bool Enabled,
    bool HasIndex,
    bool IsDownloading,
    int FactionCount,
    int PresenceCount,
    long IndexSizeBytes,
    DateTimeOffset? DownloadedAtUtc,
    string LastMessage);

/// <summary>
/// Flat UI/Web projection for an offline Spansh faction search match.
/// </summary>
public sealed record SpanshFactionSearchRow(
    string Name,
    string Allegiance,
    string Government,
    int SystemCount,
    int ControlledCount,
    string TopSystemsDisplay,
    string UpdatedDisplay);
