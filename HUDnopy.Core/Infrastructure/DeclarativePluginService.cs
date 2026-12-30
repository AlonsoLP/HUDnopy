// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Infrastructure/DeclarativePluginService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Opt-in zero-code declarative plugin engine (.plugin.json) supporting
//              Journal rules, voice commands, Web/Desktop cards, and SSRF-guarded webhooks.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

public sealed class PluginEventRule
{
    public string EventType { get; set; } = "";
    public string FieldName { get; set; } = "";
    public string FieldEquals { get; set; } = "";
    public string FieldContains { get; set; } = "";
    public string AlertTitle { get; set; } = "";
    public string AlertMessage { get; set; } = "";
    public string WebhookUrl { get; set; } = "";
}

public sealed class PluginVoiceCommand
{
    public string TriggerPhrase { get; set; } = "";
    public string Steps { get; set; } = "";
    public string SpokenConfirmation { get; set; } = "";
}

public sealed class PluginWidgetDefinition
{
    public string Title { get; set; } = "";
    public string Template { get; set; } = "";
}

public sealed class DeclarativePluginManifest
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "1.0.0";
    public string Author { get; set; } = "";
    public string Description { get; set; } = "";
    public List<PluginEventRule> EventRules { get; set; } = new();
    public List<PluginVoiceCommand> VoiceCommands { get; set; } = new();
    public List<PluginWidgetDefinition> Widgets { get; set; } = new();
}

public sealed record PluginSummaryItem(
    string Id,
    string Name,
    string Version,
    string Author,
    bool Enabled,
    string SummaryDisplay)
{
    public string StatusDisplay => Enabled ? "ON" : "OFF";
}

public sealed record RenderedPluginWidget(
    string PluginId,
    string PluginName,
    string Title,
    string Body);

