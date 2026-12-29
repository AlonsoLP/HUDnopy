// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Localization/LanguageCatalog.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Embedded JSON language resource loader and supported-locale registry.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace HUDnopy.Localization;

/// <summary>
/// Embedded JSON language resource loader and supported-locale registry.
/// </summary>
internal static class LanguageCatalog
{
    public static IReadOnlyList<string> Languages { get; } =
        Array.AsReadOnly(new[] { "en-GB", "es-ES", "fr-FR", "de-DE", "ru-RU", "pt-BR" });

    private static readonly FrozenDictionary<string, CultureInfo> Cultures =
        Languages.ToFrozenDictionary(
            lang => lang,
            CultureInfo.GetCultureInfo,
            StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> FastNormalizedMap =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["en-GB"] = "en-GB", ["en"] = "en-GB",
            ["es-ES"] = "es-ES", ["es"] = "es-ES",
            ["fr-FR"] = "fr-FR", ["fr"] = "fr-FR",
            ["de-DE"] = "de-DE", ["de"] = "de-DE",
            ["ru-RU"] = "ru-RU", ["ru"] = "ru-RU",
            ["pt-BR"] = "pt-BR", ["pt"] = "pt-BR"
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlyDictionary<string, JsonElement> Documents = Load();

    public static bool TryNormalize(string? language, out string normalized)
    {
        if (string.IsNullOrEmpty(language))
        {
            normalized = "";
            return false;
        }

        if (FastNormalizedMap.TryGetValue(language, out string? fast))
        {
            normalized = fast;
            return true;
        }

        string clean = language.Trim().Replace('_', '-');
        if (FastNormalizedMap.TryGetValue(clean, out fast))
        {
            normalized = fast;
            return true;
        }

        if (clean.Length > 2 && clean[2] == '-' && FastNormalizedMap.TryGetValue(clean[..2], out fast))
        {
            normalized = fast;
            return true;
        }

        normalized = "";
        return false;
    }

    public static string ResolveOrDefault(string? language) =>
        TryNormalize(language, out string normalized) ? normalized : "en-GB";

    public static CultureInfo GetCulture(string? language) =>
        Cultures[ResolveOrDefault(language)];

    public static JsonElement GetSection(string language, string section)
    {
        ArgumentNullException.ThrowIfNull(language);
        if (!Documents.TryGetValue(language, out var document))
            throw new ArgumentException($"Unsupported language: {language}", nameof(language));
        if (!document.TryGetProperty(section, out var value) || value.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"Missing section '{section}' in language catalog '{language}'.");
        return value;
    }

    private static IReadOnlyDictionary<string, JsonElement> Load()
    {
        var documents = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (string language in Languages)
        {
            string resourceName = $"HUDnopy.Resources.Languages.{language}.json";
            using Stream stream = typeof(LanguageCatalog).Assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidDataException($"Translation catalog not found for '{language}'.");
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"Language catalog '{language}' is not a JSON object.");
            documents.Add(language, document.RootElement.Clone());
        }
        return documents.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }
}
