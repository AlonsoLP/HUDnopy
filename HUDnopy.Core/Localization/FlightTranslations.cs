// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Localization/FlightTranslations.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Localized labels for flight telemetry, navigation, and Fleet Carrier views.
// -----------------------------------------------------------------------------

using HUDnopy.Models;

namespace HUDnopy.Localization;

/// <summary>
/// Localized labels for flight telemetry, navigation, and Fleet Carrier views.
/// </summary>
internal static class FlightTranslations
{
    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Catalog =
        DictionaryTranslationCatalog.Load("flight");

    public static IReadOnlyDictionary<string, string> ForLanguage(string language) =>
        DictionaryTranslationCatalog.GetOrFallback(Catalog, language);

    private const uint KnownFlags2Mask = 0x003FFFFFu;

    public static string OnFootStatus(ShipState state, string language)
    {
        var text = ForLanguage(language);
        if ((state.RawFlags2 & KnownFlags2Mask) == 0)
            return text["noFootStatus"];

        var statuses = new List<string>();
        void Add(bool active, string key) { if (active) statuses.Add(text[key]); }
        Add(state.OnFoot, "onFoot");
        Add(state.InTaxi, "taxi");
        Add(state.InMulticrew, "multicrew");
        Add(state.OnFootInStation, "inStation");
        Add(state.OnFootOnPlanet, "onPlanet");
        Add(state.AimDownSight, "aiming");
        Add(state.LowOxygen, "lowOxygen");
        Add(state.LowHealth, "lowHealth");
        Add(state.VeryCold, "veryCold");
        Add(state.Cold && !state.VeryCold, "cold");
        Add(state.VeryHot, "veryHot");
        Add(state.Hot && !state.VeryHot, "hot");
        Add(state.GlideMode, "gliding");
        Add(state.OnFootInHangar, "hangar");
        Add(state.OnFootSocialSpace, "social");
        Add(state.OnFootExterior, "exterior");
        Add(state.BreathableAtmosphere, "breathable");
        Add(state.TelepresenceMulticrew, "telepresence");
        Add(state.PhysicalMulticrew, "physicalCrew");
        Add(state.FsdHyperdriveCharging, "charging");
        Add(state.SupercruiseOverdriveActive, "sco");
        Add(state.SupercruiseAssistActive, "assist");
        return statuses.Count == 0 ? text["noFootStatus"] : string.Join(" · ", statuses);
    }
}
