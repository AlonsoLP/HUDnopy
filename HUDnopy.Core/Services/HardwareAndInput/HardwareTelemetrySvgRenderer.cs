// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/HardwareAndInput/HardwareTelemetrySvgRenderer.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Pure dependency-free SVG LCD tile renderer shared by HUDnopy.Core
//              and HUDnopy.OpenDeckBridge (NativeAOT-compatible).
// -----------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Net;

namespace HUDnopy.Services;

/// <summary>
/// Minimal primitive-only telemetry values consumed by <see cref="HardwareTelemetrySvgRenderer"/>.
/// Kept free of HUDnopy model dependencies so <c>HUDnopy.OpenDeckBridge</c> can link it directly.
/// </summary>
public readonly record struct HardwareSvgData(
    int FuelPct,
    int HullPct,
    bool ShieldsUp,
    double PipsSys,
    double PipsEng,
    double PipsWep,
    bool LandingGear,
    bool Hardpoints,
    bool CargoScoop,
    bool Lights,
    bool NightVision,
    bool FlightAssistOff,
    bool SilentRunning,
    bool Supercruise,
    bool Overheating,
    bool InDanger,
    bool BeingInterdicted,
    bool Docked,
    bool Landed,
    int LandingPad,
    string TargetName,
    bool TargetWanted,
    string ExoSpecies,
    int ExoSamples,
    bool ExoCanSample,
    string LedColorHex,
    string LedReason,
    string ShipContext = "flight",
    bool ScoActive = false,
    bool RadioPlaying = false,
    int RadioVolume = 80,
    int SarPodsCount = 0,
    int ActiveAlertsCount = 0,
    string HighestAlertSeverity = "none");

/// <summary>
/// Generates compact 144×144 SVG LCD icons and OpenAction-safe SVG data URIs
/// with zero raster/GDI dependencies.
/// </summary>
public static class HardwareTelemetrySvgRenderer
{
    public static readonly IReadOnlyList<string> SupportedIconKeys =
    [
        "pips",
        "fuel",
        "hull",
        "gear",
        "hardpoints",
        "shields",
        "heat",
        "pad",
        "scoop",
        "lights",
        "nv",
        "faoff",
        "silent",
        "sco",
        "exo",
        "target",
        "radio",
        "sar",
        "alerts",
        "led"
    ];

    private static double SafePip(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, 0.0, 4.0) : 0.0;

