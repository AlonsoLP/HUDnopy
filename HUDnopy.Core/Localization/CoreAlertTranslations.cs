// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Localization/CoreAlertTranslations.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Localized templates for core ship-telemetry safety alerts.
// -----------------------------------------------------------------------------

using HUDnopy.Models;
using System.Collections.Generic;

namespace HUDnopy.Localization;

/// <summary>
/// Localized templates for core ship-telemetry safety alerts.
/// </summary>
internal record AlertLocalization(string MessageKey, params object[] Arguments);

internal static class CoreAlertTranslations
{
    private static readonly IReadOnlyDictionary<string, int> KeyPlaceholders = new Dictionary<string, int>
    {
        ["dangerTitle"] = 0,
        ["fuelLow"] = 4,
        ["fuelCritical"] = 4,
        ["fuelUnknown"] = 0,
        ["overheating"] = 0,
        ["hullCritical"] = 2,
        ["shieldsDown"] = 0,
        ["interdiction"] = 0,
        ["danger"] = 0,
        ["cockpitBreach"] = 0,
        ["activeOne"] = 1,
        ["activeMany"] = 2
    };

    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Catalog =
        DictionaryTranslationCatalog.Load("coreAlerts", KeyPlaceholders);

    public static IReadOnlyDictionary<string, string> ForLanguage(string language) =>
        DictionaryTranslationCatalog.GetOrFallback(Catalog, language);

    public static AlertNotification Translate(AlertNotification alert, string language)
    {
        if (alert.Localization is not { } localization)
            return alert;
        if (localization is ActivityAlertLocalization activity)
            return ActivityAlertTranslations.Translate(alert, activity, language);
        string normLang = LanguageCatalog.ResolveOrDefault(language);
        var text = ForLanguage(normLang);

        string title = alert.AlertId == "danger"
            ? text["dangerTitle"]
            : AlertTranslations.GetName(alert.AlertId, normLang);
        if (!text.TryGetValue(localization.MessageKey, out string? template))
            return alert with { Title = title };

        string message;
        if (localization.Arguments is not { Length: > 0 } args)
        {
            message = template;
        }
        else
        {
            try
            {
                message = string.Format(LanguageCatalog.GetCulture(normLang), template, args);
            }
            catch (FormatException)
            {
                message = string.IsNullOrWhiteSpace(alert.Message) ? template : alert.Message;
            }
        }
        return alert with
        {
            Title = title,
            Message = message
        };
    }
}
