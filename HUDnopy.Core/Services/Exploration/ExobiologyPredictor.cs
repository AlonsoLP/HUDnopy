// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Exploration/ExobiologyPredictor.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Heuristic predictor for likely Odyssey exobiology genera from body scan properties.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Heuristic predictor for likely Odyssey exobiology genera from body scan properties.
/// </summary>
internal static class ExobiologyPredictor
{
    private static readonly (string Genus, int DistanceMeters, long BaseCredits)[] GenusCatalog =
    {
        ("Aleoida", 150, 3_385_200),
        ("Bacterium", 500, 1_000_000),
        ("Cactoida", 300, 3_667_600),
        ("Clypeus", 150, 8_418_000),
        ("Concha", 150, 7_774_700),
        ("Electricae", 1000, 6_284_600),
        ("Fonticulua", 500, 1_901_080),
        ("Frutexa", 150, 1_632_500),
        ("Fumerola", 100, 7_528_000),
        ("Fungoida", 300, 2_680_300),
        ("Osseus", 800, 3_156_300),
        ("Recepta", 150, 12_934_900),
        ("Stratum", 500, 1_362_000),
        ("Tubus", 800, 5_727_600),
        ("Tussock", 200, 2_832_500),
        ("Anemone", 100, 1_499_900),
        ("Brain Tree", 100, 1_593_700),
        ("Bark Mound", 100, 1_471_900),
        ("Crystalline", 100, 1_628_800),
        ("Amphora", 100, 3_626_400),
        ("Sinuous Tubers", 100, 1_514_500)
    };

    private static readonly (string Token, int DistanceMeters, long BaseCredits)[] HorizonsTokens =
    {
        ("Clypéus", 150, 8_418_000),
        ("Bactérie", 500, 1_000_000),
        ("Bakterium", 500, 1_000_000),
        ("Bacteria", 500, 1_000_000),
        ("Bactéria", 500, 1_000_000),
        ("Бактерии", 500, 1_000_000),
        ("Bacterial", 500, 1_000_000),
        ("_Sphere_", 100, 1_499_900),
        ("Anémona", 100, 1_499_900),
        ("Anêmona", 100, 1_499_900),
        ("Anémone", 100, 1_499_900),
        ("Анемон", 100, 1_499_900),
        ("_Brancae_", 100, 1_593_700),
        ("Árbol cerebral", 100, 1_593_700),
        ("Árvore cerebral", 100, 1_593_700),
        ("Arbre cérébral", 100, 1_593_700),
        ("Hirnbaum", 100, 1_593_700),
        ("Мозговое дерево", 100, 1_593_700),
        ("_Cone_", 100, 1_471_900),
        ("Montículo de corteza", 100, 1_471_900),
        ("Montículo de casca", 100, 1_471_900),
        ("Monticule d'écorce", 100, 1_471_900),
        ("Rindenhügel", 100, 1_471_900),
        ("Коровой бугор", 100, 1_471_900),
        ("_Ground_Struct_Ice_", 100, 1_628_800),
        ("Cristalin", 100, 1_628_800),
        ("Kristallin", 100, 1_628_800),
        ("Кристалл", 100, 1_628_800),
        ("_Vents_", 100, 3_626_400),
        ("Ánfora", 100, 3_626_400),
        ("Ânfora", 100, 3_626_400),
        ("Amphore", 100, 3_626_400),
        ("Амфора", 100, 3_626_400),
        ("_Tube_", 100, 1_514_500),
        ("Tubérculos", 100, 1_514_500),
        ("Tubercules", 100, 1_514_500),
        ("Knollen", 100, 1_514_500),
        ("Клубни", 100, 1_514_500)
    };

    public static int GetRequiredDistanceMeters(string? genusOrSpecies)
    {
        if (string.IsNullOrWhiteSpace(genusOrSpecies))
            return 500;

        foreach (var entry in GenusCatalog)
        {
            if (genusOrSpecies.Contains(entry.Genus, StringComparison.OrdinalIgnoreCase))
                return entry.DistanceMeters;
        }

        foreach (var entry in HorizonsTokens)
        {
            if (genusOrSpecies.Contains(entry.Token, StringComparison.OrdinalIgnoreCase))
                return entry.DistanceMeters;
        }

        return 500;
    }

