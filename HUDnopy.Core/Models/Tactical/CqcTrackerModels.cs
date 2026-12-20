// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Tactical/CqcTrackerModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Models for dedicated CQC / Arena statistics, rank progress, live
//              session kill streaks, and optional manual match/map logs.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Serialization;

namespace HUDnopy.Models;

/// <summary>
/// Optional user-tagged CQC match/map summary supplementing Frontier's aggregate Statistics.CQC.
/// </summary>
public sealed record CqcManualMatchEntry(
    DateTimeOffset TimestampUtc,
    string ModeName,
    string MapName,
    int Kills,
    int Deaths,
    bool Won)
{
    [JsonIgnore]
    public string TimeDisplay => TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    [JsonIgnore]
    public string OutcomeDisplay => Won ? "WIN" : "LOSS";

    [JsonIgnore]
    public string ScoreDisplay => $"{Kills}K / {Deaths}D";
}

/// <summary>
/// Consolidated CQC / Arena telemetry snapshot combining official Statistics.CQC, rank/progress,
/// live CQC session streaks, historical ZIP-scanned deltas, and manual match records.
/// </summary>
public sealed record CqcTrackerSnapshot(
    int RankLevel,
    string RankName,
    int RankProgressPercent,
    bool InCqcSessionNow,
    long TotalKills,
    long CreditsEarned,
    long TimePlayedSeconds,
    string TimePlayedDisplay,
    double KdRatio,
    double WinLossRatio,
    int SessionKills,
    int SessionDeaths,
    int CurrentKillStreak,
    int BestKillStreak,
    int AuditFilesScanned,
    string RankProgressDisplay,
    string Summary,
    IReadOnlyList<CqcManualMatchEntry> RecentMatches)
{
    public static readonly CqcTrackerSnapshot Empty = new(
        RankLevel: 0,
        RankName: "Helpless",
        RankProgressPercent: 0,
        InCqcSessionNow: false,
        TotalKills: 0,
        CreditsEarned: 0,
        TimePlayedSeconds: 0,
        TimePlayedDisplay: "0h 00m",
        KdRatio: 0.0,
        WinLossRatio: 0.0,
        SessionKills: 0,
        SessionDeaths: 0,
        CurrentKillStreak: 0,
        BestKillStreak: 0,
        AuditFilesScanned: 0,
        RankProgressDisplay: "Helpless (0%)",
        Summary: "CQC Tracker: waiting for Statistics.CQC or CQC session",
        RecentMatches: Array.Empty<CqcManualMatchEntry>());
}
