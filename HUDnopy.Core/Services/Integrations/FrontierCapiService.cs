// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Integrations/FrontierCapiService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Frontier Companion API (cAPI) client with OAuth 2.0 + PKCE and Windows DPAPI token storage.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Abstractions;
using HUDnopy.Localization;
using HUDnopy.Models;
using static HUDnopy.Services.JsonElementExtensions;

namespace HUDnopy.Services;

/// <summary>
/// Frontier Companion API (cAPI) client with OAuth 2.0 + PKCE and Windows DPAPI token storage.
/// </summary>
public sealed class FrontierCapiService : IDisposable
{
    public const string DefaultClientId = "77f5fc55-aefa-491d-94c0-b0b4aea27552";
    // Frontier only allows https:// redirect_uri values. This static GitHub Pages relay
    // (docs/callback.html) forwards code + state to local loopback http://127.0.0.1:{port}/callback.
    public static string PublicRedirectUri => HttpClientHeaderDefaults.FrontierCallbackUrl;
    private const string AuthBaseUrl = "https://auth.frontierstore.net";
    private const string CapiBaseUrl = "https://companion.orerve.net";
    private static readonly TimeSpan AutoSyncCooldown = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ManualSyncCooldown = TimeSpan.FromSeconds(60);

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly HttpClient _httpClient;
    private readonly string _tokenFilePath;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly SemaphoreSlim _tokenRefreshLock = new(1, 1);
    private readonly Lock _tokenStateLock = new();
    private readonly Lock _tokenIoLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _lifetimeToken;

    private volatile CapiTokenStore? _tokens;
    private volatile string _lastStatus = "";
    private long _lastAutoSyncTicks;
    private long _lastManualSyncTicks;
    private long _maintenanceUntilTicks;
    private long _authEpoch;
    private int _authorizing;
    private int _disposed;
    private volatile bool _hasSyncedFleetCarrier;

    public bool IsConnected => _tokens is { } t && !string.IsNullOrWhiteSpace(t.RefreshToken);
    public bool HasSyncedFleetCarrier => _hasSyncedFleetCarrier;
    public string LastStatus { get => _lastStatus; private set => _lastStatus = value; }
    public event Action? StatusChanged;

    private sealed class CapiTokenStore
    {
        public string AccessToken { get; set; } = "";
        public string RefreshToken { get; set; } = "";
        public DateTimeOffset ExpiresAtUtc { get; set; }
    }

