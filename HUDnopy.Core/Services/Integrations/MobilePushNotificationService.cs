// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/Integrations/MobilePushNotificationService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Opt-in mobile push dispatcher supporting ntfy (HTTPS) and Telegram Bot API,
//              covering Fleet Carrier jumps, low tritium hysteresis, COVAS timers, ELWs, and BGS.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;

namespace HUDnopy.Services.Integrations;

/// <summary>
/// Strictly opt-in mobile push dispatcher for ntfy (HTTPS) and Telegram Bot API, plus Discord forwarding
/// for Fleet Carrier low tritium alerts and COVAS voice timer completions.
/// </summary>
public sealed partial class MobilePushNotificationService : IDisposable
{
    private const string TelegramHost = "api.telegram.org";

    [GeneratedRegex(@"^\d{5,15}:[A-Za-z0-9_-]{20,80}$", RegexOptions.CultureInvariant)]
    private static partial Regex TelegramTokenRegex();

    [GeneratedRegex(@"^(?:-?\d{4,20}|@[A-Za-z0-9_]{4,64})$", RegexOptions.CultureInvariant)]
    private static partial Regex TelegramChatIdRegex();

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly EliteBgsWatchlistService? _bgsWatchlist;
    private readonly AiCopilotService? _aiCopilot;
    private readonly DiscordIntegrationService? _discord;
    private readonly HttpClient _httpClient;
    private readonly Lock _stateSync = new();
    private bool _tritiumLowAlertArmed = true;
    private long _lastCarrierJumpStampTicks;
    private int _disposed;

