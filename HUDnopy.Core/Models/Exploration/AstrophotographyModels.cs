// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Exploration/AstrophotographyModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Models for orbital alignment, eclipse/transit windows, and
//              ringed-planet astrophotography opportunities.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace HUDnopy.Models;

/// <summary>
/// Detected orbital alignment, imminent eclipse/transit, or high-contrast ringed vista in the current system.
/// </summary>
public sealed record AstrophotographyOpportunity(
    string Kind,
    string KindBadge,
    string PrimaryBody,
    string SecondaryBody,
    double AngularSeparationDeg,
    string SeparationDisplay,
    int? EstimatedEtaMinutes,
    string EtaDisplay,
    int LightingScore,
    string ScoreDisplay,
    string Summary);

/// <summary>
/// Aggregated astrophotography evaluation for the current star system.
/// </summary>
public sealed record AstrophotographySnapshot(
    int OpportunityCount,
    bool HasImminentEclipse,
    string Summary,
    IReadOnlyList<AstrophotographyOpportunity> Opportunities)
{
    public static AstrophotographySnapshot Empty { get; } = new(
        0,
        false,
        "No orbital alignments or ringed vistas detected yet.",
        Array.Empty<AstrophotographyOpportunity>());
}
