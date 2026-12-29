// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Operations/FleetAndEngineering/UnlockRoadmapService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Evaluates curated Bubble/Colonia/Odyssey Engineers and Guardian /
//              Human Tech Broker unlocks against EngineerProgress & inventories.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Pure static evaluator producing an actionable unlock roadmap across 15 curated Engineers
/// and 8 Guardian/Human Tech Broker modules using EngineerProgress, Materials, Cargo, and Locker.
/// </summary>
public static class UnlockRoadmapService
{
    private enum ItemSource { Material, Cargo, Locker, Milestone }

    private sealed record RequirementDef(string Key, string DisplayName, int Required, ItemSource Source);

    private sealed record RoadmapDef(
        string Id,
        string Category,
        string TargetName,
        string RegionOrBroker,
        string? EngineerMatchName,
        string PrereqDisplay,
        RequirementDef[] Requirements);

    private static readonly RoadmapDef[] Catalog =
    [
        // 15 Curated Engineers (Bubble, Colonia, Odyssey)
        new("eng-farseer", "Engineer", "Felicity Farseer", "Deciat (Bubble)", "Felicity Farseer", "Scout Explorer",
        [
            new("metaalloys", "Meta-Alloys", 1, ItemSource.Cargo)
        ]),
        new("eng-martuuk", "Engineer", "Elvira Martuuk", "Khun (Bubble)", "Elvira Martuuk", "300 LY from Start",
        [
            new("soontillrelics", "Soontill Relics", 3, ItemSource.Cargo)
        ]),
        new("eng-dweller", "Engineer", "The Dweller", "Wyrd (Bubble)", "The Dweller", "5 Black Markets",
        [
            new("credits500k", "500,000 CR", 1, ItemSource.Milestone)
        ]),
        new("eng-mcquinn", "Engineer", "Tod McQuinn", "Wolf 397 (Bubble)", "Tod 'The Blaster' McQuinn", "15 Bounties",
        [
            new("bounty100k", "100,000 CR Bounties", 1, ItemSource.Milestone)
        ]),
        new("eng-chung", "Engineer", "Lei Cheung", "Laksak (Bubble)", "Lei Cheung", "50 Markets (The Dweller G3+)",
        [
            new("gold", "Gold", 200, ItemSource.Cargo)
        ]),
        new("eng-selene", "Engineer", "Selene Jean", "Kuk (Bubble)", "Selene Jean", "Mine 500t Ore (McQuinn G3+)",
        [
            new("painite", "Painite", 10, ItemSource.Cargo)
        ]),
        new("eng-vatermann", "Engineer", "Didi Vatermann", "Leesti (Bubble)", "Didi Vatermann", "Merchant Rank (Selene G3+)",
        [
            new("lavianbrandy", "Lavian Brandy", 50, ItemSource.Cargo)
        ]),
        new("eng-tani", "Engineer", "Hera Tani", "Kuwemaki (Bubble)", "Hera Tani", "Outsider Empire (Liz Ryder G3+)",
        [
            new("kamitracigars", "Kamitra Cigars", 50, ItemSource.Cargo)
        ]),
        new("eng-tarquin", "Engineer", "Broo Tarquin", "Muang (Bubble)", "Broo Tarquin", "Competent Combat (Hera Tani G3+)",
        [
            new("fujintea", "Fujin Tea", 50, ItemSource.Cargo)
        ]),
        new("eng-qwent", "Engineer", "Marco Qwent", "Sirius (Bubble)", "Marco Qwent", "Sirius Permit (Martuuk G3+)",
        [
            new("modularterminals", "Modular Terminals", 25, ItemSource.Cargo)
        ]),
        new("eng-palin", "Engineer", "Professor Palin", "Arque (Bubble)", "Professor Palin", "5,000 LY Trip (Marco Qwent G3+)",
        [
            new("unknownfragment", "Sensor Fragments", 25, ItemSource.Material)
        ]),
        new("eng-ramtah", "Engineer", "Ram Tah", "Meene (Bubble)", "Ram Tah", "Lei Cheung G3+",
        [
            new("scandatabanks", "Classified Scan Databanks", 50, ItemSource.Material)
        ]),
        new("eng-jameson", "Engineer", "Lori Jameson", "Shinrarta Dezhra", "Lori Jameson", "Dangerous Combat (Qwent G3+)",
        [
            new("konggaale", "Kongga Ale", 25, ItemSource.Cargo)
        ]),
        new("eng-dorn", "Engineer", "Etienne Dorn", "Los (Colonia)", "Etienne Dorn", "Martuuk G3+",
        [
            new("occupiedcryopod", "Occupied Escape Pod", 25, ItemSource.Cargo)
        ]),
        new("eng-navarro", "Engineer", "Jude Navarro", "On-Foot (Bubble)", "Jude Navarro", "10 Restore/Reactivate Missions",
        [
            new("geneticrepairmeds", "Genetic Repair Meds", 5, ItemSource.Locker)
        ]),

        // 8 High-Value Guardian & Human Tech Broker Modules
        new("tb-fsd-booster", "Guardian Tech", "Guardian FSD Booster", "Guardian Tech Broker", null, "Guardian Site Blueprint",
        [
            new("guardian_moduleblueprint", "Guardian Module Blueprint", 1, ItemSource.Material),
            new("guardian_powercell", "Guardian Power Cell", 21, ItemSource.Material),
            new("guardian_techcomponent", "Guardian Tech Component", 21, ItemSource.Material),
            new("focuscrystals", "Focus Crystals", 24, ItemSource.Material),
            new("hnshockmount", "HN Shock Mount", 8, ItemSource.Cargo)
        ]),
        new("tb-fsd-v1", "Human Tech", "Engineered FSD V1 (5A)", "Human Tech Broker", null, "Direct Unlock (Per Module)",
        [
            new("dataminedwake", "Datamined Wake Exceptions", 18, ItemSource.Material),
            new("tellurium", "Tellurium", 26, ItemSource.Material),
            new("electrochemicalarrays", "Electrochemical Arrays", 26, ItemSource.Material),
            new("chemicalprocessors", "Chemical Processors", 28, ItemSource.Material)
        ]),
        new("tb-dss-v1", "Human Tech", "Engineered DSS V1", "Human Tech Broker", null, "Direct Unlock (Per Module)",
        [
            new("niobium", "Niobium", 24, ItemSource.Material),
            new("mechanicalcomponents", "Mechanical Components", 28, ItemSource.Material),
            new("germanium", "Germanium", 22, ItemSource.Material),
            new("compactemissionsdata", "Abnormal Compact Emissions", 26, ItemSource.Material)
        ]),
        new("tb-shield-reinf", "Guardian Tech", "Guardian Shield Reinforcement", "Guardian Tech Broker", null, "Guardian Site Blueprint",
        [
            new("guardian_moduleblueprint", "Guardian Module Blueprint", 1, ItemSource.Material),
            new("guardian_powercell", "Guardian Power Cell", 17, ItemSource.Material),
            new("guardian_techcomponent", "Guardian Tech Component", 20, ItemSource.Material),
            new("embeddedfirmware", "Modified Embedded Firmware", 10, ItemSource.Material),
            new("diagnosticsensor", "Hardware Diagnostic Sensor", 8, ItemSource.Cargo)
        ]),
        new("tb-module-reinf", "Guardian Tech", "Guardian Module Reinforcement", "Guardian Tech Broker", null, "Guardian Site Blueprint",
        [
            new("guardian_moduleblueprint", "Guardian Module Blueprint", 1, ItemSource.Material),
            new("guardian_sentinel_wreckagecomponents", "Guardian Wreckage Components", 18, ItemSource.Material),
            new("guardian_sentinel_weaponparts", "Guardian Sentinel Weapon Parts", 18, ItemSource.Material),
            new("reinforcedmountingplate", "Reinforced Mounting Plate", 8, ItemSource.Cargo)
        ]),
        new("tb-gauss-cannon", "Guardian Tech", "Guardian Gauss Cannon (Class 2)", "Guardian Tech Broker", null, "Guardian Weapon Blueprint",
        [
            new("guardian_weaponblueprint", "Guardian Weapon Blueprint", 1, ItemSource.Material),
            new("guardian_powercell", "Guardian Power Cell", 18, ItemSource.Material),
            new("guardian_techcomponent", "Guardian Tech Component", 20, ItemSource.Material),
            new("manganese", "Manganese", 15, ItemSource.Material),
            new("magneticemittercoil", "Magnetic Emitter Coil", 6, ItemSource.Cargo)
        ]),
        new("tb-enzyme-rack", "Human Tech", "Enzyme Missile Rack", "Human Tech Broker", null, "Direct Unlock",
        [
            new("tungsten", "Tungsten", 16, ItemSource.Material),
            new("molybdenum", "Molybdenum", 16, ItemSource.Material),
            new("shielddensityreports", "Untypical Shield Scans", 18, ItemSource.Material),
            new("thargoidcarapace", "Thargoid Carapace", 4, ItemSource.Cargo)
        ]),
        new("tb-corrosion-rack", "Human Tech", "Corrosion Resistant Cargo Rack (4E)", "Human Tech Broker", null, "Direct Unlock",
        [
            new("metaalloys", "Meta-Alloys", 16, ItemSource.Cargo),
            new("iron", "Iron", 26, ItemSource.Material),
            new("chemicalmanipulators", "Chemical Manipulators", 18, ItemSource.Material),
            new("radiationbaffle", "Radiation Baffle", 22, ItemSource.Cargo)
        ])
    ];

