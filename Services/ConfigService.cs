// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/ConfigService.cs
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
using System.Windows;
using System.Windows.Media;
using HUDnopy.Models;
using HUDnopy.Localization;

namespace HUDnopy.Services;

/// <summary>
/// Thread-safe loader, validator, and saver for persistent application settings.
/// </summary>
public class ConfigService
{
    private const string DpapiPrefix = "dpapi:";
    private static readonly string[] SecretJsonProperties =
    [
        nameof(AppConfig.EdsmApiKey),
        nameof(AppConfig.InaraApiKey),
        nameof(AppConfig.DiscordWebhookUrl),
        nameof(AppConfig.AiGeminiApiKey),
        nameof(AppConfig.AiOpenAiApiKey)
    ];

    /// <summary>
    /// Shared lock guarding in-place mutations and serialization of AppConfig collections.
    /// Lock ordering: _writeLock -> StateSyncRoot -> DeckLayoutService.DeckTabsSyncRoot.
    /// </summary>
    public static readonly object StateSyncRoot = new();

    private readonly string _configPath;
    public AppConfig Current { get; private set; }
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
            string probe = Path.Combine(directory, $".hudnopy-write-{Environment.ProcessId}-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string ResolveConfigPath()
    {
        string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        if (IsDirectoryWritable(baseDir))
            return Path.Combine(baseDir, "config.json");

        string localDir = HttpClientHeaderDefaults.GetLocalDataPath();
        Directory.CreateDirectory(localDir);
        return Path.Combine(localDir, "config.json");
    }

    public ConfigService() : this(ResolveConfigPath())
    {
    }

    internal ConfigService(string configPath)
    {
        _configPath = configPath;
        Current = Load();
    }

    public AppConfig Load()
    {
        lock (_writeLock)
        {
            // Try the main file first, then the automatic backup written by WriteConfig.
            foreach (string path in new[] { _configPath, _configPath + ".bak" })
            {
                try
                {
                    if (!File.Exists(path))
                        continue;

                    string json = File.ReadAllText(path);
                    var cfg = JsonSerializer.Deserialize(json, AppConfigJsonContext.Default.AppConfig);
                    if (cfg != null)
                    {
                        if (!json.Contains("HasCompletedFirstRunWizard", StringComparison.OrdinalIgnoreCase))
                            cfg.HasCompletedFirstRunWizard = true;
                        UnprotectConfigSecrets(cfg);
                        NormalizeAndValidate(cfg);
                        if (!string.Equals(path, _configPath, StringComparison.OrdinalIgnoreCase))
                            AppDiagnosticsLogger.Warn("ConfigService", "config.json was unreadable; settings restored from config.json.bak.");
                        Current = cfg;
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
            Current = fresh;
            return Current;
        }
    }

    private static void NormalizeAndValidate(AppConfig cfg)
    {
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
        cfg.AlertSoundDirectories ??= new List<string>();
        cfg.AlertPreferences ??= AlertDefinitions.CreateDefaultPreferences();
        cfg.SurfaceBookmarks ??= new List<SurfaceBookmarkItem>();
        cfg.EngineeringWishlistBlueprints ??= new List<string>();
        cfg.SystemNotes ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        cfg.MaterialWishlist ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        cfg.AiCommanderMemory ??= new List<string>();
        cfg.CustomRadioStations ??= new List<RadioStationItem>();
        cfg.RadioFavoriteIds ??= new List<string>();
        cfg.CustomMacros ??= new List<DeckMacroDefinition>();
        cfg.AiVoiceMacros ??= VoiceMacroDefinition.CreateDefaults();
        cfg.DeckTabs ??= new List<DeckTabDefinition>();
        cfg.SettingsExpandedPanels ??= new Dictionary<string, string>(StringComparer.Ordinal);

        cfg.AlertPreferences = EnsureOrdinalIgnoreCase(cfg.AlertPreferences);
        cfg.SystemNotes = EnsureOrdinalIgnoreCase(cfg.SystemNotes);
        cfg.MaterialWishlist = EnsureOrdinalIgnoreCase(cfg.MaterialWishlist);

        cfg.SpeechRate = Math.Clamp(cfg.SpeechRate, -5, 5);
        cfg.OverlayOpacity = double.IsFinite(cfg.OverlayOpacity) ? Math.Clamp(cfg.OverlayOpacity, 0.2, 1.0) : 0.84;
        cfg.AudioMasterVolumePercent = Math.Clamp(cfg.AudioMasterVolumePercent, 0, 100);
        cfg.AudioVoiceVolumePercent = Math.Clamp(cfg.AudioVoiceVolumePercent, 0, 100);
        cfg.AlertSoundVolumePercent = Math.Clamp(cfg.AlertSoundVolumePercent, 0, 100);
        cfg.RadioVolumePercent = Math.Clamp(cfg.RadioVolumePercent, 0, 100);
        cfg.AiDynamicEventCooldownSeconds = Math.Clamp(cfg.AiDynamicEventCooldownSeconds, 5, 600);
        if (cfg.WebServerPort is < 1024 or > 65535)
            cfg.WebServerPort = 5050;
        if (cfg.WebAccessMode is not ("local" or "open" or "code" or "vpn"))
            cfg.WebAccessMode = "local";
        if (!LanguageCatalog.TryNormalize(cfg.InterfaceLanguage, out string normLang))
            normLang = "en-GB";
        cfg.InterfaceLanguage = normLang;
        if (!IsValidHexColor(cfg.ThemeAccentHex))
            cfg.ThemeAccentHex = "#FF7100";
        if (!IsValidHexColor(cfg.ThemeSecondaryHex))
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
        if (string.IsNullOrEmpty(value) || value.StartsWith(DpapiPrefix, StringComparison.Ordinal))
            return value ?? "";
        try
        {
            byte[] plain = Encoding.UTF8.GetBytes(value);
            try
            {
                byte[] encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
                return DpapiPrefix + Convert.ToBase64String(encrypted);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("ConfigService", $"DPAPI protection failed for config secret: {ex.Message}");
            throw new CryptographicException("DPAPI protection failed for config secret.", ex);
        }
    }

    private static string UnprotectSecret(string? value)
    {
        if (string.IsNullOrEmpty(value) || !value.StartsWith(DpapiPrefix, StringComparison.Ordinal))
            return value ?? "";
        try
        {
            byte[] encrypted = Convert.FromBase64String(value[DpapiPrefix.Length..]);
            byte[] plain = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            try
            {
                return Encoding.UTF8.GetString(plain);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("ConfigService", $"DPAPI decryption failed for a config secret (clearing unreadable secret): {ex.Message}");
            return "";
        }
    }

    private static void UnprotectConfigSecrets(AppConfig cfg)
    {
        cfg.EdsmApiKey = UnprotectSecret(cfg.EdsmApiKey);
        cfg.InaraApiKey = UnprotectSecret(cfg.InaraApiKey);
        cfg.DiscordWebhookUrl = UnprotectSecret(cfg.DiscordWebhookUrl);
        cfg.AiGeminiApiKey = UnprotectSecret(cfg.AiGeminiApiKey);
        cfg.AiOpenAiApiKey = UnprotectSecret(cfg.AiOpenAiApiKey);
    }

    private void RaiseConfigChanged()
    {
        var handlers = ConfigChanged;
        if (handlers is null)
            return;

        foreach (Delegate d in handlers.GetInvocationList())
        {
            try
            {
                ((Action<AppConfig>)d)(Current);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("ConfigService", $"ConfigChanged subscriber failed: {ex.Message}");
            }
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
            throw new ArgumentException($"Idioma no compatible: {language}", nameof(language));

        lock (_writeLock)
        {
            string previous = Current.InterfaceLanguage;
            Current.InterfaceLanguage = normalized;
            try
            {
                WriteConfig();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
            {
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
            var previous = Current.HeaderModules;
            Current.HeaderModules = selected;
            try
            {
                WriteConfig();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
            {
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
            int previous = Current.SpeechRate;
            Current.SpeechRate = rate;
            try
            {
                WriteConfig();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
            {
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
            var previous = (Current.JournalFolderPath, Current.BindingsFolderPath, Current.SelectedBindsFile);
            Current.JournalFolderPath = journalFolder;
            Current.BindingsFolderPath = bindingsFolder;
            Current.SelectedBindsFile = selectedBindsFile;
            try
            {
                WriteConfig();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
            {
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
            var previous = (Current.WebServerPort, Current.WebAccessMode, Current.WebVpnInterfaceId);
            Current.WebServerPort = port;
            Current.WebAccessMode = mode;
            Current.WebVpnInterfaceId = vpnInterfaceId;
            try
            {
                WriteConfig();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
            {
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
            bool previous = Current.AutoStartWebServer;
            Current.AutoStartWebServer = enabled;
            try
            {
                WriteConfig();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
            {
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
            var previous = Current.AlertSoundDirectories;
            Current.AlertSoundDirectories = selected;
            try
            {
                WriteConfig();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
            {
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

    private readonly object _writeLock = new();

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
                lock (DeckLayoutService.DeckTabsSyncRoot)
                {
                    rawJson = JsonSerializer.Serialize(Current, AppConfigJsonContext.Default.AppConfig);
                }
            }

            string jsonToWrite = ProtectSerializedSecrets(rawJson);
            string tempPath = _configPath + ".tmp";
            File.WriteAllText(tempPath, jsonToWrite);
            if (File.Exists(_configPath))
                File.Replace(tempPath, _configPath, _configPath + ".bak", ignoreMetadataErrors: true);
            else
                File.Move(tempPath, _configPath);
        }
    }

    private static string ProtectSerializedSecrets(string rawJson)
    {
        try
        {
            if (JsonNode.Parse(rawJson) is not JsonObject obj)
                throw new CryptographicException("Serialized config root is not a JSON object.");

            bool modified = false;
            foreach (string prop in SecretJsonProperties)
            {
                if (obj[prop] is JsonValue val && val.TryGetValue<string>(out string? secret) &&
                    !string.IsNullOrEmpty(secret) && !secret.StartsWith(DpapiPrefix, StringComparison.Ordinal))
                {
                    obj[prop] = ProtectSecret(secret);
                    modified = true;
                }
            }

            return modified
                ? obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true })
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

    private static SolidColorBrush CreateFrozenBrush(System.Windows.Media.Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public void ApplyThemeToApplication()
    {
        var app = System.Windows.Application.Current;
        if (app == null) return;

        // Never block a background caller (web endpoints, timers) on the UI thread: marshal asynchronously.
        if (app.Dispatcher.CheckAccess())
            ApplyThemeCore();
        else
            app.Dispatcher.BeginInvoke(ApplyThemeCore);
    }

    private void ApplyThemeCore()
    {
        {
            try
            {
                var accentColor = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(Current.ThemeAccentHex);
                var secondaryColor = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(Current.ThemeSecondaryHex);

                var dimColor = System.Windows.Media.Color.FromArgb(45, accentColor.R, accentColor.G, accentColor.B);
                var borderColor = System.Windows.Media.Color.FromArgb(140, accentColor.R, accentColor.G, accentColor.B);
                var glowColor = System.Windows.Media.Color.FromArgb(90, accentColor.R, accentColor.G, accentColor.B);

                if (System.Windows.Application.Current is not { Resources: { } res })
                    return;
                res["HudAccentColor"] = accentColor;
                res["HudAccentBrush"] = CreateFrozenBrush(accentColor);
                res["HudSecondaryBrush"] = CreateFrozenBrush(secondaryColor);
                res["HudAccentDimBrush"] = CreateFrozenBrush(dimColor);
                res["HudBorderBrush"] = CreateFrozenBrush(borderColor);
                res["HudGlowBrush"] = CreateFrozenBrush(glowColor);
            }
            catch (Exception ex)
            {
                // Invalid color, keep the current one
                AppDiagnosticsLogger.Warn("ConfigService", $"Invalid HUD theme color HEX: {ex.Message}");
            }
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

