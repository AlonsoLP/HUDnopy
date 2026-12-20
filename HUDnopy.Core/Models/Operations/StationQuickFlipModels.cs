// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Operations/StationQuickFlipModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Models for Station Quick-Flip market bargain detection relative
//              to galactic MeanPrice and available cargo space.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;

namespace HUDnopy.Models;

/// <summary>
/// Single commodity sold by the docked station significantly below galactic MeanPrice.
/// </summary>
public sealed record StationQuickFlipItem(
    string CommodityKey,
    string DisplayName,
    long BuyPrice,
    long MeanPrice,
    long Stock,
    long UnitDiscountCredits,
    double DiscountPercent,
    long EstimatedLoadProfitCredits,
    int SuggestedTons,
    int RecommendedMinDemand)
{
    public string BuyPriceDisplay => $"{BuyPrice.ToString("N0", ShipState.EsCulture)} CR";

    public string MeanPriceDisplay => $"{MeanPrice.ToString("N0", ShipState.EsCulture)} CR";

    public string DiscountDisplay => double.IsFinite(DiscountPercent)
        ? string.Create(CultureInfo.InvariantCulture, $"-{DiscountPercent:0.0}% (-{UnitDiscountCredits:N0} CR)")
        : "—";

    public string ProfitDisplay => $"{EstimatedLoadProfitCredits.ToString("N0", ShipState.EsCulture)} CR";
}

/// <summary>
/// Snapshot of profitable bargain opportunities available at the current docked station market.
/// </summary>
public sealed record StationQuickFlipSnapshot(
    bool HasMarket,
    string StationName,
    int FreeCargoTons,
    int BargainCount,
    long BestPotentialProfitCredits,
    string Summary,
    IReadOnlyList<StationQuickFlipItem> Items)
{
    public static readonly StationQuickFlipSnapshot Empty = new(
        HasMarket: false,
        StationName: "—",
        FreeCargoTons: 0,
        BargainCount: 0,
        BestPotentialProfitCredits: 0,
        Summary: "No docked market bargains detected",
        Items: Array.Empty<StationQuickFlipItem>());
}