    /// <summary>
    /// Scores curated Engineers and Tech Broker recipes against live telemetry inventories and EngineerProgress.
    /// </summary>
    public static UnlockRoadmapSnapshot Evaluate(ShipState? state, string? language = null)
    {
        if (state is null)
            return UnlockRoadmapSnapshot.Empty;

        string lang = !string.IsNullOrWhiteSpace(language) ? language : "en-GB";
        var ops = OperationsTranslations.ForLanguage(lang);

        Dictionary<string, int> matCounts = BuildNamedCounts(
            state.MaterialsInventory.Where(static m => m is not null).Select(static m => (m.Name, m.DisplayName, m.Count)));
        Dictionary<string, int> cargoCounts = BuildNamedCounts(
            state.CargoInventory.Where(static c => c is not null).Select(static c => (c.Name, c.DisplayName, c.Count)));
        Dictionary<string, int> lockerCounts = BuildNamedCounts(
            state.ShipLockerInventory.Concat(state.BackpackInventory).Where(static l => l is not null).Select(static l => (l.Name, l.DisplayName, l.Count)));

        var engLookup = new Dictionary<string, EngineerProgressItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in state.Engineers)
        {
            if (e is null || string.IsNullOrWhiteSpace(e.Name))
                continue;
            string trimmed = e.Name.Trim();
            engLookup[trimmed] = e;
            string compact = NormalizeCompact(trimmed);
            if (!string.IsNullOrEmpty(compact))
                engLookup.TryAdd(compact, e);
        }

