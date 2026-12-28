// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Localization/AlertSpeechTranslations.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Localized spoken announcements for voice alerts.
// -----------------------------------------------------------------------------

using HUDnopy.Models;
using System;
using System.Collections.Generic;
using System.Globalization;

namespace HUDnopy.Localization;

/// <summary>
/// Localized spoken announcements for voice alerts.
/// </summary>
internal static class AlertSpeechTranslations
{
    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Catalog =
        DictionaryTranslationCatalog.Load("speechAlerts");

    public static IReadOnlyDictionary<string, string> ForLanguage(string language) =>
        DictionaryTranslationCatalog.GetOrFallback(Catalog, language);

    public static string FormatAlert(AlertNotification alert, string language)
    {
        string normLang = LanguageCatalog.ResolveOrDefault(language);
        var text = ForLanguage(normLang);
        var culture = LanguageCatalog.GetCulture(normLang);

        if (alert.Localization is ActivityAlertLocalization activity)
            return FormatActivityAlert(activity, text, culture);

        if (alert.Localization is { } core)
            return FormatCoreAlert(core, text, culture);

        return $"{alert.Title}. {alert.Message}";
    }

    public static string FormatPreview(AlertDefinition definition, AppConfig config, string language)
    {
        string normLang = LanguageCatalog.ResolveOrDefault(language);
        var text = ForLanguage(normLang);
        var culture = LanguageCatalog.GetCulture(normLang);

        return definition.Id switch
        {
            "fuel-low" => string.Format(culture, text["fuelLow"], Math.Clamp(config.FuelLowThresholdPercent, 1, 95)),
            "fuel-critical" => string.Format(culture, text["fuelCritical"], Math.Clamp(config.FuelCriticalThresholdPercent, 1, 90)),
            "overheating" => text["overheating"],
            "hull-critical" => string.Format(culture, text["hullCritical"], Math.Max(1, Math.Clamp(config.HullCriticalThresholdPercent, 1, 99) - 5)),
            "shields-down" => text["shieldsDown"],
            "interdiction" => text["interdiction"],
            "danger" => text["danger"],
            "cockpit-breach" => text["cockpitBreach"],
            "jump-arrival" => string.Format(culture, text["arrival"], "Sol"),
            "docking" => string.Format(culture, text["docked"], "Jameson Memorial"),
            "mission-activity" => string.Format(culture, text["missionCompletedReward"], 250000),
            "mission-expiry" => string.Format(
                culture,
                text["expiryWarning"],
                text["sampleMission"],
                FormatDuration(text, culture, TimeSpan.FromHours(Math.Clamp(config.MissionExpiryWarningHours, 1, 168)))),
            "bounty-reward" => string.Format(culture, text["bountyAmount"], 120000),
            "crime-committed" => string.Format(culture, text["crimeFine"], 400),
            "cargo-activity" => string.Format(culture, text["cargoBoughtCount"], 16, text["sampleCommodity"]),
            "carrier-activity" => string.Format(culture, text["carrierRequestDest"], "Colonia"),
            "exploration-activity" => string.Format(culture, text["fssBodies"], 24),
            "copilot-safety" => string.Format(culture, text["jumpHazard"], "Jackson's Lighthouse"),
            "odyssey-vitals" => ActivityAlertTranslations.Format(language, "odysseyVitals", "O2 25%"),
            "cargo-full" => ActivityAlertTranslations.Format(language, "cargoFull", Math.Clamp(config.CargoFullThresholdPercent, 10, 100), 64, 64),
            "fuel-scoop-full" => ActivityAlertTranslations.Format(language, "fuelScoopFull"),
            "exobio-sample-ready" => string.Format(culture, text["exoDistance"], text["organicSpecies"]),
            "fsd-health-low" => string.Format(culture, text["fsdWear"], Math.Max(1, Math.Clamp(config.FsdHealthThresholdPercent, 10, 100) - 5)),
            "high-gravity" => string.Format(culture, text["highGravity"], Math.Round(Math.Clamp(double.IsFinite(config.HighGravityThresholdG) ? config.HighGravityThresholdG : 1.5, 0.2, 20.0), 1)),
            "sco-warning" => text["scoWarning"],
            "module-damage" => string.Format(culture, text["moduleDamage"], "Thrusters", 65),
            "under-attack" => text["underAttack"],
            "ship-scanned" => text["shipScanned"],
            "wanted-target" => string.Format(culture, text["wantedTarget"], "Anaconda", 350000),
            "route-fuel" => text["routeFuelWarning"],
            "limpets-reminder" => text["limpetsReminder"],
            "mining-prospect" => string.Format(culture, text["miningTarget"], "Platinum", 42),
            "wishlist-material" => string.Format(culture, text["wishlistMaterial"], "Pharmaceutical Isolators"),
            "silent-running" => ActivityAlertTranslations.Format(language, "silentRunning"),
            "flight-assist-off" => ActivityAlertTranslations.Format(language, "flightAssistOff"),
            "heat-damage" => ActivityAlertTranslations.Format(language, "heatDamage"),
            "carrier-tritium-low" => ActivityAlertTranslations.Format(language, "carrierTritiumLow", 140),
            "shields-restored" => ActivityAlertTranslations.Format(language, "shieldsRestored"),
            "fighter-srv-damage" => ActivityAlertTranslations.Format(language, "fighterSrvDamage", "SLF"),
            "target-shields-down" => ActivityAlertTranslations.Format(language, "targetShieldsDown", "Anaconda"),
            "scoopable-star" => string.Format(culture, text["jumpScoopable"], "Sol"),
            "high-value-body" => ActivityAlertTranslations.Format(language, "highValueBody", "Sol 3", "Earth-like world"),
            "docking-pad" => ActivityAlertTranslations.Format(language, "dockingPad", "Jameson Memorial", "Pad 24"),
            "docking-denied" => ActivityAlertTranslations.Format(language, "dockingDenied", "Jameson Memorial", "NoSpace"),
            "route-complete" => ActivityAlertTranslations.Format(language, "routeComplete", "Colonia"),
            "jet-cone-boost" => ActivityAlertTranslations.Format(language, "jetConeBoost", "4.0"),
            "material-full" => ActivityAlertTranslations.Format(language, "materialFull", "Iron", 300),
            "community-goal-update" => ActivityAlertTranslations.Format(language, "cgUpdate", "Galactic Initiative", "Top 25%"),
            "player-message" => ActivityAlertTranslations.Format(language, "playerMessage", "CMDR Jameson", "o7"),
            "emergency-drop" => ActivityAlertTranslations.Format(language, "emergencyDrop", "Heat Warning"),
            "afmu-repairs" => ActivityAlertTranslations.Format(language, "afmuRepairs", "Frame Shift Drive"),
            "odyssey-temp-warn" => ActivityAlertTranslations.Format(language, "odysseyTempWarn", "HOT"),
            "mission-redirected" => ActivityAlertTranslations.Format(language, "missionRedirected", "Jameson Memorial"),
            "hostile-system" => ActivityAlertTranslations.Format(language, "hostileSystem", "Shinrarta Dezhra", "Anarchy"),
            "rank-promotion" => ActivityAlertTranslations.Format(language, "rankPromotion", "Elite"),
            "first-discovery" => ActivityAlertTranslations.Format(language, "firstDiscovery", "Colonia 4 A"),
            "mining-hotspot" => ActivityAlertTranslations.Format(language, "miningHotspot", "Omicron Capricorni B 1 A Ring", "Platinum"),
            "carrier-jump-countdown" => ActivityAlertTranslations.Format(language, "carrierCountdown", "Colonia", 5),
            "transfer-complete" => ActivityAlertTranslations.Format(language, "transferComplete", "Imperial Cutter", "Jameson Memorial"),
            "synthesis-complete" => ActivityAlertTranslations.Format(language, "synthesisComplete", "FSD Injection"),
            "passenger-alert" => ActivityAlertTranslations.Format(language, "passengerAlert", "VIP Passenger"),
            "thargoid-contact" => ActivityAlertTranslations.Format(language, "thargoidContact", "Thargoid Interceptor"),
            "notoriety-increase" => ActivityAlertTranslations.Format(language, "notorietyIncrease", "Murder"),
            "combat-gear-reminder" => ActivityAlertTranslations.Format(language, "combatGearReminder", "Landing Gear"),
            "supercruise-assist-off" => ActivityAlertTranslations.Format(language, "supercruiseAssistOff"),
            "surface-touchdown" => ActivityAlertTranslations.Format(language, "surfaceTouchdown", "Sol 3 A"),
            "odyssey-combat-alert" => ActivityAlertTranslations.Format(language, "odysseyCombat", "Suit shields down"),
            "external-service-error" => ActivityAlertTranslations.Format(language, "externalServiceError", "Frontier cAPI", "Token expired"),
            "galnet-news" => ActivityAlertTranslations.Format(language, "galnetNews", "Galactic Summit Report"),
            "exploration-anomaly" => ActivityAlertTranslations.Format(language, "explorationAnomaly", "Colonia AB 1 a", "High Gravity 3.4 G"),
            "hge-candidate" => ActivityAlertTranslations.Format(language, "hgeCandidate", "Sol", "Imperial Shielding"),
            "exobio-radius-reentry" => ActivityAlertTranslations.Format(language, "exoReentry", "Stratum Tectonicas", 520),
            "pip-advisor" => ActivityAlertTranslations.Format(language, "pipAdviceWep"),
            "target-massacre" => ActivityAlertTranslations.Format(language, "targetMassacre", "CMDR Dread", "Krait MkII"),
            "target-known-pilot" => ActivityAlertTranslations.Format(language, "targetKnownPilot", "CMDR Nova", "Rival"),
            "plugin-alert" => ActivityAlertTranslations.Format(language, "pluginAlertBody", "HUDnopy Plugin", "Waypoint reached"),
            "bgs-watchlist-change" => ActivityAlertTranslations.Format(language, "bgsWatchlistChangeBody", "Pilots' Federation", "Shinrarta Dezhra", "48.5%", "+2.4%", "Boom"),
            "outfitting-match" => ActivityAlertTranslations.Format(language, "outfittingMatchBody", "Jameson Memorial", 2, "6A Fuel Scoop"),
            "rebuy-risk" => ActivityAlertTranslations.Format(language, "rebuyRiskWarningBody", "12,500,000 CR", "10,000,000 CR", "1.2x", "2.0"),
            "bulk-sales-tax" => ActivityAlertTranslations.Format(language, "bulkSalesTaxBody", "Platinum", "42.0%", "400", "768"),
            "ship-integrity-wear" => ActivityAlertTranslations.Format(language, "shipIntegrityWearBody", "Asp Explorer", "68", "90"),
            "srv-copilot" => ActivityAlertTranslations.Format(language, "srvDistanceWarn", "1750 m"),
            _ => $"{definition.Name}. {definition.Description}"
        };
    }

