// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        UI/WpfThemeApplier.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: WPF resource dictionary implementation of IHudThemeApplier.
// -----------------------------------------------------------------------------

using System;
using System.Windows;
using System.Windows.Media;
using HUDnopy.Services;

namespace HUDnopy.UI;

/// <summary>
/// Applies persisted HUD theme colors to WPF application-level dynamic resource brushes.
/// </summary>
public sealed class WpfThemeApplier : IHudThemeApplier
{
    private static SolidColorBrush CreateFrozenBrush(System.Windows.Media.Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public void ApplyTheme(string accentHex, string secondaryHex)
    {
        var app = System.Windows.Application.Current;
        if (app is null)
            return;

        // Never block a background caller (web endpoints, timers) on the UI thread: marshal asynchronously.
        if (app.Dispatcher.CheckAccess())
            ApplyThemeCore(accentHex, secondaryHex);
        else
            app.Dispatcher.BeginInvoke(() => ApplyThemeCore(accentHex, secondaryHex));
    }

    private static void ApplyThemeCore(string accentHex, string secondaryHex)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(accentHex) || string.IsNullOrWhiteSpace(secondaryHex))
            {
                AppDiagnosticsLogger.Warn("ConfigService", "Invalid HUD theme color HEX: empty value.");
                return;
            }

            if (System.Windows.Media.ColorConverter.ConvertFromString(accentHex.Trim()) is not System.Windows.Media.Color rawAccent ||
                System.Windows.Media.ColorConverter.ConvertFromString(secondaryHex.Trim()) is not System.Windows.Media.Color rawSecondary)
            {
                AppDiagnosticsLogger.Warn("ConfigService", "Invalid HUD theme color HEX: unrecognized color format.");
                return;
            }

            var accentColor = System.Windows.Media.Color.FromRgb(rawAccent.R, rawAccent.G, rawAccent.B);
            var secondaryColor = System.Windows.Media.Color.FromRgb(rawSecondary.R, rawSecondary.G, rawSecondary.B);

            var dimColor = System.Windows.Media.Color.FromArgb(45, accentColor.R, accentColor.G, accentColor.B);
            var borderColor = System.Windows.Media.Color.FromArgb(140, accentColor.R, accentColor.G, accentColor.B);
            var glowColor = System.Windows.Media.Color.FromArgb(90, accentColor.R, accentColor.G, accentColor.B);

            if (System.Windows.Application.Current is not { Resources: { } res })
                return;

            res["HudAccentColor"] = accentColor;
            res["HudAccentBrush"] = CreateFrozenBrush(accentColor);
            res["HudSecondaryBrush"] = CreateFrozenBrush(secondaryColor);
            res["HudAccentDimBrush"] = CreateFrozenBrush(dimColor);
            res["HudBorderBrush"] = CreateFrozenBrush(borderColor);
            res["HudGlowBrush"] = CreateFrozenBrush(glowColor);
        }
        catch (Exception ex)
        {
            // Invalid color, keep the current one
            AppDiagnosticsLogger.Warn("ConfigService", $"Invalid HUD theme color HEX: {ex.Message}");
        }
    }
}