        string unlockedLabel = ops.TryGetValue("unlockStatusUnlocked", out var ul) ? ul : "Unlocked";
        string readyLabel = ops.TryGetValue("unlockStatusReady", out var rl) ? rl : "Ready Now";
        string progressLabel = ops.TryGetValue("unlockStatusProgress", out var pl) ? pl : "In Progress";

        var rows = new List<UnlockRoadmapRow>(Catalog.Length);
        int unlockedCount = 0;
        int readyCount = 0;
        int nearCount = 0;

        foreach (var def in Catalog)
        {
            EngineerProgressItem? engProgress = null;
            if (!string.IsNullOrWhiteSpace(def.EngineerMatchName))
            {
                if (!engLookup.TryGetValue(def.EngineerMatchName, out engProgress))
                    engLookup.TryGetValue(NormalizeCompact(def.EngineerMatchName), out engProgress);
            }

            bool isUnlocked = engProgress is not null &&
                              (string.Equals(engProgress.Progress, "Unlocked", StringComparison.OrdinalIgnoreCase) ||
                               (engProgress.Rank ?? 0) > 0);

            if (isUnlocked)
            {
                unlockedCount++;
                string badge = engProgress?.Rank is int rk && rk > 0
                    ? $"{unlockedLabel} G{rk}"
                    : unlockedLabel;
                rows.Add(new UnlockRoadmapRow(
                    def.Id,
                    def.Category,
                    def.TargetName,
                    def.RegionOrBroker,
                    badge,
                    100.0,
                    IsUnlocked: true,
                    ReadyNow: false,
                    RequirementsDisplay: string.Join(", ", def.Requirements.Select(static r => $"{r.Required}× {r.DisplayName}")),
                    MissingDisplay: "—",
                    PrereqDisplay: def.PrereqDisplay));
                continue;
            }

            double sumRatio = 0.0;
            int totalReq = def.Requirements.Length;
            var reqParts = new List<string>(totalReq);
            var missingParts = new List<string>();

            foreach (var req in def.Requirements)
            {
                int have = req.Source switch
                {
                    ItemSource.Material => LookupCount(matCounts, req.Key, req.DisplayName),
                    ItemSource.Cargo => LookupCount(cargoCounts, req.Key, req.DisplayName),
                    ItemSource.Locker => LookupCount(lockerCounts, req.Key, req.DisplayName),
                    ItemSource.Milestone when req.Key == "credits500k" => state.Credits >= 500_000 ? 1 : 0,
                    ItemSource.Milestone when req.Key == "bounty100k" => state.CombatSession.PendingCredits >= 100_000 ? 1 : 0,
                    _ => 0
                };

                int cappedHave = Math.Min(have, req.Required);
                double ratio = req.Required > 0 ? (double)cappedHave / req.Required : 1.0;
                sumRatio += ratio;
                reqParts.Add($"{req.DisplayName} {cappedHave}/{req.Required}");

                int missing = req.Required - cappedHave;
                if (missing > 0)
                    missingParts.Add($"{missing}× {req.DisplayName}");
            }

            double pct = totalReq > 0 ? Math.Round((sumRatio / totalReq) * 100.0, 0) : 0.0;
            bool readyNow = missingParts.Count == 0;
            if (readyNow)
                readyCount++;
            else if (pct >= 60.0)
                nearCount++;

            string statusBadge = readyNow
                ? readyLabel
                : (!string.IsNullOrWhiteSpace(engProgress?.Progress) ? engProgress.Progress : string.Create(CultureInfo.InvariantCulture, $"{progressLabel} ({pct:0}%)"));

            rows.Add(new UnlockRoadmapRow(
                def.Id,
                def.Category,
                def.TargetName,
                def.RegionOrBroker,
                statusBadge,
                pct,
                IsUnlocked: false,
                ReadyNow: readyNow,
                RequirementsDisplay: string.Join(", ", reqParts),
                MissingDisplay: missingParts.Count == 0 ? "0" : string.Join(", ", missingParts),
                PrereqDisplay: def.PrereqDisplay));
        }

