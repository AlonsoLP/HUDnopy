// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Localization/DashboardTranslations.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Localized strings for the main dashboard and session summary cards.
// -----------------------------------------------------------------------------

using System.Collections.Generic;

namespace HUDnopy.Localization;

/// <summary>
/// Localized strings for the main dashboard and session summary cards.
/// </summary>
internal static class DashboardTranslations
{
    private static readonly string[] Keys =
    {
        "headerModules", "headerSaveError", "currentSystem", "credits", "commanderAndShip", "currentLocation",
        "visualAlerts", "nextRoute", "recentActivity", "noAlerts",
        "noNextJump", "waitingEvents", "unknownCommander", "noSignal", "online", "inactive",
        "destination", "station", "body", "deepSpace", "hull", "hullShield", "fuel",
        "headerCargo", "headerPips", "headerJumps", "headerTarget",
        "headerMissions", "headerUnsold", "headerUtcClock", "headerRadio",
        "headerPresetEssential", "headerPresetAll", "headerPresetNone",
        "pipSys", "pipEng", "pipWep",
        "capacityUnconfirmed", "lightYears", "remainingJumps", "profile",
        "sessionStatsTitle", "sessionReset", "sessionResetConfirm", "sessionStatsSummary",
        "sessionLedgerTitle", "sessionLedgerArchiveBtn", "sessionLedgerExportBtn",
        "ledgerDeltaAvg", "ledgerArchivedCount", "ledgerRareMats", "ledgerArchivedOk", "ledgerResetOk",
        "pluginWidgetsTitle", "recorderBannerTitle", "capiFleetCgTitle"
    };

    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Catalog =
        DictionaryTranslationCatalog.Load("dashboard", Keys);

    public static IReadOnlyDictionary<string, string> ForLanguage(string language) =>
        DictionaryTranslationCatalog.GetOrFallback(Catalog, language);
}
