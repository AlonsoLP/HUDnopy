// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/WebServer/WebSnapshotPayload.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Strongly-typed DTO graph and source-generated System.Text.Json
//              context for the Web HUD /ws and /api/state telemetry payloads.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using HUDnopy.Localization;
using HUDnopy.Models;
using HUDnopy.Services.Integrations;

namespace HUDnopy.Services;

/// <summary>
/// Pre-encoded UTF-8 JSON payload fragment created strictly from <see cref="JsonSerializer"/>
/// or static UTF-8 JSON literals, enabling <see cref="Utf8JsonWriter.WriteRawValue(ReadOnlySpan{byte}, bool)"/>
/// with <c>skipInputValidation: true</c> on cached telemetry sections.
/// </summary>
[JsonConverter(typeof(PreSerializedJsonConverter))]
internal readonly struct PreSerializedJson
{
    private static readonly byte[] EmptyArrayBytes = "[]"u8.ToArray();

    private readonly byte[]? _utf8Bytes;

    internal ReadOnlyMemory<byte> Utf8Bytes => _utf8Bytes;

    private PreSerializedJson(byte[] utf8Bytes) => _utf8Bytes = utf8Bytes;

    public static PreSerializedJson EmptyArray { get; } = new(EmptyArrayBytes);

    public static PreSerializedJson From<T>(T value, JsonTypeInfo<T> typeInfo) =>
        new(JsonSerializer.SerializeToUtf8Bytes(value, typeInfo));
}

internal sealed class PreSerializedJsonConverter : JsonConverter<PreSerializedJson>
{
    public override PreSerializedJson Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw new NotSupportedException("PreSerializedJson is write-only.");

    public override void Write(Utf8JsonWriter writer, PreSerializedJson value, JsonSerializerOptions options)
    {
        ReadOnlyMemory<byte> bytes = value.Utf8Bytes;
        if (!bytes.IsEmpty)
            writer.WriteRawValue(bytes.Span, skipInputValidation: true);
        else
            writer.WriteNullValue();
    }
}

/// <summary>
/// Source-generated JSON serialization context for <see cref="WebFullStatePayload"/>.
/// Uses the default (PascalCase-preserving) naming policy so nested domain models
/// keep their exact wire property names, while wrapper DTO properties carry explicit
/// <see cref="JsonPropertyNameAttribute"/> mappings where the Web HUD expects camelCase.
/// </summary>
[JsonSourceGenerationOptions]
[JsonSerializable(typeof(WebFullStatePayload))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, string>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, NavigationText>))]
[JsonSerializable(typeof(LanguageSettingsText))]
[JsonSerializable(typeof(WebUiTranslationsDto))]
[JsonSerializable(typeof(WebEngineeringCatalogItemDto[]))]
[JsonSerializable(typeof(WebBindingProjectionDto[]))]
[JsonSerializable(typeof(List<ResolvedDeckTab>))]
[JsonSerializable(typeof(WebGalnetArticleDto[]))]
[JsonSerializable(typeof(WebSystemMapDto))]
[JsonSerializable(typeof(WebLoadoutLinksDto))]
[JsonSerializable(typeof(List<UnifiedFactionRow>))]
[JsonSerializable(typeof(List<UnifiedStationRow>))]
[JsonSerializable(typeof(List<UnifiedOnFootItem>))]
[JsonSerializable(typeof(List<UnifiedCarrierItem>))]
[JsonSerializable(typeof(IReadOnlyList<WishlistMaterialRow>))]
[JsonSerializable(typeof(IReadOnlyList<RadioStationItem>))]
[JsonSerializable(typeof(SpanshRouteWaypoint[]))]
[JsonSerializable(typeof(UnlockRoadmapSnapshot))]
[JsonSerializable(typeof(SynthesisAdvisorSnapshot))]
[JsonSerializable(typeof(StoredModulesAnalysisSnapshot))]
[JsonSerializable(typeof(PassengerMissionAdvisorSnapshot))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(uint))]
[JsonSerializable(typeof(ulong))]
[JsonSerializable(typeof(short))]
[JsonSerializable(typeof(byte))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(DateTimeOffset))]
internal sealed partial class WebSnapshotJsonContext : JsonSerializerContext;

internal sealed class WebDiagnosticIssueDto
{
    public required string TimestampUtc { get; init; }
    public required string Level { get; init; }
    public required string Category { get; init; }
    public required string Message { get; init; }
    public required string Details { get; init; }
    public int Occurrences { get; init; }
}