/// <summary>
/// Loads and executes safe declarative <c>*.plugin.json</c> extensions (strictly opt-in,
/// zero arbitrary DLL/Lua code execution, bounded templates, and SSRF-checked HTTPS webhooks).
/// </summary>
public sealed partial class DeclarativePluginService : IDisposable
{
    public const int MaxPluginFiles = 50;
    public const long MaxPluginFileBytes = 256 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    [GeneratedRegex(@"^[a-zA-Z0-9._-]{2,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex PluginIdRegex();

    [GeneratedRegex(@"\{Event:([A-Za-z0-9_]+)\}", RegexOptions.CultureInvariant)]
    private static partial Regex EventFieldTokenRegex();

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly string _pluginsDir;
    private readonly HttpClient _webhookClient;
    private readonly Lock _syncLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Dictionary<string, DateTimeOffset> _webhookCooldowns = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> EmptyIdSet = new(StringComparer.OrdinalIgnoreCase);

    private List<DeclarativePluginManifest> _manifests = new();
    private int _loadedManifestCount;
    private string _lastEventName = "---";
    private int _disposed;

    public StreamerPrivacyService? StreamerPrivacy { get; set; }

    public event Action? PluginsChanged;
    public event Action<string, string>? PluginAlertRaised;

    public DeclarativePluginService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents,
        string? pluginsDir = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));
        _pluginsDir = string.IsNullOrWhiteSpace(pluginsDir)
            ? HttpClientHeaderDefaults.GetRoamingDataPath("Plugins")
            : pluginsDir;
        _webhookClient = HttpClientHeaderDefaults.TestHttpHandlerFactory is null
            ? HttpClientHeaderDefaults.CreatePublicOnlyHttpClient(TimeSpan.FromSeconds(8), allowAutoRedirect: false)
            : HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(8), handler: null, allowAutoRedirect: false);

        ReloadPlugins();
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
    }

    public string PluginsDirectory => _pluginsDir;

    public void ReloadPlugins()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var loaded = new List<DeclarativePluginManifest>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (Directory.Exists(_pluginsDir) &&
            !JournalEventHelpers.HasReparsePointInPath(_pluginsDir))
        {
            foreach (string file in Directory.GetFiles(_pluginsDir, "*.plugin.json")
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .Take(MaxPluginFiles))
            {
                try
                {
                    var fi = new FileInfo(file);
                    if ((fi.Attributes & FileAttributes.ReparsePoint) != 0 || fi.Length > MaxPluginFileBytes)
                        continue;

                    string json = File.ReadAllText(file, Encoding.UTF8);
                    var manifest = JsonSerializer.Deserialize<DeclarativePluginManifest>(json, JsonOptions);
                    if (manifest is null || string.IsNullOrWhiteSpace(manifest.Id))
                        continue;
                    string cleanId = manifest.Id.Trim();
                    if (!PluginIdRegex().IsMatch(cleanId) || !seenIds.Add(cleanId))
                        continue;

                    manifest.Id = cleanId;
                    manifest.Name = string.IsNullOrWhiteSpace(manifest.Name) ? cleanId : manifest.Name.Trim();
                    manifest.Version = string.IsNullOrWhiteSpace(manifest.Version) ? "1.0.0" : manifest.Version.Trim();
                    manifest.EventRules = (manifest.EventRules ?? new()).Where(static r => r is not null).ToList();
                    manifest.VoiceCommands = (manifest.VoiceCommands ?? new()).Where(static vc => vc is not null).ToList();
                    manifest.Widgets = (manifest.Widgets ?? new()).Where(static w => w is not null).ToList();
                    loaded.Add(manifest);
                }
                catch (Exception ex)
                {
                    AppDiagnosticsLogger.Warn("Plugins", $"Failed loading '{Path.GetFileName(file)}': {ex.Message}");
                }
            }
        }

        lock (_syncLock)
            _manifests = loaded;
        Volatile.Write(ref _loadedManifestCount, loaded.Count);

        RaisePluginsChanged();
    }

    public IReadOnlyList<PluginSummaryItem> GetPluginSummaries()
    {
        HashSet<string> enabledIds = GetEnabledIdSet();
        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;
        string summaryFmt = SettingsTranslations.ForLanguage(lang)["pluginSummaryCountsFmt"];
        lock (_syncLock)
        {
            return _manifests
                .Select(m => new PluginSummaryItem(
                    m.Id,
                    m.Name,
                    m.Version,
                    m.Author,
                    enabledIds.Contains(m.Id),
                    string.Format(CultureInfo.InvariantCulture, summaryFmt, m.EventRules.Count, m.VoiceCommands.Count, m.Widgets.Count)))
                .ToArray();
        }
    }

    public bool SetPluginEnabled(string? pluginId, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            return false;
        string cleanId = pluginId.Trim();

        lock (_syncLock)
        {
            if (!_manifests.Any(m => string.Equals(m.Id, cleanId, StringComparison.OrdinalIgnoreCase)))
                return false;
        }

        bool changed = false;
        lock (ConfigService.StateSyncRoot)
        {
            var list = _configService.Current.EnabledPluginIds ??= new List<string>();
            if (enabled)
            {
                if (!list.Any(id => string.Equals(id, cleanId, StringComparison.OrdinalIgnoreCase)))
                {
                    list.Add(cleanId);
                    changed = true;
                }
            }
            else
            {
                changed = list.RemoveAll(id => string.Equals(id, cleanId, StringComparison.OrdinalIgnoreCase)) > 0;
            }
        }

        if (changed)
            _configService.Save();

        RaisePluginsChanged();
        return true;
    }

    public IReadOnlyList<VoiceMacroDefinition> GetEnabledVoiceMacros()
    {
        if (Volatile.Read(ref _loadedManifestCount) == 0)
            return Array.Empty<VoiceMacroDefinition>();

        HashSet<string> enabledIds = GetEnabledIdSet();
        if (enabledIds.Count == 0)
            return Array.Empty<VoiceMacroDefinition>();

        lock (_syncLock)
        {
            var macros = new List<VoiceMacroDefinition>();
            foreach (var m in _manifests)
            {
                if (!enabledIds.Contains(m.Id))
                    continue;
                foreach (var vc in m.VoiceCommands)
                {
                    if (string.IsNullOrWhiteSpace(vc.TriggerPhrase) || string.IsNullOrWhiteSpace(vc.Steps))
                        continue;
                    macros.Add(new VoiceMacroDefinition
                    {
                        TriggerPhrase = vc.TriggerPhrase,
                        Steps = vc.Steps,
                        SpokenConfirmation = vc.SpokenConfirmation ?? ""
                    });
                }
            }
            return macros;
        }
    }

    public IReadOnlyList<RenderedPluginWidget> GetRenderedWidgets(ShipState state)
    {
        if (Volatile.Read(ref _loadedManifestCount) == 0)
            return Array.Empty<RenderedPluginWidget>();

        HashSet<string> enabledIds = GetEnabledIdSet();
        if (enabledIds.Count == 0)
            return Array.Empty<RenderedPluginWidget>();

        string lastEvt;
        List<DeclarativePluginManifest> snapshot;
        lock (_syncLock)
        {
            lastEvt = _lastEventName;
            snapshot = _manifests.Where(m => enabledIds.Contains(m.Id)).ToList();
        }

        var widgets = new List<RenderedPluginWidget>();
        foreach (var m in snapshot)
        {
            foreach (var w in m.Widgets)
            {
                if (string.IsNullOrWhiteSpace(w.Template))
                    continue;
                widgets.Add(new RenderedPluginWidget(
                    m.Id,
                    m.Name,
                    string.IsNullOrWhiteSpace(w.Title) ? m.Name : RenderTemplate(w.Title, state, lastEvt, null),
                    RenderTemplate(w.Template, state, lastEvt, null)));
            }
        }
        return widgets;
    }

    public string CreateSamplePlugin()
    {
        string path = Path.Combine(_pluginsDir, "fuel-emergency-helper.plugin.json");
        if (JournalEventHelpers.HasReparsePointInPath(_pluginsDir) ||
            JournalEventHelpers.HasReparsePointInPath(path))
        {
            throw new IOException("Refusing to write sample plugin through a symbolic link or reparse point.");
        }
        Directory.CreateDirectory(_pluginsDir);
        var sample = new DeclarativePluginManifest
        {
            Id = "fuel-emergency-helper",
            Name = "Low-Fuel Emergency Helper (Sample)",
            Version = "1.0.0",
            Author = "HUDnopy Community",
            Description = "Alerts and exposes a Fuel Rat readiness card on emergency or low-fuel events.",
            EventRules =
            [
                new PluginEventRule
                {
                    EventType = "Shutdown",
                    AlertTitle = "Emergency Helper",
                    AlertMessage = "Session ended at {CurrentSystem} (fuel {FuelPercent})."
                }
            ],
            VoiceCommands =
            [
                new PluginVoiceCommand
                {
                    TriggerPhrase = "emergency status, estado emergencia",
                    Steps = "ResetPowerDistribution, IncreaseSystemsPower*2",
                    SpokenConfirmation = "Systems reinforced. Ready to copy system {CurrentSystem}."
                }
            ],
            Widgets =
            [
                new PluginWidgetDefinition
                {
                    Title = "CMDR Distress Readiness",
                    Template = "System: {CurrentSystem} · Fuel: {FuelPercent} · Hull: {HullPercent}"
                }
            ]
        };

        string json = JsonSerializer.Serialize(sample, JsonOptions);
        JournalEventHelpers.AtomicWriteUtf8File(path, json);
        ReloadPlugins();
        return path;
    }

    public static bool IsSafeExternalWebhookUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return false;
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        string host = uri.DnsSafeHost.Trim('[', ']').TrimEnd('.');
        if (string.IsNullOrWhiteSpace(host) ||
            host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IPAddress.TryParse(host, out var ip))
            return IsPublicRoutableIp(ip);

        return true;
    }

    internal static bool IsPublicRoutableIp(IPAddress ip) =>
        ip is not null && !HttpClientHeaderDefaults.IsForbiddenIpAddress(ip);

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            gameEvent.IsHistorical ||
            gameEvent.IsReplay ||
            _fileWatcher.IsReplayMode)
        {
            return;
        }

        if (Volatile.Read(ref _loadedManifestCount) == 0)
        {
            lock (_syncLock)
                _lastEventName = gameEvent.EventType;
            return;
        }

        HashSet<string> enabledIds = GetEnabledIdSet();
        List<DeclarativePluginManifest> active;
        lock (_syncLock)
        {
            _lastEventName = gameEvent.EventType;
            if (enabledIds.Count == 0)
                return;
            active = _manifests.Where(m => enabledIds.Contains(m.Id)).ToList();
        }
        if (active.Count == 0)
            return;

        var state = _fileWatcher.State;
        bool allowWebhooks;
        lock (ConfigService.StateSyncRoot)
            allowWebhooks = _configService.Current.AllowPluginWebhooks;

        foreach (var manifest in active)
        {
            for (int idx = 0; idx < manifest.EventRules.Count; idx++)
            {
                var rule = manifest.EventRules[idx];
                if (!string.Equals(rule.EventType, gameEvent.EventType, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!MatchesFieldCondition(rule, gameEvent.Data))
                    continue;

                var privacy = StreamerPrivacy?.GetSettingsSnapshot();
                if (!string.IsNullOrWhiteSpace(rule.AlertMessage))
                {
                    bool redactAlert = privacy is { } pa && StreamerPrivacyService.ShouldRedact(pa, "desktop");
                    var alertState = redactAlert
                        ? StreamerPrivacy!.CreateSanitizedSnapshot(state, privacy!.Value, "desktop")
                        : state;
                    JsonElement? alertEventData = redactAlert ? null : gameEvent.Data;
                    string title = string.IsNullOrWhiteSpace(rule.AlertTitle)
                        ? manifest.Name
                        : RenderTemplate(rule.AlertTitle, alertState, gameEvent.EventType, alertEventData);
                    string body = RenderTemplate(rule.AlertMessage, alertState, gameEvent.EventType, alertEventData);
                    RaisePluginAlertRaised(title, body);
                }

                if (allowWebhooks && IsSafeExternalWebhookUrl(rule.WebhookUrl))
                {
                    string ruleKey = $"{manifest.Id}:{idx}:{rule.WebhookUrl}";
                    DateTimeOffset now = DateTimeOffset.UtcNow;
                    bool shouldSend = false;
                    lock (_syncLock)
                    {
                        if (_webhookCooldowns.Count >= 256)
                        {
                            foreach (string expiredKey in _webhookCooldowns.Where(kv => (now - kv.Value).TotalSeconds >= 60.0).Select(kv => kv.Key).ToList())
                                _webhookCooldowns.Remove(expiredKey);
                            if (_webhookCooldowns.Count >= 256)
                                _webhookCooldowns.Clear();
                        }

                        if (!_webhookCooldowns.TryGetValue(ruleKey, out var lastSent) || (now - lastSent).TotalSeconds >= 5.0)
                        {
                            _webhookCooldowns[ruleKey] = now;
                            shouldSend = true;
                        }
                    }
                    if (shouldSend)
                    {
                        bool redactWebhook = privacy is { } p && StreamerPrivacyService.ShouldRedact(p, "web");
                        var webhookState = redactWebhook
                            ? StreamerPrivacy!.CreateSanitizedSnapshot(state, privacy!.Value, "web")
                            : state;
                        string payload = JsonSerializer.Serialize(new
                        {
                            pluginId = manifest.Id,
                            eventType = gameEvent.EventType,
                            system = webhookState.CurrentSystem,
                            ship = webhookState.ShipType,
                            message = RenderTemplate(
                                rule.AlertMessage,
                                webhookState,
                                gameEvent.EventType,
                                redactWebhook ? null : gameEvent.Data),
                            timestampUtc = gameEvent.Timestamp.ToUniversalTime()
                        });
                        _ = PostWebhookAsync(rule.WebhookUrl.Trim(), payload);
                    }
                }
            }
        }
    }

    private async Task PostWebhookAsync(string url, string payload)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            using var resp = await _webhookClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, _disposeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Plugins", $"Plugin webhook error: {ex.Message}");
        }
    }

    private static bool MatchesFieldCondition(PluginEventRule rule, JsonElement data)
    {
        if (string.IsNullOrWhiteSpace(rule.FieldName))
            return true;

        if (data.ValueKind != JsonValueKind.Object)
            return false;

        string? actual = JsonElementExtensions.GetStr(data, rule.FieldName);
        if (actual is null && data.TryGetProperty(rule.FieldName, out var prop))
            actual = prop.ToString();
        actual ??= "";

        if (!string.IsNullOrWhiteSpace(rule.FieldEquals))
            return string.Equals(actual, rule.FieldEquals.Trim(), StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(rule.FieldContains))
            return actual.Contains(rule.FieldContains.Trim(), StringComparison.OrdinalIgnoreCase);

        return true;
    }

    private static string RenderTemplate(string template, ShipState s, string lastEvent, JsonElement? eventData)
    {
        if (string.IsNullOrEmpty(template))
            return "";
        if (!template.Contains('{'))
            return template.Length > 240 ? template[..240] : template;

        double fuelCap = s.InSRV ? FlightSafetyCopilotService.SrvDefaultTankTons : s.FuelMax;
        int fuelPct = double.IsFinite(fuelCap) && fuelCap > 0 && double.IsFinite(s.FuelMain)
            ? (int)Math.Round(Math.Clamp(s.FuelMain / fuelCap * 100.0, 0, 100))
            : 0;
        int hullPct = 0;
        if (s.HasHullTelemetry && double.IsFinite(s.HullHealth))
        {
            double clampedHull = Math.Clamp(s.HullHealth, 0, 100);
            hullPct = clampedHull > 0 && clampedHull < 1 ? 1 : (int)Math.Floor(clampedHull);
        }

        string rendered = template
            .Replace("{CurrentSystem}", s.CurrentSystem ?? "---", StringComparison.Ordinal)
            .Replace("{ShipName}", string.IsNullOrWhiteSpace(s.ShipName) ? s.ShipType : s.ShipName, StringComparison.Ordinal)
            .Replace("{ShipType}", s.ShipType ?? "---", StringComparison.Ordinal)
            .Replace("{FuelPercent}", $"{fuelPct}%", StringComparison.Ordinal)
            .Replace("{HullPercent}", $"{hullPct}%", StringComparison.Ordinal)
            .Replace("{Credits}", s.Credits.ToString("N0", CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{LastEvent}", lastEvent ?? "---", StringComparison.Ordinal);

        if (eventData is { } ev && ev.ValueKind == JsonValueKind.Object)
        {
            rendered = EventFieldTokenRegex().Replace(rendered, m =>
            {
                string field = m.Groups[1].Value;
                if (ev.TryGetProperty(field, out var prop))
                    return prop.ValueKind == JsonValueKind.String ? (prop.GetString() ?? "") : prop.ToString();
                return "";
            });
        }

        return rendered.Length > 240 ? rendered[..240] : rendered;
    }

    private HashSet<string> GetEnabledIdSet()
    {
        lock (ConfigService.StateSyncRoot)
        {
            var list = _configService.Current.EnabledPluginIds;
            return list is { Count: > 0 }
                ? new HashSet<string>(list, StringComparer.OrdinalIgnoreCase)
                : EmptyIdSet;
        }
    }

    private void RaisePluginsChanged()
    {
        foreach (var h in Delegate.EnumerateInvocationList(PluginsChanged))
        {
            try { h(); }
            catch (Exception ex) { AppDiagnosticsLogger.Error("Plugins", "PluginsChanged subscriber failed.", ex); }
        }
    }

    private void RaisePluginAlertRaised(string title, string body)
    {
        foreach (var h in Delegate.EnumerateInvocationList(PluginAlertRaised))
        {
            try { h(title, body); }
            catch (Exception ex) { AppDiagnosticsLogger.Error("Plugins", "PluginAlertRaised subscriber failed.", ex); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        try { _disposeCts.Cancel(); } catch { }
        try { _disposeCts.Dispose(); } catch { }
        try { _webhookClient.Dispose(); } catch { }
    }
}
