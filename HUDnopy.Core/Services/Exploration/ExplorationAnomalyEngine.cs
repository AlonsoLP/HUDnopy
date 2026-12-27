// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Exploration/ExplorationAnomalyEngine.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Offline astronomical anomaly detector (high-G, shepherd moons, ring grazing,
//              eccentric/inclined/fast orbits, rare stars, Helium-rich boxels) and HGE predictor.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Single astronomical anomaly or curiosity detected on a scanned body.
/// </summary>
public sealed record BodyAnomalyHit(
    string Code,
    string DisplayText,
    bool IsCritical,
    bool IsHeliumRichBoxel = false);

/// <summary>
/// High Grade Emissions (HGE) G5 material candidate prediction derived from jump arrival telemetry.
/// </summary>
public sealed record HgeCandidateResult(
    string MaterialName,
    string SystemState,
    string Allegiance,
    string SummaryText);

/// <summary>
/// Evaluates scanned bodies and system jumps against configurable Elite Observatory-style rules
/// with zero LLM tokens and zero external network calls.
/// </summary>
public static class ExplorationAnomalyEngine
{
    private const double GravityMs2PerG = 9.80665;
    private const double HeliumRichBoxelThresholdPercent = 29.0;

    /// <summary>
    /// Lightweight value-type snapshot of astronomical anomaly settings extracted without allocating <see cref="AppConfig"/>.
    /// </summary>
    public readonly record struct AnomalyDetectionOptions(
        bool EnableAnomalyPredictor = true,
        double HighGravityThresholdG = 3.0,
        double EccentricityThreshold = 0.85,
        bool EnableShepherdMoons = true,
        bool EnableRingGrazing = true,
        bool EnableHeliumRichBoxel = true)
    {
        public static AnomalyDetectionOptions Default => new(
            EnableAnomalyPredictor: true,
            HighGravityThresholdG: 3.0,
            EccentricityThreshold: 0.85,
            EnableShepherdMoons: true,
            EnableRingGrazing: true,
            EnableHeliumRichBoxel: true);

        public static AnomalyDetectionOptions FromConfig(AppConfig? cfg) =>
            cfg is null
                ? Default
                : new AnomalyDetectionOptions(
                    cfg.EnableAnomalyPredictor,
                    cfg.AnomalyHighGravityThresholdG,
                    cfg.AnomalyEccentricityThreshold,
                    cfg.AnomalyEnableShepherdMoons,
                    cfg.AnomalyEnableRingGrazing,
                    cfg.AnomalyEnableHeliumRichBoxel);
    }

    /// <summary>
    /// Evaluates a body against all active astronomical anomaly rules.
    /// </summary>
    public static List<BodyAnomalyHit> EvaluateBodyAnomalies(
        ExplorationBodyItem body,
        IReadOnlyList<ExplorationBodyItem>? systemBodies = null,
        AppConfig? cfg = null,
        string language = "en-GB") =>
        EvaluateBodyAnomalies(body, systemBodies, AnomalyDetectionOptions.FromConfig(cfg), language);

