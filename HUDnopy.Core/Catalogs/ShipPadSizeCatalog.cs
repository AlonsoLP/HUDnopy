// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Catalogs/ShipPadSizeCatalog.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Static catalog mapping all Elite Dangerous ship chassis (incl.
//              modern SCO hulls) to Small (S), Medium (M), or Large (L) pads.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;

namespace HUDnopy.Services;

/// <summary>
/// Resolves official Elite Dangerous ship landing pad requirements (<c>S</c>, <c>M</c>, <c>L</c>)
/// and compares them against station/outpost landing pad limits.
/// </summary>
public static class ShipPadSizeCatalog
{
    private static readonly FrozenDictionary<string, string> ShipPads =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // Small Pads
            ["sidewinder"] = "S",
            ["eagle"] = "S",
            ["hauler"] = "S",
            ["adder"] = "S",
            ["empire_eagle"] = "S",
            ["imperial eagle"] = "S",
            ["viper"] = "S",
            ["viper mk iii"] = "S",
            ["viper_mkiv"] = "S",
            ["viper mk iv"] = "S",
            ["cobramkiii"] = "S",
            ["cobra mk iii"] = "S",
            ["cobramkiv"] = "S",
            ["cobra mk iv"] = "S",
            ["cobramkv"] = "S",
            ["cobra mk v"] = "S",
            ["diamondback"] = "S",
            ["diamondback scout"] = "S",
            ["diamondbackxl"] = "S",
            ["diamondback explorer"] = "S",
            ["dolphin"] = "S",
            ["empire_courier"] = "S",
            ["imperial courier"] = "S",
            ["vulture"] = "S",

            // Medium Pads
            ["typex"] = "M",
            ["alliance chieftain"] = "M",
            ["typex_2"] = "M",
            ["alliance crusader"] = "M",
            ["typex_3"] = "M",
            ["alliance challenger"] = "M",
            ["asp"] = "M",
            ["asp explorer"] = "M",
            ["asp_scout"] = "M",
            ["asp scout"] = "M",
            ["federation_dropship"] = "M",
            ["federal dropship"] = "M",
            ["federation_dropship_mkii"] = "M",
            ["federal assault ship"] = "M",
            ["federation_gunship"] = "M",
            ["federal gunship"] = "M",
            ["ferdelance"] = "M",
            ["fer-de-lance"] = "M",
            ["independant_trader"] = "M",
            ["keelback"] = "M",
            ["krait_mkii"] = "M",
            ["kraitmkii"] = "M",
            ["krait mk ii"] = "M",
            ["krait_light"] = "M",
            ["kraitphantom"] = "M",
            ["krait phantom"] = "M",
            ["mamba"] = "M",
            ["mandalay"] = "M",
            ["python"] = "M",
            ["python_nx"] = "M",
            ["python mk ii"] = "M",
            ["type6"] = "M",
            ["type-6 transporter"] = "M",
            ["type8"] = "M",
            ["type-8 transporter"] = "M",
            ["corsair"] = "M",

            // Large Pads
            ["anaconda"] = "L",
            ["beluga liner"] = "L",
            ["belugaliner"] = "L",
            ["federation_corvette"] = "L",
            ["federal corvette"] = "L",
            ["cutter"] = "L",
            ["imperial cutter"] = "L",
            ["empire_trader"] = "L",
            ["imperial clipper"] = "L",
            ["orca"] = "L",
            ["type7"] = "L",
            ["type-7 transporter"] = "L",
            ["type9"] = "L",
            ["type-9 heavy"] = "L",
            ["type9_military"] = "L",
            ["type-10 defender"] = "L",
            ["panthermkii"] = "L",
            ["panther clipper mk ii"] = "L"
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> CompactShipPads = BuildCompactShipPads();

    private static FrozenDictionary<string, string> BuildCompactShipPads()
    {
        var map = new Dictionary<string, string>(ShipPads.Count, StringComparer.Ordinal);
        foreach (var kv in ShipPads)
        {
            string compact = NormalizeCompact(kv.Key);
            if (!string.IsNullOrEmpty(compact))
                map.TryAdd(compact, kv.Value);
        }
        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public static string ResolveShipPadSize(string? shipInternal, string? shipDisplay = null)
    {
        if (TryMatch(shipInternal, out var size))
            return size;
        if (TryMatch(shipDisplay, out size))
            return size;
        return "?";
    }

    public static string InferStationMaxPadSize(string? stationType, string? explicitPad = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPad))
        {
            string p = explicitPad.Trim().ToUpperInvariant();
            if (p is "S" or "M" or "L")
                return p;
            if (p.StartsWith("LARGE", StringComparison.Ordinal)) return "L";
            if (p.StartsWith("MED", StringComparison.Ordinal)) return "M";
            if (p.StartsWith("SMALL", StringComparison.Ordinal)) return "S";
        }

        if (string.IsNullOrWhiteSpace(stationType))
            return "?";

        string st = stationType.Trim();
        if (st.Contains("coriolis", StringComparison.OrdinalIgnoreCase) ||
            st.Contains("orbis", StringComparison.OrdinalIgnoreCase) ||
            st.Contains("ocellus", StringComparison.OrdinalIgnoreCase) ||
            st.Contains("asteroidbase", StringComparison.OrdinalIgnoreCase) ||
            st.Contains("megaship", StringComparison.OrdinalIgnoreCase) ||
            st.Contains("fleetcarrier", StringComparison.OrdinalIgnoreCase) ||
            st.Contains("crater", StringComparison.OrdinalIgnoreCase) ||
            st.Contains("surfacestation", StringComparison.OrdinalIgnoreCase) ||
            st.Contains("planetary", StringComparison.OrdinalIgnoreCase) ||
            st.Contains("starport", StringComparison.OrdinalIgnoreCase) ||
            st.Contains("bernal", StringComparison.OrdinalIgnoreCase))
        {
            return "L";
        }

        if (st.Contains("outpost", StringComparison.OrdinalIgnoreCase))
            return "M";

        return "?";
    }

    public static bool IsCompatible(string shipPad, string stationMaxPad)
    {
        int shipRank = PadRank(shipPad);
        int stRank = PadRank(stationMaxPad);
        if (shipRank == 0 || stRank == 0)
            return true;
        return shipRank <= stRank;
    }

    private static int PadRank(string? pad) => (pad ?? "").Trim().ToUpperInvariant() switch
    {
        "S" => 1,
        "M" => 2,
        "L" => 3,
        _ => 0
    };

    private static bool TryMatch(string? raw, out string size)
    {
        size = "?";
        if (string.IsNullOrWhiteSpace(raw) || raw == "---")
            return false;

        string trimmed = raw.Trim();
        if (ShipPads.TryGetValue(trimmed, out var exact))
        {
            size = exact;
            return true;
        }

        string compact = NormalizeCompact(trimmed);
        if (CompactShipPads.TryGetValue(compact, out var compactMatch))
        {
            size = compactMatch;
            return true;
        }
        return false;
    }

    private static string NormalizeCompact(string s)
    {
        Span<char> buf = s.Length <= 128 ? stackalloc char[s.Length] : new char[s.Length];
        int n = 0;
        foreach (char c in s)
        {
            if (char.IsLetterOrDigit(c))
                buf[n++] = char.ToLowerInvariant(c);
        }
        return new string(buf[..n]);
    }
}
