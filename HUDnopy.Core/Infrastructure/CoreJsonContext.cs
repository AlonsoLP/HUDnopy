// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Infrastructure/CoreJsonContext.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Source-generated System.Text.Json serialization context for
//              high-frequency WebSocket payloads and built-in configuration catalogs.
// -----------------------------------------------------------------------------

using System.Text.Json.Serialization;

namespace HUDnopy.Services;

/// <summary>
/// Source-generated JSON serialization context avoiding runtime reflection on hot paths.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AlertSoundService.SoundLibrary))]
[JsonSerializable(typeof(BindsProfileLauncherService.VaultManifestDto))]
[JsonSerializable(typeof(RouteFeederService.RouteFeederPersistenceDto))]
[JsonSerializable(typeof(HUDnopy.Models.RareGoodsPersistenceDto))]
[JsonSerializable(typeof(HUDnopy.Models.CommanderRegistryDto))]
[JsonSerializable(typeof(HUDnopy.Models.CommanderProfilePayloadDto))]
[JsonSerializable(typeof(HUDnopy.Models.FieldNotesPersistenceDto))]
[JsonSerializable(typeof(HardwareTelemetrySnapshot))]
[JsonSerializable(typeof(HardwareDiscoveryInfo))]
[JsonSerializable(typeof(HardwareActionRequest))]
[JsonSerializable(typeof(HardwareActionResult))]
[JsonSerializable(typeof(HardwareCatalogResponse))]
[JsonSerializable(typeof(NearbyRareGoodsResponseDto))]
internal sealed partial class CoreJsonContext : JsonSerializerContext;
