// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Tactical/AfkGuardianModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Immutable snapshot model for AFK Guardian alarms covering shield
//              collapse, hull hits, SLF destruction, empty weapons, and fuel.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace HUDnopy.Models;

/// <summary>
/// Live snapshot of AFK Guardian monitoring and active alarm triggers.
/// </summary>
public sealed record AfkGuardianSnapshot(
    bool Enabled,
    bool AlarmActive,
    string ActiveReason,
    IReadOnlyList<string> TriggeredReasons,
    DateTimeOffset? TriggeredAtUtc,
    double FuelThresholdPercent,
    string StatusBadge,
    string Summary)
{
    public static readonly AfkGuardianSnapshot Empty = new(
        Enabled: false,
        AlarmActive: false,
        ActiveReason: "",
        TriggeredReasons: Array.Empty<string>(),
        TriggeredAtUtc: null,
        FuelThresholdPercent: 15.0,
        StatusBadge: "STANDBY",
        Summary: "AFK Guardian is off");
}