    public static string BuildSvgIcon(string? key, in HardwareSvgData snap)
    {
        string k = NormalizeKey(key);

        (string label, string val, string accent, string sub) = k switch
        {
            "pips" => (
                "PIPS",
                string.Create(CultureInfo.InvariantCulture, $"{SafePip(snap.PipsSys):0.#}/{SafePip(snap.PipsEng):0.#}/{SafePip(snap.PipsWep):0.#}"),
                "#FF9E2C",
                "SYS ENG WEP"),
            "fuel" => (
                "FUEL",
                snap.FuelPct >= 0 ? $"{snap.FuelPct}%" : "---",
                snap.FuelPct is >= 0 and < 25 ? "#FF2A2A" : "#38BDF8",
                snap.ScoActive ? "SCO ON" : "MAIN TANK"),
            "hull" => (
                "HULL",
                snap.HullPct >= 0 ? $"{snap.HullPct}%" : "---",
                snap.HullPct is >= 0 and < 40 ? "#FF2A2A" : "#34D399",
                snap.InDanger ? "DANGER" : "INTEGRITY"),
            "gear" => (
                "GEAR",
                snap.LandingGear ? "DOWN" : "UP",
                snap.LandingGear ? "#FFB300" : "#64748B",
                snap.Docked ? "DOCKED" : (snap.Landed ? "LANDED" : "FLIGHT")),
            "hardpoints" => (
                "WEPS",
                snap.Hardpoints ? "OUT" : "STOWED",
                snap.Hardpoints ? "#FF5500" : "#64748B",
                snap.BeingInterdicted ? "INTERDICT" : "HARDPOINTS"),
            "shields" => (
                "SHD",
                snap.ShieldsUp ? "UP" : "DOWN",
                snap.ShieldsUp ? "#38BDF8" : "#FF0055",
                snap.SilentRunning ? "SILENT" : "BARRIER"),
            "heat" => (
                "THERM",
                snap.Overheating ? "ALERT" : "NOM",
                snap.Overheating ? "#FF1A1A" : "#22C55E",
                snap.ScoActive ? "SCO HEAT" : "REACTOR"),
            "pad" => (
                "PAD",
                snap.LandingPad > 0 ? $"#{snap.LandingPad}" : "---",
                snap.LandingPad > 0 ? "#FFB300" : "#64748B",
                snap.Docked ? "DOCKED" : "ASSIGNED"),
            "scoop" => (
                "SCOOP",
                snap.CargoScoop ? "OPEN" : "CLOSED",
                snap.CargoScoop ? "#FFB300" : "#64748B",
                "CARGO"),
            "lights" => (
                "LIGHTS",
                snap.Lights ? "ON" : "OFF",
                snap.Lights ? "#FDE047" : "#64748B",
                "SHIP BEAM"),
            "nv" => (
                "N-VIS",
                snap.NightVision ? "ON" : "OFF",
                snap.NightVision ? "#34D399" : "#64748B",
                "OPTICS"),
            "faoff" => (
                "FA",
                snap.FlightAssistOff ? "OFF" : "ON",
                snap.FlightAssistOff ? "#F97316" : "#38BDF8",
                snap.FlightAssistOff ? "MANUAL" : "ASSIST"),
            "silent" => (
                "SILENT",
                snap.SilentRunning ? "ON" : "OFF",
                snap.SilentRunning ? "#EF4444" : "#64748B",
                snap.SilentRunning ? "NO SHD" : "NORMAL"),
            "sco" => (
                "SCO",
                snap.ScoActive ? "ACTIVE" : "READY",
                snap.ScoActive ? "#F97316" : (snap.Supercruise ? "#38BDF8" : "#64748B"),
                snap.Overheating ? "HOT" : (snap.Supercruise ? "SUPERCRUISE" : "STANDBY")),
            "exo" => (
                "EXO",
                snap.ExoSamples > 0 || !string.IsNullOrWhiteSpace(snap.ExoSpecies) ? $"{snap.ExoSamples}/3" : "---",
                snap.ExoCanSample ? "#34D399" : (snap.ExoSamples > 0 ? "#FFB300" : "#64748B"),
                TruncateUpper(string.IsNullOrWhiteSpace(snap.ExoSpecies) ? "BIOSCAN" : snap.ExoSpecies, 11)),
            "target" => (
                "TARGET",
                snap.TargetWanted ? "WANTED" : (string.IsNullOrWhiteSpace(snap.TargetName) ? "NONE" : "CLEAN"),
                snap.TargetWanted ? "#FF2A2A" : (string.IsNullOrWhiteSpace(snap.TargetName) ? "#64748B" : "#38BDF8"),
                TruncateUpper(string.IsNullOrWhiteSpace(snap.TargetName) ? "SCANNER" : snap.TargetName, 12)),
            "radio" => (
                "RADIO",
                snap.RadioPlaying ? $"{Math.Clamp(snap.RadioVolume, 0, 100)}%" : "OFF",
                snap.RadioPlaying ? "#22C55E" : "#64748B",
                snap.RadioPlaying ? "LIVE" : "STANDBY"),
            "sar" => (
                "SAR",
                snap.SarPodsCount > 0 ? $"{snap.SarPodsCount} T" : "0 T",
                snap.SarPodsCount > 0 ? "#F59E0B" : "#64748B",
                snap.SarPodsCount > 0 ? "RESCUE" : "CLEAR"),
            "alerts" => (
                "ALERTS",
                snap.ActiveAlertsCount > 0 ? $"{snap.ActiveAlertsCount}" : "0",
                ResolveAlertAccent(snap.ActiveAlertsCount, snap.HighestAlertSeverity),
                snap.ActiveAlertsCount > 0 ? "TAP DISMISS" : "ALL CLEAR"),
            _ => (
                "LED",
                TruncateUpper(string.IsNullOrWhiteSpace(snap.LedReason) ? "NORMAL" : snap.LedReason, 10),
                SafeHex(snap.LedColorHex, "#FF7100"),
                TruncateUpper(string.IsNullOrWhiteSpace(snap.ShipContext) ? "FLIGHT" : snap.ShipContext, 11))
        };

        return RenderTile(label, val, accent, sub);
    }

    public static string BuildOfflineSvgIcon(string? key)
    {
        string k = NormalizeKey(key);
        string label = k switch
        {
            "led" => "HUDNOPY",
            _ => TruncateUpper(k, 8)
        };
        return RenderTile(label, "OFFLINE", "#475569", "NO LINK");
    }

