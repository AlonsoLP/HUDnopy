// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Operations/CarrierAnalyticsModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Immutable models for Fleet Carrier financial upkeep forecasting,
//              service breakdown, tritium jump economics, and market arbitrage.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;

namespace HUDnopy.Models;

/// <summary>
/// Weekly upkeep breakdown for an installed Fleet Carrier service.
/// </summary>
public sealed record CarrierCrewServiceInfo(
    string Role,
    string DisplayName,
    bool Installed,
    bool Active,
    long WeeklyActiveCost,
    long WeeklySuspendedCost)
{
    public long CurrentWeeklyCost => !Installed ? 0 : (Active ? WeeklyActiveCost : WeeklySuspendedCost);
    public long PotentialWeeklySavings => !Installed || !Active ? 0 : Math.Max(0, WeeklyActiveCost - WeeklySuspendedCost);
    public string StatusDisplay => !Installed ? "Not Installed" : (Active ? "Active" : "Suspended");
    public string WeeklyCostDisplay => $"{CurrentWeeklyCost:N0} CR";
    public string SavingsDisplay => PotentialWeeklySavings > 0 ? $"-{PotentialWeeklySavings:N0} CR" : "—";
}

/// <summary>
/// Canonical Fleet Carrier service upkeep rates and role normalizer shared by Journal and cAPI parsers.
/// </summary>
public static class CarrierCrewCatalog
{
    public const long CoreBaseWeeklyUpkeep = 5_000_000;

    public static CarrierCrewServiceInfo Resolve(string? rawRole, bool installed, bool active)
    {
        string roleKey = (rawRole ?? "").Trim();
        string norm = roleKey.Replace("_", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant();
        var (displayName, activeCost, suspendedCost) = norm switch
        {
            "refuel" => ("Refuel", 1_500_000L, 750_000L),
            "repair" => ("Repair", 1_500_000L, 750_000L),
            "rearm" or "armoury" => ("Armoury / Rearm", 1_500_000L, 750_000L),
            "redemption" or "voucherredemption" => ("Redemption Office", 1_850_000L, 850_000L),
            "shipyard" => ("Shipyard", 6_500_000L, 1_800_000L),
            "outfitting" => ("Outfitting", 5_000_000L, 1_500_000L),
            "blackmarket" or "securetrading" => ("Secure Warehouse", 2_000_000L, 1_250_000L),
            "exploration" or "universalcartographics" => ("Universal Cartographics", 1_850_000L, 700_000L),
            "vistagenomics" or "genomics" => ("Vista Genomics", 1_500_000L, 700_000L),
            "pioneersupplies" or "supplies" => ("Pioneer Supplies", 5_000_000L, 1_500_000L),
            "bartender" => ("Bartender", 1_750_000L, 1_250_000L),
            "commodities" or "market" => ("Commodity Market", 0L, 0L),
            _ => (string.IsNullOrWhiteSpace(roleKey) ? "Service" : roleKey, 1_500_000L, 750_000L)
        };

        return new CarrierCrewServiceInfo(
            string.IsNullOrWhiteSpace(roleKey) ? norm : roleKey,
            displayName,
            installed,
            installed && active,
            activeCost,
            suspendedCost);
    }
}

/// <summary>
/// Fleet Carrier upkeep runway projection, service savings, and mass-adjusted tritium jump cost.
/// </summary>
public sealed record CarrierUpkeepForecastSnapshot(
    bool HasCarrier,
    long BalanceCredits,
    long AvailableCredits,
    long ReserveCredits,
    long BaseWeeklyUpkeep,
    long ServicesWeeklyUpkeep,
    long TotalWeeklyUpkeep,
    long PotentialWeeklySavingsIfSuspended,
    double RunwayWeeks,
    double RunwayMonths,
    string ProjectedDepletionDateUtc,
    int SafetyThresholdWeeks,
    bool IsLowRunwayWarning,
    int TritiumPerMaxJumpTons,
    long TritiumCostPerMaxJumpCredits,
    int MaxJumpsWithDepotFuel,
    string SummaryText,
    IReadOnlyList<CarrierCrewServiceInfo> Services)
{
    public static CarrierUpkeepForecastSnapshot Empty { get; } = new(
        false,
        0,
        0,
        0,
        CarrierCrewCatalog.CoreBaseWeeklyUpkeep,
        0,
        CarrierCrewCatalog.CoreBaseWeeklyUpkeep,
        0,
        0,
        0,
        "—",
        4,
        false,
        0,
        0,
        0,
        "Waiting for Fleet Carrier telemetry...",
        Array.Empty<CarrierCrewServiceInfo>());
}

/// <summary>
/// Monitored Fleet Carrier Buy/Sell order with fill tracking and nearby market spread.
/// </summary>
public sealed record CarrierOrderMonitorItem(
    string Commodity,
    string OrderType,
    int InitialQuantity,
    int RemainingQuantity,
    int FilledQuantity,
    double FillPercent,
    long CarrierPrice,
    long? NearbyReferencePrice,
    string NearbyStationName,
    long? UnitSpreadCredits,
    long? TotalProfitEstimate,
    string AlertState,
    string StatusBadge)
{
    public string FillDisplay => InitialQuantity > 0
        ? $"{FilledQuantity:N0}/{InitialQuantity:N0} ({FillPercent.ToString("0", CultureInfo.InvariantCulture)}%)"
        : $"{RemainingQuantity:N0} t";

    public string PriceDisplay => $"{CarrierPrice:N0} CR";

    public string SpreadDisplay => UnitSpreadCredits is long sp && sp != 0
        ? $"{(sp >= 0 ? "+" : "")}{sp:N0} CR/t" + (string.IsNullOrWhiteSpace(NearbyStationName) ? "" : $" ({NearbyStationName})")
        : "—";
}

/// <summary>
/// Live Fleet Carrier market order monitor and arbitrage summary.
/// </summary>
public sealed record CarrierMarketMonitorSnapshot(
    bool HasOrders,
    int ActiveBuyOrders,
    int ActiveSellOrders,
    int FilledAlertCount,
    int LowStockAlertCount,
    int ArbitrageOpportunityCount,
    string SummaryText,
    IReadOnlyList<CarrierOrderMonitorItem> Orders)
{
    public static CarrierMarketMonitorSnapshot Empty { get; } = new(
        false,
        0,
        0,
        0,
        0,
        0,
        "No active carrier market orders tracked.",
        Array.Empty<CarrierOrderMonitorItem>());
}
