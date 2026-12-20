// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Platform/UnifiedViewModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Unified multi-source view models with explicit source provenance
//              for Desktop WPF and Web HUD touch-friendly tables.
// -----------------------------------------------------------------------------

using System.Globalization;

namespace HUDnopy.Models;

/// <summary>
/// Unified faction row merging local Journal telemetry (Priority 1), EliteBGS (Priority 2),
/// and EDSM fallback (Priority 3) with explicit provenance tracking.
/// </summary>
public sealed class UnifiedFactionRow
{
    public string Name { get; set; } = "";
    public string DisplayName => IsWatched ? $"★ {Name}" : Name;
    public string SystemName { get; set; } = "";
    public double InfluencePercent { get; set; }
    public string InfluenceDisplay => double.IsFinite(InfluencePercent) ? $"{InfluencePercent:0.0}%" : "—";
    public string FactionState { get; set; } = "";
    public string Government { get; set; } = "";
    public string Allegiance { get; set; } = "";
    public double? MyReputation { get; set; }
    public string ReputationDisplay => MyReputation.HasValue && double.IsFinite(MyReputation.Value) ? $"{MyReputation.Value:0}%" : "—";
    public string ActiveStates { get; set; } = "—";
    public string PendingStates { get; set; } = "—";
    public string UpdatedDisplay { get; set; } = "—";
    public bool IsWatched { get; set; }
    public bool IsInCurrentSystem { get; set; } = true;
    public string DataSource { get; set; } = "Journal";
}

/// <summary>
/// Unified system station row merging local Journal docked/visited telemetry (Priority 1),
/// Spansh system data (Priority 2), and EDSM enrichment (Priority 3).
/// </summary>
public sealed class UnifiedStationRow
{
    public string Name { get; set; } = "";
    public string DisplayName => IsDocked ? $"● {Name}" : Name;
    public string Type { get; set; } = "—";
    public string BodyName { get; set; } = "—";
    public double? ArrivalDistanceLs { get; set; }
    public string ArrivalDistance => ArrivalDistanceLs.HasValue && double.IsFinite(ArrivalDistanceLs.Value)
        ? $"{ArrivalDistanceLs.Value.ToString("N0", CultureInfo.InvariantCulture)} ls"
        : "—";
    public string ControllingFaction { get; set; } = "—";
    public string Economy { get; set; } = "—";
    public string Services { get; set; } = "—";
    public bool IsDocked { get; set; }
    public string DataSource { get; set; } = "Journal";
}

/// <summary>
/// Unified Odyssey on-foot inventory row merging Backpack.json (suit) and ShipLocker.json (ship storage).
/// </summary>
public sealed class UnifiedOnFootItem
{
    public string Name { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Type { get; set; } = "";
    public int BackpackCount { get; set; }
    public int ShipLockerCount { get; set; }
    public int TotalCount => BackpackCount + ShipLockerCount;
    public string BartenderCategory { get; set; } = "engineering";
    public string BartenderBadge { get; set; } = "⚙ ENG";
    public string BartenderReason { get; set; } = "";
    public string BackpackDisplay => BackpackCount > 0 ? BackpackCount.ToString("N0", ShipState.EsCulture) : "—";
    public string ShipLockerDisplay => ShipLockerCount > 0 ? ShipLockerCount.ToString("N0", ShipState.EsCulture) : "—";
    public string TotalDisplay => TotalCount.ToString("N0", ShipState.EsCulture);
    public string LocationSummary => (BackpackCount > 0, ShipLockerCount > 0) switch
    {
        (true, true) => "Backpack + Ship Locker",
        (true, false) => "Backpack",
        (false, true) => "Ship Locker",
        _ => "—"
    };
    public string DataSource => (BackpackCount > 0, ShipLockerCount > 0) switch
    {
        (true, true) => "Backpack.json + ShipLocker.json",
        (true, false) => "Backpack.json",
        (false, true) => "ShipLocker.json",
        _ => "—"
    };
}

/// <summary>
/// Unified Fleet Carrier commodity row merging hold stock (CarrierCargo) with active market orders (Frontier cAPI).
/// </summary>
public sealed class UnifiedCarrierItem
{
    public string Commodity { get; set; } = "";
    public int StockQuantity { get; set; }
    public string StockDisplay => StockQuantity > 0 ? StockQuantity.ToString("N0", ShipState.EsCulture) : "—";
    public bool Stolen { get; set; }
    public string OriginSystem { get; set; } = "—";
    public string OrderType { get; set; } = "";
    public int OrderQuantity { get; set; }
    public long OrderPrice { get; set; }
    public string MarketSummary => string.IsNullOrWhiteSpace(OrderType)
        ? "—"
        : $"{OrderType} · {OrderPrice.ToString("N0", ShipState.EsCulture)} CR ({OrderQuantity.ToString("N0", ShipState.EsCulture)})";
    public string OrderQuantityDisplay => OrderQuantity > 0 ? OrderQuantity.ToString("N0", ShipState.EsCulture) : "—";
    public string DataSource => (StockQuantity > 0, !string.IsNullOrWhiteSpace(OrderType)) switch
    {
        (true, true) => "Cargo + Market (cAPI)",
        (true, false) => "Cargo",
        (false, true) => "Market (cAPI)",
        _ => "—"
    };
}

/// <summary>
/// Read-only EDSM system summary fetched on demand when inspecting a jump in NavRoute.json.
/// </summary>
public sealed record RouteSystemEdsmSummary(
    string SystemName,
    bool IsKnown,
    string Allegiance,
    string Government,
    string Economy,
    string Security,
    long Population,
    string ControllingFaction,
    int KnownBodiesCount,
    int StationCount,
    string TopStations,
    string NotableBodies);

/// <summary>
/// Read-only Spansh system summary fetched on demand when inspecting a jump in NavRoute.json.
/// </summary>
public sealed record RouteSystemSpanshSummary(
    string SystemName,
    int BodyCount,
    int StationCount,
    string TopStations,
    string Allegiance,
    string Government,
    string Economy,
    string Security,
    long Population,
    string PowerInfo);