    public MobilePushNotificationService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents,
        EliteBgsWatchlistService? bgsWatchlist = null,
        AiCopilotService? aiCopilot = null,
        DiscordIntegrationService? discord = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));
        _bgsWatchlist = bgsWatchlist;
        _aiCopilot = aiCopilot;
        _discord = discord;

        _httpClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(12), allowAutoRedirect: false);

        _gameEvents.JournalEventReceived += OnJournalEventReceived;
        _fileWatcher.StateUpdated += OnShipStateUpdated;
        if (_bgsWatchlist is not null)
            _bgsWatchlist.ConflictDetected += OnBgsConflictDetected;
        if (_aiCopilot is not null)
            _aiCopilot.TimerCompleted += OnCovasTimerCompleted;
    }

    /// <summary>
    /// Validates an HTTPS ntfy topic URL without embedded credentials or control characters.
    /// </summary>
    public static bool TryValidateNtfyUrl(string? raw, out Uri? uri, out string error)
    {
        uri = null;
        error = "";
        string clean = (raw ?? "").Trim();
        if (string.IsNullOrEmpty(clean))
            return false;

        if (clean.Contains('\r') || clean.Contains('\n'))
        {
            error = "Invalid characters in ntfy URL.";
            return false;
        }

        if (!Uri.TryCreate(clean, UriKind.Absolute, out Uri? parsed) ||
            !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(parsed.UserInfo) ||
            string.IsNullOrWhiteSpace(parsed.AbsolutePath.Trim('/')))
        {
            error = "ntfy URL must use https:// with a non-empty topic path (e.g. https://ntfy.sh/my-topic).";
            return false;
        }

        uri = parsed;
        return true;
    }

    /// <summary>
    /// Validates Telegram Bot API token and chat ID formats.
    /// </summary>
    public static bool TryValidateTelegram(string? token, string? chatId, out string error)
    {
        error = "";
        string cleanTok = (token ?? "").Trim();
        string cleanChat = (chatId ?? "").Trim();
        if (string.IsNullOrEmpty(cleanTok) || string.IsNullOrEmpty(cleanChat))
            return false;

        if (!TelegramTokenRegex().IsMatch(cleanTok))
        {
            error = "Invalid Telegram bot token format.";
            return false;
        }
        if (!TelegramChatIdRegex().IsMatch(cleanChat))
        {
            error = "Invalid Telegram Chat ID (expected numeric ID or @channel).";
            return false;
        }
        return true;
    }

    private void OnShipStateUpdated(ShipState state)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var cfg = _configService.Current;
        bool wantPush = cfg.EnableMobilePush && cfg.PushOnCarrierLowTritium;
        bool wantDiscord = cfg.EnableDiscord && cfg.DiscordWebhookOnCarrierJump && !string.IsNullOrWhiteSpace(cfg.DiscordWebhookUrl);
        if (!wantPush && !wantDiscord)
            return;

        if (state.Carrier?.Fuel is not long fuel || fuel < 0)
            return;

        int threshold = Math.Clamp(cfg.PushCarrierTritiumThreshold, 50, 1000);
        bool shouldTrigger = false;
        lock (_stateSync)
        {
            if (fuel <= threshold)
            {
                if (_tritiumLowAlertArmed)
                {
                    _tritiumLowAlertArmed = false;
                    shouldTrigger = true;
                }
            }
            else if (fuel >= threshold + 50)
            {
                // Rearm once tritium rises safely above threshold + 50t hysteresis band
                _tritiumLowAlertArmed = true;
            }
        }

        if (!shouldTrigger)
            return;

        string carrierName = string.IsNullOrWhiteSpace(state.Carrier.Name) ? "Fleet Carrier" : $"{state.Carrier.Name} [{state.Carrier.Callsign}]";
        string title = "⛽ Fleet Carrier Low Tritium";
        string body = $"{carrierName} in {state.Carrier.System}: Tritium depot at {fuel} t (threshold {threshold} t).";

        if (wantPush)
            _ = SendPushAsync(title, body, priority: "high");
        if (wantDiscord && _discord is not null)
            _ = _discord.SendWebhookAsync(title, body, 0xE67E22);
    }

    private void OnCovasTimerCompleted(string reason, string alertMessage)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var cfg = _configService.Current;
        string title = $"⏱ COVAS Timer — {reason}";
        if (cfg.EnableMobilePush && cfg.PushOnCovasTimer)
            _ = SendPushAsync(title, alertMessage, priority: "high");
        if (cfg.EnableDiscord && !string.IsNullOrWhiteSpace(cfg.DiscordWebhookUrl) && _discord is not null)
            _ = _discord.SendWebhookAsync(title, alertMessage, 0xFF7100);
    }

    private void OnBgsConflictDetected(EliteBgsFactionWatchItem item)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var cfg = _configService.Current;
        if (!cfg.EnableMobilePush || !cfg.PushOnBgsAlert)
            return;

        string states = string.Join(" / ", new[] { item.State, item.ActiveStates, item.PendingStates }
            .Where(static s => !string.IsNullOrWhiteSpace(s) && !s.Equals("None", StringComparison.OrdinalIgnoreCase)));
        _ = SendPushAsync("⚔️ EliteBGS Conflict Alert", $"{item.FactionName} in {item.SystemName} ({item.InfluenceDisplay}) — {states}", "default");
    }

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 || gameEvent.IsHistorical)
            return;

        var cfg = _configService.Current;
        if (!cfg.EnableMobilePush)
            return;

        var state = _fileWatcher.State;
        if (cfg.PushOnCarrierJump && gameEvent.EventType is "CarrierJumpRequest" or "CarrierJump" or "CarrierJumpCancelled")
        {
            long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
            lock (_stateSync)
            {
                if (TimeSpan.FromTicks(nowTicks - _lastCarrierJumpStampTicks).TotalSeconds < 2 &&
                    gameEvent.EventType != "CarrierJump")
                {
                    return;
                }
                _lastCarrierJumpStampTicks = nowTicks;
            }

            string carrier = state.Carrier is { } fc && !string.IsNullOrWhiteSpace(fc.Name)
                ? $"{fc.Name} [{fc.Callsign}]"
                : "Fleet Carrier";
            string dest = JsonElementExtensions.GetStr(gameEvent.Data, "SystemName")
                ?? JsonElementExtensions.GetStr(gameEvent.Data, "StarSystem")
                ?? state.CurrentSystem;

            if (gameEvent.EventType == "CarrierJumpCancelled")
                _ = SendPushAsync("🚫 Carrier Jump Cancelled", $"{carrier} jump cancelled in {state.CurrentSystem}.", "default");
            else if (gameEvent.EventType == "CarrierJumpRequest")
                _ = SendPushAsync("🚢 Carrier Jump Scheduled", $"{carrier} → {dest}.", "default");
            else
                _ = SendPushAsync("🚢 Carrier Jump Complete", $"{carrier} arrived at {dest}.", "high");
        }
        else if (cfg.PushOnValuableDiscovery && gameEvent.EventType == "Scan")
        {
            string pClass = JsonElementExtensions.GetStr(gameEvent.Data, "PlanetClass") ?? "";
            if (pClass.Equals("Earthlike body", StringComparison.OrdinalIgnoreCase))
            {
                string body = JsonElementExtensions.GetStr(gameEvent.Data, "BodyName") ?? state.CurrentSystem;
                _ = SendPushAsync("🌍 Earth-Like World Scanned", $"{body} ({state.CurrentSystem})", "default");
            }
        }
        else if (cfg.PushOnValuableDiscovery && gameEvent.EventType == "ScanOrganic")
        {
            string scanType = JsonElementExtensions.GetStr(gameEvent.Data, "ScanType") ?? "";
            if (scanType.Equals("Analyse", StringComparison.OrdinalIgnoreCase))
            {
                string species = JsonElementExtensions.GetStr(gameEvent.Data, "Species_Localised")
                    ?? JsonElementExtensions.GetStr(gameEvent.Data, "Species") ?? "Organic";
                _ = SendPushAsync("🧬 Exobiology Completed", $"{species} on {state.BodyName} ({state.CurrentSystem})", "default");
            }
        }
    }

    public Task<(bool Success, string Message)> TestPushAsync(CancellationToken ct = default)
    {
        var st = _fileWatcher.State;
        return SendPushAsync(
            "🔔 HUDnopy Push Test",
            $"CMDR {st.CommanderName} · System {st.CurrentSystem} · Notifications active.",
            priority: "default",
            ct: ct);
    }

    public async Task<(bool Success, string Message)> SendPushAsync(
        string title,
        string body,
        string priority = "default",
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Mobile push service disposed.");

        var cfg = _configService.Current;
        if (!cfg.EnableMobilePush)
            return (false, "Mobile push is disabled.");

        bool hasNtfy = !string.IsNullOrWhiteSpace(cfg.PushNtfyUrl);
        bool hasTelegram = !string.IsNullOrWhiteSpace(cfg.PushTelegramBotToken) || !string.IsNullOrWhiteSpace(cfg.PushTelegramChatId);
        if (!hasNtfy && !hasTelegram)
            return (false, "No ntfy URL or Telegram bot configured.");

        var results = new List<string>(2);
        bool anySuccess = false;
        bool anyFailure = false;

        if (hasNtfy)
        {
            if (!TryValidateNtfyUrl(cfg.PushNtfyUrl, out Uri? ntfyUri, out string ntfyErr) || ntfyUri is null)
            {
                results.Add(ntfyErr);
                anyFailure = true;
            }
            else
            {
                var (ok, msg) = await SendNtfyAsync(ntfyUri, cfg.PushNtfyToken, title, body, priority, ct).ConfigureAwait(false);
                if (ok) anySuccess = true;
                else anyFailure = true;
                results.Add(msg);
            }
        }

        if (hasTelegram)
        {
            if (!TryValidateTelegram(cfg.PushTelegramBotToken, cfg.PushTelegramChatId, out string tgErr))
            {
                results.Add(string.IsNullOrEmpty(tgErr) ? "Telegram configuration incomplete." : tgErr);
                anyFailure = true;
            }
            else
            {
                var (ok, msg) = await SendTelegramAsync(cfg.PushTelegramBotToken.Trim(), cfg.PushTelegramChatId.Trim(), title, body, ct).ConfigureAwait(false);
                if (ok) anySuccess = true;
                else anyFailure = true;
                results.Add(msg);
            }
        }

        return (anySuccess && !anyFailure, string.Join(" | ", results));
    }

    private async Task<(bool Success, string Message)> SendNtfyAsync(
        Uri endpoint,
        string? bearerToken,
        string title,
        string body,
        string priority,
        CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
            string safeTitle = SanitizeHeaderValue(title, 120);
            string safePrio = priority is "high" or "urgent" or "low" ? priority : "default";
            if (!string.IsNullOrEmpty(safeTitle))
                req.Headers.TryAddWithoutValidation("Title", safeTitle);
            req.Headers.TryAddWithoutValidation("Priority", safePrio);
            req.Headers.TryAddWithoutValidation("Tags", "rocket,satellite");

            string cleanTok = (bearerToken ?? "").Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal).Trim();
            if (!string.IsNullOrEmpty(cleanTok))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cleanTok);

            req.Content = new StringContent(body ?? "", Encoding.UTF8, "text/plain");
            using var res = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
                return (false, $"ntfy HTTP {(int)res.StatusCode}");
            return (true, "ntfy OK");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppDiagnosticsLogger.Warn("MobilePush", $"ntfy send failed: {ex.Message}");
            return (false, $"ntfy error: {ex.Message}");
        }
    }

    private async Task<(bool Success, string Message)> SendTelegramAsync(
        string botToken,
        string chatId,
        string title,
        string body,
        CancellationToken ct)
    {
        try
        {
            var uri = new UriBuilder(Uri.UriSchemeHttps, TelegramHost, 443, $"bot{botToken}/sendMessage").Uri;
            string payloadJson = JsonSerializer.Serialize(new
            {
                chat_id = chatId,
                text = $"{title}\n{body}",
                disable_web_page_preview = true
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, uri);
            req.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
            using var res = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
                return (false, $"Telegram HTTP {(int)res.StatusCode}");
            return (true, "Telegram OK");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppDiagnosticsLogger.Warn("MobilePush", $"Telegram send failed: {ex.Message}");
            return (false, $"Telegram error: {ex.Message}");
        }
    }

    private static string SanitizeHeaderValue(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";
        string cleaned = new string(value.Where(static c => c is >= ' ' and <= '~').ToArray()).Trim();
        return cleaned.Length > maxLen ? cleaned[..maxLen] : cleaned;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        if (_bgsWatchlist is not null)
            _bgsWatchlist.ConflictDetected -= OnBgsConflictDetected;
        if (_aiCopilot is not null)
            _aiCopilot.TimerCompleted -= OnCovasTimerCompleted;
        _httpClient.Dispose();
    }
}
