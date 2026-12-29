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
using HUDnopy.Models;

namespace HUDnopy.Services;

public sealed record LedStatus(
    string Hex,
    byte R,
    byte G,
    byte B,
    string Pattern,
    string Reason);

public sealed record HardwareLiveContext(
    bool RadioPlaying = false,
    int RadioVolume = 80,
    int SarPodsCount = 0,
    int ActiveAlertsCount = 0,
    string HighestAlertSeverity = "none");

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
    string LedReason,
    string ShipContext = "flight",
    bool ScoActive = false,
    bool RadioPlaying = false,
    int RadioVolume = 80,
    int SarPodsCount = 0,
    int ActiveAlertsCount = 0,
    string HighestAlertSeverity = "none");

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

    public static string ResolveShipContext(ShipState s)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (s.IsInDanger || s.BeingInterdicted || s.HardpointsDeployed)
            return "combat";
        if (s.InSRV)
            return "srv";
        if (s.OnFoot)
            return "onfoot";
        if (s.Docked || s.Landed)
            return "docked";
        if (s.Supercruise || s.FsdJump)
            return "supercruise";
        return "flight";
    }

    public static HardwareTelemetrySnapshot Build(ShipState s, AppConfig cfg) =>
        Build(s, cfg, liveContext: null);

    public static HardwareTelemetrySnapshot Build(ShipState s, AppConfig cfg, HardwareLiveContext? liveContext)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(cfg);
        return Build(s, cfg.ThemeAccentHex, liveContext);
    }

    internal static HardwareTelemetrySnapshot Build(ShipState s, string? themeAccentHex, HardwareLiveContext? liveContext = null)
    {
        ArgumentNullException.ThrowIfNull(s);

        int fuelPct = !s.InSRV && s.HasFuelTelemetry && s.HasFuelCapacity &&
                      double.IsFinite(s.FuelMax) && s.FuelMax > 0 &&
                      double.IsFinite(s.FuelMain) && s.FuelMain >= 0
            ? (int)Math.Round(Math.Clamp(s.FuelMain / s.FuelMax * 100.0, 0, 100))
            : -1;
        int hullPct = -1;
        if (s.HasHullTelemetry && double.IsFinite(s.HullHealth))
        {
            double clampedHull = Math.Clamp(s.HullHealth, 0, 100);
            hullPct = clampedHull > 0 && clampedHull < 1 ? 1 : (int)Math.Floor(clampedHull);
        }
        var led = ResolveLedState(s, themeAccentHex);
        var live = liveContext;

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
            LedReason: led.Reason,
            ShipContext: ResolveShipContext(s),
            ScoActive: s.SupercruiseOverdriveActive,
            RadioPlaying: live?.RadioPlaying ?? false,
            RadioVolume: Math.Clamp(live?.RadioVolume ?? 80, 0, 100),
            SarPodsCount: Math.Max(0, live?.SarPodsCount ?? 0),
            ActiveAlertsCount: Math.Max(0, live?.ActiveAlertsCount ?? 0),
            HighestAlertSeverity: string.IsNullOrWhiteSpace(live?.HighestAlertSeverity) ? "none" : live!.HighestAlertSeverity);
    }

    public static string BuildSvgIcon(string key, HardwareTelemetrySnapshot snap)
    {
        ArgumentNullException.ThrowIfNull(snap);
        var data = new HardwareSvgData(
            FuelPct: snap.FuelPct,
            HullPct: snap.HullPct,
            ShieldsUp: snap.ShieldsUp,
            PipsSys: snap.PipsSys,
            PipsEng: snap.PipsEng,
            PipsWep: snap.PipsWep,
            LandingGear: snap.LandingGear,
            Hardpoints: snap.Hardpoints,
            CargoScoop: snap.CargoScoop,
            Lights: snap.Lights,
            NightVision: snap.NightVision,
            FlightAssistOff: snap.FlightAssistOff,
            SilentRunning: snap.SilentRunning,
            Supercruise: snap.Supercruise,
            Overheating: snap.Overheating,
            InDanger: snap.InDanger,
            BeingInterdicted: snap.BeingInterdicted,
            Docked: snap.Docked,
            Landed: snap.Landed,
            LandingPad: snap.LandingPad,
            TargetName: snap.TargetName,
            TargetWanted: snap.TargetWanted,
            ExoSpecies: snap.ExoSpecies,
            ExoSamples: snap.ExoSamples,
            ExoCanSample: snap.ExoCanSample,
            LedColorHex: snap.LedColorHex,
            LedReason: snap.LedReason,
            ShipContext: snap.ShipContext,
            ScoActive: snap.ScoActive,
            RadioPlaying: snap.RadioPlaying,
            RadioVolume: snap.RadioVolume,
            SarPodsCount: snap.SarPodsCount,
            ActiveAlertsCount: snap.ActiveAlertsCount,
            HighestAlertSeverity: snap.HighestAlertSeverity);
        return HardwareTelemetrySvgRenderer.BuildSvgIcon(key, in data);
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
