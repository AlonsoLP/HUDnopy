// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Operations/Trade/BulkSalesTaxEvaluator.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Detects Elite Dangerous bulk sales tax penalties when aboard cargo
//              exceeds 25% of the docked station's published commodity demand.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Evaluates docked <see cref="ShipState.CargoInventory"/> against <see cref="MarketSnapshot"/> demand
/// to flag commodities subject to Elite Dangerous's >25% demand bulk sales tax penalty.
/// </summary>
public static class BulkSalesTaxEvaluator
{
    public const double WarningDemandThresholdPercent = 25.0;
    public const double CriticalDemandThresholdPercent = 50.0;

    /// <summary>
    /// Evaluates active docked cargo against current station market demand.
    /// Returns <see cref="BulkSalesTaxSnapshot.Empty"/> when undocked or when cargo/market data is unavailable.
    /// </summary>
    public static BulkSalesTaxSnapshot Evaluate(ShipState? state, bool hideSensitiveLocation = false)
    {
        if (state is null ||
            !state.Docked ||
            state.CargoInventory is not { Count: > 0 } ||
            state.Market?.Items is not { Count: > 0 })
        {
            return BulkSalesTaxSnapshot.Empty;
        }

        // Skip player Fleet Carrier markets because carrier buy orders use fixed flat pricing without bulk sales tax.
        if (string.Equals(state.DockedStationType, "FleetCarrier", StringComparison.OrdinalIgnoreCase))
            return BulkSalesTaxSnapshot.Empty;

        // Ignore stale Market.json data left over from a previous station.
        string dockedStation = (state.StationName ?? "").Trim();
        string marketStation = (state.Market.StationName ?? "").Trim();
        if (!string.IsNullOrEmpty(dockedStation) &&
            !string.IsNullOrEmpty(marketStation) &&
            !string.Equals(dockedStation, StreamerPrivacyService.RedactedTag, StringComparison.Ordinal) &&
            !string.Equals(marketStation, StreamerPrivacyService.RedactedTag, StringComparison.Ordinal) &&
            !string.Equals(dockedStation, marketStation, StringComparison.OrdinalIgnoreCase))
        {
            return BulkSalesTaxSnapshot.Empty;
        }

        var marketByKey = new Dictionary<string, MarketCommodityItem>(state.Market.Items.Count * 2, StringComparer.OrdinalIgnoreCase);
        foreach (var item in state.Market.Items)
        {
            if (item is null)
                continue;

            string nameKey = TelemetryStateEngine.NormalizeCommodityKey(item.Name);
            if (!string.IsNullOrEmpty(nameKey))
                marketByKey.TryAdd(nameKey, item);

            string displayKey = TelemetryStateEngine.NormalizeCommodityKey(item.DisplayName);
            if (!string.IsNullOrEmpty(displayKey))
                marketByKey.TryAdd(displayKey, item);
        }

        if (marketByKey.Count == 0)
            return BulkSalesTaxSnapshot.Empty;

        // Aggregate split Cargo.json stacks (regular / stolen / mission) by normalized commodity key.
        var cargoTotals = new Dictionary<string, (MarketCommodityItem Match, string CommodityKey, string DisplayName, int Count)>(StringComparer.OrdinalIgnoreCase);
        foreach (var cargo in state.CargoInventory)
        {
            if (cargo is null || cargo.Count <= 0)
                continue;

            MarketCommodityItem? match = null;
            string cKey = TelemetryStateEngine.NormalizeCommodityKey(cargo.Name);
            string dKey = TelemetryStateEngine.NormalizeCommodityKey(cargo.DisplayName);
            if (!string.IsNullOrEmpty(cKey))
                marketByKey.TryGetValue(cKey, out match);
            if (match is null && !string.IsNullOrEmpty(dKey))
                marketByKey.TryGetValue(dKey, out match);

            if (match is null || match.Demand <= 0 || match.SellPrice <= 0)
                continue;

            string groupKey = TelemetryStateEngine.NormalizeCommodityKey(match.Name);
            if (string.IsNullOrEmpty(groupKey))
                groupKey = !string.IsNullOrEmpty(cKey) ? cKey : dKey;
            if (string.IsNullOrEmpty(groupKey))
                continue;

            string display = !string.IsNullOrWhiteSpace(cargo.DisplayName)
                ? cargo.DisplayName
                : (!string.IsNullOrWhiteSpace(match.DisplayName) ? match.DisplayName : cargo.Name);
            string commKey = !string.IsNullOrWhiteSpace(cargo.Name) ? cargo.Name : match.Name;

            if (cargoTotals.TryGetValue(groupKey, out var existing))
            {
                long summed = (long)existing.Count + cargo.Count;
                cargoTotals[groupKey] = (existing.Match, existing.CommodityKey, existing.DisplayName, (int)Math.Min(int.MaxValue, summed));
            }
            else
            {
                cargoTotals[groupKey] = (match, commKey, display, cargo.Count);
            }
        }

        var affected = new List<BulkSalesTaxItem>();
        bool hasCritical = false;
        foreach (var entry in cargoTotals.Values)
        {
            double demandPct = (entry.Count / (double)entry.Match.Demand) * 100.0;
            if (!double.IsFinite(demandPct) || demandPct <= WarningDemandThresholdPercent)
                continue;

            bool isCritical = demandPct >= CriticalDemandThresholdPercent;
            if (isCritical)
                hasCritical = true;
            string severity = isCritical ? "critical" : "warning";
            int recommendedMinDemand = (int)Math.Min(int.MaxValue, (long)entry.Count * 4);

            affected.Add(new BulkSalesTaxItem(
                CommodityKey: entry.CommodityKey,
                DisplayName: entry.DisplayName,
                CargoCount: entry.Count,
                StationDemand: entry.Match.Demand,
                DemandPercent: Math.Round(demandPct, 1),
                StationSellPrice: entry.Match.SellPrice,
                MeanPrice: entry.Match.MeanPrice,
                Severity: severity,
                RecommendedMinDemand: recommendedMinDemand));
        }

        if (affected.Count == 0)
            return BulkSalesTaxSnapshot.Empty;

        affected.Sort(static (a, b) => b.DemandPercent.CompareTo(a.DemandPercent));
        var top = affected[0];
        string station = hideSensitiveLocation
            ? StreamerPrivacyService.RedactedTag
            : (!string.IsNullOrWhiteSpace(state.StationName)
                ? state.StationName
                : (!string.IsNullOrWhiteSpace(state.Market.StationName) ? state.Market.StationName : "Station"));
        string summary = string.Create(
            CultureInfo.InvariantCulture,
            $"{affected.Count} item(s) hit Bulk Sales Tax (>25% demand) at {station}: top {top.DisplayName} ({top.CargoCount}t / {top.StationDemand} demand = {top.DemandPercent:0.0}%). Target >= {top.RecommendedMinDemand:N0}t demand.");

        return new BulkSalesTaxSnapshot(
            HasWarnings: true,
            HasCritical: hasCritical,
            StationName: station,
            AffectedCount: affected.Count,
            Items: affected.AsReadOnly(),
            Summary: summary);
    }
}
