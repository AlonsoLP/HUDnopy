// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Localization/ActivityAlertTranslations.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Localized templates for Journal-driven activity and safety alerts.
// -----------------------------------------------------------------------------

using HUDnopy.Models;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace HUDnopy.Localization;

/// <summary>
/// Localized templates for Journal-driven activity and safety alerts.
/// </summary>
internal sealed record ActivityAlertLocalization : AlertLocalization
{
    public string TitleKey { get; }
    public object[] TitleArguments { get; }

    public ActivityAlertLocalization(string titleKey, object[] titleArguments, string messageKey, params object[] arguments)
        : base(messageKey, arguments)
    {
        TitleKey = titleKey;
        TitleArguments = titleArguments;
    }
}

internal sealed record LocalizedAlertArgument(string Key);
internal sealed record AlertRemainingTime(TimeSpan Value);

internal static class ActivityAlertTranslations
{
    private static readonly IReadOnlyDictionary<string, int> Keys = new Dictionary<string, int>
    {
        ["arrivalTitle"] = 0, ["dockedTitle"] = 0, ["undockedTitle"] = 0,
        ["missionAcceptedTitle"] = 0, ["missionCompletedTitle"] = 0, ["missionAbandonedTitle"] = 0,
        ["missionFailedTitle"] = 0, ["missionExpiredTitle"] = 0,
        ["expiryWarningTitle"] = 1, ["expiryCriticalTitle"] = 1, ["expiryExpiredTitle"] = 1,
        ["newSystem"] = 0, ["station"] = 0, ["mission"] = 0,
        ["arrival"] = 1, ["docked"] = 1, ["undocked"] = 1, ["missionSimple"] = 1,
        ["missionReward"] = 2, ["expiryRemaining"] = 1, ["expiryPassed"] = 0,
        ["durationDays"] = 2, ["durationHours"] = 2, ["durationMinutes"] = 1,
        ["voucherTitle"] = 0, ["combatRewardTitle"] = 0, ["bountyTitle"] = 0, ["crimeTitle"] = 0,
        ["cargoBoughtTitle"] = 0, ["cargoSoldTitle"] = 0, ["cargoCollectedTitle"] = 0,
        ["cargoEjectedTitle"] = 0, ["cargoTransferTitle"] = 0, ["cargoActivityTitle"] = 0,
        ["carrierJumpTitle"] = 0, ["carrierRequestTitle"] = 0, ["carrierCancelTitle"] = 0,
        ["carrierBuyTitle"] = 0, ["carrierDecommissionTitle"] = 0,
        ["rewardBoth"] = 2, ["rewardAmount"] = 1, ["rewardNone"] = 0, ["rawValue"] = 1,
        ["crimeBoth"] = 2, ["fineOnly"] = 1, ["crimeNone"] = 0,
        ["cargoBoth"] = 2, ["countOnly"] = 1, ["cargoNone"] = 0,
        ["carrierDestination"] = 1, ["carrierNone"] = 0,
        ["fssTitle"] = 0, ["allBodiesTitle"] = 0, ["mappingTitle"] = 0,
        ["organicTitle"] = 0, ["codexTitle"] = 0, ["soldExplorationTitle"] = 0,
        ["currentSystem"] = 0, ["planetaryBody"] = 0, ["organicSpecies"] = 0, ["newDiscovery"] = 0,
        ["fssBodies"] = 1, ["fssComplete"] = 0, ["fssAll"] = 1,
        ["mapping"] = 1, ["mappingProbes"] = 2, ["mappingEfficient"] = 2,
        ["joinedOne"] = 1, ["joinedTwo"] = 2, ["joinedThree"] = 3,
        ["soldSystems"] = 1, ["soldSystemsEarnings"] = 2, ["soldNone"] = 0, ["soldEarnings"] = 1,
        ["exoDistanceTitle"] = 0, ["exoDistance"] = 2,
        ["jumpHazardTitle"] = 0, ["jumpHazard"] = 2,
        ["jumpScoopableTitle"] = 0, ["jumpScoopable"] = 2,
        ["highGravityTitle"] = 0, ["highGravity"] = 1,
        ["limpetsReminderTitle"] = 0, ["limpetsReminder"] = 0,
        ["fsdWearTitle"] = 0, ["fsdWear"] = 1,
        ["scoWarningTitle"] = 0, ["scoWarning"] = 0,
        ["routeFuelTitle"] = 0, ["routeFuelWarning"] = 0,
        ["moduleDamageTitle"] = 0, ["moduleDamage"] = 2,
        ["wishlistMaterialTitle"] = 0, ["wishlistMaterial"] = 1,
        ["miningCoreTitle"] = 0, ["miningCore"] = 1,
        ["miningTargetTitle"] = 0, ["miningTarget"] = 2,
        ["wantedTargetTitle"] = 0, ["wantedTarget"] = 2,
        ["illegalScanTitle"] = 0, ["illegalScan"] = 1,
        ["shipScannedTitle"] = 0, ["shipScanned"] = 1,
        ["underAttackTitle"] = 0, ["underAttack"] = 0,
        ["odysseyVitalsTitle"] = 0, ["odysseyVitals"] = 1,
        ["cargoFullTitle"] = 0, ["cargoFull"] = 3,
        ["fuelScoopFullTitle"] = 0, ["fuelScoopFull"] = 0,
        ["silentRunningTitle"] = 0, ["silentRunning"] = 0,
        ["flightAssistOffTitle"] = 0, ["flightAssistOff"] = 0,
        ["heatDamageTitle"] = 0, ["heatDamage"] = 0,
        ["moduleMalfunctionTitle"] = 0, ["moduleMalfunction"] = 1,
        ["carrierTritiumLowTitle"] = 0, ["carrierTritiumLow"] = 1,
        ["shieldsRestoredTitle"] = 0, ["shieldsRestored"] = 0,
        ["fighterSrvDamageTitle"] = 0, ["fighterSrvDamage"] = 1,
        ["targetShieldsDownTitle"] = 0, ["targetShieldsDown"] = 1,
        ["highValueBodyTitle"] = 0, ["highValueBody"] = 2,
        ["dockingPadTitle"] = 0, ["dockingPad"] = 2,
        ["dockingDeniedTitle"] = 0, ["dockingDenied"] = 2,
        ["routeCompleteTitle"] = 0, ["routeComplete"] = 1,
        ["jetConeBoostTitle"] = 0, ["jetConeBoost"] = 1,
        ["materialFullTitle"] = 0, ["materialFull"] = 2,
        ["cgUpdateTitle"] = 0, ["cgUpdate"] = 2,
        ["playerMessageTitle"] = 0, ["playerMessage"] = 2,
        ["emergencyDropTitle"] = 0, ["emergencyDrop"] = 1,
        ["afmuRepairsTitle"] = 0, ["afmuRepairs"] = 1,
        ["odysseyTempWarnTitle"] = 0, ["odysseyTempWarn"] = 1,
        ["missionRedirectedTitle"] = 0, ["missionRedirected"] = 1,
        ["hostileSystemTitle"] = 0, ["hostileSystem"] = 2,
        ["rankPromotionTitle"] = 0, ["rankPromotion"] = 1,
        ["firstDiscoveryTitle"] = 0, ["firstDiscovery"] = 1,
        ["miningHotspotTitle"] = 0, ["miningHotspot"] = 2,
        ["carrierCountdownTitle"] = 0, ["carrierCountdown"] = 2,
        ["transferCompleteTitle"] = 0, ["transferComplete"] = 2,
        ["synthesisCompleteTitle"] = 0, ["synthesisComplete"] = 1,
        ["passengerAlertTitle"] = 0, ["passengerAlert"] = 1,
        ["thargoidContactTitle"] = 0, ["thargoidContact"] = 1,
        ["notorietyIncreaseTitle"] = 0, ["notorietyIncrease"] = 1,
        ["combatGearReminderTitle"] = 0, ["combatGearReminder"] = 1,
        ["supercruiseAssistOffTitle"] = 0, ["supercruiseAssistOff"] = 0,
        ["surfaceTouchdownTitle"] = 0, ["surfaceTouchdown"] = 1,
        ["odysseyCombatTitle"] = 0, ["odysseyCombat"] = 1,
        ["externalServiceErrorTitle"] = 0, ["externalServiceError"] = 2,
        ["galnetNewsTitle"] = 0, ["galnetNews"] = 1
    };

    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Catalog = Load();

