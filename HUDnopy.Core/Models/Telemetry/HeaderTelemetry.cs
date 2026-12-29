// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Telemetry/HeaderTelemetry.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Compact telemetry header projection shared between desktop and web interfaces.
// -----------------------------------------------------------------------------

using System.Collections.Frozen;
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

    public static readonly FrozenSet<string> ValidIds = Ids.ToFrozenSet(StringComparer.Ordinal);

    [Flags]
    private enum HeaderModuleMask : uint
    {
        None = 0,
        System = 1 << 0,
        Credits = 1 << 1,
        HullShield = 1 << 2,
        Fuel = 1 << 3,
        Cargo = 1 << 4,
        Pips = 1 << 5,
        Location = 1 << 6,
        Route = 1 << 7,
        Jumps = 1 << 8,
        Target = 1 << 9,
        Missions = 1 << 10,
        Unsold = 1 << 11,
        UtcClock = 1 << 12,
        Radio = 1 << 13
    }

    private static HeaderModuleMask BuildEnabledMask(List<string>? configuredModules)
    {
        if (configuredModules is null || configuredModules.Count == 0)
            return HeaderModuleMask.None;

        var mask = HeaderModuleMask.None;
        foreach (string id in configuredModules)
        {
            mask |= id switch
            {
                "system" => HeaderModuleMask.System,
                "credits" => HeaderModuleMask.Credits,
                "hullShield" or "hull" or "shield" => HeaderModuleMask.HullShield,
                "fuel" => HeaderModuleMask.Fuel,
                "cargo" => HeaderModuleMask.Cargo,
                "pips" => HeaderModuleMask.Pips,
                "location" => HeaderModuleMask.Location,
                "route" => HeaderModuleMask.Route,
                "jumps" => HeaderModuleMask.Jumps,
                "target" => HeaderModuleMask.Target,
                "missions" => HeaderModuleMask.Missions,
                "unsold" => HeaderModuleMask.Unsold,
                "utcClock" => HeaderModuleMask.UtcClock,
                "radio" => HeaderModuleMask.Radio,
                _ => HeaderModuleMask.None
            };
        }
        return mask;
    }

    public static IReadOnlyList<HeaderModule> Present(
        ShipState state,
        AppConfig config,
        string language,
        string? radioNowPlaying = null,
        bool onlyEnabled = false)
    {
        var enabled = BuildEnabledMask(config.HeaderModules);
        bool Need(HeaderModuleMask flag) => !onlyEnabled || (enabled & flag) != 0;

        var dashboard = DashboardTranslations.ForLanguage(language);
        var flight = FlightTranslations.ForLanguage(language);
        var culture = LanguageCatalog.GetCulture(language);
        bool hasSession = state.CommanderName != "CMDR DESCONOCIDO";
        string number(double value) => value.ToString("0.0", culture);

        var modules = new List<HeaderModule>(14);

        if (Need(HeaderModuleMask.System))
        {
            modules.Add(new HeaderModule(
                "system",
                dashboard["currentSystem"],
                state.CurrentSystem,
                (enabled & HeaderModuleMask.System) != 0));
        }

        if (Need(HeaderModuleMask.Credits))
        {
            modules.Add(new HeaderModule(
                "credits",
                dashboard["credits"],
                hasSession ? $"{state.Credits.ToString("N0", culture)} CR" : "--- CR",
                (enabled & HeaderModuleMask.Credits) != 0));
        }

        if (Need(HeaderModuleMask.HullShield))
        {
            double hullPct = state.HasHullTelemetry && double.IsFinite(state.HullHealth)
                ? Math.Clamp(state.HullHealth, 0, 100)
                : 0;
            string hullText = state.HasHullTelemetry ? $"{number(hullPct)}%" : "---";
            string shield = !state.HasShieldTelemetry ? "---"
                : state.HasLoadoutTelemetry && !state.HasShieldGenerator ? flight["noGenerator"]
                : state.ShieldsUp ? flight["shieldUp"] : flight["shieldDown"];
            string hullShieldSummary = $"{dashboard["hull"]}: {hullText} · {flight["shield"]}: {shield}";
            string modeTag = state.InSRV ? "SRV" : (state.OnFoot ? "FOOT" : "SHIP");

            modules.Add(new HeaderModule(
                "hullShield",
                dashboard["hullShield"],
                hullShieldSummary,
                (enabled & HeaderModuleMask.HullShield) != 0,
                GaugeKind: "hullShield",
                Percent: hullPct,
                SecondaryActive: state.HasShieldTelemetry && state.ShieldsUp,
                ModeTag: modeTag));
        }

        if (Need(HeaderModuleMask.Fuel))
        {
            bool finiteMain = double.IsFinite(state.FuelMain);
            bool finiteMax = double.IsFinite(state.FuelMax);
            double safeMain = finiteMain ? Math.Max(0, state.FuelMain) : 0;
            double fuelPct = finiteMain && finiteMax && state.HasFuelCapacity && state.FuelMax > 0
                ? Math.Clamp(safeMain / state.FuelMax * 100, 0, 100)
                : 0;
            string fuel = finiteMain && finiteMax && state.HasFuelCapacity && state.FuelMax > 0
                ? $"{number(safeMain)} / {number(state.FuelMax)} T ({number(fuelPct)}%)"
                : state.HasStatusTelemetry && finiteMain ? $"{number(safeMain)} T ({dashboard["capacityUnconfirmed"]})" : "---";

            modules.Add(new HeaderModule(
                "fuel",
                dashboard["fuel"],
                fuel,
                (enabled & HeaderModuleMask.Fuel) != 0,
                GaugeKind: "fuel",
                Percent: fuelPct,
                SecondaryActive: finiteMax && state.HasFuelCapacity && state.FuelMax > 0));
        }

        if (Need(HeaderModuleMask.Cargo))
        {
            double cargoPct = state.CargoCapacity > 0
                ? Math.Clamp(state.CargoUsed / (double)state.CargoCapacity * 100.0, 0, 100)
                : 0;
            string cargoSummary = state.CargoCapacity > 0
                ? string.Create(culture, $"{state.CargoUsed} / {state.CargoCapacity} T ({cargoPct:0}%)")
                : hasSession ? string.Create(culture, $"{state.CargoUsed} T") : "---";

            modules.Add(new HeaderModule(
                "cargo",
                dashboard["headerCargo"],
                cargoSummary,
                (enabled & HeaderModuleMask.Cargo) != 0,
                GaugeKind: "cargo",
                Percent: cargoPct,
                SecondaryActive: state.CargoCapacity > 0));
        }

        if (Need(HeaderModuleMask.Pips))
        {
            string pipSysLbl = dashboard["pipSys"];
            string pipEngLbl = dashboard["pipEng"];
            string pipWepLbl = dashboard["pipWep"];
            double sysPip = double.IsFinite(state.PipsSys) ? Math.Clamp(state.PipsSys, 0, 4) : 0;
            double engPip = double.IsFinite(state.PipsEng) ? Math.Clamp(state.PipsEng, 0, 4) : 0;
            double wepPip = double.IsFinite(state.PipsWep) ? Math.Clamp(state.PipsWep, 0, 4) : 0;
            string pipsSummary = state.HasStatusTelemetry
                ? string.Create(culture, $"{pipSysLbl} {sysPip:0.#} · {pipEngLbl} {engPip:0.#} · {pipWepLbl} {wepPip:0.#}")
                : "---";
            string pipsData = string.Create(CultureInfo.InvariantCulture,
                $"{sysPip:0.#}|{engPip:0.#}|{wepPip:0.#}|{pipSysLbl}|{pipEngLbl}|{pipWepLbl}");

            modules.Add(new HeaderModule(
                "pips",
                dashboard["headerPips"],
                pipsSummary,
                (enabled & HeaderModuleMask.Pips) != 0,
                GaugeKind: "pips",
                Percent: 0,
                SecondaryActive: state.HasStatusTelemetry,
                ModeTag: pipsData));
        }

        if (Need(HeaderModuleMask.Location))
        {
            string location = !string.IsNullOrEmpty(state.StationName) ? state.StationName
                : !string.IsNullOrEmpty(state.BodyName) ? state.BodyName
                : hasSession ? dashboard["deepSpace"] : "---";

            modules.Add(new HeaderModule(
                "location",
                dashboard["currentLocation"],
                location,
                (enabled & HeaderModuleMask.Location) != 0));
        }

        if (Need(HeaderModuleMask.Route) || Need(HeaderModuleMask.Jumps))
        {
            int currentRouteIdx = -1;
            int fallbackCurrentIdx = -1;
            bool hasCurrentSys = !string.IsNullOrWhiteSpace(state.CurrentSystem);
            var routeList = state.NavRoute;
            for (int i = 0; i < routeList.Count; i++)
            {
                var waypoint = routeList[i];
                if (hasCurrentSys &&
                    string.Equals(waypoint.StarSystem, state.CurrentSystem, StringComparison.OrdinalIgnoreCase))
                {
                    currentRouteIdx = i;
                    break;
                }
                if (fallbackCurrentIdx < 0 && waypoint.IsCurrentSystem)
                    fallbackCurrentIdx = i;
            }
            if (currentRouteIdx < 0)
                currentRouteIdx = fallbackCurrentIdx;

            int remainingJumps = state.NavRoute.Count == 0
                ? 0
                : (currentRouteIdx >= 0
                    ? Math.Max(0, state.NavRoute.Count - 1 - currentRouteIdx)
                    : Math.Max(0, state.NavRoute.Count - 1));

            if (Need(HeaderModuleMask.Route))
            {
                string route = remainingJumps > 0
                    ? state.NavRoute[^1].StarSystem
                    : "---";
                modules.Add(new HeaderModule(
                    "route",
                    dashboard["destination"],
                    route,
                    (enabled & HeaderModuleMask.Route) != 0));
            }

            if (Need(HeaderModuleMask.Jumps))
            {
                string jumpsText = remainingJumps > 0 ? remainingJumps.ToString(culture) : "---";
                modules.Add(new HeaderModule(
                    "jumps",
                    dashboard["headerJumps"],
                    jumpsText,
                    (enabled & HeaderModuleMask.Jumps) != 0));
            }
        }

        if (Need(HeaderModuleMask.Target))
        {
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

            modules.Add(new HeaderModule(
                "target",
                dashboard["headerTarget"],
                targetText,
                (enabled & HeaderModuleMask.Target) != 0));
        }

        if (Need(HeaderModuleMask.Missions))
        {
            string missionsText = hasSession ? state.ActiveMissions.Count.ToString(culture) : "---";
            modules.Add(new HeaderModule(
                "missions",
                dashboard["headerMissions"],
                missionsText,
                (enabled & HeaderModuleMask.Missions) != 0));
        }

        if (Need(HeaderModuleMask.Unsold))
        {
            long unsoldTotal = Services.JournalEventHelpers.SaturatingAdd(
                state.UnsoldCartographyCredits,
                state.UnsoldExobiologyCredits,
                0,
                0);
            string unsoldText = !hasSession ? "---"
                : unsoldTotal >= 1_000_000_000 ? $"{(unsoldTotal / 1_000_000_000.0).ToString("0.0", culture)} B CR"
                : unsoldTotal >= 1_000_000 ? $"{(unsoldTotal / 1_000_000.0).ToString("0.0", culture)} M CR"
                : unsoldTotal >= 1_000 ? $"{(unsoldTotal / 1_000.0).ToString("0.#", culture)} K CR"
                : $"{unsoldTotal.ToString("N0", culture)} CR";

            modules.Add(new HeaderModule(
                "unsold",
                dashboard["headerUnsold"],
                unsoldText,
                (enabled & HeaderModuleMask.Unsold) != 0));
        }

        if (Need(HeaderModuleMask.UtcClock))
        {
            string utcClockText = string.Create(CultureInfo.InvariantCulture, $"{DateTime.UtcNow:HH:mm} UTC");
            modules.Add(new HeaderModule(
                "utcClock",
                dashboard["headerUtcClock"],
                utcClockText,
                (enabled & HeaderModuleMask.UtcClock) != 0));
        }

        if (Need(HeaderModuleMask.Radio))
        {
            string radioText = !string.IsNullOrWhiteSpace(radioNowPlaying) ? $"📻 {radioNowPlaying}" : "---";
            modules.Add(new HeaderModule(
                "radio",
                dashboard["headerRadio"],
                radioText,
                (enabled & HeaderModuleMask.Radio) != 0));
        }

        return modules;
    }
}
