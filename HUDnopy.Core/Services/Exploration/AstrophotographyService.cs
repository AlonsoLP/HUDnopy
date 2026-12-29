// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Exploration/AstrophotographyService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Computes Keplerian orbital phase alignments, imminent sibling
//              eclipses/transits, and ringed-planet astrophotography vistas.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Evaluates scanned bodies in the current system for eclipses, close sibling approaches,
/// and scenic landable moons near ringed planets using Keplerian mean-anomaly propagation.
/// </summary>
public static class AstrophotographyService
{
    private const int LookaheadMinutes = 60;
    private const double EclipseMaxInclinationDiffDeg = 6.0;
    private const double EclipseActiveSepDeg = 12.0;
    private const double EclipseImminentCrossingDeg = 6.0;
    private const double CloseApproachMaxInclinationDiffDeg = 25.0;
    private const int MaxOpportunities = 12;

    private sealed record CachedAstroEntry(
        IReadOnlyList<ExplorationBodyItem> BodiesRef,
        int BodyCount,
        string Language,
        bool HideLocation,
        long UtcBucket30s,
        AstrophotographySnapshot Snapshot);

    private static CachedAstroEntry? _cachedSnapshot;

    public static AstrophotographySnapshot Evaluate(
        ShipState? state,
        DateTimeOffset? utcNowOverride = null,
        string? language = null,
        bool hideLocation = false)
    {
        string lang = string.IsNullOrWhiteSpace(language) ? "en-GB" : language;
        if (state is null || state.ExplorationBodies is null || state.ExplorationBodies.Count == 0)
        {
            var navEmpty = FlightTranslations.ForLanguage(lang);
            return new AstrophotographySnapshot(
                0,
                false,
                navEmpty.TryGetValue("astrophotoEmpty", out var emptyMsg) ? emptyMsg : "No orbital alignments or ringed vistas detected yet.",
                Array.Empty<AstrophotographyOpportunity>());
        }

        var now = (utcNowOverride ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var bodies = state.ExplorationBodies;
        long bucket30s = now.ToUnixTimeSeconds() / 30;
        if (!utcNowOverride.HasValue)
        {
            var cached = Volatile.Read(ref _cachedSnapshot);
            if (cached is not null &&
                ReferenceEquals(cached.BodiesRef, bodies) &&
                cached.BodyCount == bodies.Count &&
                cached.HideLocation == hideLocation &&
                cached.UtcBucket30s == bucket30s &&
                string.Equals(cached.Language, lang, StringComparison.OrdinalIgnoreCase))
            {
                return cached.Snapshot;
            }
        }

        var nav = FlightTranslations.ForLanguage(lang);
        var byBodyId = new Dictionary<int, ExplorationBodyItem>(bodies.Count);
        foreach (var b in bodies)
        {
            if (b is not null && b.BodyId.HasValue)
                byBodyId[b.BodyId.Value] = b;
        }

        var opportunities = new List<AstrophotographyOpportunity>();
        var emittedSiblingPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var emittedRingVistas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Detector A: Sibling moon alignments, eclipses, and close orbital approaches
        var parentGroups = bodies
            .Where(static b => b is not null &&
                               b.DirectParentBodyId.HasValue &&
                               b.SemiMajorAxisMeters is double sma && double.IsFinite(sma) && sma > 0 &&
                               b.OrbitalPeriodSeconds is double orb && double.IsFinite(orb) && orb > 60 &&
                               b.MeanAnomalyDegrees is double ma && double.IsFinite(ma))
            .GroupBy(static b => b.DirectParentBodyId!.Value);

        foreach (var group in parentGroups)
        {
            var members = group.OrderBy(static m => m.SemiMajorAxisMeters!.Value).ToList();
            if (members.Count < 2)
                continue;
            for (int i = 0; i < members.Count; i++)
            {
                for (int j = i + 1; j < members.Count; j++)
                {
                    var a = members[i];
                    var b = members[j];
                    string pairKey = $"{a.BodyName}|{b.BodyName}";
                    if (emittedSiblingPairs.Contains(pairKey))
                        continue;
                    if (!TryComputeOrbitalLongitudeDeg(a, now, out double lonA) ||
                        !TryComputeOrbitalLongitudeDeg(b, now, out double lonB))
                    {
                        continue;
                    }

                    double currentSep = AngularDiffDeg(lonA, lonB);
                    double incA = a.OrbitalInclination is double ia && double.IsFinite(ia) ? ia : 0.0;
                    double incB = b.OrbitalInclination is double ib && double.IsFinite(ib) ? ib : 0.0;
                    double incDiff = Math.Abs(incA - incB);

                    if (incDiff <= EclipseMaxInclinationDiffDeg)
                    {
                        int? etaMin = null;
                        double evalSep = currentSep;
                        if (currentSep <= EclipseActiveSepDeg)
                        {
                            etaMin = 0;
                        }
                        else
                        {
                            // O(1) synodic angular-rate pre-check: skip 60-minute Kepler loop if pair cannot possibly close within EclipseImminentCrossingDeg
                            double rateA = 360.0 / a.OrbitalPeriodSeconds!.Value;
                            double rateB = 360.0 / b.OrbitalPeriodSeconds!.Value;
                            double maxClosingDeg = Math.Abs(rateA - rateB) * (LookaheadMinutes * 60.0);
                            double eccMaxA = a.Eccentricity is double ea && double.IsFinite(ea) ? Math.Clamp(ea, 0.0, 0.95) : 0.0;
                            double eccMaxB = b.Eccentricity is double eb && double.IsFinite(eb) ? Math.Clamp(eb, 0.0, 0.95) : 0.0;
                            // Allow generous periapsis angular-velocity factor for eccentric orbits
                            double effFactor = 1.0 + (2.5 * Math.Max(eccMaxA, eccMaxB));
                            bool canConverge = (currentSep - EclipseImminentCrossingDeg) <= (maxClosingDeg * effFactor);
                            if (canConverge)
                            {
                                double bestSep = currentSep;
                                int bestMin = -1;
                                TimeSpan maxDelta = DateTimeOffset.MaxValue - now;
                                for (int m = 1; m <= LookaheadMinutes; m++)
                                {
                                    var delta = TimeSpan.FromMinutes(m);
                                    if (delta > maxDelta)
                                        break;
                                    var future = now + delta;
                                    if (TryComputeOrbitalLongitudeDeg(a, future, out double fLonA) &&
                                        TryComputeOrbitalLongitudeDeg(b, future, out double fLonB))
                                    {
                                        double fSep = AngularDiffDeg(fLonA, fLonB);
                                        if (fSep < bestSep)
                                        {
                                            bestSep = fSep;
                                            bestMin = m;
                                        }
                                    }
                                }
                                if (bestMin > 0 && bestSep <= EclipseImminentCrossingDeg)
                                {
                                    etaMin = bestMin;
                                    evalSep = bestSep;
                                }
                            }
                        }

                        if (etaMin.HasValue && double.IsFinite(evalSep))
                        {
                            emittedSiblingPairs.Add(pairKey);
                            int score = ComputeEclipseScore(evalSep, incDiff, a.Landable == true || b.Landable == true);
                            string badge = nav.TryGetValue("astrophotoKindEclipse", out var eLbl) ? eLbl : "Eclipse";
                            string etaText = etaMin.Value == 0 ? "NOW" : $"{etaMin.Value}m";
                            string primaryDisp = hideLocation ? StreamerPrivacyService.RedactedTag : a.BodyName;
                            string secondaryDisp = hideLocation ? StreamerPrivacyService.RedactedTag : b.BodyName;
                            string parentLabel = hideLocation
                                ? StreamerPrivacyService.RedactedTag
                                : (byBodyId.TryGetValue(group.Key, out var parent) ? parent.BodyName : "Parent");
                            string desc = etaMin.Value == 0
                                ? string.Create(CultureInfo.InvariantCulture, $"{primaryDisp} & {secondaryDisp} aligned around {parentLabel} ({currentSep:0.0}°)")
                                : $"{primaryDisp} & {secondaryDisp} converge in ~{etaMin.Value}m around {parentLabel}";
                            opportunities.Add(new AstrophotographyOpportunity(
                                "Eclipse",
                                badge,
                                primaryDisp,
                                secondaryDisp,
                                Math.Round(evalSep, 1),
                                string.Create(CultureInfo.InvariantCulture, $"{evalSep:0.0}°"),
                                etaMin,
                                etaText,
                                score,
                                $"{score}/100",
                                desc));
                            continue;
                        }
                    }

                    // Close sibling orbital approach when semi-major axes are close, roughly coplanar, and angular sep <= 20°
                    double smaRatio = Math.Max(a.SemiMajorAxisMeters!.Value, b.SemiMajorAxisMeters!.Value) /
                                      Math.Max(1.0, Math.Min(a.SemiMajorAxisMeters!.Value, b.SemiMajorAxisMeters!.Value));
                    if (!emittedSiblingPairs.Contains(pairKey) &&
                        incDiff <= CloseApproachMaxInclinationDiffDeg &&
                        double.IsFinite(smaRatio) && smaRatio <= 1.5 &&
                        double.IsFinite(currentSep) && currentSep <= 20.0)
                    {
                        emittedSiblingPairs.Add(pairKey);
                        int score = Math.Clamp((int)Math.Round(90.0 - currentSep * 1.5 + (a.Landable == true || b.Landable == true ? 8 : 0)), 50, 96);
                        string badge = nav.TryGetValue("astrophotoKindApproach", out var aLbl) ? aLbl : "Close Approach";
                        string primaryDisp = hideLocation ? StreamerPrivacyService.RedactedTag : a.BodyName;
                        string secondaryDisp = hideLocation ? StreamerPrivacyService.RedactedTag : b.BodyName;
                        opportunities.Add(new AstrophotographyOpportunity(
                            "CloseApproach",
                            badge,
                            primaryDisp,
                            secondaryDisp,
                            Math.Round(currentSep, 1),
                            string.Create(CultureInfo.InvariantCulture, $"{currentSep:0.0}°"),
                            0,
                            "NOW",
                            score,
                            $"{score}/100",
                            string.Create(CultureInfo.InvariantCulture, $"Tight sibling pair ({smaRatio:0.00}× orbit, {currentSep:0.0}° apart)")));
                    }
                }
            }
        }

        // Detector B: Landable moons orbiting ringed parents or very close to giant planets
        foreach (var body in bodies)
        {
            if (body is null || !body.DirectParentBodyId.HasValue || !byBodyId.TryGetValue(body.DirectParentBodyId.Value, out var parent))
                continue;

            bool isLandable = body.Landable == true;
            if (!isLandable)
                continue;

            if (parent.Rings is { Count: > 0 } &&
                body.SemiMajorAxisMeters is double sma &&
                double.IsFinite(sma) &&
                sma > 0)
            {
                bool hasPlanetaryRing = false;
                double outerRing = 0.0;
                foreach (var r in parent.Rings)
                {
                    if (!JournalEventHelpers.IsPlanetaryRing(r))
                        continue;
                    hasPlanetaryRing = true;
                    if (r!.OuterRadiusMeters is double orad && double.IsFinite(orad) && orad > outerRing)
                        outerRing = orad;
                }
                if (hasPlanetaryRing && ((outerRing > 0 && sma / 12.0 <= outerRing) || sma <= 3.0e9))
                {
                    emittedRingVistas.Add(body.BodyName);
                    double rawInc = body.OrbitalInclination is double incVal && double.IsFinite(incVal) ? incVal : 0.0;
                    double absInc = Math.Abs(rawInc);
                    int incBonus = absInc is >= 8.0 and <= 45.0 ? 22 : (absInc >= 3.0 ? 12 : 4);
                    int distBonus = outerRing > 0 && sma / 4.5 <= outerRing ? 14 : 6;
                    int score = Math.Clamp(60 + incBonus + distBonus, 55, 98);
                    string badge = nav.TryGetValue("astrophotoKindRingedVista", out var rLbl) ? rLbl : "Ringed Vista";
                    double fallbackRadius = parent.RadiusMeters is double pr && double.IsFinite(pr) && pr > 1.0 ? pr : 1e7;
                    double orbitRadii = outerRing > 0 ? sma / outerRing : sma / fallbackRadius;
                    if (!double.IsFinite(orbitRadii))
                        continue;
                    string ratioUnit = outerRing > 0 ? "ring radii" : "planet radii";
                    string primaryDisp = hideLocation ? StreamerPrivacyService.RedactedTag : body.BodyName;
                    string parentDisp = hideLocation ? StreamerPrivacyService.RedactedTag : parent.BodyName;
                    opportunities.Add(new AstrophotographyOpportunity(
                        "RingedVista",
                        badge,
                        primaryDisp,
                        parentDisp,
                        Math.Round(absInc, 1),
                        string.Create(CultureInfo.InvariantCulture, $"{absInc:0.0}° inc"),
                        null,
                        "—",
                        score,
                        $"{score}/100",
                        string.Create(CultureInfo.InvariantCulture, $"Landable moon at {orbitRadii:0.0}× {ratioUnit} of ringed {parentDisp}")));
                }
            }
            if (!emittedRingVistas.Contains(body.BodyName) &&
                     parent.RadiusMeters is double parentRadius &&
                     double.IsFinite(parentRadius) && parentRadius > 1.5e7 &&
                     body.SemiMajorAxisMeters is double closeSma &&
                     double.IsFinite(closeSma) && closeSma > 0 &&
                     closeSma / parentRadius <= 8.0)
            {
                double radii = closeSma / parentRadius;
                int score = Math.Clamp((int)Math.Round(94.0 - radii * 3.5), 55, 92);
                string badge = nav.TryGetValue("astrophotoKindApproach", out var aLbl) ? aLbl : "Close Approach";
                string primaryDisp = hideLocation ? StreamerPrivacyService.RedactedTag : body.BodyName;
                string parentDisp = hideLocation ? StreamerPrivacyService.RedactedTag : parent.BodyName;
                opportunities.Add(new AstrophotographyOpportunity(
                    "CloseApproach",
                    badge,
                    primaryDisp,
                    parentDisp,
                    Math.Round(radii, 1),
                    string.Create(CultureInfo.InvariantCulture, $"{radii:0.0}R"),
                    null,
                    "—",
                    score,
                    $"{score}/100",
                    string.Create(CultureInfo.InvariantCulture, $"Close horizon giant vista ({radii:0.0}× parent radii of {parentDisp})")));
            }
        }

        var sorted = opportunities
            .OrderBy(static o => o.Kind switch
            {
                "Eclipse" => 0,
                "RingedVista" => 1,
                _ => 2
            })
            .ThenBy(static o => o.EstimatedEtaMinutes ?? int.MaxValue)
            .ThenByDescending(static o => o.LightingScore)
            .Take(MaxOpportunities)
            .ToList();

        bool hasImminentEclipse = sorted.Any(static o => o.Kind == "Eclipse");
        if (sorted.Count == 0)
        {
            var emptyResult = new AstrophotographySnapshot(
                0,
                false,
                nav.TryGetValue("astrophotoEmpty", out var emptyMsg) ? emptyMsg : "No orbital alignments or ringed vistas detected yet.",
                sorted);
            if (!utcNowOverride.HasValue)
                Volatile.Write(ref _cachedSnapshot, new CachedAstroEntry(bodies, bodies.Count, lang, hideLocation, bucket30s, emptyResult));
            return emptyResult;
        }

        string fmt = nav.TryGetValue("astrophotoSummaryFmt", out var summaryTpl)
            ? summaryTpl
            : "{0} photo opportunity(ies){1}";
        string eclipseSuffix = hasImminentEclipse
            ? (nav.TryGetValue("astrophotoEclipseActiveTag", out var ecTag) ? $" · {ecTag}" : " · Eclipse/Transit active")
            : "";
        string summary = string.Format(CultureInfo.InvariantCulture, fmt, sorted.Count, eclipseSuffix);

        var result = new AstrophotographySnapshot(sorted.Count, hasImminentEclipse, summary, sorted);
        if (!utcNowOverride.HasValue)
            Volatile.Write(ref _cachedSnapshot, new CachedAstroEntry(bodies, bodies.Count, lang, hideLocation, bucket30s, result));
        return result;
    }

    internal static bool TryComputeOrbitalLongitudeDeg(ExplorationBodyItem body, DateTimeOffset utcNow, out double longitudeDeg)
    {
        longitudeDeg = 0;
        if (body.MeanAnomalyDegrees is not double maDeg || !double.IsFinite(maDeg) ||
            body.OrbitalPeriodSeconds is not double periodSec || !double.IsFinite(periodSec) || periodSec <= 60)
        {
            return false;
        }

        double dtSeconds = (utcNow - (body.ScanTimestampUtc ?? utcNow)).TotalSeconds;
        double meanAnomalyDeg = Normalize360(maDeg + 360.0 * (dtSeconds / periodSec));
        double mRad = meanAnomalyDeg * Math.PI / 180.0;
        double rawEcc = body.Eccentricity is double ec && double.IsFinite(ec) ? ec : 0.0;
        double e = Math.Clamp(rawEcc, 0.0, 0.95);
        // Solve Kepler's equation E - e*sin(E) = M via 5 Newton-Raphson iterations (accurate across all e <= 0.95).
        double eccAnom = mRad;
        for (int iter = 0; iter < 5; iter++)
        {
            double f = eccAnom - (e * Math.Sin(eccAnom)) - mRad;
            double fp = 1.0 - (e * Math.Cos(eccAnom));
            if (Math.Abs(fp) > 1e-12)
                eccAnom -= f / fp;
        }
        double trueAnomalyRad = 2.0 * Math.Atan2(
            Math.Sqrt(1.0 + e) * Math.Sin(eccAnom * 0.5),
            Math.Sqrt(1.0 - e) * Math.Cos(eccAnom * 0.5));
        double peri = body.Periapsis is double p && double.IsFinite(p) ? p : 0.0;
        double result = Normalize360(peri + trueAnomalyRad * 180.0 / Math.PI);
        if (!double.IsFinite(result))
            return false;
        longitudeDeg = result;
        return true;
    }

    private static double Normalize360(double deg)
    {
        double wrapped = deg % 360.0;
        if (wrapped < 0)
            wrapped += 360.0;
        return wrapped >= 360.0 ? 0.0 : wrapped;
    }

    private static double AngularDiffDeg(double aDeg, double bDeg)
    {
        double diff = Math.Abs(Normalize360(aDeg) - Normalize360(bDeg));
        return diff > 180.0 ? 360.0 - diff : diff;
    }

    private static int ComputeEclipseScore(double separationDeg, double inclinationDiffDeg, bool hasLandable)
    {
        int sepPts = (int)Math.Round(Math.Max(0.0, 12.0 - separationDeg) * 2.5);
        int incPts = (int)Math.Round(Math.Max(0.0, 6.0 - inclinationDiffDeg) * 2.5);
        int landPts = hasLandable ? 8 : 0;
        return Math.Clamp(60 + sepPts + incPts + landPts, 65, 100);
    }
}
