// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Localization/AlertTranslations.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Localized names and descriptions for configurable alert definitions.
// -----------------------------------------------------------------------------

using HUDnopy.Models;
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace HUDnopy.Localization;

/// <summary>
/// Localized names and descriptions for configurable alert definitions.
/// </summary>
internal static class AlertTranslations
{
    private static readonly string[] AlertIds =
    {
        "fuel-low", "fuel-critical", "overheating", "hull-critical", "shields-down",
        "interdiction", "danger", "cockpit-breach", "jump-arrival", "docking",
        "mission-activity", "mission-expiry", "bounty-reward", "crime-committed",
        "cargo-activity", "carrier-activity", "exploration-activity", "copilot-safety",
        "odyssey-vitals", "cargo-full", "fuel-scoop-full", "exobio-sample-ready", "fsd-health-low",
        "high-gravity", "sco-warning", "module-damage", "under-attack", "ship-scanned",
        "wanted-target", "route-fuel", "limpets-reminder", "mining-prospect", "wishlist-material",
        "silent-running", "flight-assist-off", "heat-damage", "carrier-tritium-low",
        "shields-restored", "fighter-srv-damage", "target-shields-down",
        "scoopable-star", "high-value-body", "docking-pad", "docking-denied", "route-complete", "jet-cone-boost",
        "material-full", "community-goal-update", "player-message",
        "emergency-drop", "afmu-repairs", "odyssey-temp-warn",
        "mission-redirected", "hostile-system", "rank-promotion",
        "first-discovery", "mining-hotspot", "carrier-jump-countdown",
        "transfer-complete", "synthesis-complete", "passenger-alert",
        "thargoid-contact", "notoriety-increase", "combat-gear-reminder",
        "supercruise-assist-off", "surface-touchdown", "odyssey-combat-alert",
        "external-service-error", "galnet-news", "exploration-anomaly", "hge-candidate", "exobio-radius-reentry",
        "pip-advisor", "target-massacre", "target-known-pilot", "plugin-alert", "bgs-watchlist-change",
        "outfitting-match", "rebuy-risk", "bulk-sales-tax", "ship-integrity-wear", "srv-copilot"
    };

    private static readonly JsonSerializerOptions AlertJsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<AlertDefinition>> Catalog = Load();
    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> NameByIdCatalog =
        Catalog.ToFrozenDictionary(
            pair => pair.Key,
            pair => (IReadOnlyDictionary<string, string>)pair.Value.ToFrozenDictionary(def => def.Id, def => def.Name, StringComparer.Ordinal),
            StringComparer.OrdinalIgnoreCase);
    private sealed record AlertText(string Name, string Description);

    public static string GetName(string alertId, string language)
    {
        string resolved = LanguageCatalog.ResolveOrDefault(language);
        if (NameByIdCatalog.TryGetValue(resolved, out var names) && names.TryGetValue(alertId, out string? name))
            return name;
        return alertId;
    }

    public static IReadOnlyList<AlertDefinition> ForLanguage(string language)
    {
        return DictionaryTranslationCatalog.GetOrFallback(Catalog, language);
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<AlertDefinition>> Load()
    {
        var catalog = new Dictionary<string, IReadOnlyList<AlertDefinition>>(StringComparer.OrdinalIgnoreCase);
        foreach (string language in LanguageCatalog.Languages)
        {
            var entries = LanguageCatalog.GetSection(language, "alerts")
                .Deserialize<Dictionary<string, AlertText>>(AlertJsonOptions);
            if (entries is null || entries.Count != AlertIds.Length ||
                AlertIds.Any(id => !entries.ContainsKey(id)))
                throw new InvalidDataException($"Alerts catalog is incomplete for '{language}'.");

            var definitions = new List<AlertDefinition>(AlertIds.Length);
            foreach (string id in AlertIds)
            {
                var text = entries[id];
                if (text is null || string.IsNullOrWhiteSpace(text.Name) || string.IsNullOrWhiteSpace(text.Description))
                    throw new InvalidDataException($"Translation for '{id}' is incomplete for '{language}'.");
                definitions.Add(new AlertDefinition(id, text.Name, text.Description));
            }
            catalog.Add(language, definitions.AsReadOnly());
        }
        return catalog.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }
}
