// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Localization/DeckTranslations.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Localized labels and status messages for the control deck and keybindings.
// -----------------------------------------------------------------------------

using HUDnopy.Models;

namespace HUDnopy.Localization;

/// <summary>
/// Localized labels and status messages for the control deck and keybindings.
/// </summary>
internal sealed record DeckBindingView(
    string ActionId, string CategoryId, string Category, string DisplayName, string IconGlyph,
    string FormattedBind, bool IsAssigned, bool CanSimulate, string SourceDisplayName, string SourceCategory, string SourceFormattedBind);

internal static class DeckTranslations
{
    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Catalog =
        DictionaryTranslationCatalog.Load("deck");

    public static IReadOnlyDictionary<string, string> ForLanguage(string language) =>
        DictionaryTranslationCatalog.GetOrFallback(Catalog, language);

    public static string Category(string category, string language)
    {
        string? key = category switch
        {
            "Vuelo y Navegación" => "categoryFlight",
            "Sistemas de Nave" => "categorySystems",
            "Combate y Defensas" => "categoryCombat",
            "Energía (Pips)" => "categoryPower",
            "Paneles e Interfaz" => "categoryPanels",
            "Vehículo SRV" => "categorySrv",
            "A Pie (Odyssey)" => "categoryOnFoot",
            "DSS y Caza (SLF)" => "categoryDssSlf",
            "Macros Tácticas" => "categoryMacros",
            "Otros Controles del Juego" => "categoryOther",
            _ => null
        };
        return key is null ? category : ForLanguage(language)[key];
    }

    public static DeckBindingView Present(GameBinding binding, string language)
    {
        var text = ForLanguage(language);
        string formatted = binding.FormattedBind;
        bool assigned = formatted != "Sin asignar";
        bool canSimulate =
            (string.Equals(binding.PrimaryDevice, "Keyboard", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(binding.PrimaryKey)) ||
            (string.Equals(binding.SecondaryDevice, "Keyboard", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(binding.SecondaryKey)) ||
            string.Equals(binding.PrimaryDevice, "Macro", StringComparison.OrdinalIgnoreCase);
        string display = text.TryGetValue("action." + binding.ActionId, out string? translated) ? translated : binding.DisplayName;
        return new DeckBindingView(binding.ActionId, binding.Category, Category(binding.Category, language),
            display, binding.IconGlyph, assigned ? formatted : text["unassigned"], assigned, canSimulate,
            binding.DisplayName, binding.Category, formatted);
    }
}
