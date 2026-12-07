// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/ShipCovasProfileResolver.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Deterministic ship-role classification and COVAS personality/voice
//              profile resolver that preserves LLM prompt prefix caching in flight.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Effective COVAS personality, verbosity, voice DSP, and Piper TTS voice resolved for the active ship.
/// </summary>
public sealed record ResolvedCovasProfile(
    bool Enabled,
    string RoleKey,
    string Source,
    string Personality,
    string CustomPrompt,
    string Verbosity,
    string VoiceDspMode,
    string PiperVoiceId);

/// <summary>
/// Classifies the commander's active ship role from fitted modules/hull and resolves per-role or
/// per-ship COVAS personality, verbosity, DSP, and Piper voice overrides.
/// </summary>
public static class ShipCovasProfileResolver
{
    public static readonly string[] RoleKeys = ["combat", "exploration", "mining", "trade", "carrier"];

    /// <summary>
    /// Detects the active ship role ("combat", "exploration", "mining", "trade", or "carrier")
    /// from the fitted loadout and ship type.
    /// </summary>
    public static string DetectRole(ShipState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (state.Carrier is not null &&
            (string.IsNullOrWhiteSpace(state.ShipType) || state.ShipType == "---"))
        {
            return "carrier";
        }

        IReadOnlyList<ShipModuleItem> modules = state.ShipModules is { Count: > 0 } m
            ? m
            : Array.Empty<ShipModuleItem>();
        int miningTools = 0;
        bool hasRefinery = false;
        bool hasDss = false;
        bool hasFuelScoop = false;
        bool hasSrv = false;
        int weapons = 0;
        int combatInternals = 0;

        foreach (var mod in modules)
        {
            string item = (mod.Item ?? "").ToLowerInvariant();
            string slot = (mod.Slot ?? "").ToLowerInvariant();

            if (item.Contains("refinery", StringComparison.Ordinal))
                hasRefinery = true;
            if (item.Contains("mininglaser", StringComparison.Ordinal) ||
                item.Contains("abrasionblaster", StringComparison.Ordinal) ||
                item.Contains("subsurfacedisplacementmissile", StringComparison.Ordinal) ||
                item.Contains("seismicchargelauncher", StringComparison.Ordinal) ||
                item.Contains("prospector", StringComparison.Ordinal))
                miningTools++;

            if (item.Contains("detailedsurfacescanner", StringComparison.Ordinal))
                hasDss = true;
            if (item.Contains("fuelscoop", StringComparison.Ordinal))
                hasFuelScoop = true;
            if (item.Contains("buggybay", StringComparison.Ordinal))
                hasSrv = true;

            if (slot.Contains("hardpoint", StringComparison.Ordinal) &&
                !slot.Contains("tiny", StringComparison.Ordinal) &&
                !item.Contains("mining", StringComparison.Ordinal) &&
                !item.Contains("abrasion", StringComparison.Ordinal) &&
                !item.Contains("subsurface", StringComparison.Ordinal) &&
                !item.Contains("seismic", StringComparison.Ordinal))
                weapons++;

            if (item.Contains("hullreinforcement", StringComparison.Ordinal) ||
                item.Contains("modulereinforcement", StringComparison.Ordinal) ||
                item.Contains("shieldcellbank", StringComparison.Ordinal) ||
                item.Contains("fsdinterdictor", StringComparison.Ordinal) ||
                item.Contains("guardianhullreinforcement", StringComparison.Ordinal))
                combatInternals++;
        }

        if (hasRefinery || miningTools >= 2)
            return "mining";

        string ship = NormalizeShipKey(state.ShipType);
        if (hasDss && (hasFuelScoop || hasSrv) && weapons <= 2 && combatInternals <= 1)
            return "exploration";

        if (combatInternals >= 2 || weapons >= 3 ||
            ship.Contains("ferdelance", StringComparison.Ordinal) ||
            ship.Contains("mamba", StringComparison.Ordinal) ||
            ship.Contains("vulture", StringComparison.Ordinal) ||
            ship.Contains("chieftain", StringComparison.Ordinal) ||
            ship.Contains("challenger", StringComparison.Ordinal) ||
            ship.Contains("crusader", StringComparison.Ordinal) ||
            ship.Contains("corvette", StringComparison.Ordinal) ||
            ship.Contains("pythonnx", StringComparison.Ordinal) ||
            ship.Contains("pythonmkii", StringComparison.Ordinal) ||
            ship.Contains("pythonmk2", StringComparison.Ordinal))
            return "combat";

        if (state.CargoCapacity >= 128 ||
            ship.Contains("type6", StringComparison.Ordinal) ||
            ship.Contains("type7", StringComparison.Ordinal) ||
            ship.Contains("type8", StringComparison.Ordinal) ||
            ship.Contains("type9", StringComparison.Ordinal) ||
            ship.Contains("type10", StringComparison.Ordinal) ||
            ship.Contains("cutter", StringComparison.Ordinal) ||
            ship.Contains("panther", StringComparison.Ordinal))
            return "trade";

        if (ship.Contains("asp", StringComparison.Ordinal) ||
            ship.Contains("diamondback", StringComparison.Ordinal) ||
            ship.Contains("kraitlight", StringComparison.Ordinal) ||
            ship.Contains("kraitphantom", StringComparison.Ordinal) ||
            ship.Contains("mandalay", StringComparison.Ordinal) ||
            ship.Contains("anaconda", StringComparison.Ordinal))
            return hasDss || hasFuelScoop ? "exploration" : "trade";

        return "trade";
    }