internal sealed class WebDashboardLayoutDto
{
    [JsonPropertyName("preset")] public required string Preset { get; init; }
    [JsonPropertyName("order")] public required string[] Order { get; init; }
    [JsonPropertyName("hidden")] public required string[] Hidden { get; init; }
    [JsonPropertyName("wide")] public string[]? Wide { get; init; }
}

internal sealed class WebEnabledIntegrationsDto
{
    [JsonPropertyName("frontierCapi")] public bool FrontierCapi { get; init; }
    [JsonPropertyName("eddn")] public bool Eddn { get; init; }
    [JsonPropertyName("edsm")] public bool Edsm { get; init; }
    [JsonPropertyName("inara")] public bool Inara { get; init; }
    [JsonPropertyName("spansh")] public bool Spansh { get; init; }
    [JsonPropertyName("spanshFactionsDump")] public bool SpanshFactionsDump { get; init; }
    [JsonPropertyName("eliteBgsWatchlist")] public bool EliteBgsWatchlist { get; init; }
    [JsonPropertyName("ardentMarketApi")] public bool ArdentMarketApi { get; init; }
    [JsonPropertyName("edastroDssa")] public bool EdastroDssa { get; init; }
    [JsonPropertyName("galpedia")] public bool Galpedia { get; init; }
    [JsonPropertyName("canonnUpload")] public bool CanonnUpload { get; init; }
    [JsonPropertyName("discord")] public bool Discord { get; init; }
}

internal sealed class WebRadioOptionsDto
{
    [JsonPropertyName("autoDuck")] public bool AutoDuck { get; init; }
    [JsonPropertyName("squelch")] public bool Squelch { get; init; }
    [JsonPropertyName("combatDuck")] public bool CombatDuck { get; init; }
    [JsonPropertyName("witchspaceStatic")] public bool WitchspaceStatic { get; init; }
    [JsonPropertyName("autoContext")] public bool AutoContext { get; init; }
}

internal sealed class WebAudioMixerDto
{
    [JsonPropertyName("masterVolume")] public int MasterVolume { get; init; }
    [JsonPropertyName("masterMuted")] public bool MasterMuted { get; init; }
    [JsonPropertyName("voiceVolume")] public int VoiceVolume { get; init; }
    [JsonPropertyName("voiceMuted")] public bool VoiceMuted { get; init; }
    [JsonPropertyName("alertsVolume")] public int AlertsVolume { get; init; }
    [JsonPropertyName("alertsMuted")] public bool AlertsMuted { get; init; }
    [JsonPropertyName("radioVolume")] public int RadioVolume { get; init; }
    [JsonPropertyName("radioMuted")] public bool RadioMuted { get; init; }
    [JsonPropertyName("voiceDspMode")] public required string VoiceDspMode { get; init; }
    [JsonPropertyName("rogerBeep")] public bool RogerBeep { get; init; }
    [JsonPropertyName("deckClick")] public bool DeckClick { get; init; }
}

internal sealed class WebEngineeringCatalogItemDto
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
}

internal sealed class WebUiTranslationsDto
{
    [JsonPropertyName("diagIssuesTitle")] public required string DiagIssuesTitle { get; init; }
}

internal sealed class WebLandingPadDto
{
    [JsonPropertyName("padNumber")] public int PadNumber { get; init; }
    [JsonPropertyName("station")] public required string Station { get; init; }
    [JsonPropertyName("guidance")] public required string Guidance { get; init; }
    [JsonPropertyName("bayIndicator")] public required string BayIndicator { get; init; }
}

internal sealed class WebSystemMapSpineLineDto
{
    [JsonPropertyName("x1")] public double X1 { get; init; }
    [JsonPropertyName("y1")] public double Y1 { get; init; }
    [JsonPropertyName("x2")] public double X2 { get; init; }
    [JsonPropertyName("y2")] public double Y2 { get; init; }
}

internal sealed class WebSystemMapBracketDto
{
    [JsonPropertyName("x1")] public double X1 { get; init; }
    [JsonPropertyName("x2")] public double X2 { get; init; }
    [JsonPropertyName("topY")] public double TopY { get; init; }
    [JsonPropertyName("anchorY1")] public double AnchorY1 { get; init; }
    [JsonPropertyName("anchorY2")] public double AnchorY2 { get; init; }
}

