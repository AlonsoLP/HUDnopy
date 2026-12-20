// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/AiCopilot/CadetTutorModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Models for New Commander / Cadet Tutor milestone coaching cards.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Serialization;

namespace HUDnopy.Models;

/// <summary>
/// Concise two-sentence coaching tip emitted when a commander reaches an operational milestone for the first time.
/// </summary>
public sealed record CadetMilestoneTip(
    string MilestoneId,
    string Title,
    string Explanation,
    DateTimeOffset TriggeredAtUtc)
{
    [JsonIgnore]
    public string TimeDisplay => TriggeredAtUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
}

/// <summary>
/// Live snapshot of Cadet Tutor mode state, completed milestone count, and latest advice.
/// </summary>
public sealed record CadetTutorSnapshot(
    bool Enabled,
    bool SpeakTts,
    int CompletedCount,
    int TotalMilestones,
    string LatestTipTitle,
    string LatestTipText,
    string StatusBadge,
    string Summary,
    IReadOnlyList<CadetMilestoneTip> RecentTips)
{
    public static readonly CadetTutorSnapshot Empty = new(
        Enabled: false,
        SpeakTts: true,
        CompletedCount: 0,
        TotalMilestones: 16,
        LatestTipTitle: "",
        LatestTipText: "",
        StatusBadge: "OFF",
        Summary: "Cadet Tutor disabled",
        RecentTips: Array.Empty<CadetMilestoneTip>());
}
