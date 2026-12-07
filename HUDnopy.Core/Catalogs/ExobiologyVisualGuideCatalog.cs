// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/ExobiologyVisualGuideCatalog.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Offline vector morphology silhouettes, preferred biome/terrain keys,
//              and field scanning tips for all 15 Odyssey exobiology genera.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace HUDnopy.Services;

/// <summary>
/// Offline field-guide entry describing an Odyssey exobiology genus silhouette,
/// preferred terrain, scanning distance, and field recognition tip.
/// </summary>
public sealed record ExobiologyGuideEntry(
    string GenusKey,
    string DisplayName,
    int MinDistanceMeters,
    string TerrainKey,
    string SearchTipKey,
    string SvgPathData,
    string ReferenceUrl);

/// <summary>
/// Offline catalog of vector field-guide cards for all 15 Odyssey exobiology genera.
/// Uses original GPL-3.0 SVG silhouettes (zero copyrighted third-party images or default network calls).
/// </summary>
public static class ExobiologyVisualGuideCatalog
{
    public static IReadOnlyList<ExobiologyGuideEntry> All { get; } = new[]
    {
        new ExobiologyGuideEntry(
            "Aleoida", "Aleoida", 150,
            "exoTerrainPlains", "exoTipAleoida",
            "M32 54 V34 M32 42 C24 38 19 30 16 20 C22 24 27 30 32 34 M32 40 C40 36 45 28 48 18 C42 22 37 28 32 34 M26 54 H38",
            "https://canonn.science/codex/aleoida/"),
        new ExobiologyGuideEntry(
            "Bacterium", "Bacterium", 500,
            "exoTerrainFlat", "exoTipBacterium",
            "M18 46 Q32 38 46 46 Q52 50 44 54 Q30 58 18 52 Q12 49 18 46 Z M25 47 A4 2 0 1 0 33 47 M36 50 A5 2 0 1 0 44 50",
            "https://canonn.science/codex/bacterium/"),
        new ExobiologyGuideEntry(
            "Cactoida", "Cactoida", 300,
            "exoTerrainRocky", "exoTipCactoida",
            "M32 56 V20 M28 56 H36 M32 38 L22 30 V20 M32 34 L42 26 V16 M27 24 H37",
            "https://canonn.science/codex/cactoida/"),
        new ExobiologyGuideEntry(
            "Clypeus", "Clypeus", 150,
            "exoTerrainSlopes", "exoTipClypeus",
            "M32 54 V26 M20 26 Q32 14 44 26 Q32 30 20 26 Z M26 54 H38 M26 36 C21 34 18 30 18 26 M38 36 C43 34 46 30 46 26",
            "https://canonn.science/codex/clypeus/"),
        new ExobiologyGuideEntry(
            "Concha", "Concha", 150,
            "exoTerrainCanyons", "exoTipConcha",
            "M20 52 C14 40 18 20 32 16 C46 20 50 40 44 52 Z M26 50 C24 38 27 26 32 22 C37 26 40 38 38 50",
            "https://canonn.science/codex/concha/"),
        new ExobiologyGuideEntry(
            "Electricae", "Electricae", 1000,
            "exoTerrainIcy", "exoTipElectricae",
            "M32 54 L26 36 L34 32 L24 14 M32 54 L38 38 L44 20 M24 54 H40 M22 26 L16 20 M42 26 L48 18",
            "https://canonn.science/codex/electricae/"),
        new ExobiologyGuideEntry(
            "Fonticulua", "Fonticulua", 500,
            "exoTerrainIcyCraters", "exoTipFonticulua",
            "M26 54 V34 L18 18 H46 L38 34 V54 M22 24 C26 28 38 28 42 24 M20 54 H44",
            "https://canonn.science/codex/fonticulua/"),
        new ExobiologyGuideEntry(
            "Frutexa", "Frutexa", 150,
            "exoTerrainMountains", "exoTipFrutexa",
            "M32 54 V32 M32 42 L20 28 M32 38 L44 24 M26 22 L32 32 L38 20 M24 54 H40",
            "https://canonn.science/codex/frutexa/"),
        new ExobiologyGuideEntry(
            "Fumerola", "Fumerola", 100,
            "exoTerrainVents", "exoTipFumerola",
            "M18 54 L24 36 H40 L46 54 Z M28 34 Q24 24 30 16 M36 34 Q40 24 34 14 M32 36 V20",
            "https://canonn.science/codex/fumerola/"),
        new ExobiologyGuideEntry(
            "Fungoida", "Fungoida", 300,
            "exoTerrainMountains", "exoTipFungoida",
            "M32 54 V34 M18 34 C18 20 46 20 46 34 Z M22 34 H42 M26 54 H38 M26 26 H28 M36 28 H38",
            "https://canonn.science/codex/fungoida/"),
        new ExobiologyGuideEntry(
            "Osseus", "Osseus", 800,
            "exoTerrainRocky", "exoTipOsseus",
            "M32 54 V16 M22 44 Q32 36 42 44 M20 30 Q32 22 44 30 M24 18 Q32 12 40 18 M26 54 H38",
            "https://canonn.science/codex/osseus/"),
        new ExobiologyGuideEntry(
            "Recepta", "Recepta", 150,
            "exoTerrainFlat", "exoTipRecepta",
            "M28 54 V30 C22 28 18 20 24 14 C30 14 32 22 32 30 M36 54 V30 C42 28 46 20 40 14 C34 14 32 22 32 30 M22 54 H42",
            "https://canonn.science/codex/recepta/"),
        new ExobiologyGuideEntry(
            "Stratum", "Stratum", 500,
            "exoTerrainFlatHmc", "exoTipStratum",
            "M16 52 H48 V44 H16 Z M20 42 H44 V34 H20 Z M26 32 H38 V26 H26 Z M30 24 H34",
            "https://canonn.science/codex/stratum/"),
        new ExobiologyGuideEntry(
            "Tubus", "Tubus", 800,
            "exoTerrainPlains", "exoTipTubus",
            "M20 54 V24 A4 2 0 0 1 28 24 V54 M29 54 V16 A3 2 0 0 1 35 16 V54 M36 54 V28 A4 2 0 0 1 44 28 V54 M16 54 H48",
            "https://canonn.science/codex/tubus/"),
        new ExobiologyGuideEntry(
            "Tussock", "Tussock", 200,
            "exoTerrainPlains", "exoTipTussock",
            "M32 54 L16 24 M32 54 L23 18 M32 54 V14 M32 54 L41 18 M32 54 L48 24 M20 54 H44",
            "https://canonn.science/codex/tussock/")
    };

    /// <summary>
    /// Matches a full species name (e.g. "Stratum Tectonicas") or genus string to its visual guide card.
    /// </summary>
    public static ExobiologyGuideEntry? Resolve(string? genusOrSpecies)
    {
        if (string.IsNullOrWhiteSpace(genusOrSpecies))
            return null;
        string clean = genusOrSpecies.Trim();
        foreach (var entry in All)
        {
            if (clean.Contains(entry.GenusKey, StringComparison.OrdinalIgnoreCase))
                return entry;
        }
        return null;
    }
}