internal sealed class WebSystemMapMoonBracketDto
{
    [JsonPropertyName("leftX")] public double LeftX { get; init; }
    [JsonPropertyName("anchorX1")] public double AnchorX1 { get; init; }
    [JsonPropertyName("y1")] public double Y1 { get; init; }
    [JsonPropertyName("anchorX2")] public double AnchorX2 { get; init; }
    [JsonPropertyName("y2")] public double Y2 { get; init; }
}

internal sealed class WebSystemMapNodeDto
{
    [JsonPropertyName("x")] public double X { get; init; }
    [JsonPropertyName("y")] public double Y { get; init; }
    [JsonPropertyName("radiusPx")] public double RadiusPx { get; init; }
    [JsonPropertyName("fillHex")] public required string FillHex { get; init; }
    [JsonPropertyName("strokeHex")] public required string StrokeHex { get; init; }
    [JsonPropertyName("atmosphereHaloHex")] public string? AtmosphereHaloHex { get; init; }
    [JsonPropertyName("isEarthLike")] public bool IsEarthLike { get; init; }
    [JsonPropertyName("isStar")] public bool IsStar { get; init; }
    [JsonPropertyName("isRootStar")] public bool IsRootStar { get; init; }
    [JsonPropertyName("isBarycentre")] public bool IsBarycentre { get; init; }
    [JsonPropertyName("isAsteroidBelt")] public bool IsAsteroidBelt { get; init; }
    [JsonPropertyName("stationCount")] public int StationCount { get; init; }
    [JsonPropertyName("stationsSummary")] public string? StationsSummary { get; init; }
    [JsonPropertyName("hasRings")] public bool HasRings { get; init; }
    [JsonPropertyName("hasBioHalo")] public bool HasBioHalo { get; init; }
    [JsonPropertyName("isHighGravity")] public bool IsHighGravity { get; init; }
    [JsonPropertyName("isLandable")] public bool IsLandable { get; init; }
    [JsonPropertyName("isSpanshOnly")] public bool IsSpanshOnly { get; init; }
    [JsonPropertyName("isTerraformable")] public bool IsTerraformable { get; init; }
    [JsonPropertyName("hasGeoSignals")] public bool HasGeoSignals { get; init; }
    [JsonPropertyName("isPristineRing")] public bool IsPristineRing { get; init; }
    [JsonPropertyName("isFirstDiscoveryCandidate")] public bool IsFirstDiscoveryCandidate { get; init; }
    [JsonPropertyName("semiMajorAxisMeters")] public double? SemiMajorAxisMeters { get; init; }
    [JsonPropertyName("eccentricity")] public double? Eccentricity { get; init; }
    [JsonPropertyName("orbitalPeriodSeconds")] public double? OrbitalPeriodSeconds { get; init; }
    [JsonPropertyName("periapsisDeg")] public double? PeriapsisDeg { get; init; }
    [JsonPropertyName("shortLabel")] public required string ShortLabel { get; init; }
    [JsonPropertyName("starType")] public required string StarType { get; init; }
    [JsonPropertyName("parentIndex")] public int ParentIndex { get; init; }
    [JsonPropertyName("starBandIndex")] public int StarBandIndex { get; init; }
    [JsonPropertyName("indentLevel")] public int IndentLevel { get; init; }
    [JsonPropertyName("bodyName")] public required string BodyName { get; init; }
    [JsonPropertyName("bodyType")] public required string BodyType { get; init; }
    [JsonPropertyName("distanceLs")] public double? DistanceLs { get; init; }
    [JsonPropertyName("gravityG")] public double? GravityG { get; init; }
    [JsonPropertyName("bioSignals")] public int BioSignals { get; init; }
    [JsonPropertyName("geoSignals")] public int GeoSignals { get; init; }
    [JsonPropertyName("estimatedValue")] public long EstimatedValue { get; init; }
    [JsonPropertyName("dataSource")] public required string DataSource { get; init; }
}

internal sealed class WebSystemMapDto
{
    [JsonPropertyName("width")] public double Width { get; init; }
    [JsonPropertyName("height")] public double Height { get; init; }
    [JsonPropertyName("spineLines")] public required WebSystemMapSpineLineDto[] SpineLines { get; init; }
    [JsonPropertyName("brackets")] public required WebSystemMapBracketDto[] Brackets { get; init; }
    [JsonPropertyName("moonBrackets")] public required WebSystemMapMoonBracketDto[] MoonBrackets { get; init; }
    [JsonPropertyName("nodes")] public required WebSystemMapNodeDto[] Nodes { get; init; }
}

