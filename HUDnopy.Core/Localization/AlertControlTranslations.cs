// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Localization/AlertControlTranslations.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Localized labels for alert configuration controls and sound selectors.
// -----------------------------------------------------------------------------

using System.Collections.Generic;

namespace HUDnopy.Localization;

/// <summary>
/// Localized labels for alert configuration controls and sound selectors.
/// </summary>
internal static class AlertControlTranslations
{
    private static readonly string[] Keys =
    {
        "alert", "visual", "sound", "voice", "showInfo", "hideInfo", "showInfoName",
        "hideInfoName", "visualTooltip", "soundTooltip", "voiceTooltip", "profileTooltip",
        "soundPreview", "voicePreview", "testSound", "testVoice", "speechTest",
        "catSurvival", "catCombat", "catNavigation", "catOperations",
        "visualPreview", "testVisual", "presetCritical", "presetExplore", "presetCombat",
        "presetAll", "presetVisualOnly", "filterAll", "searchPlaceholder",
        "suppressInfoCombat", "toastDurationTitle", "cargoFullThreshold",
        "fsdHealthThreshold", "highGravityThreshold", "categoryToggleTip",
        "catExploration", "catMining", "catDockingCarrier",
        "presetMining", "presetTrade", "expandCollapseAll",
        "presetLabel", "applyPreset", "categoryLabel",
        "visualStyleTooltip", "visualStylePopup", "visualStyleBanner", "dismissBannerTip"
    };

    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Catalog =
        DictionaryTranslationCatalog.Load("alertControls", Keys);

    public static IReadOnlyDictionary<string, string> ForLanguage(string language) =>
        DictionaryTranslationCatalog.GetOrFallback(Catalog, language);
}
