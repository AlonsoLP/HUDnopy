// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/DeclarativePluginService.cs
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

    private List<DeclarativePluginManifest> _manifests = new();
    private string _lastEventName = "---";
    private int _disposed;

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
        HttpMessageHandler? ssrfHandler = HttpClientHeaderDefaults.TestHttpHandlerFactory is null
            ? CreateSsrfSafeWebhookHandler()
            : null;
        _webhookClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(8), handler: ssrfHandler, allowAutoRedirect: false);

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

        if (Directory.Exists(_pluginsDir))
        {
            foreach (string file in Directory.GetFiles(_pluginsDir, "*.plugin.json").Take(MaxPluginFiles))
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
                    manifest.EventRules ??= new();
                    manifest.VoiceCommands ??= new();
                    manifest.Widgets ??= new();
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

        RaisePluginsChanged();
    }

    public IReadOnlyList<PluginSummaryItem> GetPluginSummaries()
    {
        HashSet<string> enabledIds = GetEnabledIdSet();
        lock (_syncLock)
        {
            return _manifests
                .Select(m => new PluginSummaryItem(
                    m.Id,
                    m.Name,
                    m.Version,
                    m.Author,
                    enabledIds.Contains(m.Id),
                    $"{m.EventRules.Count} rules · {m.VoiceCommands.Count} voice · {m.Widgets.Count} widgets"))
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
        Directory.CreateDirectory(_pluginsDir);
        string path = Path.Combine(_pluginsDir, "fuel-emergency-helper.plugin.json");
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

        string host = uri.DnsSafeHost.Trim('[', ']');
        if (string.IsNullOrWhiteSpace(host) ||
            host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IPAddress.TryParse(host, out var ip))
            return IsPublicRoutableIp(ip);

        return true;
    }

    internal static bool IsPublicRoutableIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (IPAddress.IsLoopback(ip) ||
            ip.Equals(IPAddress.Any) ||
            ip.Equals(IPAddress.IPv6Any) ||
            ip.Equals(IPAddress.None) ||
            ip.Equals(IPAddress.Broadcast))
        {
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            if (b[0] is 0 or 10 or 127 ||
                (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||
                (b[0] == 169 && b[1] == 254) ||
                (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                (b[0] == 192 && (b[1] == 168 || (b[1] == 0 && (b[2] == 0 || b[2] == 2)))) ||
                (b[0] == 198 && ((b[1] >= 18 && b[1] <= 19) || (b[1] == 51 && b[2] == 100))) ||
                (b[0] == 203 && b[1] == 0 && b[2] == 113) ||
                b[0] >= 224)
            {
                return false;
            }
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6Multicast || ip.IsIPv6Teredo)
                return false;
            byte[] b = ip.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) // ULA fc00::/7
                return false;
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8) // 2001:db8::/32 documentation
                return false;
            if (b[0] == 0x20 && b[1] == 0x02) // 6to4 2002::/16
                return false;
            return true;
        }

        return false;
    }

    private static SocketsHttpHandler CreateSsrfSafeWebhookHandler() => new()
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = async (ctx, ct) =>
        {
            string host = ctx.DnsEndPoint.Host;
            IPAddress[] addresses = IPAddress.TryParse(host.Trim('[', ']'), out var literalIp)
                ? [literalIp]
                : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);

            if (addresses.Length == 0 || !addresses.All(IsPublicRoutableIp))
                throw new HttpRequestException($"Blocked plugin webhook connection to non-public host '{host}'.");

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, ctx.DnsEndPoint.Port, ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    };

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            gameEvent.IsHistorical ||
            gameEvent.IsReplay ||
            _fileWatcher.IsReplayMode)
        {
            return;
        }

        HashSet<string> enabledIds = GetEnabledIdSet();
        List<DeclarativePluginManifest> active;
        lock (_syncLock)
        {
            _lastEventName = gameEvent.EventType;
            active = enabledIds.Count == 0
                ? new()
                : _manifests.Where(m => enabledIds.Contains(m.Id)).ToList();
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

                if (!string.IsNullOrWhiteSpace(rule.AlertMessage))
                {
                    string title = string.IsNullOrWhiteSpace(rule.AlertTitle)
                        ? manifest.Name
                        : RenderTemplate(rule.AlertTitle, state, gameEvent.EventType, gameEvent.Data);
                    string body = RenderTemplate(rule.AlertMessage, state, gameEvent.EventType, gameEvent.Data);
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
                        string payload = JsonSerializer.Serialize(new
                        {
                            pluginId = manifest.Id,
                            eventType = gameEvent.EventType,
                            system = state.CurrentSystem,
                            ship = state.ShipType,
                            message = RenderTemplate(rule.AlertMessage, state, gameEvent.EventType, gameEvent.Data),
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
        int fuelPct = double.IsFinite(s.FuelMax) && s.FuelMax > 0 && double.IsFinite(s.FuelMain)
            ? (int)Math.Round(Math.Clamp(s.FuelMain / s.FuelMax * 100.0, 0, 100))
            : 0;
        int hullPct = s.HasHullTelemetry && double.IsFinite(s.HullHealth)
            ? (int)Math.Round(Math.Clamp(s.HullHealth, 0, 100))
            : 0;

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
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
