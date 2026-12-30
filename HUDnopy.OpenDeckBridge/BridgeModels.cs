// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.OpenDeckBridge/BridgeModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Source-generated JSON models for OpenAction / Stream Deck host
//              WebSocket frames and HUDnopy local Hardware API payloads.
// -----------------------------------------------------------------------------

using System.Collections.Generic;
using System.Text.Json.Serialization;
using HUDnopy.Services;

namespace HUDnopy.OpenDeckBridge;

internal sealed record BridgeConfigFile(
    int Port = 5050,
    string CertSha256 = "",
    string RuntimeDiscoveryPath = "");

internal sealed record BridgeDiscoveryFile(
    int Port = 5050,
    string CertSha256 = "",
    bool HardwareApiEnabled = false,
    bool HardwareActionsEnabled = false,
    string UpdatedUtc = "");

internal sealed record BridgeEndpoint(
    int Port,
    string CertSha256);

internal sealed record BridgeHostProfile(
    string HostName,
    string HostLanguage,
    bool PreferBase64Svg,
    bool SendDialImageFallback);

internal sealed record OpenDeckLogPayload(
    string Message);

internal sealed record OpenDeckLogMessage(
    string Event,
    OpenDeckLogPayload Payload);

internal sealed record OpenDeckLaunchArgs(
    int Port,
    string PluginUuid,
    string RegisterEvent,
    string InfoJson);

internal sealed record OpenDeckRegisterMessage(
    string Event,
    string Uuid);

internal sealed record OpenDeckImagePayload(
    string Image,
    int Target = 0);

internal sealed record OpenDeckSetImageMessage(
    string Event,
    string Context,
    OpenDeckImagePayload Payload);

internal sealed record OpenDeckFeedbackPayload(
    string Title,
    string Value,
    int Indicator);

internal sealed record OpenDeckSetFeedbackMessage(
    string Event,
    string Context,
    OpenDeckFeedbackPayload Payload);

internal sealed record OpenDeckContextOnlyMessage(
    string Event,
    string Context);

internal sealed record OpenDeckPropertyInspectorReply(
    string Event,
    string Action,
    string Context,
    OpenDeckPropertyInspectorPayload Payload);

internal sealed record OpenDeckPropertyInspectorPayload(
    BridgeCatalogDto? Catalog = null,
    string? Error = null,
    string? PreviewSvg = null,
    bool? TestOk = null,
    string? TestMessage = null);

internal sealed record BridgeCatalogItemDto(
    string Id,
    string Label,
    string Category);

internal sealed record BridgeCatalogDto(
    List<BridgeCatalogItemDto>? Actions,
    List<BridgeCatalogItemDto>? Macros,
    List<BridgeCatalogItemDto>? PipPresets,
    List<BridgeCatalogItemDto>? RadioStations,
    List<string>? IconKeys,
    bool ActionsEnabled,
    string? Language = null,
    List<BridgeCatalogItemDto>? CommsPresets = null,
    List<BridgeCatalogItemDto>? CovasPresets = null);

internal sealed record BridgeActionRequest(
    string Type,
    string? Id = null,
    int? Delta = null,
    int? Value = null);

internal sealed record BridgeActionResult(
    bool Success,
    string Message = "");

internal sealed record BridgeActionSettings(
    string? ActionType = null,
    string? ActionId = null,
    string? IconKey = null,
    string? CustomTitle = null,
    string? ImageEncoding = null,
    string? DialMode = null,
    int? DialStep = null,
    string? LongPressActionType = null,
    string? LongPressActionId = null,
    int? LongPressMs = null);

