// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Operations/FleetAndEngineering/StoredModulesOptimizerService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Analyzes stored ship modules (Journal StoredModules / Frontier cAPI)
//              for 200-slot capacity, duplicates, carrier locations, and transfer cost.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Analyzes commander stored ship modules against the 200-slot cap, flagging unengineered duplicates,
/// Fleet Carrier locations, and estimated transfer cost/time.
/// </summary>
public static partial class StoredModulesOptimizerService
{
    public const int MaxStorageSlots = 200;

    [GeneratedRegex(@"^[A-Z0-9]{3}-[A-Z0-9]{3}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CarrierCallsignRegex();

    public static StoredModulesAnalysisSnapshot Analyze(
        ShipState? state,
        string? query = null,
        bool onlyEngineered = false,
        bool onlyDuplicates = false,
        bool hideSensitiveLocation = false,
        string? language = null)
    {
        if (state?.StoredModules is not { Count: > 0 })
            return StoredModulesAnalysisSnapshot.Empty;
        var opT = OperationsTranslations.ForLanguage(string.IsNullOrWhiteSpace(language) ? "en-GB" : language);

        var items = state.StoredModules;
        var groups = new Dictionary<(string Key, string Eng), List<StoredModuleItem>>();
        var keyedItems = new List<(StoredModuleItem Item, string Key, string Eng)>(items.Count);
        foreach (var item in items)
        {
            if (item is null)
                continue;
            var k = (
                NormalizeModuleKey(item.Name, item.DisplayName),
                (item.Engineering ?? "").Trim().ToUpperInvariant());
            keyedItems.Add((item, k.Item1, k.Item2));
            if (!groups.TryGetValue(k, out var bucket))
                groups[k] = bucket = new List<StoredModuleItem>();
            bucket.Add(item);
        }

        int validCount = keyedItems.Count;
        if (validCount == 0)
            return StoredModulesAnalysisSnapshot.Empty;

        string currentSys = (state.CurrentSystem ?? "").Trim();
        string currentStation = (state.StationName ?? "").Trim();
        string? carrierCallsign = state.Carrier?.Callsign?.Trim();
        string q = (query ?? "").Trim();

        int engineeredCount = 0;
        int hotCount = 0;
        int inTransitCount = 0;
        int unengineeredDupExcess = 0;
        var dupGroups = new List<StoredModuleDuplicateGroup>();

        foreach (var kv in groups)
        {
            int count = kv.Value.Count;
            bool isEng = !string.IsNullOrEmpty(kv.Key.Eng);
            if (count >= 2)
            {
                var rep = kv.Value[0];
                dupGroups.Add(new StoredModuleDuplicateGroup(
                    kv.Key.Key,
                    rep.DisplayName,
                    rep.Engineering,
                    count,
                    isEng));
                if (!isEng)
                    unengineeredDupExcess += count - 1;
            }
        }

        var rows = new List<StoredModuleRow>(validCount);
        foreach (var (item, normKey, normEng) in keyedItems)
        {
            bool isEng = normEng.Length > 0;
            if (isEng) engineeredCount++;
            if (item.Hot) hotCount++;
            if (item.InTransit) inTransitCount++;

            int groupCount = groups.TryGetValue((normKey, normEng), out var bucket) ? bucket.Count : 1;
            bool isDup = groupCount >= 2;
            bool isUnengDup = isDup && !isEng;

            if (onlyEngineered && !isEng)
                continue;
            if (onlyDuplicates && !isDup)
                continue;

            if (!string.IsNullOrEmpty(q) && !MatchesQuery(item, q, hideSensitiveLocation))
                continue;

            string rawStation = item.StationName ?? "—";
            string rawSystem = string.IsNullOrWhiteSpace(item.StarSystem) ? "---" : item.StarSystem;
            bool isCarrier = CarrierCallsignRegex().IsMatch(rawStation.Trim()) ||
                             (!string.IsNullOrWhiteSpace(carrierCallsign) &&
                              rawStation.Contains(carrierCallsign, StringComparison.OrdinalIgnoreCase));

            bool isSameSystem = HttpClientHeaderDefaults.IsValidSystemName(currentSys) &&
                                !string.Equals(currentSys, StreamerPrivacyService.RedactedTag, StringComparison.Ordinal) &&
                                !string.Equals(rawSystem.Trim(), StreamerPrivacyService.RedactedTag, StringComparison.Ordinal) &&
                                string.Equals(rawSystem.Trim(), currentSys, StringComparison.OrdinalIgnoreCase);
            bool isHere = isSameSystem &&
                          (!state.Docked || string.IsNullOrEmpty(currentStation) ||
                           string.Equals(currentStation, StreamerPrivacyService.RedactedTag, StringComparison.Ordinal) ||
                           string.Equals(rawStation.Trim(), currentStation, StringComparison.OrdinalIgnoreCase));

            string transferDisplay;
            if (item.InTransit)
            {
                transferDisplay = opT["storedModInTransit"];
            }
            else if (item.TransferCost > 0 || item.TransferTimeSeconds > 0)
            {
                transferDisplay = $"{item.TransferCostDisplay} · {item.TransferTimeDisplay}";
            }
            else if (!hideSensitiveLocation && isHere)
            {
                transferDisplay = opT["storedModHere"];
            }
            else
            {
                transferDisplay = opT["storedModRemote"];
            }

            string dupBadge = !isDup
                ? "—"
                : (isEng ? $"×{groupCount} Eng" : $"⚠ ×{groupCount} Uneng dup");

            string visibleSystem = hideSensitiveLocation ? StreamerPrivacyService.RedactedTag : rawSystem;
            string visibleStation = hideSensitiveLocation ? StreamerPrivacyService.RedactedTag : rawStation;

            rows.Add(new StoredModuleRow(
                item.Name,
                item.DisplayName,
                string.IsNullOrWhiteSpace(item.Engineering) ? "—" : item.Engineering,
                visibleSystem,
                visibleStation,
                isCarrier,
                item.BuyPrice,
                item.TransferCost,
                item.TransferTimeSeconds,
                item.InTransit,
                item.Hot,
                isDup,
                groupCount,
                isUnengDup,
                transferDisplay,
                dupBadge));
        }

        double usagePct = Math.Round((validCount / (double)MaxStorageSlots) * 100.0, 1);
        dupGroups.Sort(static (a, b) => b.Count.CompareTo(a.Count));

        string summary = string.Create(
            CultureInfo.InvariantCulture,
            $"{validCount} / {MaxStorageSlots} slots ({usagePct:0.0}%) · Engineered: {engineeredCount} · Uneng duplicates: {unengineeredDupExcess}{(hotCount > 0 ? $" · Hot: {hotCount}" : "")}");

        return new StoredModulesAnalysisSnapshot(
            TotalCount: validCount,
            MaxSlots: MaxStorageSlots,
            UsagePercent: usagePct,
            EngineeredCount: engineeredCount,
            UnengineeredDuplicateCount: unengineeredDupExcess,
            DuplicateGroupCount: dupGroups.Count,
            HotCount: hotCount,
            InTransitCount: inTransitCount,
            Summary: summary,
            FilteredRows: rows.AsReadOnly(),
            DuplicateGroups: dupGroups.AsReadOnly());
    }

    private static string NormalizeModuleKey(string? name, string? displayName)
    {
        string raw = string.IsNullOrWhiteSpace(name) ? (displayName ?? "") : name;
        return raw.Trim()
            .Replace("$", "", StringComparison.Ordinal)
            .Replace("_name;", "", StringComparison.OrdinalIgnoreCase)
            .ToLowerInvariant();
    }

    private static bool MatchesQuery(StoredModuleItem item, string q, bool hideSensitiveLocation) =>
        (item.DisplayName ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) ||
        (item.Name ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) ||
        (item.Engineering ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) ||
        (!hideSensitiveLocation &&
         ((item.StarSystem ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) ||
          (item.StationName ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)));
}
