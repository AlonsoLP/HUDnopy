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
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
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
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly SemaphoreSlim _sendGate = new(2, 2);
    private readonly Lock _stateSync = new();
    private bool _tritiumLowAlertArmed = true;
    private long _lastCarrierJumpStampTicks;
    private long _lastManualTestTicks;
    private long _ntfyCooldownUntilTicks;
    private long _telegramCooldownUntilTicks;
    private int _disposed;

    public int GetTestCooldownSeconds() =>
        HttpClientHeaderDefaults.GetCooldownRemainingSeconds(
            Interlocked.Read(ref _lastManualTestTicks),
            TimeSpan.FromSeconds(10));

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
        _lifetimeToken = _disposeCts.Token;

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
            string.IsNullOrWhiteSpace(parsed.DnsSafeHost) ||
            !IsPublicHttpsHost(parsed) ||
            string.IsNullOrWhiteSpace(Uri.UnescapeDataString(parsed.AbsolutePath).Trim('/')))
        {
            error = "ntfy URL must use a public https:// host with a non-empty topic path (e.g. https://ntfy.sh/my-topic).";
            return false;
        }

        uri = parsed;
        return true;
    }

    private static bool IsPublicHttpsHost(Uri uri)
    {
        string host = uri.DnsSafeHost.Trim().Trim('[', ']');
        if (string.IsNullOrEmpty(host))
            return false;

        if (uri.IsLoopback ||
            host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            return false;

        if (IPAddress.TryParse(host, out var ip) && IsForbiddenIpAddress(ip))
            return false;

        return true;
    }

    private static bool IsForbiddenIpAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (IPAddress.IsLoopback(ip) ||
            ip.Equals(IPAddress.Any) ||
            ip.Equals(IPAddress.IPv6Any) ||
            ip.IsIPv6LinkLocal ||
            ip.IsIPv6Multicast ||
            ip.IsIPv6SiteLocal)
        {
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            if (ip.TryWriteBytes(b, out int written) && written == 4)
            {
                if (b[0] == 0 || b[0] == 127 || b[0] == 10 ||
                    (b[0] == 169 && b[1] == 254) ||
                    (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                    (b[0] == 192 && b[1] == 168) ||
                    (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||
                    b[0] >= 224)
                {
                    return true;
                }
            }
        }
        else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            Span<byte> b = stackalloc byte[16];
            if (ip.TryWriteBytes(b, out int written) && written == 16 && (b[0] & 0xFE) == 0xFC)
                return true;
        }

        return false;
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
        if (Volatile.Read(ref _disposed) != 0 || _fileWatcher.IsReplayMode)
            return;

        var cfg = _configService.Current;
        bool wantPush = cfg.EnableMobilePush && cfg.PushOnCarrierLowTritium;
        bool wantDiscord = cfg.EnableDiscord && cfg.DiscordWebhookOnCarrierJump && !string.IsNullOrWhiteSpace(cfg.DiscordWebhookUrl) && _discord is not null;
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
        if (Volatile.Read(ref _disposed) != 0 || gameEvent.IsHistorical || gameEvent.IsReplay || _fileWatcher.IsReplayMode)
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
                string loc = !string.IsNullOrWhiteSpace(state.BodyName) ? state.BodyName : state.CurrentSystem;
                _ = SendPushAsync("🧬 Exobiology Completed", $"{species} on {loc} ({state.CurrentSystem})", "default");
            }
        }
    }

    public Task<(bool Success, string Message)> TestPushAsync(CancellationToken ct = default)
    {
        if (!_configService.Current.EnableMobilePush)
            return Task.FromResult((false, "Mobile Push is disabled."));

        int waitSeconds = GetTestCooldownSeconds();
        if (waitSeconds > 0)
            return Task.FromResult((false, $"Push: espera {waitSeconds} s antes de volver a probar."));

        Interlocked.Exchange(ref _lastManualTestTicks, DateTimeOffset.UtcNow.UtcTicks);
        var st = _fileWatcher.State;
        string cmdr = HttpClientHeaderDefaults.CleanCommanderName(st.CommanderName);
        return SendPushAsync(
            "🔔 HUDnopy Push Test",
            $"CMDR {cmdr} · System {st.CurrentSystem} · Notifications active.",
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

        CancellationTokenSource? linkedCts = null;
        bool gateAcquired = false;
        try
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            CancellationToken effectiveCt = linkedCts.Token;
            await _sendGate.WaitAsync(effectiveCt).ConfigureAwait(false);
            gateAcquired = true;

            if (Volatile.Read(ref _disposed) != 0)
                return (false, "Mobile push service disposed.");
            if (!_configService.Current.EnableMobilePush)
                return (false, "Mobile push is disabled.");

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
                    var (ok, msg) = await SendNtfyAsync(ntfyUri, cfg.PushNtfyToken, title, body, priority, effectiveCt).ConfigureAwait(false);
                    if (ok) anySuccess = true;
                    else anyFailure = true;
                    results.Add(msg);
                }
            }

            if (hasTelegram && Volatile.Read(ref _disposed) == 0 && _configService.Current.EnableMobilePush)
            {
                if (!TryValidateTelegram(cfg.PushTelegramBotToken, cfg.PushTelegramChatId, out string tgErr))
                {
                    results.Add(string.IsNullOrEmpty(tgErr) ? "Telegram configuration incomplete." : tgErr);
                    anyFailure = true;
                }
                else
                {
                    var (ok, msg) = await SendTelegramAsync(cfg.PushTelegramBotToken.Trim(), cfg.PushTelegramChatId.Trim(), title, body, effectiveCt).ConfigureAwait(false);
                    if (ok) anySuccess = true;
                    else anyFailure = true;
                    results.Add(msg);
                }
            }

            return (anySuccess && !anyFailure, string.Join(" | ", results));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, "Mobile push service disposed.");
        }
        catch (ObjectDisposedException)
        {
            return (false, "Mobile push service disposed.");
        }
        finally
        {
            if (gateAcquired)
            {
                try { _sendGate.Release(); } catch (ObjectDisposedException) { }
            }
            linkedCts?.Dispose();
        }
    }

    private async Task<(bool Success, string Message)> SendNtfyAsync(
        Uri endpoint,
        string? bearerToken,
        string title,
        string body,
        string priority,
        CancellationToken ct)
    {
        if (Interlocked.Read(ref _ntfyCooldownUntilTicks) > DateTimeOffset.UtcNow.UtcTicks)
            return (false, "ntfy rate-limited (cooldown active)");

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
            {
                if (!IsValidBearerToken(cleanTok))
                    return (false, "ntfy error: Bearer token contains invalid whitespace or non-ASCII characters.");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cleanTok);
            }

            req.Content = new StringContent(body ?? "", Encoding.UTF8, "text/plain");
            using var res = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (res.StatusCode == HttpStatusCode.TooManyRequests || res.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                TimeSpan retry = HttpClientHeaderDefaults.TryGetRetryAfterDelay(res, TimeSpan.FromMinutes(2)) ?? TimeSpan.FromSeconds(15);
                Interlocked.Exchange(ref _ntfyCooldownUntilTicks, DateTimeOffset.UtcNow.Add(retry).UtcTicks);
            }
            if (!res.IsSuccessStatusCode)
                return (false, $"ntfy HTTP {(int)res.StatusCode}");
            return (true, "ntfy OK");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            return (false, "Mobile push service disposed.");
        }
        catch (FormatException)
        {
            return (false, "ntfy error: Invalid bearer token format.");
        }
        catch (Exception ex)
        {
            string safeErr = AppDiagnosticsLogger.SanitizeText(ex.Message);
            AppDiagnosticsLogger.Warn("MobilePush", $"ntfy send failed: {safeErr}");
            return (false, $"ntfy error: {safeErr}");
        }
    }

    private async Task<(bool Success, string Message)> SendTelegramAsync(
        string botToken,
        string chatId,
        string title,
        string body,
        CancellationToken ct)
    {
        if (Interlocked.Read(ref _telegramCooldownUntilTicks) > DateTimeOffset.UtcNow.UtcTicks)
            return (false, "Telegram rate-limited (cooldown active)");

        try
        {
            var uri = new UriBuilder(Uri.UriSchemeHttps, TelegramHost, 443, $"bot{botToken}/sendMessage").Uri;
            string combinedText = $"{title}\n{body}";
            if (combinedText.Length > 4096)
                combinedText = combinedText[..4096];

            string payloadJson = JsonSerializer.Serialize(new
            {
                chat_id = chatId,
                text = combinedText,
                disable_web_page_preview = true
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, uri);
            req.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
            using var res = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (res.StatusCode == HttpStatusCode.TooManyRequests || res.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                TimeSpan retry = HttpClientHeaderDefaults.TryGetRetryAfterDelay(res, TimeSpan.FromMinutes(2)) ?? TimeSpan.FromSeconds(15);
                Interlocked.Exchange(ref _telegramCooldownUntilTicks, DateTimeOffset.UtcNow.Add(retry).UtcTicks);
            }
            if (!res.IsSuccessStatusCode)
                return (false, $"Telegram HTTP {(int)res.StatusCode}");
            return (true, "Telegram OK");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            return (false, "Mobile push service disposed.");
        }
        catch (Exception ex)
        {
            string safeErr = AppDiagnosticsLogger.SanitizeText(ex.Message);
            AppDiagnosticsLogger.Warn("MobilePush", $"Telegram send failed: {safeErr}");
            return (false, $"Telegram error: {safeErr}");
        }
    }

    private static bool IsValidBearerToken(string token)
    {
        foreach (char c in token)
        {
            if (c <= ' ' || c > '~')
                return false;
        }
        return token.Length > 0;
    }

    private static string SanitizeHeaderValue(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value) || maxLen <= 0)
            return "";

        Span<char> buffer = maxLen <= 256 ? stackalloc char[maxLen] : new char[maxLen];
        int written = 0;
        bool lastWasSpace = true;

        foreach (char c in value)
        {
            if (c is < ' ' or > '~')
                continue;

            if (c == ' ')
            {
                if (lastWasSpace)
                    continue;
                lastWasSpace = true;
            }
            else
            {
                lastWasSpace = false;
            }

            if (written >= maxLen)
                break;
            buffer[written++] = c;
        }

        while (written > 0 && buffer[written - 1] == ' ')
            written--;

        return new string(buffer[..written]);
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
        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _disposeCts.Dispose(); } catch { }
        _httpClient.Dispose();
    }
}
