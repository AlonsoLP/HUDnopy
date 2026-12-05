// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/CommunitySync/CommunitySyncHelpers.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Shared sanitization, commander resolution, and HTTP cooldown helpers for community sync clients.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Shared sanitization, commander resolution, and HTTP cooldown helpers for community sync clients.
/// </summary>
internal static class CommunitySyncHelpers
{
    internal const string SoftwareName = HttpClientHeaderDefaults.ProductName;
    internal static readonly string SoftwareVersion = HttpClientHeaderDefaults.ProductVersion;

    private static readonly FrozenSet<string> EddnForbiddenKeys = new[]
    {
        "ActiveFine", "CockpitBreach", "BoostUsed", "FuelLevel", "FuelUsed", "JumpDist",
        "Latitude", "Longitude", "Wanted", "MyReputation", "SquadronFaction",
        "HappiestSystem", "HomeSystem", "VoucherAmount", "IsNewEntry", "NewTraitsDiscovered",
        "Taxi", "Multicrew", "InSRV", "OnFoot", "Progress"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static bool IsRetryableHttpStatus(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;

    internal static string CleanCommanderName(string configured, string fallback)
    {
        string primary = HttpClientHeaderDefaults.CleanCommanderName(configured);
        if (HttpClientHeaderDefaults.IsValidCommanderName(primary))
            return primary;
        string secondary = HttpClientHeaderDefaults.CleanCommanderName(fallback);
        return HttpClientHeaderDefaults.IsValidCommanderName(secondary) ? secondary : "";
    }

    internal static bool IsBetaVersion(ShipState state) =>
        !string.IsNullOrWhiteSpace(state.GameVersion) &&
        state.GameVersion.Contains("beta", StringComparison.OrdinalIgnoreCase);

    internal static void ApplyRetryAfterCooldown(HttpResponseMessage response, ref long cooldownUntilTicks, TimeSpan defaultDelay)
    {
        TimeSpan delay = HttpClientHeaderDefaults.TryGetRetryAfterDelay(response, TimeSpan.FromMinutes(2)) ?? defaultDelay;
        Interlocked.Exchange(ref cooldownUntilTicks, DateTimeOffset.UtcNow.Add(delay).UtcTicks);
    }

    internal static Dictionary<string, object?> SanitizeElementToDictionary(
        JsonElement obj,
        bool preserveLatLon = false,
        bool stripEddnForbidden = true)
    {
        var dict = new Dictionary<string, object?>();
        if (obj.ValueKind != JsonValueKind.Object)
            return dict;
        foreach (var prop in obj.EnumerateObject())
        {
            if (stripEddnForbidden)
            {
                if (prop.Name.EndsWith("_Localised", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (EddnForbiddenKeys.Contains(prop.Name) &&
                    !(preserveLatLon && (prop.Name.Equals("Latitude", StringComparison.OrdinalIgnoreCase) ||
                                         prop.Name.Equals("Longitude", StringComparison.OrdinalIgnoreCase))))
                    continue;
            }
            dict[prop.Name] = SanitizeJsonValue(prop.Value, preserveLatLon, stripEddnForbidden);
        }
        return dict;
    }

    private static object? SanitizeJsonValue(JsonElement el, bool preserveLatLon = false, bool stripEddnForbidden = true) => el.ValueKind switch
    {
        JsonValueKind.Object => SanitizeElementToDictionary(el, preserveLatLon, stripEddnForbidden),
        JsonValueKind.Array => el.EnumerateArray().Select(item => SanitizeJsonValue(item, preserveLatLon, stripEddnForbidden)).ToList(),
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.TryGetInt64(out long l) ? l : (el.TryGetDouble(out double d) && double.IsFinite(d) ? d : 0.0),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };
}