internal sealed record BridgeHardwareState(
    string? System = null,
    string? Ship = null,
    int FuelPct = -1,
    int HullPct = -1,
    bool ShieldsUp = false,
    double PipsSys = 0,
    double PipsEng = 0,
    double PipsWep = 0,
    bool LandingGear = false,
    bool Hardpoints = false,
    bool CargoScoop = false,
    bool Lights = false,
    bool NightVision = false,
    bool FlightAssistOff = false,
    bool SilentRunning = false,
    bool Supercruise = false,
    bool Overheating = false,
    bool InDanger = false,
    bool BeingInterdicted = false,
    bool Docked = false,
    bool Landed = false,
    int LandingPad = 0,
    string? TargetName = null,
    bool TargetWanted = false,
    string? ExoSpecies = null,
    int ExoSamples = 0,
    bool ExoCanSample = false,
    string? LedColorHex = null,
    string? LedReason = null,
    string? ShipContext = null,
    bool ScoActive = false,
    bool RadioPlaying = false,
    int RadioVolume = 80,
    int SarPodsCount = 0,
    int ActiveAlertsCount = 0,
    string? HighestAlertSeverity = null,
    int MasterVolume = 100,
    bool MasterMuted = false,
    int VoiceVolume = 100,
    bool VoiceMuted = false,
    string? RadioStationName = null,
    string? RouteNextSystem = null,
    int RouteRemaining = 0,
    int CargoUsed = 0,
    int CargoCapacity = 0,
    double GravityG = 0,
    bool CanopyBreached = false,
    int CanopyOxygenSec = 0,
    string? CovasState = null,
    string? RebuyRisk = null,
    int RebuyCount = -1,
    bool NightMode = false)
{
    public HardwareSvgData ToSvgData() => new(
        FuelPct: FuelPct,
        HullPct: HullPct,
        ShieldsUp: ShieldsUp,
        PipsSys: PipsSys,
        PipsEng: PipsEng,
        PipsWep: PipsWep,
        LandingGear: LandingGear,
        Hardpoints: Hardpoints,
        CargoScoop: CargoScoop,
        Lights: Lights,
        NightVision: NightVision,
        FlightAssistOff: FlightAssistOff,
        SilentRunning: SilentRunning,
        Supercruise: Supercruise,
        Overheating: Overheating,
        InDanger: InDanger,
        BeingInterdicted: BeingInterdicted,
        Docked: Docked,
        Landed: Landed,
        LandingPad: LandingPad,
        TargetName: TargetName ?? "",
        TargetWanted: TargetWanted,
        ExoSpecies: ExoSpecies ?? "",
        ExoSamples: ExoSamples,
        ExoCanSample: ExoCanSample,
        LedColorHex: LedColorHex ?? "#FF7100",
        LedReason: LedReason ?? "normal",
        ShipContext: ShipContext ?? "flight",
        ScoActive: ScoActive,
        RadioPlaying: RadioPlaying,
        RadioVolume: RadioVolume,
        SarPodsCount: SarPodsCount,
        ActiveAlertsCount: ActiveAlertsCount,
        HighestAlertSeverity: HighestAlertSeverity ?? "none",
        RouteNextSystem: RouteNextSystem ?? "",
        RouteRemaining: RouteRemaining,
        CargoUsed: CargoUsed,
        CargoCapacity: CargoCapacity,
        GravityG: GravityG,
        CanopyBreached: CanopyBreached,
        CanopyOxygenSec: CanopyOxygenSec,
        CovasState: CovasState ?? "off",
        RebuyRisk: RebuyRisk ?? "unknown",
        RebuyCount: RebuyCount,
        NightMode: NightMode);
}

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(BridgeConfigFile))]
[JsonSerializable(typeof(BridgeDiscoveryFile))]
[JsonSerializable(typeof(OpenDeckRegisterMessage))]
[JsonSerializable(typeof(OpenDeckSetImageMessage))]
[JsonSerializable(typeof(OpenDeckSetFeedbackMessage))]
[JsonSerializable(typeof(OpenDeckLogMessage))]
[JsonSerializable(typeof(OpenDeckContextOnlyMessage))]
[JsonSerializable(typeof(OpenDeckPropertyInspectorReply))]
[JsonSerializable(typeof(BridgeCatalogDto))]
[JsonSerializable(typeof(BridgeActionRequest))]
[JsonSerializable(typeof(BridgeActionResult))]
[JsonSerializable(typeof(BridgeActionSettings))]
[JsonSerializable(typeof(BridgeHardwareState))]
internal sealed partial class BridgeJsonContext : JsonSerializerContext;
