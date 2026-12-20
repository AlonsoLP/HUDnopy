// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Exploration/DiscoveryCardModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Models for generating shareable Discovery Card PNG overlays
//              combining Elite Dangerous screenshots with live telemetry data.
// -----------------------------------------------------------------------------

using System;

namespace HUDnopy.Models;

/// <summary>
/// Telemetry metadata stamped onto the Discovery Card PNG footer.
/// </summary>
public sealed record DiscoveryCardOverlayData(
    string SystemName,
    string BodyName,
    string? BodyClass,
    double? GravityG,
    double? DistanceToSolLy,
    string? PrimarySpecies,
    string CommanderName,
    string ShipName,
    string AccentHex,
    DateTimeOffset TimestampUtc);

/// <summary>
/// Result returned when composing and exporting a Discovery Card PNG.
/// </summary>
public sealed record DiscoveryCardResult(
    bool Success,
    string OutputPath,
    string FileName,
    string Message,
    DateTimeOffset GeneratedAtUtc);