    private static readonly FrozenDictionary<string, long> SpeciesCreditValues = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
    {
        ["Fonticulua Fluctus"] = 20_000_000,
        ["Stratum Tectonicas"] = 19_010_800,
        ["Concha Biconcavis"] = 19_010_800,
        ["Fonticulua Segmentatus"] = 19_010_800,
        ["Tussock Stigmasis"] = 19_010_800,
        ["Cactoida Vermis"] = 16_202_800,
        ["Clypeus Speculumi"] = 16_202_800,
        ["Fumerola Extremus"] = 16_202_800,
        ["Recepta Deltahedronix"] = 16_202_800,
        ["Stratum Cucumisis"] = 16_202_800,
        ["Tussock Virgam"] = 14_313_700,
        ["Aleoida Gravis"] = 12_934_900,
        ["Osseus Discus"] = 12_934_900,
        ["Recepta Conditivus"] = 14_313_700,
        ["Recepta Umbrux"] = 12_934_900,
        ["Tubus Cavas"] = 11_873_200,
        ["Frutexa Flammasis"] = 10_326_000,
        ["Bacterium Informem"] = 8_418_000,
        ["Bacterium Volu"] = 7_774_700,
        ["Bacterium Tela"] = 1_949_000,
        ["Clypeus Margaritus"] = 11_873_200,
        ["Clypeus Lacrimam"] = 8_418_000,
        ["Electricae Radialem"] = 6_284_600,
        ["Electricae Pluma"] = 6_284_600,
        ["Fumerola Carbosis"] = 6_284_600,
        ["Fumerola Nitris"] = 7_500_900,
        ["Stratum Laminamus"] = 2_788_300,
        ["Stratum Frigus"] = 2_637_500,
        ["Stratum Araneamus"] = 2_448_900,
        ["Stratum Excutitus"] = 2_448_900,
        ["Stratum Limaxus"] = 1_362_000,
        ["Stratum Paleas"] = 1_362_000
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly (string SpeciesToken, long BaseCredits)[] SpeciesTokenOverrides =
    {
        ("Fluctus", 20_000_000),
        ("Tectonicas", 19_010_800),
        ("Biconcavis", 19_010_800),
        ("Segmentatus", 19_010_800),
        ("Stigmasis", 19_010_800),
        ("Vermis", 16_202_800),
        ("Speculumi", 16_202_800),
        ("Extremus", 16_202_800),
        ("Deltahedronix", 16_202_800),
        ("Cucumisis", 16_202_800),
        ("Virgam", 14_313_700),
        ("Conditivus", 14_313_700),
        ("Gravis", 12_934_900),
        ("Discus", 12_934_900),
        ("Umbrux", 12_934_900),
        ("Cavas", 11_873_200),
        ("Margaritus", 11_873_200),
        ("Flammasis", 10_326_000),
        ("Informem", 8_418_000),
        ("Lacrimam", 8_418_000),
        ("Volu", 7_774_700),
        ("Nitris", 7_500_900),
        ("Radialem", 6_284_600),
        ("Pluma", 6_284_600),
        ("Carbosis", 6_284_600),
        ("Laminamus", 2_788_300),
        ("Frigus", 2_637_500),
        ("Araneamus", 2_448_900),
        ("Excutitus", 2_448_900),
        ("Tela", 1_949_000),
        ("Limaxus", 1_362_000),
        ("Paleas", 1_362_000)
    };

    public static long EstimateSpeciesCredits(string? genusOrSpecies, bool firstFootfall)
    {
        long baseValue = 1_900_000;
        if (!string.IsNullOrWhiteSpace(genusOrSpecies))
        {
            string trimmed = genusOrSpecies.Trim();
            if (SpeciesCreditValues.TryGetValue(trimmed, out long exactVal))
            {
                baseValue = exactVal;
            }
            else
            {
                bool matched = false;
                foreach (var ov in SpeciesTokenOverrides)
                {
                    if (trimmed.Contains(ov.SpeciesToken, StringComparison.OrdinalIgnoreCase))
                    {
                        baseValue = ov.BaseCredits;
                        matched = true;
                        break;
                    }
                }
                if (!matched)
                {
                    foreach (var entry in GenusCatalog)
                    {
                        if (trimmed.Contains(entry.Genus, StringComparison.OrdinalIgnoreCase))
                        {
                            baseValue = entry.BaseCredits;
                            matched = true;
                            break;
                        }
                    }
                }
                if (!matched)
                {
                    foreach (var entry in HorizonsTokens)
                    {
                        if (trimmed.Contains(entry.Token, StringComparison.OrdinalIgnoreCase))
                        {
                            baseValue = entry.BaseCredits;
                            break;
                        }
                    }
                }
            }
        }

        return firstFootfall ? baseValue * 5 : baseValue;
    }

    public static void UpdateBodyInsights(ExplorationBodyItem body) =>
        UpdateBodyInsights(body, systemBodies: null, cfg: null, language: null);

    public static List<BodyAnomalyHit> UpdateBodyInsights(
        ExplorationBodyItem body,
        IReadOnlyList<ExplorationBodyItem>? systemBodies = null,
        AppConfig? cfg = null,
        string? language = null)
    {
        if (body is null)
            return new List<BodyAnomalyHit>();

        var hits = ExplorationAnomalyEngine.EvaluateBodyAnomalies(
            body,
            systemBodies,
            cfg,
            string.IsNullOrWhiteSpace(language) ? "en-GB" : language);
        if (hits.Count == 0)
        {
            body.Anomalies = new List<string>();
        }
        else
        {
            var labels = new List<string>(hits.Count);
            for (int i = 0; i < hits.Count; i++)
                labels.Add(hits[i].DisplayText);
            body.Anomalies = labels;
        }
        UpdateExobiologyPrediction(body);
        return hits;
    }

    private static bool IsStratumTectonicasHabitat(bool isHmc, double? tempOpt, string atmoType, string atmoDesc) =>
        isHmc && tempOpt is >= 165 &&
        (ContainsAnyIgnoreCase(atmoType, atmoDesc, "carbon") ||
         ContainsAnyIgnoreCase(atmoType, atmoDesc, "ammonia") ||
         ContainsAnyIgnoreCase(atmoType, atmoDesc, "sulphur") ||
         ContainsAnyIgnoreCase(atmoType, atmoDesc, "sulfur") ||
         ContainsAnyIgnoreCase(atmoType, atmoDesc, "water") ||
         ContainsAnyIgnoreCase(atmoType, atmoDesc, "oxygen"));

    private static bool IsFonticuluaFluctusHabitat(bool isIcy, double? tempOpt, double? gravG, string atmoType, string atmoDesc) =>
        isIcy && tempOpt is >= 143 and <= 200 &&
        (!gravG.HasValue || gravG.Value <= 0.27) &&
        ContainsAnyIgnoreCase(atmoType, atmoDesc, "oxygen");

    private static bool ContainsAnyIgnoreCase(string a, string b, string token) =>
        a.Contains(token, StringComparison.OrdinalIgnoreCase) ||
        b.Contains(token, StringComparison.OrdinalIgnoreCase);

    private static void UpdateExobiologyPrediction(ExplorationBodyItem body)
    {
        body.PredictedExobiology = "";
        body.EstimatedExobiologyCredits = null;

        if (body.BiologicalSignalCount <= 0 || body.Landable != true)
            return;

        bool firstFootfall = body.WasFootfalled.HasValue
            ? !body.WasFootfalled.Value
            : (body.WasDiscovered == false || body.WasMapped == false);

        string atmoType = body.AtmosphereType ?? "";
        string atmoDesc = body.Atmosphere ?? "";
        string planet = body.PlanetClass ?? "";
        double? tempOpt = body.SurfaceTemperatureKelvin is double tv && double.IsFinite(tv) && tv > 0 ? tv : null;
        double? gravG = body.SurfaceGravity is double gravVal && double.IsFinite(gravVal) && gravVal >= 0 ? gravVal / JournalEventHelpers.StandardGravityMs2 : null;

        bool isHmc = planet.Contains("high metal content", StringComparison.OrdinalIgnoreCase);
        bool isIcy = planet.Contains("icy", StringComparison.OrdinalIgnoreCase) || planet.Contains("rocky ice", StringComparison.OrdinalIgnoreCase);
        bool isRocky = planet.Contains("rocky", StringComparison.OrdinalIgnoreCase) && !planet.Contains("ice", StringComparison.OrdinalIgnoreCase);
        bool hasAtmosphere = (!string.IsNullOrWhiteSpace(atmoType) || !string.IsNullOrWhiteSpace(atmoDesc)) &&
            !ContainsAnyIgnoreCase(atmoType, atmoDesc, "none") &&
            !ContainsAnyIgnoreCase(atmoType, atmoDesc, "no atmosphere");

        if ((body.AnalysedSpecies is { Count: > 0 }) || (body.Genuses is { Count: > 0 }))
        {
            long total = 0;
            var labels = new List<string>();
            var coveredGenera = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var seenSpecies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (body.AnalysedSpecies is not null)
            {
                foreach (string rawSpecies in body.AnalysedSpecies)
                {
                    string species = (rawSpecies ?? "").Trim();
                    if (species.Length == 0 || !seenSpecies.Add(species))
                        continue;
                    total += EstimateSpeciesCredits(species, firstFootfall);
                    labels.Add(species);
                    int spaceIdx = species.IndexOf(' ');
                    coveredGenera.Add(spaceIdx > 0 ? species[..spaceIdx] : species);
                }
            }

            if (body.Genuses is not null)
            {
                foreach (string rawGenus in body.Genuses)
                {
                    if (string.IsNullOrWhiteSpace(rawGenus))
                        continue;
                    string genus = rawGenus.Trim();
                    int spaceIdx = genus.IndexOf(' ');
                    string genusToken = spaceIdx > 0 ? genus[..spaceIdx] : genus;
                    if (coveredGenera.Contains(genusToken))
                        continue;

                    string refined = RefineGenusWithPlanetContext(genus, hasAtmosphere, isHmc, isIcy, isRocky, atmoType, atmoDesc, tempOpt, gravG);
                    total += EstimateSpeciesCredits(refined, firstFootfall);
                    labels.Add(refined);
                    coveredGenera.Add(genusToken);
                }
            }

            if (labels.Count > 0)
            {
                body.EstimatedExobiologyCredits = total;
                body.PredictedExobiology = $"{string.Join(", ", labels)} (~{FormatMillions(total)}{(firstFootfall ? " ×5" : "")})";
                return;
            }
        }

        var predicted = new List<(string Name, long BaseValue)>();
        if (hasAtmosphere)
        {
            if (IsStratumTectonicasHabitat(isHmc, tempOpt, atmoType, atmoDesc))
                predicted.Add(("Stratum Tectonicas", 19_010_800));
            if (IsFonticuluaFluctusHabitat(isIcy, tempOpt, gravG, atmoType, atmoDesc))
                predicted.Add(("Fonticulua Fluctus", 20_000_000));
            if (ContainsAnyIgnoreCase(atmoType, atmoDesc, "water") && tempOpt is >= 190)
                predicted.Add(("Clypeus", 8_418_000));
            if ((ContainsAnyIgnoreCase(atmoType, atmoDesc, "sulphur") || ContainsAnyIgnoreCase(atmoType, atmoDesc, "sulfur") || ContainsAnyIgnoreCase(atmoType, atmoDesc, "carbon")) && tempOpt is >= 190 && gravG.HasValue && gravG.Value < 0.27)
                predicted.Add(("Recepta", 12_934_900));
            if (ContainsAnyIgnoreCase(atmoType, atmoDesc, "argon") && isIcy && tempOpt is > 0 and <= 150)
                predicted.Add(("Electricae", 6_284_600));
            if (!string.IsNullOrWhiteSpace(body.Volcanism) &&
                !body.Volcanism.Equals("None", StringComparison.OrdinalIgnoreCase) &&
                !body.Volcanism.Contains("no volcanism", StringComparison.OrdinalIgnoreCase))
                predicted.Add(("Fumerola", 7_528_000));
            if (isRocky && tempOpt is >= 160 and <= 260)
                predicted.Add(("Tussock", 2_832_500));
            if (isRocky && tempOpt is >= 165 && (ContainsAnyIgnoreCase(atmoType, atmoDesc, "ammonia") || ContainsAnyIgnoreCase(atmoType, atmoDesc, "carbon")))
                predicted.Add(("Aleoida", 3_385_200));
            if (isHmc || isRocky)
                predicted.Add(("Osseus", 3_156_300));
            if (isIcy && (ContainsAnyIgnoreCase(atmoType, atmoDesc, "argon") || ContainsAnyIgnoreCase(atmoType, atmoDesc, "methane") || ContainsAnyIgnoreCase(atmoType, atmoDesc, "nitrogen")))
                predicted.Add(("Fonticulua", 1_901_080));

            predicted.Add(("Bacterium", 1_000_000));
        }
        else
        {
            predicted.Add(("Horizons Bio", 1_500_000));
        }

        predicted.Sort(static (a, b) => b.BaseValue.CompareTo(a.BaseValue));
        int displayCount = Math.Min(predicted.Count, Math.Max(body.BiologicalSignalCount, 3));
        int sumCount = Math.Min(predicted.Count, body.BiologicalSignalCount);
        long estimated = 0;
        if (!hasAtmosphere)
        {
            estimated = (firstFootfall ? 1_500_000L * 5 : 1_500_000L) * Math.Max(1, body.BiologicalSignalCount);
        }
        else
        {
            for (int i = 0; i < sumCount; i++)
                estimated += firstFootfall ? predicted[i].BaseValue * 5 : predicted[i].BaseValue;
        }

        var sbLabels = new System.Text.StringBuilder();
        for (int i = 0; i < displayCount; i++)
        {
            if (i > 0) sbLabels.Append(", ");
            sbLabels.Append(predicted[i].Name);
        }
        body.EstimatedExobiologyCredits = estimated;
        body.PredictedExobiology = $"{sbLabels} (~{FormatMillions(estimated)}{(firstFootfall ? " ×5" : "")})";
    }

    private static string RefineGenusWithPlanetContext(
        string genus,
        bool hasAtmosphere,
        bool isHmc,
        bool isIcy,
        bool isRocky,
        string atmoType,
        string atmoDesc,
        double? tempOpt,
        double? gravG)
    {
        if (!hasAtmosphere)
            return genus;

        if (genus.Equals("Stratum", StringComparison.OrdinalIgnoreCase) &&
            IsStratumTectonicasHabitat(isHmc, tempOpt, atmoType, atmoDesc))
            return "Stratum Tectonicas";

        if (genus.Equals("Fonticulua", StringComparison.OrdinalIgnoreCase) &&
            IsFonticuluaFluctusHabitat(isIcy, tempOpt, gravG, atmoType, atmoDesc))
            return "Fonticulua Fluctus";

        if (genus.Equals("Cactoida", StringComparison.OrdinalIgnoreCase) && ContainsAnyIgnoreCase(atmoType, atmoDesc, "water"))
            return "Cactoida Vermis";

        if (genus.Equals("Tussock", StringComparison.OrdinalIgnoreCase) && ContainsAnyIgnoreCase(atmoType, atmoDesc, "water") && isRocky)
            return "Tussock Virgam";

        return genus;
    }

    private static string FormatMillions(long credits)
    {
        if (credits >= 1_000_000)
            return $"{(credits / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture)} M CR";
        return string.Create(CultureInfo.InvariantCulture, $"{credits:N0} CR");
    }
}
