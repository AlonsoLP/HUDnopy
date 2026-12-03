// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/JournalEventHelpers.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Shared JSON parsing helpers for Elite Dangerous Journal events.
// -----------------------------------------------------------------------------

using System;
using System.Text.Json;

namespace HUDnopy.Services;

/// <summary>
/// Shared JSON parsing helpers for Elite Dangerous Journal events.
/// </summary>
internal static class JournalEventHelpers
{
    internal static bool IsLifeSupportRepair(JsonElement root)
    {
        static bool MatchesLifeSupport(string? name) =>
            !string.IsNullOrWhiteSpace(name) &&
            name.Replace("_", "", StringComparison.Ordinal)
                .Replace(" ", "", StringComparison.Ordinal)
                .Contains("lifesupport", StringComparison.OrdinalIgnoreCase);

        foreach (string propertyName in new[] { "Item", "Module" })
        {
            if (root.TryGetProperty(propertyName, out var item) &&
                item.ValueKind == JsonValueKind.String &&
                MatchesLifeSupport(item.GetString()))
                return true;
        }

        if (root.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in items.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.String && MatchesLifeSupport(entry.GetString()))
                    return true;
            }
        }

        return false;
    }
}
