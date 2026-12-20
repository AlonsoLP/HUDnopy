// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Abstractions/IHudThemeApplier.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Abstraction for applying HUD theme colors to the host UI shell.
// -----------------------------------------------------------------------------

using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Abstraction for applying persisted HUD accent, secondary, and accessibility palette colors to the active UI shell.
/// </summary>
public interface IHudThemeApplier
{
    /// <summary>
    /// Applies the specified hex accent and secondary colors to UI resources.
    /// </summary>
    void ApplyTheme(string accentHex, string secondaryHex);

    /// <summary>
    /// Applies a calibrated accessibility palette to UI resources, defaulting to accent/secondary fallback.
    /// </summary>
    void ApplyPalette(HudColorPalette palette) => ApplyTheme(palette.AccentHex, palette.SecondaryHex);
}
