// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Operations/PassengerAdvisorService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Analyzes installed Passenger Cabins from ShipModules and groups active
//              passenger/tourism missions by destination, expiry, and Secretive/Wanted risk.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Cross-references installed passenger cabins (Loadout) with active passenger/tourism missions
/// to report seat capacity, group destination beacons, and flag Secretive/Wanted passengers.
/// </summary>
public static partial class PassengerAdvisorService
{
    [GeneratedRegex(@"_size(\d+)_class(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CabinSizeClassRegex();

    public static PassengerMissionAdvisorSnapshot Evaluate(ShipState? state, DateTimeOffset? utcNowOverride = null, bool hideSensitiveLocation = false, string? language = null)
    {
        if (state is null)
            return PassengerMissionAdvisorSnapshot.Empty;
        var ops = OperationsTranslations.ForLanguage(string.IsNullOrWhiteSpace(language) ? "en-GB" : language);
        string localMultiBeacon = ops["paxLocalMultiBeacon"];
        string touristStation = ops["paxTouristBeaconStation"];

        var cabins = ParseInstalledCabins(state.ShipModules);
        int totalSeats = 0;
        foreach (var c in cabins)
            totalSeats += c.Capacity;
        var manifest = state.PassengerManifest ?? (IReadOnlyList<PassengerItem>)Array.Empty<PassengerItem>();

        if (cabins.Count == 0 && manifest.Count == 0)
            return PassengerMissionAdvisorSnapshot.Empty;

        DateTimeOffset nowUtc = utcNowOverride ?? DateTimeOffset.UtcNow;
        int occupiedSeats = 0;
        bool anyWanted = false;
        bool anySecretive = false;
        int urgentCount = 0;

        var bySystem = new Dictionary<string, List<PassengerItem>>(StringComparer.OrdinalIgnoreCase);
        foreach (var pax in manifest)
        {
            if (pax is null)
                continue;
            occupiedSeats += Math.Max(0, pax.Count ?? 0);
            anyWanted |= pax.Wanted;
            anySecretive |= pax.IsSecretive;
            if (pax.Expiry.HasValue && (pax.Expiry.Value.ToUniversalTime() - nowUtc) <= TimeSpan.FromHours(2))
                urgentCount++;

            string sys = string.IsNullOrWhiteSpace(pax.DestinationSystem)
                ? localMultiBeacon
                : pax.DestinationSystem.Trim();
            if (!bySystem.TryGetValue(sys, out var list))
                bySystem[sys] = list = new List<PassengerItem>();
            list.Add(pax);
        }
        int freeSeats = Math.Max(0, totalSeats - occupiedSeats);

        double[]? starPos = state.StarPos is { Length: 3 } sp &&
            double.IsFinite(sp[0]) && double.IsFinite(sp[1]) && double.IsFinite(sp[2])
            ? sp
            : null;
        Dictionary<string, RouteWaypoint>? routeCoords = null;
        if (starPos is not null && state.NavRoute.Count > 0)
        {
            routeCoords = new Dictionary<string, RouteWaypoint>(StringComparer.OrdinalIgnoreCase);
            foreach (var wp in state.NavRoute)
            {
                if (wp is not null &&
                    !string.IsNullOrWhiteSpace(wp.StarSystem) &&
                    wp.X is double wx && double.IsFinite(wx) &&
                    wp.Y is double wy && double.IsFinite(wy) &&
                    wp.Z is double wz && double.IsFinite(wz))
                {
                    routeCoords.TryAdd(wp.StarSystem.Trim(), wp);
                }
            }
        }

        var stops = new List<PassengerTourismStop>(bySystem.Count);
        foreach (var kv in bySystem)
        {
            var group = kv.Value;
            int paxCount = 0;
            bool stopWanted = false;
            bool stopSecretive = false;
            bool stopVip = false;
            DateTimeOffset? earliest = null;
            string? station = null;

            foreach (var p in group)
            {
                paxCount += Math.Max(0, p.Count ?? 0);
                stopWanted |= p.Wanted;
                stopSecretive |= p.IsSecretive;
                stopVip |= p.Vip;
                if (p.Expiry.HasValue && (!earliest.HasValue || p.Expiry.Value < earliest.Value))
                    earliest = p.Expiry.Value;
                if (station is null)
                {
                    string? st = p.DestinationStation?.Trim();
                    if (!string.IsNullOrEmpty(st))
                        station = st;
                }
            }
            station ??= touristStation;

            double? distLy = null;
            if (starPos is not null && routeCoords is not null && routeCoords.TryGetValue(kv.Key, out var wp))
            {
                double dx = wp.X!.Value - starPos[0];
                double dy = wp.Y!.Value - starPos[1];
                double dz = wp.Z!.Value - starPos[2];
                double d = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
                if (double.IsFinite(d))
                    distLy = Math.Round(d, 1);
            }

            var riskParts = new List<string>(3);
            if (stopWanted) riskParts.Add(ops["paxTagWanted"]);
            if (stopSecretive) riskParts.Add(ops["paxTagSecretive"]);
            if (stopVip) riskParts.Add("VIP");
            string riskSummary = riskParts.Count > 0 ? string.Join(" · ", riskParts) : ops["paxTagStandard"];

            string displaySystem = hideSensitiveLocation &&
                                   !string.Equals(kv.Key, localMultiBeacon, StringComparison.OrdinalIgnoreCase) &&
                                   !string.Equals(kv.Key, StreamerPrivacyService.RedactedTag, StringComparison.Ordinal)
                ? StreamerPrivacyService.RedactedTag
                : kv.Key;
            string displayStation = hideSensitiveLocation &&
                                    !string.Equals(station, touristStation, StringComparison.OrdinalIgnoreCase) &&
                                    !string.Equals(station, StreamerPrivacyService.RedactedTag, StringComparison.Ordinal)
                ? StreamerPrivacyService.RedactedTag
                : station;

            stops.Add(new PassengerTourismStop(
                DestinationSystem: displaySystem,
                DestinationStation: displayStation,
                MissionCount: group.Count,
                PassengerCount: paxCount,
                HasWanted: stopWanted,
                HasSecretive: stopSecretive,
                HasVip: stopVip,
                EarliestExpiryUtc: earliest,
                TimeRemainingDisplay: FormatRemaining(earliest, nowUtc),
                EstimatedDistanceLy: distLy,
                RiskSummary: riskSummary));
        }

        stops.Sort(static (a, b) =>
        {
            int riskCmp = (b.HasWanted || b.HasSecretive ? 1 : 0).CompareTo(a.HasWanted || a.HasSecretive ? 1 : 0);
            if (riskCmp != 0) return riskCmp;
            DateTimeOffset aExp = a.EarliestExpiryUtc ?? DateTimeOffset.MaxValue;
            DateTimeOffset bExp = b.EarliestExpiryUtc ?? DateTimeOffset.MaxValue;
            int expCmp = aExp.CompareTo(bExp);
            if (expCmp != 0) return expCmp;
            return b.MissionCount.CompareTo(a.MissionCount);
        });

        string riskBanner = anyWanted && anySecretive
            ? ops["paxRiskWantedSecretive"]
            : anyWanted
                ? ops["paxRiskWanted"]
                : anySecretive
                    ? ops["paxRiskSecretive"]
                    : "";

        string urgentSuffix = urgentCount > 0
            ? string.Format(CultureInfo.InvariantCulture, ops["paxUrgentSuffixFmt"], urgentCount)
            : "";
        string summary = cabins.Count > 0
            ? string.Format(CultureInfo.InvariantCulture, ops["paxSummaryWithCabinsFmt"], cabins.Count, occupiedSeats, totalSeats, freeSeats, manifest.Count, stops.Count, urgentSuffix)
            : string.Format(CultureInfo.InvariantCulture, ops["paxSummaryNoCabinsFmt"], manifest.Count, occupiedSeats, stops.Count, urgentSuffix);

        return new PassengerMissionAdvisorSnapshot(
            CabinCount: cabins.Count,
            TotalSeats: totalSeats,
            OccupiedSeats: occupiedSeats,
            FreeSeats: freeSeats,
            ActivePassengerMissions: manifest.Count,
            HasWanted: anyWanted,
            HasSecretive: anySecretive,
            UrgentCount: urgentCount,
            Summary: summary,
            RiskBanner: riskBanner,
            Cabins: cabins.AsReadOnly(),
            GroupedStops: stops.AsReadOnly());
    }

    public static List<PassengerCabinItem> ParseInstalledCabins(IReadOnlyList<ShipModuleItem>? modules)
    {
        var cabins = new List<PassengerCabinItem>();
        if (modules is not { Count: > 0 })
            return cabins;

        foreach (var mod in modules)
        {
            if (mod is null || string.IsNullOrWhiteSpace(mod.Item))
                continue;
            if (!mod.Item.Contains("passengercabin", StringComparison.OrdinalIgnoreCase) &&
                !mod.Item.Contains("passengercompartment", StringComparison.OrdinalIgnoreCase))
                continue;

            int size = 0;
            int cls = 1;
            var match = CabinSizeClassRegex().Match(mod.Item);
            if (match.Success)
            {
                int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out size);
                int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out cls);
            }

            (string classLabel, int capacity) = (size, cls) switch
            {
                (2, 1) => ("Economy", 2),
                (3, 1) => ("Economy", 4),
                (4, 1) => ("Economy", 8),
                (5, 1) => ("Economy", 16),
                (6, 1) => ("Economy", 32),

                (3, 2) => ("Business", 3),
                (4, 2) => ("Business", 6),
                (5, 2) => ("Business", 10),
                (6, 2) => ("Business", 16),

                (4, 3) => ("First Class", 3),
                (5, 3) => ("First Class", 6),
                (6, 3) => ("First Class", 12),

                (5, 4) => ("Luxury", 4),
                (6, 4) => ("Luxury", 8),

                (_, 2) => ("Business", Math.Max(2, size)),
                (_, 3) => ("First Class", Math.Max(2, size - 1)),
                (_, 4) => ("Luxury", Math.Max(2, size - 2)),
                _ => ("Economy", Math.Max(2, size * 2))
            };

            string display = !string.IsNullOrWhiteSpace(mod.DisplayName)
                ? mod.DisplayName
                : string.Create(CultureInfo.InvariantCulture, $"{size} {classLabel} Passenger Cabin");

            cabins.Add(new PassengerCabinItem(mod.Slot, display, size, classLabel, capacity));
        }

        return cabins;
    }

    private static string FormatRemaining(DateTimeOffset? expiry, DateTimeOffset nowUtc)
    {
        if (!expiry.HasValue)
            return "—";
        var rem = expiry.Value.ToUniversalTime() - nowUtc;
        if (rem <= TimeSpan.Zero)
            return "Expired";
        if (rem.TotalDays >= 1)
            return string.Create(CultureInfo.InvariantCulture, $"{(int)rem.TotalDays}d {rem.Hours}h");
        if (rem.TotalHours >= 1)
            return string.Create(CultureInfo.InvariantCulture, $"{(int)rem.TotalHours}h {rem.Minutes:D2}m");
        return string.Create(CultureInfo.InvariantCulture, $"{Math.Max(1, (int)Math.Ceiling(rem.TotalMinutes))}m");
    }
}
