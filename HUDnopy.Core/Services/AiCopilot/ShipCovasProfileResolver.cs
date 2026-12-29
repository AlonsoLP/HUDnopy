// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/AiCopilot/ShipCovasProfileResolver.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Deterministic ship-role classification and COVAS personality/voice
//              profile resolver that preserves LLM prompt prefix caching in flight.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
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
    private sealed record CachedShipRole(
        string ShipType,
        IReadOnlyList<ShipModuleItem>? ModulesRef,
        int ModulesCount,
        bool HasCarrier,
        bool HasLargeCargo,
        string Role);

    private static CachedShipRole? _lastDetectedRole;

    /// <summary>
    /// Detects the active ship role ("combat", "exploration", "mining", "trade", or "carrier")
    /// from the fitted loadout and ship type.
    /// </summary>
    public static string DetectRole(ShipState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        string shipType = state.ShipType ?? "";
        IReadOnlyList<ShipModuleItem>? modulesRef = state.ShipModules;
        int modulesCount = modulesRef?.Count ?? 0;
        bool hasCarrier = state.Carrier is not null;
        bool hasLargeCargo = state.CargoCapacity >= 128;

        var cached = Volatile.Read(ref _lastDetectedRole);
        if (cached is not null &&
            cached.HasCarrier == hasCarrier &&
            cached.HasLargeCargo == hasLargeCargo &&
            cached.ModulesCount == modulesCount &&
            (modulesCount == 0 || ReferenceEquals(cached.ModulesRef, modulesRef)) &&
            string.Equals(cached.ShipType, shipType, StringComparison.Ordinal))
        {
            return cached.Role;
        }

        string role = DetectRoleCore(state, modulesRef);
        Volatile.Write(ref _lastDetectedRole, new CachedShipRole(shipType, modulesRef, modulesCount, hasCarrier, hasLargeCargo, role));
        return role;
    }

    private static string DetectRoleCore(ShipState state, IReadOnlyList<ShipModuleItem>? modulesRef)
    {
        if (state.Carrier is not null &&
            (string.IsNullOrWhiteSpace(state.ShipType) || state.ShipType == "---"))
        {
            return "carrier";
        }

        IReadOnlyList<ShipModuleItem> modules = modulesRef is { Count: > 0 } m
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
            if (mod is null)
                continue;
            string item = mod.Item ?? "";
            string slot = mod.Slot ?? "";

            if (item.Contains("refinery", StringComparison.OrdinalIgnoreCase))
                hasRefinery = true;
            if (item.Contains("mininglaser", StringComparison.OrdinalIgnoreCase) ||
                item.Contains("abrasionblaster", StringComparison.OrdinalIgnoreCase) ||
                item.Contains("subsurfacedisplacementmissile", StringComparison.OrdinalIgnoreCase) ||
                item.Contains("seismicchargelauncher", StringComparison.OrdinalIgnoreCase) ||
                item.Contains("prospector", StringComparison.OrdinalIgnoreCase))
                miningTools++;

            if (item.Contains("detailedsurfacescanner", StringComparison.OrdinalIgnoreCase))
                hasDss = true;
            if (item.Contains("fuelscoop", StringComparison.OrdinalIgnoreCase))
                hasFuelScoop = true;
            if (item.Contains("buggybay", StringComparison.OrdinalIgnoreCase))
                hasSrv = true;

            if (slot.Contains("hardpoint", StringComparison.OrdinalIgnoreCase) &&
                !slot.Contains("tiny", StringComparison.OrdinalIgnoreCase) &&
                !item.Contains("mining", StringComparison.OrdinalIgnoreCase) &&
                !item.Contains("abrasion", StringComparison.OrdinalIgnoreCase) &&
                !item.Contains("subsurface", StringComparison.OrdinalIgnoreCase) &&
                !item.Contains("seismic", StringComparison.OrdinalIgnoreCase))
                weapons++;

            if (item.Contains("hullreinforcement", StringComparison.OrdinalIgnoreCase) ||
                item.Contains("modulereinforcement", StringComparison.OrdinalIgnoreCase) ||
                item.Contains("shieldcellbank", StringComparison.OrdinalIgnoreCase) ||
                item.Contains("fsdinterdictor", StringComparison.OrdinalIgnoreCase) ||
                item.Contains("guardianhullreinforcement", StringComparison.OrdinalIgnoreCase))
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
        ReadOnlySpan<char> src = rawShipType.AsSpan();
        Span<char> buf = src.Length <= 64 ? stackalloc char[src.Length] : new char[src.Length];
        int len = 0;
        for (int i = 0; i < src.Length; i++)
        {
            char c = src[i];
            if (c is '-' or '_' or ' ')
                continue;
            buf[len++] = char.ToLowerInvariant(c);
        }
        return len == 0 ? "" : new string(buf[..len]);
    }

    /// <summary>
    /// Resolves the effective COVAS configuration for the current ship while falling back cleanly to global settings.
    /// </summary>
    public static ResolvedCovasProfile ResolveActiveProfile(AppConfig cfg, ShipState state)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(state);

        string role = DetectRole(state);
        string globalPersonality;
        string globalCustom;
        string globalVerbosity;
        string globalDsp;
        string globalVoice;
        bool profilesEnabled;
        string source = $"role:{role}";
        string? matchedPersonality = null;
        string? matchedCustom = null;
        string? matchedVerbosity = null;
        string? matchedDsp = null;
        string? matchedVoice = null;

        lock (ConfigService.StateSyncRoot)
        {
            globalPersonality = string.IsNullOrWhiteSpace(cfg.AiPersonality) ? "covas" : cfg.AiPersonality;
            globalCustom = cfg.AiCustomPersonality ?? "";
            globalVerbosity = string.IsNullOrWhiteSpace(cfg.AiVerbosity) ? "normal" : cfg.AiVerbosity;
            globalDsp = AudioPlaybackHelper.NormalizeVoiceDspMode(cfg.AudioVoiceDspMode);
            globalVoice = string.IsNullOrWhiteSpace(cfg.PiperVoiceId) ? "auto" : cfg.PiperVoiceId;
            profilesEnabled = cfg.EnableShipCovasProfiles;

            if (profilesEnabled)
            {
                ShipCovasProfile? matched = null;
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
                    if (!byRoles.TryGetValue(role, out matched) || matched is null)
                    {
                        if (byRoles.TryGetValue("general", out matched) && matched is not null)
                            source = "role:general";
                    }
                }

                if (matched is not null)
                {
                    matchedPersonality = matched.Personality;
                    matchedCustom = matched.CustomPrompt;
                    matchedVerbosity = matched.Verbosity;
                    matchedDsp = matched.VoiceDspMode;
                    matchedVoice = matched.PiperVoiceId;
                }
            }
        }

        if (!profilesEnabled)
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

        if (string.IsNullOrWhiteSpace(matchedPersonality) &&
            string.IsNullOrWhiteSpace(matchedCustom) &&
            string.IsNullOrWhiteSpace(matchedVerbosity) &&
            string.IsNullOrWhiteSpace(matchedDsp) &&
            string.IsNullOrWhiteSpace(matchedVoice))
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
            Personality: string.IsNullOrWhiteSpace(matchedPersonality) ? globalPersonality : matchedPersonality.Trim(),
            CustomPrompt: string.IsNullOrWhiteSpace(matchedCustom) ? globalCustom : matchedCustom.Trim(),
            Verbosity: string.IsNullOrWhiteSpace(matchedVerbosity) ? globalVerbosity : matchedVerbosity.Trim(),
            VoiceDspMode: string.IsNullOrWhiteSpace(matchedDsp)
                ? globalDsp
                : AudioPlaybackHelper.NormalizeVoiceDspMode(matchedDsp),
            PiperVoiceId: string.IsNullOrWhiteSpace(matchedVoice) ? globalVoice : matchedVoice.Trim());
    }
}
