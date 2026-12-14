// -----------------------------------------------------------------------------
// Project:     HUDnopy â€” Elite Dangerous Telemetry HUD & Copilot
// File:        Services/Operations/FleetAndEngineering/EngineeringShoppingPlannerService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Multi-hop Engineering Shopping Trip planner pairing EngineeringWishlistService
//              with economy-typed Spansh Material Traders (pad-filtered) and offline Engineers.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Single stop in a multi-hop Engineering Shopping Trip route.
/// </summary>
public sealed record ShoppingTripStop(
    int Index,
    string Role,
    string SystemName,
    string StationOrBase,
    double LegDistanceLy,
    string Details,
    double? X,
    double? Y,
    double? Z);

/// <summary>
/// Complete multi-hop Shopping Trip calculation result ready for Desktop/Web display and route loading.
/// </summary>
public sealed record ShoppingTripPlan(
    bool Success,
    string SummaryText,
    List<ShoppingTripStop> Stops,
    List<SpanshRouteWaypoint> Waypoints,
    double TotalDistanceLy,
    bool LargePadFiltered,
    string? OdysseyWarning,
    string? SpanshSkippedWarning);

/// <summary>
/// Combines missing blueprint ingredients, pad-filtered Material Trader lookups (opt-in Spansh),
/// and offline Engineer coordinates, then optimizes hop order with Nearest-Neighbor + 2-opt TSP.
/// </summary>
public static class EngineeringShoppingPlannerService
{
    private static readonly HashSet<string> LargeShipTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "anaconda", "cutter", "imperial cutter", "corvette", "federal corvette",
        "type9", "type-9", "type-9 heavy", "type10", "type-10", "type-10 defender",
        "belugaliner", "beluga liner", "clipper", "imperial clipper",
        "orca", "type7", "type-7", "type-7 transporter", "panthermkii", "panther clipper"
    };

    public static bool IsLargeShip(string? shipType)
    {
        if (string.IsNullOrWhiteSpace(shipType))
            return false;
        string clean = shipType.Trim();
        return LargeShipTypes.Contains(clean) ||
               clean.Contains("Anaconda", StringComparison.OrdinalIgnoreCase) ||
               clean.Contains("Cutter", StringComparison.OrdinalIgnoreCase) ||
               clean.Contains("Corvette", StringComparison.OrdinalIgnoreCase) ||
               clean.Contains("Type-9", StringComparison.OrdinalIgnoreCase) ||
               clean.Contains("Type-10", StringComparison.OrdinalIgnoreCase) ||
               clean.Contains("Beluga", StringComparison.OrdinalIgnoreCase) ||
               clean.Contains("Clipper", StringComparison.OrdinalIgnoreCase) ||
               clean.Contains("Type-7", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<ShoppingTripPlan> PlanShoppingTripAsync(
        IEnumerable<string> selectedBlueprintIds,
        ShipState state,
        SpanshSystemDataService spansh,
        CancellationToken ct = default)
    {
        var bpIds = (selectedBlueprintIds ?? Array.Empty<string>())
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (bpIds.Count == 0)
        {
            return new ShoppingTripPlan(
                false, "Add at least one blueprint to the wishlist first.",
                [], [], 0, false, null, null);
        }

        var rows = EngineeringWishlistService.Evaluate(bpIds, state);
        var missingRows = rows.Where(static r => r.Missing > 0).ToList();

        var missingByTraderCat = new Dictionary<string, List<WishlistMaterialRow>>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in missingRows)
        {
            if (!missingByTraderCat.TryGetValue(r.TraderCategory, out var bucket))
                missingByTraderCat[r.TraderCategory] = bucket = new List<WishlistMaterialRow>();
            bucket.Add(r);
        }

        string? odysseyWarn = missingByTraderCat.TryGetValue("Odyssey", out var odyRows) && odyRows.Count > 0
            ? $"Odyssey ({odyRows.Count}) cannot use Ship Material Traders â€” use Bartender/surface sites."
            : null;

        bool largePad = IsLargeShip(state.ShipType) || IsLargeShip(state.ShipTypeInternal);
        string? spanshSkip = null;
        var candidateStops = new List<(string Role, string SystemName, string Base, string Details, double? X, double? Y, double? Z)>();
        var neededTraderTypes = new[]
        {
            ("Raw", "material_trader_raw", "Material Trader (Raw)"),
            ("Manufactured", "material_trader_manufactured", "Material Trader (Manufactured)"),
            ("Encoded", "material_trader_encoded", "Material Trader (Encoded)")
        };

        var neededQueries = neededTraderTypes.Where(t => missingByTraderCat.ContainsKey(t.Item1)).ToList();
        if (neededQueries.Count > 0)
        {
            if (!spansh.IsEnabled || string.IsNullOrWhiteSpace(state.CurrentSystem) || state.CurrentSystem == "---")
            {
                spanshSkip = !spansh.IsEnabled
                    ? "Spansh is disabled â€” skipped Material Trader station lookups (engineers routed offline)."
                    : "Current system unknown â€” skipped Spansh station lookup.";
            }
            else
            {
                foreach (var (cat, svcKey, label) in neededQueries)
                {
                    ct.ThrowIfCancellationRequested();
                    var (ok, stations, _) = await spansh.SearchNearestServicesAsync(
                        svcKey,
                        state.CurrentSystem,
                        state.StarPos,
                        ct,
                        forceRefresh: false,
                        requireLargePad: largePad).ConfigureAwait(false);

                    // Fallback without strict economy if none returned for that economy filter
                    if ((!ok || stations.Count == 0))
                    {
                        (ok, stations, _) = await spansh.SearchNearestServicesAsync(
                            "material_trader",
                            state.CurrentSystem,
                            state.StarPos,
                            ct,
                            forceRefresh: false,
                            requireLargePad: largePad).ConfigureAwait(false);
                    }

                    if (ok && stations.Count > 0)
                    {
                        var best = stations[0];
                        var items = string.Join(", ", missingByTraderCat[cat].Take(4).Select(static m => $"{m.MaterialName} (-{m.Missing})"));
                        candidateStops.Add((label, best.SystemName, $"{best.StationName} [{best.LandingPad}]", items, best.X, best.Y, best.Z));
                    }
                }
            }
        }

        // Add Engineer stops cleanly from offline Bubble catalog (preserve distinct blueprints per shared engineer)
        var seenEngineerBlueprints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in bpIds)
        {
            var bp = EngineeringWishlistService.Catalog.FirstOrDefault(b => string.Equals(b.Id, id, StringComparison.OrdinalIgnoreCase));
            if (bp is null || string.IsNullOrWhiteSpace(bp.EngineerId) || !seenEngineerBlueprints.Add($"{bp.EngineerId}|{bp.Id}"))
                continue;
            var eng = EngineeringWishlistService.EngineerLocations.FirstOrDefault(e => string.Equals(e.Id, bp.EngineerId, StringComparison.OrdinalIgnoreCase));
            if (eng is not null)
                candidateStops.Add(("Engineer", eng.SystemName, eng.BaseName, $"{eng.Name} Â· {bp.DisplayName}", eng.X, eng.Y, eng.Z));
        }

        // Deduplicate stops visiting the exact same system+base
        var deduped = new List<(string Role, string SystemName, string Base, string Details, double? X, double? Y, double? Z)>();
        foreach (var stop in candidateStops)
        {
            int existingIdx = deduped.FindIndex(d =>
                string.Equals(d.SystemName, stop.SystemName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(d.Base, stop.Base, StringComparison.OrdinalIgnoreCase));
            if (existingIdx >= 0)
            {
                var ex = deduped[existingIdx];
                string extra = stop.Details;
                if (string.Equals(stop.Role, "Engineer", StringComparison.Ordinal) &&
                    string.Equals(ex.Role, "Engineer", StringComparison.Ordinal))
                {
                    int sep = extra.IndexOf(" Â· ", StringComparison.Ordinal);
                    if (sep > 0 && ex.Details.StartsWith(extra[..sep], StringComparison.OrdinalIgnoreCase))
                        extra = extra[(sep + 3)..];
                }
                deduped[existingIdx] = (ex.Role, ex.SystemName, ex.Base, $"{ex.Details}; {extra}", ex.X ?? stop.X, ex.Y ?? stop.Y, ex.Z ?? stop.Z);
            }
            else
            {
                deduped.Add(stop);
            }
        }

        if (deduped.Count == 0)
        {
            string msg = spanshSkip ?? "No trader or engineer stops required for the current wishlist.";
            return new ShoppingTripPlan(false, msg, [], [], 0, largePad, odysseyWarn, spanshSkip);
        }

        bool hasCur = HasFiniteStarPos(state.StarPos);
        double[] startPos = hasCur ? state.StarPos! : [0.0, 0.0, 0.0];
        var ordered = OptimizeStopOrder(startPos, deduped);

        var finalStops = new List<ShoppingTripStop>(ordered.Count);
        var waypoints = new List<SpanshRouteWaypoint>(ordered.Count);
        double totalLy = 0;
        double curX = startPos[0], curY = startPos[1], curZ = startPos[2];

        for (int i = 0; i < ordered.Count; i++)
        {
            var s = ordered[i];
            double legLy = 0;
            if (hasCur &&
                s.X is double sx && double.IsFinite(sx) &&
                s.Y is double sy && double.IsFinite(sy) &&
                s.Z is double sz && double.IsFinite(sz))
            {
                legLy = Math.Round(Distance3D(curX, curY, curZ, sx, sy, sz), 1);
                totalLy += legLy;
                curX = sx; curY = sy; curZ = sz;
            }
            else if (s.X is double sx2 && double.IsFinite(sx2) &&
                     s.Y is double sy2 && double.IsFinite(sy2) &&
                     s.Z is double sz2 && double.IsFinite(sz2))
            {
                curX = sx2; curY = sy2; curZ = sz2;
                hasCur = true;
            }

            string distDisp = legLy > 0 ? $"{legLy.ToString("0.0", CultureInfo.InvariantCulture)} AL" : "â€”";
            finalStops.Add(new ShoppingTripStop(i + 1, s.Role, s.SystemName, s.Base, legLy, $"{s.Role} @ {s.Base} Â· {s.Details}", s.X, s.Y, s.Z));
            waypoints.Add(new SpanshRouteWaypoint(i + 1, s.SystemName, distDisp, $"{s.Role} ({s.Base}) Â· {s.Details}", IsNeutron: false, Completed: false, X: s.X, Y: s.Y, Z: s.Z));
        }

        totalLy = Math.Round(totalLy, 1);
        string summary = $"{finalStops.Count} stops Â· ~{totalLy.ToString("0.0", CultureInfo.InvariantCulture)} AL{(largePad ? " Â· Pad L" : "")}";
        return new ShoppingTripPlan(true, summary, finalStops, waypoints, totalLy, largePad, odysseyWarn, spanshSkip);
    }

    /// <summary>
    /// Nearest-Neighbor construction followed by 2-opt refinement in 3D Euclidean coordinates.
    /// Traders precede Engineers when no coordinates exist so missing mats are picked up first.
    /// </summary>
    internal static List<(string Role, string SystemName, string Base, string Details, double? X, double? Y, double? Z)> OptimizeStopOrder(
        double[] startPos,
        List<(string Role, string SystemName, string Base, string Details, double? X, double? Y, double? Z)> stops)
    {
        if (stops.Count <= 1)
            return new List<(string, string, string, string, double?, double?, double?)>(stops);

        var remaining = new List<(string Role, string SystemName, string Base, string Details, double? X, double? Y, double? Z)>(stops);
        var route = new List<(string Role, string SystemName, string Base, string Details, double? X, double? Y, double? Z)>(stops.Count);

        double curX = startPos[0], curY = startPos[1], curZ = startPos[2];
        while (remaining.Count > 0)
        {
            int bestIdx = 0;
            double bestDist = double.MaxValue;
            for (int i = 0; i < remaining.Count; i++)
            {
                var c = remaining[i];
                double d = (c.X is double cx && c.Y is double cy && c.Z is double cz)
                    ? Distance3D(curX, curY, curZ, cx, cy, cz)
                    : 50_000 + i;
                // Slight preference for Traders before Engineers at similar distances
                if (c.Role.StartsWith("Material Trader", StringComparison.Ordinal))
                    d *= 0.85;
                if (d < bestDist)
                {
                    bestDist = d;
                    bestIdx = i;
                }
            }

            var chosen = remaining[bestIdx];
            remaining.RemoveAt(bestIdx);
            route.Add(chosen);
            if (chosen.X is double nx && chosen.Y is double ny && chosen.Z is double nz)
            {
                curX = nx; curY = ny; curZ = nz;
            }
        }

        // 2-opt pass on stops with known 3D coordinates (including first leg from startPos via i = -1)
        bool improved = true;
        int guard = 0;
        while (improved && guard++ < 32)
        {
            improved = false;
            for (int i = -1; i < route.Count - 2; i++)
            {
                for (int j = i + 2; j < route.Count; j++)
                {
                    double before = SegmentLength(startPos, route, i) + SegmentLength(startPos, route, j);
                    ReverseRange(route, i + 1, j);
                    double after = SegmentLength(startPos, route, i) + SegmentLength(startPos, route, j);
                    if (after + 0.05 < before)
                        improved = true;
                    else
                        ReverseRange(route, i + 1, j);
                }
            }
        }

        return route;
    }

    private static double SegmentLength(
        double[] startPos,
        List<(string Role, string SystemName, string Base, string Details, double? X, double? Y, double? Z)> route,
        int edgeAfterIndex)
    {
        if (edgeAfterIndex + 1 >= route.Count)
            return 0;
        var a = edgeAfterIndex < 0 ? (X: (double?)startPos[0], Y: (double?)startPos[1], Z: (double?)startPos[2]) : (route[edgeAfterIndex].X, route[edgeAfterIndex].Y, route[edgeAfterIndex].Z);
        var b = route[edgeAfterIndex + 1];
        if (a.X is double ax && double.IsFinite(ax) &&
            a.Y is double ay && double.IsFinite(ay) &&
            a.Z is double az && double.IsFinite(az) &&
            b.X is double bx && double.IsFinite(bx) &&
            b.Y is double by && double.IsFinite(by) &&
            b.Z is double bz && double.IsFinite(bz))
        {
            return Distance3D(ax, ay, az, bx, by, bz);
        }
        return 10_000;
    }

    private static bool HasFiniteStarPos(double[]? pos) =>
        pos is { Length: >= 3 } &&
        double.IsFinite(pos[0]) &&
        double.IsFinite(pos[1]) &&
        double.IsFinite(pos[2]);

    private static void ReverseRange<T>(List<T> list, int left, int right)
    {
        while (left < right)
        {
            (list[left], list[right]) = (list[right], list[left]);
            left++;
            right--;
        }
    }

    private static double Distance3D(double x1, double y1, double z1, double x2, double y2, double z2)
    {
        double dx = x2 - x1, dy = y2 - y1, dz = z2 - z1;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }
}
