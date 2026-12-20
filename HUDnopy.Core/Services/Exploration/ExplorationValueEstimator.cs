// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Exploration/ExplorationValueEstimator.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Credit value estimator for Universal Cartographics FSS and DSS body scans.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Credit value estimator for Universal Cartographics FSS and DSS body scans.
/// </summary>
internal static class ExplorationValueEstimator
{
    private const double PlanetMassFactor = 0.56591828;

    public static void UpdateEstimate(
        ExplorationBodyItem body,
        IReadOnlyList<ExplorationBodyItem>? systemBodies = null,
        AppConfig? cfg = null,
        string? language = null,
        bool updateInsights = true)
    {
        if (body is null)
            return;

        body.EstimatedCredits = null;
        body.RewardEstimateBasis = "";
        if (updateInsights)
            ExobiologyPredictor.UpdateBodyInsights(body, systemBodies, cfg, language);

        if (!TryGetBaseValue(body, out double baseValue))
            return;

        bool isPlanet = string.IsNullOrWhiteSpace(body.StarType) && !string.IsNullOrWhiteSpace(body.PlanetClass);
        bool isFirstDiscovery = body.WasDiscovered == false;
        double estimate = baseValue;
        string basis = "Valor base estimado";

        if (body.HasCompletedMapping && isPlanet)
        {
            if (body.WasMapped == false)
            {
                // Keep 2.6x FD separate so the 500 CR floor is applied strictly before FD multiplier
                estimate = isFirstDiscovery
                    ? baseValue * 3.699622554
                    : baseValue * 8.0956;

                basis = isFirstDiscovery
                    ? "Primer descubrimiento + primer mapeo"
                    : "Primer mapeo";
            }
            else if (body.WasMapped == true)
            {
                estimate = baseValue * 3.3333333333;
                basis = isFirstDiscovery
                    ? "Primer descubrimiento + mapeo DSS (ya mapeado)"
                    : "Mapeo DSS (ya mapeado)";
            }

            if (body.WasMapped.HasValue && body.MappingWasEfficient == true)
            {
                estimate *= 1.25;
                basis += " eficiente";
            }
            else if (body.WasMapped == null)
            {
                basis = isFirstDiscovery
                    ? "Primer descubrimiento (x2,6); mapeo sin clasificar"
                    : basis + "; mapeo sin clasificar";
            }
        }
        else if (isFirstDiscovery)
        {
            basis = isPlanet ? "Primer descubrimiento (x2,6)" : "Primer descubrimiento (x1,5)";
        }
        else if (body.WasDiscovered == null)
        {
            basis = "Base estimada; descubrimiento previo desconocido";
        }

        if (isPlanet)
            estimate = Math.Max(500.0, estimate);

        if (isFirstDiscovery)
            estimate *= isPlanet ? 2.6 : 1.5;

        if (!double.IsFinite(estimate) || estimate <= 0 || estimate >= (double)long.MaxValue)
            return;

        body.EstimatedCredits = (long)Math.Round(estimate, MidpointRounding.AwayFromZero);
        body.RewardEstimateBasis = basis + "; sin bonificación Odyssey ni exobiología";
    }

    private static bool TryGetBaseValue(ExplorationBodyItem body, out double value)
    {
        value = 0;
        if (!string.IsNullOrWhiteSpace(body.StarType))
        {
            if (body.StellarMass is not double sMass || !double.IsFinite(sMass) || sMass <= 0)
                return false;

            double k = body.StarType.Trim().ToUpperInvariant() switch
            {
                "N" or "H" or "SUPERMASSIVEBLACKHOLE" => 22628,
                "D" or "DA" or "DAB" or "DAO" or "DAZ" or "DAV" or "DB" or "DBZ" or
                    "DBV" or "DO" or "DOV" or "DQ" or "DC" or "DCV" or "DX" => 14057,
                _ => 1200
            };
            value = k + (sMass * k / 66.25);
            return double.IsFinite(value);
        }

        if (string.IsNullOrWhiteSpace(body.PlanetClass) ||
            body.MassEarth is not double mEarth ||
            !double.IsFinite(mEarth) ||
            mEarth <= 0)
            return false;

        string planetClass = body.PlanetClass.Trim().Replace('_', ' ').Replace('-', ' ').ToLowerInvariant();
        bool terraformable = string.Equals(body.TerraformState, "Terraformable", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(body.TerraformState, "Candidate for terraforming", StringComparison.OrdinalIgnoreCase);
        double kPlanet = planetClass switch
        {
            "metal rich body" => 21790 + (terraformable ? 65631 : 0),
            "ammonia world" => 96932,
            "sudarsky class i gas giant" or "class i gas giant" => 1656,
            "sudarsky class ii gas giant" or "class ii gas giant" or "high metal content body" or "high metal content world" =>
                9654 + (terraformable ? 100677 : 0),
            "water world" => 64831 + (terraformable ? 116295 : 0),
            "earthlike body" or "earth like body" or "earth like world" => 64831 + 116295,
            "icy body" or "rocky body" or "rocky ice body" or "rocky ice world" or
                "water giant" or "water giant with life" or
                "gas giant with water based life" or "gas giant with ammonia based life" or
                "sudarsky class iii gas giant" or "class iii gas giant" or
                "sudarsky class iv gas giant" or "class iv gas giant" or
                "sudarsky class v gas giant" or "class v gas giant" or
                "sudarsky class vi gas giant" or "class vi gas giant" or
                "helium rich gas giant" or "helium gas giant" =>
                300 + (terraformable ? 93328 : 0),
            _ => 0
        };
        if (kPlanet == 0)
            return false;

        value = kPlanet + (kPlanet * Math.Pow(mEarth, 0.2) * PlanetMassFactor);
        return double.IsFinite(value);
    }
}