    public static AlertNotification Translate(AlertNotification alert, ActivityAlertLocalization localization, string language) =>
        alert with
        {
            Title = Format(language, localization.TitleKey, localization.TitleArguments),
            Message = Format(language, localization.MessageKey, localization.Arguments)
        };

    public static string Format(string language, string key, params object[] arguments)
    {
        string resolvedLang = LanguageCatalog.TryNormalize(language, out string normalized) ? normalized : "en-GB";
        var text = DictionaryTranslationCatalog.GetOrFallback(Catalog, resolvedLang);
        var culture = CultureInfo.GetCultureInfo(resolvedLang);
        object[] resolved = arguments.Select(argument => argument switch
        {
            LocalizedAlertArgument localized => text[localized.Key],
            AlertRemainingTime remaining => FormatDuration(text, culture, remaining.Value),
            _ => argument
        }).ToArray();
        return string.Format(culture, text[key], resolved);
    }

    private static string FormatDuration(IReadOnlyDictionary<string, string> text, CultureInfo culture, TimeSpan remaining)
    {
        if (remaining.TotalDays >= 1)
            return string.Format(culture, text["durationDays"], (int)remaining.TotalDays, remaining.Hours);
        if (remaining.TotalHours >= 1)
            return string.Format(culture, text["durationHours"], (int)remaining.TotalHours, remaining.Minutes);
        return string.Format(culture, text["durationMinutes"], Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes)));
    }

    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Load()
    {
        var catalog = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string language in LanguageCatalog.Languages)
        {
            var text = LanguageCatalog.GetSection(language, "activityAlerts").Deserialize<Dictionary<string, string>>();
            if (text is null || text.Count != Keys.Count || Keys.Any(item => !text.TryGetValue(item.Key, out var value) || string.IsNullOrWhiteSpace(value)))
                throw new InvalidDataException($"Activity alerts catalog is incomplete for '{language}'.");
            foreach (var (key, count) in Keys)
            {
                string template = text[key];
                for (int i = 0; i < count; i++)
                {
                    if (!template.Contains($"{{{i}", StringComparison.Ordinal))
                        throw new InvalidDataException($"Missing format placeholder {i} for '{key}' in catalog '{language}'.");
                }
                try { _ = string.Format(CultureInfo.InvariantCulture, template, Enumerable.Repeat<object>(1d, count).ToArray()); }
                catch (FormatException exception) { throw new InvalidDataException($"Invalid format template for '{key}' in catalog '{language}'.", exception); }
            }
            catalog.Add(language, new ReadOnlyDictionary<string, string>(text));
        }
        return catalog;
    }
}
