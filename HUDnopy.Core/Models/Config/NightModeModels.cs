// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Config/NightModeModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Domain models for Cockpit Red Shift / automatic Night Mode
//              scheduling and palette state.
// -----------------------------------------------------------------------------

namespace HUDnopy.Models;

/// <summary>
/// Active evaluation snapshot for scheduled or manual Cockpit Red Shift night mode.
/// </summary>
public sealed record NightModeSnapshot(
    string Mode,
    int StartHour,
    int EndHour,
    bool IsActiveNow,
    string AccentHex,
    string SecondaryHex,
    string BackgroundHex);
