// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/HardwareAndInput/HardwareTelemetrySnapshotBuilder.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Compact Stream Deck / Loupedeck / LED state DTO and SVG LCD
//              icon generator built directly from ShipState and AppConfig.
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Net;
using HUDnopy.Models;

namespace HUDnopy.Services;

public sealed record LedStatus(
    string Hex,
    byte R,
    byte G,
    byte B,
    string Pattern,
    string Reason);

public sealed record HardwareTelemetrySnapshot(
    string System,
    string Ship,
    int FuelPct,
    int HullPct,
    bool ShieldsUp,
    double PipsSys,
    double PipsEng,
    double PipsWep,
    bool LandingGear,
    bool Hardpoints,
    bool CargoScoop,
    bool Lights,
    bool NightVision,
    bool FlightAssistOff,
    bool SilentRunning,
    bool Supercruise,
    bool Overheating,
    bool InDanger,
    bool BeingInterdicted,
    bool Docked,
    bool Landed,
    int LandingPad,
    string TargetName,
    bool TargetWanted,
    string ExoSpecies,
    int ExoSamples,
    bool ExoCanSample,
    string LedColorHex,
    byte LedR,
    byte LedG,
    byte LedB,
    string LedPattern,
    string LedReason);

/// <summary>
/// Builds lightweight hardware snapshots (<c>/api/hardware/state</c>, <c>/ws/hardware</c>)
/// and live SVG LCD icons (<c>/api/hardware/icon/{key}.svg</c>).
/// </summary>
public static class HardwareTelemetrySnapshotBuilder
{
    public static LedStatus ResolveLedState(ShipState s, string? accentHex = null)
    {
        ArgumentNullException.ThrowIfNull(s);

        if (s.OverHeating || s.BeingInterdicted || s.IsInDanger)
            return FromHex("#FF1A1A", "blink_fast", "alert_critical");

        if (!s.ShieldsUp && s.InMainShip && !s.Docked && s.HasShieldTelemetry)
            return FromHex("#FF0055", "pulse", "shields_down");

        if (s.LandingGearDown || s.Docked || s.Landed)
            return FromHex("#FFB300", "solid", "landing");

        if (s.FsdJump || s.Supercruise)
            return FromHex("#2299FF", "sweep", "supercruise");

        if (s.HardpointsDeployed)
            return FromHex("#FF5500", "solid", "hardpoints");

        string fallbackHex = ConfigService.IsValidHexColor(accentHex, allowAlpha: false)
            ? accentHex!.Trim().ToUpperInvariant()
            : "#FF7100";
        return FromHex(fallbackHex, "solid", "normal");
    }

    public static HardwareTelemetrySnapshot Build(ShipState s, AppConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(cfg);
        return Build(s, cfg.ThemeAccentHex);
    }

    internal static HardwareTelemetrySnapshot Build(ShipState s, string? themeAccentHex)
    {
        ArgumentNullException.ThrowIfNull(s);

        int fuelPct = double.IsFinite(s.FuelMax) && s.FuelMax > 0 && double.IsFinite(s.FuelMain)
            ? (int)Math.Round(Math.Clamp(s.FuelMain / s.FuelMax * 100.0, 0, 100))
            : -1;
        int hullPct = -1;
        if (s.HasHullTelemetry && double.IsFinite(s.HullHealth))
        {
            double clampedHull = Math.Clamp(s.HullHealth, 0, 100);
            hullPct = clampedHull > 0 && clampedHull < 1 ? 1 : (int)Math.Floor(clampedHull);
        }
        var led = ResolveLedState(s, themeAccentHex);

        return new HardwareTelemetrySnapshot(
            System: string.IsNullOrWhiteSpace(s.CurrentSystem) ? "---" : s.CurrentSystem,
            Ship: !string.IsNullOrWhiteSpace(s.ShipName) ? s.ShipName : (s.ShipType ?? "---"),
            FuelPct: fuelPct,
            HullPct: hullPct,
            ShieldsUp: s.ShieldsUp,
            PipsSys: s.PipsSys,
            PipsEng: s.PipsEng,
            PipsWep: s.PipsWep,
            LandingGear: s.LandingGearDown,
            Hardpoints: s.HardpointsDeployed,
            CargoScoop: s.CargoScoopDeployed,
            Lights: s.LightsOn,
            NightVision: s.NightVision,
            FlightAssistOff: s.FlightAssistOff,
            SilentRunning: s.SilentRunning,
            Supercruise: s.Supercruise,
            Overheating: s.OverHeating,
            InDanger: s.IsInDanger,
            BeingInterdicted: s.BeingInterdicted,
            Docked: s.Docked,
            Landed: s.Landed,
            LandingPad: s.AssignedLandingPad ?? 0,
            TargetName: s.CurrentTarget?.Ship ?? "",
            TargetWanted: s.CurrentTarget?.IsWanted == true,
            ExoSpecies: s.ExobiologyTracker?.Species ?? "",
            ExoSamples: s.ExobiologyTracker?.SamplesCollected ?? 0,
            ExoCanSample: s.ExobiologyTracker?.CanSampleNext == true,
            LedColorHex: led.Hex,
            LedR: led.R,
            LedG: led.G,
            LedB: led.B,
            LedPattern: led.Pattern,
            LedReason: led.Reason);
    }

