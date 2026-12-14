// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/Operations/FleetAndEngineering/SynthesisAdvisorService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Cross-references live raw/manufactured/encoded materials against
//              18 core Elite Dangerous synthesis recipes including FSD Jumponium.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Evaluates exact craftable synthesis charges across FSD Jumponium (25%/50%/100%),
/// AFMU refills, Life Support O2, SRV survival, limpets, and munitions.
/// </summary>
public static class SynthesisAdvisorService
{
    private sealed record RecipeDef(
        string Id,
        string Category,
        string Name,
        string Tier,
        SynthesisIngredient[] Ingredients);

    private static readonly RecipeDef[] Catalog =
    [
        new("fsd-basic", "FSD", "FSD Injection (+25%)", "Basic",
        [
            new("vanadium", "Vanadium", 2),
            new("germanium", "Germanium", 1)
        ]),
        new("fsd-standard", "FSD", "FSD Injection (+50%)", "Standard",
        [
            new("vanadium", "Vanadium", 1),
            new("germanium", "Germanium", 1),
            new("cadmium", "Cadmium", 2),
            new("niobium", "Niobium", 1)
        ]),
        new("fsd-premium", "FSD", "FSD Injection (+100%)", "Premium",
        [
            new("carbon", "Carbon", 1),
            new("germanium", "Germanium", 1),
            new("arsenic", "Arsenic", 1),
            new("niobium", "Niobium", 3),
            new("yttrium", "Yttrium", 1),
            new("polonium", "Polonium", 1)
        ]),
        new("o2-basic", "Survival", "Life Support O2", "Basic",
        [
            new("iron", "Iron", 2),
            new("nickel", "Nickel", 1)
        ]),
        new("afmu-basic", "Repair", "AFMU Refill", "Basic",
        [
            new("nickel", "Nickel", 2),
            new("zinc", "Zinc", 2),
            new("chromium", "Chromium", 2),
            new("vanadium", "Vanadium", 3)
        ]),
        new("afmu-standard", "Repair", "AFMU Refill", "Standard",
        [
            new("zinc", "Zinc", 2),
            new("tin", "Tin", 1),
            new("manganese", "Manganese", 4),
            new("molybdenum", "Molybdenum", 1),
            new("vanadium", "Vanadium", 3)
        ]),
        new("afmu-premium", "Repair", "AFMU Refill", "Premium",
        [
            new("zinc", "Zinc", 2),
            new("tin", "Tin", 2),
            new("chromium", "Chromium", 4),
            new("vanadium", "Vanadium", 6),
            new("zirconium", "Zirconium", 2),
            new("tellurium", "Tellurium", 1)
        ]),
        new("srv-refuel", "SRV", "SRV Refuel", "Basic",
        [
            new("sulphur", "Sulphur", 1),
            new("phosphorus", "Phosphorus", 1)
        ]),
        new("srv-repair", "SRV", "SRV Hull Repair", "Basic",
        [
            new("iron", "Iron", 2),
            new("nickel", "Nickel", 1)
        ]),
        new("srv-rearm", "SRV", "SRV Munitions", "Basic",
        [
            new("sulphur", "Sulphur", 2),
            new("phosphorus", "Phosphorus", 1)
        ]),
        new("limpets-basic", "Drones", "Limpets (×4)", "Basic",
        [
            new("iron", "Iron", 10),
            new("nickel", "Nickel", 10)
        ]),
        new("heatsink-basic", "Utility", "Heat Sink Restock", "Basic",
        [
            new("basicconductors", "Basic Conductors", 2),
            new("heatconductionwiring", "Heat Conduction Wiring", 2)
        ]),
        new("chaff-basic", "Utility", "Chaff Restock", "Basic",
        [
            new("compactcomposites", "Compact Composites", 1),
            new("filamentcomposites", "Filament Composites", 1)
        ]),
        new("small-cal-basic", "Ammo", "Small Calibre", "Basic",
        [
            new("iron", "Iron", 2),
            new("nickel", "Nickel", 1),
            new("sulphur", "Sulphur", 2)
        ]),
        new("small-cal-premium", "Ammo", "Small Calibre (+30%)", "Premium",
        [
            new("iron", "Iron", 3),
            new("nickel", "Nickel", 4),
            new("phosphorus", "Phosphorus", 2),
            new("zinc", "Zinc", 2),
            new("zirconium", "Zirconium", 2)
        ]),
        new("large-cal-basic", "Ammo", "Large Calibre", "Basic",
        [
            new("sulphur", "Sulphur", 3),
            new("nickel", "Nickel", 4),
            new("iron", "Iron", 4),
            new("carbon", "Carbon", 4)
        ]),
        new("large-cal-premium", "Ammo", "Large Calibre (+30%)", "Premium",
        [
            new("phosphorus", "Phosphorus", 4),
            new("zirconium", "Zirconium", 2),
            new("mercury", "Mercury", 2),
            new("tungsten", "Tungsten", 2),
            new("antimony", "Antimony", 2)
        ]),
        new("plasma-premium", "Ammo", "Plasma Munitions (+30%)", "Premium",
        [
            new("phosphorus", "Phosphorus", 4),
            new("manganese", "Manganese", 4),
            new("selenium", "Selenium", 5),
            new("molybdenum", "Molybdenum", 4),
            new("technetium", "Technetium", 2)
        ])
    ];

