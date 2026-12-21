// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Catalogs/GalacticCodexCatalog.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Official catalog of the 42 Elite Dangerous Galactic Regions
//              and curated Codex phenomenon/biology/geology milestones.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Canonical catalog of all 42 Elite Dangerous Galactic Regions and baseline Codex discovery targets.
/// </summary>
public static class GalacticCodexCatalog
{
    public static readonly string[] All42Regions =
    [
        "Galactic Centre",
        "Empyrean Straits",
        "Ryker's Hope",
        "Odin's Hold",
        "Norma Arm",
        "Arcadian Stream",
        "Izanami",
        "Inner Orion-Perseus Conflux",
        "Inner Scutum-Centaurus Arm",
        "Norma Expanse",
        "Trojan Belt",
        "The Veils",
        "Newton's Vault",
        "The Conduit",
        "Outer Orion-Perseus Conflux",
        "Orion-Cygnus Arm",
        "Temple",
        "Inner Orion Spur",
        "Hawking's Gap",
        "Dryman's Point",
        "Sagittarius-Carina Arm",
        "Mare Somnia",
        "Acheron",
        "Formorian Frontier",
        "Hieronymus Delta",
        "Outer Scutum-Centaurus Arm",
        "Outer Arm",
        "Aquila's Halo",
        "Errant Marches",
        "Perseus Arm",
        "Formidine Rift",
        "Vulcan Gate",
        "Elysian Shore",
        "Sanguineous Rim",
        "Outer Orion Spur",
        "Achilles's Altar",
        "Xibalba",
        "Lyra's Song",
        "Tenebrae",
        "The Abyss",
        "Kepler's Crest",
        "The Void"
    ];

    public sealed record CodexTargetBucket(string Key, string Label, string[] Keywords);

    public static readonly CodexTargetBucket[] CoreChecklist =
    [
        new("lagrange", "Lagrange Cloud", ["lagrange", "proto-lagrange"]),
        new("nsp", "Notable Stellar Phenomena", ["metallic", "crystal", "lattice", "gourd", "mollusc", "pod", "anomaly", "peduncle", "phenomena"]),
        new("bio", "Organic / Exobiology", ["stratum", "tussock", "bacterium", "aleoida", "cactoida", "clypeus", "concha", "electricae", "fonticulua", "frutexa", "fumerola", "fungoida", "osseus", "recepta", "tubus", "bark mound", "anemone", "brain tree", "organic", "biological"]),
        new("geo", "Geological Site", ["fumarole", "geyser", "lava spout", "gas vent", "silicate", "crystalline shard"]),
        new("xeno", "Xenobiology / Ruins", ["thargoid", "guardian", "barnacle", "obelisk", "beacon"])
    ];

    public static string NormalizeRegionName(string? rawRegion)
    {
        if (string.IsNullOrWhiteSpace(rawRegion))
            return "Inner Orion Spur";

        string trimmed = rawRegion.Trim();
        foreach (string r in All42Regions)
        {
            if (string.Equals(r, trimmed, StringComparison.OrdinalIgnoreCase))
                return r;
        }

        // Handle Journal internal region IDs such as "$Codex_RegionName_1;" -> approximate index if present
        if (trimmed.Contains("RegionName_", StringComparison.OrdinalIgnoreCase))
        {
            int idx = trimmed.IndexOf("RegionName_", StringComparison.OrdinalIgnoreCase) + "RegionName_".Length;
            int end = idx;
            while (end < trimmed.Length && char.IsAsciiDigit(trimmed[end]))
                end++;
            if (end > idx && int.TryParse(trimmed.AsSpan(idx, end - idx), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int regNum) && regNum >= 1 && regNum <= All42Regions.Length)
                return All42Regions[regNum - 1];
        }

        return trimmed;
    }

    public static string InferRegionFromStarPos(ShipState? state, string? lastKnownRegion)
    {
        if (state?.StarPos is { Length: >= 3 })
        {
            double x = state.StarPos[0];
            double y = state.StarPos[1];
            double z = state.StarPos[2];
            double solDistSq = (x * x) + (y * y) + (z * z);
            if (solDistSq <= 3500.0 * 3500.0)
                return "Inner Orion Spur";

            double sagDistSq = ((x - 25.2) * (x - 25.2)) + ((y + 20.9) * (y + 20.9)) + ((z - 25899.9) * (z - 25899.9));
            if (sagDistSq <= 3000.0 * 3000.0)
                return "Galactic Centre";

            double colDistSq = ((x + 9530.5) * (x + 9530.5)) + ((y + 910.3) * (y + 910.3)) + ((z - 19808.1) * (z - 19808.1));
            if (colDistSq <= 3500.0 * 3500.0)
                return "Inner Scutum-Centaurus Arm";

            if (z >= 58000.0)
                return "The Abyss";
        }

        return !string.IsNullOrWhiteSpace(lastKnownRegion) ? lastKnownRegion : "Inner Orion Spur";
    }
}
