// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/CommunitySync/CommunitySyncHelpers.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Shared sanitization, commander resolution, and HTTP cooldown helpers for community sync clients.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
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

    internal static (bool HideLocation, bool HideCarrier, bool HideTargetsAndCmdr, bool HideCredits) CaptureGlobalPrivacyFlagsLocked(AppConfig cfg)
    {
        var p = StreamerPrivacyService.CaptureSettings(cfg);
        if (!p.Enabled || string.Equals(p.Scope, "obs-only", StringComparison.OrdinalIgnoreCase))
            return (false, false, false, false);
        return (p.HideLocation, p.HideCarrier, p.HideTargetsAndCmdr, p.HideCredits);
    }

    internal static (bool HideLocation, bool HideCarrier, bool HideTargetsAndCmdr, bool HideCredits) CaptureGlobalPrivacyFlags(ConfigService configService)
    {
        lock (ConfigService.StateSyncRoot)
            return CaptureGlobalPrivacyFlagsLocked(configService.Current);
    }

    internal static bool IsGlobalEddnOrEdsmPaused(ConfigService configService)
    {
        var (hideLoc, hideCarrier, hideCmdr, _) = CaptureGlobalPrivacyFlags(configService);
        return hideLoc || hideCarrier || hideCmdr;
    }

    internal static bool IsGlobalInaraPaused(ConfigService configService)
    {
        var (hideLoc, hideCarrier, hideCmdr, hideCredits) = CaptureGlobalPrivacyFlags(configService);
        return hideLoc || hideCarrier || hideCmdr || hideCredits;
    }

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

    internal static bool HasFiniteStarPos(double[]? sp) =>
        sp is { Length: 3 } &&
        double.IsFinite(sp[0]) &&
        double.IsFinite(sp[1]) &&
        double.IsFinite(sp[2]);

    internal static void ExtendCooldownUntil(ref long cooldownUntilTicks, long candidateTicks)
    {
        long current = Interlocked.Read(ref cooldownUntilTicks);
        while (candidateTicks > current)
        {
            long prev = Interlocked.CompareExchange(ref cooldownUntilTicks, candidateTicks, current);
            if (prev == current)
                return;
            current = prev;
        }
    }

    internal static void ApplyRetryAfterCooldown(HttpResponseMessage response, ref long cooldownUntilTicks, TimeSpan defaultDelay)
    {
        TimeSpan delay = HttpClientHeaderDefaults.TryGetRetryAfterDelay(response, TimeSpan.FromMinutes(2)) ?? defaultDelay;
        ExtendCooldownUntil(ref cooldownUntilTicks, DateTimeOffset.UtcNow.Add(delay).UtcTicks);
    }

    internal static Dictionary<string, object?> SanitizeElementToDictionary(
        JsonElement obj,
        bool preserveLatLon = false,
        bool stripEddnForbidden = true)
    {
        var dict = new Dictionary<string, object?>(8);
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

    private static object? SanitizeJsonValue(JsonElement el, bool preserveLatLon, bool stripEddnForbidden) => el.ValueKind switch
    {
        JsonValueKind.Object => SanitizeElementToDictionary(el, preserveLatLon, stripEddnForbidden),
        JsonValueKind.Array => SanitizeArray(el, preserveLatLon, stripEddnForbidden),
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.TryGetInt64(out long l) ? (object)l : (el.TryGetDouble(out double d) && double.IsFinite(d) ? d : 0.0),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };

    private static List<object?> SanitizeArray(JsonElement arr, bool preserveLatLon, bool stripEddnForbidden)
    {
        var list = new List<object?>(arr.GetArrayLength());
        foreach (var item in arr.EnumerateArray())
            list.Add(SanitizeJsonValue(item, preserveLatLon, stripEddnForbidden));
        return list;
    }
}
