// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Integrations/DiscordIntegrationService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Zero-dependency Discord Rich Presence (Named Pipe IPC) and
//              configurable Discord Webhook milestone/event notifications.
// -----------------------------------------------------------------------------

using System;
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services.Integrations;

/// <summary>
/// Manages local Discord Rich Presence via Named Pipe IPC and async Discord Webhook embeds.
/// </summary>
public sealed partial class DiscordIntegrationService : IDisposable
{
    // Standard Discord Rich Presence client ID for HUDnopy (user's local Discord client)
    private const string DefaultDiscordAppId = "1217492502131998750";
    private const int IpcOpHandshake = 0;
    private const int IpcOpFrame = 1;
    private const int IpcOpClose = 2;
    private const int IpcOpPing = 3;
    private const int IpcOpPong = 4;
    private const int MaxScreenshotAttachmentBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan PresenceUpdateInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan IpcWriteTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan IpcRetryCooldown = TimeSpan.FromSeconds(60);

    private static readonly FrozenSet<string> AllowedDiscordHosts = FrozenSet.ToFrozenSet(
        new[]
        {
            "discord.com",
            "ptb.discord.com",
            "canary.discord.com",
            "discordapp.com",
            "ptb.discordapp.com",
            "canary.discordapp.com"
        },
        StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"^/api(?:/v\d+)?/webhooks/\d{15,22}/[A-Za-z0-9._-]{20,}/?$", RegexOptions.CultureInvariant)]
    private static partial Regex WebhookPathRegex();

    [GeneratedRegex(@"[^A-Za-z0-9._-]+", RegexOptions.CultureInvariant)]
    private static partial Regex SafeFileNameRegex();

    private static readonly byte[] HandshakeFrame =
        BuildIpcFrame(IpcOpHandshake, JsonSerializer.Serialize(new { v = 1, client_id = DefaultDiscordAppId }));

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly EliteBgsWatchlistService _bgsWatchlist;
    private readonly HttpClient _httpClient;
    private readonly PeriodicTimer _presenceTimer;
    private readonly CancellationTokenSource _presenceLoopCts = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly SemaphoreSlim _ipcLock = new(1, 1);
    private readonly SemaphoreSlim _webhookGate = new(1, 1);
    private readonly Task _presenceLoopTask;

    private NamedPipeClientStream? _ipcPipe;
    private volatile bool _ipcHandshaked;
    private volatile string _lastPresenceFingerprint = "";
    private readonly long _sessionStartUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private long _webhookCooldownUntilTicks;
    private long _lastManualTestTicks;
    private long _ipcRetryAfterUtcTicks;
    private int _disposed;

    private volatile string _lastStatus = "";

    public string LastStatus
    {
        get => _lastStatus;
        private set => _lastStatus = value;
    }

    public bool IsIpcConnected => _ipcHandshaked && Volatile.Read(ref _ipcPipe) is { IsConnected: true };
    public event Action? StatusChanged;

    private string Loc(string key) =>
        SettingsTranslations.ForLanguage(_configService.Current.InterfaceLanguage)[key];

    private string LocFmt(string key, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, Loc(key), args);

    public int GetWebhookTestCooldownSeconds() =>
        HttpClientHeaderDefaults.GetCooldownRemainingSeconds(
            Interlocked.Read(ref _lastManualTestTicks),
            TimeSpan.FromSeconds(10),
            Interlocked.Read(ref _webhookCooldownUntilTicks));

    public Task<(bool Success, string Message)> SendTestWebhookAsync(string title, string description, CancellationToken ct = default)
    {
        if (!_configService.Current.EnableDiscord)
            return Task.FromResult((false, Loc("discordDisabledMsg")));
        int waitSeconds = GetWebhookTestCooldownSeconds();
        if (waitSeconds > 0)
            return Task.FromResult((false, LocFmt("discordWaitCooldownFmt", waitSeconds)));
        Interlocked.Exchange(ref _lastManualTestTicks, DateTimeOffset.UtcNow.UtcTicks);
        return SendWebhookAsync(title, description, colorHex: 0xFF7100, ct: ct);
    }

    public DiscordIntegrationService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents,
        EliteBgsWatchlistService bgsWatchlist)
    {
        _configService = configService;
        _fileWatcher = fileWatcher;
        _gameEvents = gameEvents;
        _bgsWatchlist = bgsWatchlist;

        _httpClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(15), allowAutoRedirect: false);

        _gameEvents.JournalEventReceived += OnJournalEventReceived;
        _bgsWatchlist.ConflictDetected += OnBgsConflictDetected;

        _lifetimeToken = _presenceLoopCts.Token;
        _presenceTimer = new PeriodicTimer(PresenceUpdateInterval);
        _presenceLoopTask = Task.Run(RunPresenceLoopAsync);
    }

    private async Task RunPresenceLoopAsync()
    {
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            await Task.Delay(2000, _lifetimeToken).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) == 0 && _configService.Current.EnableDiscord)
            {
                try
                {
                    await RefreshPresenceAsync(_lifetimeToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AppDiagnosticsLogger.Warn("Discord", $"Initial presence refresh failed: {ex.Message}");
                }
            }

            while (await _presenceTimer.WaitForNextTickAsync(_lifetimeToken).ConfigureAwait(false))
            {
                try
                {
                    await RefreshPresenceAsync(_lifetimeToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AppDiagnosticsLogger.Warn("Discord", $"Presence loop iteration failed: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown
        }
        catch (ObjectDisposedException)
        {
            // Disposed during shutdown
        }
    }

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 || gameEvent.IsHistorical || gameEvent.IsReplay || _fileWatcher.IsReplayMode)
            return;

        bool isScanEvent = gameEvent.EventType == "Scan";
        bool isScanOrganicEvent = !isScanEvent && gameEvent.EventType == "ScanOrganic";
        bool isCarrierJumpEvent = !isScanEvent && !isScanOrganicEvent &&
            gameEvent.EventType is "CarrierJumpRequest" or "CarrierJump" or "CarrierJumpCancelled";
        if (!isScanEvent && !isScanOrganicEvent && !isCarrierJumpEvent)
            return;

        if (!_configService.Current.EnableDiscord)
            return;

        if (isScanEvent)
        {
            string planetClass = JsonElementExtensions.GetStr(gameEvent.Data, "PlanetClass") ?? "";
            if (!planetClass.Equals("Earthlike body", StringComparison.OrdinalIgnoreCase))
                return;
        }
        else if (isScanOrganicEvent)
        {
            string scanType = JsonElementExtensions.GetStr(gameEvent.Data, "ScanType") ?? "";
            if (!scanType.Equals("Analyse", StringComparison.OrdinalIgnoreCase))
                return;
        }

        bool enableDiscord;
        bool hasWebhookUrl;
        bool webhookOnElw;
        bool webhookOnCarrierJump;
        bool hideLocation;
        bool hideCarrier;
        bool hideTargetsAndCmdr;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            enableDiscord = cfg.EnableDiscord;
            hasWebhookUrl = !string.IsNullOrWhiteSpace(cfg.DiscordWebhookUrl);
            webhookOnElw = cfg.DiscordWebhookOnElw;
            webhookOnCarrierJump = cfg.DiscordWebhookOnCarrierJump;
            (hideLocation, hideCarrier, hideTargetsAndCmdr, _) = CommunitySyncHelpers.CaptureGlobalPrivacyFlagsLocked(cfg);
        }
        if (!enableDiscord || !hasWebhookUrl || (isCarrierJumpEvent ? !webhookOnCarrierJump : !webhookOnElw))
            return;

        var state = _fileWatcher.State;
        string displayCmdr = hideTargetsAndCmdr
            ? StreamerPrivacyService.RedactedTag
            : HttpClientHeaderDefaults.CleanCommanderName(state.CommanderName);
        string displaySys = hideLocation ? StreamerPrivacyService.RedactedTag : state.CurrentSystem;

        if (isScanEvent)
        {
            string rawBody = JsonElementExtensions.GetStr(gameEvent.Data, "BodyName") ?? state.CurrentSystem;
            string displayBody = hideLocation ? StreamerPrivacyService.RedactedTag : rawBody;
            _ = SendWebhookAsync(
                "🌍 Earth-Like World Discovered!",
                $"**{displayCmdr}** scanned an Earth-Like World: **{displayBody}** in `{displaySys}`.",
                0x2ECC71);
        }
        else if (isScanOrganicEvent)
        {
            string species = JsonElementExtensions.GetStr(gameEvent.Data, "Species_Localised")
                ?? JsonElementExtensions.GetStr(gameEvent.Data, "Species") ?? "Organic";
            string rawBody = !string.IsNullOrWhiteSpace(state.BodyName) ? state.BodyName : state.CurrentSystem;
            string displayBody = hideLocation ? StreamerPrivacyService.RedactedTag : rawBody;
            _ = SendWebhookAsync(
                "🧬 Exobiology Species Analysed (3/3)",
                $"**{displayCmdr}** completed genetic sampling of **{species}** on **{displayBody}** (`{displaySys}`).",
                0x1ABC9C);
        }
        else
        {
            string carrierName = !hideCarrier && state.Carrier is { } fc && !string.IsNullOrWhiteSpace(fc.Name)
                ? $"{fc.Name} [{fc.Callsign}]"
                : "Fleet Carrier";

            bool maskCarrierLoc = hideLocation || hideCarrier;
            if (gameEvent.EventType == "CarrierJumpCancelled")
            {
                string cancelSys = maskCarrierLoc ? StreamerPrivacyService.RedactedTag : displaySys;
                _ = SendWebhookAsync(
                    "🚫 Fleet Carrier Jump Cancelled",
                    $"**{carrierName}** jump cancelled in `{cancelSys}` (CMDR {displayCmdr}).",
                    0x95A5A6);
                return;
            }

            string dest = JsonElementExtensions.GetStr(gameEvent.Data, "SystemName")
                ?? JsonElementExtensions.GetStr(gameEvent.Data, "StarSystem") ?? "";
            if (!string.IsNullOrWhiteSpace(dest))
            {
                string countdown = "";
                if (gameEvent.EventType == "CarrierJumpRequest")
                {
                    string depRaw = JsonElementExtensions.GetStr(gameEvent.Data, "DepartureTime") ?? "";
                    if (DateTimeOffset.TryParse(depRaw, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var depUtc))
                    {
                        long unix = depUtc.ToUnixTimeSeconds();
                        countdown = $"\n⏱ Departure: <t:{unix}:R> (<t:{unix}:t>)";
                    }
                }
                string title = gameEvent.EventType == "CarrierJumpRequest"
                    ? "🚢 Fleet Carrier Jump Scheduled"
                    : "🚢 Fleet Carrier Arrived";
                string origin = maskCarrierLoc
                    ? StreamerPrivacyService.RedactedTag
                    : (!string.IsNullOrWhiteSpace(state.Carrier?.System) ? state.Carrier.System : state.CurrentSystem);
                string destFormatted = maskCarrierLoc
                    ? $"**{StreamerPrivacyService.RedactedTag}**"
                    : $"**[{dest}]({CommunitySyncService.BuildInaraDeepLink("system", dest)})**";
                _ = SendWebhookAsync(
                    title,
                    $"**{carrierName}**\n`{origin}` → {destFormatted}{countdown}\nCMDR {displayCmdr}",
                    0xFF7100);
            }
        }
    }

    private void OnBgsConflictDetected(EliteBgsFactionWatchItem item)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var cfg = _configService.Current;
        if (!cfg.EnableDiscord || !cfg.DiscordWebhookOnBgsAlert || string.IsNullOrWhiteSpace(cfg.DiscordWebhookUrl))
            return;

        var (hideLocation, _, _) = GetGlobalPrivacyFlags();
        string displaySys = hideLocation ? StreamerPrivacyService.RedactedTag : item.SystemName;
        string states = string.Join(" / ", new[] { item.State, item.ActiveStates, item.PendingStates }
            .Where(static s => !string.IsNullOrWhiteSpace(s) && !s.Equals("None", StringComparison.OrdinalIgnoreCase)));
        _ = SendWebhookAsync(
            "⚔️ EliteBGS Conflict Alert",
            $"**{item.FactionName}** in `{displaySys}` ({item.InfluenceDisplay}) — **{states}**",
            0xE74C3C);
    }

    /// <summary>
    /// Returns true only for the official Discord webhook hostnames.
    /// </summary>
    internal static bool IsDiscordHost(string host) =>
        AllowedDiscordHosts.Contains(host);

    internal static string ClampText(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
            return "";
        if (value.Length <= maxLength)
            return value;
        int cut = Math.Max(0, maxLength);
        if (cut > 0 && char.IsHighSurrogate(value[cut - 1]))
            cut--;
        return value[..cut];
    }

    internal static string ClampPresenceField(string? value, int maxLength = 128)
    {
        string trimmed = (value ?? "").Trim();
        if (trimmed.Length == 0)
            return "--";
        if (trimmed.Length == 1)
            return trimmed + " ";
        if (trimmed.Length <= maxLength)
            return trimmed;
        int cut = Math.Max(0, maxLength - 1);
        if (cut > 0 && char.IsHighSurrogate(trimmed[cut - 1]))
            cut--;
        return trimmed[..cut] + "…";
    }

    internal static string SanitizeAttachmentFileName(string? fileName)
    {
        string name = Path.GetFileName((fileName ?? "").Trim());
        string cleaned = SafeFileNameRegex().Replace(name, "_").Trim('.', '_');
        if (string.IsNullOrWhiteSpace(cleaned))
            return "hudnopy_cockpit.jpg";
        if (cleaned.Length <= 64)
            return cleaned;

        string ext = Path.GetExtension(cleaned);
        if (ext.Length > 0 && ext.Length <= 8)
        {
            string stem = cleaned[..^ext.Length];
            int maxStemLen = Math.Max(1, 64 - ext.Length);
            return $"{ClampText(stem, maxStemLen)}{ext}";
        }
        return ClampText(cleaned, 64);
    }

    /// <summary>
    /// Sends a formatted Discord embed to the configured webhook URL.
    /// </summary>
    public Task<(bool Success, string Message)> SendWebhookAsync(
        string title,
        string description,
        int colorHex = 0xFF7100,
        CancellationToken ct = default)
    {
        string safeTitle = ClampText(title, 256);
        string safeDesc = ClampText(description, 4096);
        int safeColor = colorHex & 0xFFFFFF;

        return PostWebhookCoreAsync(() =>
        {
            var payload = new
            {
                username = "HUDnopy Telemetry",
                allowed_mentions = new { parse = Array.Empty<string>() },
                embeds = new[]
                {
                    new
                    {
                        title = safeTitle,
                        description = safeDesc,
                        color = safeColor,
                        timestamp = DateTimeOffset.UtcNow.ToString("O"),
                        footer = new { text = $"{HttpClientHeaderDefaults.ProductName} v{HttpClientHeaderDefaults.ProductVersion} · Elite Dangerous" }
                    }
                }
            };
            var jsonContent = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload));
            jsonContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            return jsonContent;
        }, "Discord Webhook", ct);
    }

    /// <summary>
    /// Sends a formatted Discord embed with an attached JPEG screenshot via multipart/form-data.
    /// </summary>
    public Task<(bool Success, string Message)> SendWebhookWithImageAsync(
        string title,
        string description,
        byte[] jpegBytes,
        string fileName = "hudnopy_cockpit.jpg",
        int colorHex = 0xFF7100,
        CancellationToken ct = default)
    {
        if (jpegBytes is null || jpegBytes.Length == 0)
            return Task.FromResult((false, Loc("discordEmptyScreenshotMsg")));
        if (jpegBytes.Length > MaxScreenshotAttachmentBytes)
            return Task.FromResult((false, Loc("discordScreenshotTooLargeMsg")));

        string safeTitle = ClampText(title, 256);
        string safeDesc = ClampText(description, 4096);
        string safeFile = SanitizeAttachmentFileName(fileName);
        int safeColor = colorHex & 0xFFFFFF;

        return PostWebhookCoreAsync(() =>
        {
            var payload = new
            {
                username = "HUDnopy Telemetry",
                allowed_mentions = new { parse = Array.Empty<string>() },
                embeds = new[]
                {
                    new
                    {
                        title = safeTitle,
                        description = safeDesc,
                        color = safeColor,
                        image = new { url = $"attachment://{safeFile}" },
                        timestamp = DateTimeOffset.UtcNow.ToString("O"),
                        footer = new { text = $"{HttpClientHeaderDefaults.ProductName} v{HttpClientHeaderDefaults.ProductVersion} · Elite Dangerous" }
                    }
                }
            };

            var form = new MultipartFormDataContent();
            var payloadContent = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload));
            payloadContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            form.Add(payloadContent, "payload_json");
            var imgContent = new ByteArrayContent(jpegBytes);
            string mediaType = safeFile.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
            imgContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
            form.Add(imgContent, "files[0]", safeFile);
            return form;
        }, "Discord screenshot", ct);
    }

    private async Task<(bool Success, string Message)> PostWebhookCoreAsync(
        Func<HttpContent> buildContent,
        string label,
        CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Discord service disposed.");

        bool enabledInitial;
        string url;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            enabledInitial = cfg.EnableDiscord;
            url = (cfg.DiscordWebhookUrl ?? "").Trim();
        }
        if (!enabledInitial)
            return (false, Loc("discordDisabledMsg"));

        if (!IsValidDiscordWebhookUrl(url, out var uri))
            return (false, Loc("discordInvalidWebhookMsg"));

        CancellationTokenSource? linkedCts = null;
        bool gateAcquired = false;
        bool notifyStatus = false;
        try
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            CancellationToken effectiveCt = linkedCts.Token;

            await _webhookGate.WaitAsync(effectiveCt).ConfigureAwait(false);
            gateAcquired = true;

            if (Volatile.Read(ref _disposed) != 0)
                return (false, "Discord service disposed.");
            bool enabledAfterGate;
            lock (ConfigService.StateSyncRoot)
                enabledAfterGate = _configService.Current.EnableDiscord;
            if (!enabledAfterGate)
                return (false, Loc("discordDisabledMsg"));

            long cooldownTicks = Interlocked.Read(ref _webhookCooldownUntilTicks);
            long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
            if (cooldownTicks > nowTicks)
            {
                TimeSpan wait = TimeSpan.FromTicks(cooldownTicks - nowTicks);
                if (wait > TimeSpan.FromSeconds(15))
                {
                    LastStatus = LocFmt("discordWebhookRateLimitedFmt", label, (int)Math.Ceiling(wait.TotalSeconds));
                    notifyStatus = true;
                    return (false, LastStatus);
                }
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, effectiveCt).ConfigureAwait(false);
            }

            bool enabledNow;
            string currentUrl;
            lock (ConfigService.StateSyncRoot)
            {
                enabledNow = _configService.Current.EnableDiscord;
                currentUrl = (_configService.Current.DiscordWebhookUrl ?? "").Trim();
            }
            if (!enabledNow)
                return (false, Loc("discordDisabledMsg"));
            if (!IsValidDiscordWebhookUrl(currentUrl, out uri))
                return (false, Loc("discordInvalidWebhookMsg"));

            using HttpContent content = buildContent();
            using var resp = await HttpClientHeaderDefaults.PostHeadersReadAsync(_httpClient, uri, content, effectiveCt).ConfigureAwait(false);
            if (CommunitySyncHelpers.IsRetryableHttpStatus(resp.StatusCode))
            {
                TimeSpan retry = HttpClientHeaderDefaults.TryGetRetryAfterDelay(resp, TimeSpan.FromMinutes(2))
                    ?? TimeSpan.FromSeconds(5);
                CommunitySyncHelpers.ExtendCooldownUntil(ref _webhookCooldownUntilTicks, DateTimeOffset.UtcNow.Add(retry).UtcTicks);
            }

            if (!resp.IsSuccessStatusCode)
            {
                LastStatus = $"{label} HTTP {(int)resp.StatusCode}";
                notifyStatus = true;
                return (false, LastStatus);
            }

            LastStatus = LocFmt("discordWebhookSentFmt", label, DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
            notifyStatus = true;
            return (true, LastStatus);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, Loc("discordWebhookCancelledMsg"));
        }
        catch (ObjectDisposedException)
        {
            return (false, "Discord service disposed.");
        }
        catch (Exception ex)
        {
            LastStatus = LocFmt("discordWebhookErrorFmt", label, AppDiagnosticsLogger.SanitizeText(ex.Message));
            AppDiagnosticsLogger.Warn("Discord", LastStatus);
            notifyStatus = true;
            return (false, LastStatus);
        }
        finally
        {
            if (gateAcquired)
            {
                try { _webhookGate.Release(); } catch (ObjectDisposedException) { }
            }
            linkedCts?.Dispose();
            if (notifyStatus)
                RaiseStatusChanged();
        }
    }

    private void RaiseStatusChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        foreach (var handler in Delegate.EnumerateInvocationList(StatusChanged))
        {
            try
            {
                handler.Invoke();
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("Discord", $"StatusChanged handler failed: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
            }
        }
    }

    /// <summary>
    /// Updates Discord Rich Presence over the local Discord IPC Named Pipe when enabled.
    /// </summary>
    public async Task RefreshPresenceAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (!_configService.Current.EnableDiscord)
        {
            if (Volatile.Read(ref _ipcPipe) is not null || _ipcHandshaked)
                DisconnectIpc();
            return;
        }

        if (_fileWatcher.IsReplayMode)
            return;

        var (hideLocation, hideCarrier, hideTargetsAndCmdr) = GetGlobalPrivacyFlags();
        var state = _fileWatcher.State;
        var (details, statusLine) = BuildPresenceText(state, hideLocation, hideTargetsAndCmdr, hideCarrier);
        string fingerprint = $"{details}|{statusLine}";
        if (fingerprint == _lastPresenceFingerprint && _ipcHandshaked && Volatile.Read(ref _ipcPipe) is { IsConnected: true })
            return;

        CancellationTokenSource? linkedCts = null;
        bool acquired = false;
        bool notifyStatus = false;
        try
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            CancellationToken effectiveCt = linkedCts.Token;

            acquired = await _ipcLock.WaitAsync(0, effectiveCt).ConfigureAwait(false);
            if (!acquired)
                return;

            if (Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableDiscord || _fileWatcher.IsReplayMode)
            {
                DisconnectIpcLocked();
                return;
            }

            if (!await EnsureIpcConnectedAsync(effectiveCt).ConfigureAwait(false))
                return;

            var pipe = Volatile.Read(ref _ipcPipe);
            if (pipe is null || !_configService.Current.EnableDiscord || Volatile.Read(ref _disposed) != 0)
            {
                DisconnectIpcLocked();
                return;
            }

            var cmd = new
            {
                cmd = "SET_ACTIVITY",
                args = new
                {
                    pid = Environment.ProcessId,
                    activity = new
                    {
                        details,
                        state = statusLine,
                        timestamps = new { start = _sessionStartUnix }
                    }
                },
                nonce = Guid.NewGuid().ToString("N")
            };

            byte[] frame = BuildIpcFrame(IpcOpFrame, JsonSerializer.Serialize(cmd));
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(effectiveCt);
            writeCts.CancelAfter(IpcWriteTimeout);
            await pipe.WriteAsync(frame, writeCts.Token).ConfigureAwait(false);
            await pipe.FlushAsync(writeCts.Token).ConfigureAwait(false);
            if (!await DrainIpcResponseAsync(pipe, effectiveCt).ConfigureAwait(false) ||
                Volatile.Read(ref _disposed) != 0 ||
                !_configService.Current.EnableDiscord)
            {
                DisconnectIpcLocked();
                return;
            }

            _lastPresenceFingerprint = fingerprint;
            LastStatus = $"Discord RPC: {details}";
            notifyStatus = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (acquired)
                DisconnectIpcLocked();
            throw;
        }
        catch (OperationCanceledException)
        {
            if (acquired)
                DisconnectIpcLocked();
        }
        catch (ObjectDisposedException)
        {
            if (acquired)
                DisconnectIpcLocked();
        }
        catch
        {
            if (acquired)
                DisconnectIpcLocked();
        }
        finally
        {
            if (acquired)
            {
                try { _ipcLock.Release(); } catch (ObjectDisposedException) { }
            }
            linkedCts?.Dispose();
            if (notifyStatus)
                RaiseStatusChanged();
        }
    }

    private (bool HideLocation, bool HideCarrier, bool HideTargetsAndCmdr) GetGlobalPrivacyFlags()
    {
        var (hideLoc, hideCarrier, hideCmdr, _) = CommunitySyncHelpers.CaptureGlobalPrivacyFlags(_configService);
        return (hideLoc, hideCarrier, hideCmdr);
    }

    internal static (string Details, string State) BuildPresenceText(ShipState state) =>
        BuildPresenceText(state, hideLocation: false, hideTargetsAndCmdr: false, hideCarrier: false);

    internal static (string Details, string State) BuildPresenceText(
        ShipState state,
        bool hideLocation,
        bool hideTargetsAndCmdr,
        bool hideCarrier = false)
    {
        string sys = !hideLocation && HttpClientHeaderDefaults.IsValidSystemName(state.CurrentSystem)
            ? state.CurrentSystem
            : "Deep Space";
        string ship = string.IsNullOrWhiteSpace(state.ShipType) || state.ShipType == "---"
            ? "HUDnopy"
            : state.ShipType;
        string shipLine = !hideTargetsAndCmdr && !string.IsNullOrWhiteSpace(state.ShipName) && state.ShipName != "---"
            ? $"Ship: {ship} · {state.ShipName}"
            : $"Ship: {ship}";

        string activity;
        if (state.Docked && !string.IsNullOrWhiteSpace(state.StationName))
        {
            bool isCarrierStation = hideCarrier &&
                ((state.Carrier is { } fc &&
                  !string.IsNullOrWhiteSpace(fc.Callsign) &&
                  state.StationName.Contains(fc.Callsign, StringComparison.OrdinalIgnoreCase)) ||
                 GalpediaService.IsFleetCarrierName(state.StationName));
            activity = (hideLocation || isCarrierStation) ? "Docked at Station" : $"Docked at {state.StationName}";
        }
        else if (state.ExobiologyTracker is { SamplesCollected: > 0 } exo)
        {
            activity = $"Exobiology: {exo.Species} ({exo.SamplesCollected}/3)";
        }
        else if (state.OnFoot)
        {
            activity = $"On Foot in {sys}";
        }
        else if (state.InSRV)
        {
            string srvLoc = hideLocation ? sys : (!string.IsNullOrWhiteSpace(state.BodyName) ? state.BodyName : sys);
            activity = $"SRV on {srvLoc}";
        }
        else if (state.CombatSession.TotalKills > 0 && state.HardpointsDeployed)
        {
            activity = $"Combat in {sys} ({state.CombatSession.TotalKills} kills)";
        }
        else if (state.MiningSession.TotalRefinedTons > 0 && state.CargoScoopDeployed)
        {
            activity = $"Mining in {sys} ({state.MiningSession.TotalRefinedTons}t)";
        }
        else if (state.NavRoute.Count > 1)
        {
            string dest = hideLocation ? StreamerPrivacyService.RedactedTag : state.NavRoute[^1].StarSystem;
            activity = $"En route to {dest} ({state.NavRoute.Count - 1} jumps)";
        }
        else if (state.Supercruise)
        {
            activity = $"Supercruise in {sys}";
        }
        else
        {
            activity = $"Flying in {sys}";
        }

        return (ClampPresenceField(activity), ClampPresenceField(shipLine));
    }

    /// <summary>
    /// Encodes a Discord IPC binary frame: [4-byte little-endian opcode][4-byte little-endian length][UTF-8 JSON payload].
    /// </summary>
    internal static byte[] BuildIpcFrame(int opCode, string jsonPayload)
    {
        int byteCount = Encoding.UTF8.GetByteCount(jsonPayload);
        byte[] frame = new byte[8 + byteCount];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), opCode);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4, 4), byteCount);
        Encoding.UTF8.GetBytes(jsonPayload, frame.AsSpan(8));
        return frame;
    }

    internal static bool IsValidDiscordWebhookUrl(string url, out Uri uri)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out uri!) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !IsDiscordHost(uri.Host))
            return false;

        return WebhookPathRegex().IsMatch(uri.AbsolutePath);
    }

    private async Task<bool> EnsureIpcConnectedAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableDiscord)
            return false;

        if (_ipcPipe is { IsConnected: true } && _ipcHandshaked)
            return true;

        DisconnectIpcLocked();

        if (Interlocked.Read(ref _ipcRetryAfterUtcTicks) > DateTimeOffset.UtcNow.UtcTicks)
            return false;

        for (int i = 0; i < 10; i++)
        {
            if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableDiscord)
                return false;

            NamedPipeClientStream? pipe = null;
            try
            {
                pipe = new NamedPipeClientStream(".", $"discord-ipc-{i}", PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(150, ct).ConfigureAwait(false);

                using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                writeCts.CancelAfter(IpcWriteTimeout);
                await pipe.WriteAsync(HandshakeFrame, writeCts.Token).ConfigureAwait(false);
                await pipe.FlushAsync(writeCts.Token).ConfigureAwait(false);
                if (!await DrainIpcResponseAsync(pipe, ct).ConfigureAwait(false))
                {
                    try { pipe.Dispose(); } catch { }
                    continue;
                }

                if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested || !_configService.Current.EnableDiscord)
                {
                    try { pipe.Dispose(); } catch { }
                    return false;
                }

                Volatile.Write(ref _ipcPipe, pipe);
                _ipcHandshaked = true;
                Interlocked.Exchange(ref _ipcRetryAfterUtcTicks, 0L);
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                try { pipe?.Dispose(); } catch { }
                return false;
            }
            catch
            {
                try { pipe?.Dispose(); } catch { }
                // Try next discord-ipc slot.
            }
        }

        Interlocked.Exchange(ref _ipcRetryAfterUtcTicks, DateTimeOffset.UtcNow.Add(IpcRetryCooldown).UtcTicks);
        return false;
    }

    internal static async Task<bool> DrainIpcResponseAsync(Stream pipe, CancellationToken ct)
    {
        try
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(250);
            byte[] header = new byte[8];

            for (int frames = 0; frames < 4; frames++)
            {
                await pipe.ReadExactlyAsync(header.AsMemory(0, 8), readCts.Token).ConfigureAwait(false);
                int opCode = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
                int len = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
                if (opCode == IpcOpClose || len < 0 || len > 65536)
                    return false;

                byte[] payload = len > 0 ? new byte[len] : Array.Empty<byte>();
                if (len > 0)
                    await pipe.ReadExactlyAsync(payload.AsMemory(0, len), readCts.Token).ConfigureAwait(false);

                if (opCode == IpcOpPing)
                {
                    byte[] pong = new byte[8 + payload.Length];
                    BinaryPrimitives.WriteInt32LittleEndian(pong.AsSpan(0, 4), IpcOpPong);
                    BinaryPrimitives.WriteInt32LittleEndian(pong.AsSpan(4, 4), payload.Length);
                    if (payload.Length > 0)
                        Buffer.BlockCopy(payload, 0, pong, 8, payload.Length);
                    await pipe.WriteAsync(pong, readCts.Token).ConfigureAwait(false);
                    await pipe.FlushAsync(readCts.Token).ConfigureAwait(false);
                    continue;
                }

                if (payload.Length > 0 && TryIsErrorIpcPayload(payload))
                    return false;

                return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryIsErrorIpcPayload(byte[] payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("evt", out var evt) &&
                evt.ValueKind == JsonValueKind.String &&
                string.Equals(evt.GetString(), "ERROR", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        catch
        {
            // Non-JSON payload is ignored.
        }
        return false;
    }

    private void DisconnectIpcLocked()
    {
        _ipcHandshaked = false;
        _lastPresenceFingerprint = "";
        var pipe = Interlocked.Exchange(ref _ipcPipe, null);
        try { pipe?.Dispose(); } catch { }
    }

    public void DisconnectIpc()
    {
        bool acquired = false;
        try
        {
            acquired = _ipcLock.Wait(TimeSpan.FromMilliseconds(1500));
            if (acquired)
                DisconnectIpcLocked();
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            if (acquired)
            {
                try { _ipcLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        _bgsWatchlist.ConflictDetected -= OnBgsConflictDetected;
        try { _presenceLoopCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _presenceTimer.Dispose(); } catch { }
        try { _presenceLoopTask.Wait(TimeSpan.FromMilliseconds(250)); } catch { }
        DisconnectIpc();
        _httpClient.Dispose();
        try { _presenceLoopCts.Dispose(); } catch { }
    }
}
