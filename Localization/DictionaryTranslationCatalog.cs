// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Localization/DictionaryTranslationCatalog.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Base loader and parity validator for JSON-backed translation dictionaries.
// -----------------------------------------------------------------------------

using System.Collections.Frozen;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HUDnopy.Localization;

/// <summary>
/// Base loader and parity validator for JSON-backed translation dictionaries.
/// </summary>
internal static partial class DictionaryTranslationCatalog
{
    [GeneratedRegex(@"\{\d+(?::[^}]+)?\}")]
    private static partial Regex PlaceholderRegex();

    private static readonly object[] DummyFormatArgs = Enumerable.Range(0, 16).Cast<object>().ToArray();

    public static T GetOrFallback<T>(IReadOnlyDictionary<string, T> catalog, string? language)
    {
        if (LanguageCatalog.TryNormalize(language, out string normalized) && catalog.TryGetValue(normalized, out var value))
            return value;
        return catalog["en-GB"];
    }

    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Load(string section)
    {
        var catalog = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? source = null;
        HashSet<string>? sourceKeys = null;
        foreach (string language in LanguageCatalog.Languages)
        {
            var text = LanguageCatalog.GetSection(language, section).Deserialize<Dictionary<string, string>>();
            if (text is null || text.Count == 0 || text.Any(pair => string.IsNullOrWhiteSpace(pair.Value)))
                throw new InvalidDataException($"Translation catalog '{section}' is incomplete for '{language}'.");
            if (source is null)
            {
                source = text;
                sourceKeys = source.Keys.ToHashSet(StringComparer.Ordinal);
            }
            else if (!sourceKeys!.SetEquals(text.Keys))
            {
                throw new InvalidDataException($"Translation keys in '{section}' do not match baseline for '{language}'.");
            }
            foreach (var (key, value) in text)
            {
                string sourceValue = source[key];
                if (!sourceValue.Contains('{') && !value.Contains('{') && !value.Contains('}'))
                    continue;

                var expected = PlaceholderRegex().Matches(sourceValue).Select(m => m.Value).Order();
                var actual = PlaceholderRegex().Matches(value).Select(m => m.Value).Order();
                if (!expected.SequenceEqual(actual))
                    throw new InvalidDataException($"Format placeholders in '{section}' do not match baseline: {language}/{key}.");
                _ = string.Format(CultureInfo.InvariantCulture, value, DummyFormatArgs);
            }
            catalog.Add(language, text.ToFrozenDictionary(StringComparer.Ordinal));
        }
        return catalog.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }
}
