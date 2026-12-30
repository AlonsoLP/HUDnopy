// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/TacticalAndSurvival/EmergencyRescueService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Builds ready-to-paste Fuel Rats and Hull Seals distress reports
//              from live telemetry, including Code Red O2 safety warnings.
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Evaluates live ship fuel, hull, and canopy state to generate standardized Fuel Rats
/// and Hull Seals rescue request payloads for one-click clipboard copy.
/// </summary>
public static class EmergencyRescueService
{
    public static EmergencyRescueSnapshot BuildSnapshot(
        ShipState state,
        CanopyBreachSnapshot? canopy = null,
        string? language = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        var ops = OperationsTranslations.ForLanguage(string.IsNullOrWhiteSpace(language) ? "en-GB" : language);

        string cmdr = string.IsNullOrWhiteSpace(state.CommanderName) ? "Unknown CMDR" : state.CommanderName.Trim();
        string system = string.IsNullOrWhiteSpace(state.CurrentSystem) || state.CurrentSystem == "---"
            ? "Unknown System"
            : state.CurrentSystem.Trim();
        string body = string.IsNullOrWhiteSpace(state.BodyName)
            ? (string.IsNullOrWhiteSpace(state.ApproachBodyName) ? "Deep Space / Main Star" : state.ApproachBodyName.Trim())
            : state.BodyName.Trim();
        string gameMode = state.IsOdyssey ? "PC Live (Odyssey 4.0)" : "PC Live (Horizons 4.0)";

        double safeFuelMain = double.IsFinite(state.FuelMain) ? Math.Max(0.0, state.FuelMain) : 0.0;
        double safeFuelMax = double.IsFinite(state.FuelMax) ? Math.Max(0.0, state.FuelMax) : 0.0;
        double safeFuelReservoir = double.IsFinite(state.FuelReservoir) ? Math.Max(0.0, state.FuelReservoir) : 0.0;
        double safeHullHealth = double.IsFinite(state.HullHealth) ? state.HullHealth : 100.0;

        bool hasFuel = state.HasFuelTelemetry && safeFuelMax > 0;
        double fuelPct = hasFuel
            ? Math.Round(Math.Clamp(safeFuelMain / safeFuelMax * 100.0, 0.0, 100.0), 1)
            : 100.0;
        double hullPct = state.HasHullTelemetry
            ? Math.Round(Math.Clamp(safeHullHealth, 0.0, 100.0), 1)
            : 100.0;

        bool fuelEmpty = hasFuel && safeFuelMain <= 0.01 && safeFuelReservoir <= 0.05;
        bool fuelLow = hasFuel && fuelPct <= 5.0;
        bool hullCrit = state.HasHullTelemetry && hullPct < 20.0;
        bool isCodeRed = state.CockpitBreached || fuelEmpty;
        bool isDistress = isCodeRed || fuelLow || hullCrit;

        var fmtCulture = string.IsNullOrWhiteSpace(language) ? CultureInfo.InvariantCulture : LanguageCatalog.GetCulture(language);
        string reason = isCodeRed
            ? (state.CockpitBreached ? ops["rescueCodeRedCanopy"] : ops["rescueCodeRedFuelO2"])
            : (hullCrit
                ? string.Format(fmtCulture, ops["rescueCritHullFmt"], hullPct.ToString("0.#", fmtCulture))
                : (fuelLow
                    ? string.Format(fmtCulture, ops["rescueCritFuelFmt"], fuelPct.ToString("0.#", fmtCulture))
                    : ops["webSurvivalStandby"]));

        string o2Display = state.CockpitBreached
            ? (canopy is { Active: true }
                ? $"{canopy.RemainingDisplay} (Grade {canopy.LifeSupportGrade}, Synth x{canopy.SynthesisChargesAvailable})"
                : "EMERGENCY O2 ACTIVE")
            : "Normal (Canopy Intact)";

        string codeRedNotice = isCodeRed
            ? "⚠ CODE RED — LOG TO MAIN MENU IMMEDIATELY TO PAUSE O2! | "
            : "";

        string fuelRatsText = string.Create(
            CultureInfo.InvariantCulture,
            $"{codeRedNotice}CMDR: {cmdr} | System: {system} | Body: {body} | Mode: {gameMode} | Fuel: {safeFuelMain:0.0}/{safeFuelMax:0.0}t ({fuelPct:0.#}%) | Canopy: {o2Display}");

        string hullSealsText = string.Create(
            CultureInfo.InvariantCulture,
            $"CMDR: {cmdr} | System: {system} | Nearest Body: {body} | Mode: {gameMode} | Hull: {hullPct:0.#}% | Canopy Breached: {(state.CockpitBreached ? "YES" : "NO")} | Life Support / O2: {o2Display}");

        return new EmergencyRescueSnapshot(
            IsDistress: isDistress,
            DistressReason: reason,
            IsCodeRed: isCodeRed,
            CommanderName: cmdr,
            StarSystem: system,
            NearestBody: body,
            GameMode: gameMode,
            HullPercent: hullPct,
            FuelPercent: fuelPct,
            CanopyBreached: state.CockpitBreached,
            OxygenRemainingDisplay: o2Display,
            FuelRatsText: fuelRatsText,
            HullSealsText: hullSealsText);
    }
}
