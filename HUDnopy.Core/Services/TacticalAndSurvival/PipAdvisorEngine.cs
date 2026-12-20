// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/TacticalAndSurvival/PipAdvisorEngine.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Zero-LLM tactical PIP distribution rule evaluator and preset map.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Advisory PIP recommendation emitted by <see cref="PipAdvisorEngine"/>.
/// </summary>
public sealed record PipAdviceResult(
    string AdviceCode,
    string RecommendedPreset,
    string MessageKey,
    int Urgency);

/// <summary>
/// Evaluates live ship vitals, hardpoints, thermal state, and incoming fire to suggest
/// tactical PIP distributions (purely advisory — never sends unprompted keypresses).
/// </summary>
public static class PipAdvisorEngine
{
    private static readonly string[] CombatSequence = ["ResetPowerDistribution", "IncreaseWeaponsPower", "IncreaseWeaponsPower", "IncreaseSystemsPower", "IncreaseWeaponsPower"];
    private static readonly string[] TankSequence = ["ResetPowerDistribution", "IncreaseSystemsPower", "IncreaseSystemsPower", "IncreaseWeaponsPower", "IncreaseSystemsPower"];
    private static readonly string[] EscapeSequence = ["ResetPowerDistribution", "IncreaseSystemsPower", "IncreaseSystemsPower", "IncreaseEnginesPower", "IncreaseEnginesPower"];
    private static readonly string[] ExploreSequence = ["ResetPowerDistribution", "IncreaseEnginesPower", "IncreaseEnginesPower", "IncreaseSystemsPower", "IncreaseEnginesPower"];
    private static readonly string[] MiningSequence = ["ResetPowerDistribution", "IncreaseWeaponsPower", "IncreaseWeaponsPower", "IncreaseEnginesPower", "IncreaseWeaponsPower"];
    private static readonly string[] BalancedSequence = ["ResetPowerDistribution"];

    /// <summary>
    /// Shared allowlist mapping named PIP presets to Elite bind action sequences.
    /// </summary>
    public static IReadOnlyList<string> GetPresetSequence(string? preset) =>
        (preset ?? "balanced").Trim().ToLowerInvariant() switch
        {
            "combat" or "combate" or "attack" => CombatSequence,
            "tank" or "shields" or "escudos" => TankSequence,
            "escape" or "huida" or "flee" => EscapeSequence,
            "explore" or "exploracion" or "speed" => ExploreSequence,
            "mining" or "mineria" => MiningSequence,
            _ => BalancedSequence
        };

    /// <summary>
    /// Evaluates live combat, shield, thermal, and PIP telemetry and returns the highest-urgency suggestion, or null.
    /// </summary>
    public static PipAdviceResult? Evaluate(ShipState state, bool underAttackRecent)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (!state.InMainShip || state.Docked || state.Supercruise || !state.HasStatusTelemetry)
            return null;

        bool threatened = underAttackRecent || state.IsInDanger || state.BeingInterdicted;

        if (threatened &&
            !state.ShieldsUp &&
            state.HasHullTelemetry &&
            double.IsFinite(state.HullHealth) &&
            state.HullHealth < 60.0 &&
            state.PipsEng < 3.0)
        {
            return new PipAdviceResult("shields-down-flee", "escape", "pipAdviceEscape", Urgency: 3);
        }

        if (threatened && state.ShieldsUp && state.PipsSys < 3.0)
            return new PipAdviceResult("under-fire-low-sys", "tank", "pipAdviceTank", Urgency: 2);

        if (state.OverHeating && state.PipsWep >= 3.0)
            return new PipAdviceResult("overheat-high-wep", "balanced", "pipAdviceHeat", Urgency: 2);

        if (state.HardpointsDeployed && state.PipsWep < 1.0 && !state.OverHeating)
            return new PipAdviceResult("hardpoints-no-wep", "combat", "pipAdviceWep", Urgency: 1);

        return null;
    }
}
