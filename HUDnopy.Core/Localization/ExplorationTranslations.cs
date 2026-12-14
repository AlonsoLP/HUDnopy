// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Localization/ExplorationTranslations.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Localized formatting helpers for FSS/DSS exploration bodies and signals.
// -----------------------------------------------------------------------------

using HUDnopy.Models;
using System.Text.Json.Serialization;

namespace HUDnopy.Localization;

/// <summary>
/// Localized formatting helpers for FSS/DSS exploration bodies and signals.
/// </summary>
internal sealed record ExplorationBodyView(
    [property: JsonIgnore] ExplorationBodyItem Body,
    string Radius, string Gravity, string Temperature, string Materials, string Composition,
    string AtmosphereComposition, string Orbital, string Interest, string Discovery, string Mapping, string Estimate);

internal static class ExplorationTranslations
{
    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Catalog = DictionaryTranslationCatalog.Load("exploration");

    public static IReadOnlyDictionary<string, string> ForLanguage(string language) =>
        DictionaryTranslationCatalog.GetOrFallback(Catalog, language);

    public static ExplorationBodyView Present(ExplorationBodyItem body, string language)
    {
        var text = ForLanguage(language);
        var culture = LanguageCatalog.GetCulture(language);
        string Number(double value, string format) => double.IsFinite(value) ? value.ToString(format, culture) : "---";
        string List(IEnumerable<string> values, string empty = "—")
        {
            string value = string.Join(" · ", values.Where(item => item.Length > 0));
            return value.Length == 0 ? empty : value;
        }
        string CompositionPart(string key, double? value) =>
            value is double v && double.IsFinite(v) ? $"{text[key]}: {Number(v * 100, "0.#")}%" : "";
        string DetailsPart(string key, double? value, string suffix = "") =>
            value is double v && double.IsFinite(v) ? $"{text[key]}: {Number(v, "N0")}{suffix}" : "";
        string MaterialList(IEnumerable<ExplorationMaterialItem>? values)
        {
            if (values is null) return "---";
            string result = string.Join(", ", values
                .Where(static item => item is not null && !string.IsNullOrWhiteSpace(item.Name) && double.IsFinite(item.Percent))
                .Select(item => $"{item.Name} {Number(item.Percent, "0.##")}%"));
            return result.Length == 0 ? "---" : result;
        }

        string starType = body.StarType ?? "";
        string planetClass = body.PlanetClass ?? "";
        var reasons = new List<string>();
        if (starType.Equals("N", StringComparison.OrdinalIgnoreCase)) reasons.Add(text["neutron"]);
        else if (starType.Equals("H", StringComparison.OrdinalIgnoreCase) ||
                 starType.Equals("SupermassiveBlackHole", StringComparison.OrdinalIgnoreCase)) reasons.Add(text["blackHole"]);
        else if (starType.StartsWith("D", StringComparison.OrdinalIgnoreCase)) reasons.Add(text["whiteDwarf"]);
        else if (starType.Equals("W", StringComparison.OrdinalIgnoreCase) ||
                 starType.Equals("WN", StringComparison.OrdinalIgnoreCase) ||
                 starType.Equals("WNC", StringComparison.OrdinalIgnoreCase) ||
                 starType.Equals("WC", StringComparison.OrdinalIgnoreCase) ||
                 starType.Equals("WO", StringComparison.OrdinalIgnoreCase)) reasons.Add(text["wolfRayet"]);
        if (planetClass.Contains("Earth-like", StringComparison.OrdinalIgnoreCase) ||
            planetClass.Contains("Earthlike", StringComparison.OrdinalIgnoreCase)) reasons.Add(text["earthLike"]);
        else if (planetClass.Contains("Water world", StringComparison.OrdinalIgnoreCase)) reasons.Add(text["waterWorld"]);
        else if (planetClass.Contains("Ammonia world", StringComparison.OrdinalIgnoreCase)) reasons.Add(text["ammoniaWorld"]);
        if (!string.IsNullOrWhiteSpace(body.TerraformState) && !body.TerraformState.Equals("Not terraformable", StringComparison.OrdinalIgnoreCase))
            reasons.Add(body.TerraformState);
        if (body.HasCompletedMapping) reasons.Add(text["dssComplete"]);
        if (body.BiologicalSignalCount > 0) reasons.Add(string.Format(culture, text["bioSignals"], body.BiologicalSignalCount));
        if (body.IsVirginBioLandable) reasons.Add(text["firstFootfallBonus"]);
        if (!string.IsNullOrWhiteSpace(body.PredictedExobiology)) reasons.Add(body.PredictedExobiology);
        if (body.GeologicalSignalCount > 0) reasons.Add(string.Format(culture, text["geoSignals"], body.GeologicalSignalCount));
        if (body.Anomalies is { Count: > 0 })
        {
            foreach (string anomaly in body.Anomalies)
            {
                if (!string.IsNullOrWhiteSpace(anomaly))
                    reasons.Add(anomaly);
            }
        }

        string compStr = body.Composition is { } comp
            ? List(new[] { CompositionPart("ice", comp.Ice), CompositionPart("rock", comp.Rock), CompositionPart("metal", comp.Metal) })
            : "—";

        return new ExplorationBodyView(
            body,
            body.RadiusMeters is double r && double.IsFinite(r) ? $"{Number(r / 1000, "N0")} km" : "---",
            body.SurfaceGravity is double g && double.IsFinite(g) ? $"{Number(g, "0.##")} m/s²" : "---",
            body.SurfaceTemperatureKelvin is double t && double.IsFinite(t) ? $"{Number(t, "N0")} K" : "---",
            MaterialList(body.Materials),
            compStr,
            MaterialList(body.AtmosphereComposition),
            List(new[]
            {
                DetailsPart("age", body.AgeMillionsOfYears, " Ma"), DetailsPart("rotation", body.RotationPeriodSeconds, " s"),
                DetailsPart("orbit", body.OrbitalPeriodSeconds, " s"), DetailsPart("arrivalDistance", body.DistanceFromArrivalLs, " LS"),
                DetailsPart("semiMajorAxis", body.SemiMajorAxisMeters, " m"),
                body.Eccentricity is double ecc && double.IsFinite(ecc) ? $"{text["eccentricity"]}: {Number(ecc, "0.###")}" : "",
                body.OrbitalInclination is double inc && double.IsFinite(inc) ? $"{text["inclination"]}: {Number(inc, "0.##")}°" : "",
                body.AxialTilt is double tilt && double.IsFinite(tilt) ? $"{text["axialTilt"]}: {Number(tilt * (180.0 / Math.PI), "0.#")}°" : "",
                body.SurfacePressure is double pres && double.IsFinite(pres) ? $"{text["pressure"]}: {(pres < 10 ? Number(pres, "0.##") : Number(pres, "N0"))} Pa" : "",
                !string.IsNullOrWhiteSpace(body.Volcanism) ? $"{text["volcanism"]}: {body.Volcanism}" : "",
                body.TidalLock.HasValue ? $"{text["tidalLock"]}: {text[body.TidalLock.Value ? "yes" : "no"]}" : ""
            }),
            string.Join(" · ", reasons),
            text[body.WasDiscovered == true ? "discovered" : body.WasDiscovered == false ? "firstDiscovery" : "unknown"],
            text[body.WasMapped == true ? "mapped" : body.WasMapped == false ? "unmapped" : "unknown"],
            body.EstimatedCredits.HasValue ? $"{body.EstimatedCredits.Value.ToString("N0", culture)} CR" : text["noEstimate"]);
    }
}
