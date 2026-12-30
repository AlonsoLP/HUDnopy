// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/OpenDeck/OpenDeckModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: DTOs for OpenDeck / Elgato Stream Deck (OpenAction) discovery,
//              hardware catalog, bidirectional action dispatch, and packaging.
// -----------------------------------------------------------------------------

using System.Collections.Generic;

namespace HUDnopy.Services;

/// <summary>
/// Non-secret runtime discovery descriptor written beside <c>config.json</c>
/// so the OpenDeck bridge tracks port and TLS certificate rotation automatically.
/// </summary>
public sealed record HardwareDiscoveryInfo(
    int Port,
    string CertSha256,
    bool HardwareApiEnabled,
    bool HardwareActionsEnabled,
    string UpdatedUtc);

/// <summary>
/// Request payload accepted by <c>POST /api/hardware/action</c>.
/// </summary>
public sealed record HardwareActionRequest(
    string Type,
    string? Id = null,
    int? Delta = null,
    int? Value = null);

/// <summary>
/// Response payload emitted by <c>POST /api/hardware/action</c>.
/// </summary>
public sealed record HardwareActionResult(
    bool Success,
    string Message);

/// <summary>
/// Selectable item exposed by <c>GET /api/hardware/catalog</c> for the Property Inspector.
/// </summary>
public sealed record HardwareCatalogItem(
    string Id,
    string Label,
    string Category);

/// <summary>
/// Catalog of actions, macros, PIP presets, radio stations, comms/COVAS presets, and SVG icon keys.
/// </summary>
public sealed record HardwareCatalogResponse(
    IReadOnlyList<HardwareCatalogItem> Actions,
    IReadOnlyList<HardwareCatalogItem> Macros,
    IReadOnlyList<HardwareCatalogItem> PipPresets,
    IReadOnlyList<HardwareCatalogItem> RadioStations,
    IReadOnlyList<string> IconKeys,
    bool ActionsEnabled,
    string Language = "en-GB",
    IReadOnlyList<HardwareCatalogItem>? CommsPresets = null,
    IReadOnlyList<HardwareCatalogItem>? CovasPresets = null);

/// <summary>
/// Result returned when installing or exporting the <c>com.hudnopy.deck.sdPlugin</c> bundle.
/// </summary>
public sealed record OpenDeckInstallResult(
    bool Success,
    string Message,
    string TargetPath,
    bool BinaryBundled,
    bool BinarySkippedUpToDate,
    string ErrorKind = "");
