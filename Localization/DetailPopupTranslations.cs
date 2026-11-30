// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Localization/DetailPopupTranslations.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Localized field labels, status values, and action labels for the unified touch detail popup (Desktop + Web HUD).
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace HUDnopy.Localization;

/// <summary>
/// Localized labels and values for the unified touch detail popup across Desktop WPF and Web HUD.
/// </summary>
internal static class DetailPopupTranslations
{
    private static readonly string[] Keys =
    {
        "yes", "no", "readAloud", "report", "active", "off", "shieldsUp", "shieldsDown",
        "allModulesOk", "cargoEmpty", "scoopable", "notScoopable", "noFuelStarWarning",
        "firstDiscovery", "missionCargo", "vitalModule", "legal", "stolen",
        "content", "fullTrace", "faction", "destStation", "expiry", "reward", "totalReward",
        "landable", "gravity", "temperature", "atmosphere", "volcanism", "terraforming",
        "signals", "bioGenuses", "analysedSpecies", "predictedExo", "exoValue", "rings",
        "materials", "stations", "previouslyDiscovered", "dataSource",
        "slot", "state", "priority", "powerDraw", "health", "ammo", "engineering", "criticality",
        "capacity", "rarity", "wishlist", "vessel", "mission",
        "system", "body", "station", "allegiance", "economy", "security", "note",
        "destination", "jumpsRemaining", "nextJump", "nextFuelStar", "fuelWarning",
        "hull", "shields", "hardpoints", "silentRunning", "overheating", "damagedModules",
        "mainTank", "reservoir", "targetStar", "occupancy", "ship", "legalStatus", "bounty",
        "targetHull", "targetShield", "subsystem", "activeCount", "summary",
        "unsoldCarto", "unsoldExo", "bodiesInSystem", "currentShip",
        "diagnostics", "time", "type", "source", "occurrences", "details",
        "statusBar", "externalService", "syncNow", "serviceEnabled", "serviceDisabled", "message",
        "askCovas", "covasThinking", "openInCovas",
        "covasPromptBody", "covasPromptSystem", "covasPromptMission", "covasPromptModule",
        "covasPromptCargo", "covasPromptGalnet", "covasPromptDiagnostic", "covasPromptGeneric"
    };

    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Catalog = Load();

    public static IReadOnlyDictionary<string, string> ForLanguage(string language)
    {
        return LanguageCatalog.TryNormalize(language, out string normalized) && Catalog.TryGetValue(normalized, out var text)
            ? text
            : Catalog["en-GB"];
    }

    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Load()
    {
        var catalog = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string language in LanguageCatalog.Languages)
        {
            var text = LanguageCatalog.GetSection(language, "detailPopup").Deserialize<Dictionary<string, string>>();
            if (text is null || text.Count != Keys.Length || Keys.Any(key => !text.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value)))
                throw new InvalidDataException($"DetailPopup localization catalog is incomplete for {language}.");
            catalog[language] = new ReadOnlyDictionary<string, string>(text);
        }
        return new ReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>(catalog);
    }
}
