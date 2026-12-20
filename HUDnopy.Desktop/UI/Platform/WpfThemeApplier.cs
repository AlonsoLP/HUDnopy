// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Desktop/UI/Platform/WpfThemeApplier.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: WPF resource dictionary implementation of IHudThemeApplier.
// -----------------------------------------------------------------------------

using System;
using System.Windows;
using System.Windows.Media;
using HUDnopy.Models;
using HUDnopy.Services;

namespace HUDnopy.UI;

/// <summary>
/// Applies persisted HUD theme and accessibility palette colors to WPF application-level dynamic resource brushes.
/// </summary>
public sealed class WpfThemeApplier : IHudThemeApplier
{
    private static SolidColorBrush CreateFrozenBrush(System.Windows.Media.Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public void ApplyTheme(string accentHex, string secondaryHex) =>
        ApplyPalette(ColorAccessibilityCatalog.Resolve(ColorAccessibilityCatalog.ModeStandard, accentHex, secondaryHex));

    public void ApplyPalette(HudColorPalette palette)
    {
        var app = System.Windows.Application.Current;
        if (app is null)
            return;

        // Never block a background caller (web endpoints, timers) on the UI thread: marshal asynchronously.
        if (app.Dispatcher.CheckAccess())
            ApplyPaletteCore(palette);
        else if (!app.Dispatcher.HasShutdownStarted && !app.Dispatcher.HasShutdownFinished)
            app.Dispatcher.BeginInvoke(() => ApplyPaletteCore(palette));
    }

    private static bool TryParseRgb(string hex, out System.Windows.Media.Color rgb)
    {
        rgb = default;
        if (string.IsNullOrWhiteSpace(hex))
            return false;
        try
        {
            if (System.Windows.Media.ColorConverter.ConvertFromString(hex.Trim()) is not System.Windows.Media.Color parsed)
                return false;
            rgb = System.Windows.Media.Color.FromRgb(parsed.R, parsed.G, parsed.B);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static void ApplyPaletteCore(HudColorPalette palette)
    {
        try
        {
            if (!TryParseRgb(palette.AccentHex, out var accentColor) ||
                !TryParseRgb(palette.SecondaryHex, out var secondaryColor))
            {
                AppDiagnosticsLogger.Warn("ConfigService", "Invalid HUD theme color HEX: unrecognized color format.");
                return;
            }

            byte borderAlpha = palette.HighContrastBorders ? (byte)235 : (byte)140;
            byte dimAlpha = palette.HighContrastBorders ? (byte)70 : (byte)45;
            var dimColor = System.Windows.Media.Color.FromArgb(dimAlpha, accentColor.R, accentColor.G, accentColor.B);
            var borderColor = System.Windows.Media.Color.FromArgb(borderAlpha, accentColor.R, accentColor.G, accentColor.B);
            var glowColor = System.Windows.Media.Color.FromArgb(90, accentColor.R, accentColor.G, accentColor.B);

            if (System.Windows.Application.Current is not { Resources: { } res })
                return;

            res["HudAccentColor"] = accentColor;
            res["HudAccentBrush"] = CreateFrozenBrush(accentColor);
            res["HudSecondaryBrush"] = CreateFrozenBrush(secondaryColor);
            res["HudAccentDimBrush"] = CreateFrozenBrush(dimColor);
            res["HudBorderBrush"] = CreateFrozenBrush(borderColor);
            res["HudGlowBrush"] = CreateFrozenBrush(glowColor);

            if (TryParseRgb(palette.OkHex, out var okColor))
                res["HudOkBrush"] = CreateFrozenBrush(okColor);
            if (TryParseRgb(palette.DangerHex, out var dangerColor))
                res["HudDangerBrush"] = CreateFrozenBrush(dangerColor);
            if (TryParseRgb(palette.BgHex, out var bgColor))
                res["HudBgBrush"] = CreateFrozenBrush(bgColor);
            if (TryParseRgb(palette.PanelHex, out var panelColor))
                res["HudPanelBrush"] = CreateFrozenBrush(panelColor);
            if (TryParseRgb(palette.PanelAltHex, out var panelAltColor))
                res["HudPanelAltBrush"] = CreateFrozenBrush(panelAltColor);
            if (TryParseRgb(palette.TextHex, out var textColor))
                res["HudTextBrush"] = CreateFrozenBrush(textColor);
            if (TryParseRgb(palette.MutedHex, out var mutedColor))
                res["HudMutedBrush"] = CreateFrozenBrush(mutedColor);
        }
        catch (Exception ex)
        {
            // Invalid color, keep the current one
            AppDiagnosticsLogger.Warn("ConfigService", $"Invalid HUD palette HEX: {ex.Message}");
        }
    }
}
