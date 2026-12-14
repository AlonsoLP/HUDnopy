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
    [GeneratedRegex(@"\{(\d+)(?:,-?\d+)?(?::[^}]+)?\}")]
    private static partial Regex PlaceholderRegex();

    internal static string StripEscapedBraces(string value) =>
        value.Replace("{{", "", StringComparison.Ordinal).Replace("}}", "", StringComparison.Ordinal);

    private static readonly object[] DummyFormatArgs = Enumerable.Range(0, 16).Cast<object>().ToArray();

    public static T GetOrFallback<T>(IReadOnlyDictionary<string, T> catalog, string? language)
    {
        if (LanguageCatalog.TryNormalize(language, out string normalized) && catalog.TryGetValue(normalized, out var value))
            return value;
        return catalog["en-GB"];
    }

    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Load(
        string section,
        IReadOnlyCollection<string>? requiredKeys = null) =>
        LoadCore(section, requiredKeys, requiredKeyPlaceholders: null);

    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Load(
        string section,
        IReadOnlyDictionary<string, int> requiredKeyPlaceholders)
    {
        ArgumentNullException.ThrowIfNull(requiredKeyPlaceholders);
        return LoadCore(section, requiredKeyPlaceholders.Keys as IReadOnlyCollection<string> ?? requiredKeyPlaceholders.Keys.ToArray(), requiredKeyPlaceholders);
    }

    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> LoadCore(
        string section,
        IReadOnlyCollection<string>? requiredKeys,
        IReadOnlyDictionary<string, int>? requiredKeyPlaceholders)
    {
        var catalog = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? source = null;
        HashSet<string>? sourceKeys = null;

        foreach (string language in LanguageCatalog.Languages)
        {
            var text = LanguageCatalog.GetSection(language, section).Deserialize<Dictionary<string, string>>();
            if (text is null || text.Count == 0 || text.Any(pair => string.IsNullOrWhiteSpace(pair.Value)))
                throw new InvalidDataException($"Translation catalog '{section}' is incomplete for '{language}'.");

            if (requiredKeys is not null &&
                (text.Count != requiredKeys.Count ||
                 requiredKeys.Any(key => !text.TryGetValue(key, out string? value) || string.IsNullOrWhiteSpace(value))))
            {
                throw new InvalidDataException($"Translation catalog '{section}' does not match required keys for '{language}'.");
            }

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
                if (sourceValue.Contains('{') || sourceValue.Contains('}') || value.Contains('{') || value.Contains('}'))
                {
                    var expected = PlaceholderRegex().Matches(StripEscapedBraces(sourceValue))
                        .Select(m => m.Value).Order();
                    var actualMatches = PlaceholderRegex().Matches(StripEscapedBraces(value));
                    HashSet<int>? actualIndices = requiredKeyPlaceholders is not null ? new HashSet<int>() : null;
                    if (actualIndices is not null)
                    {
                        foreach (Match match in actualMatches)
                        {
                            if (int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int idx))
                                actualIndices.Add(idx);
                        }
                    }
                    var actual = actualMatches.Select(m => m.Value).Order();
                    if (!expected.SequenceEqual(actual))
                        throw new InvalidDataException($"Format placeholders in '{section}' do not match baseline: {language}/{key}.");
                    try
                    {
                        _ = string.Format(CultureInfo.InvariantCulture, value, DummyFormatArgs);
                    }
                    catch (FormatException exception)
                    {
                        throw new InvalidDataException($"Invalid format template in '{section}': {language}/{key}.", exception);
                    }

                    if (requiredKeyPlaceholders is not null &&
                        requiredKeyPlaceholders.TryGetValue(key, out int expectedCount) &&
                        expectedCount > 0)
                    {
                        for (int i = 0; i < expectedCount; i++)
                        {
                            if (!actualIndices!.Contains(i))
                                throw new InvalidDataException($"Missing format placeholder {i} for '{key}' in '{section}' ({language}).");
                        }
                        try
                        {
                            _ = string.Format(CultureInfo.InvariantCulture, value, Enumerable.Repeat<object>(1d, expectedCount).ToArray());
                        }
                        catch (FormatException exception)
                        {
                            throw new InvalidDataException($"Invalid format template for '{key}' in '{section}' ({language}).", exception);
                        }
                    }
                }
                else if (requiredKeyPlaceholders is not null &&
                         requiredKeyPlaceholders.TryGetValue(key, out int expectedCount) &&
                         expectedCount > 0)
                {
                    throw new InvalidDataException($"Missing format placeholder 0 for '{key}' in '{section}' ({language}).");
                }
            }

            catalog.Add(language, text.ToFrozenDictionary(StringComparer.Ordinal));
        }

        return catalog.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }
}