internal sealed class WebExobiologyGuideDto
{
    [JsonPropertyName("genus")] public required string Genus { get; init; }
    [JsonPropertyName("minDistanceMeters")] public int MinDistanceMeters { get; init; }
    [JsonPropertyName("terrainKey")] public required string TerrainKey { get; init; }
    [JsonPropertyName("tipKey")] public required string TipKey { get; init; }
    [JsonPropertyName("svgPath")] public required string SvgPath { get; init; }
    [JsonPropertyName("referenceUrl")] public required string ReferenceUrl { get; init; }
}

internal sealed class WebRavenColonialDto
{
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }
    [JsonPropertyName("buildId")] public required string BuildId { get; init; }
    [JsonPropertyName("status")] public required string Status { get; init; }
}

internal sealed class WebTacticalEncountersDto
{
    [JsonPropertyName("count")] public int Count { get; init; }
    [JsonPropertyName("activeLookup")] public TacticalEncounterRecord? ActiveLookup { get; init; }
    [JsonPropertyName("recent")] public required IReadOnlyList<TacticalEncounterRecord> Recent { get; init; }
}

internal sealed class WebPioneerFindsDto
{
    [JsonPropertyName("lastScan")] public PioneerShopScanResult? LastScan { get; init; }
    [JsonPropertyName("items")] public required IReadOnlyList<PioneerShopItem> Items { get; init; }
}

internal sealed class WebBgsWatchlistDeltasDto
{
    [JsonPropertyName("items")] public required List<EliteBgsFactionWatchItem> Items { get; init; }
    [JsonPropertyName("recentChanges")] public required IReadOnlyList<BgsWatchChangeEvent> RecentChanges { get; init; }
}

internal sealed class WebBoxelCandidateDto
{
    [JsonPropertyName("systemName")] public required string SystemName { get; init; }
    [JsonPropertyName("index")] public int Index { get; init; }
    [JsonPropertyName("isCurrent")] public bool IsCurrent { get; init; }
    [JsonPropertyName("visitedLocally")] public bool VisitedLocally { get; init; }
    [JsonPropertyName("knownExternally")] public bool? KnownExternally { get; init; }
    [JsonPropertyName("statusBadge")] public required string StatusBadge { get; init; }
}

internal sealed class WebBoxelViewDto
{
    [JsonPropertyName("sectorName")] public required string SectorName { get; init; }
    [JsonPropertyName("boxelPrefix")] public required string BoxelPrefix { get; init; }
    [JsonPropertyName("massCode")] public required string MassCode { get; init; }
    [JsonPropertyName("cubeSizeLy")] public int CubeSizeLy { get; init; }
    [JsonPropertyName("currentIndex")] public int CurrentIndex { get; init; }
    [JsonPropertyName("expectedProfileKey")] public required string ExpectedProfileKey { get; init; }
    [JsonPropertyName("heliumRich")] public bool HeliumRich { get; init; }
    [JsonPropertyName("visitedCount")] public int VisitedCount { get; init; }
    [JsonPropertyName("nextCandidate")] public string? NextCandidate { get; init; }
    [JsonPropertyName("candidates")] public required WebBoxelCandidateDto[] Candidates { get; init; }
}

internal sealed class WebLoadoutLinksDto
{
    [JsonPropertyName("edsyUrl")] public string? EdsyUrl { get; init; }
    [JsonPropertyName("coriolisUrl")] public string? CoriolisUrl { get; init; }
}

internal sealed class WebGalnetArticleDto
{
    public required string Title { get; init; }
    public required string Date { get; init; }
    public required string Body { get; init; }
}

internal sealed class WebGalpediaDto
{
    [JsonPropertyName("isLoading")] public bool IsLoading { get; init; }
    [JsonPropertyName("entry")] public GalpediaEntry? Entry { get; init; }
}

internal sealed class WebStreamerPrivacyDto
{
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }
    [JsonPropertyName("scope")] public required string Scope { get; init; }
    [JsonPropertyName("hideLocation")] public bool HideLocation { get; init; }
    [JsonPropertyName("hideCarrier")] public bool HideCarrier { get; init; }
    [JsonPropertyName("hideTargetsAndCmdr")] public bool HideTargetsAndCmdr { get; init; }
    [JsonPropertyName("hideCredits")] public bool HideCredits { get; init; }
    [JsonPropertyName("redactAlertsAndTts")] public bool RedactAlertsAndTts { get; init; }
    [JsonPropertyName("activeForWeb")] public bool ActiveForWeb { get; init; }
}

internal sealed class WebAiMetricsDto
{
    [JsonPropertyName("zeroTokenResponses")] public int ZeroTokenResponses { get; init; }
    [JsonPropertyName("llmTurns")] public int LlmTurns { get; init; }
}

