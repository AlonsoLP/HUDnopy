// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Operations/MiningRespawnModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Domain models and snapshots for mapped laser (2h) and core (6d)
//              asteroid ring/hotspot respawn timers.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace HUDnopy.Models;

/// <summary>
/// Persisted cooldown entry for a depleted laser-mining ring or cracked core-mining hotspot.
/// </summary>
public sealed record AsteroidRespawnEntry(
    string Id,
    string SystemName,
    string RingOrBodyName,
    string HotspotMineral,
    string Mode,
    DateTimeOffset MinedAtUtc,
    DateTimeOffset ReadyAtUtc,
    string Notes);

/// <summary>
/// UI-ready row describing an active or elapsed asteroid respawn cooldown.
/// </summary>
public sealed record AsteroidRespawnRow(
    string Id,
    string SystemName,
    string RingOrBodyName,
    string HotspotMineral,
    string Mode,
    string ModeBadge,
    DateTimeOffset MinedAtUtc,
    DateTimeOffset ReadyAtUtc,
    string ReadyUtcDisplay,
    string RemainingDisplay,
    bool IsReady,
    string StatusBadge,
    string Notes);

/// <summary>
/// Aggregated snapshot of tracked asteroid ring respawn timers.
/// </summary>
public sealed record AsteroidRespawnSnapshot(
    int ActiveCooldownCount,
    int ReadyCount,
    int LaserCooldownHours,
    int CoreCooldownDays,
    string Summary,
    IReadOnlyList<AsteroidRespawnRow> Entries)
{
    public static AsteroidRespawnSnapshot Empty { get; } = new(
        0,
        0,
        2,
        6,
        "No asteroid respawn timers tracked.",
        Array.Empty<AsteroidRespawnRow>());
}