    /// <summary>
    /// Encodes SVG markup as an OpenDeck / Elgato-safe <c>data:image/svg+xml;charset=utf-8,</c> URI
    /// using <see cref="Uri.EscapeDataString"/> so special and UTF-8 characters remain valid.
    /// </summary>
    private static readonly SearchValues<char> CompactReplaceChars = SearchValues.Create("\r\n\"");

    public static string ToSvgDataUri(string svg)
    {
        if (string.IsNullOrEmpty(svg))
            return "";

        string compact = svg.AsSpan().IndexOfAny(CompactReplaceChars) >= 0
            ? svg.Replace("\r", "", StringComparison.Ordinal)
                 .Replace("\n", "", StringComparison.Ordinal)
                 .Replace("\"", "'", StringComparison.Ordinal)
            : svg;

        return "data:image/svg+xml;charset=utf-8," + Uri.EscapeDataString(compact);
    }

    private static string NormalizeKey(string? key)
    {
        string k = (key ?? "").Trim().ToLowerInvariant();
        if (k.EndsWith(".svg", StringComparison.Ordinal))
            k = k[..^4];
        return string.IsNullOrEmpty(k) ? "led" : k;
    }

    private static string ResolveAlertAccent(int count, string? severity)
    {
        if (count <= 0)
            return "#22C55E";
        string s = (severity ?? "").Trim().ToLowerInvariant();
        if (s is "critical" or "danger" or "error")
            return "#FF1A1A";
        if (s is "warning" or "warn")
            return "#F59E0B";
        return "#38BDF8";
    }

    private static string SafeHex(string? hex, string fallback)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return fallback;
        string h = hex.Trim();
        if (h.Length == 7 && h[0] == '#')
        {
            for (int i = 1; i < 7; i++)
            {
                char c = h[i];
                bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex)
                    return fallback;
            }
            return h.ToUpperInvariant();
        }
        return fallback;
    }

    private static string StripXmlControlChars(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "";
        bool needsClean = false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c < 0x20 || c == 0x7F || c is '\uFFFE' or '\uFFFF')
            {
                needsClean = true;
                break;
            }
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                    i++;
                else
                {
                    needsClean = true;
                    break;
                }
            }
            else if (char.IsLowSurrogate(c))
            {
                needsClean = true;
                break;
            }
        }
        if (!needsClean)
            return value;
        var chars = new char[value.Length];
        int n = 0;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c < 0x20 || c == 0x7F || c is '\uFFFE' or '\uFFFF')
                continue;
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    chars[n++] = c;
                    chars[n++] = value[++i];
                }
                continue;
            }
            if (char.IsLowSurrogate(c))
                continue;
            chars[n++] = c;
        }
        return new string(chars, 0, n);
    }

    private static string TruncateUpper(string value, int maxLen)
    {
        string cleaned = StripXmlControlChars(value).Trim().ToUpperInvariant();
        if (cleaned.Length <= maxLen)
            return cleaned;
        int len = Math.Max(0, maxLen);
        if (len > 0 && char.IsHighSurrogate(cleaned[len - 1]))
            len--;
        return cleaned[..len];
    }

    private static string RenderTile(string label, string value, string accent, string sub)
    {
        string safeLabel = StripXmlControlChars(label);
        string safeVal = StripXmlControlChars(value);
        string safeAccent = StripXmlControlChars(accent);
        string safeSub = StripXmlControlChars(sub);
        string escLabel = WebUtility.HtmlEncode(safeLabel);
        string escVal = WebUtility.HtmlEncode(safeVal);
        string escAccent = WebUtility.HtmlEncode(safeAccent);
        string escSub = WebUtility.HtmlEncode(safeSub);
        int valSize = safeVal.Length >= 8 ? 22 : (safeVal.Length >= 6 ? 25 : 29);

        return $"<svg xmlns='http://www.w3.org/2000/svg' width='144' height='144' viewBox='0 0 144 144'>" +
               $"<rect width='144' height='144' rx='18' fill='#0B1018' stroke='{escAccent}' stroke-width='5'/>" +
               $"<text x='72' y='44' text-anchor='middle' font-family='Segoe UI, Arial, sans-serif' font-size='20' font-weight='700' fill='{escAccent}'>{escLabel}</text>" +
               $"<text x='72' y='92' text-anchor='middle' font-family='Consolas, monospace' font-size='{valSize}' font-weight='700' fill='#F8FAFC'>{escVal}</text>" +
               $"<text x='72' y='124' text-anchor='middle' font-family='Segoe UI, Arial, sans-serif' font-size='13' font-weight='600' fill='#94A3B8'>{escSub}</text>" +
               $"</svg>";
    }
}
