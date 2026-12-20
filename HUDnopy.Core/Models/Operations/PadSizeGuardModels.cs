// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Operations/PadSizeGuardModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Models for detecting landing pad size incompatibilities between
//              the active ship hull and destination stations/outposts.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace HUDnopy.Models;

/// <summary>
/// Single detected mismatch between active ship pad requirement and target station capability.
/// </summary>
public sealed record PadCompatibilityConflict(
    string Context,
    string TargetSystem,
    string TargetStation,
    string StationType,
    string StationMaxPad,
    string ShipPadRequired,
    string Severity,
    string Detail);

/// <summary>
/// Snapshot of active ship pad classification and detected destination/mission outpost conflicts.
/// </summary>
public sealed record PadSizeGuardSnapshot(
    string ShipType,
    string ShipPadSize,
    bool HasConflicts,
    int ConflictCount,
    string StatusBadge,
    string Summary,
    IReadOnlyList<PadCompatibilityConflict> Conflicts)
{
    public static readonly PadSizeGuardSnapshot Empty = new(
        ShipType: "—",
        ShipPadSize: "?",
        HasConflicts: false,
        ConflictCount: 0,
        StatusBadge: "PAD ?",
        Summary: "Pad size compatibility OK",
        Conflicts: Array.Empty<PadCompatibilityConflict>());
}
