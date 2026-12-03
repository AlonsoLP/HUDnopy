// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Localization/MaterialTranslations.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Localized category, rarity, and status labels for engineering materials.
// -----------------------------------------------------------------------------

using System.Collections.Generic;

namespace HUDnopy.Localization;

/// <summary>
/// Localized category, rarity, and status labels for engineering materials.
/// </summary>
internal static class MaterialTranslations
{
    private static readonly string[] Keys =
    {
        "title", "search", "searchPlaceholder", "categoryFilter", "rarityFilter",
        "allCategories", "raw", "manufactured", "encoded", "allRarities",
        "veryCommon", "common", "standard", "rare", "veryRare", "unclassified",
        "waiting", "empty", "inventory", "filtered", "unavailable", "emptyInventory", "noMatches",
        "wishlistTargetTip", "wishlistToggle", "traderFullSummary", "wishlistSummary"
    };

    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Catalog =
        DictionaryTranslationCatalog.Load("materials", Keys);

    public static IReadOnlyDictionary<string, string> ForLanguage(string language) =>
        DictionaryTranslationCatalog.GetOrFallback(Catalog, language);
}
