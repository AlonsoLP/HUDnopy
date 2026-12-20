// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Platform/AccessibilityAndVisionModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Models and calibrated color palettes for colorblind/high-contrast
//              accessibility, OpenTrack UDP head tracking auto-dimming, and
//              specialized Screen Vision scanners (Mission Board & Pioneer Shop).
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace HUDnopy.Models;

/// <summary>
/// Full semantic color token palette applied across Desktop WPF and the Web HUD.
/// </summary>
public sealed record HudColorPalette(
    string Mode,
    string AccentHex,
    string SecondaryHex,
    string OkHex,
    string DangerHex,
    string BgHex,
    string PanelHex,
    string PanelAltHex,
    string TextHex,
    string MutedHex,
    bool HighContrastBorders);

/// <summary>
/// Scientifically calibrated Okabe-Ito and WCAG AAA accessibility color palettes.
/// </summary>
public static class ColorAccessibilityCatalog
{
    public const string ModeStandard = "standard";
    public const string ModeDeuteranopia = "deuteranopia";
    public const string ModeProtanopia = "protanopia";
    public const string ModeTritanopia = "tritanopia";
    public const string ModeHighContrast = "high-contrast";

    public static readonly string[] ValidModes =
    [
        ModeStandard,
        ModeDeuteranopia,
        ModeProtanopia,
        ModeTritanopia,
        ModeHighContrast
    ];

    public static string NormalizeMode(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
            return ModeStandard;

        string trimmed = mode.Trim().ToLowerInvariant();
        return trimmed switch
        {
            ModeDeuteranopia => ModeDeuteranopia,
            ModeProtanopia => ModeProtanopia,
            ModeTritanopia => ModeTritanopia,
            ModeHighContrast => ModeHighContrast,
            _ => ModeStandard
        };
    }

    public static HudColorPalette Resolve(string? mode, string? baseAccentHex, string? baseSecondaryHex)
    {
        string normalized = NormalizeMode(mode);
        string safeAccent = string.IsNullOrWhiteSpace(baseAccentHex) ? "#FF7100" : baseAccentHex.Trim();
        string safeSecondary = string.IsNullOrWhiteSpace(baseSecondaryHex) ? "#FFB300" : baseSecondaryHex.Trim();

        return normalized switch
        {
            ModeDeuteranopia => new HudColorPalette(
                ModeDeuteranopia,
                AccentHex: "#38BDF8",
                SecondaryHex: "#E69F00",
                OkHex: "#56B4E9",
                DangerHex: "#D55E00",
                BgHex: "#070A10",
                PanelHex: "#0E141E",
                PanelAltHex: "#151E2C",
                TextHex: "#F5F8FC",
                MutedHex: "#9FB0C7",
                HighContrastBorders: false),

            ModeProtanopia => new HudColorPalette(
                ModeProtanopia,
                AccentHex: "#56B4E9",
                SecondaryHex: "#F0E442",
                OkHex: "#009EFA",
                DangerHex: "#E69F00",
                BgHex: "#070A10",
                PanelHex: "#0E141E",
                PanelAltHex: "#151E2C",
                TextHex: "#F5F8FC",
                MutedHex: "#9FB0C7",
                HighContrastBorders: false),

            ModeTritanopia => new HudColorPalette(
                ModeTritanopia,
                AccentHex: "#EE3377",
                SecondaryHex: "#009988",
                OkHex: "#33BBEE",
                DangerHex: "#CC3311",
                BgHex: "#08090C",
                PanelHex: "#101218",
                PanelAltHex: "#171B24",
                TextHex: "#F5F7FA",
                MutedHex: "#A3AEBF",
                HighContrastBorders: false),

            ModeHighContrast => new HudColorPalette(
                ModeHighContrast,
                AccentHex: "#FFD600",
                SecondaryHex: "#00F0FF",
                OkHex: "#00FF9C",
                DangerHex: "#FF3B5C",
                BgHex: "#000000",
                PanelHex: "#05070A",
                PanelAltHex: "#0C1017",
                TextHex: "#FFFFFF",
                MutedHex: "#D4DCE8",
                HighContrastBorders: true),

            _ => new HudColorPalette(
                ModeStandard,
                AccentHex: safeAccent,
                SecondaryHex: safeSecondary,
                OkHex: "#00E676",
                DangerHex: "#FF2E4C",
                BgHex: "#07090C",
                PanelHex: "#0E1218",
                PanelAltHex: "#141A23",
                TextHex: "#F2F5FA",
                MutedHex: "#8A96A8",
                HighContrastBorders: false)
        };
    }
}

