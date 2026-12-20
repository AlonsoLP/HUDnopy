// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Platform/AlertModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Domain models for alert severity, rules, notifications, and audio cues.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using HUDnopy.Localization;

namespace HUDnopy.Models;

/// <summary>
/// Domain models for alert severity, rules, notifications, and audio cues.
/// </summary>
public enum AlertSeverity
{
    Information,
    Warning,
    Critical
}

public sealed class AlertChannelPreferences
{
    public bool VisualEnabled { get; set; } = true;
    public string VisualStyle { get; set; } = "popup"; // "popup" | "banner"
    public bool SoundEnabled { get; set; }
    public string SoundProfile { get; set; } = "Auto";
    public bool VoiceEnabled { get; set; }

    public static string NormalizeVisualStyle(string? style) =>
        string.Equals(style?.Trim(), "banner", StringComparison.OrdinalIgnoreCase)
            ? "banner"
            : "popup";
}

public sealed record AlertDefinition(string Id, string Name, string Description);

public sealed record AlertNotification(
    string Id,
    string AlertId,
    string Title,
    string Message,
    AlertSeverity Severity,
    DateTimeOffset Timestamp)
{
    internal AlertLocalization? Localization { get; init; }
}

public static class AlertDefinitions
{
    public static IReadOnlyList<AlertDefinition> All { get; } = AlertTranslations.ForLanguage("en-GB");

    public static IReadOnlyList<AlertDefinition> ForLanguage(string language) =>
        AlertTranslations.ForLanguage(language);

    private static readonly FrozenSet<string> DefaultBannerAlertIds = FrozenSet.ToFrozenSet(
    [
        "fuel-low", "fuel-critical", "overheating", "heat-damage", "hull-critical",
        "shields-down", "cockpit-breach", "interdiction", "under-attack", "high-gravity",
        "silent-running", "mission-expiry", "carrier-jump-countdown", "carrier-tritium-low"
    ], StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ConditionAlertIds = FrozenSet.ToFrozenSet(
    [
        "fuel-low", "fuel-critical", "overheating", "hull-critical",
        "shields-down", "interdiction", "danger", "cockpit-breach", "mission-expiry",
        "high-gravity", "silent-running", "carrier-tritium-low", "carrier-jump-countdown",
        "heat-damage", "under-attack"
    ], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Returns whether the specified alert ID represents an ongoing stateful condition.
    /// </summary>
    public static bool IsConditionAlert(string? alertId) =>
        !string.IsNullOrWhiteSpace(alertId) && ConditionAlertIds.Contains(alertId);

    public static Dictionary<string, AlertChannelPreferences> CreateDefaultPreferences()
    {
        var preferences = new Dictionary<string, AlertChannelPreferences>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in All)
        {
            preferences[definition.Id] = new AlertChannelPreferences
            {
                VisualStyle = DefaultBannerAlertIds.Contains(definition.Id) ? "banner" : "popup"
            };
        }
        return preferences;
    }
}