    private static bool TryToRoundedDouble(object? arg, out double rounded)
    {
        rounded = 0;
        if (arg is null)
            return false;
        try
        {
            double raw = Convert.ToDouble(arg, CultureInfo.InvariantCulture);
            if (!double.IsFinite(raw))
                return false;
            rounded = Math.Round(raw);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string SafeFormat(CultureInfo culture, string template, params object[] args)
    {
        try
        {
            return string.Format(culture, template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    private static string FormatCoreAlert(
        AlertLocalization localization,
        IReadOnlyDictionary<string, string> text,
        CultureInfo culture)
    {
        return localization.MessageKey switch
        {
            "fuelLow" when localization.Arguments.Length >= 3 && TryToRoundedDouble(localization.Arguments[2], out double fuelLowPct) =>
                SafeFormat(culture, text["fuelLow"], fuelLowPct),
            "fuelCritical" when localization.Arguments.Length >= 3 && TryToRoundedDouble(localization.Arguments[2], out double fuelCritPct) =>
                SafeFormat(culture, text["fuelCritical"], fuelCritPct),
            "hullCritical" when localization.Arguments.Length >= 1 && TryToRoundedDouble(localization.Arguments[0], out double hullCritPct) =>
                SafeFormat(culture, text["hullCritical"], hullCritPct),
            "fuelUnknown" => text["fuelUnknown"],
            "overheating" => text["overheating"],
            "shieldsDown" => text["shieldsDown"],
            "interdiction" => text["interdiction"],
            "danger" => text["danger"],
            "cockpitBreach" => text["cockpitBreach"],
            _ => text.TryGetValue(localization.MessageKey, out string? template)
                ? (localization.Arguments is { Length: > 0 } args ? SafeFormat(culture, template, args) : template)
                : localization.MessageKey
        };
    }

    private static string FormatActivityAlert(
        ActivityAlertLocalization localization,
        IReadOnlyDictionary<string, string> text,
        CultureInfo culture)
    {
        string Fmt(string key, params object[] args) =>
            text.TryGetValue(key, out string? tpl)
                ? (args.Length > 0 ? SafeFormat(culture, tpl, args) : tpl)
                : key;

        object ResolveArg(object arg) => arg switch
        {
            LocalizedAlertArgument localized => text.TryGetValue(localized.Key, out string? val) ? val : localized.Key,
            AlertRemainingTime remaining => FormatDuration(text, culture, remaining.Value),
            _ => arg
        };

        object FirstArgOrFallback(string fallbackKey) =>
            localization.Arguments.Length > 0
                ? ResolveArg(localization.Arguments[0])
                : (text.TryGetValue(fallbackKey, out string? fb) ? fb : fallbackKey);

        object FirstTitleArgOrFallback(string fallbackKey) =>
            localization.TitleArguments.Length > 0
                ? ResolveArg(localization.TitleArguments[0])
                : (text.TryGetValue(fallbackKey, out string? fb) ? fb : fallbackKey);

        switch (localization.TitleKey)
        {
            case "arrivalTitle":
                return Fmt("arrival", FirstArgOrFallback("newSystem"));

            case "dockedTitle":
                return Fmt("docked", FirstArgOrFallback("station"));

            case "undockedTitle":
                return Fmt("undocked", FirstArgOrFallback("station"));

            case "missionAcceptedTitle":
                return Fmt("missionAccepted", FirstArgOrFallback("mission"));

            case "missionCompletedTitle":
                if (localization.MessageKey == "missionReward" && localization.Arguments.Length >= 2)
                    return Fmt("missionCompletedReward", ResolveArg(localization.Arguments[1]));
                return Fmt("missionCompleted", FirstArgOrFallback("mission"));

            case "missionAbandonedTitle":
                return Fmt("missionAbandoned", FirstArgOrFallback("mission"));

            case "missionFailedTitle":
                return Fmt("missionFailed", FirstArgOrFallback("mission"));

            case "missionExpiredTitle":
                return Fmt("missionExpired", FirstArgOrFallback("mission"));

            case "expiryWarningTitle":
                return localization.MessageKey == "expiryRemaining" && localization.Arguments.Length >= 1
                    ? Fmt("expiryWarning", FirstTitleArgOrFallback("mission"), ResolveArg(localization.Arguments[0]))
                    : Fmt("expiryExpired", FirstTitleArgOrFallback("mission"));

            case "expiryCriticalTitle":
                return localization.MessageKey == "expiryRemaining" && localization.Arguments.Length >= 1
                    ? Fmt("expiryCritical", FirstTitleArgOrFallback("mission"), ResolveArg(localization.Arguments[0]))
                    : Fmt("expiryExpired", FirstTitleArgOrFallback("mission"));

            case "expiryExpiredTitle":
                return Fmt("expiryExpired", FirstTitleArgOrFallback("mission"));

            case "bountyTitle":
            case "combatRewardTitle":
            case "voucherTitle":
            {
                string prefix = localization.TitleKey switch
                {
                    "voucherTitle" => "voucher",
                    "combatRewardTitle" => "combatReward",
                    _ => "bounty"
                };
                if (localization.MessageKey == "rewardBoth" && localization.Arguments.Length >= 2)
                    return Fmt(prefix + "Amount", ResolveArg(localization.Arguments[1]));
                if (localization.MessageKey == "rewardAmount" && localization.Arguments.Length >= 1)
                    return Fmt(prefix + "Amount", ResolveArg(localization.Arguments[0]));
                return Fmt(prefix + "None");
            }

            case "crimeTitle":
                if (localization.MessageKey == "crimeBoth" && localization.Arguments.Length >= 2)
                    return Fmt("crimeFine", ResolveArg(localization.Arguments[1]));
                if (localization.MessageKey == "fineOnly" && localization.Arguments.Length >= 1)
                    return Fmt("crimeFine", ResolveArg(localization.Arguments[0]));
                if (localization.MessageKey == "rawValue" && localization.Arguments.Length >= 1)
                    return Fmt("crimeNamed", ResolveArg(localization.Arguments[0]));
                return Fmt("crimeNone");

            case "cargoBoughtTitle":
            case "cargoSoldTitle":
            case "cargoCollectedTitle":
            case "cargoEjectedTitle":
            case "cargoTransferTitle":
            case "cargoActivityTitle":
            {
                string prefix = localization.TitleKey switch
                {
                    "cargoBoughtTitle" => "cargoBought",
                    "cargoSoldTitle" => "cargoSold",
                    "cargoCollectedTitle" => "cargoCollected",
                    "cargoEjectedTitle" => "cargoEjected",
                    "cargoTransferTitle" => "cargoTransfer",
                    _ => "cargoActivity"
                };
                if (localization.MessageKey == "cargoBoth" && localization.Arguments.Length >= 2)
                    return Fmt(prefix + "Count", ResolveArg(localization.Arguments[1]), ResolveArg(localization.Arguments[0]));
                if (localization.MessageKey == "rawValue" && localization.Arguments.Length >= 1)
                    return Fmt(prefix + "Item", ResolveArg(localization.Arguments[0]));
                return Fmt(prefix + "None");
            }

            case "carrierRequestTitle":
                return localization.MessageKey == "carrierDestination" && localization.Arguments.Length >= 1
                    ? Fmt("carrierRequestDest", ResolveArg(localization.Arguments[0]))
                    : Fmt("carrierRequestNone");

            case "carrierJumpTitle":
                return localization.MessageKey == "carrierDestination" && localization.Arguments.Length >= 1
                    ? Fmt("carrierJumpDest", ResolveArg(localization.Arguments[0]))
                    : Fmt("carrierJumpNone");

            case "carrierCancelTitle":
                return Fmt("carrierCancel");

            case "carrierBuyTitle":
                return Fmt("carrierBuy");

            case "carrierDecommissionTitle":
                return Fmt("carrierDecommission");

            case "fssTitle":
                return localization.MessageKey == "fssBodies" && localization.Arguments.Length >= 1
                    ? Fmt("fssBodies", ResolveArg(localization.Arguments[0]))
                    : Fmt("fssComplete");

            case "allBodiesTitle":
                return Fmt("fssAll", FirstArgOrFallback("currentSystem"));

            case "mappingTitle":
                return localization.MessageKey == "mappingEfficient"
                    ? Fmt("mappingEfficient", FirstArgOrFallback("planetaryBody"))
                    : Fmt("mapping", FirstArgOrFallback("planetaryBody"));

            case "organicTitle":
                return Fmt("organic", FirstArgOrFallback("organicSpecies"));

            case "codexTitle":
                return Fmt("codex", FirstArgOrFallback("newDiscovery"));

            case "soldExplorationTitle":
                if (localization.MessageKey == "soldSystemsEarnings" && localization.Arguments.Length >= 2)
                    return Fmt("soldEarnings", ResolveArg(localization.Arguments[1]));
                if (localization.MessageKey == "soldEarnings" && localization.Arguments.Length >= 1)
                    return Fmt("soldEarnings", ResolveArg(localization.Arguments[0]));
                if (localization.MessageKey == "soldSystems" && localization.Arguments.Length >= 1)
                    return Fmt("soldSystems", ResolveArg(localization.Arguments[0]));
                return Fmt("soldNone");

            case "exoDistanceTitle":
                return Fmt("exoDistance", FirstArgOrFallback("organicSpecies"));

            case "jumpHazardTitle":
                return Fmt("jumpHazard", FirstArgOrFallback("newSystem"));

            case "jumpScoopableTitle":
                return Fmt("jumpScoopable", FirstArgOrFallback("newSystem"));

            case "highGravityTitle":
                return localization.Arguments.Length >= 1
                    ? Fmt("highGravity", ResolveArg(localization.Arguments[0]))
                    : Fmt("highGravityGeneric");

            case "limpetsReminderTitle":
                return Fmt("limpetsReminder");

            case "fsdWearTitle":
                return localization.Arguments.Length >= 1
                    ? Fmt("fsdWear", ResolveArg(localization.Arguments[0]))
                    : Fmt("fsdWearGeneric");

            case "scoWarningTitle":
                return Fmt("scoWarning");

            case "routeFuelTitle":
                return Fmt("routeFuelWarning");

            case "moduleDamageTitle":
                return localization.Arguments.Length >= 2
                    ? Fmt("moduleDamage", ResolveArg(localization.Arguments[0]), ResolveArg(localization.Arguments[1]))
                    : Fmt("fsdWearGeneric");

            case "wishlistMaterialTitle":
                return localization.Arguments.Length >= 1
                    ? Fmt("wishlistMaterial", ResolveArg(localization.Arguments[0]))
                    : Fmt("cargoCollectedNone");

            case "miningCoreTitle":
                return localization.Arguments.Length >= 1
                    ? Fmt("miningCore", ResolveArg(localization.Arguments[0]))
                    : Fmt("cargoActivityNone");

            case "miningTargetTitle":
                return localization.Arguments.Length >= 2
                    ? Fmt("miningTarget", ResolveArg(localization.Arguments[0]), ResolveArg(localization.Arguments[1]))
                    : Fmt("cargoActivityNone");

            case "wantedTargetTitle":
                return localization.Arguments.Length >= 2
                    ? Fmt("wantedTarget", ResolveArg(localization.Arguments[0]), ResolveArg(localization.Arguments[1]))
                    : Fmt("bountyNone");

            case "illegalScanTitle":
                return Fmt("illegalScan");

            case "shipScannedTitle":
                return Fmt("shipScanned");

            case "underAttackTitle":
                return Fmt("underAttack");

            default:
                return ActivityAlertTranslations.Format(culture.Name, localization.MessageKey, localization.Arguments);
        }
    }

    private static string FormatDuration(IReadOnlyDictionary<string, string> text, CultureInfo culture, TimeSpan remaining)
    {
        if (remaining.TotalDays >= 1)
        {
            int days = (int)remaining.TotalDays;
            int hours = remaining.Hours;
            return days == 1
                ? (text.TryGetValue("durationOneDayHours", out string? t1) ? SafeFormat(culture, t1, hours) : $"{days}d {hours}h")
                : (text.TryGetValue("durationDaysHours", out string? t2) ? SafeFormat(culture, t2, days, hours) : $"{days}d {hours}h");
        }

        if (remaining.TotalHours >= 1)
        {
            int hours = (int)remaining.TotalHours;
            int minutes = remaining.Minutes;
            return hours == 1
                ? (text.TryGetValue("durationOneHourMinutes", out string? t3) ? SafeFormat(culture, t3, minutes) : $"{hours}h {minutes}m")
                : (text.TryGetValue("durationHoursMinutes", out string? t4) ? SafeFormat(culture, t4, hours, minutes) : $"{hours}h {minutes}m");
        }

        int totalMinutes = Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes));
        return totalMinutes == 1
            ? (text.TryGetValue("durationOneMinute", out string? t5) ? t5 : "1m")
            : (text.TryGetValue("durationMinutes", out string? t6) ? SafeFormat(culture, t6, totalMinutes) : $"{totalMinutes}m");
    }
}
