// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Config/AppConfig.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Persistent user configuration model serialized to config.json.
// -----------------------------------------------------------------------------

using System;
using System.IO;
using System.Text.Json.Serialization;
using HUDnopy.Abstractions;

namespace HUDnopy.Models;

/// <summary>
/// Persistent user configuration model serialized to config.json.
/// </summary>
public class AppConfig
{
    public int WebServerPort { get => field; set => field = Math.Clamp(value, 1024, 65535); } = 5050;
    public bool AutoStartWebServer { get; set; } = true;
    public string WebAccessMode { get; set; } = "local";
    public string WebVpnInterfaceId { get; set; } = "";
    public string JournalFolderPath { get; set; } = GetDefaultJournalPath();
    public string BindingsFolderPath { get; set; } = GetDefaultBindingsPath();
    public string SelectedBindsFile { get; set; } = ""; // Empty = auto-detect from StartPreset
    public string ThemeName { get; set; } = "Naranja HUD (Clásico)";
    public string ThemeAccentHex { get; set; } = "#FF7100";
    public string ThemeSecondaryHex { get; set; } = "#FFB300";
    public bool FocusGameWindowOnInput { get; set; } = true;
    public bool HideUnassignedBindings { get; set; }
    public bool HideNavigationMenuText { get; set; }
    public string InterfaceLanguage { get; set; } = "en-GB";
    public bool EnableSpanshSystemData { get; set; }
    public bool EnableSpanshFactionsDump { get; set; }
    public bool SpanshFactionsAutoUpdate { get; set; }
    public int DesktopFontScalePercent { get => field; set => field = Math.Clamp(value, 50, 200); } = 100;
    public bool StartMinimizedToTray { get; set; }
    public string NavigationMenuPosition { get; set; } = "left";
    public List<string> HeaderModules { get; set; } = ["system", "credits"];
    public string DashboardLayoutPreset { get; set; } = "default";
    public List<string> DashboardCardOrder { get; set; } = [];
    public List<string> DashboardHiddenCards { get; set; } = [];
    public List<string>? DashboardWideCards { get; set; }
    public int GameProcessExitGraceSeconds { get => field; set => field = Math.Clamp(value, 1, 300); } = 15;
    public int FuelLowThresholdPercent { get => field; set => field = Math.Clamp(value, 1, 95); } = 20;
    public int FuelCriticalThresholdPercent { get => field; set => field = Math.Clamp(value, 1, 90); } = 10;
    public int HullCriticalThresholdPercent { get => field; set => field = Math.Clamp(value, 1, 99); } = 50;
    public int MissionExpiryWarningHours { get => field; set => field = Math.Clamp(value, 1, 168); } = 24;
    public int MissionExpiryCriticalHours { get => field; set => field = Math.Clamp(value, 1, 72); } = 1;
    public int CargoFullThresholdPercent { get => field; set => field = Math.Clamp(value, 10, 100); } = 90;
    public int FsdHealthThresholdPercent { get => field; set => field = Math.Clamp(value, 10, 100); } = 80;
    public double HighGravityThresholdG { get => field; set => field = double.IsFinite(value) ? Math.Clamp(value, 0.2, 20.0) : 1.5; } = 1.5;
    public int AlertToastDurationSeconds { get => field; set => field = Math.Clamp(value, 3, 30); } = 10;
    public bool SuppressInfoAlertsInCombat { get; set; }
    public int AlertSoundVolumePercent { get => field; set => field = Math.Clamp(value, 0, 100); } = 100;
    public List<string> AlertSoundDirectories { get; set; } = [];
    public string SpeechVoiceName { get; set; } = "";
    public string SpeechEngine { get; set; } = "sapi"; // "sapi" | "piper"
    public string PiperVoiceId { get; set; } = "auto";
    public int SpeechRate { get; set; }
    public string SpeechQueueMode { get; set; } = "tactical";
    public int SpeechQueueExpirationSeconds { get => field; set => field = Math.Clamp(value, 1, 60); } = 5;
    public bool CaptureUnhandledEvents { get; set; }
    public bool EnableAutoUpdateCheck { get; set; }
    public bool HasCompletedFirstRunWizard { get; set; } = false;
    public bool WriteUnhandledEventsToFile { get; set; } = true;
    public bool GroupUnhandledEvents { get; set; } = true;
    public Dictionary<string, int> MaterialWishlist { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string MiningTargetMinerals { get; set; } = "Platinum, Osmium, Painite, LowTemperatureDiamond, Opal, Monazite, Musgravite, Alexandrite, Benitoite, Grandidierite, Rhodplumsite, Serendibite";
    public int MiningMinPercent { get => field; set => field = Math.Clamp(value, 1, 100); } = 25;
    public string MiningTargetCores { get; set; } = "";
    public List<SurfaceBookmarkItem> SurfaceBookmarks { get; set; } = new();
    public bool AutoContextDeck { get; set; }
    public List<DeckMacroDefinition> CustomMacros { get; set; } = new();
    public Dictionary<string, string> SystemNotes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool EnableEddnUpload { get; set; }
    public bool EnableEdsmSync { get; set; }
    public bool EdsmAnnounceFirstDiscovery { get; set; } = true;
    public string EdsmCommanderName { get; set; } = "";
    public string EdsmApiKey { get; set; } = "";
    public bool EnableInaraSync { get; set; }
    public string InaraCommanderName { get; set; } = "";
    public string InaraApiKey { get; set; } = "";
    public bool EnableFrontierCapi { get; set; }
    public string FrontierCapiClientId { get; set; } = "";
    public int FrontierCapiCallbackPort { get => field; set => field = Math.Clamp(value, 1024, 65535); } = 5055;
    public bool EnableEliteBgsWatchlist { get; set; }
    public string EliteBgsWatchedFactions { get; set; } = "";
    public bool EnableArdentMarketApi { get; set; }
    public bool EnableEdastroDssa { get; set; }
    public bool EnableGalpedia { get; set; }
    public bool EnableCanonnUpload { get; set; }
    public bool EnableDiscord { get; set; }
    public string DiscordWebhookUrl { get; set; } = "";
    public bool DiscordWebhookOnElw { get; set; } = true;
    public bool DiscordWebhookOnCarrierJump { get; set; } = true;
    public bool DiscordWebhookOnBgsAlert { get; set; } = true;
    public List<string> EngineeringWishlistBlueprints { get; set; } = new();
    public bool EnableAiCopilot { get; set; }
    public string AiActiveProvider { get; set; } = "ollama"; // "ollama" | "gemini" | "openai"
    public string AiOllamaEndpoint { get; set; } = "http://localhost:11434/v1";
    public string AiOllamaModel { get; set; } = "qwen2.5:7b";
    public string AiGeminiApiKey { get; set; } = "";
    public string AiGeminiModel { get; set; } = "gemini-flash-lite-latest";
    public string AiOpenAiEndpoint { get; set; } = "https://api.groq.com/openai/v1";
    public string AiOpenAiApiKey { get; set; } = "";
    public string AiOpenAiModel { get; set; } = "llama-3.3-70b-versatile";
    public string AiPersonality { get; set; } = "covas"; // "covas" | "tactical" | "scientist" | "sarcastic"
    public bool AiSpeakReplies { get; set; } = true;
    public bool AiAllowActions { get; set; } = true;
    public bool AiDynamicEvents { get; set; }
    public int AiDynamicEventCooldownSeconds { get; set; } = 45;
    public bool AiRequireWakeWord { get; set; }
    public string AiWakeWord { get; set; } = "COVAS";
    public bool AiWakeWordFollowUpEnabled { get; set; }
    public int AiWakeWordFollowUpSeconds { get => field; set => field = Math.Clamp(value, 3, 120); } = 15;
    public bool AiPttAutoStopOnSilence { get; set; }
    public bool AiAutoDisableWhenNoMic { get; set; } = true;
    public string AiCustomPersonality { get; set; } = "";
    public string AiVerbosity { get; set; } = "normal";
    public string AiThinkingMode { get; set; } = "auto"; // "no" | "auto" | "yes"
    public bool AiSystemArrivalBriefing { get; set; }
    public bool AiGlobalPttHotkeyEnabled { get; set; }
    public string AiGlobalPttHotkey { get; set; } = "Ctrl+Alt+V";
    public bool AiTacticalHighGravity { get; set; } = true;
    public bool AiTacticalValuableSignals { get; set; } = true;
    public bool AiTacticalMiningProspector { get; set; } = true;
    public bool AiTacticalRadioChatter { get; set; }
    public bool AiVoiceMacrosEnabled { get; set; } = true;
    public List<VoiceMacroDefinition> AiVoiceMacros { get; set; } = VoiceMacroDefinition.CreateDefaults();
    // v0.8.0 — Approach Briefing, Ship COVAS Profiles & Automatic Screenshot Manager
    public bool AiApproachBriefing { get; set; }
    public bool AiChatterUseCommsDsp { get; set; } = true;
    public bool EnableShipCovasProfiles { get; set; }
    public Dictionary<string, ShipCovasProfile> ShipRoleCovasProfiles { get; set; } = ShipCovasProfile.CreateDefaultRoleProfiles();
    public Dictionary<string, ShipCovasProfile> ShipSpecificCovasProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool EnableScreenshotManager { get; set; }
    public string ScreenshotSourceFolder { get; set; } = GetDefaultScreenshotsPath();
    public string ScreenshotOutputFolder { get; set; } = "";
    public string ScreenshotFormat { get; set; } = "png";
    public int ScreenshotJpegQuality { get => field; set => field = Math.Clamp(value, 50, 100); } = 92;
    public string ScreenshotFilenameTemplate { get; set; } = "{date}_{system}_{body}";
    public bool ScreenshotSubfolderBySystem { get; set; }
    public bool ScreenshotDeleteOriginalBmp { get; set; }
    public bool ScreenshotSendToDiscord { get; set; }
    // v0.8.0 — Category 5 QoL, Mobile Push, OBS Overlay & VR Overlay
    public bool EnableMobilePush { get; set; }
    public string PushNtfyUrl { get; set; } = "";
    public string PushNtfyToken { get; set; } = "";
    public string PushTelegramBotToken { get; set; } = "";
    public string PushTelegramChatId { get; set; } = "";
    public bool PushOnCarrierJump { get; set; } = true;
    public bool PushOnCarrierLowTritium { get; set; } = true;
    public int PushCarrierTritiumThreshold { get => field; set => field = Math.Clamp(value, 50, 1000); } = 200;
    public bool PushOnCovasTimer { get; set; } = true;
    public bool PushOnValuableDiscovery { get; set; }
    public bool PushOnBgsAlert { get; set; }
    public bool EnableObsOverlay { get; set; }
    public bool OverlayHideMainWindow { get; set; }
    public bool OverlayVrCaptureMode { get; set; }
    public int OverlayFontScalePercent { get => field; set => field = Math.Clamp(value, 80, 200); } = 100;
    public List<string> AiCommanderMemory { get; set; } = new();
    // v0.5.0 — Click-Through Overlay, Custom Control Deck, Offline Whisper STT & Cockpit Radio
    public double OverlayOpacity { get; set; } = 0.84;
    public bool OverlayClickThrough { get; set; } = true;
    public double? OverlayLeft { get; set; }
    public double? OverlayTop { get; set; }
    public string OverlayToggleHotkey { get; set; } = "Ctrl+Alt+O";
    public List<DeckTabDefinition> DeckTabs { get; set; } = new();
    public bool UseCustomDeckLayout { get; set; } = false;
    public string AiSttEngine { get; set; } = "auto";
    public string WhisperModelId { get; set; } = "tiny";
    public bool WhisperUseGpuVulkan { get; set; } = false;
    public int RadioVolumePercent { get; set; } = 45;
    public bool RadioAutoDuckEnabled { get; set; } = true;
    public string RadioLastStationId { get; set; } = "sidewinder";
    public string RadioDspMode { get; set; } = "hifi"; // "hifi" | "cockpit" | "comms"
    public bool RadioSquelchEnabled { get; set; } = true;
    public bool RadioCombatDuckEnabled { get; set; } = true;
    public bool RadioWitchspaceStaticEnabled { get; set; } = true;
    public bool RadioAutoContextEnabled { get; set; }
    public string RadioContextExplorationStationId { get; set; } = "somafm-deepspaceone";
    public string RadioContextCombatStationId { get; set; } = "sidewinder";
    public string RadioContextDockedStationId { get; set; } = "lave";
    // Unified NAudio 3.4 Master Mixer, Device Routing, COVAS Voice DSP & Tactical SFX
    public int AudioMasterVolumePercent { get; set; } = 100;
    public bool AudioMasterMuted { get; set; }
    public int AudioVoiceVolumePercent { get; set; } = 100;
    public bool AudioVoiceMuted { get; set; }
    public bool AudioAlertsMuted { get; set; }
    public bool AudioRadioMuted { get; set; }
    public string AudioRadioOutputDeviceId { get; set; } = "";
    public string AudioVoiceOutputDeviceId { get; set; } = "";
    public string AudioAlertsOutputDeviceId { get; set; } = "";
    public string AudioVoiceDspMode { get; set; } = "natural"; // "natural" | "covas" | "eva"
    public bool AudioRogerBeepEnabled { get; set; } = true;
    public bool AudioDeckClickEnabled { get; set; } = true;
    // Physical Cockpit Hardware (Bass Shakers / Stream Deck / UDP LED Bridge — strictly opt-in)
    public bool EnableHaptics { get; set; }
    public string HapticOutputDeviceId { get; set; } = "";
    public int HapticGainPercent { get => field; set => field = Math.Clamp(value, 0, 100); } = 75;
    public bool EnableHardwareApi { get; set; }
    public bool EnableHardwareActions { get; set; }
    public bool EnableHardwareUdp { get; set; }
    // Local Model Context Protocol (MCP) Server — strictly opt-in, loopback only, read-only by default
    public bool EnableMcpServer { get; set; }
    public bool EnableMcpWriteTools { get; set; }
    // Prometheus / OpenMetrics text exposition endpoint (GET /metrics) — strictly opt-in, loopback only
    public bool EnablePrometheusMetrics { get; set; }
    public string HardwareUdpHost { get; set; } = "127.0.0.1";
    public int HardwareUdpPort { get => field; set => field = Math.Clamp(value, 1024, 65535); } = 4242;
    public List<string> RadioFavoriteIds { get; set; } = new()
    {
        "sidewinder", "lave", "hutton", "somafm-missioncontrol", "somafm-deepspaceone", "somafm-spacestation"
    };
    public List<RadioStationItem> CustomRadioStations { get; set; } = new();
    public bool EnableUiVisualEffects { get; set; } = true;
    // Exploration Anomaly & HGE Predictor (offline Journal Scan/FSDJump evaluator)
    public bool EnableAnomalyPredictor { get; set; } = true;
    public double AnomalyHighGravityThresholdG { get; set; } = 3.0;
    public double AnomalyEccentricityThreshold { get; set; } = 0.85;
    public bool AnomalyEnableShepherdMoons { get; set; } = true;
    public bool AnomalyEnableRingGrazing { get; set; } = true;
    public bool AnomalyEnableHeliumRichBoxel { get; set; } = true;
    public bool AnomalyEnableHgePredictor { get; set; } = true;
    // Raven Colonial colonisation sync (opt-in)
    public bool EnableRavenColonial { get; set; }
    public string RavenColonialBuildId { get; set; } = "";
    public string RavenColonialApiKey { get; set; } = "";
    public bool RavenColonialAutoContribute { get; set; } = true;
    // Declarative JSON Plugins (strictly opt-in, zero code execution)
    public List<string> EnabledPluginIds { get; set; } = new();
    public bool AllowPluginWebhooks { get; set; }
    // BGS Watchlist post-tick alert threshold (%) and E2EE Wingman Sync (strictly opt-in)
    public double EliteBgsInfluenceAlertThreshold { get; set; } = 1.5;
    public bool EnableWingSync { get; set; }
    public string WingSyncMode { get; set; } = "client"; // "host" | "client"
    public string WingSyncRoomId { get; set; } = "";
    public string WingSyncSecretKey { get; set; } = "";
    public string WingSyncRelayUrl { get; set; } = "";
    public string WingSyncCertFingerprint { get; set; } = "";
    public bool WingSyncAllowPrivateSelfSigned { get; set; }
    // Engineering & safety thresholds (Category 9)
    public int RebuySafetyMultiplier { get; set; } = 2;
    public string TargetBuildName { get; set; } = "";
    public string TargetBuildSpec { get; set; } = "";
    // Accessibility & Head Tracking UDP Auto-Dim (Category 10, strictly opt-in)
    public string ColorAccessibilityMode { get; set; } = ColorAccessibilityCatalog.ModeStandard;
    public bool EnableHeadTrackingUdp { get; set; }
    public int HeadTrackingUdpPort { get => field; set => field = Math.Clamp(value, 1024, 65535); } = 4242;
    public int HeadTrackingYawThresholdDeg { get => field; set => field = Math.Clamp(value, 8, 70); } = 22;
    public int HeadTrackingPitchThresholdDeg { get => field; set => field = Math.Clamp(value, 8, 60); } = 18;
    public int HeadTrackingDimOpacityPercent { get => field; set => field = Math.Clamp(value, 5, 80); } = 22;
    public bool OverlayDimOnGuiFocus { get; set; } = true;
    public bool HeadTrackingCollapseContextWhenDimmed { get; set; } = true;
    // System Utilities, .binds Profile Vault, Launcher & Health Strip (Category 13, opt-in)
    public bool EnableAutoBindsBackup { get; set; }
    public int MaxBindsBackupSnapshots { get => field; set => field = Math.Clamp(value, 5, 100); } = 25;
    public string GameLaunchMode { get; set; } = "steam"; // "steam" | "epic" | "frontier" | "custom"
    public string CustomGameLauncherPath { get; set; } = "";
    public string LastSelectedBindsProfileId { get; set; } = "";
    public bool EnableHealthMiniStrip { get; set; }
    public bool EnableFrontierLatencyProbe { get; set; }
    // Precision Planetary Navigation, Glide Helper & Route Feeder (Category 14)
    public bool EnableSurfaceVoiceGuidance { get; set; }
    public bool EnableGlideHelperAudio { get; set; }
    public bool RouteFeederAutoCopy { get; set; } = true;
    public bool RouteFeederVoiceAnnounce { get; set; }
    // Fleet Carrier Upkeep Forecaster & Market Arbitrage Monitor (Category 15)
    public int CarrierUpkeepWarningWeeks { get => field; set => field = Math.Clamp(value, 1, 104); } = 4;
    public int CarrierLowStockThresholdTons { get => field; set => field = Math.Clamp(value, 5, 5000); } = 50;
    // Anti-Xeno Tactical Assistant, Smuggling Protocol & Rare Goods Route Planner (Category 16)
    public bool EnableAxTacticalAlerts { get; set; } = true;
    public bool EnableSmugglingProtocolAlerts { get; set; } = true;
    public int RareGoodsOptimalDistanceLy { get => field; set => field = Math.Clamp(value, 80, 250); } = 160;
    // Multi-CMDR Profile Switcher, Cockpit Soundboard & Immersion Utilities (Category 17)
    public bool AutoSwitchCommanderProfile { get; set; } = true;
    public string ActiveCommanderFid { get; set; } = "";
    public bool EnableCockpitSoundboard { get; set; } = true;
    public int CockpitSoundboardGainPercent { get => field; set => field = Math.Clamp(value, 0, 100); } = 35;
    // v0.9.0 Block 1 — Streamer Privacy Mode & Journal Auto-Archiver
    public bool StreamerPrivacyEnabled { get; set; }
    public string StreamerPrivacyScope { get; set; } = "global"; // "global" | "obs-only"
    public bool StreamerPrivacyHideLocation { get; set; } = true;
    public bool StreamerPrivacyHideCarrier { get; set; } = true;
    public bool StreamerPrivacyHideTargetsAndCmdr { get; set; } = true;
    public bool StreamerPrivacyHideCredits { get; set; }
    public bool StreamerPrivacyRedactAlertsAndTts { get; set; } = true;
    public int JournalArchiveRetainDays { get => field; set => field = Math.Clamp(value, 7, 3650); } = 30;
    public int JournalArchiveRetainMinFiles { get => field; set => field = Math.Clamp(value, 5, 500); } = 20;
    // v0.9.0 Block 4 — Local Chat Translator & Comms Quick-Reply Presets
    public bool EnableCommsTranslator { get; set; }
    public bool CommsTranslatorSpeakTts { get; set; }
    public List<CommsQuickReplyPreset> CommsQuickReplies { get; set; } = CommsQuickReplyPreset.CreateDefaults();
    // v0.9.0 Block B — Automatic Cockpit Red Shift (Night Mode)
    public string NightModeSetting { get; set; } = "off"; // "off" | "on" | "auto"
    public int NightModeStartHour { get => field; set => field = Math.Clamp(value, 0, 23); } = 22;
    public int NightModeEndHour { get => field; set => field = Math.Clamp(value, 0, 23); } = 6;
    // v0.9.0 Block F — New Commander / Cadet Tutor Mode
    public bool EnableCadetTutorMode { get; set; }
    public bool CadetTutorSpeakTts { get; set; } = true;
    public Dictionary<string, string> SettingsExpandedPanels { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, AlertChannelPreferences> AlertPreferences { get; set; } =
        AlertDefinitions.CreateDefaultPreferences();

    public static string GetDefaultJournalPath() =>
        PlatformServices.ElitePathResolver.GetDefaultJournalPath();

    public static string GetDefaultBindingsPath() =>
        PlatformServices.ElitePathResolver.GetDefaultBindingsPath();

    public static string GetDefaultScreenshotsPath() =>
        PlatformServices.ElitePathResolver.GetDefaultScreenshotsPath();
}

public class HudThemePreset
{
    public string Name { get; set; } = "";
    public string AccentHex { get; set; } = "#FF7100";
    public string SecondaryHex { get; set; } = "#FFB300";
}

/// <summary>
/// User-customized Control Deck button persisted in config.json and synced to the Web HUD.
/// </summary>
public class CustomDeckButtonItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Label { get; set; } = "";
    public string Icon { get; set; } = "⚡";
    public string ActionId { get; set; } = "";
    public string AccentHex { get; set; } = "";
    public int Order { get; set; }
    public bool IsVisible { get; set; } = true;
    public bool IsFavorite { get; set; }
    public bool RequireConfirmation { get; set; }
    public double SizeScale { get => field; set => field = HUDnopy.Services.DeckLayoutService.ClampSizeScale(value); } = 1.0;
}

/// <summary>
/// Customizable Control Deck tab containing an ordered list of buttons and optional auto-context trigger.
/// </summary>
public class DeckTabDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public string Icon { get; set; } = "🎛";
    public string AutoContext { get; set; } = ""; // "" | "combat" | "srv" | "onfoot" | "landing"
    public int Order { get; set; }
    public bool IsVisible { get; set; } = true;
    public List<CustomDeckButtonItem> Buttons { get; set; } = new();
}

