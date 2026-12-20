// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Operations/SynthesisModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Domain models for real-time Synthesis Readiness & Jumponium
//              capacity evaluation against live commander material inventory.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace HUDnopy.Models;

/// <summary>
/// Single material requirement inside a synthesis recipe.
/// </summary>
public sealed record SynthesisIngredient(string MaterialKey, string DisplayName, int Required);

/// <summary>
/// Evaluated synthesis recipe row showing craftable charge count and limiting reagent.
/// </summary>
public sealed record SynthesisRecipeRow(
    string Id,
    string Category,
    string Name,
    string Tier,
    int CraftableCharges,
    string ChargesDisplay,
    string LimitingMaterial,
    int LimitingAvailable,
    int LimitingRequired,
    string IngredientsDisplay,
    bool IsLowWarning);

/// <summary>
/// Aggregated synthesis readiness snapshot across FSD injections, survival, SRV, and munitions.
/// </summary>
public sealed record SynthesisAdvisorSnapshot(
    int TotalRecipes,
    int CraftableRecipes,
    int FsdBasicCharges,
    int FsdStandardCharges,
    int FsdPremiumCharges,
    int AfmuCharges,
    int LifeSupportCharges,
    int SrvRepairCharges,
    bool LowJumponiumEdgeWarning,
    string EdgeWarningBanner,
    string Summary,
    IReadOnlyList<SynthesisRecipeRow> Recipes)
{
    public static SynthesisAdvisorSnapshot Empty { get; } = new(
        0,
        0,
        0,
        0,
        0,
        0,
        0,
        0,
        false,
        "",
        "Materials inventory not loaded yet.",
        Array.Empty<SynthesisRecipeRow>());
}
