// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Models/HeaderTelemetry.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Compact telemetry header projection shared between desktop and web interfaces.
// -----------------------------------------------------------------------------

using System.Globalization;
using HUDnopy.Localization;

namespace HUDnopy.Models;

/// <summary>
/// Compact telemetry header projection shared between desktop and web interfaces.
/// </summary>
public sealed record HeaderModule(
    string Id,
    string Label,
    string Value,
    bool Enabled,
    string? GaugeKind = null,
    double Percent = 0,
    bool SecondaryActive = false,
    string? ModeTag = null);

public static class HeaderTelemetry
{
    public static readonly string[] Ids =
    [
        "system", "credits", "hullShield", "fuel", "cargo", "pips",
        "location", "route", "jumps", "target", "missions", "unsold", "utcClock", "radio"
    ];

    public static IReadOnlyList<HeaderModule> Present(
        ShipState state,
        AppConfig config,
        string language,
        string? radioNowPlaying = null)
    {
        var dashboard = DashboardTranslations.ForLanguage(language);
        var flight = FlightTranslations.ForLanguage(language);
        var culture = CultureInfo.GetCultureInfo(language);
        bool hasSession = state.CommanderName != "CMDR DESCONOCIDO";
        string number(double value) => value.ToString("0.0", culture);

        double fuelPct = state.HasFuelCapacity && state.FuelMax > 0
            ? Math.Clamp(state.FuelMain / state.FuelMax * 100, 0, 100)
            : 0;
        string fuel = state.HasFuelCapacity && state.FuelMax > 0
            ? $"{number(state.FuelMain)} / {number(state.FuelMax)} T ({number(fuelPct)}%)"
            : state.HasStatusTelemetry ? $"{number(state.FuelMain)} T ({dashboard["capacityUnconfirmed"]})" : "---";

        double hullPct = state.HasHullTelemetry && double.IsFinite(state.HullHealth)
            ? Math.Clamp(state.HullHealth, 0, 100)
            : 0;
        string hullText = state.HasHullTelemetry ? $"{number(hullPct)}%" : "---";
        string shield = !state.HasShieldTelemetry ? "---"
            : state.HasLoadoutTelemetry && !state.HasShieldGenerator ? flight["noGenerator"]
            : state.ShieldsUp ? flight["shieldUp"] : flight["shieldDown"];
        string hullShieldSummary = $"{dashboard["hull"]}: {hullText} · {flight["shield"]}: {shield}";
        string modeTag = state.InSRV ? "SRV" : (state.OnFoot ? "FOOT" : "SHIP");

        double cargoPct = state.CargoCapacity > 0
            ? Math.Clamp(state.CargoUsed / (double)state.CargoCapacity * 100.0, 0, 100)
            : 0;
        string cargoSummary = state.CargoCapacity > 0
            ? $"{state.CargoUsed} / {state.CargoCapacity} T ({cargoPct:0}%)"
            : hasSession ? $"{state.CargoUsed} T" : "---";

        string pipSysLbl = dashboard["pipSys"];
        string pipEngLbl = dashboard["pipEng"];
        string pipWepLbl = dashboard["pipWep"];
        string pipsSummary = state.HasStatusTelemetry
            ? $"{pipSysLbl} {state.PipsSys:0.#} · {pipEngLbl} {state.PipsEng:0.#} · {pipWepLbl} {state.PipsWep:0.#}"
            : "---";
        string pipsData = string.Create(CultureInfo.InvariantCulture,
            $"{Math.Clamp(state.PipsSys, 0, 4):0.#}|{Math.Clamp(state.PipsEng, 0, 4):0.#}|{Math.Clamp(state.PipsWep, 0, 4):0.#}|{pipSysLbl}|{pipEngLbl}|{pipWepLbl}");

        string location = !string.IsNullOrEmpty(state.StationName) ? state.StationName
            : !string.IsNullOrEmpty(state.BodyName) ? state.BodyName
            : hasSession ? dashboard["deepSpace"] : "---";
        int currentRouteIdx = -1;
        if (!string.IsNullOrWhiteSpace(state.CurrentSystem))
        {
            currentRouteIdx = state.NavRoute.FindIndex(waypoint =>
                string.Equals(waypoint.StarSystem, state.CurrentSystem, StringComparison.OrdinalIgnoreCase));
        }
        if (currentRouteIdx < 0)
            currentRouteIdx = state.NavRoute.FindIndex(static waypoint => waypoint.IsCurrentSystem);

        int remainingJumps = state.NavRoute.Count == 0
            ? 0
            : (currentRouteIdx >= 0 ? Math.Max(0, state.NavRoute.Count - 1 - currentRouteIdx) : state.NavRoute.Count);
        string route = remainingJumps > 0
            ? state.NavRoute[^1].StarSystem
            : "---";
        string jumpsText = remainingJumps > 0 ? remainingJumps.ToString(culture) : "---";

        string targetText = "---";
        if (state.CurrentTarget is { } tgt &&
            (!string.IsNullOrWhiteSpace(tgt.PilotName) || !string.IsNullOrWhiteSpace(tgt.Ship)))
        {
            string main = !string.IsNullOrWhiteSpace(tgt.PilotName) && !string.IsNullOrWhiteSpace(tgt.Ship)
                ? $"{tgt.PilotName} ({tgt.Ship})"
                : (!string.IsNullOrWhiteSpace(tgt.PilotName) ? tgt.PilotName : tgt.Ship);
            targetText = !string.IsNullOrWhiteSpace(tgt.LegalStatus)
                ? $"{main} · {tgt.LegalStatus}"
                : main;
        }

        string missionsText = hasSession ? state.ActiveMissions.Count.ToString(culture) : "---";

        long unsoldTotal = Math.Max(0, state.UnsoldCartographyCredits) + Math.Max(0, state.UnsoldExobiologyCredits);
        string unsoldText = !hasSession ? "---"
            : unsoldTotal >= 1_000_000_000 ? $"{(unsoldTotal / 1_000_000_000.0).ToString("0.0", culture)} B CR"
            : unsoldTotal >= 1_000_000 ? $"{(unsoldTotal / 1_000_000.0).ToString("0.0", culture)} M CR"
            : unsoldTotal >= 1_000 ? $"{(unsoldTotal / 1_000.0).ToString("0.#", culture)} K CR"
            : $"{unsoldTotal.ToString("N0", culture)} CR";

        string utcClockText = $"{DateTime.UtcNow:HH:mm} UTC";
        string radioText = !string.IsNullOrWhiteSpace(radioNowPlaying) ? $"📻 {radioNowPlaying}" : "---";

        bool hullShieldEnabled = config.HeaderModules.Contains("hullShield", StringComparer.Ordinal)
            || config.HeaderModules.Contains("hull", StringComparer.Ordinal)
            || config.HeaderModules.Contains("shield", StringComparer.Ordinal);

        return
        [
            new HeaderModule("system", dashboard["currentSystem"], state.CurrentSystem,
                config.HeaderModules.Contains("system", StringComparer.Ordinal)),
            new HeaderModule("credits", dashboard["credits"], hasSession ? $"{state.Credits.ToString("N0", culture)} CR" : "--- CR",
                config.HeaderModules.Contains("credits", StringComparer.Ordinal)),
            new HeaderModule("hullShield", dashboard["hullShield"], hullShieldSummary, hullShieldEnabled,
                GaugeKind: "hullShield", Percent: hullPct, SecondaryActive: state.HasShieldTelemetry && state.ShieldsUp, ModeTag: modeTag),
            new HeaderModule("fuel", dashboard["fuel"], fuel,
                config.HeaderModules.Contains("fuel", StringComparer.Ordinal),
                GaugeKind: "fuel", Percent: fuelPct, SecondaryActive: state.HasFuelCapacity && state.FuelMax > 0),
            new HeaderModule("cargo", dashboard["headerCargo"], cargoSummary,
                config.HeaderModules.Contains("cargo", StringComparer.Ordinal),
                GaugeKind: "cargo", Percent: cargoPct, SecondaryActive: state.CargoCapacity > 0),
            new HeaderModule("pips", dashboard["headerPips"], pipsSummary,
                config.HeaderModules.Contains("pips", StringComparer.Ordinal),
                GaugeKind: "pips", Percent: 0, SecondaryActive: state.HasStatusTelemetry, ModeTag: pipsData),
            new HeaderModule("location", dashboard["currentLocation"], location,
                config.HeaderModules.Contains("location", StringComparer.Ordinal)),
            new HeaderModule("route", dashboard["destination"], route,
                config.HeaderModules.Contains("route", StringComparer.Ordinal)),
            new HeaderModule("jumps", dashboard["headerJumps"], jumpsText,
                config.HeaderModules.Contains("jumps", StringComparer.Ordinal)),
            new HeaderModule("target", dashboard["headerTarget"], targetText,
                config.HeaderModules.Contains("target", StringComparer.Ordinal)),
            new HeaderModule("missions", dashboard["headerMissions"], missionsText,
                config.HeaderModules.Contains("missions", StringComparer.Ordinal)),
            new HeaderModule("unsold", dashboard["headerUnsold"], unsoldText,
                config.HeaderModules.Contains("unsold", StringComparer.Ordinal)),
            new HeaderModule("utcClock", dashboard["headerUtcClock"], utcClockText,
                config.HeaderModules.Contains("utcClock", StringComparer.Ordinal)),
            new HeaderModule("radio", dashboard["headerRadio"], radioText,
                config.HeaderModules.Contains("radio", StringComparer.Ordinal))
        ];
    }
}