/// <summary>
/// Cockpit Radio station definition (built-in community stations or user-added custom stream URLs).
/// </summary>
public class RadioStationItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string StreamUrl { get; set; } = "";
    public string Genre { get; set; } = "";
}

/// <summary>
/// Instant zero-LLM voice macro mapping spoken trigger phrases to keyboard/macro action sequences.
/// </summary>
public class VoiceMacroDefinition
{
    public string TriggerPhrase { get; set; } = "";
    public string Steps { get; set; } = "";
    public string SpokenConfirmation { get; set; } = "";

    public static List<VoiceMacroDefinition> CreateDefaults() =>
    [
        new()
        {
            TriggerPhrase = "modo combate, postura de combate, combat mode, combat posture",
            Steps = "Macro:CombatPosture",
            SpokenConfirmation = "Postura de combate activada."
        },
        new()
        {
            TriggerPhrase = "evasión máxima, modo escape, escape mode, evasive maneuvers",
            Steps = "Macro:EscapePosture",
            SpokenConfirmation = "Maniobra de evasión máxima iniciada."
        },
        new()
        {
            TriggerPhrase = "escape silencioso, modo sigilo, silent escape, silent running",
            Steps = "Macro:SilentEscape",
            SpokenConfirmation = "Navegación silenciosa y eyector térmico activados."
        },
        new()
        {
            TriggerPhrase = "preparar aterrizaje, landing prep, tren de aterrizaje",
            Steps = "SetSpeedZero, DELAY:150, LandingGearToggle, DELAY:150, ShipSpotLightToggle",
            SpokenConfirmation = "Secuencia de aproximación y tren de aterrizaje ejecutada."
        },
        new()
        {
            TriggerPhrase = "secuencia de despegue, despegue rapido, takeoff sequence, launch sequence",
            Steps = "Macro:TakeoffSequence",
            SpokenConfirmation = "Secuencia de despegue ejecutada."
        }
    ];
}

