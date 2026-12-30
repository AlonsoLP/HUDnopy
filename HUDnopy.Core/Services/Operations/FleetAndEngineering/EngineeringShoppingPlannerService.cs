// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Operations/FleetAndEngineering/EngineeringShoppingPlannerService.cs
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
using HUDnopy.Localization;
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
    public static bool IsLargeShip(string? shipType) =>
        !string.IsNullOrWhiteSpace(shipType) &&
        string.Equals(ShipPadSizeCatalog.ResolveShipPadSize(shipType, shipType), "L", StringComparison.Ordinal);

    public static async Task<ShoppingTripPlan> PlanShoppingTripAsync(
        IEnumerable<string> selectedBlueprintIds,
        ShipState state,
        SpanshSystemDataService spansh,
        CancellationToken ct = default,
        string? language = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(spansh);
        var ops = OperationsTranslations.ForLanguage(string.IsNullOrWhiteSpace(language) ? "en-GB" : language);
        var bpIds = (selectedBlueprintIds ?? Array.Empty<string>())
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (bpIds.Count == 0)
        {
            return new ShoppingTripPlan(
                false, ops["shopAddBlueprintFirstMsg"],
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
            ? string.Format(CultureInfo.InvariantCulture, ops["shopOdysseyWarnFmt"], odyRows.Count)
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
            if (!spansh.IsEnabled || !HttpClientHeaderDefaults.IsValidSystemName(state.CurrentSystem))
            {
                spanshSkip = !spansh.IsEnabled
                    ? ops["shopSpanshDisabledSkipMsg"]
                    : ops["shopUnknownSysSkipMsg"];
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

                    if (ok && stations.Count > 0 && stations[0] is { } best)
                    {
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
                candidateStops.Add(("Engineer", eng.SystemName, eng.BaseName, $"{eng.Name} · {bp.DisplayName}", eng.X, eng.Y, eng.Z));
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
                    int sep = extra.IndexOf(" · ", StringComparison.Ordinal);
                    if (sep > 0 && ex.Details.StartsWith(extra[..sep], StringComparison.OrdinalIgnoreCase))
                        extra = extra[(sep + 3)..];
                }
                string mergedRole = string.Equals(ex.Role, stop.Role, StringComparison.OrdinalIgnoreCase)
                    ? ex.Role
                    : $"{ex.Role} + {stop.Role}";
                deduped[existingIdx] = (mergedRole, ex.SystemName, ex.Base, $"{ex.Details}; {extra}", ex.X ?? stop.X, ex.Y ?? stop.Y, ex.Z ?? stop.Z);
            }
            else
            {
                deduped.Add(stop);
            }
        }

        if (deduped.Count == 0)
        {
            string msg = spanshSkip ?? ops["shopNoStopsRequiredMsg"];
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

            string distDisp = legLy > 0 ? $"{legLy.ToString("0.0", CultureInfo.InvariantCulture)} LY" : "—";
            string localizedRole = LocalizeStopRole(s.Role, ops);
            finalStops.Add(new ShoppingTripStop(i + 1, localizedRole, s.SystemName, s.Base, legLy, $"{localizedRole} @ {s.Base} · {s.Details}", s.X, s.Y, s.Z));
            waypoints.Add(new SpanshRouteWaypoint(i + 1, s.SystemName, distDisp, $"{localizedRole} ({s.Base}) · {s.Details}", IsNeutron: false, Completed: false, X: s.X, Y: s.Y, Z: s.Z));
        }

        totalLy = Math.Round(totalLy, 1);
        string summary = string.Format(
            CultureInfo.InvariantCulture,
            ops["shopSummaryFmt"],
            finalStops.Count,
            totalLy.ToString("0.0", CultureInfo.InvariantCulture),
            largePad ? " · Pad L" : "");
        return new ShoppingTripPlan(true, summary, finalStops, waypoints, totalLy, largePad, odysseyWarn, spanshSkip);
    }

    private static string LocalizeStopRole(string canonicalRole, IReadOnlyDictionary<string, string> ops)
    {
        if (string.IsNullOrWhiteSpace(canonicalRole))
            return canonicalRole;
        if (!canonicalRole.Contains(" + ", StringComparison.Ordinal))
            return LocalizeSingleStopRole(canonicalRole, ops);
        return string.Join(" + ", canonicalRole.Split(" + ", StringSplitOptions.RemoveEmptyEntries).Select(r => LocalizeSingleStopRole(r, ops)));
    }

    private static string LocalizeSingleStopRole(string role, IReadOnlyDictionary<string, string> ops) => role switch
    {
        "Material Trader (Raw)" => ops["shopTraderRawLabel"],
        "Material Trader (Manufactured)" => ops["shopTraderMfgLabel"],
        "Material Trader (Encoded)" => ops["shopTraderEncLabel"],
        "Engineer" => ops["shopEngineerLabel"],
        _ => role
    };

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

        // Always route Material Traders before Engineers so missing materials are acquired prior to engineering.
        var traders = stops.Where(static s => s.Role.StartsWith("Material Trader", StringComparison.Ordinal)).ToList();
        var engineers = stops.Where(static s => !s.Role.StartsWith("Material Trader", StringComparison.Ordinal)).ToList();

        var ordered = new List<(string Role, string SystemName, string Base, string Details, double? X, double? Y, double? Z)>(stops.Count);
        double[] cursor = startPos;
        if (traders.Count > 0)
        {
            var tRoute = OptimizeSegmentOrder(cursor, traders);
            ordered.AddRange(tRoute);
            var last = tRoute[^1];
            if (last.X is double lx && double.IsFinite(lx) &&
                last.Y is double ly && double.IsFinite(ly) &&
                last.Z is double lz && double.IsFinite(lz))
            {
                cursor = [lx, ly, lz];
            }
        }
        if (engineers.Count > 0)
            ordered.AddRange(OptimizeSegmentOrder(cursor, engineers));
        return ordered;
    }

    private static List<(string Role, string SystemName, string Base, string Details, double? X, double? Y, double? Z)> OptimizeSegmentOrder(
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
                double d = (c.X is double cx && double.IsFinite(cx) &&
                            c.Y is double cy && double.IsFinite(cy) &&
                            c.Z is double cz && double.IsFinite(cz))
                    ? Distance3D(curX, curY, curZ, cx, cy, cz)
                    : 50_000 + i;
                if (d < bestDist)
                {
                    bestDist = d;
                    bestIdx = i;
                }
            }

            var chosen = remaining[bestIdx];
            remaining.RemoveAt(bestIdx);
            route.Add(chosen);
            if (chosen.X is double nx && double.IsFinite(nx) &&
                chosen.Y is double ny && double.IsFinite(ny) &&
                chosen.Z is double nz && double.IsFinite(nz))
            {
                curX = nx; curY = ny; curZ = nz;
            }
        }

        // 2-opt pass within the precedence segment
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
