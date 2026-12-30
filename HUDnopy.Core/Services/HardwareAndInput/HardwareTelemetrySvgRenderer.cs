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
using System.Text;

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
    string HighestAlertSeverity = "none",
    string RouteNextSystem = "",
    int RouteRemaining = 0,
    int CargoUsed = 0,
    int CargoCapacity = 0,
    double GravityG = 0,
    bool CanopyBreached = false,
    int CanopyOxygenSec = 0,
    string CovasState = "off",
    string RebuyRisk = "unknown",
    int RebuyCount = -1,
    bool NightMode = false);

internal enum HardwareBarKind
{
    None = 0,
    Horizontal = 1,
    ExoSegments = 2,
    Pips = 3
}

internal readonly record struct HardwareTileSpec(
    string Label,
    string Value,
    string AccentHex,
    string Sub,
    bool NightMode,
    HardwareBarKind BarKind,
    int BarPercent,
    int ExoFilled,
    double PipsSys,
    double PipsEng,
    double PipsWep);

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
        "route",
        "cargo",
        "gravity",
        "canopy",
        "covas",
        "rebuy",
        "led"
    ];

    private static double SafePip(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, 0.0, 4.0) : 0.0;

    internal static HardwareTileSpec ResolveTileSpec(string? key, in HardwareSvgData snap, string? customLabel = null)
    {
        string k = NormalizeKey(key);
        double safeGrav = double.IsFinite(snap.GravityG) && snap.GravityG > 0 ? snap.GravityG : 0.0;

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
            "route" => (
                "ROUTE",
                snap.RouteRemaining > 0 ? $"{snap.RouteRemaining} J" : "CLEAR",
                snap.RouteRemaining > 0 ? "#38BDF8" : "#64748B",
                snap.RouteRemaining > 0 ? TruncateUpper(string.IsNullOrWhiteSpace(snap.RouteNextSystem) ? "ACTIVE" : snap.RouteNextSystem, 12) : "NO ROUTE"),
            "cargo" => (
                "CARGO",
                snap.CargoCapacity > 0 ? $"{Math.Max(0, snap.CargoUsed)}/{snap.CargoCapacity}" : $"{Math.Max(0, snap.CargoUsed)} T",
                snap.CargoCapacity > 0 && snap.CargoUsed >= snap.CargoCapacity ? "#F59E0B" : (snap.CargoUsed > 0 ? "#38BDF8" : "#64748B"),
                snap.CargoCapacity > 0 ? $"{(int)Math.Round(Math.Clamp(Math.Max(0, snap.CargoUsed) * 100.0 / snap.CargoCapacity, 0.0, 100.0))}% FULL" : "HOLD"),
            "gravity" => (
                "GRAV",
                safeGrav > 0 ? string.Create(CultureInfo.InvariantCulture, $"{safeGrav:0.00}G") : "---",
                safeGrav >= 2.0 ? "#FF1A1A" : (safeGrav >= 1.0 ? "#F59E0B" : (safeGrav > 0 ? "#34D399" : "#64748B")),
                safeGrav >= 2.0 ? "HIGH-G" : (safeGrav >= 1.0 ? "CAUTION" : (safeGrav > 0 ? "SURFACE" : "SPACE"))),
            "canopy" => (
                "CANOPY",
                snap.CanopyBreached ? FormatMmSs(snap.CanopyOxygenSec) : "INTACT",
                snap.CanopyBreached ? (snap.CanopyOxygenSec <= 120 ? "#FF1A1A" : "#F97316") : "#22C55E",
                snap.CanopyBreached ? "BREACH O2" : "SEALED"),
            "covas" => (snap.CovasState ?? "").Trim().ToLowerInvariant() switch
            {
                "speaking" => ("COVAS", "SPEAK", "#A855F7", "VOICE"),
                "thinking" => ("COVAS", "BUSY", "#38BDF8", "AI THINK"),
                "ready" => ("COVAS", "READY", "#22C55E", "ONLINE"),
                _ => ("COVAS", "OFF", "#64748B", "DISABLED")
            },
            "rebuy" => (snap.RebuyRisk ?? "").Trim().ToLowerInvariant() switch
            {
                "hidden" => ("REBUY", "HIDDEN", "#64748B", "PRIVACY"),
                "critical" => ("REBUY", "RISK", "#FF1A1A", "NO REBUY"),
                "warning" => ("REBUY", snap.RebuyCount >= 0 ? $"{snap.RebuyCount}x" : "LOW", "#F59E0B", "LOW COVER"),
                "safe" => ("REBUY", snap.RebuyCount >= 0 ? $"{snap.RebuyCount}x" : "SAFE", "#22C55E", "COVERED"),
                _ => ("REBUY", "---", "#64748B", "AUDIT")
            },
            _ => (
                "LED",
                TruncateUpper(string.IsNullOrWhiteSpace(snap.LedReason) ? "NORMAL" : snap.LedReason, 10),
                SafeHex(snap.LedColorHex, "#FF7100"),
                TruncateUpper(string.IsNullOrWhiteSpace(snap.ShipContext) ? "FLIGHT" : snap.ShipContext, 11))
        };

        if (!string.IsNullOrWhiteSpace(customLabel))
        {
            string cleanCustom = TruncateUpper(customLabel, 10);
            if (!string.IsNullOrEmpty(cleanCustom))
            {
                if (k == "led")
                {
                    label = "ACTION";
                    val = cleanCustom;
                }
                else
                {
                    label = cleanCustom;
                }
            }
        }

        string effectiveAccent = snap.NightMode ? ApplyNightModeAccent(accent) : accent;
        HardwareBarKind barKind = HardwareBarKind.None;
        int barPct = 0;
        int exoFilled = 0;
        switch (k)
        {
            case "fuel" when snap.FuelPct >= 0:
                barKind = HardwareBarKind.Horizontal;
                barPct = Math.Clamp(snap.FuelPct, 0, 100);
                break;
            case "hull" when snap.HullPct >= 0:
                barKind = HardwareBarKind.Horizontal;
                barPct = Math.Clamp(snap.HullPct, 0, 100);
                break;
            case "cargo" when snap.CargoCapacity > 0:
                barKind = HardwareBarKind.Horizontal;
                barPct = (int)Math.Round(Math.Clamp(Math.Max(0, snap.CargoUsed) * 100.0 / snap.CargoCapacity, 0.0, 100.0));
                break;
            case "radio" when snap.RadioPlaying:
                barKind = HardwareBarKind.Horizontal;
                barPct = Math.Clamp(snap.RadioVolume, 0, 100);
                break;
            case "exo":
                barKind = HardwareBarKind.ExoSegments;
                exoFilled = Math.Clamp(snap.ExoSamples, 0, 3);
                break;
            case "pips":
                barKind = HardwareBarKind.Pips;
                break;
        }

        return new HardwareTileSpec(
            Label: label,
            Value: val,
            AccentHex: effectiveAccent,
            Sub: sub,
            NightMode: snap.NightMode,
            BarKind: barKind,
            BarPercent: barPct,
            ExoFilled: exoFilled,
            PipsSys: SafePip(snap.PipsSys),
            PipsEng: SafePip(snap.PipsEng),
            PipsWep: SafePip(snap.PipsWep));
    }

    internal static HardwareTileSpec ResolveOfflineTileSpec(string? key, string? customLabel = null)
    {
        string k = NormalizeKey(key);
        string label = !string.IsNullOrWhiteSpace(customLabel)
            ? TruncateUpper(customLabel, 10)
            : (k == "led" ? "HUDNOPY" : TruncateUpper(k, 8));
        if (string.IsNullOrEmpty(label))
            label = "HUDNOPY";
        return new HardwareTileSpec(label, "OFFLINE", "#475569", "NO LINK", false, HardwareBarKind.None, 0, 0, 0, 0, 0);
    }

    internal static string ResolveEffectiveDialAccent(string? accentHex, bool nightMode)
    {
        string raw = SafeHex(accentHex, "#FF9E2C");
        return nightMode ? ApplyNightModeAccent(raw) : raw;
    }

    public static string BuildSvgIcon(string? key, in HardwareSvgData snap, string? customLabel = null)
    {
        var spec = ResolveTileSpec(key, in snap, customLabel);
        string trackHex = spec.NightMode ? "#2B0A0A" : "#1E293B";
        string? barSvg = BuildTileBarSvg(in spec, trackHex);
        return RenderTile(spec.Label, spec.Value, spec.AccentHex, spec.Sub, barSvg, spec.NightMode);
    }

    private static string FormatMmSs(int seconds)
    {
        int s = Math.Max(0, seconds);
        int mins = Math.Min(99, s / 60);
        int secs = s % 60;
        return string.Create(CultureInfo.InvariantCulture, $"{mins}:{secs:00}");
    }

    private static string ApplyNightModeAccent(string hex)
    {
        string normalized = SafeHex(hex, "#FF7100");
        return normalized switch
        {
            "#64748B" or "#475569" => "#6B2323",
            "#FF1A1A" or "#FF2A2A" or "#FF0055" or "#EF4444" => "#FF1A1A",
            "#F59E0B" or "#FFB300" or "#F97316" or "#FF9E2C" or "#FF5500" or "#FDE047" => "#FF5722",
            _ => "#E53935"
        };
    }

    private static string BuildHorizontalBar(int percent, string accentHex, string trackHex)
    {
        int pct = Math.Clamp(percent, 0, 100);
        int w = (int)Math.Round(104.0 * pct / 100.0);
        string escAccent = WebUtility.HtmlEncode(accentHex);
        string escTrack = WebUtility.HtmlEncode(trackHex);
        return $"<rect x='20' y='96' width='104' height='10' rx='5' fill='{escTrack}'/>" +
               (w > 0 ? $"<rect x='20' y='96' width='{w}' height='10' rx='5' fill='{escAccent}'/>" : "");
    }

    private static string? BuildTileBarSvg(in HardwareTileSpec spec, string trackHex)
    {
        string escTrack = WebUtility.HtmlEncode(trackHex);
        switch (spec.BarKind)
        {
            case HardwareBarKind.Horizontal:
                return BuildHorizontalBar(spec.BarPercent, spec.AccentHex, trackHex);
            case HardwareBarKind.ExoSegments:
            {
                int filled = Math.Clamp(spec.ExoFilled, 0, 3);
                string escAccent = WebUtility.HtmlEncode(spec.AccentHex);
                var sb = new StringBuilder(192);
                for (int i = 0; i < 3; i++)
                {
                    int x = 20 + i * 36;
                    sb.Append($"<rect x='{x}' y='96' width='32' height='10' rx='4' fill='{(i < filled ? escAccent : escTrack)}'/>");
                }
                return sb.ToString();
            }
            case HardwareBarKind.Pips:
            {
                string cSys = spec.NightMode ? "#E53935" : "#38BDF8";
                string cEng = spec.NightMode ? "#FF5722" : "#F59E0B";
                string cWep = spec.NightMode ? "#FF1A1A" : "#EF4444";
                int wSys = (int)Math.Round(32.0 * spec.PipsSys / 4.0);
                int wEng = (int)Math.Round(32.0 * spec.PipsEng / 4.0);
                int wWep = (int)Math.Round(32.0 * spec.PipsWep / 4.0);
                return $"<rect x='20' y='96' width='32' height='10' rx='4' fill='{escTrack}'/>" +
                       (wSys > 0 ? $"<rect x='20' y='96' width='{wSys}' height='10' rx='4' fill='{cSys}'/>" : "") +
                       $"<rect x='56' y='96' width='32' height='10' rx='4' fill='{escTrack}'/>" +
                       (wEng > 0 ? $"<rect x='56' y='96' width='{wEng}' height='10' rx='4' fill='{cEng}'/>" : "") +
                       $"<rect x='92' y='96' width='32' height='10' rx='4' fill='{escTrack}'/>" +
                       (wWep > 0 ? $"<rect x='92' y='96' width='{wWep}' height='10' rx='4' fill='{cWep}'/>" : "");
            }
            default:
                return null;
        }
    }

    public static string BuildOfflineSvgIcon(string? key, string? customLabel = null)
    {
        var spec = ResolveOfflineTileSpec(key, customLabel);
        return RenderTile(spec.Label, spec.Value, spec.AccentHex, spec.Sub);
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

    /// <summary>
    /// Encodes SVG markup as a <c>data:image/svg+xml;base64,</c> URI for hosts such as
    /// StreamDock / Mirabox / Ajazz / VSDinside clones whose Qt web/image engines mishandle
    /// UTF-8 percent-encoded SVG data URIs.
    /// </summary>
    public static string ToSvgBase64DataUri(string svg)
    {
        if (string.IsNullOrEmpty(svg))
            return "";
        return "data:image/svg+xml;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(svg));
    }

    /// <summary>
    /// Renders a 144×144 encoder dial tile with a horizontal progress bar as an image fallback
    /// for StreamDock / clone hosts that do not support the <c>$B1</c> <c>setFeedback</c> layout.
    /// </summary>
    public static string BuildDialSvgIcon(string? title, string? value, int indicatorPercent, string? accentHex = null, bool nightMode = false)
    {
        string safeTitle = StripXmlControlChars(title);
        string safeVal = StripXmlControlChars(value);
        string rawAccent = SafeHex(accentHex, "#FF9E2C");
        string safeAccent = nightMode ? ApplyNightModeAccent(rawAccent) : rawAccent;
        string bgHex = nightMode ? "#0E0303" : "#0B1018";
        string valHex = nightMode ? "#FFCCBB" : "#F8FAFC";
        string trackHex = nightMode ? "#2B0A0A" : "#1E293B";
        string escTitle = WebUtility.HtmlEncode(safeTitle);
        string escVal = WebUtility.HtmlEncode(safeVal);
        string escAccent = WebUtility.HtmlEncode(safeAccent);
        int pct = Math.Clamp(indicatorPercent, 0, 100);
        int barWidth = (int)Math.Round(104.0 * pct / 100.0);
        int valSize = safeVal.Length >= 8 ? 22 : (safeVal.Length >= 6 ? 25 : 29);

        return $"<svg xmlns='http://www.w3.org/2000/svg' width='144' height='144' viewBox='0 0 144 144'>" +
               $"<rect width='144' height='144' rx='18' fill='{bgHex}' stroke='{escAccent}' stroke-width='5'/>" +
               $"<text x='72' y='44' text-anchor='middle' font-family='Segoe UI, Arial, sans-serif' font-size='18' font-weight='700' fill='{escAccent}'>{escTitle}</text>" +
               $"<text x='72' y='90' text-anchor='middle' font-family='Consolas, monospace' font-size='{valSize}' font-weight='700' fill='{valHex}'>{escVal}</text>" +
               $"<rect x='20' y='110' width='104' height='12' rx='6' fill='{trackHex}'/>" +
               (barWidth > 0 ? $"<rect x='20' y='110' width='{barWidth}' height='12' rx='6' fill='{escAccent}'/>" : "") +
               $"</svg>";
    }

    private static string NormalizeKey(string? key)
    {
        string k = (key ?? "").Trim().ToLowerInvariant();
        if (k.EndsWith(".svg", StringComparison.Ordinal) || k.EndsWith(".png", StringComparison.Ordinal))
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

    private static string RenderTile(string label, string value, string accent, string sub, string? extraBarSvg = null, bool nightMode = false)
    {
        string safeLabel = StripXmlControlChars(label);
        string safeVal = StripXmlControlChars(value);
        string safeAccent = StripXmlControlChars(accent);
        string safeSub = StripXmlControlChars(sub);
        string escLabel = WebUtility.HtmlEncode(safeLabel);
        string escVal = WebUtility.HtmlEncode(safeVal);
        string escAccent = WebUtility.HtmlEncode(safeAccent);
        string escSub = WebUtility.HtmlEncode(safeSub);
        string bgHex = nightMode ? "#0E0303" : "#0B1018";
        string valHex = nightMode ? "#FFCCBB" : "#F8FAFC";
        string subHex = nightMode ? "#B85A5A" : "#94A3B8";
        bool hasBar = !string.IsNullOrEmpty(extraBarSvg);
        int valSize = safeVal.Length >= 8 ? 22 : (safeVal.Length >= 6 ? 25 : 29);
        int valY = hasBar ? 84 : 92;
        int subY = hasBar ? 128 : 124;

        return $"<svg xmlns='http://www.w3.org/2000/svg' width='144' height='144' viewBox='0 0 144 144'>" +
               $"<rect width='144' height='144' rx='18' fill='{bgHex}' stroke='{escAccent}' stroke-width='5'/>" +
               $"<text x='72' y='44' text-anchor='middle' font-family='Segoe UI, Arial, sans-serif' font-size='20' font-weight='700' fill='{escAccent}'>{escLabel}</text>" +
               $"<text x='72' y='{valY}' text-anchor='middle' font-family='Consolas, monospace' font-size='{valSize}' font-weight='700' fill='{valHex}'>{escVal}</text>" +
               (hasBar ? extraBarSvg : "") +
               $"<text x='72' y='{subY}' text-anchor='middle' font-family='Segoe UI, Arial, sans-serif' font-size='13' font-weight='600' fill='{subHex}'>{escSub}</text>" +
               $"</svg>";
    }
}
