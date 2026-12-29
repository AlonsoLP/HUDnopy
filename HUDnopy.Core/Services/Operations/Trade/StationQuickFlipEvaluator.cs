// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Operations/Trade/StationQuickFlipEvaluator.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Pure evaluator flagging commodities sold well below galactic
//              MeanPrice when docked, paired with anti-bulk-tax Ardent lookup.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Identifies station commodities priced far below galactic <c>MeanPrice</c> to fill empty return legs.
/// </summary>
public static class StationQuickFlipEvaluator
{
    public const double MinDiscountPercent = 15.0;
    public const long MinUnitDiscountCredits = 2_000;
    public const int MaxReturnedItems = 12;

    public static StationQuickFlipSnapshot Evaluate(ShipState? state, string? language = null, bool hideSensitiveLocation = false)
    {
        if (state?.Market?.Items is not { Count: > 0 } marketItems)
            return StationQuickFlipSnapshot.Empty;

        string lang = !string.IsNullOrWhiteSpace(language) ? language : "en-GB";
        var ops = OperationsTranslations.ForLanguage(lang);

        int capacity = ShipAutonomyService.EstimateCargoCapacityTons(state);
        int freeCargo = Math.Max(0, capacity - Math.Max(0, state.CargoUsed));
        string stationName = hideSensitiveLocation
            ? StreamerPrivacyService.RedactedTag
            : (!string.IsNullOrWhiteSpace(state.Market.StationName)
                ? state.Market.StationName
                : (!string.IsNullOrWhiteSpace(state.StationName) ? state.StationName : "—"));

        var bargains = new List<StationQuickFlipItem>();
        foreach (var item in marketItems)
        {
            if (item is null || item.BuyPrice <= 0 || item.MeanPrice <= 0 || item.Stock <= 0)
                continue;
            if (item.BuyPrice >= item.MeanPrice)
                continue;

            long discountCr = item.MeanPrice - item.BuyPrice;
            double discountPct = Math.Round((double)discountCr / item.MeanPrice * 100.0, 1);
            if (discountPct < MinDiscountPercent && discountCr < MinUnitDiscountCredits)
                continue;

            int loadTons = freeCargo > 0
                ? (int)Math.Min(freeCargo, item.Stock)
                : (int)Math.Min(100, item.Stock);
            decimal prod = (decimal)discountCr * loadTons;
            long loadProfit = prod >= long.MaxValue ? long.MaxValue : (long)prod;
            int minDemand = (int)Math.Clamp((long)loadTons * 4, 1, int.MaxValue);
            string commName = item.Name ?? "";
            string dispName = item.DisplayName ?? "";

            bargains.Add(new StationQuickFlipItem(
                CommodityKey: string.IsNullOrWhiteSpace(commName) ? dispName : commName,
                DisplayName: string.IsNullOrWhiteSpace(dispName) ? commName : dispName,
                BuyPrice: item.BuyPrice,
                MeanPrice: item.MeanPrice,
                Stock: item.Stock,
                UnitDiscountCredits: discountCr,
                DiscountPercent: discountPct,
                EstimatedLoadProfitCredits: loadProfit,
                SuggestedTons: loadTons,
                RecommendedMinDemand: minDemand));
        }

        bargains.Sort(static (a, b) =>
        {
            int cmp = b.EstimatedLoadProfitCredits.CompareTo(a.EstimatedLoadProfitCredits);
            return cmp != 0 ? cmp : b.DiscountPercent.CompareTo(a.DiscountPercent);
        });
        var ordered = bargains.Count > MaxReturnedItems
            ? bargains.GetRange(0, MaxReturnedItems)
            : bargains;

        long bestProfit = ordered.Count > 0 ? ordered[0].EstimatedLoadProfitCredits : 0;
        string summary;
        if (ordered.Count == 0)
        {
            summary = ops.TryGetValue("quickFlipEmptySummary", out var ef)
                ? ef
                : "No strong below-average bargains in current market.";
        }
        else
        {
            string fmt = ops.TryGetValue("quickFlipSummaryFmt", out var sf)
                ? sf
                : "{0} bargain(s) in {1} · Best est. +{2} CR ({3}t free)";
            summary = string.Format(
                CultureInfo.InvariantCulture,
                fmt,
                ordered.Count,
                stationName,
                bestProfit.ToString("N0", CultureInfo.InvariantCulture),
                freeCargo);
        }

        return new StationQuickFlipSnapshot(
            HasMarket: true,
            StationName: stationName,
            FreeCargoTons: freeCargo,
            BargainCount: ordered.Count,
            BestPotentialProfitCredits: bestProfit,
            Summary: summary,
            Items: ordered);
    }
}
