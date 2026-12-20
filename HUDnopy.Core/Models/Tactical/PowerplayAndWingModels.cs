// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Tactical/PowerplayAndWingModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Immutable domain models for Powerplay 2.0 tactical tracking
//              and E2EE Wingman/Squadron live telemetry synchronization.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;

namespace HUDnopy.Models;

/// <summary>
/// Deterministic Powerplay 2.0 activity recommendation for the current star system.
/// </summary>
public sealed record PowerplayActivitySuggestion(
    string Activity,
    string Category,
    string Priority,
    string Reason);

/// <summary>
/// Live Powerplay 2.0 state for the current star system derived from Journal jump/location events.
/// </summary>
public sealed record PowerplaySystemStatus(
    string SystemName,
    string ControllingPower,
    string PowerplayState,
    double? ControlProgressPercent,
    int? Reinforcement,
    int? Undermining,
    string TacticalRole,
    string ConflictSummary)
{
    public static PowerplaySystemStatus Empty { get; } = new("", "", "", null, null, null, "neutral", "");
}

/// <summary>
/// Immutable Powerplay 2.0 tactical snapshot tracking rank progression, merits/hour,
/// current weekly cycle merits, and system-specific activity suggestions.
/// </summary>
public sealed record PowerplayTacticalSnapshot(
    string PledgedPower,
    int Rank,
    long TotalMerits,
    long NextRankMerits,
    long MeritsToNextRank,
    double RankProgressPercent,
    long SessionMerits,
    double MeritsPerHour,
    long WeeklyCycleMerits,
    DateTimeOffset WeeklyCycleResetUtc,
    int TimePledgedSeconds,
    PowerplaySystemStatus CurrentSystem,
    IReadOnlyList<PowerplayActivitySuggestion> SuggestedActivities,
    DateTimeOffset UpdatedAtUtc)
{
    public static PowerplayTacticalSnapshot Empty { get; } = new(
        "",
        0,
        0,
        2000,
        2000,
        0,
        0,
        0,
        0,
        DateTimeOffset.MinValue,
        0,
        PowerplaySystemStatus.Empty,
        Array.Empty<PowerplayActivitySuggestion>(),
        DateTimeOffset.MinValue);
}

/// <summary>
/// Compact exobiology scan sighting shared securely with connected wing members.
/// </summary>
public sealed record WingExobioSighting(
    string Species,
    string BodyName,
    double? Latitude,
    double? Longitude,
    DateTimeOffset TimestampUtc)
{
    public string CoordinatesDisplay =>
        Latitude.HasValue && Longitude.HasValue &&
        double.IsFinite(Latitude.Value) && double.IsFinite(Longitude.Value)
            ? $"{Latitude.Value.ToString("0.00", CultureInfo.InvariantCulture)}°, {Longitude.Value.ToString("0.00", CultureInfo.InvariantCulture)}°"
            : "—";
}

/// <summary>
/// Live tactical telemetry record for a single wing member (local commander or remote peer).
/// </summary>
public sealed record WingMemberTelemetry(
    string Commander,
    string ShipName,
    string StarSystem,
    string BodyName,
    double ShieldPercent,
    double HullPercent,
    double FuelPercent,
    bool UnderAttack,
    bool HardpointsDeployed,
    bool InSupercruise,
    string TargetName,
    WingExobioSighting? LastExobio,
    DateTimeOffset LastSeenUtc,
    bool IsLocal)
{
    public string VitalsDisplay =>
        $"S:{(double.IsFinite(ShieldPercent) ? ShieldPercent.ToString("0", CultureInfo.InvariantCulture) : "—")}% " +
        $"H:{(double.IsFinite(HullPercent) ? HullPercent.ToString("0", CultureInfo.InvariantCulture) : "—")}% " +
        $"F:{(double.IsFinite(FuelPercent) ? FuelPercent.ToString("0", CultureInfo.InvariantCulture) : "—")}%";

    public string DisplayLocation => string.IsNullOrWhiteSpace(BodyName)
        ? (string.IsNullOrWhiteSpace(StarSystem) ? "—" : StarSystem)
        : $"{StarSystem} · {BodyName}";

    public string TargetOrAlertDisplay => UnderAttack
        ? (string.IsNullOrWhiteSpace(TargetName) ? "⚠ UNDER ATTACK" : $"⚠ {TargetName}")
        : (string.IsNullOrWhiteSpace(TargetName) ? "—" : TargetName);

    public string ExobioDisplay => LastExobio is null || string.IsNullOrWhiteSpace(LastExobio.Species)
        ? "—"
        : $"{LastExobio.Species} ({LastExobio.CoordinatesDisplay})";
}

/// <summary>
/// Immutable live snapshot of the Wingman Sync subsystem.
/// </summary>
public sealed record WingSyncSnapshot(
    bool Enabled,
    string Mode,
    bool IsConnected,
    string RoomId,
    string StatusText,
    string LocalHostUrl,
    string LocalCertFingerprint,
    int PeerCount,
    IReadOnlyList<WingMemberTelemetry> Members,
    DateTimeOffset UpdatedAtUtc)
{
    public static WingSyncSnapshot Empty { get; } = new(
        false,
        "client",
        false,
        "",
        "",
        "",
        "",
        0,
        Array.Empty<WingMemberTelemetry>(),
        DateTimeOffset.MinValue);
}