internal sealed class WebBindingProjectionDto
{
    public required string ActionId { get; init; }
    public required string DisplayName { get; init; }
}

internal sealed class WebScreenshotManagerDto
{
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }
    [JsonPropertyName("format")] public required string Format { get; init; }
    [JsonPropertyName("recent")] public required ProcessedScreenshotItem[] Recent { get; init; }
}

internal sealed class WebMissionViewDto
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("expiry")] public required string Expiry { get; init; }
    [JsonPropertyName("remaining")] public required string Remaining { get; init; }
}

internal sealed class WebOperationsViewDto
{
    [JsonPropertyName("cargoStates")] public required string[] CargoStates { get; init; }
    [JsonPropertyName("missions")] public required WebMissionViewDto[] Missions { get; init; }
    [JsonPropertyName("passengerExpiries")] public required string[] PassengerExpiries { get; init; }
    [JsonPropertyName("passengerTypes")] public required string[] PassengerTypes { get; init; }
    [JsonPropertyName("backpackTypes")] public required string[] BackpackTypes { get; init; }
    [JsonPropertyName("marketFlags")] public required string[] MarketFlags { get; init; }
    [JsonPropertyName("marketStatus")] public required string MarketStatus { get; init; }
    [JsonPropertyName("outfittingStatus")] public required string OutfittingStatus { get; init; }
    [JsonPropertyName("shipyardStatus")] public required string ShipyardStatus { get; init; }
    [JsonPropertyName("constructionStatus")] public required string ConstructionStatus { get; init; }
    [JsonPropertyName("constructionProgress")] public required string ConstructionProgress { get; init; }
    [JsonPropertyName("explorationBodies")] public required ExplorationBodyView[] ExplorationBodies { get; init; }
    [JsonPropertyName("profile")] public required ProfileValueView[] Profile { get; init; }
    [JsonPropertyName("journalEvents")] public required JournalEntryView[] JournalEvents { get; init; }
}

