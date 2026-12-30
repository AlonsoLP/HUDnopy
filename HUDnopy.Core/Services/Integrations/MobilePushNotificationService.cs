// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Integrations/MobilePushNotificationService.cs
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
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;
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

    private string Loc(string key) =>
        SettingsTranslations.ForLanguage(_configService.Current.InterfaceLanguage)[key];

    private string LocFmt(string key, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, Loc(key), args);
    private readonly GameEventHub _gameEvents;
    private readonly EliteBgsWatchlistService? _bgsWatchlist;
    private readonly AiCopilotService? _aiCopilot;
    private readonly DiscordIntegrationService? _discord;
    private readonly HttpClient _httpClient;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly SemaphoreSlim _sendGate = new(2, 2);
    private sealed record TritiumAlertState(long CarrierId, bool Armed);

    private readonly Lock _stateSync = new();
    private volatile TritiumAlertState _tritiumAlertState = new(0, true);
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

        _httpClient = HttpClientHeaderDefaults.CreatePublicOnlyHttpClient(TimeSpan.FromSeconds(12), allowAutoRedirect: false);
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

        if (IPAddress.TryParse(host, out var ip) && HttpClientHeaderDefaults.IsForbiddenIpAddress(ip))
            return false;

        return true;
    }

    private (bool HideLocation, bool HideCarrier, bool HideTargetsAndCmdr) GetGlobalPrivacyFlags()
    {
        var (hideLoc, hideCarrier, hideCmdr, _) = CommunitySyncHelpers.CaptureGlobalPrivacyFlags(_configService);
        return (hideLoc, hideCarrier, hideCmdr);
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

        if (state.Carrier?.Fuel is not long fuel || fuel < 0)
            return;

        var cfgSnap = _configService.Current;
        if (!cfgSnap.EnableMobilePush && !cfgSnap.EnableDiscord)
            return;

        bool wantPush;
        bool wantDiscord;
        int rawThreshold;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            wantPush = cfg.EnableMobilePush && cfg.PushOnCarrierLowTritium;
            wantDiscord = cfg.EnableDiscord && cfg.DiscordWebhookOnCarrierJump && !string.IsNullOrWhiteSpace(cfg.DiscordWebhookUrl) && _discord is not null;
            rawThreshold = cfg.PushCarrierTritiumThreshold;
        }
        if (!wantPush && !wantDiscord)
            return;

        int threshold = Math.Clamp(rawThreshold, 50, 1000);
        long carrierId = state.Carrier.Id;
        var fastTritium = _tritiumAlertState;
        bool carrierChanged = carrierId > 0 && carrierId != fastTritium.CarrierId;
        if (!carrierChanged && (fastTritium.Armed ? fuel > threshold : fuel < threshold + 50))
            return;

        bool shouldTrigger = false;
        lock (_stateSync)
        {
            var current = _tritiumAlertState;
            long trackedCarrierId = current.CarrierId;
            bool armed = current.Armed;
            if (carrierId > 0 && carrierId != trackedCarrierId)
            {
                trackedCarrierId = carrierId;
                armed = true;
            }
            if (fuel <= threshold)
            {
                if (armed)
                {
                    armed = false;
                    shouldTrigger = true;
                }
            }
            else if (fuel >= threshold + 50)
            {
                // Rearm once tritium rises safely above threshold + 50t hysteresis band
                armed = true;
            }
            if (trackedCarrierId != current.CarrierId || armed != current.Armed)
                _tritiumAlertState = new TritiumAlertState(trackedCarrierId, armed);
        }

        if (!shouldTrigger)
            return;

        var (hideLocation, hideCarrier, _) = GetGlobalPrivacyFlags();
        string carrierName = hideCarrier
            ? "Fleet Carrier"
            : (string.IsNullOrWhiteSpace(state.Carrier.Name) ? "Fleet Carrier" : $"{state.Carrier.Name} [{state.Carrier.Callsign}]");
        string carrierSys = (hideLocation || hideCarrier)
            ? StreamerPrivacyService.RedactedTag
            : (string.IsNullOrWhiteSpace(state.Carrier.System) ? "Unknown" : state.Carrier.System);
        string title = "⛽ Fleet Carrier Low Tritium";
        string body = $"{carrierName} in {carrierSys}: Tritium depot at {fuel} t (threshold {threshold} t).";

        if (wantPush)
            _ = SendPushAsync(title, body, priority: "high");
        if (wantDiscord && _discord is not null)
            _ = _discord.SendWebhookAsync(title, body, 0xE67E22);
    }

    private void OnCovasTimerCompleted(string reason, string alertMessage)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        bool wantPush;
        bool wantDiscord;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            wantPush = cfg.EnableMobilePush && cfg.PushOnCovasTimer;
            wantDiscord = cfg.EnableDiscord && !string.IsNullOrWhiteSpace(cfg.DiscordWebhookUrl) && _discord is not null;
        }
        string title = $"⏱ COVAS Timer — {reason}";
        if (wantPush)
            _ = SendPushAsync(title, alertMessage, priority: "high");
        if (wantDiscord && _discord is not null)
            _ = _discord.SendWebhookAsync(title, alertMessage, 0xFF7100);
    }

    private void OnBgsConflictDetected(EliteBgsFactionWatchItem item)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        bool wantPush;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            wantPush = cfg.EnableMobilePush && cfg.PushOnBgsAlert;
        }
        if (!wantPush)
            return;

        var (hideLocation, _, _) = GetGlobalPrivacyFlags();
        string displaySys = hideLocation ? StreamerPrivacyService.RedactedTag : item.SystemName;
        string states = string.Join(" / ", new[] { item.State, item.ActiveStates, item.PendingStates }
            .Where(static s => !string.IsNullOrWhiteSpace(s) && !s.Equals("None", StringComparison.OrdinalIgnoreCase)));
        _ = SendPushAsync("⚔️ EliteBGS Conflict Alert", $"{item.FactionName} in {displaySys} ({item.InfluenceDisplay}) — {states}", "default");
    }

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 || gameEvent.IsHistorical || gameEvent.IsReplay || _fileWatcher.IsReplayMode)
            return;

        bool isCarrierJumpEvent = gameEvent.EventType is "CarrierJumpRequest" or "CarrierJump" or "CarrierJumpCancelled";
        bool isScanEvent = !isCarrierJumpEvent && gameEvent.EventType == "Scan";
        bool isScanOrganicEvent = !isCarrierJumpEvent && !isScanEvent && gameEvent.EventType == "ScanOrganic";
        if (!isCarrierJumpEvent && !isScanEvent && !isScanOrganicEvent)
            return;

        if (!_configService.Current.EnableMobilePush)
            return;

        if (isScanEvent)
        {
            string pClass = JsonElementExtensions.GetStr(gameEvent.Data, "PlanetClass") ?? "";
            if (!pClass.Equals("Earthlike body", StringComparison.OrdinalIgnoreCase))
                return;
        }
        else if (isScanOrganicEvent)
        {
            string scanType = JsonElementExtensions.GetStr(gameEvent.Data, "ScanType") ?? "";
            if (!scanType.Equals("Analyse", StringComparison.OrdinalIgnoreCase))
                return;
        }

        bool enablePush;
        bool pushOnCarrierJump;
        bool pushOnValuableDiscovery;
        bool hideLocation;
        bool hideCarrier;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            enablePush = cfg.EnableMobilePush;
            pushOnCarrierJump = cfg.PushOnCarrierJump;
            pushOnValuableDiscovery = cfg.PushOnValuableDiscovery;
            (hideLocation, hideCarrier, _, _) = CommunitySyncHelpers.CaptureGlobalPrivacyFlagsLocked(cfg);
        }
        if (!enablePush || (isCarrierJumpEvent ? !pushOnCarrierJump : !pushOnValuableDiscovery))
            return;

        var state = _fileWatcher.State;
        if (isCarrierJumpEvent)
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

            string carrier = !hideCarrier && state.Carrier is { } fc && !string.IsNullOrWhiteSpace(fc.Name)
                ? $"{fc.Name} [{fc.Callsign}]"
                : "Fleet Carrier";
            string rawDest = JsonElementExtensions.GetStr(gameEvent.Data, "SystemName")
                ?? JsonElementExtensions.GetStr(gameEvent.Data, "StarSystem")
                ?? state.CurrentSystem;
            bool maskCarrierLoc = hideLocation || hideCarrier;
            string dest = maskCarrierLoc ? StreamerPrivacyService.RedactedTag : rawDest;
            string curSys = maskCarrierLoc ? StreamerPrivacyService.RedactedTag : state.CurrentSystem;

            if (gameEvent.EventType == "CarrierJumpCancelled")
                _ = SendPushAsync("🚫 Carrier Jump Cancelled", $"{carrier} jump cancelled in {curSys}.", "default");
            else if (gameEvent.EventType == "CarrierJumpRequest")
                _ = SendPushAsync("🚢 Carrier Jump Scheduled", $"{carrier} → {dest}.", "default");
            else
                _ = SendPushAsync("🚢 Carrier Jump Complete", $"{carrier} arrived at {dest}.", "high");
        }
        else if (isScanEvent)
        {
            string rawBody = JsonElementExtensions.GetStr(gameEvent.Data, "BodyName") ?? state.CurrentSystem;
            string body = hideLocation ? StreamerPrivacyService.RedactedTag : rawBody;
            string curSys = hideLocation ? StreamerPrivacyService.RedactedTag : state.CurrentSystem;
            _ = SendPushAsync("🌍 Earth-Like World Scanned", $"{body} ({curSys})", "default");
        }
        else
        {
            string species = JsonElementExtensions.GetStr(gameEvent.Data, "Species_Localised")
                ?? JsonElementExtensions.GetStr(gameEvent.Data, "Species") ?? "Organic";
            string rawLoc = !string.IsNullOrWhiteSpace(state.BodyName) ? state.BodyName : state.CurrentSystem;
            string loc = hideLocation ? StreamerPrivacyService.RedactedTag : rawLoc;
            string curSys = hideLocation ? StreamerPrivacyService.RedactedTag : state.CurrentSystem;
            _ = SendPushAsync("🧬 Exobiology Completed", $"{species} on {loc} ({curSys})", "default");
        }
    }

    public Task<(bool Success, string Message)> TestPushAsync(CancellationToken ct = default)
    {
        if (!_configService.Current.EnableMobilePush)
            return Task.FromResult((false, Loc("pushDisabledMsg")));

        int waitSeconds = GetTestCooldownSeconds();
        if (waitSeconds > 0)
            return Task.FromResult((false, LocFmt("pushWaitCooldownFmt", waitSeconds)));

        Interlocked.Exchange(ref _lastManualTestTicks, DateTimeOffset.UtcNow.UtcTicks);
        var (hideLocation, _, hideCmdr) = GetGlobalPrivacyFlags();
        var st = _fileWatcher.State;
        string cmdr = hideCmdr ? StreamerPrivacyService.RedactedTag : HttpClientHeaderDefaults.CleanCommanderName(st.CommanderName);
        string sys = hideLocation ? StreamerPrivacyService.RedactedTag : st.CurrentSystem;
        return SendPushAsync(
            "🔔 HUDnopy Push Test",
            $"CMDR {cmdr} · System {sys} · Notifications active.",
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

            bool enabled;
            string ntfyUrl;
            string ntfyToken;
            string tgToken;
            string tgChatId;
            lock (ConfigService.StateSyncRoot)
            {
                var cur = _configService.Current;
                enabled = cur.EnableMobilePush;
                ntfyUrl = cur.PushNtfyUrl;
                ntfyToken = cur.PushNtfyToken;
                tgToken = cur.PushTelegramBotToken;
                tgChatId = cur.PushTelegramChatId;
            }

            if (!enabled)
                return (false, Loc("pushDisabledMsg"));

            bool hasNtfy = !string.IsNullOrWhiteSpace(ntfyUrl);
            bool hasTelegram = !string.IsNullOrWhiteSpace(tgToken) || !string.IsNullOrWhiteSpace(tgChatId);
            if (!hasNtfy && !hasTelegram)
                return (false, Loc("pushNoChannelConfiguredMsg"));

            var results = new List<string>(2);
            bool anySuccess = false;
            bool anyFailure = false;

            if (hasNtfy)
            {
                if (!TryValidateNtfyUrl(ntfyUrl, out Uri? ntfyUri, out string ntfyErr) || ntfyUri is null)
                {
                    results.Add(ntfyErr);
                    anyFailure = true;
                }
                else
                {
                    var (ok, msg) = await SendNtfyAsync(ntfyUri, ntfyToken, title, body, priority, effectiveCt).ConfigureAwait(false);
                    if (ok) anySuccess = true;
                    else anyFailure = true;
                    results.Add(msg);
                }
            }

            if (hasTelegram && Volatile.Read(ref _disposed) == 0)
            {
                bool stillEnabled;
                lock (ConfigService.StateSyncRoot)
                {
                    stillEnabled = _configService.Current.EnableMobilePush;
                    tgToken = _configService.Current.PushTelegramBotToken;
                    tgChatId = _configService.Current.PushTelegramChatId;
                }
                if (!stillEnabled)
                {
                    if (results.Count == 0)
                        return (false, Loc("pushDisabledMsg"));
                }
                else
                {
                    bool stillHasTelegram = !string.IsNullOrWhiteSpace(tgToken) || !string.IsNullOrWhiteSpace(tgChatId);
                    if (stillHasTelegram)
                    {
                        if (!TryValidateTelegram(tgToken, tgChatId, out string tgErr))
                        {
                            results.Add(string.IsNullOrEmpty(tgErr) ? Loc("pushTelegramIncompleteMsg") : tgErr);
                            anyFailure = true;
                        }
                        else
                        {
                            var (ok, msg) = await SendTelegramAsync(tgToken.Trim(), tgChatId.Trim(), title, body, effectiveCt).ConfigureAwait(false);
                            if (ok) anySuccess = true;
                            else anyFailure = true;
                            results.Add(msg);
                        }
                    }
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
            return (false, Loc("pushNtfyRateLimitedMsg"));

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
                    return (false, Loc("pushNtfyInvalidTokenCharsMsg"));
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cleanTok);
            }

            req.Content = new StringContent(body ?? "", Encoding.UTF8, "text/plain");
            using var res = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (CommunitySyncHelpers.IsRetryableHttpStatus(res.StatusCode))
                CommunitySyncHelpers.ApplyRetryAfterCooldown(res, ref _ntfyCooldownUntilTicks, TimeSpan.FromSeconds(15));
            if (!res.IsSuccessStatusCode)
                return (false, $"ntfy HTTP {(int)res.StatusCode}");
            return (true, "ntfy OK");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            return (false, "Mobile push service disposed.");
        }
        catch (FormatException)
        {
            return (false, Loc("pushNtfyInvalidTokenFmtMsg"));
        }
        catch (Exception ex)
        {
            string safeErr = AppDiagnosticsLogger.SanitizeText(ex.Message);
            AppDiagnosticsLogger.Warn("MobilePush", $"ntfy send failed: {safeErr}");
            return (false, LocFmt("pushNtfyErrorFmt", safeErr));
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
            return (false, Loc("pushTelegramRateLimitedMsg"));

        try
        {
            var uri = new UriBuilder(Uri.UriSchemeHttps, TelegramHost, 443, $"bot{botToken}/sendMessage").Uri;
            string combinedText = $"{title}\n{body}";
            if (combinedText.Length > 4096)
            {
                int cut = 4096;
                if (char.IsHighSurrogate(combinedText[cut - 1]))
                    cut--;
                combinedText = combinedText[..cut];
            }

            byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                chat_id = chatId,
                text = combinedText,
                disable_web_page_preview = true
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, uri);
            var content = new ByteArrayContent(payloadBytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            req.Content = content;
            using var res = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (CommunitySyncHelpers.IsRetryableHttpStatus(res.StatusCode))
                CommunitySyncHelpers.ApplyRetryAfterCooldown(res, ref _telegramCooldownUntilTicks, TimeSpan.FromSeconds(15));
            if (!res.IsSuccessStatusCode)
                return (false, $"Telegram HTTP {(int)res.StatusCode}");
            return (true, "Telegram OK");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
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
            return (false, LocFmt("pushTelegramErrorFmt", safeErr));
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
