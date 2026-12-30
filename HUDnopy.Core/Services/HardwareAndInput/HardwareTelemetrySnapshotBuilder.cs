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
    string HighestAlertSeverity = "none",
    int MasterVolume = 100,
    bool MasterMuted = false,
    int VoiceVolume = 100,
    bool VoiceMuted = false,
    string RadioStationName = "",
    string RouteNextSystem = "",
    int RouteRemaining = 0,
    bool CanopyBreached = false,
    int CanopyOxygenSec = 0,
    string CovasState = "off",
    string RebuyRisk = "unknown",
    int RebuyCount = -1,
    bool NightMode = false);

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
    string HighestAlertSeverity = "none",
    int MasterVolume = 100,
    bool MasterMuted = false,
    int VoiceVolume = 100,
    bool VoiceMuted = false,
    string RadioStationName = "",
    string RouteNextSystem = "",
    int RouteRemaining = 0,
    int CargoUsed = 0,
    int CargoCapacity = 0,
    double GravityG = 0,
    bool CanopyBreached = false,
    int CanopyOxygenSec = 0,
    string CovasState = "off",
    string RebuyRisk = "unknown",
    int RebuyCount = -1,
    bool NightMode = false);

/// <summary>
/// Builds lightweight hardware snapshots (<c>/api/hardware/state</c>, <c>/ws/hardware</c>)
/// and live SVG LCD icons (<c>/api/hardware/icon/{key}.svg</c>).
/// </summary>
public static class HardwareTelemetrySnapshotBuilder
{
    private static readonly LedStatus LedCritical = FromHex("#FF1A1A", "blink_fast", "alert_critical");
    private static readonly LedStatus LedShieldsDown = FromHex("#FF0055", "pulse", "shields_down");
    private static readonly LedStatus LedLanding = FromHex("#FFB300", "solid", "landing");
    private static readonly LedStatus LedSupercruise = FromHex("#2299FF", "sweep", "supercruise");
    private static readonly LedStatus LedHardpoints = FromHex("#FF5500", "solid", "hardpoints");
    private static readonly LedStatus LedDefaultNormal = FromHex("#FF7100", "solid", "normal");

    public static LedStatus ResolveLedState(ShipState s, string? accentHex = null)
    {
        ArgumentNullException.ThrowIfNull(s);

        if (s.OverHeating || s.BeingInterdicted || s.IsInDanger)
            return LedCritical;

        if (!s.ShieldsUp && s.InMainShip && !s.Docked && s.HasShieldTelemetry)
            return LedShieldsDown;

        if (s.LandingGearDown || s.Docked || s.Landed)
            return LedLanding;

        if (s.FsdJump || s.Supercruise)
            return LedSupercruise;

        if (s.HardpointsDeployed)
            return LedHardpoints;

        if (ConfigService.IsValidHexColor(accentHex, allowAlpha: false))
        {
            string trimmed = accentHex!.Trim();
            if (trimmed.Equals("#FF7100", StringComparison.OrdinalIgnoreCase))
                return LedDefaultNormal;
            return FromHex(trimmed.ToUpperInvariant(), "solid", "normal");
        }
        return LedDefaultNormal;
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
            PipsSys: double.IsFinite(s.PipsSys) ? Math.Clamp(s.PipsSys, 0, 4) : 0,
            PipsEng: double.IsFinite(s.PipsEng) ? Math.Clamp(s.PipsEng, 0, 4) : 0,
            PipsWep: double.IsFinite(s.PipsWep) ? Math.Clamp(s.PipsWep, 0, 4) : 0,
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
            HighestAlertSeverity: string.IsNullOrWhiteSpace(live?.HighestAlertSeverity) ? "none" : live!.HighestAlertSeverity,
            MasterVolume: Math.Clamp(live?.MasterVolume ?? 100, 0, 100),
            MasterMuted: live?.MasterMuted ?? false,
            VoiceVolume: Math.Clamp(live?.VoiceVolume ?? 100, 0, 100),
            VoiceMuted: live?.VoiceMuted ?? false,
            RadioStationName: TruncateShort(live?.RadioStationName, 40),
            RouteNextSystem: TruncateShort(live?.RouteNextSystem, 40),
            RouteRemaining: Math.Max(0, live?.RouteRemaining ?? 0),
            CargoUsed: Math.Max(0, s.CargoUsed),
            CargoCapacity: Math.Max(0, s.CargoCapacity),
            GravityG: ResolveGravityG(s),
            CanopyBreached: live?.CanopyBreached ?? s.LowOxygen,
            CanopyOxygenSec: Math.Max(0, live?.CanopyOxygenSec ?? 0),
            CovasState: string.IsNullOrWhiteSpace(live?.CovasState) ? "off" : live!.CovasState,
            RebuyRisk: string.IsNullOrWhiteSpace(live?.RebuyRisk) ? "unknown" : live!.RebuyRisk,
            RebuyCount: live?.RebuyCount ?? -1,
            NightMode: live?.NightMode ?? false);
    }

    private static double ResolveGravityG(ShipState s)
    {
        if (s.Gravity is double g && double.IsFinite(g) && g > 0)
            return Math.Round(g, 2);
        if (s.ApproachBodyGravityG is double ag && double.IsFinite(ag) && ag > 0)
            return Math.Round(ag, 2);
        return 0.0;
    }

    private static string TruncateShort(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";
        string trimmed = value.Trim();
        if (trimmed.Length <= maxLen)
            return trimmed;
        int cut = maxLen;
        if (cut > 0 && char.IsHighSurrogate(trimmed[cut - 1]))
            cut--;
        return cut > 0 ? trimmed[..cut] : "";
    }

    private static HardwareSvgData ToSvgData(HardwareTelemetrySnapshot snap) => new(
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
        HighestAlertSeverity: snap.HighestAlertSeverity,
        RouteNextSystem: snap.RouteNextSystem,
        RouteRemaining: snap.RouteRemaining,
        CargoUsed: snap.CargoUsed,
        CargoCapacity: snap.CargoCapacity,
        GravityG: snap.GravityG,
        CanopyBreached: snap.CanopyBreached,
        CanopyOxygenSec: snap.CanopyOxygenSec,
        CovasState: snap.CovasState,
        RebuyRisk: snap.RebuyRisk,
        RebuyCount: snap.RebuyCount,
        NightMode: snap.NightMode);

    public static string BuildSvgIcon(string key, HardwareTelemetrySnapshot snap)
    {
        ArgumentNullException.ThrowIfNull(snap);
        var data = ToSvgData(snap);
        return HardwareTelemetrySvgRenderer.BuildSvgIcon(key, in data);
    }

    public static byte[] BuildPngIcon(string key, HardwareTelemetrySnapshot snap)
    {
        ArgumentNullException.ThrowIfNull(snap);
        var data = ToSvgData(snap);
        return HardwareTelemetryPngRenderer.BuildPngIcon(key, in data);
    }

    private static LedStatus FromHex(string hex, string pattern, string reason)
    {
        ReadOnlySpan<char> h = hex.StartsWith('#') ? hex.AsSpan(1) : hex.AsSpan();
        byte r = byte.Parse(h.Slice(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        byte g = byte.Parse(h.Slice(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        byte b = byte.Parse(h.Slice(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        string normalized = hex.StartsWith('#') ? hex : "#" + hex;
        return new LedStatus(normalized, r, g, b, pattern, reason);
    }
}
