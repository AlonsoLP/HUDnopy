// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Infrastructure/NightModeEvaluator.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Evaluates manual and scheduled Cockpit Red Shift night mode
//              palettes across Desktop WPF and the Web MFD.
// -----------------------------------------------------------------------------

using System;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Evaluates Cockpit Red Shift night-vision mode and schedule windows.
/// </summary>
public static class NightModeEvaluator
{
    public const string ModeOff = "off";
    public const string ModeOn = "on";
    public const string ModeAuto = "auto";

    public const string RedShiftAccentHex = "#D93636";
    public const string RedShiftSecondaryHex = "#9C2B2B";
    public const string RedShiftBgHex = "#050102";

    public static HudColorPalette RedShiftPalette { get; } = new(
        Mode: "night-red-shift",
        AccentHex: RedShiftAccentHex,
        SecondaryHex: RedShiftSecondaryHex,
        OkHex: "#D96B27",
        DangerHex: "#FF1E3C",
        BgHex: RedShiftBgHex,
        PanelHex: "#0B0204",
        PanelAltHex: "#120407",
        TextHex: "#E8B4B4",
        MutedHex: "#965C5C",
        HighContrastBorders: false);

    public static string NormalizeMode(string? mode) =>
        (mode ?? "").Trim().ToLowerInvariant() switch
        {
            ModeOn => ModeOn,
            ModeAuto => ModeAuto,
            _ => ModeOff
        };

    public static bool IsActive(AppConfig? cfg, DateTimeOffset? localNowOverride = null)
    {
        if (cfg is null)
            return false;

        string mode = NormalizeMode(cfg.NightModeSetting);
        if (mode == ModeOn)
            return true;
        if (mode == ModeOff)
            return false;

        int start = Math.Clamp(cfg.NightModeStartHour, 0, 23);
        int end = Math.Clamp(cfg.NightModeEndHour, 0, 23);
        if (start == end)
            return false;

        var now = localNowOverride ?? DateTimeOffset.Now;
        int hour = now.Hour;
        return start > end
            ? (hour >= start || hour < end)
            : (hour >= start && hour < end);
    }

    public static NightModeSnapshot Evaluate(AppConfig? cfg, DateTimeOffset? localNowOverride = null)
    {
        string mode = NormalizeMode(cfg?.NightModeSetting);
        int start = Math.Clamp(cfg?.NightModeStartHour ?? 22, 0, 23);
        int end = Math.Clamp(cfg?.NightModeEndHour ?? 6, 0, 23);
        bool active = IsActive(cfg, localNowOverride);
        var resolvedPalette = ColorAccessibilityCatalog.Resolve(
            cfg?.ColorAccessibilityMode,
            cfg?.ThemeAccentHex,
            cfg?.ThemeSecondaryHex);

        return new NightModeSnapshot(
            mode,
            start,
            end,
            active,
            active ? RedShiftAccentHex : resolvedPalette.AccentHex,
            active ? RedShiftSecondaryHex : resolvedPalette.SecondaryHex,
            active ? RedShiftBgHex : resolvedPalette.BgHex);
    }
}