    public FrontierCapiService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents)
    {
        _configService = configService;
        _fileWatcher = fileWatcher;
        _gameEvents = gameEvents;
        _lifetimeToken = _disposeCts.Token;
        _httpClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(20), allowAutoRedirect: false);
        _tokenFilePath = HttpClientHeaderDefaults.GetLocalDataPath("frontier_capi.dat");

        LoadTokensFromDisk();
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
    }

    private string CapiLoc(string key)
    {
        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;
        return SettingsTranslations.ForLanguage(lang)[key];
    }

    private string CapiLocFmt(string key, params object[] args)
    {
        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;
        return string.Format(LanguageCatalog.GetCulture(lang), SettingsTranslations.ForLanguage(lang)[key], args);
    }

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var cfg = _configService.Current;
        if (!cfg.EnableFrontierCapi || !IsConnected)
            return;

        // Startup sync is orchestrated once by TriggerStartupIntegrationsSyncAsync (avoids double-firing with historical LoadGame)
        if (gameEvent.IsHistorical || gameEvent.IsReplay || _fileWatcher.IsReplayMode)
            return;

        bool needsCarrierRetry = !_hasSyncedFleetCarrier;
        long lastAutoTicks = Interlocked.Read(ref _lastAutoSyncTicks);
        if (gameEvent.EventType is "LoadGame" or "Docked" &&
            (needsCarrierRetry || DateTimeOffset.UtcNow.UtcTicks - lastAutoTicks >= AutoSyncCooldown.Ticks))
        {
            bool includeDocked = gameEvent.EventType == "Docked";
            _ = Task.Run(async () =>
            {
                try
                {
                    if (Volatile.Read(ref _disposed) != 0)
                        return;

                    await SyncAllAsync(includeDockedEndpoints: includeDocked, ct: CancellationToken.None, bypassCooldown: needsCarrierRetry).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && ex is not ObjectDisposedException)
                {
                    AppDiagnosticsLogger.ExternalFailure("FrontierCapi", "Auto-sync failed", ex);
                }
            });
        }
    }

    // =========================================================================
    // OAuth 2.0 + PKCE (S256) + Loopback RFC 8252
    // =========================================================================

    public string GetEffectiveClientId()
    {
        string raw;
        lock (ConfigService.StateSyncRoot)
            raw = _configService.Current.FrontierCapiClientId ?? "";
        string custom = raw.Trim();
        return Guid.TryParse(custom, out _) ? custom : DefaultClientId;
    }

    public async Task<(bool Success, string Message)> AuthorizeAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Frontier cAPI service disposed.");

        bool enabled;
        string rawClientId;
        int rawPort;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            enabled = cfg.EnableFrontierCapi;
            rawClientId = cfg.FrontierCapiClientId ?? "";
            rawPort = cfg.FrontierCapiCallbackPort;
        }
        if (!enabled)
            return (false, CapiLoc("capiDisabledMsg"));
        if (Interlocked.CompareExchange(ref _authorizing, 1, 0) != 0)
            return (false, CapiLoc("capiAuthInProgressMsg"));

        try
        {
            long authEpochAtStart = Interlocked.Read(ref _authEpoch);
            string trimmedClientId = rawClientId.Trim();
            string clientId = Guid.TryParse(trimmedClientId, out _) ? trimmedClientId : DefaultClientId;

            int port = Math.Clamp(rawPort, 1024, 65535);
            string redirectUri = PublicRedirectUri;
            string listenerPrefix = $"http://127.0.0.1:{port}/callback/";

            string codeVerifier = GenerateBase64UrlRandom(64);
            string codeChallenge = Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));
            // The port is prefixed to state so callback.html knows which loopback port to forward to.
            string stateToken = $"{port}.{GenerateBase64UrlRandom(24)}";

            string authUrl =
                $"{AuthBaseUrl}/auth?response_type=code" +
                $"&audience=frontier" +
                $"&scope=auth%20capi" +
                $"&client_id={Uri.EscapeDataString(clientId)}" +
                $"&code_challenge={Uri.EscapeDataString(codeChallenge)}" +
                $"&code_challenge_method=S256" +
                $"&state={Uri.EscapeDataString(stateToken)}" +
                $"&redirect_uri={Uri.EscapeDataString(redirectUri)}";

            using var listener = new HttpListener();
            try
            {
                listener.Prefixes.Add(listenerPrefix);
                listener.Start();
            }
            catch (Exception ex)
            {
                return (false, CapiLocFmt("capiLoopbackPortErrorFmt", port, AppDiagnosticsLogger.SanitizeText(ex.Message)));
            }

            UpdateStatus(CapiLoc("capiWaitingBrowserMsg"));
            try
            {
                Process.Start(new ProcessStartInfo { FileName = authUrl, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                return (false, CapiLocFmt("capiOpenBrowserErrorFmt", AppDiagnosticsLogger.SanitizeText(ex.Message)));
            }

            string? receivedCode = null;
            string? receivedState = null;
            string? receivedError = null;
            CancellationTokenSource timeoutCts;
            try
            {
                timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            }
            catch (ObjectDisposedException)
            {
                return (false, "Frontier cAPI service disposed.");
            }

            using (timeoutCts)
            {
                timeoutCts.CancelAfter(TimeSpan.FromMinutes(3));
                // Hoist timeout task outside loop so repeated local probes don't accumulate timer registrations.
                Task timeoutTask = Task.Delay(Timeout.Infinite, timeoutCts.Token);

                try
                {
                    while (true)
                    {
                        var contextTask = listener.GetContextAsync();
                        var completed = await Task.WhenAny(contextTask, timeoutTask).ConfigureAwait(false);
                        if (completed != contextTask)
                        {
                            _ = contextTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                            if (ct.IsCancellationRequested || _lifetimeToken.IsCancellationRequested)
                                return (false, CapiLoc("capiAuthCancelledMsg"));
                            return (false, CapiLoc("capiAuthTimeoutMsg"));
                        }

                        var context = await contextTask.ConfigureAwait(false);
                        string reqPath = context.Request.Url?.AbsolutePath ?? "";
                        if (!reqPath.StartsWith("/callback", StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(context.Request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
                        {
                            try
                            {
                                context.Response.StatusCode = 404;
                                context.Response.Close();
                            }
                            catch (Exception ex) when (ex is HttpListenerException or IOException)
                            {
                            }
                            continue;
                        }

                        string? qCode = context.Request.QueryString["code"];
                        string? qState = context.Request.QueryString["state"];
                        string? qError = context.Request.QueryString["error"];

                        bool stateMatches = FixedTimeEqualsUtf8(qState, stateToken);
                        if (!stateMatches)
                        {
                            try
                            {
                                string invTitle = WebUtility.HtmlEncode(CapiLoc("capiOAuthInvalidTitle"));
                                string invBody = WebUtility.HtmlEncode(CapiLoc("capiOAuthInvalidStateBody"));
                                byte[] rejectBuf = Encoding.UTF8.GetBytes($"<html><body style='background:#080a0e;color:#ff5555;font-family:sans-serif;padding:32px'><h2>{invTitle}</h2><p>{invBody}</p></body></html>");
                                context.Response.StatusCode = 400;
                                context.Response.ContentType = "text/html; charset=utf-8";
                                context.Response.ContentLength64 = rejectBuf.Length;
                                await context.Response.OutputStream.WriteAsync(rejectBuf, timeoutCts.Token).ConfigureAwait(false);
                                context.Response.Close();
                            }
                            catch (Exception ex) when (ex is HttpListenerException or IOException)
                            {
                                // Ignore aborted local probe connections without breaking the OAuth wait loop.
                            }
                            continue;
                        }

                        receivedCode = qCode;
                        receivedState = qState;
                        receivedError = qError;

                        bool callbackValid = string.IsNullOrWhiteSpace(receivedError) &&
                                             !string.IsNullOrWhiteSpace(receivedCode);

                        string html = callbackValid
                            ? $"<html><body style='background:#080a0e;color:#ff7100;font-family:sans-serif;padding:32px'><h2>{WebUtility.HtmlEncode(CapiLoc("capiOAuthSuccessTitle"))}</h2><p>{WebUtility.HtmlEncode(CapiLoc("capiOAuthSuccessBody"))}</p></body></html>"
                            : $"<html><body style='background:#080a0e;color:#ff5555;font-family:sans-serif;padding:32px'><h2>{WebUtility.HtmlEncode(CapiLoc("capiOAuthCancelledTitle"))}</h2><p>{WebUtility.HtmlEncode(CapiLoc("capiOAuthInvalidCodeBody"))}</p></body></html>";
                        try
                        {
                            byte[] buf = Encoding.UTF8.GetBytes(html);
                            context.Response.StatusCode = callbackValid ? 200 : 400;
                            context.Response.ContentType = "text/html; charset=utf-8";
                            context.Response.ContentLength64 = buf.Length;
                            await context.Response.OutputStream.WriteAsync(buf, timeoutCts.Token).ConfigureAwait(false);
                            context.Response.Close();
                        }
                        catch (Exception ex) when (ex is HttpListenerException or IOException)
                        {
                        }
                        break;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested || _lifetimeToken.IsCancellationRequested)
                {
                    return (false, CapiLoc("capiAuthCancelledMsg"));
                }
                catch (Exception ex)
                {
                    return (false, CapiLocFmt("capiReceiveErrorFmt", AppDiagnosticsLogger.SanitizeText(ex.Message)));
                }
                finally
                {
                    try { listener.Stop(); } catch { }
                }

                if (!string.IsNullOrWhiteSpace(receivedError))
                {
                    string safeErr = AppDiagnosticsLogger.SanitizeText(receivedError);
                    if (safeErr.Length > 128)
                        safeErr = safeErr[..128];
                    return (false, CapiLocFmt("capiFrontierErrorFmt", safeErr));
                }
                if (string.IsNullOrWhiteSpace(receivedCode) || !FixedTimeEqualsUtf8(receivedState, stateToken))
                    return (false, CapiLoc("capiInvalidCodeMsg"));

                // Exchange authorization code for access_token + refresh_token
                try
                {
                    using var form = new FormUrlEncodedContent(new[]
                    {
                        new KeyValuePair<string, string>("grant_type", "authorization_code"),
                        new KeyValuePair<string, string>("client_id", clientId),
                        new KeyValuePair<string, string>("code", receivedCode),
                        new KeyValuePair<string, string>("code_verifier", codeVerifier),
                        new KeyValuePair<string, string>("redirect_uri", redirectUri)
                    });

                    using var resp = await _httpClient.PostHeadersReadAsync($"{AuthBaseUrl}/token", form, timeoutCts.Token).ConfigureAwait(false);
                    string body = await HttpClientHeaderDefaults.ReadBoundedStringAsync(resp.Content, 1024 * 1024, timeoutCts.Token).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                        return (false, $"Token Frontier HTTP {(int)resp.StatusCode}");

                    bool saved;
                    bool persistedToDisk;
                    await _tokenRefreshLock.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                    try
                    {
                        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Read(ref _authEpoch) != authEpochAtStart)
                            return (false, CapiLoc("capiDisconnectedDuringAuthMsg"));
                        saved = ParseAndSaveTokens(body, authEpochAtStart, allowFallbackRefreshToken: false, out persistedToDisk);
                        if (saved)
                            _hasSyncedFleetCarrier = false;
                    }
                    finally
                    {
                        try { _tokenRefreshLock.Release(); } catch (ObjectDisposedException) { }
                    }
                    if (!saved)
                        return (false, CapiLoc("capiInvalidTokenMsg"));
                    if (Volatile.Read(ref _disposed) != 0 || Interlocked.Read(ref _authEpoch) != authEpochAtStart)
                        return (false, CapiLoc("capiDisconnectedDuringAuthMsg"));

                    string encLabel = OperatingSystem.IsWindows() ? "DPAPI" : "AES-256-GCM";
                    string authStatus = persistedToDisk
                        ? CapiLocFmt("capiConnectedEncryptedFmt", encLabel)
                        : CapiLoc("capiConnectedMemoryOnlyMsg");
                    UpdateStatus(authStatus);
                }
                catch (Exception ex)
                {
                    return (false, CapiLocFmt("capiTokenErrorFmt", AppDiagnosticsLogger.SanitizeText(ex.Message)));
                }
            }

            return (true, LastStatus);
        }
        finally
        {
            Interlocked.Exchange(ref _authorizing, 0);
        }
    }

    private static bool FixedTimeEqualsUtf8(string? left, string? right)
    {
        if (left is null || right is null)
            return false;
        byte[] a = Encoding.UTF8.GetBytes(left);
        byte[] b = Encoding.UTF8.GetBytes(right);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    public void Disconnect()
    {
        Interlocked.Increment(ref _authEpoch);
        lock (_tokenIoLock)
        {
            lock (_tokenStateLock)
            {
                _tokens = null;
                _hasSyncedFleetCarrier = false;
            }
            try
            {
                if (!JournalEventHelpers.HasReparsePointInPath(_tokenFilePath) && File.Exists(_tokenFilePath))
                    File.Delete(_tokenFilePath);
            }
            catch { }
        }
        UpdateStatus(CapiLoc("capiDisconnectedMsg"));
    }

    private async Task<string?> EnsureValidAccessTokenAsync(CancellationToken ct, string? failedAccessToken = null)
    {
        long epoch = Interlocked.Read(ref _authEpoch);
        var currentTokens = _tokens;
        if (Volatile.Read(ref _disposed) != 0 || !_configService.Current.EnableFrontierCapi || currentTokens is null)
            return null;

        if (failedAccessToken is null &&
            !string.IsNullOrWhiteSpace(currentTokens.AccessToken) &&
            DateTimeOffset.UtcNow.AddMinutes(2) < currentTokens.ExpiresAtUtc)
        {
            return currentTokens.AccessToken;
        }

        bool acquired = false;
        string? pendingStatus = null;
        try
        {
            await _tokenRefreshLock.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;

            var lockedTokens = _tokens;
            if (Volatile.Read(ref _disposed) != 0 ||
                !_configService.Current.EnableFrontierCapi ||
                Interlocked.Read(ref _authEpoch) != epoch ||
                lockedTokens is null)
                return null;

            // Skip refresh if another caller already rotated to a fresh token distinct from failedAccessToken
            if (!string.IsNullOrWhiteSpace(lockedTokens.AccessToken) &&
                DateTimeOffset.UtcNow.AddMinutes(2) < lockedTokens.ExpiresAtUtc &&
                (failedAccessToken is null || !string.Equals(lockedTokens.AccessToken, failedAccessToken, StringComparison.Ordinal)))
            {
                return lockedTokens.AccessToken;
            }

            string clientId = GetEffectiveClientId();
            string refreshToken = lockedTokens.RefreshToken;
            if (string.IsNullOrWhiteSpace(refreshToken))
                return null;

            using var form = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("grant_type", "refresh_token"),
                new KeyValuePair<string, string>("client_id", clientId),
                new KeyValuePair<string, string>("refresh_token", refreshToken)
            });
            using var resp = await _httpClient.PostHeadersReadAsync($"{AuthBaseUrl}/token", form, ct).ConfigureAwait(false);
            string body = await HttpClientHeaderDefaults.ReadBoundedStringAsync(resp.Content, 1024 * 1024, ct).ConfigureAwait(false);

            if (Volatile.Read(ref _disposed) != 0 || Interlocked.Read(ref _authEpoch) != epoch)
                return null;

            if (!resp.IsSuccessStatusCode)
            {
                if (resp.StatusCode == HttpStatusCode.BadRequest &&
                    body.Contains("invalid_grant", StringComparison.OrdinalIgnoreCase))
                {
                    AppDiagnosticsLogger.Warn("FrontierCapi", "OAuth2 refresh token rejected (invalid_grant); clearing stored tokens.");
                    lock (_tokenIoLock)
                    {
                        bool cleared = false;
                        lock (_tokenStateLock)
                        {
                            if (Interlocked.Read(ref _authEpoch) == epoch)
                            {
                                _tokens = null;
                                cleared = true;
                            }
                        }
                        if (cleared)
                        {
                            try
                            {
                                if (!JournalEventHelpers.HasReparsePointInPath(_tokenFilePath) && File.Exists(_tokenFilePath))
                                    File.Delete(_tokenFilePath);
                            }
                            catch { }
                        }
                    }
                    pendingStatus = CapiLoc("capiSessionExpiredMsg");
                }
                return null;
            }
            return ParseAndSaveTokens(body, epoch, allowFallbackRefreshToken: true, out _) ? _tokens?.AccessToken : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("FrontierCapi", $"OAuth2 token refresh failed: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
            return null;
        }
        finally
        {
            if (acquired)
            {
                try { _tokenRefreshLock.Release(); } catch (ObjectDisposedException) { }
            }
            if (pendingStatus is not null)
                UpdateStatus(pendingStatus);
        }
    }

    private bool ParseAndSaveTokens(string json, long expectedEpoch, bool allowFallbackRefreshToken, out bool persistedToDisk)
    {
        persistedToDisk = false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            string access = root.TryGetProperty("access_token", out var ap) && ap.ValueKind == JsonValueKind.String
                ? (ap.GetString() ?? "")
                : "";
            string? parsedRefresh = root.TryGetProperty("refresh_token", out var rp) && rp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(rp.GetString())
                ? rp.GetString()
                : null;
            long expiresRaw = root.TryGetProperty("expires_in", out var ep) && ep.ValueKind == JsonValueKind.Number && ep.TryGetInt64(out long e64)
                ? e64
                : 3600L;
            int expiresIn = (int)Math.Clamp(expiresRaw, 60L, 86400L * 30L);
            if (string.IsNullOrWhiteSpace(access))
                return false;
            if (!allowFallbackRefreshToken && string.IsNullOrWhiteSpace(parsedRefresh))
                return false;

            CapiTokenStore? nextTokens = null;
            lock (_tokenIoLock)
            {
                lock (_tokenStateLock)
                {
                    if (Volatile.Read(ref _disposed) != 0 || Interlocked.Read(ref _authEpoch) != expectedEpoch)
                        return false;

                    string refresh = parsedRefresh ?? (_tokens?.RefreshToken ?? "");
                    if (string.IsNullOrWhiteSpace(refresh))
                        return false;

                    nextTokens = new CapiTokenStore
                    {
                        AccessToken = access,
                        RefreshToken = refresh,
                        ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(expiresIn)
                    };
                    _tokens = nextTokens;
                }

                persistedToDisk = SaveTokensToDiskUnderIoLock(nextTokens, expectedEpoch);
                if (Volatile.Read(ref _disposed) != 0 || Interlocked.Read(ref _authEpoch) != expectedEpoch)
                    return false;
                return true;
            }
        }
        catch
        {
            return false;
        }
    }

    // =========================================================================
    // Synchronize all 5 cAPI endpoints (/profile, /fleetcarrier, /cg, /market, /shipyard)
    // =========================================================================

    public int GetSyncCooldownSeconds() =>
        HttpClientHeaderDefaults.GetCooldownRemainingSeconds(
            Interlocked.Read(ref _lastManualSyncTicks),
            ManualSyncCooldown,
            Interlocked.Read(ref _maintenanceUntilTicks));

    public async Task<(bool Success, string Summary)> SyncAllAsync(bool includeDockedEndpoints = false, CancellationToken ct = default, bool bypassCooldown = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Frontier cAPI disposed.");

        if (_fileWatcher.IsReplayMode)
            return (false, CapiLoc("capiReplayPausedMsg"));

        if (!_configService.Current.EnableFrontierCapi || !IsConnected)
            return (false, CapiLoc("capiNotConnectedMsg"));

        if (DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref _maintenanceUntilTicks))
            return (false, CapiLoc("capiMaintenanceMsg"));

        if (!bypassCooldown)
        {
            int waitSeconds = GetSyncCooldownSeconds();
            if (waitSeconds > 0)
                return (false, CapiLocFmt("capiWaitCooldownFmt", waitSeconds));
        }

        bool acquired = false;
        string? pendingStatus = null;
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            CancellationToken effectiveCt = linkedCts.Token;

            acquired = await _syncLock.WaitAsync(TimeSpan.FromSeconds(15), effectiveCt).ConfigureAwait(false);
            if (!acquired)
                return (true, LastStatus);

            if (Volatile.Read(ref _disposed) != 0)
                return (false, "Frontier cAPI disposed.");
            if (_fileWatcher.IsReplayMode)
                return (false, CapiLoc("capiReplayPausedMsg"));
            if (!_configService.Current.EnableFrontierCapi || !IsConnected)
                return (false, CapiLoc("capiNotConnectedMsg"));
            if (DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref _maintenanceUntilTicks))
                return (false, CapiLoc("capiMaintenanceMsg"));
            if (!bypassCooldown)
            {
                int waitSeconds = GetSyncCooldownSeconds();
                if (waitSeconds > 0)
                    return (false, CapiLocFmt("capiWaitCooldownFmt", waitSeconds));
            }

            string? token = await EnsureValidAccessTokenAsync(effectiveCt).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(token))
            {
                pendingStatus = CapiLoc("capiTokenExpiredMsg");
                return (false, pendingStatus);
            }
            if (!bypassCooldown)
                Interlocked.Exchange(ref _lastManualSyncTicks, DateTimeOffset.UtcNow.UtcTicks);

            string? CurrentToken() => Volatile.Read(ref _disposed) == 0 && !_fileWatcher.IsReplayMode && _configService.Current.EnableFrontierCapi && _tokens is { } t && !string.IsNullOrWhiteSpace(t.AccessToken) ? t.AccessToken : null;
            bool ShouldAbortEndpoint(string? err) => err is "MAINTENANCE" or "RATELIMIT" or "HTTP 401" || CurrentToken() is null;
            var syncedParts = new List<string>();

            // 1. /profile (commander profile + stored fleet)
            string? activeToken = CurrentToken();
            if (activeToken is null)
                return (false, LastStatus);

            var (pOk, pDoc, pErr, pStatus) = await GetCapiJsonAsync("/profile", activeToken, effectiveCt).ConfigureAwait(false);
            if (pStatus is not null) pendingStatus = pStatus;
            if (pOk && pDoc is not null)
            {
                using (pDoc)
                {
                    var profileRoot = pDoc.RootElement;
                    if (profileRoot.ValueKind != JsonValueKind.Object)
                    {
                        AppDiagnosticsLogger.Warn("FrontierCapi", "/profile sync returned non-object JSON.");
                    }
                    else
                    {
                        if (profileRoot.TryGetProperty("commander", out var cmdrEl) && cmdrEl.ValueKind == JsonValueKind.Object)
                        {
                            string cleanCapi = HttpClientHeaderDefaults.CleanCommanderName(GetStr(cmdrEl, "name"));
                            var curState = _fileWatcher.State;
                            if (curState.IsGameDetected &&
                                HttpClientHeaderDefaults.IsValidCommanderName(curState.CommanderName) &&
                                HttpClientHeaderDefaults.IsValidCommanderName(cleanCapi))
                            {
                                string cleanLive = HttpClientHeaderDefaults.CleanCommanderName(curState.CommanderName);
                                if (!string.Equals(cleanCapi, cleanLive, StringComparison.OrdinalIgnoreCase))
                                {
                                    var (_, _, hideCmdr, _) = CommunitySyncHelpers.CaptureGlobalPrivacyFlags(_configService);
                                    pendingStatus = hideCmdr
                                        ? CapiLocFmt("capiAccountMismatchRedactedMsg", StreamerPrivacyService.RedactedTag)
                                        : CapiLocFmt("capiAccountMismatchFmt", cleanCapi, cleanLive);
                                    return (false, pendingStatus);
                                }
                            }
                        }
                        if (_fileWatcher.IsReplayMode)
                            return (false, CapiLoc("capiReplayPausedMsg"));
                        ApplyProfileJson(profileRoot);
                        syncedParts.Add(CapiLoc("capiPartProfileFleet"));
                    }
                }
            }
            else if (ShouldAbortEndpoint(pErr))
            {
                return (false, pendingStatus ?? LastStatus);
            }
            else
            {
                AppDiagnosticsLogger.Warn("FrontierCapi", $"/profile sync failed: {pErr}");
            }

            // 2. /fleetcarrier (full fleet carrier + remote hold — retries once after brief pause if Frontier burst-rejects right after /profile; 204/404 means commander owns no carrier)
            activeToken = CurrentToken();
            if (activeToken is null)
                return (false, LastStatus);

            var (fcOk, fcDoc, fcErr, fcStatus) = await GetCapiJsonAsync("/fleetcarrier", activeToken, effectiveCt).ConfigureAwait(false);
            if (fcStatus is not null) pendingStatus = fcStatus;
            if (!fcOk &&
                fcErr is not ("NO_CONTENT" or "HTTP 404" or "MAINTENANCE" or "RATELIMIT" or "HTTP 401") &&
                CurrentToken() is not null &&
                HttpClientHeaderDefaults.TestHttpHandlerFactory is null)
            {
                AppDiagnosticsLogger.Warn("FrontierCapi", $"/fleetcarrier first attempt failed ({fcErr}); retrying in 1.5s...");
                await Task.Delay(1500, effectiveCt).ConfigureAwait(false);
                if (CurrentToken() is string retryToken)
                {
                    (fcOk, fcDoc, fcErr, fcStatus) = await GetCapiJsonAsync("/fleetcarrier", retryToken, effectiveCt).ConfigureAwait(false);
                    if (fcStatus is not null) pendingStatus = fcStatus;
                }
            }
            if (fcOk && fcDoc is not null)
            {
                using (fcDoc)
                {
                    if (fcDoc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        if (_fileWatcher.IsReplayMode)
                            return (false, CapiLoc("capiReplayPausedMsg"));
                        ApplyFleetCarrierJson(fcDoc.RootElement);
                        _hasSyncedFleetCarrier = true;
                        syncedParts.Add(CapiLoc("capiPartCarrier"));
                    }
                }
            }
            else if (fcErr is "NO_CONTENT" or "HTTP 404")
            {
                _hasSyncedFleetCarrier = true;
            }
            else if (ShouldAbortEndpoint(fcErr))
            {
                return (false, pendingStatus ?? LastStatus);
            }
            else
            {
                AppDiagnosticsLogger.Warn("FrontierCapi", $"/fleetcarrier sync failed: {fcErr}");
            }

            // 3. /communitygoals
            activeToken = CurrentToken();
            if (activeToken is null)
                return (false, LastStatus);

            var (cgOk, cgDoc, cgErr, cgStatus) = await GetCapiJsonAsync("/communitygoals", activeToken, effectiveCt).ConfigureAwait(false);
            if (cgStatus is not null) pendingStatus = cgStatus;
            if (cgOk && cgDoc is not null)
            {
                using (cgDoc)
                {
                    if (cgDoc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        if (_fileWatcher.IsReplayMode)
                            return (false, CapiLoc("capiReplayPausedMsg"));
                        ApplyCommunityGoalsJson(cgDoc.RootElement);
                        syncedParts.Add("CGs");
                    }
                }
            }
            else if (ShouldAbortEndpoint(cgErr))
            {
                return (false, pendingStatus ?? LastStatus);
            }

            // 4 & 5. /market and /shipyard when the commander is docked
            if (includeDockedEndpoints || _fileWatcher.State.Docked)
            {
                activeToken = CurrentToken();
                if (activeToken is null)
                    return (false, LastStatus);

                var (mOk, mDoc, mErr, mStatus) = await GetCapiJsonAsync("/market", activeToken, effectiveCt).ConfigureAwait(false);
                if (mStatus is not null) pendingStatus = mStatus;
                if (mOk && mDoc is not null)
                {
                    using (mDoc)
                    {
                        if (mDoc.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            if (_fileWatcher.IsReplayMode)
                                return (false, CapiLoc("capiReplayPausedMsg"));
                            ApplyMarketJson(mDoc.RootElement);
                            syncedParts.Add(CapiLoc("capiPartMarket"));
                        }
                    }
                }
                else if (ShouldAbortEndpoint(mErr))
                {
                    return (false, pendingStatus ?? LastStatus);
                }

                activeToken = CurrentToken();
                if (activeToken is null)
                    return (false, LastStatus);

                var (sOk, sDoc, sErr, sStatus) = await GetCapiJsonAsync("/shipyard", activeToken, effectiveCt).ConfigureAwait(false);
                if (sStatus is not null) pendingStatus = sStatus;
                if (sOk && sDoc is not null)
                {
                    using (sDoc)
                    {
                        if (sDoc.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            if (_fileWatcher.IsReplayMode)
                                return (false, CapiLoc("capiReplayPausedMsg"));
                            ApplyShipyardJson(sDoc.RootElement);
                            syncedParts.Add(CapiLoc("capiPartShipyard"));
                        }
                    }
                }
                else if (ShouldAbortEndpoint(sErr))
                {
                    return (false, pendingStatus ?? LastStatus);
                }
            }

            if (syncedParts.Count > 0)
                Interlocked.Exchange(ref _lastAutoSyncTicks, DateTimeOffset.UtcNow.UtcTicks);

            string summary = syncedParts.Count > 0
                ? $"Frontier cAPI OK: {string.Join(", ", syncedParts)} ({DateTime.Now:HH:mm:ss})"
                : CapiLocFmt("capiNoNewDataFmt", DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
            pendingStatus = summary;
            return (syncedParts.Count > 0, summary);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, CapiLoc("capiSyncCancelledMsg"));
        }
        catch (ObjectDisposedException)
        {
            return (false, "Frontier cAPI disposed.");
        }
        finally
        {
            if (acquired)
            {
                try { _syncLock.Release(); } catch (ObjectDisposedException) { }
            }
            if (pendingStatus is not null)
                UpdateStatus(pendingStatus);
        }
    }

    private async Task<(bool Ok, JsonDocument? Doc, string Error, string? StatusMessage)> GetCapiJsonAsync(string endpoint, string token, CancellationToken ct)
    {
        try
        {
            string activeToken = token;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, CapiBaseUrl + endpoint);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", activeToken);
                using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                if (resp.StatusCode == HttpStatusCode.Unauthorized)
                {
                    if (attempt == 0)
                    {
                        string? refreshed = await EnsureValidAccessTokenAsync(ct, failedAccessToken: activeToken).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(refreshed))
                        {
                            activeToken = refreshed;
                            continue;
                        }
                    }
                    return (false, null, "HTTP 401", null);
                }

                if ((int)resp.StatusCode == 418)
                {
                    CommunitySyncHelpers.ExtendCooldownUntil(ref _maintenanceUntilTicks, DateTimeOffset.UtcNow.AddMinutes(10).UtcTicks);
                    return (false, null, "MAINTENANCE", "Frontier cAPI en mantenimiento (HTTP 418).");
                }
                if ((int)resp.StatusCode == 429)
                {
                    TimeSpan delay = HttpClientHeaderDefaults.TryGetRetryAfterDelay(resp, TimeSpan.FromMinutes(10))
                        ?? TimeSpan.FromMinutes(5);
                    CommunitySyncHelpers.ExtendCooldownUntil(ref _maintenanceUntilTicks, DateTimeOffset.UtcNow.Add(delay).UtcTicks);
                    return (false, null, "RATELIMIT", "Frontier cAPI rate-limit (HTTP 429).");
                }
                if (resp.StatusCode == HttpStatusCode.NoContent)
                    return (false, null, "NO_CONTENT", null);
                if (!resp.IsSuccessStatusCode)
                    return (false, null, $"HTTP {(int)resp.StatusCode}", null);

                var doc = await HttpClientHeaderDefaults.TryReadBoundedJsonAsync(resp.Content, 15 * 1024 * 1024, ct).ConfigureAwait(false);
                if (doc is null)
                    return (false, null, "EMPTY", null);

                return (true, doc, "", null);
            }

            return (false, null, "HTTP 401", null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, null, AppDiagnosticsLogger.SanitizeText(ex.Message), null);
        }
    }

    private void ApplyProfileJson(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return;

        var ships = new List<StoredShipItem>();
        if (root.TryGetProperty("ships", out var shipsProp))
        {
            IEnumerable<JsonElement> entries = shipsProp.ValueKind switch
            {
                JsonValueKind.Array => shipsProp.EnumerateArray(),
                JsonValueKind.Object => shipsProp.EnumerateObject().Select(static p => p.Value),
                _ => Enumerable.Empty<JsonElement>()
            };

            foreach (var sh in entries)
            {
                if (sh.ValueKind != JsonValueKind.Object) continue;
                long id = GetLong(sh, "id") ?? 0;
                string type = GetStr(sh, "name") ?? "";
                string shipName = GetStr(sh, "shipName") ?? "";
                string sys = sh.TryGetProperty("starsystem", out var sy) ? (GetStr(sy, "name") ?? "") : "";
                string sta = sh.TryGetProperty("station", out var st) ? (GetStr(st, "name") ?? "") : "";
                long val = sh.TryGetProperty("value", out var vo) ? (GetLong(vo, "total") ?? 0) : 0;
                if (!string.IsNullOrWhiteSpace(type))
                {
                    ships.Add(new StoredShipItem
                    {
                        Id = id,
                        ShipType = type,
                        ShipName = string.IsNullOrWhiteSpace(shipName) ? "—" : shipName,
                        StarSystem = string.IsNullOrWhiteSpace(sys) ? "—" : sys,
                        StationName = string.IsNullOrWhiteSpace(sta) ? "—" : sta,
                        Value = val
                    });
                }
            }
        }

        var storedModules = new List<StoredModuleItem>();
        if (root.TryGetProperty("modules", out var modsProp))
        {
            IEnumerable<JsonElement> modEntries = modsProp.ValueKind switch
            {
                JsonValueKind.Array => modsProp.EnumerateArray(),
                JsonValueKind.Object => modsProp.EnumerateObject().Select(static p => p.Value),
                _ => Enumerable.Empty<JsonElement>()
            };

            foreach (var m in modEntries)
            {
                if (m.ValueKind != JsonValueKind.Object) continue;
                string rawName = GetStr(m, "name") ?? "";
                if (string.IsNullOrWhiteSpace(rawName)) continue;
                string? rawLoc = GetStr(m, "locName");
                string locName = !string.IsNullOrWhiteSpace(rawLoc)
                    ? rawLoc
                    : ModuleDisplayCatalog.Format(rawName, _configService.Current.InterfaceLanguage);
                string sys = m.TryGetProperty("starsystem", out var sy) ? (GetStr(sy, "name") ?? "") : "";
                string sta = m.TryGetProperty("station", out var st) ? (GetStr(st, "name") ?? "") : "";
                long price = GetLong(m, "value") ?? GetLong(m, "cost") ?? 0;
                string eng = "";
                if (m.TryGetProperty("recipeName", out var rn) && rn.ValueKind == JsonValueKind.String)
                {
                    eng = rn.GetString() ?? "";
                    if (GetLong(m, "recipeLevel") is long lvl && lvl > 0)
                        eng = $"{eng} G{lvl}";
                }

                storedModules.Add(new StoredModuleItem
                {
                    Name = rawName,
                    DisplayName = string.IsNullOrWhiteSpace(locName) ? rawName : locName,
                    StarSystem = string.IsNullOrWhiteSpace(sys) ? "—" : sys,
                    StationName = string.IsNullOrWhiteSpace(sta) ? "—" : sta,
                    BuyPrice = price,
                    Engineering = eng
                });
            }
        }

        string? capiSuit = null;
        string? capiLoadout = null;
        if (root.TryGetProperty("suit", out var suitObj) && suitObj.ValueKind == JsonValueKind.Object)
            capiSuit = GetStr(suitObj, "locName") ?? GetStr(suitObj, "name");
        if (root.TryGetProperty("loadout", out var loadoutObj) && loadoutObj.ValueKind == JsonValueKind.Object)
            capiLoadout = GetStr(loadoutObj, "name");

        _fileWatcher.ApplyCapiEnrichment(state =>
        {
            if (_fileWatcher.IsReplayMode) return;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            bool localShipsFresh = state.IsGameDetected &&
                state.StoredShips.Count > 0 &&
                state.LastStoredShipsJournalUtc.HasValue &&
                now - state.LastStoredShipsJournalUtc.Value < TimeSpan.FromMinutes(10);
            if (ships.Count > 0 && !localShipsFresh)
            {
                state.StoredShips = ships
                    .Where(s => !state.ShipId.HasValue || s.Id != state.ShipId.Value)
                    .GroupBy(static s => s.Id > 0 ? $"id:{s.Id}" : $"name:{s.ShipType}:{s.ShipName}:{s.StarSystem}", StringComparer.OrdinalIgnoreCase)
                    .Select(static g => g.First())
                    .OrderBy(static s => s.StarSystem, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(static s => s.ShipType)
                    .ToList();
            }

            bool localModulesFresh = state.IsGameDetected &&
                state.StoredModules.Count > 0 &&
                state.LastStoredModulesJournalUtc.HasValue &&
                now - state.LastStoredModulesJournalUtc.Value < TimeSpan.FromMinutes(10);
            if (storedModules.Count > 0 && !localModulesFresh)
                state.StoredModules = storedModules.OrderBy(static m => m.StarSystem, StringComparer.CurrentCultureIgnoreCase).ThenBy(static m => m.DisplayName).ToList();
            if (!string.IsNullOrWhiteSpace(capiSuit) && string.IsNullOrWhiteSpace(state.ActiveSuit))
                state.ActiveSuit = capiSuit;
            if (!string.IsNullOrWhiteSpace(capiLoadout) && string.IsNullOrWhiteSpace(state.ActiveSuitLoadout))
                state.ActiveSuitLoadout = capiLoadout;

            // If the game is closed, populate basic commander data from /profile
            if (!state.IsGameDetected)
            {
                if (root.TryGetProperty("commander", out var cmdr) && cmdr.ValueKind == JsonValueKind.Object)
                {
                    string? name = GetStr(cmdr, "name");
                    if (!string.IsNullOrWhiteSpace(name))
                        state.CommanderName = "CMDR " + name;
                    if (GetLong(cmdr, "credits") is long cr)
                        state.Credits = cr;
                }
                if (root.TryGetProperty("lastSystem", out var ls) && ls.ValueKind == JsonValueKind.Object && GetStr(ls, "name") is string sysName && !string.IsNullOrWhiteSpace(sysName))
                    state.CurrentSystem = sysName;
                if (root.TryGetProperty("lastStarport", out var lsp) && lsp.ValueKind == JsonValueKind.Object && GetStr(lsp, "name") is string staName && !string.IsNullOrWhiteSpace(staName))
                    state.StationName = staName;
                if (root.TryGetProperty("ship", out var curShip) && curShip.ValueKind == JsonValueKind.Object && GetStr(curShip, "name") is string shType && !string.IsNullOrWhiteSpace(shType))
                    state.ShipType = shType;
            }
        });
    }

    private void ApplyFleetCarrierJson(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return;
        string callsign = GetStr(root, "name", "callsign") ?? GetStr(root, "callsign") ?? "";
        string nameHex = GetStr(root, "name", "vanityName") ?? GetStr(root, "vanityName") ?? "";
        string decodedName = DecodeHexUtf8(nameHex);
        long id = GetLong(root, "marketId")
                  ?? GetLong(root, "carrierId")
                  ?? GetLong(root, "id")
                  ?? (root.TryGetProperty("market", out var mktIdObj) && mktIdObj.ValueKind == JsonValueKind.Object ? GetLong(mktIdObj, "id") : null)
                  ?? _fileWatcher.State.Carrier?.Id
                  ?? 0;
        if (id <= 0 && string.IsNullOrWhiteSpace(callsign) && string.IsNullOrWhiteSpace(decodedName))
            return;

        string sys = GetStr(root, "currentStarSystem") ?? GetStr(root, "starsystem") ?? "";
        long? fuel = GetLong(root, "fuel");
        long? balance = GetLong(root, "balance")
                        ?? (root.TryGetProperty("finance", out var finBal) && finBal.ValueKind == JsonValueKind.Object ? GetLong(finBal, "bankBalance") : null);
        long? reserve = root.TryGetProperty("finance", out var fin) && fin.ValueKind == JsonValueKind.Object
            ? (GetLong(fin, "bankReservedBalance") ?? GetLong(fin, "reserveBalance"))
            : null;
        long? available = (balance.HasValue && reserve.HasValue && reserve.Value >= 0 && balance.Value >= reserve.Value)
            ? balance.Value - reserve.Value
            : balance;
        double? reservePct = (balance.HasValue && balance.Value > 0 && reserve.HasValue && reserve.Value >= 0)
            ? Math.Round(100.0 * reserve.Value / balance.Value, 1)
            : null;
        double? taxRate = root.TryGetProperty("finance", out var finTax) && finTax.ValueKind == JsonValueKind.Object
            ? (GetDouble(finTax, "taxRate") ?? GetDouble(finTax, "serviceTax"))
            : null;
        long? weeklyUpkeep = root.TryGetProperty("finance", out var fin3) && fin3.ValueKind == JsonValueKind.Object
            ? (GetLong(fin3, "maintenance") ?? GetLong(fin3, "maintenanceToDate") ?? GetLong(fin3, "coreCost"))
            : null;
        string dockingAccess = GetStr(root, "dockingAccess") ?? "";
        bool? allowNotorious = root.TryGetProperty("notoriousAccess", out var na) && na.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? na.GetBoolean()
            : (na.ValueKind == JsonValueKind.Number && na.TryGetInt32(out int naInt) ? naInt != 0 : null);

        long? freeSpace = null, cargoUsed = null, totalCap = null;
        if (root.TryGetProperty("capacity", out var cap) && cap.ValueKind == JsonValueKind.Object)
        {
            long shipPacks = Math.Max(0L, GetLong(cap, "shipPacks") ?? 0);
            long modPacks = Math.Max(0L, GetLong(cap, "modulePacks") ?? 0);
            long cargoForSale = Math.Max(0L, GetLong(cap, "cargoForSale") ?? 0);
            long cargoNotForSale = Math.Max(0L, GetLong(cap, "cargoNotForSale") ?? 0);
            long cargoReserved = Math.Max(0L, GetLong(cap, "cargoSpaceReserved") ?? 0);
            long crew = Math.Max(0L, GetLong(cap, "crew") ?? 0);
            long? rawFreeSpace = GetLong(cap, "freeSpace");
            freeSpace = rawFreeSpace.HasValue ? Math.Max(0L, rawFreeSpace.Value) : null;
            cargoUsed = JournalEventHelpers.SaturatingAdd(cargoForSale, cargoNotForSale, cargoReserved, 0);
            if (freeSpace.HasValue)
                totalCap = JournalEventHelpers.SaturatingAdd(freeSpace.Value, shipPacks, modPacks, cargoUsed.Value, crew);
        }

        var cargoByCommodity = new Dictionary<string, CarrierCargoItem>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("cargo", out var cargoArr) && cargoArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in cargoArr.EnumerateArray())
            {
                string comm = GetStr(c, "locName") ?? GetStr(c, "commodity") ?? "";
                int qty = (int)Math.Clamp(GetLong(c, "qty") ?? 0, 0L, int.MaxValue);
                if (string.IsNullOrWhiteSpace(comm) || qty <= 0) continue;
                bool stolen = c.TryGetProperty("stolen", out var st) && st.ValueKind == JsonValueKind.True;
                string origin = GetStr(c, "originSystem") ?? "";
                if (cargoByCommodity.TryGetValue(comm, out var existing))
                {
                    existing.Quantity = (int)Math.Min((long)existing.Quantity + qty, int.MaxValue);
                    if (stolen) existing.Stolen = true;
                }
                else
                {
                    cargoByCommodity[comm] = new CarrierCargoItem
                    {
                        Commodity = comm,
                        Quantity = qty,
                        Stolen = stolen,
                        OriginSystem = origin
                    };
                }
            }
        }
        var aggregatedCargo = cargoByCommodity.Values.OrderByDescending(static i => i.Quantity).ToList();

        var marketOrders = new List<CarrierMarketOrderItem>();
        if (root.TryGetProperty("market", out var mktObj) && mktObj.ValueKind == JsonValueKind.Object &&
            mktObj.TryGetProperty("commodities", out var mktArr) && mktArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in mktArr.EnumerateArray())
            {
                if (c.ValueKind != JsonValueKind.Object) continue;
                string comm = GetStr(c, "locName") ?? GetStr(c, "name") ?? "";
                if (string.IsNullOrWhiteSpace(comm)) continue;
                int stock = (int)Math.Clamp(GetLong(c, "stock") ?? 0, 0L, int.MaxValue);
                int demand = (int)Math.Clamp(GetLong(c, "demand") ?? 0, 0L, int.MaxValue);
                long buyPrice = GetLong(c, "buyPrice") ?? 0;
                long sellPrice = GetLong(c, "sellPrice") ?? 0;
                if (stock > 0 && buyPrice > 0)
                    marketOrders.Add(new CarrierMarketOrderItem { Commodity = comm, OrderType = "Sell", Quantity = stock, Price = buyPrice });
                if (demand > 0 && sellPrice > 0)
                    marketOrders.Add(new CarrierMarketOrderItem { Commodity = comm, OrderType = "Buy", Quantity = demand, Price = sellPrice });
            }
        }

        var carrierServices = new List<string>();
        var parsedCrewServices = new List<CarrierCrewServiceInfo>();
        if (root.TryGetProperty("servicesCrew", out var crewObj) && crewObj.ValueKind == JsonValueKind.Object)
        {
            foreach (var svc in crewObj.EnumerateObject())
            {
                if (svc.Value.ValueKind != JsonValueKind.Object)
                    continue;
                string status = GetStr(svc.Value, "status") ?? "";
                bool isActive = status.Equals("active", StringComparison.OrdinalIgnoreCase);
                bool isPaused = status.Equals("paused", StringComparison.OrdinalIgnoreCase) ||
                                status.Equals("suspended", StringComparison.OrdinalIgnoreCase) ||
                                status.Equals("ok", StringComparison.OrdinalIgnoreCase);
                if (isActive || isPaused)
                    parsedCrewServices.Add(CarrierCrewCatalog.Resolve(svc.Name, installed: true, active: isActive));
                if (isActive)
                    carrierServices.Add(svc.Name);
            }
        }

        var bartenderOrders = new List<CarrierMaterialItem>();
        if (root.TryGetProperty("orders", out var ordersObj) && ordersObj.ValueKind == JsonValueKind.Object &&
            ordersObj.TryGetProperty("onfootmicroresources", out var microObj) && microObj.ValueKind == JsonValueKind.Object)
        {
            static IEnumerable<(string Key, JsonElement Item)> EnumerateMicroOrders(JsonElement container)
            {
                if (container.ValueKind == JsonValueKind.Object)
                    return container.EnumerateObject().Select(static p => (p.Name, p.Value));
                if (container.ValueKind == JsonValueKind.Array)
                    return container.EnumerateArray().Select(static el => (GetStr(el, "name") ?? "", el));
                return Enumerable.Empty<(string, JsonElement)>();
            }

            if (microObj.TryGetProperty("sales", out var salesEl))
            {
                foreach (var (key, itemEl) in EnumerateMicroOrders(salesEl))
                {
                    if (itemEl.ValueKind != JsonValueKind.Object) continue;
                    string itemName = GetStr(itemEl, "locName") ?? GetStr(itemEl, "name") ?? key;
                    int stock = (int)Math.Clamp(GetLong(itemEl, "stock") ?? 0, 0L, int.MaxValue);
                    long price = GetLong(itemEl, "price") ?? 0;
                    if (!string.IsNullOrWhiteSpace(itemName) && stock > 0)
                        bartenderOrders.Add(new CarrierMaterialItem { Name = string.IsNullOrWhiteSpace(key) ? itemName : key, DisplayName = itemName, Stock = stock, Demand = 0, Price = price });
                }
            }
            if (microObj.TryGetProperty("purchases", out var purchEl))
            {
                foreach (var (key, itemEl) in EnumerateMicroOrders(purchEl))
                {
                    if (itemEl.ValueKind != JsonValueKind.Object) continue;
                    string itemName = GetStr(itemEl, "locName") ?? GetStr(itemEl, "name") ?? key;
                    int demand = (int)Math.Clamp(GetLong(itemEl, "outstanding") ?? GetLong(itemEl, "total") ?? 0, 0L, int.MaxValue);
                    long price = GetLong(itemEl, "price") ?? 0;
                    if (!string.IsNullOrWhiteSpace(itemName) && demand > 0)
                        bartenderOrders.Add(new CarrierMaterialItem { Name = string.IsNullOrWhiteSpace(key) ? itemName : key, DisplayName = itemName, Stock = 0, Demand = demand, Price = price });
                }
            }
        }

        _fileWatcher.ApplyCapiEnrichment(state =>
        {
            if (_fileWatcher.IsReplayMode) return;
            bool localCarrierFresh = state.IsGameDetected &&
                state.Carrier?.Id == id &&
                state.LastCarrierJournalUtc.HasValue &&
                DateTimeOffset.UtcNow - state.LastCarrierJournalUtc.Value < TimeSpan.FromMinutes(10);

            var carrier = state.Carrier is not null && (state.Carrier.Id == id || id <= 0 || state.Carrier.Id <= 0)
                ? state.Carrier.Snapshot()
                : new CarrierState { Id = id };
            if (id > 0) carrier.Id = id;
            if (!string.IsNullOrWhiteSpace(decodedName)) carrier.Name = decodedName;
            if (!string.IsNullOrWhiteSpace(callsign)) carrier.Callsign = callsign;
            if (!localCarrierFresh || string.IsNullOrWhiteSpace(carrier.System))
            {
                if (!string.IsNullOrWhiteSpace(sys)) carrier.System = sys;
            }
            if (!localCarrierFresh || !carrier.Fuel.HasValue)
            {
                if (fuel.HasValue) carrier.Fuel = fuel;
            }
            if (!localCarrierFresh || !carrier.Balance.HasValue)
            {
                if (balance.HasValue) carrier.Balance = balance;
            }
            if ((!localCarrierFresh || !carrier.Reserve.HasValue) && reserve.HasValue) carrier.Reserve = reserve;
            if ((!localCarrierFresh || !carrier.Available.HasValue) && available.HasValue) carrier.Available = available;
            if ((!localCarrierFresh || !carrier.ReservePercent.HasValue) && reservePct.HasValue) carrier.ReservePercent = reservePct;
            if ((!localCarrierFresh || !carrier.TaxRate.HasValue) && taxRate.HasValue) carrier.TaxRate = taxRate;
            if ((!localCarrierFresh || !carrier.WeeklyUpkeep.HasValue || carrier.WeeklyUpkeep <= 0) && weeklyUpkeep.HasValue && weeklyUpkeep.Value > 0) carrier.WeeklyUpkeep = weeklyUpkeep;
            if (parsedCrewServices.Count > 0 && (!localCarrierFresh || carrier.CrewServices.Count == 0))
                carrier.CrewServices = parsedCrewServices;
            if ((!localCarrierFresh || string.IsNullOrWhiteSpace(carrier.DockingAccess)) && !string.IsNullOrWhiteSpace(dockingAccess)) carrier.DockingAccess = dockingAccess;
            if ((!localCarrierFresh || !carrier.AllowNotorious.HasValue) && allowNotorious.HasValue) carrier.AllowNotorious = allowNotorious;
            if ((!localCarrierFresh || !carrier.Capacity.HasValue) && totalCap.HasValue) carrier.Capacity = totalCap;
            if ((!localCarrierFresh || !carrier.FreeSpace.HasValue) && freeSpace.HasValue) carrier.FreeSpace = freeSpace;
            if ((!localCarrierFresh || !carrier.Cargo.HasValue) && cargoUsed.HasValue) carrier.Cargo = cargoUsed;
            carrier.ClearExpiredJump(DateTimeOffset.UtcNow);
            carrier.UpdatedAt = DateTimeOffset.UtcNow;

            state.Carrier = carrier;
            CarrierJournal.SyncFromExternal(carrier);
            state.CarrierCargo = aggregatedCargo;
            state.CarrierMarketOrders = marketOrders
                .OrderBy(static o => o.OrderType, StringComparer.OrdinalIgnoreCase)
                .ThenByDescending(static o => o.Quantity)
                .ToList();
            if (carrierServices.Count > 0)
                state.CarrierServices = carrierServices;
            if (bartenderOrders.Count > 0 && state.CarrierMaterials.Count == 0)
            {
                state.CarrierMaterials = bartenderOrders;
                state.CarrierMaterialsStation = !string.IsNullOrWhiteSpace(decodedName) ? decodedName : callsign;
            }
        });
    }

    /// <summary>
    /// Fetches official Frontier cAPI /journal history for a given UTC date (default: today).
    /// Requires EnableFrontierCapi to be enabled and connected.
    /// </summary>
    public async Task<(bool Success, int LineCount, string Message)> FetchJournalHistoryAsync(DateTime? dateUtc = null, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, 0, "Frontier cAPI service disposed.");
        if (_fileWatcher.IsReplayMode)
            return (false, 0, "Frontier cAPI /journal paused during Replay Mode.");
        if (!_configService.Current.EnableFrontierCapi || !IsConnected)
            return (false, 0, "Frontier cAPI is disabled or not connected.");
        if (DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref _maintenanceUntilTicks))
            return (false, 0, "Frontier cAPI is temporarily paused (maintenance/rate-limit).");

        DateTime baseDt = dateUtc ?? DateTime.UtcNow;
        DateTime target = (baseDt.Kind == DateTimeKind.Local ? baseDt.ToUniversalTime() : baseDt).Date;
        string endpoint = string.Create(CultureInfo.InvariantCulture, $"/journal/{target:yyyy/MM/dd}");
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            CancellationToken effectiveCt = linkedCts.Token;

            string? token = await EnsureValidAccessTokenAsync(effectiveCt).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(token))
                return (false, 0, "Frontier cAPI token expired.");

            string activeToken = token;
            bool retriedUnauthorized = false;
            for (int attempt = 0; ; attempt++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, CapiBaseUrl + endpoint);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", activeToken);
                using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, effectiveCt).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.Unauthorized && !retriedUnauthorized)
                {
                    retriedUnauthorized = true;
                    string? refreshed = await EnsureValidAccessTokenAsync(effectiveCt, failedAccessToken: activeToken).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(refreshed))
                    {
                        activeToken = refreshed;
                        continue;
                    }
                    return (false, 0, "Frontier /journal unauthorized.");
                }
                if ((int)resp.StatusCode == 418)
                {
                    CommunitySyncHelpers.ExtendCooldownUntil(ref _maintenanceUntilTicks, DateTimeOffset.UtcNow.AddMinutes(10).UtcTicks);
                    UpdateStatus("Frontier cAPI en mantenimiento (HTTP 418).");
                    return (false, 0, LastStatus);
                }
                if ((int)resp.StatusCode == 429)
                {
                    TimeSpan delay = HttpClientHeaderDefaults.TryGetRetryAfterDelay(resp, TimeSpan.FromMinutes(10))
                        ?? TimeSpan.FromMinutes(2);
                    CommunitySyncHelpers.ExtendCooldownUntil(ref _maintenanceUntilTicks, DateTimeOffset.UtcNow.Add(delay).UtcTicks);
                    UpdateStatus("Frontier cAPI rate-limit (HTTP 429).");
                    return (false, 0, LastStatus);
                }
                if (resp.StatusCode == HttpStatusCode.NoContent)
                    return (true, 0, string.Create(CultureInfo.InvariantCulture, $"Frontier /journal ({target:yyyy-MM-dd}): no entries."));
                if (resp.StatusCode == HttpStatusCode.PartialContent)
                {
                    if (attempt < 4)
                    {
                        await Task.Delay(2500, effectiveCt).ConfigureAwait(false);
                        if (!_configService.Current.EnableFrontierCapi || _fileWatcher.IsReplayMode)
                            return (false, 0, "Frontier cAPI /journal cancelled.");
                        continue;
                    }
                    return (false, 0, string.Create(CultureInfo.InvariantCulture, $"Frontier /journal ({target:yyyy-MM-dd}): still assembling, try again shortly."));
                }
                if (!resp.IsSuccessStatusCode)
                    return (false, 0, $"Frontier /journal HTTP {(int)resp.StatusCode}");

                string raw = await HttpClientHeaderDefaults.ReadBoundedStringAsync(resp.Content, 15 * 1024 * 1024, effectiveCt).ConfigureAwait(false);
                var (lines, summary) = SummarizeJournalLines(raw, target);
                UpdateStatus(summary);
                return (true, lines, summary);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, 0, "Frontier /journal cancelled.");
        }
        catch (ObjectDisposedException)
        {
            return (false, 0, "Frontier cAPI service disposed.");
        }
        catch (Exception ex)
        {
            return (false, 0, $"Frontier /journal error: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
    }

    internal static (int LineCount, string Summary) SummarizeJournalLines(string rawJsonl, DateTime dateUtc)
    {
        int lineCount = 0, jumps = 0, scans = 0, organics = 0, missions = 0;
        long earnedCredits = 0;
        var systems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var reader = new StringReader(rawJsonl ?? "");
        while (reader.ReadLine() is { } rawLine)
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
                continue;
            lineCount++;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                string evt = GetStr(root, "event") ?? "";
                switch (evt)
                {
                    case "FSDJump":
                        jumps++;
                        string? sys = GetStr(root, "StarSystem");
                        if (!string.IsNullOrWhiteSpace(sys)) systems.Add(sys);
                        break;
                    case "Scan":
                        scans++;
                        break;
                    case "ScanOrganic":
                        if (string.Equals(GetStr(root, "ScanType"), "Analyse", StringComparison.OrdinalIgnoreCase))
                            organics++;
                        break;
                    case "MissionCompleted":
                        missions++;
                        earnedCredits = JournalEventHelpers.SaturatingAdd(earnedCredits, Math.Max(0L, GetLong(root, "Reward") ?? 0), 0, 0);
                        break;
                    case "RedeemVoucher":
                        earnedCredits = JournalEventHelpers.SaturatingAdd(earnedCredits, Math.Max(0L, GetLong(root, "Amount") ?? 0), 0, 0);
                        break;
                    case "MultiSellExplorationData" or "SellExplorationData":
                        earnedCredits = JournalEventHelpers.SaturatingAdd(earnedCredits, Math.Max(0L, GetLong(root, "TotalEarnings") ?? 0), 0, 0);
                        break;
                    case "SellOrganicData":
                        if (root.TryGetProperty("BioData", out var bioArr) && bioArr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var bio in bioArr.EnumerateArray())
                            {
                                if (bio.ValueKind != JsonValueKind.Object) continue;
                                earnedCredits = JournalEventHelpers.SaturatingAdd(earnedCredits, Math.Max(0L, GetLong(bio, "Value") ?? 0), Math.Max(0L, GetLong(bio, "Bonus") ?? 0), 0);
                            }
                        }
                        else
                        {
                            earnedCredits = JournalEventHelpers.SaturatingAdd(earnedCredits, Math.Max(0L, GetLong(root, "TotalEarnings") ?? 0), 0, 0);
                        }
                        break;
                }
            }
            catch
            {
                // Skip malformed line
            }
        }

        string summary = $"Frontier /journal ({dateUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}): {lineCount} events · {jumps} jumps ({systems.Count} systems) · {scans} scans · {organics} exo · {missions} missions · {earnedCredits:N0} CR earned";
        return (lineCount, summary);
    }

    private void ApplyCommunityGoalsJson(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return;

        var goals = new List<CommunityGoalItem>();
        if (root.TryGetProperty("activeInitiatives", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var g in arr.EnumerateArray())
            {
                string title = GetStr(g, "title") ?? "";
                if (string.IsNullOrWhiteSpace(title)) continue;
                string expiryRaw = GetStr(g, "expiry") ?? "";
                DateTimeOffset? expiryUtc = DateTimeOffset.TryParse(
                    expiryRaw,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal,
                    out var dt)
                    ? dt.ToUniversalTime()
                    : null;
                string expiryDisp = expiryUtc.HasValue
                    ? expiryUtc.Value.ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.CurrentCulture)
                    : expiryRaw;

                goals.Add(new CommunityGoalItem
                {
                    Id = GetLong(g, "id") ?? 0,
                    Title = title,
                    StarSystem = GetStr(g, "starsystem_name") ?? "",
                    StationName = GetStr(g, "market_name") ?? "",
                    ExpiryDisplay = expiryDisp,
                    ExpiryUtc = expiryUtc,
                    CurrentTotal = GetLong(g, "qty") ?? 0,
                    PlayerContribution = GetLong(g, "plr_contribution") ?? 0,
                    NumContributors = (int)Math.Clamp(GetLong(g, "contributors") ?? GetLong(g, "num_contributors") ?? 0, 0L, int.MaxValue),
                    TierReached = GetStr(g, "tier_reached") ?? GetStr(g, "current_tier") ?? "",
                    IsComplete = g.TryGetProperty("is_complete", out var cmp) && cmp.ValueKind == JsonValueKind.True
                });
            }
        }

        _fileWatcher.MergeCommunityGoals(goals, isAuthoritative: true);
    }

    internal void ApplyMarketJson(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("commodities", out var arr) ||
            arr.ValueKind != JsonValueKind.Array)
            return;

        string station = GetStr(root, "name") ?? _fileWatcher.State.StationName;
        var items = new List<MarketCommodityItem>();
        foreach (var c in arr.EnumerateArray())
        {
            string name = GetStr(c, "name") ?? "";
            if (string.IsNullOrWhiteSpace(name)) continue;
            items.Add(new MarketCommodityItem
            {
                Name = name,
                DisplayName = GetStr(c, "locName") ?? name,
                Category = GetStr(c, "categoryname") ?? "",
                DisplayCategory = GetStr(c, "categoryname") ?? "",
                BuyPrice = GetLong(c, "buyPrice") ?? 0,
                SellPrice = GetLong(c, "sellPrice") ?? 0,
                MeanPrice = GetLong(c, "meanPrice") ?? 0,
                Stock = GetLong(c, "stock") ?? 0,
                Demand = GetLong(c, "demand") ?? 0,
                StockBracket = (int)Math.Clamp(GetLong(c, "stockBracket") ?? 0, 0L, int.MaxValue),
                DemandBracket = (int)Math.Clamp(GetLong(c, "demandBracket") ?? 0, 0L, int.MaxValue)
            });
        }

        long? capiMarketId = GetLong(root, "id");
        if (items.Count == 0) return;
        _fileWatcher.ApplyCapiEnrichment(state =>
        {
            if (_fileWatcher.IsReplayMode) return;
            if (state.IsGameDetected && state.Docked && !string.IsNullOrWhiteSpace(state.StationName))
            {
                bool stationMismatch = !string.Equals(state.StationName, station, StringComparison.OrdinalIgnoreCase);
                bool sameMarketStation = string.Equals(state.Market.StationName, state.StationName, StringComparison.OrdinalIgnoreCase);
                bool marketIdMismatch = sameMarketStation && state.Market.MarketId.HasValue && capiMarketId.HasValue && state.Market.MarketId.Value != capiMarketId.Value;
                if (stationMismatch || marketIdMismatch)
                    return;
            }
            if (state.Market.Items.Count == 0 ||
                !string.Equals(state.Market.StationName, station, StringComparison.OrdinalIgnoreCase))
            {
                state.Market = new MarketSnapshot
                {
                    Timestamp = DateTimeOffset.UtcNow,
                    MarketId = capiMarketId,
                    DataSource = "cAPI",
                    StationName = station,
                    StarSystem = state.CurrentSystem,
                    Items = items
                };
            }
        });
    }

    private void ApplyShipyardJson(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("ships", out var shipsObj) ||
            shipsObj.ValueKind != JsonValueKind.Object ||
            !shipsObj.TryGetProperty("shipyard_list", out var listObj))
            return;

        string station = GetStr(root, "name") ?? _fileWatcher.State.StationName;
        var items = new List<ShipyardItem>();
        IEnumerable<JsonElement> entries = listObj.ValueKind switch
        {
            JsonValueKind.Object => listObj.EnumerateObject().Select(static p => p.Value),
            JsonValueKind.Array => listObj.EnumerateArray(),
            _ => Enumerable.Empty<JsonElement>()
        };

        foreach (var sh in entries)
        {
            string name = GetStr(sh, "name") ?? "";
            if (string.IsNullOrWhiteSpace(name)) continue;
            items.Add(new ShipyardItem
            {
                ShipType = name,
                DisplayName = name,
                ShipPrice = GetLong(sh, "basevalue") ?? 0
            });
        }

        long? capiMarketId = GetLong(root, "id");
        if (items.Count == 0) return;
        _fileWatcher.ApplyCapiEnrichment(state =>
        {
            if (_fileWatcher.IsReplayMode) return;
            if (state.IsGameDetected && state.Docked && !string.IsNullOrWhiteSpace(state.StationName))
            {
                bool stationMismatch = !string.Equals(state.StationName, station, StringComparison.OrdinalIgnoreCase);
                bool sameShipyardStation = string.Equals(state.Shipyard.StationName, state.StationName, StringComparison.OrdinalIgnoreCase);
                bool marketIdMismatch = sameShipyardStation && state.Shipyard.MarketId.HasValue && capiMarketId.HasValue && state.Shipyard.MarketId.Value != capiMarketId.Value;
                if (stationMismatch || marketIdMismatch)
                    return;
            }
            if (state.Shipyard.Items.Count <= 1 ||
                !string.Equals(state.Shipyard.StationName, station, StringComparison.OrdinalIgnoreCase))
            {
                state.Shipyard = new ShipyardSnapshot
                {
                    Timestamp = DateTimeOffset.UtcNow,
                    MarketId = capiMarketId,
                    DataSource = "cAPI",
                    StationName = station,
                    StarSystem = state.CurrentSystem,
                    Items = items
                };
            }
        });
    }

    // =========================================================================
    // Windows CurrentUser DPAPI token protection (System.Security.Cryptography.ProtectedData)
    // =========================================================================

    private bool SaveTokensToDiskUnderIoLock(CapiTokenStore tokens, long expectedEpoch)
    {
        string tempPath = $"{_tokenFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            string? tokenDir = Path.GetDirectoryName(_tokenFilePath);
            if (!string.IsNullOrWhiteSpace(tokenDir))
            {
                if (JournalEventHelpers.HasReparsePointInPath(tokenDir))
                    return false;
                Directory.CreateDirectory(tokenDir);
            }
            if (JournalEventHelpers.HasReparsePointInPath(_tokenFilePath))
                return false;
            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(tokens);
            try
            {
                byte[] encrypted = PlatformServices.SecretProtector.Protect(plain);
                if (OperatingSystem.IsWindows())
                {
                    using var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    fs.Write(encrypted);
                    fs.Flush(flushToDisk: true);
                }
                else
                {
                    var fsOptions = new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.Write,
                        Share = FileShare.None,
                        UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                    };
                    using var fs = new FileStream(tempPath, fsOptions);
                    fs.Write(encrypted);
                    fs.Flush(flushToDisk: true);
                }
                if (Volatile.Read(ref _disposed) != 0 || Interlocked.Read(ref _authEpoch) != expectedEpoch)
                    return false;
                File.Move(tempPath, _tokenFilePath, overwrite: true);
                return true;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("FrontierCapi", $"Failed to save DPAPI-protected cAPI tokens: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
            return false;
        }
    }

    private void LoadTokensFromDisk()
    {
        lock (_tokenIoLock)
        {
            try
            {
                if (JournalEventHelpers.HasReparsePointInPath(_tokenFilePath))
                    return;
                var fi = new FileInfo(_tokenFilePath);
                if (!fi.Exists || fi.Length == 0 || fi.Length > 256 * 1024)
                {
                    if (fi.Exists && fi.Length > 256 * 1024)
                        AppDiagnosticsLogger.Warn("FrontierCapi", $"Skipping oversized cAPI token file ({fi.Length} bytes).");
                    return;
                }
                byte[] encrypted = File.ReadAllBytes(_tokenFilePath);
                byte[] plain = PlatformServices.SecretProtector.Unprotect(encrypted);
                try
                {
                    _tokens = JsonSerializer.Deserialize<CapiTokenStore>(plain);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plain);
                }
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("FrontierCapi", $"Failed to load DPAPI-protected cAPI tokens: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
                _tokens = null;
            }
        }
    }

    private static string GenerateBase64UrlRandom(int byteCount) =>
        Base64UrlEncode(RandomNumberGenerator.GetBytes(byteCount));

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string DecodeHexUtf8(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex) || hex.Length % 2 != 0)
            return hex ?? "";
        try
        {
            byte[] bytes = Convert.FromHexString(hex);
            return Encoding.UTF8.GetString(bytes).Trim();
        }
        catch
        {
            return hex;
        }
    }

    private void UpdateStatus(string status)
    {
        LastStatus = status;
        if (Volatile.Read(ref _disposed) != 0)
            return;

        foreach (var handler in Delegate.EnumerateInvocationList(StatusChanged))
        {
            try { handler.Invoke(); }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("FrontierCapi", $"StatusChanged handler failed: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
            }
        }
    }

    internal void SetTokensForTest(string accessToken, string refreshToken = "test-refresh")
    {
        lock (_tokenStateLock)
        {
            _tokens = new CapiTokenStore
            {
                AccessToken = accessToken,
                RefreshToken = refreshToken,
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1)
            };
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        Interlocked.Increment(ref _authEpoch);
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _disposeCts.Dispose(); } catch { }
        _httpClient.Dispose();
    }
}
