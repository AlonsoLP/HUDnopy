// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Infrastructure/ConfigService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Thread-safe loader, validator, and saver for persistent application settings.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HUDnopy.Abstractions;
using HUDnopy.Models;
using HUDnopy.Localization;

namespace HUDnopy.Services;

/// <summary>
/// Thread-safe loader, validator, and saver for persistent application settings.
/// </summary>
public class ConfigService
{
    private const string DpapiPrefix = "dpapi:";
    private const string CrossPlatformCipherPrefix = "enc:v1:";

    private static bool IsProtectedSecretValue(string value) =>
        value.StartsWith(DpapiPrefix, StringComparison.Ordinal) ||
        value.StartsWith(CrossPlatformCipherPrefix, StringComparison.Ordinal);
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };
    private static readonly string[] SecretJsonProperties =
    [
        nameof(AppConfig.EdsmApiKey),
        nameof(AppConfig.InaraApiKey),
        nameof(AppConfig.DiscordWebhookUrl),
        nameof(AppConfig.AiGeminiApiKey),
        nameof(AppConfig.AiOpenAiApiKey),
        nameof(AppConfig.PushNtfyToken),
        nameof(AppConfig.PushTelegramBotToken),
        nameof(AppConfig.RavenColonialApiKey),
        nameof(AppConfig.WingSyncSecretKey)
    ];

    /// <summary>
    /// Shared lock guarding in-place mutations and serialization of AppConfig collections.
    /// Lock ordering: _writeLock -> StateSyncRoot -> DeckLayoutService.DeckTabsSyncRoot.
    /// </summary>
    public static readonly object StateSyncRoot = new();

    private readonly string _configPath;
    private readonly Lock _themeApplyLock = new();
    private readonly Dictionary<string, (string Plaintext, string Cipher)> _secretProtectionCache = new(StringComparer.Ordinal);
    private ISecretProtector? _secretProtectionCacheProtector;
    private volatile AppConfig _current = null!;
    private IHudThemeApplier? _lastAppliedThemeApplier;
    private string _lastAppliedAccentHex = "";
    private string _lastAppliedSecondaryHex = "";
    private string _lastAppliedAccessibilityMode = "";

    public AppConfig Current
    {
        get => _current;
        private set => _current = value;
    }
    public string ConfigFilePath => _configPath;
    public event Action<AppConfig>? ConfigChanged;

    /// <summary>
    /// Validates a 6-digit (<c>#RRGGBB</c>) or 8-digit (<c>#AARRGGBB</c>) hexadecimal color string.
    /// </summary>
    public static bool IsValidHexColor(string? hex, bool allowAlpha = true)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return false;
        string trimmed = hex.Trim();
        if (trimmed[0] != '#' || (trimmed.Length != 7 && (!allowAlpha || trimmed.Length != 9)))
            return false;
        for (int i = 1; i < trimmed.Length; i++)
        {
            if (!Uri.IsHexDigit(trimmed[i]))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Normalizes a 6-digit hex color string (with or without leading <c>#</c>) to uppercase <c>#RRGGBB</c>, or returns <see langword="null"/> if invalid.
    /// </summary>
    public static string? NormalizeHex6(string? raw)
    {
        string trimmed = (raw ?? "").Trim();
        if (trimmed.StartsWith('#'))
            trimmed = trimmed[1..];
        if (trimmed.Length != 6)
            return null;
        foreach (char c in trimmed)
        {
            if (!Uri.IsHexDigit(c))
                return null;
        }
        return "#" + trimmed.ToUpperInvariant();
    }

    public static readonly List<HudThemePreset> Presets = new()
    {
        new HudThemePreset { Name = "Naranja HUD (Clásico)", AccentHex = "#FF7100", SecondaryHex = "#FFB300" },
        new HudThemePreset { Name = "Ámbar Profundo", AccentHex = "#FF9800", SecondaryHex = "#FFD54F" },
        new HudThemePreset { Name = "Cian Imperial", AccentHex = "#00E5FF", SecondaryHex = "#80D8FF" },
        new HudThemePreset { Name = "Azul Federación", AccentHex = "#2979FF", SecondaryHex = "#82B1FF" },
        new HudThemePreset { Name = "Verde Alianza", AccentHex = "#00E676", SecondaryHex = "#69F0AE" },
        new HudThemePreset { Name = "Rojo Alerta Táctica", AccentHex = "#FF1744", SecondaryHex = "#FF8A80" },
        new HudThemePreset { Name = "Violeta Guardian", AccentHex = "#D500F9", SecondaryHex = "#EA80FC" }
    };

    internal static bool IsDirectoryWritable(string directory)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                return false;
            if (JournalEventHelpers.HasReparsePointInPath(directory))
                return false;
            string probe = Path.Combine(directory, $".hudnopy-write-{Environment.ProcessId}-{Guid.NewGuid():N}.tmp");
            using (var fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
            }
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="directory"/> is a Velopack-managed
    /// ephemeral application version folder (<c>...\{packId}\current\</c> alongside <c>..\Update.exe</c>).
    /// User configuration and pairing certificates must never be written inside it.
    /// </summary>
    internal static bool IsManagedInstallDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return false;

        try
        {
            string full = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string leaf = Path.GetFileName(full);
            if (!string.Equals(leaf, "current", StringComparison.OrdinalIgnoreCase))
                return false;

            string? parent = Path.GetDirectoryName(full);
            return !string.IsNullOrEmpty(parent) && File.Exists(Path.Combine(parent, "Update.exe"));
        }
        catch
        {
            return false;
        }
    }

    internal static string ResolveConfigPathForDirectory(string baseDir)
    {
        if (!IsManagedInstallDirectory(baseDir) && IsDirectoryWritable(baseDir))
            return Path.Combine(baseDir, "config.json");

        string localDir = HttpClientHeaderDefaults.GetLocalDataPath();
        Directory.CreateDirectory(localDir);
        return Path.Combine(localDir, "config.json");
    }

    private static string ResolveConfigPath() =>
        ResolveConfigPathForDirectory(AppDomain.CurrentDomain.BaseDirectory);

    public IHudThemeApplier? ThemeApplier { get; set; }

    public ConfigService(IHudThemeApplier? themeApplier = null) : this(ResolveConfigPath(), themeApplier)
    {
    }

    internal ConfigService(string configPath, IHudThemeApplier? themeApplier = null)
    {
        _configPath = configPath;
        ThemeApplier = themeApplier;
        Current = Load();
    }

    public AppConfig Load()
    {
        lock (_writeLock)
        {
            _secretProtectionCache.Clear();

            // Try the main file first, then the automatic backup written by WriteConfig.
            foreach (string path in new[] { _configPath, _configPath + ".bak" })
            {
                try
                {
                    if (!File.Exists(path))
                        continue;
                    if (JournalEventHelpers.HasReparsePointInPath(path))
                    {
                        AppDiagnosticsLogger.Warn("ConfigService", $"Skipped reparse-point config file '{Path.GetFileName(path)}'.");
                        continue;
                    }

                    string json = File.ReadAllText(path);
                    var cfg = JsonSerializer.Deserialize(json, AppConfigJsonContext.Default.AppConfig);
                    if (cfg != null)
                    {
                        if (!json.Contains("HasCompletedFirstRunWizard", StringComparison.OrdinalIgnoreCase))
                            cfg.HasCompletedFirstRunWizard = true;
                        bool hadPlaintextSecret = UnprotectConfigSecrets(cfg);
                        NormalizeAndValidate(cfg);
                        if (!string.Equals(path, _configPath, StringComparison.OrdinalIgnoreCase))
                            AppDiagnosticsLogger.Warn("ConfigService", "config.json was unreadable; settings restored from config.json.bak.");
                        lock (StateSyncRoot)
                            Current = cfg;
                        if (hadPlaintextSecret)
                        {
                            try { WriteConfig(); }
                            catch (Exception migEx) { AppDiagnosticsLogger.Warn("ConfigService", $"Deferred DPAPI secret migration skipped: {migEx.Message}"); }
                        }
                        return cfg;
                    }
                }
                catch (Exception ex)
                {
                    AppDiagnosticsLogger.Warn("ConfigService", $"Failed to load '{Path.GetFileName(path)}': {ex.Message}");
                }
            }

            var fresh = new AppConfig();
            NormalizeAndValidate(fresh);
            lock (StateSyncRoot)
                Current = fresh;
            return Current;
        }
    }

    private static void NormalizeAndValidate(AppConfig cfg)
    {
        if (!cfg.EnableMcpServer)
            cfg.EnableMcpWriteTools = false;
        if (!cfg.EnableHardwareApi)
            cfg.EnableHardwareActions = false;

        if (cfg.HeaderModules is null)
        {
            cfg.HeaderModules = new List<string> { "system", "credits" };
        }
        else
        {
            cfg.HeaderModules = cfg.HeaderModules
                .Where(static id => !string.IsNullOrWhiteSpace(id))
                .Select(static id => id is "hull" or "shield" ? "hullShield" : id)
                .Where(static id => HeaderTelemetry.Ids.Contains(id, StringComparer.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }
        cfg.AlertSoundDirectories = (cfg.AlertSoundDirectories ?? new List<string>())
            .Where(static s => !string.IsNullOrWhiteSpace(s))
            .ToList();
        cfg.AlertPreferences ??= AlertDefinitions.CreateDefaultPreferences();
        cfg.DashboardCardOrder = (cfg.DashboardCardOrder ?? new List<string>())
            .Where(static s => !string.IsNullOrWhiteSpace(s))
            .ToList();
        cfg.DashboardHiddenCards = (cfg.DashboardHiddenCards ?? new List<string>())
            .Where(static s => !string.IsNullOrWhiteSpace(s))
            .ToList();
        if (cfg.DashboardWideCards is not null)
        {
            cfg.DashboardWideCards = cfg.DashboardWideCards
                .Where(static s => !string.IsNullOrWhiteSpace(s))
                .ToList();
        }
        cfg.CommsQuickReplies = (cfg.CommsQuickReplies ?? CommsQuickReplyPreset.CreateDefaults())
            .Where(static r => r is not null)
            .ToList();
        cfg.ShipRoleCovasProfiles ??= ShipCovasProfile.CreateDefaultRoleProfiles();
        cfg.ShipSpecificCovasProfiles ??= new Dictionary<string, ShipCovasProfile>(StringComparer.OrdinalIgnoreCase);
        cfg.SurfaceBookmarks = (cfg.SurfaceBookmarks ?? new List<SurfaceBookmarkItem>())
            .Where(static b => b is not null)
            .ToList();
        cfg.EngineeringWishlistBlueprints = (cfg.EngineeringWishlistBlueprints ?? new List<string>())
            .Where(static s => !string.IsNullOrWhiteSpace(s))
            .ToList();
        cfg.SystemNotes ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        cfg.MaterialWishlist ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        cfg.AiCommanderMemory = (cfg.AiCommanderMemory ?? new List<string>())
            .Where(static s => !string.IsNullOrWhiteSpace(s))
            .ToList();
        cfg.CustomRadioStations = (cfg.CustomRadioStations ?? new List<RadioStationItem>())
            .Where(static r => r is not null)
            .ToList();
        cfg.RadioFavoriteIds = (cfg.RadioFavoriteIds ?? new List<string>())
            .Where(static s => !string.IsNullOrWhiteSpace(s))
            .ToList();
        cfg.CustomMacros = (cfg.CustomMacros ?? new List<DeckMacroDefinition>())
            .Where(static m => m is not null)
            .ToList();
        cfg.AiVoiceMacros = (cfg.AiVoiceMacros ?? VoiceMacroDefinition.CreateDefaults())
            .Where(static m => m is not null)
            .ToList();
        cfg.DeckTabs = (cfg.DeckTabs ?? new List<DeckTabDefinition>())
            .Where(static t => t is not null)
            .ToList();
        cfg.EnabledPluginIds = (cfg.EnabledPluginIds ?? new List<string>())
            .Where(static s => !string.IsNullOrWhiteSpace(s))
            .ToList();
        cfg.SettingsExpandedPanels ??= new Dictionary<string, string>(StringComparer.Ordinal);

        cfg.AlertPreferences = EnsureOrdinalIgnoreCase(cfg.AlertPreferences);
        cfg.SystemNotes = EnsureOrdinalIgnoreCase(cfg.SystemNotes);
        cfg.MaterialWishlist = EnsureOrdinalIgnoreCase(cfg.MaterialWishlist);
        cfg.ShipRoleCovasProfiles = EnsureOrdinalIgnoreCase(cfg.ShipRoleCovasProfiles);
        cfg.ShipSpecificCovasProfiles = EnsureOrdinalIgnoreCase(cfg.ShipSpecificCovasProfiles);
        cfg.NightModeSetting = NightModeEvaluator.NormalizeMode(cfg.NightModeSetting);

        cfg.SpeechRate = Math.Clamp(cfg.SpeechRate, -5, 5);
        cfg.OverlayOpacity = double.IsFinite(cfg.OverlayOpacity) ? Math.Clamp(cfg.OverlayOpacity, 0.2, 1.0) : 0.84;
        cfg.OverlayFontScalePercent = Math.Clamp(cfg.OverlayFontScalePercent, 80, 200);
        cfg.PushCarrierTritiumThreshold = Math.Clamp(cfg.PushCarrierTritiumThreshold, 50, 1000);
        cfg.AnomalyHighGravityThresholdG = double.IsFinite(cfg.AnomalyHighGravityThresholdG)
            ? Math.Clamp(cfg.AnomalyHighGravityThresholdG, 1.5, 10.0)
            : 3.0;
        cfg.AnomalyEccentricityThreshold = double.IsFinite(cfg.AnomalyEccentricityThreshold)
            ? Math.Clamp(cfg.AnomalyEccentricityThreshold, 0.50, 0.99)
            : 0.85;
        if (cfg.OverlayLeft is double ol && !double.IsFinite(ol))
            cfg.OverlayLeft = null;
        if (cfg.OverlayTop is double ot && !double.IsFinite(ot))
            cfg.OverlayTop = null;
        cfg.AudioMasterVolumePercent = Math.Clamp(cfg.AudioMasterVolumePercent, 0, 100);
        cfg.AudioVoiceVolumePercent = Math.Clamp(cfg.AudioVoiceVolumePercent, 0, 100);
        cfg.AlertSoundVolumePercent = Math.Clamp(cfg.AlertSoundVolumePercent, 0, 100);
        cfg.RadioVolumePercent = Math.Clamp(cfg.RadioVolumePercent, 0, 100);
        cfg.HapticGainPercent = Math.Clamp(cfg.HapticGainPercent, 0, 100);
        cfg.HardwareUdpPort = Math.Clamp(cfg.HardwareUdpPort, 1024, 65535);
        cfg.HardwareUdpHost = string.IsNullOrWhiteSpace(cfg.HardwareUdpHost) ? "127.0.0.1" : cfg.HardwareUdpHost.Trim();
        cfg.EliteBgsInfluenceAlertThreshold = double.IsFinite(cfg.EliteBgsInfluenceAlertThreshold)
            ? Math.Clamp(cfg.EliteBgsInfluenceAlertThreshold, 0.1, 25.0)
            : 1.5;
        cfg.WingSyncMode = string.Equals(cfg.WingSyncMode?.Trim(), "host", StringComparison.OrdinalIgnoreCase)
            ? "host"
            : "client";
        string cleanRoom = (cfg.WingSyncRoomId ?? "").Trim();
        cfg.WingSyncRoomId = cleanRoom.Length > 48 ? cleanRoom[..48] : cleanRoom;
        cfg.WingSyncRelayUrl = (cfg.WingSyncRelayUrl ?? "").Trim();
        cfg.WingSyncCertFingerprint = NormalizeSha256Fingerprint(cfg.WingSyncCertFingerprint);
        cfg.RebuySafetyMultiplier = Math.Clamp(cfg.RebuySafetyMultiplier, 1, 10);
        string cleanBuildName = (cfg.TargetBuildName ?? "").Trim();
        cfg.TargetBuildName = cleanBuildName.Length > 80 ? cleanBuildName[..80] : cleanBuildName;
        string cleanBuildSpec = (cfg.TargetBuildSpec ?? "").Trim();
        cfg.TargetBuildSpec = cleanBuildSpec.Length > 32768 ? cleanBuildSpec[..32768] : cleanBuildSpec;
        cfg.ColorAccessibilityMode = ColorAccessibilityCatalog.NormalizeMode(cfg.ColorAccessibilityMode);
        cfg.HeadTrackingUdpPort = Math.Clamp(cfg.HeadTrackingUdpPort, 1024, 65535);
        cfg.HeadTrackingYawThresholdDeg = Math.Clamp(cfg.HeadTrackingYawThresholdDeg, 8, 70);
        cfg.HeadTrackingPitchThresholdDeg = Math.Clamp(cfg.HeadTrackingPitchThresholdDeg, 8, 60);
        cfg.HeadTrackingDimOpacityPercent = Math.Clamp(cfg.HeadTrackingDimOpacityPercent, 5, 80);
        cfg.AiDynamicEventCooldownSeconds = Math.Clamp(cfg.AiDynamicEventCooldownSeconds, 5, 600);
        cfg.WebServerPort = Math.Clamp(cfg.WebServerPort, 1024, 65535);
        cfg.MaxBindsBackupSnapshots = Math.Clamp(cfg.MaxBindsBackupSnapshots, 5, 100);
        cfg.CarrierUpkeepWarningWeeks = Math.Clamp(cfg.CarrierUpkeepWarningWeeks, 1, 104);
        cfg.CarrierLowStockThresholdTons = Math.Clamp(cfg.CarrierLowStockThresholdTons, 5, 5000);
        cfg.RareGoodsOptimalDistanceLy = Math.Clamp(cfg.RareGoodsOptimalDistanceLy, 80, 250);
        cfg.JournalArchiveRetainDays = Math.Clamp(cfg.JournalArchiveRetainDays, 7, 3650);
        cfg.JournalArchiveRetainMinFiles = Math.Clamp(cfg.JournalArchiveRetainMinFiles, 5, 500);
        cfg.StreamerPrivacyScope = string.Equals(cfg.StreamerPrivacyScope?.Trim(), "obs-only", StringComparison.OrdinalIgnoreCase)
            ? "obs-only"
            : "global";
        cfg.ScreenshotJpegQuality = Math.Clamp(cfg.ScreenshotJpegQuality, 50, 100);
        cfg.MiningMinPercent = Math.Clamp(cfg.MiningMinPercent, 1, 100);
        if (cfg.FuelLowThresholdPercent < 2)
            cfg.FuelLowThresholdPercent = 2;
        if (cfg.FuelCriticalThresholdPercent >= cfg.FuelLowThresholdPercent)
            cfg.FuelCriticalThresholdPercent = Math.Max(1, cfg.FuelLowThresholdPercent - 1);
        if (cfg.MissionExpiryWarningHours < 2)
            cfg.MissionExpiryWarningHours = 2;
        if (cfg.MissionExpiryCriticalHours >= cfg.MissionExpiryWarningHours)
            cfg.MissionExpiryCriticalHours = Math.Max(1, cfg.MissionExpiryWarningHours - 1);
        if (cfg.WebAccessMode is not ("local" or "open" or "code" or "vpn"))
            cfg.WebAccessMode = "local";
        if (!LanguageCatalog.TryNormalize(cfg.InterfaceLanguage, out string normLang))
            normLang = "en-GB";
        cfg.InterfaceLanguage = normLang;
        if (!IsValidHexColor(cfg.ThemeAccentHex, allowAlpha: false))
            cfg.ThemeAccentHex = "#FF7100";
        if (!IsValidHexColor(cfg.ThemeSecondaryHex, allowAlpha: false))
            cfg.ThemeSecondaryHex = "#FFB300";
    }

    private static Dictionary<string, TValue> EnsureOrdinalIgnoreCase<TValue>(Dictionary<string, TValue> source)
    {
        if (ReferenceEquals(source.Comparer, StringComparer.OrdinalIgnoreCase))
            return source;
        var normalized = new Dictionary<string, TValue>(source.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in source)
            normalized[kv.Key] = kv.Value;
        return normalized;
    }

    private static string ProtectSecret(string? value)
    {
        if (string.IsNullOrEmpty(value) || IsProtectedSecretValue(value))
            return value ?? "";
        try
        {
            return PlatformServices.SecretProtector.ProtectString(value);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("ConfigService", $"Secret protection failed for config secret: {ex.Message}");
            throw new CryptographicException("Secret protection failed for config secret.", ex);
        }
    }

    private static (string Plaintext, bool HadPlaintext) UnprotectSecret(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return ("", false);
        if (!IsProtectedSecretValue(value))
            return (value, true);
        try
        {
            if (PlatformServices.SecretProtector.TryUnprotectString(value, out string plaintext))
                return (plaintext, false);

            AppDiagnosticsLogger.Warn("ConfigService", "Secret decryption failed for a config secret (clearing unreadable secret).");
            return ("", false);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("ConfigService", $"Secret decryption failed for a config secret (clearing unreadable secret): {ex.Message}");
            return ("", false);
        }
    }

    private static bool UnprotectConfigSecrets(AppConfig cfg)
    {
        bool hadPlaintext = false;
        (cfg.EdsmApiKey, bool p1) = UnprotectSecret(cfg.EdsmApiKey);
        (cfg.InaraApiKey, bool p2) = UnprotectSecret(cfg.InaraApiKey);
        (cfg.DiscordWebhookUrl, bool p3) = UnprotectSecret(cfg.DiscordWebhookUrl);
        (cfg.AiGeminiApiKey, bool p4) = UnprotectSecret(cfg.AiGeminiApiKey);
        (cfg.AiOpenAiApiKey, bool p5) = UnprotectSecret(cfg.AiOpenAiApiKey);
        (cfg.PushNtfyToken, bool p6) = UnprotectSecret(cfg.PushNtfyToken);
        (cfg.PushTelegramBotToken, bool p7) = UnprotectSecret(cfg.PushTelegramBotToken);
        (cfg.RavenColonialApiKey, bool p8) = UnprotectSecret(cfg.RavenColonialApiKey);
        (cfg.WingSyncSecretKey, bool p9) = UnprotectSecret(cfg.WingSyncSecretKey);
        hadPlaintext = p1 || p2 || p3 || p4 || p5 || p6 || p7 || p8 || p9;
        return hadPlaintext;
    }

    internal static string NormalizeSha256Fingerprint(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        Span<char> buffer = stackalloc char[64];
        int len = 0;
        foreach (char c in raw.Trim())
        {
            if (c is ':' or '-' or ' ')
                continue;
            if (!Uri.IsHexDigit(c) || len >= 64)
                return "";
            buffer[len++] = char.ToUpperInvariant(c);
        }
        return len == 64 ? new string(buffer[..len]) : "";
    }

    private void RaiseConfigChanged()
    {
        foreach (var handler in Delegate.EnumerateInvocationList(ConfigChanged))
        {
            try
            {
                handler(Current);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("ConfigService", $"ConfigChanged subscriber failed: {ex.Message}");
            }
        }
    }

    public string SerializePortableConfigJson()
    {
        string rawJson;
        lock (StateSyncRoot)
        {
            lock (DeckLayoutService.DeckTabsSyncRoot)
            {
                rawJson = JsonSerializer.Serialize(Current, AppConfigJsonContext.Default.AppConfig);
            }
        }

        if (JsonNode.Parse(rawJson) is not JsonObject obj)
            return rawJson;

        foreach (string prop in SecretJsonProperties)
            obj[prop] = "";

        return obj.ToJsonString(IndentedJsonOptions);
    }

    public bool ApplyPortableConfigJson(string portableJson, out string message)
    {
        if (string.IsNullOrWhiteSpace(portableJson))
        {
            message = "Portable config JSON is empty.";
            return false;
        }

        try
        {
            var imported = JsonSerializer.Deserialize(portableJson, AppConfigJsonContext.Default.AppConfig);
            if (imported is null)
            {
                message = "Could not deserialize portable config JSON.";
                return false;
            }

            lock (_writeLock)
            {
                if (File.Exists(_configPath) && !JournalEventHelpers.HasReparsePointInPath(_configPath))
                {
                    string preImportBackup = Path.Combine(
                        Path.GetDirectoryName(_configPath) ?? ".",
                        "config.pre-import-backup.json");
                    if (!JournalEventHelpers.HasReparsePointInPath(preImportBackup))
                    {
                        string tmpBackup = $"{preImportBackup}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                        try
                        {
                            using (var src = new FileStream(_configPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                            using (var dst = new FileStream(tmpBackup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            {
                                src.CopyTo(dst);
                                dst.Flush(flushToDisk: true);
                            }
                            File.Move(tmpBackup, preImportBackup, overwrite: true);
                        }
                        catch { }
                        finally
                        {
                            try { if (File.Exists(tmpBackup)) File.Delete(tmpBackup); } catch { }
                        }
                    }
                }

                AppConfig prev;
                lock (StateSyncRoot)
                {
                    prev = Current;
                    imported.EdsmApiKey = prev.EdsmApiKey;
                    imported.InaraApiKey = prev.InaraApiKey;
                    imported.DiscordWebhookUrl = prev.DiscordWebhookUrl;
                    imported.AiGeminiApiKey = prev.AiGeminiApiKey;
                    imported.AiOpenAiApiKey = prev.AiOpenAiApiKey;
                    imported.PushNtfyToken = prev.PushNtfyToken;
                    imported.PushTelegramBotToken = prev.PushTelegramBotToken;
                    imported.RavenColonialApiKey = prev.RavenColonialApiKey;
                    imported.WingSyncSecretKey = prev.WingSyncSecretKey;
                    NormalizeAndValidate(imported);
                    Current = imported;
                }
                try
                {
                    WriteConfig();
                }
                catch
                {
                    lock (StateSyncRoot)
                        Current = prev;
                    throw;
                }
            }

            ApplyThemeToApplication();
            RaiseConfigChanged();
            message = "Portable configuration imported cleanly.";
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or CryptographicException)
        {
            message = $"Invalid portable config: {AppDiagnosticsLogger.SanitizeText(ex.Message)}";
            return false;
        }
    }

    public void Save()
    {
        try
        {
            WriteConfig();
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("ConfigService", $"Failed to save config.json: {ex.Message}");
            return;
        }
        ApplyThemeToApplication();
        RaiseConfigChanged();
    }

    public void SetInterfaceLanguage(string language)
    {
        if (!LanguageCatalog.TryNormalize(language, out string normalized))
            throw new ArgumentException($"Unsupported language: {language}", nameof(language));

        lock (_writeLock)
        {
            string previous;
            lock (StateSyncRoot)
            {
                previous = Current.InterfaceLanguage;
                Current.InterfaceLanguage = normalized;
            }
            try
            {
                WriteConfig();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
            {
                lock (StateSyncRoot)
                    Current.InterfaceLanguage = previous;
                throw;
            }
        }

        RaiseConfigChanged();
    }

    public void SetHeaderModules(IEnumerable<string> modules)
    {
        var selected = modules
            .Select(id => id is "hull" or "shield" ? "hullShield" : id)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (selected.Any(id => !HeaderTelemetry.Ids.Contains(id, StringComparer.Ordinal)))
            throw new ArgumentException("Invalid header module.");

        lock (_writeLock)
        {
            List<string> previous;
            lock (StateSyncRoot)
            {
                previous = Current.HeaderModules;
                Current.HeaderModules = selected;
            }
            try
            {
                WriteConfig();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
            {
                lock (StateSyncRoot)
                    Current.HeaderModules = previous;
                throw;
            }
        }
        RaiseConfigChanged();
    }

    public void SetSpeechRate(int rate)
    {
        if (rate is < -5 or > 5)
            throw new ArgumentOutOfRangeException(nameof(rate));

        lock (_writeLock)
        {
            int previous;
            lock (StateSyncRoot)
            {
                previous = Current.SpeechRate;
                Current.SpeechRate = rate;
            }
            try
            {
                WriteConfig();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
            {
                lock (StateSyncRoot)
                    Current.SpeechRate = previous;
                throw;
            }
        }
        RaiseConfigChanged();
    }

    public void SetGamePaths(string journalFolder, string bindingsFolder, string selectedBindsFile)
    {
        lock (_writeLock)
        {
            (string JournalFolderPath, string BindingsFolderPath, string SelectedBindsFile) previous;
            lock (StateSyncRoot)
            {
                previous = (Current.JournalFolderPath, Current.BindingsFolderPath, Current.SelectedBindsFile);
                Current.JournalFolderPath = journalFolder;
                Current.BindingsFolderPath = bindingsFolder;
                Current.SelectedBindsFile = selectedBindsFile;
            }
            try
            {
                WriteConfig();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
            {
                lock (StateSyncRoot)
                    (Current.JournalFolderPath, Current.BindingsFolderPath, Current.SelectedBindsFile) = previous;
                throw;
            }
        }
        RaiseConfigChanged();
    }

    public void SetWebSettings(int port, string mode, string vpnInterfaceId)
    {
        if (port is < 1024 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));
        if (mode is not ("local" or "open" or "code" or "vpn"))
            throw new ArgumentException("Invalid web access mode.", nameof(mode));
        if (mode == "vpn" && string.IsNullOrWhiteSpace(vpnInterfaceId))
            throw new ArgumentException("A VPN interface is required.", nameof(vpnInterfaceId));

        lock (_writeLock)
        {
            (int WebServerPort, string WebAccessMode, string WebVpnInterfaceId) previous;
            lock (StateSyncRoot)
            {
                previous = (Current.WebServerPort, Current.WebAccessMode, Current.WebVpnInterfaceId);
                Current.WebServerPort = port;
                Current.WebAccessMode = mode;
                Current.WebVpnInterfaceId = vpnInterfaceId;
            }
            try
            {
                WriteConfig();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
            {
                lock (StateSyncRoot)
                    (Current.WebServerPort, Current.WebAccessMode, Current.WebVpnInterfaceId) = previous;
                throw;
            }
        }
        RaiseConfigChanged();
    }

    public void SetWebServerEnabled(bool enabled)
    {
        lock (_writeLock)
        {
            bool previous;
            lock (StateSyncRoot)
            {
                previous = Current.AutoStartWebServer;
                Current.AutoStartWebServer = enabled;
            }
            try
            {
                WriteConfig();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
            {
                lock (StateSyncRoot)
                    Current.AutoStartWebServer = previous;
                throw;
            }
        }
        RaiseConfigChanged();
    }

    public void SetAlertSoundDirectories(IEnumerable<string> directories)
    {
        var selected = directories.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        lock (_writeLock)
        {
            List<string> previous;
            lock (StateSyncRoot)
            {
                previous = Current.AlertSoundDirectories;
                Current.AlertSoundDirectories = selected;
            }
            try
            {
                WriteConfig();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
            {
                lock (StateSyncRoot)
                    Current.AlertSoundDirectories = previous;
                throw;
            }
        }
        RaiseConfigChanged();
    }

    public void SaveChecked()
    {
        WriteConfig();
        ApplyThemeToApplication();
        RaiseConfigChanged();
    }

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly Lock _writeLock = new();

    /// <summary>
    /// Serializes the configuration (encrypting API keys/webhooks at rest via Windows DPAPI)
    /// and writes it atomically (temp file + replace) so a crash or concurrent save can never
    /// leave a truncated config.json. The previous version is kept as config.json.bak.
    /// </summary>
    private void WriteConfig()
    {
        lock (_writeLock)
        {
            string rawJson;
            lock (StateSyncRoot)
            {
                if (!Current.EnableMcpServer)
                    Current.EnableMcpWriteTools = false;
                if (!Current.EnableHardwareApi)
                    Current.EnableHardwareActions = false;
                lock (DeckLayoutService.DeckTabsSyncRoot)
                {
                    rawJson = JsonSerializer.Serialize(Current, AppConfigJsonContext.Default.AppConfig);
                }
            }

            string jsonToWrite = ProtectSerializedSecrets(rawJson);
            string? parentDir = Path.GetDirectoryName(_configPath);
            if (!string.IsNullOrWhiteSpace(parentDir))
            {
                if (JournalEventHelpers.HasReparsePointInPath(parentDir))
                    throw new IOException($"Refusing to write config inside reparse-point directory '{parentDir}'.");
                Directory.CreateDirectory(parentDir);
            }
            if (JournalEventHelpers.HasReparsePointInPath(_configPath) ||
                JournalEventHelpers.HasReparsePointInPath(_configPath + ".bak"))
            {
                throw new IOException($"Refusing to overwrite reparse-point config file '{_configPath}'.");
            }

            string tempPath = $"{_configPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, FileOptions.WriteThrough))
                using (var sw = new StreamWriter(fs, Utf8NoBom))
                {
                    sw.Write(jsonToWrite);
                    sw.Flush();
                    fs.Flush(flushToDisk: true);
                }
                if (File.Exists(_configPath))
                    File.Replace(tempPath, _configPath, _configPath + ".bak", ignoreMetadataErrors: true);
                else
                    File.Move(tempPath, _configPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }
    }

    private string ProtectSerializedSecrets(string rawJson)
    {
        try
        {
            if (JsonNode.Parse(rawJson) is not JsonObject obj)
                throw new CryptographicException("Serialized config root is not a JSON object.");

            var activeProtector = PlatformServices.SecretProtector;
            if (!ReferenceEquals(_secretProtectionCacheProtector, activeProtector))
            {
                _secretProtectionCache.Clear();
                _secretProtectionCacheProtector = activeProtector;
            }

            bool modified = false;
            foreach (string prop in SecretJsonProperties)
            {
                if (obj[prop] is JsonValue val && val.TryGetValue<string>(out string? secret) &&
                    !string.IsNullOrEmpty(secret))
                {
                    if (!IsProtectedSecretValue(secret))
                    {
                        if (_secretProtectionCache.TryGetValue(prop, out var cached) &&
                            string.Equals(cached.Plaintext, secret, StringComparison.Ordinal))
                        {
                            obj[prop] = cached.Cipher;
                        }
                        else
                        {
                            string cipher = ProtectSecret(secret);
                            _secretProtectionCache[prop] = (secret, cipher);
                            obj[prop] = cipher;
                        }
                        modified = true;
                    }
                }
                else
                {
                    _secretProtectionCache.Remove(prop);
                }
            }

            return modified
                ? obj.ToJsonString(IndentedJsonOptions)
                : rawJson;
        }
        catch (CryptographicException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("ConfigService", $"Failed to post-process secrets before disk write: {ex.Message}");
            throw new CryptographicException("Failed to protect config secrets before disk write.", ex);
        }
    }

    /// <summary>
    /// Resolves the active full color palette combining the configured accessibility mode
    /// with custom accent/secondary colors when in standard mode.
    /// </summary>
    public HudColorPalette ResolveActiveColorPalette()
    {
        lock (StateSyncRoot)
        {
            var cfg = Current;
            if (NightModeEvaluator.IsActive(cfg))
                return NightModeEvaluator.RedShiftPalette;
            return ColorAccessibilityCatalog.Resolve(cfg.ColorAccessibilityMode, cfg.ThemeAccentHex, cfg.ThemeSecondaryHex);
        }
    }

    public void ApplyThemeToApplication()
    {
        var applier = ThemeApplier;
        if (applier is null)
            return;

        var palette = ResolveActiveColorPalette();
        lock (_themeApplyLock)
        {
            if (ReferenceEquals(_lastAppliedThemeApplier, applier) &&
                string.Equals(_lastAppliedAccentHex, palette.AccentHex, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(_lastAppliedSecondaryHex, palette.SecondaryHex, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(_lastAppliedAccessibilityMode, palette.Mode, StringComparison.Ordinal))
            {
                return;
            }
        }

        try
        {
            applier.ApplyPalette(palette);
        }
        catch (Exception ex) when (!AppDiagnosticsLogger.IsCorruptedStateException(ex))
        {
            AppDiagnosticsLogger.Warn("ConfigService", $"Theme applier failed: {ex.Message}");
            return;
        }

        lock (_themeApplyLock)
        {
            _lastAppliedThemeApplier = applier;
            _lastAppliedAccentHex = palette.AccentHex;
            _lastAppliedSecondaryHex = palette.SecondaryHex;
            _lastAppliedAccessibilityMode = palette.Mode;
        }
    }

    /// <summary>
    /// Persists which accordion panel is currently expanded for a given Settings sub-section.
    /// Pass <see langword="null"/> or empty to record that all panels in that sub-section are collapsed.
    /// </summary>
    public void SetSettingsExpandedPanel(string sectionName, string? expandedName)
    {
        if (string.IsNullOrWhiteSpace(sectionName))
            return;

        lock (_writeLock)
        {
            string? previous;
            string? normalized = string.IsNullOrWhiteSpace(expandedName) ? null : expandedName;
            lock (StateSyncRoot)
            {
                Current.SettingsExpandedPanels ??= new Dictionary<string, string>(StringComparer.Ordinal);
                previous = Current.SettingsExpandedPanels.TryGetValue(sectionName, out var existing) ? existing : null;
                if (string.Equals(previous, normalized, StringComparison.Ordinal))
                    return;

                if (normalized is null)
                    Current.SettingsExpandedPanels.Remove(sectionName);
                else
                    Current.SettingsExpandedPanels[sectionName] = normalized;
            }

            try
            {
                WriteConfig();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
            {
                lock (StateSyncRoot)
                {
                    if (previous is null)
                        Current.SettingsExpandedPanels.Remove(sectionName);
                    else
                        Current.SettingsExpandedPanels[sectionName] = previous;
                }
                AppDiagnosticsLogger.Warn("ConfigService", $"Failed to persist expanded Settings panel: {ex.Message}");
            }
        }
    }
}