        // Order actionable items first: ReadyNow -> Incomplete highest % -> Unlocked
        var ordered = rows
            .OrderBy(static r => r.IsUnlocked ? 2 : (r.ReadyNow ? 0 : 1))
            .ThenByDescending(static r => r.CompletionPercent)
            .ThenBy(static r => r.TargetName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var topActionable = ordered.FirstOrDefault(static r => !r.IsUnlocked);
        string nextAction = topActionable is null
            ? unlockedLabel
            : (topActionable.ReadyNow
                ? $"{topActionable.TargetName} ({topActionable.RegionOrBroker}) — {readyLabel}"
                : string.Create(CultureInfo.InvariantCulture, $"{topActionable.TargetName} ({topActionable.CompletionPercent:0}%): {topActionable.MissingDisplay}"));

        string summaryFmt = ops.TryGetValue("unlockRoadmapSummaryFmt", out var sf)
            ? sf
            : "{0}/{1} unlocked · {2} ready now · Next: {3}";
        string summary = string.Format(
            CultureInfo.InvariantCulture,
            summaryFmt,
            unlockedCount,
            ordered.Count,
            readyCount,
            nextAction);

        return new UnlockRoadmapSnapshot(
            TotalTracked: ordered.Count,
            UnlockedCount: unlockedCount,
            ReadyToUnlockCount: readyCount,
            NearCompletionCount: nearCount,
            NextRecommendedAction: nextAction,
            Summary: summary,
            Rows: ordered);
    }

    private static Dictionary<string, int> BuildNamedCounts(IEnumerable<(string Name, string DisplayName, int Count)> items)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var keysForItem = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, displayName, count) in items)
        {
            if (count <= 0)
                continue;

            keysForItem.Clear();
            CollectNormalizedKeys(keysForItem, name);
            CollectNormalizedKeys(keysForItem, displayName);
            foreach (string k in keysForItem)
                counts[k] = counts.TryGetValue(k, out int existing) ? existing + count : count;
        }
        return counts;
    }

    private static void CollectNormalizedKeys(HashSet<string> keys, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return;
        string trimmed = raw.Trim();
        keys.Add(trimmed);
        string compact = NormalizeCompact(trimmed);
        if (!string.IsNullOrEmpty(compact))
        {
            keys.Add(compact);
            if (compact is "occupiedescapepod" or "occupiedescapepods")
                keys.Add("occupiedcryopod");
        }
    }

    private static int LookupCount(Dictionary<string, int> counts, string key, string displayName)
    {
        if (counts.TryGetValue(key, out int v1) && v1 > 0)
            return v1;
        if (counts.TryGetValue(displayName, out int v2) && v2 > 0)
            return v2;
        string compactKey = NormalizeCompact(key);
        if (counts.TryGetValue(compactKey, out int v3) && v3 > 0)
            return v3;
        string compactDisp = NormalizeCompact(displayName);
        if (counts.TryGetValue(compactDisp, out int v4) && v4 > 0)
            return v4;
        return 0;
    }

    private static string NormalizeCompact(string s)
    {
        Span<char> buf = s.Length <= 128 ? stackalloc char[s.Length] : new char[s.Length];
        int n = 0;
        foreach (char c in s)
        {
            if (char.IsLetterOrDigit(c))
                buf[n++] = char.ToLowerInvariant(c);
        }
        return new string(buf[..n]);
    }
}
