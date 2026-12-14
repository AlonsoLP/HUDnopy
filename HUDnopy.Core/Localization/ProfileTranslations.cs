// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Localization/ProfileTranslations.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Localized labels for commander profile rank and statistic entries.
// -----------------------------------------------------------------------------

using HUDnopy.Models;
using System.Globalization;
using System.Text.Json.Serialization;

namespace HUDnopy.Localization;

/// <summary>
/// Localized labels for commander profile rank and statistic entries.
/// </summary>
internal sealed record ProfileValueView([property: JsonIgnore] ProfileValueItem Item, string Category, string Name, string Value)
{
    public string CategoryId => string.IsNullOrWhiteSpace(Item.CategoryKey) ? Item.Category : Item.CategoryKey;
    public string SearchName => Item.Name;
}

internal static class ProfileTranslations
{
    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Catalog =
        DictionaryTranslationCatalog.Load("profile");
    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> FieldCatalog =
        DictionaryTranslationCatalog.Load("profileFields");

    public static ProfileValueView Present(ProfileValueItem item, string language)
    {
        string resolvedLang = LanguageCatalog.ResolveOrDefault(language);
        var text = DictionaryTranslationCatalog.GetOrFallback(Catalog, resolvedLang);
        var fields = DictionaryTranslationCatalog.GetOrFallback(FieldCatalog, resolvedLang);
        string categoryKey = item.CategoryKey ?? "";
        string category = text.TryGetValue(categoryKey, out var translated) ? translated : (item.Category ?? "");
        CultureInfo culture = LanguageCatalog.GetCulture(resolvedLang);
        string rawValue = item.Value ?? "";
        string value = item.BooleanValue.HasValue ? text[item.BooleanValue.Value ? "yes" : "no"] :
            item.IsNumber ? FormatLocalizedNumber(rawValue, culture) :
            rawValue;
        string rawName = item.Name ?? "";
        string name = categoryKey is "Rank" or "Progress" or "Reputation" or "Statistics"
            ? string.Join(" / ", rawName.Split(" / ").Select(part => TranslateField(part, fields)))
            : rawName;
        return new(item, category, name, value);
    }

    private static string FormatLocalizedNumber(string raw, CultureInfo culture)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return raw;

        if (!raw.Contains(',', StringComparison.Ordinal) &&
            double.TryParse(raw, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _))
        {
            return raw.Replace(".", culture.NumberFormat.NumberDecimalSeparator, StringComparison.Ordinal);
        }

        if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsed))
        {
            int dotIdx = raw.IndexOf('.', StringComparison.Ordinal);
            int decimals = dotIdx >= 0 ? Math.Clamp(raw.Length - dotIdx - 1, 0, 8) : 0;
            bool hasGrouping = raw.Contains(',', StringComparison.Ordinal);
            string format = hasGrouping ? $"N{decimals}" : (decimals > 0 ? "0." + new string('#', decimals) : "0");
            return parsed.ToString(format, culture);
        }

        return raw;
    }

    private static string TranslateField(string part, IReadOnlyDictionary<string, string> fields)
    {
        int index = part.IndexOf(" [", StringComparison.Ordinal);
        string key = index < 0 ? part : part[..index];
        string suffix = index < 0 ? "" : part[index..];
        return fields.TryGetValue(key, out string? translation) ? translation + suffix : part;
    }
}