    public static SynthesisAdvisorSnapshot Evaluate(ShipState? state, string? language = null)
    {
        string lang = string.IsNullOrWhiteSpace(language) ? "en-GB" : language;
        var ops = OperationsTranslations.ForLanguage(lang);
        var materials = state?.MaterialsInventory;
        if (materials is null || materials.Count == 0)
        {
            return new SynthesisAdvisorSnapshot(
                Catalog.Length,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                false,
                "",
                ops.TryGetValue("synthesisEmpty", out var eMsg) ? eMsg : "Materials inventory not loaded yet.",
                Array.Empty<SynthesisRecipeRow>());
        }

        var counts = BuildMaterialCounts(materials);
        var rows = new List<SynthesisRecipeRow>(Catalog.Length);

        foreach (var def in Catalog)
        {
            int minCharges = int.MaxValue;
            SynthesisIngredient limiting = def.Ingredients[0];
            int limitingAvail = 0;

            foreach (var ing in def.Ingredients)
            {
                counts.TryGetValue(ing.MaterialKey, out int have);
                if (have == 0 && !string.Equals(ing.DisplayName, ing.MaterialKey, StringComparison.OrdinalIgnoreCase))
                    counts.TryGetValue(ing.DisplayName, out have);
                int charges = ing.Required > 0 ? have / ing.Required : 0;
                if (charges < minCharges)
                {
                    minCharges = charges;
                    limiting = ing;
                    limitingAvail = have;
                }
            }

            if (minCharges == int.MaxValue)
                minCharges = 0;

            string ingDisplay = string.Join(", ", def.Ingredients.Select(i =>
            {
                counts.TryGetValue(i.MaterialKey, out int avail);
                if (avail == 0 && !string.Equals(i.DisplayName, i.MaterialKey, StringComparison.OrdinalIgnoreCase))
                    counts.TryGetValue(i.DisplayName, out avail);
                return $"{i.DisplayName} {avail}/{i.Required}";
            }));

            bool lowWarn = minCharges == 0 || (def.Category == "FSD" && minCharges <= 2);
            rows.Add(new SynthesisRecipeRow(
                def.Id,
                def.Category,
                def.Name,
                def.Tier,
                minCharges,
                $"×{minCharges}",
                limiting.DisplayName,
                limitingAvail,
                limiting.Required,
                ingDisplay,
                lowWarn));
        }

        int fsdBasic = rows.First(static r => r.Id == "fsd-basic").CraftableCharges;
        int fsdStd = rows.First(static r => r.Id == "fsd-standard").CraftableCharges;
        int fsdPrem = rows.First(static r => r.Id == "fsd-premium").CraftableCharges;
        int afmu = rows.First(static r => r.Id == "afmu-basic").CraftableCharges;
        int o2 = rows.First(static r => r.Id == "o2-basic").CraftableCharges;
        int srvRep = rows.First(static r => r.Id == "srv-repair").CraftableCharges;
        int craftable = rows.Count(static r => r.CraftableCharges > 0);

        double distFromSol = 0;
        double absY = 0;
        if (state?.StarPos is { Length: >= 3 } pos)
        {
            distFromSol = Math.Sqrt(pos[0] * pos[0] + pos[1] * pos[1] + pos[2] * pos[2]);
            absY = Math.Abs(pos[1]);
        }

        bool isLowDensityOrEdge = distFromSol >= 10000.0 || absY >= 1200.0;
        bool lowJumponiumWarning =
            (isLowDensityOrEdge && fsdPrem <= 2 && fsdStd <= 3) ||
            (fsdBasic == 0 && fsdStd == 0 && fsdPrem == 0);

        string edgeBanner = lowJumponiumWarning
            ? (ops.TryGetValue("synthesisEdgeWarning", out var wText)
                ? wText
                : "Low FSD Jumponium reserves for sparse/rim regions.")
            : "";

        string fmt = ops.TryGetValue("synthesisSummaryFmt", out var sFmt)
            ? sFmt
            : "FSD +{0}/+{1}/+{2} · AFMU ×{3} · O2 ×{4} ({5}/{6} ready)";
        string summary = string.Format(
            CultureInfo.InvariantCulture,
            fmt,
            fsdBasic,
            fsdStd,
            fsdPrem,
            afmu,
            o2,
            craftable,
            rows.Count);

        return new SynthesisAdvisorSnapshot(
            rows.Count,
            craftable,
            fsdBasic,
            fsdStd,
            fsdPrem,
            afmu,
            o2,
            srvRep,
            lowJumponiumWarning,
            edgeBanner,
            summary,
            rows);
    }

    internal static Dictionary<string, int> BuildMaterialCounts(IReadOnlyList<MaterialItem> inventory)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in inventory)
        {
            if (m.Count <= 0)
                continue;
            if (!string.IsNullOrWhiteSpace(m.Name))
                counts[m.Name] = counts.TryGetValue(m.Name, out int c1) ? c1 + m.Count : m.Count;
            if (!string.IsNullOrWhiteSpace(m.DisplayName) &&
                !string.Equals(m.DisplayName, m.Name, StringComparison.OrdinalIgnoreCase))
            {
                counts[m.DisplayName] = counts.TryGetValue(m.DisplayName, out int c2) ? c2 + m.Count : m.Count;
            }
        }
        return counts;
    }
}