internal sealed class WebFullStatePayload
{
    [JsonPropertyName("state")] public required ShipState State { get; init; }
    [JsonPropertyName("headerModules")] public required IReadOnlyList<HeaderModule> HeaderModules { get; init; }
    [JsonPropertyName("deckTranslations")] public required PreSerializedJson DeckTranslations { get; init; }
    [JsonPropertyName("hideNavigationMenuText")] public bool HideNavigationMenuText { get; init; }
    [JsonPropertyName("navigationMenuPosition")] public required string NavigationMenuPosition { get; init; }
    [JsonPropertyName("missionExpiryWarningHours")] public int MissionExpiryWarningHours { get; init; }
    [JsonPropertyName("missionExpiryCriticalHours")] public int MissionExpiryCriticalHours { get; init; }
    [JsonPropertyName("sectionLanguage")] public required string SectionLanguage { get; init; }
    [JsonPropertyName("sectionTranslations")] public required PreSerializedJson SectionTranslations { get; init; }
    [JsonPropertyName("navigationTranslations")] public required PreSerializedJson NavigationTranslations { get; init; }
    [JsonPropertyName("dashboardTranslations")] public required PreSerializedJson DashboardTranslations { get; init; }
    [JsonPropertyName("coreAlertTranslations")] public required PreSerializedJson CoreAlertTranslations { get; init; }
    [JsonPropertyName("tableHeaders")] public required PreSerializedJson TableHeaders { get; init; }
    [JsonPropertyName("materialTranslations")] public required PreSerializedJson MaterialTranslations { get; init; }
    [JsonPropertyName("flightTranslations")] public required PreSerializedJson FlightTranslations { get; init; }
    [JsonPropertyName("onFootStatus")] public required string OnFootStatus { get; init; }
    [JsonPropertyName("operationsTranslations")] public required PreSerializedJson OperationsTranslations { get; init; }
    [JsonPropertyName("explorationTranslations")] public required PreSerializedJson ExplorationTranslations { get; init; }
    [JsonPropertyName("inputTranslations")] public required PreSerializedJson InputTranslations { get; init; }
    [JsonPropertyName("operationsView")] public required WebOperationsViewDto OperationsView { get; init; }
    [JsonPropertyName("spanshView")] public required SpanshSystemDisplay SpanshView { get; init; }
    [JsonPropertyName("spanshEnabled")] public bool SpanshEnabled { get; init; }
    [JsonPropertyName("unifiedFactions")] public required PreSerializedJson UnifiedFactions { get; init; }
    [JsonPropertyName("unifiedStations")] public required PreSerializedJson UnifiedStations { get; init; }
    [JsonPropertyName("unifiedOnFoot")] public required PreSerializedJson UnifiedOnFoot { get; init; }
    [JsonPropertyName("unifiedCarrierInventory")] public required PreSerializedJson UnifiedCarrierInventory { get; init; }
    [JsonPropertyName("enabledIntegrations")] public required WebEnabledIntegrationsDto EnabledIntegrations { get; init; }
    [JsonPropertyName("serviceHealth")] public required List<ExternalServiceHealthItem> ServiceHealth { get; init; }
    [JsonPropertyName("statusBarText")] public required string StatusBarText { get; init; }
    [JsonPropertyName("diagnosticIssues")] public required WebDiagnosticIssueDto[] DiagnosticIssues { get; init; }
    [JsonPropertyName("inaraSystemUrl")] public required string InaraSystemUrl { get; init; }
    [JsonPropertyName("surfaceBookmarks")] public required SurfaceBookmarkItem[] SurfaceBookmarks { get; init; }
    [JsonPropertyName("miningTargets")] public required string MiningTargets { get; init; }
    [JsonPropertyName("miningMinPercent")] public int MiningMinPercent { get; init; }
    [JsonPropertyName("miningTargetCores")] public required string MiningTargetCores { get; init; }
    [JsonPropertyName("prospectorEval")] public MiningEvaluationResult? ProspectorEval { get; init; }
    [JsonPropertyName("autoContextDeck")] public bool AutoContextDeck { get; init; }
    [JsonPropertyName("autoContextDeckTabId")] public required string AutoContextDeckTabId { get; init; }
    [JsonPropertyName("deckTabs")] public required PreSerializedJson DeckTabs { get; init; }
    [JsonPropertyName("deckConfigRevision")] public long DeckConfigRevision { get; init; }
    [JsonPropertyName("radioStatus")] public RadioStatusSnapshot? RadioStatus { get; init; }
    [JsonPropertyName("radioStations")] public PreSerializedJson? RadioStations { get; init; }
    [JsonPropertyName("radioPresets")] public PreSerializedJson? RadioPresets { get; init; }
    [JsonPropertyName("radioOptions")] public required WebRadioOptionsDto RadioOptions { get; init; }
    [JsonPropertyName("audioMixer")] public required WebAudioMixerDto AudioMixer { get; init; }
    [JsonPropertyName("engineeringCatalog")] public required PreSerializedJson EngineeringCatalog { get; init; }
    [JsonPropertyName("carrierView")] public required CarrierDisplay CarrierView { get; init; }
    [JsonPropertyName("languageSettings")] public required PreSerializedJson LanguageSettings { get; init; }
    [JsonPropertyName("detailPopup")] public required PreSerializedJson DetailPopup { get; init; }
    [JsonPropertyName("uiTranslations")] public required PreSerializedJson UiTranslations { get; init; }
    [JsonPropertyName("aiCopilotEnabled")] public bool AiCopilotEnabled { get; init; }
    [JsonPropertyName("aiHandsFreeActive")] public bool AiHandsFreeActive { get; init; }
    [JsonPropertyName("aiAutoDisableWhenNoMic")] public bool AiAutoDisableWhenNoMic { get; init; }
    [JsonPropertyName("aiRequireWakeWord")] public bool AiRequireWakeWord { get; init; }
    [JsonPropertyName("aiWakeWord")] public required string AiWakeWord { get; init; }
    [JsonPropertyName("aiWakeWordFollowUpEnabled")] public bool AiWakeWordFollowUpEnabled { get; init; }
    [JsonPropertyName("aiWakeWordFollowUpSeconds")] public int AiWakeWordFollowUpSeconds { get; init; }
    [JsonPropertyName("aiSttEngine")] public required string AiSttEngine { get; init; }
    [JsonPropertyName("whisperOfflineReady")] public bool WhisperOfflineReady { get; init; }
    [JsonPropertyName("pendingAiProposals")] public required IReadOnlyList<AiConfigProposal> PendingAiProposals { get; init; }
    [JsonPropertyName("presetName")] public required string PresetName { get; init; }
    [JsonPropertyName("alerts")] public required IReadOnlyList<AlertNotification> Alerts { get; init; }
    [JsonPropertyName("activeAlerts")] public required IReadOnlyList<AlertNotification> ActiveAlerts { get; init; }
    [JsonPropertyName("alertToastDurationSeconds")] public int AlertToastDurationSeconds { get; init; }
    [JsonPropertyName("bannerAlertIds")] public required string[] BannerAlertIds { get; init; }
    [JsonPropertyName("galaxyStatus")] public required GalaxyStatusSnapshot GalaxyStatus { get; init; }
    [JsonPropertyName("landingPad")] public WebLandingPadDto? LandingPad { get; init; }
    [JsonPropertyName("systemMap")] public PreSerializedJson? SystemMap { get; init; }
    [JsonPropertyName("exobiologyGuide")] public WebExobiologyGuideDto? ExobiologyGuide { get; init; }
    [JsonPropertyName("ravenColonial")] public required WebRavenColonialDto RavenColonial { get; init; }
    [JsonPropertyName("tacticalEncounters")] public WebTacticalEncountersDto? TacticalEncounters { get; init; }
    [JsonPropertyName("sessionLedger")] public SessionLedgerSnapshot? SessionLedger { get; init; }
    [JsonPropertyName("flightRecorder")] public FlightRecorderStatus? FlightRecorder { get; init; }
    [JsonPropertyName("powerplayTactical")] public PowerplayTacticalSnapshot? PowerplayTactical { get; init; }
    [JsonPropertyName("shipAutonomy")] public FuelAutonomySnapshot? ShipAutonomy { get; init; }
    [JsonPropertyName("rebuyAudit")] public RebuyAuditSnapshot? RebuyAudit { get; init; }
    [JsonPropertyName("emergencyRescue")] public required EmergencyRescueSnapshot EmergencyRescue { get; init; }
    [JsonPropertyName("canopyBreach")] public required CanopyBreachSnapshot CanopyBreach { get; init; }
    [JsonPropertyName("groundCz")] public required GroundConflictZoneSnapshot GroundCz { get; init; }
    [JsonPropertyName("flightChecklist")] public required FlightChecklistSnapshot FlightChecklist { get; init; }
    [JsonPropertyName("systemHealth")] public required ProcessNetworkHealthSnapshot SystemHealth { get; init; }
    [JsonPropertyName("planetaryNav")] public required PlanetaryNavigationSnapshot PlanetaryNav { get; init; }
    [JsonPropertyName("routeFeeder")] public required RouteFeederSnapshot RouteFeeder { get; init; }
    [JsonPropertyName("carrierUpkeep")] public required CarrierUpkeepForecastSnapshot CarrierUpkeep { get; init; }
    [JsonPropertyName("carrierMarketMonitor")] public required CarrierMarketMonitorSnapshot CarrierMarketMonitor { get; init; }
    [JsonPropertyName("antiXeno")] public required AntiXenoTacticalSnapshot AntiXeno { get; init; }
    [JsonPropertyName("smugglingProtocol")] public required SmugglingProtocolSnapshot SmugglingProtocol { get; init; }
    [JsonPropertyName("rareGoods")] public required RareGoodsSnapshot RareGoods { get; init; }
    [JsonPropertyName("commanderProfiles")] public required MultiCommanderSnapshot CommanderProfiles { get; init; }
    [JsonPropertyName("fieldNotes")] public required FieldNotesSnapshot FieldNotes { get; init; }
    [JsonPropertyName("galnetPlayer")] public required GalnetPlayerSnapshot GalnetPlayer { get; init; }
    [JsonPropertyName("cockpitSoundboard")] public required SoundboardSnapshot CockpitSoundboard { get; init; }
    [JsonPropertyName("outfittingCompare")] public OutfittingComparatorSnapshot? OutfittingCompare { get; init; }
    [JsonPropertyName("colorAccessibilityPalette")] public required HudColorPalette ColorAccessibilityPalette { get; init; }
    [JsonPropertyName("nightMode")] public required NightModeSnapshot NightMode { get; init; }
    [JsonPropertyName("desktopDashboardLayout")] public required WebDashboardLayoutDto DesktopDashboardLayout { get; init; }
    [JsonPropertyName("headTracking")] public HeadTrackingOverlayState? HeadTracking { get; init; }
    [JsonPropertyName("missionBoardScan")] public MissionBoardScanResult? MissionBoardScan { get; init; }
    [JsonPropertyName("pioneerFinds")] public WebPioneerFindsDto? PioneerFinds { get; init; }
    [JsonPropertyName("bgsWatchlistDeltas")] public required WebBgsWatchlistDeltasDto BgsWatchlistDeltas { get; init; }
    [JsonPropertyName("wingSync")] public WingSyncSnapshot? WingSync { get; init; }
    [JsonPropertyName("pluginWidgets")] public IReadOnlyList<RenderedPluginWidget>? PluginWidgets { get; init; }
    [JsonPropertyName("activeSpanshRoute")] public required PreSerializedJson ActiveSpanshRoute { get; init; }
    [JsonPropertyName("boxelInfo")] public WebBoxelViewDto? BoxelInfo { get; init; }
    [JsonPropertyName("loadoutLinks")] public PreSerializedJson? LoadoutLinks { get; init; }
    [JsonPropertyName("engineeringWishlist")] public required PreSerializedJson EngineeringWishlist { get; init; }
    [JsonPropertyName("galnetArticles")] public required PreSerializedJson GalnetArticles { get; init; }
    [JsonPropertyName("galpedia")] public WebGalpediaDto? Galpedia { get; init; }
    [JsonPropertyName("bulkSalesTax")] public required BulkSalesTaxSnapshot BulkSalesTax { get; init; }
    [JsonPropertyName("storedModulesAnalysis")] public required PreSerializedJson StoredModulesAnalysis { get; init; }
    [JsonPropertyName("shipIntegrity")] public required ShipIntegritySnapshot ShipIntegrity { get; init; }
    [JsonPropertyName("passengerAdvisor")] public required PreSerializedJson PassengerAdvisor { get; init; }
    [JsonPropertyName("asteroidRespawns")] public required AsteroidRespawnSnapshot AsteroidRespawns { get; init; }
    [JsonPropertyName("astrophotography")] public required AstrophotographySnapshot Astrophotography { get; init; }
    [JsonPropertyName("commsHub")] public required CommsHubSnapshot CommsHub { get; init; }
    [JsonPropertyName("synthesisAdvisor")] public required PreSerializedJson SynthesisAdvisor { get; init; }
    [JsonPropertyName("notorietyTracker")] public required NotorietySnapshot NotorietyTracker { get; init; }
    [JsonPropertyName("slfCrew")] public required SlfCrewSnapshot SlfCrew { get; init; }
    [JsonPropertyName("combatPostMortem")] public required CombatPostMortemSnapshot CombatPostMortem { get; init; }
    [JsonPropertyName("buckyballTimer")] public required BuckyballTimerSnapshot BuckyballTimer { get; init; }
    [JsonPropertyName("unlockRoadmap")] public required PreSerializedJson UnlockRoadmap { get; init; }
    [JsonPropertyName("afkGuardian")] public required AfkGuardianSnapshot AfkGuardian { get; init; }
    [JsonPropertyName("jumpSandbox")] public required JumpSandboxTelemetrySnapshot JumpSandbox { get; init; }
    [JsonPropertyName("stationQuickFlip")] public required StationQuickFlipSnapshot StationQuickFlip { get; init; }
    [JsonPropertyName("padSizeGuard")] public required PadSizeGuardSnapshot PadSizeGuard { get; init; }
    [JsonPropertyName("cadetTutor")] public required CadetTutorSnapshot CadetTutor { get; init; }
    [JsonPropertyName("cqcTracker")] public required CqcTrackerSnapshot CqcTracker { get; init; }
    [JsonPropertyName("codexTracker")] public required CodexTrackerSnapshot CodexTracker { get; init; }
    [JsonPropertyName("loreRadar")] public required LoreRadarSnapshot LoreRadar { get; init; }
    [JsonPropertyName("hasLatestDiscoveryCard")] public bool HasLatestDiscoveryCard { get; init; }
    [JsonPropertyName("streamerPrivacy")] public required WebStreamerPrivacyDto StreamerPrivacy { get; init; }
    [JsonPropertyName("aiMetrics")] public required WebAiMetricsDto AiMetrics { get; init; }
    [JsonPropertyName("activeCovasProfile")] public required ResolvedCovasProfile ActiveCovasProfile { get; init; }
    [JsonPropertyName("bindings")] public required PreSerializedJson Bindings { get; init; }
    [JsonPropertyName("voiceMacros")] public required VoiceMacroDefinition[] VoiceMacros { get; init; }
    [JsonPropertyName("isMacroRunning")] public bool IsMacroRunning { get; init; }
    [JsonPropertyName("screenshotManager")] public required WebScreenshotManagerDto ScreenshotManager { get; init; }
    [JsonPropertyName("logbookEntries")] public required CommanderLogbookEntry[] LogbookEntries { get; init; }
    [JsonPropertyName("appVersion")] public required string AppVersion { get; init; }
}