/// <summary>
/// COVAS personality, verbosity, voice DSP, and Piper TTS voice profile bound to a ship role or individual ship.
/// </summary>
public class ShipCovasProfile
{
    public string Personality { get; set; } = "";
    public string CustomPrompt { get; set; } = "";
    public string Verbosity { get; set; } = "";
    public string VoiceDspMode { get; set; } = "";
    public string PiperVoiceId { get; set; } = "";

    public static Dictionary<string, ShipCovasProfile> CreateDefaultRoleProfiles() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["combat"] = new() { Personality = "tactical", Verbosity = "brief", VoiceDspMode = "covas", PiperVoiceId = "" },
        ["exploration"] = new() { Personality = "scientist", Verbosity = "detailed", VoiceDspMode = "natural", PiperVoiceId = "" },
        ["mining"] = new() { Personality = "covas", Verbosity = "normal", VoiceDspMode = "natural", PiperVoiceId = "" },
        ["trade"] = new() { Personality = "covas", Verbosity = "normal", VoiceDspMode = "natural", PiperVoiceId = "" },
        ["carrier"] = new() { Personality = "covas", Verbosity = "normal", VoiceDspMode = "covas", PiperVoiceId = "" }
    };
}

/// <summary>
/// Compile-time System.Text.Json source generation context for reflection-free <see cref="AppConfig"/> persistence.
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppConfig))]
internal partial class AppConfigJsonContext : JsonSerializerContext;
