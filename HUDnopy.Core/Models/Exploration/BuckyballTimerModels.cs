// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Exploration/BuckyballTimerModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Models for Buckyball speedrun jump splits and per-ship/station
//              docking personal best records.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Serialization;

namespace HUDnopy.Models;

/// <summary>
/// Single FSD jump split recorded during an active Buckyball speedrun.
/// </summary>
public sealed record BuckyballJumpSplit(
    int JumpIndex,
    DateTimeOffset TimestampUtc,
    string SystemName,
    string StarClass,
    double SplitSeconds,
    double ElapsedSeconds)
{
    [JsonIgnore]
    public string SplitDisplay => double.IsFinite(SplitSeconds)
        ? string.Create(CultureInfo.InvariantCulture, $"{SplitSeconds:0.0} s")
        : "—";

    [JsonIgnore]
    public string ElapsedDisplay
    {
        get
        {
            if (!double.IsFinite(ElapsedSeconds) || ElapsedSeconds <= 0.0)
                return "00:00:00.0";
            var ts = TimeSpan.FromSeconds(ElapsedSeconds);
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{(long)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 100}");
        }
    }
}

/// <summary>
/// Fastest recorded docking maneuver for a specific (ShipType, StationType) combination.
/// </summary>
public sealed record DockingPersonalBest(
    string ShipType,
    string StationType,
    string BestStationName,
    string BestSystemName,
    double BestDockingSeconds,
    DateTimeOffset AchievedUtc)
{
    [JsonIgnore]
    public string BestTimeDisplay => double.IsFinite(BestDockingSeconds)
        ? string.Create(CultureInfo.InvariantCulture, $"{BestDockingSeconds:0.0} s")
        : "—";

    [JsonIgnore]
    public string ScopeDisplay => $"{ShipType} · {StationType}";

    [JsonIgnore]
    public string LocationDisplay => string.IsNullOrWhiteSpace(BestSystemName)
        ? BestStationName
        : $"{BestStationName} ({BestSystemName})";
}

/// <summary>
/// Snapshot of Buckyball jump splits and docking personal bests for Desktop WPF, Web HUD, and AI Copilot.
/// </summary>
public sealed record BuckyballTimerSnapshot(
    bool IsRunActive,
    bool IsDockingTimerActive,
    string RunStatusBadge,
    double ElapsedRunSeconds,
    string ElapsedRunDisplay,
    double CurrentDockingSeconds,
    string CurrentDockingDisplay,
    double? LastDockingSeconds,
    bool LastDockingWasNewPb,
    string CurrentShipType,
    string ActiveStationTarget,
    string Summary,
    IReadOnlyList<BuckyballJumpSplit> CurrentSplits,
    IReadOnlyList<DockingPersonalBest> PersonalBests)
{
    public static readonly BuckyballTimerSnapshot Empty = new(
        IsRunActive: false,
        IsDockingTimerActive: false,
        RunStatusBadge: "Idle",
        ElapsedRunSeconds: 0.0,
        ElapsedRunDisplay: "00:00:00.0",
        CurrentDockingSeconds: 0.0,
        CurrentDockingDisplay: "0.0 s",
        LastDockingSeconds: null,
        LastDockingWasNewPb: false,
        CurrentShipType: "—",
        ActiveStationTarget: "—",
        Summary: "Ready (Undock to auto-start run)",
        CurrentSplits: Array.Empty<BuckyballJumpSplit>(),
        PersonalBests: Array.Empty<DockingPersonalBest>());
}