    private static string NormalizeShipKey(string? rawShipType)
    {
        if (string.IsNullOrWhiteSpace(rawShipType))
            return "";
        return rawShipType
            .Replace("-", "", StringComparison.Ordinal)
            .Replace("_", "", StringComparison.Ordinal)
            .Replace(" ", "", StringComparison.Ordinal)
            .ToLowerInvariant();
    }

    /// <summary>
    /// Resolves the effective COVAS configuration for the current ship while falling back cleanly to global settings.
    /// </summary>
    public static ResolvedCovasProfile ResolveActiveProfile(AppConfig cfg, ShipState state)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(state);

        string globalPersonality = string.IsNullOrWhiteSpace(cfg.AiPersonality) ? "covas" : cfg.AiPersonality;
        string globalCustom = cfg.AiCustomPersonality ?? "";
        string globalVerbosity = string.IsNullOrWhiteSpace(cfg.AiVerbosity) ? "normal" : cfg.AiVerbosity;
        string globalDsp = AudioPlaybackHelper.NormalizeVoiceDspMode(cfg.AudioVoiceDspMode);
        string globalVoice = string.IsNullOrWhiteSpace(cfg.PiperVoiceId) ? "auto" : cfg.PiperVoiceId;
        string role = DetectRole(state);

        if (!cfg.EnableShipCovasProfiles)
        {
            return new ResolvedCovasProfile(
                Enabled: false,
                RoleKey: role,
                Source: "global",
                Personality: globalPersonality,
                CustomPrompt: globalCustom,
                Verbosity: globalVerbosity,
                VoiceDspMode: globalDsp,
                PiperVoiceId: globalVoice);
        }

        ShipCovasProfile? matched = null;
        string source = $"role:{role}";

        lock (ConfigService.StateSyncRoot)
        {
            if (cfg.ShipSpecificCovasProfiles is { Count: > 0 } specific)
            {
                if (!string.IsNullOrWhiteSpace(state.ShipName) &&
                    specific.TryGetValue(state.ShipName.Trim(), out var byName) &&
                    byName is not null)
                {
                    matched = byName;
                    source = $"ship:{state.ShipName.Trim()}";
                }
                else if (!string.IsNullOrWhiteSpace(state.ShipType) &&
                         specific.TryGetValue(state.ShipType.Trim(), out var byType) &&
                         byType is not null)
                {
                    matched = byType;
                    source = $"ship:{state.ShipType.Trim()}";
                }
            }

            if (matched is null && cfg.ShipRoleCovasProfiles is { Count: > 0 } byRoles)
            {
                if (!byRoles.TryGetValue(role, out matched))
                    byRoles.TryGetValue("general", out matched);
            }
        }

        if (matched is null)
        {
            return new ResolvedCovasProfile(
                Enabled: true,
                RoleKey: role,
                Source: "global",
                Personality: globalPersonality,
                CustomPrompt: globalCustom,
                Verbosity: globalVerbosity,
                VoiceDspMode: globalDsp,
                PiperVoiceId: globalVoice);
        }

        return new ResolvedCovasProfile(
            Enabled: true,
            RoleKey: role,
            Source: source,
            Personality: string.IsNullOrWhiteSpace(matched.Personality) ? globalPersonality : matched.Personality.Trim(),
            CustomPrompt: string.IsNullOrWhiteSpace(matched.CustomPrompt) ? globalCustom : matched.CustomPrompt.Trim(),
            Verbosity: string.IsNullOrWhiteSpace(matched.Verbosity) ? globalVerbosity : matched.Verbosity.Trim(),
            VoiceDspMode: string.IsNullOrWhiteSpace(matched.VoiceDspMode)
                ? globalDsp
                : AudioPlaybackHelper.NormalizeVoiceDspMode(matched.VoiceDspMode),
            PiperVoiceId: string.IsNullOrWhiteSpace(matched.PiperVoiceId) ? globalVoice : matched.PiperVoiceId.Trim());
    }
}