/// <summary>
/// Parsed 6-DOF head pose sample received from an OpenTrack UDP output stream.
/// </summary>
public sealed record HeadPoseSample(
    double X,
    double Y,
    double Z,
    double Yaw,
    double Pitch,
    double Roll,
    DateTimeOffset ReceivedAtUtc);

/// <summary>
/// Snapshot describing live head-tracking gaze and GuiFocus overlay dimming state.
/// </summary>
public sealed record HeadTrackingOverlayState(
    bool Enabled,
    bool SignalActive,
    double Yaw,
    double Pitch,
    double Roll,
    bool IsLookingAtSidePanel,
    bool GuiPanelOpen,
    double TargetOpacityFactor,
    bool CollapseSecondaryContext,
    string StatusText)
{
    public static readonly HeadTrackingOverlayState Inactive =
        new(false, false, 0, 0, 0, false, false, 1.0, false, "Off");
}

/// <summary>
/// Structured mission entry extracted by Mission Board Screen Vision and verified locally.
/// </summary>
public sealed record MissionBoardEntry(
    string Faction,
    string TargetFaction,
    string Title,
    string RewardType,
    string EngineeringMaterials,
    long RewardCredits,
    double DistanceLy,
    bool IsWishlistMaterialMatch,
    bool IsValidMassacreStack,
    bool OverlapsActiveMassacre,
    bool IsWatchedBgsFaction,
    string RecommendationNote)
{
    [JsonIgnore]
    public string CreditsDisplay => RewardCredits > 0 ? $"{RewardCredits:N0} CR" : "—";

    [JsonIgnore]
    public string DistanceDisplay => double.IsFinite(DistanceLy) && DistanceLy > 0 ? $"{DistanceLy:0.0} Ly" : "—";

    [JsonIgnore]
    public string MatchBadges
    {
        get
        {
            var tags = new List<string>(4);
            if (IsWishlistMaterialMatch) tags.Add("MATS");
            if (IsValidMassacreStack) tags.Add("STACK OK");
            if (OverlapsActiveMassacre) tags.Add("OVERLAP");
            if (IsWatchedBgsFaction) tags.Add("BGS");
            return tags.Count > 0 ? string.Join(" · ", tags) : "STD";
        }
    }
}

/// <summary>
/// Result of a Mission Board Screen Vision analysis pass.
/// </summary>
public sealed record MissionBoardScanResult(
    string StarSystem,
    string StationName,
    string Summary,
    IReadOnlyList<MissionBoardEntry> Missions,
    DateTimeOffset ScannedAtUtc);

/// <summary>
/// Pre-engineered gear or material stock entry extracted from Pioneer Supplies or Bartender UI.
/// </summary>
public sealed record PioneerShopItem(
    string Id,
    string ShopKind,
    string ItemName,
    int Grade,
    string Modifications,
    long PriceCredits,
    string StarSystem,
    string StationName,
    DateTimeOffset DiscoveredAtUtc)
{
    [JsonIgnore]
    public string GradeDisplay => Grade > 0 ? $"G{Grade}" : "—";

    [JsonIgnore]
    public string PriceDisplay => PriceCredits > 0 ? $"{PriceCredits:N0} CR" : "—";

    [JsonIgnore]
    public string LocationDisplay => string.IsNullOrWhiteSpace(StationName)
        ? StarSystem
        : $"{StarSystem} · {StationName}";
}

/// <summary>
/// Result of a Pioneer Supplies or Bartender Screen Vision scan pass.
/// </summary>
public sealed record PioneerShopScanResult(
    string StarSystem,
    string StationName,
    string ShopKind,
    string Summary,
    IReadOnlyList<PioneerShopItem> Items,
    DateTimeOffset ScannedAtUtc);