    /// <summary>
    /// Evaluates a body against all active astronomical anomaly rules using a zero-allocation options snapshot.
    /// </summary>
    public static List<BodyAnomalyHit> EvaluateBodyAnomalies(
        ExplorationBodyItem body,
        IReadOnlyList<ExplorationBodyItem>? systemBodies,
        AnomalyDetectionOptions options,
        string language = "en-GB")
    {
        var hits = new List<BodyAnomalyHit>();
        if (body is null)
            return hits;

        bool enabled = options.EnableAnomalyPredictor;
        double highGThreshold = double.IsFinite(options.HighGravityThresholdG)
            ? Math.Clamp(options.HighGravityThresholdG, 1.5, 10.0)
            : 3.0;
        double eccThreshold = double.IsFinite(options.EccentricityThreshold)
            ? Math.Clamp(options.EccentricityThreshold, 0.50, 0.99)
            : 0.85;
        bool checkShepherd = options.EnableShepherdMoons;
        bool checkGrazing = options.EnableRingGrazing;
        bool checkHelium = options.EnableHeliumRichBoxel;

        var culture = ResolveCulture(language);
        bool isEs = IsSpanish(language);

        // 1. High gravity on landable bodies
        if (body.Landable == true && body.SurfaceGravity is double gravMs2 && double.IsFinite(gravMs2))
        {
            double g = gravMs2 / GravityMs2PerG;
            if (enabled && g >= highGThreshold)
            {
                hits.Add(new BodyAnomalyHit(
                    "extreme-gravity",
                    isEs
                        ? $"Gravedad extrema ({g.ToString("0.00", culture)} G)"
                        : $"Extreme Gravity ({g.ToString("0.00", culture)} G)",
                    IsCritical: true));
            }
            else if (g >= 2.0)
            {
                hits.Add(new BodyAnomalyHit(
                    "high-gravity",
                    isEs
                        ? $"Alta gravedad ({g.ToString("0.0", culture)} G)"
                        : $"High Gravity ({g.ToString("0.0", culture)} G)",
                    IsCritical: false));
            }
        }

        // 2. Eccentric orbit
        if (body.Eccentricity is double ecc && double.IsFinite(ecc) && ecc >= eccThreshold)
        {
            hits.Add(new BodyAnomalyHit(
                "high-eccentricity",
                isEs
                    ? $"Órbita excéntrica ({ecc.ToString("0.00", culture)})"
                    : $"Eccentric Orbit ({ecc.ToString("0.00", culture)})",
                IsCritical: enabled && ecc >= 0.90));
        }

        // 3. Giant ring system (exclude stellar asteroid belts stored in Rings)
        if (body.Rings is { Count: > 0 })
        {
            foreach (var r in body.Rings)
            {
                if (JournalEventHelpers.IsPlanetaryRing(r) && r!.OuterRadiusMeters is double orad && double.IsFinite(orad) && orad >= 500_000_000)
                {
                    hits.Add(new BodyAnomalyHit(
                        "giant-ring",
                        isEs ? "Anillo gigante" : "Giant Ring",
                        IsCritical: false));
                    break;
                }
            }
        }

        // 4. Ultra-fast orbital period (<= 8 hours)
        if (body.OrbitalPeriodSeconds is double orbSec && double.IsFinite(orbSec) && orbSec > 0 && orbSec <= 28_800)
        {
            double hours = orbSec / 3600.0;
            hits.Add(new BodyAnomalyHit(
                "fast-orbit",
                isEs
                    ? $"Órbita ultrarrápida ({hours.ToString("0.0", culture)} h)"
                    : $"Ultra-Fast Orbit ({hours.ToString("0.0", culture)} h)",
                IsCritical: enabled && hours <= 2.0));
        }

        // 5. Landable terraformable
        if (body.Landable == true &&
            !string.IsNullOrWhiteSpace(body.TerraformState) &&
            !body.TerraformState.Equals("Not terraformable", StringComparison.OrdinalIgnoreCase))
        {
            hits.Add(new BodyAnomalyHit(
                "landable-terraformable",
                isEs ? "Terraformable aterrizable" : "Landable Terraformable",
                IsCritical: false));
        }

        // 6. Very close to host star
        if (!string.IsNullOrWhiteSpace(body.PlanetClass) &&
            body.DistanceFromArrivalLs is double ls &&
            double.IsFinite(ls) && ls > 0 && ls <= 15)
        {
            hits.Add(new BodyAnomalyHit(
                "close-star-orbit",
                isEs ? "Órbita muy cercana a estrella" : "Close Stellar Orbit",
                IsCritical: false));
        }

        // 7. Extreme orbital inclination / axial tilt
        if (enabled && body.OrbitalInclination is double inc && double.IsFinite(inc) && Math.Abs(inc) >= 60.0)
        {
            hits.Add(new BodyAnomalyHit(
                "extreme-inclination",
                isEs
                    ? $"Inclinación extrema ({inc.ToString("0", culture)}°)"
                    : $"High Inclination ({inc.ToString("0", culture)}°)",
                IsCritical: false));
        }

        // 8. Shepherd moon / ring grazing / close-parent periapsis against parent body
        if (enabled && (checkShepherd || checkGrazing) && systemBodies is { Count: > 0 } &&
            body.SemiMajorAxisMeters is double sma && double.IsFinite(sma) && sma > 0)
        {
            ExplorationBodyItem? parent = ResolveDirectParentBody(body, systemBodies);
            if (parent is not null)
            {
                double safeEcc = body.Eccentricity is double eVal && double.IsFinite(eVal)
                    ? Math.Clamp(eVal, 0.0, 0.99)
                    : 0.0;
                double periapsis = sma * (1.0 - safeEcc);
                bool hasRealRings = false;
                double maxOuter = 0;
                if (parent.Rings is { Count: > 0 })
                {
                    foreach (var r in parent.Rings)
                    {
                        if (!JournalEventHelpers.IsPlanetaryRing(r))
                            continue;
                        hasRealRings = true;
                        if (r!.OuterRadiusMeters is double orad && double.IsFinite(orad) && orad > maxOuter)
                            maxOuter = orad;
                    }
                }
                double incDeg = body.OrbitalInclination is double incVal && double.IsFinite(incVal) ? incVal : 0.0;
                double absInc = Math.Abs(incDeg);
                if (hasRealRings)
                {
                    bool matchedShepherd = false;
                    if (checkShepherd && (absInc <= 10.0 || absInc >= 170.0))
                    {
                        bool insideOrShepherd = false;
                        foreach (var r in parent.Rings!)
                        {
                            if (JournalEventHelpers.IsPlanetaryRing(r) &&
                                r!.InnerRadiusMeters is double ir && double.IsFinite(ir) && ir >= 0 &&
                                r.OuterRadiusMeters is double orad && double.IsFinite(orad) && orad > 0 &&
                                orad > ir && sma / 0.88 >= ir && sma / 1.15 <= orad)
                            {
                                insideOrShepherd = true;
                                break;
                            }
                        }
                        if (insideOrShepherd)
                        {
                            matchedShepherd = true;
                            hits.Add(new BodyAnomalyHit(
                                "shepherd-moon",
                                isEs ? "Luna pastora dentro/junto a anillo" : "Shepherd Moon Inside Ring",
                                IsCritical: true));
                        }
                    }

                    if (!matchedShepherd && checkGrazing)
                    {
                        if (maxOuter > 0 && double.IsFinite(periapsis) && periapsis / 1.30 <= maxOuter && (absInc <= 5.0 || absInc >= 175.0))
                        {
                            hits.Add(new BodyAnomalyHit(
                                "ring-grazing",
                                isEs ? "Órbita rasante al anillo" : "Ring-Grazing Orbit",
                                IsCritical: true));
                        }
                    }
                }
                else if (checkGrazing && parent.RadiusMeters is double pRad && double.IsFinite(pRad) && pRad > 0 &&
                         double.IsFinite(periapsis) && periapsis / 2.5 <= pRad)
                {
                    hits.Add(new BodyAnomalyHit(
                        "close-parent-orbit",
                        isEs ? "Órbita rasante al padre" : "Close Parent Orbit",
                        IsCritical: true));
                }
            }
        }

        // 9. Helium-rich gas giant / boxel indicator (Stellar Forge boxel property ~ >= 29% He)
        if (enabled && checkHelium &&
            (body.PlanetClass?.Contains("gas giant", StringComparison.OrdinalIgnoreCase) ?? false) &&
            body.AtmosphereComposition is { Count: > 0 })
        {
            double hePct = 0.0;
            foreach (var a in body.AtmosphereComposition)
            {
                if (a is not null &&
                    (string.Equals(a.Name, "Helium", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(a.Name, "Helio", StringComparison.OrdinalIgnoreCase)))
                {
                    hePct = a.Percent;
                    break;
                }
            }
            if (double.IsFinite(hePct) && hePct >= HeliumRichBoxelThresholdPercent)
            {
                hits.Add(new BodyAnomalyHit(
                    "helium-rich-boxel",
                    isEs
                        ? $"Boxel rico en Helio ({hePct.ToString("0.0", culture)}% He)"
                        : $"Helium-Rich Boxel ({hePct.ToString("0.0", culture)}% He)",
                    IsCritical: true,
                    IsHeliumRichBoxel: true));
            }
        }

        // 10. Rare stellar types
        if (enabled && !string.IsNullOrWhiteSpace(body.StarType) && IsRareStarType(body.StarType))
        {
            hits.Add(new BodyAnomalyHit(
                "rare-star",
                isEs ? $"Estrella rara ({body.StarType})" : $"Rare Star ({body.StarType})",
                IsCritical: false));
        }

        return hits;
    }

    /// <summary>
    /// Predicts G5 High Grade Emissions (HGE) signal material yields for populated systems on jump arrival.
    /// </summary>
    public static HgeCandidateResult? EvaluateHgeCandidate(
        string? allegiance,
        string? systemState,
        long population,
        string language = "en-GB")
    {
        if (population < 1_000_000)
            return null;

        string all = (allegiance ?? "").Trim();
        string st = (systemState ?? "").Trim();
        bool isEs = IsSpanish(language);

        string? mat = null;
        if (st.Contains("Outbreak", StringComparison.OrdinalIgnoreCase))
            mat = "Pharmaceutical Isolators";
        else if (st.Contains("War", StringComparison.OrdinalIgnoreCase))
            mat = "Military Grade Alloys / Military Supercapacitors";
        else if (st.Contains("Civil Unrest", StringComparison.OrdinalIgnoreCase) ||
                 st.Contains("CivilUnrest", StringComparison.OrdinalIgnoreCase))
            mat = "Improvised Components";
        else if (st.Contains("Boom", StringComparison.OrdinalIgnoreCase) ||
                 st.Contains("Expansion", StringComparison.OrdinalIgnoreCase) ||
                 st.Contains("Investment", StringComparison.OrdinalIgnoreCase))
            mat = "Proto Heat Radiators / Proto Radiolic Alloys";
        else if (all.Contains("Empire", StringComparison.OrdinalIgnoreCase))
            mat = "Imperial Shielding";
        else if (all.Contains("Federation", StringComparison.OrdinalIgnoreCase))
            mat = "Core Dynamics Composites / Proprietary Composites";

        if (string.IsNullOrEmpty(mat))
            return null;

        string stateLabel = string.IsNullOrEmpty(st) ? "None" : st;
        string context = string.IsNullOrEmpty(all) ? stateLabel : $"{all} · {stateLabel}";
        string summary = isEs
            ? $"HGE probable ({context}): {mat}"
            : $"Likely HGE ({context}): {mat}";
        return new HgeCandidateResult(mat, stateLabel, all, summary);
    }

    private static ExplorationBodyItem? ResolveDirectParentBody(
        ExplorationBodyItem body,
        IReadOnlyList<ExplorationBodyItem> systemBodies)
    {
        // Only fall back to ParentPlanetBodyId when DirectParentBodyId is unset; a Null barycentre ID
        // must not redirect binary moons to a grandparent planet and trigger false ring alerts.
        if (body.DirectParentBodyId is int directId)
        {
            foreach (var b in systemBodies)
            {
                if (b is not null && b.BodyId == directId && !ReferenceEquals(b, body))
                    return b;
            }
            return null;
        }
        if (body.ParentPlanetBodyId is int planetId)
        {
            foreach (var b in systemBodies)
            {
                if (b is not null && b.BodyId == planetId && !ReferenceEquals(b, body))
                    return b;
            }
        }
        return null;
    }

    private static bool IsRareStarType(string starType)
    {
        string s = starType.Trim();
        return s.StartsWith("W", StringComparison.OrdinalIgnoreCase) ||
               s.StartsWith("C", StringComparison.OrdinalIgnoreCase) ||
               s.Equals("AeBe", StringComparison.OrdinalIgnoreCase) ||
               s.Equals("H", StringComparison.OrdinalIgnoreCase) ||
               s.Equals("SupermassiveBlackHole", StringComparison.OrdinalIgnoreCase) ||
               s.Equals("N", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSpanish(string? language) =>
        !string.IsNullOrWhiteSpace(language) &&
        language.StartsWith("es", StringComparison.OrdinalIgnoreCase);

    private static CultureInfo ResolveCulture(string? language) =>
        LanguageCatalog.GetCulture(language);
}