    public static string BuildSvgIcon(string key, HardwareTelemetrySnapshot snap)
    {
        ArgumentNullException.ThrowIfNull(snap);
        string k = (key ?? "").Trim().ToLowerInvariant();
        if (k.EndsWith(".svg", StringComparison.Ordinal))
            k = k[..^4];

        (string label, string val, string accent) = k switch
        {
            "pips" => ("PIPS", string.Create(CultureInfo.InvariantCulture, $"{snap.PipsSys:0.#}/{snap.PipsEng:0.#}/{snap.PipsWep:0.#}"), "#FF9E2C"),
            "fuel" => ("FUEL", snap.FuelPct >= 0 ? $"{snap.FuelPct}%" : "---", snap.FuelPct is >= 0 and < 25 ? "#FF2A2A" : "#38BDF8"),
            "hull" => ("HULL", snap.HullPct >= 0 ? $"{snap.HullPct}%" : "---", snap.HullPct is >= 0 and < 40 ? "#FF2A2A" : "#34D399"),
            "gear" => ("GEAR", snap.LandingGear ? "DOWN" : "UP", snap.LandingGear ? "#FFB300" : "#64748B"),
            "hardpoints" => ("WEPS", snap.Hardpoints ? "OUT" : "STOWED", snap.Hardpoints ? "#FF5500" : "#64748B"),
            "shields" => ("SHD", snap.ShieldsUp ? "UP" : "DOWN", snap.ShieldsUp ? "#38BDF8" : "#FF0055"),
            "heat" => ("THERM", snap.Overheating ? "ALERT" : "NOM", snap.Overheating ? "#FF1A1A" : "#22C55E"),
            "pad" => ("PAD", snap.LandingPad > 0 ? $"#{snap.LandingPad}" : "---", snap.LandingPad > 0 ? "#FFB300" : "#64748B"),
            _ => ("LED", snap.LedReason.ToUpperInvariant(), snap.LedColorHex)
        };

        string escLabel = WebUtility.HtmlEncode(label);
        string escVal = WebUtility.HtmlEncode(val);
        string escAccent = WebUtility.HtmlEncode(accent);

        return $"""
        <svg xmlns="http://www.w3.org/2000/svg" width="144" height="144" viewBox="0 0 144 144">
          <rect width="144" height="144" rx="18" fill="#0B1018" stroke="{escAccent}" stroke-width="5"/>
          <text x="72" y="48" text-anchor="middle" font-family="Segoe UI, Arial, sans-serif" font-size="22" font-weight="700" fill="{escAccent}">{escLabel}</text>
          <text x="72" y="100" text-anchor="middle" font-family="Consolas, monospace" font-size="28" font-weight="700" fill="#F8FAFC">{escVal}</text>
        </svg>
        """;
    }

    private static LedStatus FromHex(string hex, string pattern, string reason)
    {
        string h = hex.StartsWith('#') ? hex[1..] : hex;
        byte r = byte.Parse(h[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        byte g = byte.Parse(h[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        byte b = byte.Parse(h[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return new LedStatus("#" + h.ToUpperInvariant(), r, g, b, pattern, reason);
    }
}
