// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Operations/NotorietyModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Domain models for active-play Notoriety cooldown tracking and
//              Interstellar Factors eligibility.
// -----------------------------------------------------------------------------

using System;

namespace HUDnopy.Models;

/// <summary>
/// Persisted per-commander Notoriety level and remaining decay seconds for the current point.
/// </summary>
public sealed record NotorietyStateRecord(
    int NotorietyLevel,
    double RemainingDecaySeconds,
    DateTimeOffset LastUpdatedUtc);

/// <summary>
/// UI-ready snapshot of active-play Notoriety cooldown and Interstellar Factors readiness.
/// </summary>
public sealed record NotorietySnapshot(
    int NotorietyLevel,
    int MaxNotoriety,
    bool IsActiveGameTicking,
    double RemainingCurrentPointSeconds,
    double TotalRemainingSeconds,
    string CurrentPointCountdownDisplay,
    string TotalCooldownDisplay,
    bool CanUseInterstellarFactors,
    string StatusBadge,
    string Summary)
{
    public static NotorietySnapshot Empty { get; } = new(
        0,
        10,
        false,
        0,
        0,
        "00:00:00",
        "00:00:00",
        true,
        "Notoriety 0 — Interstellar Factors ready",
        "Notoriety 0/10 · Legal standing clear for Interstellar Factors.");
}
