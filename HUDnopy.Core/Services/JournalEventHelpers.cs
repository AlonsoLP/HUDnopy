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
        if (root.ValueKind != JsonValueKind.Object)
            return false;

        static bool MatchesLifeSupport(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return false;

            string trimmed = name.Trim();
            if (trimmed.Equals("canopy", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("all", StringComparison.OrdinalIgnoreCase))
                return true;

            string normalized = trimmed
                .Replace("_", "", StringComparison.Ordinal)
                .Replace(" ", "", StringComparison.Ordinal);
            return normalized.Contains("lifesupport", StringComparison.OrdinalIgnoreCase) ||
                   normalized.Contains("canopy", StringComparison.OrdinalIgnoreCase);
        }

        if (root.TryGetProperty("Item", out var itemProp) &&
            itemProp.ValueKind == JsonValueKind.String &&
            MatchesLifeSupport(itemProp.GetString()))
            return true;

        if (root.TryGetProperty("Module", out var moduleProp) &&
            moduleProp.ValueKind == JsonValueKind.String &&
            MatchesLifeSupport(moduleProp.GetString()))
            return true;

        if (root.TryGetProperty("Item_Localised", out var locProp) &&
            locProp.ValueKind == JsonValueKind.String &&
            MatchesLifeSupport(locProp.GetString()))
            return true;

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
