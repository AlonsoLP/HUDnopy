// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Localization/TableHeaderTranslations.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Localized DataGrid column headers validated across all supported languages.
// -----------------------------------------------------------------------------

using System.Collections.Generic;

namespace HUDnopy.Localization;

/// <summary>
/// Localized DataGrid column headers validated across all supported languages.
/// </summary>
internal static class TableHeaderTranslations
{
    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Catalog =
        DictionaryTranslationCatalog.Load("tableHeaders");

    public static IReadOnlyDictionary<string, string> ForLanguage(string language) =>
        DictionaryTranslationCatalog.GetOrFallback(Catalog, language);
}
