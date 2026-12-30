// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/WebServer/WebServerService.Security.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: HTTPS certificate management, LAN PIN/cookie middleware, IP blocking,
//              client session controls, login page rendering, and HTTP JSON helpers.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using HUDnopy.Localization;

namespace HUDnopy.Services;

public partial class WebServerService
{
    public bool TryTrustCertificate(out string message)
    {
        var cert = _certificate;
        if (cert is null)
        {
            message = "Start the Web HUD server first to generate the HTTPS certificate.";
            return false;
        }
        return WebHttpsCertificate.TrustInCurrentUserRoot(cert, out message);
    }

    public bool TryUntrustCertificate(out string message)
    {
        var cert = _certificate;
        if (cert is null)
        {
            message = "No active HTTPS certificate.";
            return false;
        }
        return WebHttpsCertificate.UntrustFromCurrentUserRoot(cert, out message);
    }

    /// <summary>
    /// Exports only the public X.509 certificate (.cer, no private key) for installation on mobile/tablet devices.
    /// </summary>
    public bool TryExportCertificateCer(string destinationPath, out string message)
    {
        var cert = _certificate;
        if (cert is null)
        {
            message = "No active HTTPS certificate.";
            return false;
        }
        try
        {
            string? destDir = Path.GetDirectoryName(destinationPath);
            if ((!string.IsNullOrEmpty(destDir) && JournalEventHelpers.HasReparsePointInPath(destDir)) ||
                JournalEventHelpers.HasReparsePointInPath(destinationPath))
            {
                message = "Refusing to write certificate to a reparse point.";
                return false;
            }
            byte[] derBytes = cert.Export(X509ContentType.Cert);
            string tempPath = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var fs = new FileStream(tempPath, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None
                }))
                {
                    fs.Write(derBytes);
                    fs.Flush(flushToDisk: true);
                }
                File.Move(tempPath, destinationPath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                throw;
            }
            message = destinationPath;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or ObjectDisposedException)
        {
            message = AppDiagnosticsLogger.SanitizeText(ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Regenerates the 8-digit session code without restarting Kestrel and disconnects active WebSocket clients.
    /// </summary>
    public async Task<string?> RegenerateSessionCodeAsync()
    {
        if (_accessControl is null)
            return null;

        string newCode = _accessControl.RegenerateCode();
        await DisconnectAllClientsAsync().ConfigureAwait(false);
        RaiseServerStatusChanged();
        return newCode;
    }

    /// <summary>
    /// Returns a snapshot of all currently connected WebSocket HUD clients ordered by connection time.
    /// </summary>
    public IReadOnlyList<WebClientInfo> GetConnectedClients() =>
        _sockets
            .OrderBy(kv => kv.Value.ConnectedAtUtc)
            .Select(kv => new WebClientInfo(kv.Key, kv.Value.RemoteAddress, kv.Value.DeviceLabel, kv.Value.ConnectedAtUtc))
            .ToArray();

    /// <summary>
    /// Returns all currently blocked IP addresses for this server session.
    /// </summary>
    public IReadOnlyList<string> GetBlockedIps() =>
        _blockedIps.Keys.OrderBy(static ip => ip, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>
    /// Blocks a non-loopback IP address for the current session and disconnects all active sockets from that IP.
    /// </summary>
    public async Task<bool> BlockIpAsync(string ip)
    {
        if (string.IsNullOrWhiteSpace(ip))
            return false;
        string normalized = WebAccessControl.NormalizeIpKey(ip);
        if (IsLoopbackIp(normalized))
            return false;

        _blockedIps[normalized] = 0;
        _accessControl?.RevokeTokensForIp(normalized);
        var closeTasks = new List<Task>();
        var revokedTokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, client) in _sockets)
        {
            if (string.Equals(client.RemoteAddress, normalized, StringComparison.OrdinalIgnoreCase) &&
                _sockets.TryRemove(id, out var removed))
            {
                if (!string.IsNullOrEmpty(removed.SessionToken))
                    revokedTokens.Add(removed.SessionToken);
                closeTasks.Add(CloseClientSafelyAsync(removed));
            }
        }
        foreach (string token in revokedTokens)
            _accessControl?.RevokeToken(token);
        foreach (var (hwId, hwClient) in _hardwareSockets)
        {
            if ((string.Equals(hwClient.RemoteAddress, normalized, StringComparison.OrdinalIgnoreCase) ||
                 (!string.IsNullOrEmpty(hwClient.SessionToken) && revokedTokens.Contains(hwClient.SessionToken))) &&
                _hardwareSockets.TryRemove(hwId, out var removedHw))
            {
                closeTasks.Add(CloseClientSafelyAsync(removedHw));
            }
        }
        if (closeTasks.Count > 0)
            await Task.WhenAll(closeTasks).ConfigureAwait(false);
        if (_sockets.IsEmpty)
            PauseRadioSpectrumTimerIfIdle();
        if (_hardwareSockets.IsEmpty)
            Volatile.Write(ref _lastHardwareBroadcastBytes, null);

        RaiseServerStatusChanged();
        return true;
    }

    /// <summary>
    /// Removes a single IP address from the session blocklist.
    /// </summary>
    public bool UnblockIp(string ip)
    {
        if (string.IsNullOrWhiteSpace(ip))
            return false;
        string normalized = WebAccessControl.NormalizeIpKey(ip);
        if (!_blockedIps.TryRemove(normalized, out _))
            return false;
        RaiseServerStatusChanged();
        return true;
    }

    /// <summary>
    /// Clears all blocked IP addresses for the current session.
    /// </summary>
    public int UnblockAllIps()
    {
        int count = _blockedIps.Count;
        if (count == 0)
            return 0;
        _blockedIps.Clear();
        RaiseServerStatusChanged();
        return count;
    }

    /// <summary>
    /// Gracefully disconnects a single WebSocket HUD client by its identifier and revokes its session token.
    /// </summary>
    private static async Task CloseClientSafelyAsync(
        WebSocketClient client,
        WebSocketCloseStatus status = WebSocketCloseStatus.PolicyViolation,
        string reason = "Disconnected by host")
    {
        client.CompleteOutbound();
        bool locked = false;
        bool closeSent = false;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            locked = await client.SendLock.WaitAsync(TimeSpan.FromMilliseconds(350), cts.Token).ConfigureAwait(false);
            if (locked && client.Socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await client.Socket.CloseOutputAsync(status, reason, cts.Token).ConfigureAwait(false);
                closeSent = true;
            }
            else if (client.Socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                client.Socket.Abort();
            }
        }
        catch
        {
            try { client.Socket.Abort(); } catch { }
        }
        finally
        {
            if (locked)
            {
                try { client.SendLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
        if (closeSent && client.Socket.State == WebSocketState.CloseSent)
        {
            // Give the peer a brief window to receive the Close frame and complete the RFC 6455 handshake before aborting.
            for (int i = 0; i < 12 && client.Socket.State == WebSocketState.CloseSent; i++)
            {
                await Task.Delay(25).ConfigureAwait(false);
            }
        }
        if (client.Socket.State != WebSocketState.Closed)
        {
            try { client.Socket.Abort(); } catch { }
        }
        try { client.DisconnectCts.Cancel(); } catch (ObjectDisposedException) { }
    }

    public async Task<bool> DisconnectClientAsync(Guid clientId)
    {
        if (!_sockets.TryRemove(clientId, out var client))
            return false;

        string? revokedToken = client.SessionToken;
        _accessControl?.RevokeToken(revokedToken);
        var closeTasks = new List<Task> { CloseClientSafelyAsync(client) };

        // Also close any sibling WebSocket or hardware WebSocket connections sharing the same revoked session token.
        if (!string.IsNullOrEmpty(revokedToken))
        {
            foreach (var (otherId, otherClient) in _sockets)
            {
                if (string.Equals(otherClient.SessionToken, revokedToken, StringComparison.Ordinal) &&
                    _sockets.TryRemove(otherId, out var removedSibling))
                {
                    closeTasks.Add(CloseClientSafelyAsync(removedSibling));
                }
            }
            foreach (var (hwId, hwClient) in _hardwareSockets)
            {
                if (string.Equals(hwClient.SessionToken, revokedToken, StringComparison.Ordinal) &&
                    _hardwareSockets.TryRemove(hwId, out var removedHw))
                {
                    closeTasks.Add(CloseClientSafelyAsync(removedHw));
                }
            }
        }

        await Task.WhenAll(closeTasks).ConfigureAwait(false);
        if (_sockets.IsEmpty)
            PauseRadioSpectrumTimerIfIdle();
        if (_hardwareSockets.IsEmpty)
            Volatile.Write(ref _lastHardwareBroadcastBytes, null);
        RaiseServerStatusChanged();
        return true;
    }

    /// <summary>
    /// Gracefully disconnects all currently connected WebSocket HUD clients and revokes all active session tokens.
    /// </summary>
    public async Task<int> DisconnectAllClientsAsync()
    {
        _accessControl?.RevokeAllSessions();
        var closeTasks = new List<Task>(_sockets.Count + _hardwareSockets.Count);
        foreach (var (id, _) in _sockets)
        {
            if (_sockets.TryRemove(id, out var removed))
                closeTasks.Add(CloseClientSafelyAsync(removed));
        }
        foreach (var (hwId, _) in _hardwareSockets)
        {
            if (_hardwareSockets.TryRemove(hwId, out var removedHw))
                closeTasks.Add(CloseClientSafelyAsync(removedHw));
        }
        if (closeTasks.Count > 0)
            await Task.WhenAll(closeTasks).ConfigureAwait(false);
        if (_sockets.IsEmpty)
            PauseRadioSpectrumTimerIfIdle();
        if (_hardwareSockets.IsEmpty)
            Volatile.Write(ref _lastHardwareBroadcastBytes, null);
        RaiseServerStatusChanged();
        return closeTasks.Count;
    }

    private static Task WriteJsonAsync<T>(HttpContext context, T payload, bool camelCase = false)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        return JsonSerializer.SerializeAsync(
            context.Response.Body,
            payload,
            camelCase ? CamelCaseJsonOptions : null,
            context.RequestAborted);
    }

    private static Task WriteJsonAsync<T>(HttpContext context, T payload, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        return JsonSerializer.SerializeAsync(
            context.Response.Body,
            payload,
            typeInfo,
            context.RequestAborted);
    }

    private static async Task<(bool IsValid, JsonDocument? Document)> TryReadOptionalJsonBodyAsync(HttpContext context)
    {
        try
        {
            using var ms = new MemoryStream();
            await context.Request.Body.CopyToAsync(ms, context.RequestAborted).ConfigureAwait(false);
            if (ms.Length == 0)
                return (true, null);

            var doc = JsonDocument.Parse(ms.GetBuffer().AsMemory(0, (int)ms.Length));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                doc.Dispose();
                return (false, null);
            }
            return (true, doc);
        }
        catch (BadHttpRequestException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return (false, null);
        }
    }

    private static async Task<JsonDocument?> TryReadJsonBodyAsync(HttpContext context)
    {
        try
        {
            var doc = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                doc.Dispose();
                return null;
            }
            return doc;
        }
        catch (BadHttpRequestException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static bool? GetOptionalBool(JsonElement root, string prop)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(prop, out var el))
            return null;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static bool IsValidHexColor(string? hex) => ConfigService.IsValidHexColor(hex, allowAlpha: false);


    private void ConfigureSecurityMiddleware(WebApplication app, WebAccessControl? access)
    {
            app.Use(async (context, next) =>
            {
                string remoteIp = NormalizeRemoteIp(context.Connection.RemoteIpAddress);
                if (!IsLoopbackIp(remoteIp) && _blockedIps.ContainsKey(remoteIp))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                string host = context.Request.Host.Host;
                bool isValidHost = string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase);
                if (!isValidHost && IPAddress.TryParse(host, out var parsedHost))
                {
                    string unbracketed = host.StartsWith('[') && host.EndsWith(']') ? host[1..^1] : host;
                    isValidHost = string.Equals(parsedHost.ToString(), unbracketed, StringComparison.OrdinalIgnoreCase);
                }
                if (!isValidHost)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers.XContentTypeOptions = "nosniff";
                context.Response.Headers["Referrer-Policy"] = "no-referrer";
                context.Response.Headers.XFrameOptions = "DENY";
                context.Response.Headers.ContentSecurityPolicy =
                    $"default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; media-src 'self' https: blob:; connect-src 'self' wss://{context.Request.Host.Value}; base-uri 'none'; form-action 'self'; object-src 'none'; frame-ancestors 'none'";
                bool isMcpRoute = context.Request.Path == "/mcp" || context.Request.Path == "/mcp/";
                bool isPrometheusRoute = context.Request.Path == "/metrics" || context.Request.Path == "/metrics/";
                if (context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) || isMcpRoute || isPrometheusRoute)
                {
                    string fetchSite = context.Request.Headers["Sec-Fetch-Site"].ToString();
                    if (!string.IsNullOrEmpty(fetchSite) &&
                        !string.Equals(fetchSite, "same-origin", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(fetchSite, "none", StringComparison.OrdinalIgnoreCase))
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return;
                    }
                }
                bool enableHardwareApi, enableHardwareActions, enableMcpServer, enablePrometheusMetrics, enableWingSync, enableObsOverlay;
                string wingSyncMode;
                lock (ConfigService.StateSyncRoot)
                {
                    var cfg = _configService.Current;
                    enableHardwareApi = cfg.EnableHardwareApi;
                    enableHardwareActions = cfg.EnableHardwareActions;
                    enableMcpServer = cfg.EnableMcpServer;
                    enablePrometheusMetrics = cfg.EnablePrometheusMetrics;
                    enableWingSync = cfg.EnableWingSync;
                    wingSyncMode = cfg.WingSyncMode;
                    enableObsOverlay = cfg.EnableObsOverlay;
                }
                bool isHardwareActionRoute = context.Request.Path == "/api/hardware/action" ||
                    context.Request.Path == "/api/hardware/action/";
                bool isHardwareWsRoute = context.Request.Path == "/ws/hardware" ||
                    context.Request.Path == "/ws/hardware/";
                bool isHardwareReadRoute = context.Request.Path == "/api/hardware/state" ||
                    context.Request.Path == "/api/hardware/state/" ||
                    context.Request.Path == "/api/hardware/catalog" ||
                    context.Request.Path == "/api/hardware/catalog/" ||
                    context.Request.Path.StartsWithSegments("/api/hardware/icon", StringComparison.OrdinalIgnoreCase) ||
                    isHardwareWsRoute;
                bool isPrometheusLoopbackGet = enablePrometheusMetrics &&
                    IsLoopbackIp(remoteIp) &&
                    (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)) &&
                    isPrometheusRoute;
                bool isHardwareLoopbackReadOnly = enableHardwareApi &&
                    IsLoopbackIp(remoteIp) &&
                    HttpMethods.IsGet(context.Request.Method) &&
                    isHardwareReadRoute;
                bool isHardwareLoopbackAction = enableHardwareApi &&
                    enableHardwareActions &&
                    IsLoopbackIp(remoteIp) &&
                    HttpMethods.IsPost(context.Request.Method) &&
                    isHardwareActionRoute;
                bool isMcpPath = isMcpRoute &&
                    (HttpMethods.IsPost(context.Request.Method) ||
                     HttpMethods.IsGet(context.Request.Method) ||
                     HttpMethods.IsDelete(context.Request.Method));
                bool isMcpLoopbackRequest = enableMcpServer &&
                    IsLoopbackIp(remoteIp) &&
                    isMcpPath;
                bool isWingHostWs = enableWingSync &&
                    string.Equals(wingSyncMode, "host", StringComparison.OrdinalIgnoreCase) &&
                    context.WebSockets.IsWebSocketRequest &&
                    context.Request.Path == "/ws/wing" &&
                    string.IsNullOrEmpty(context.Request.Headers.Origin.ToString());
                if ((!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method)) ||
                    context.WebSockets.IsWebSocketRequest ||
                    isMcpPath ||
                    isPrometheusRoute)
                {
                    string origin = context.Request.Headers.Origin.ToString();
                    string expectedOrigin = $"https://{context.Request.Host.Value}";
                    bool allowOriginlessHardwareWs = isHardwareWsRoute &&
                        IsLoopbackIp(remoteIp) &&
                        HttpMethods.IsGet(context.Request.Method) &&
                        string.IsNullOrEmpty(origin);
                    bool allowOriginlessHardwareAction = isHardwareActionRoute &&
                        HttpMethods.IsPost(context.Request.Method) &&
                        IsLoopbackIp(remoteIp) &&
                        string.IsNullOrEmpty(origin);
                    bool allowOriginlessMcp = isMcpPath &&
                        IsLoopbackIp(remoteIp) &&
                        string.IsNullOrEmpty(origin);
                    bool allowOriginlessPrometheus = isPrometheusRoute &&
                        (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)) &&
                        IsLoopbackIp(remoteIp) &&
                        string.IsNullOrEmpty(origin);
                    if (!allowOriginlessHardwareWs && !allowOriginlessHardwareAction && !allowOriginlessMcp && !allowOriginlessPrometheus && !isWingHostWs && !string.Equals(origin, expectedOrigin, StringComparison.OrdinalIgnoreCase))
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return;
                    }
                }
                if (!enableHardwareApi && IsLoopbackIp(remoteIp) && (isHardwareReadRoute || isHardwareActionRoute))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                if (!enableHardwareActions && IsLoopbackIp(remoteIp) && isHardwareActionRoute)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                if (!enableMcpServer && IsLoopbackIp(remoteIp) && isMcpPath)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                if (!enablePrometheusMetrics && IsLoopbackIp(remoteIp) && isPrometheusRoute)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                bool isObsLoopbackReadOnly = enableObsOverlay &&
                    IsLoopbackIp(remoteIp) &&
                    HttpMethods.IsGet(context.Request.Method) &&
                    (context.Request.Path == "/obs-overlay" ||
                     context.Request.Path == "/obs-overlay.js" ||
                     context.Request.Path == "/api/obs-state");

                if (!isObsLoopbackReadOnly && !isHardwareLoopbackReadOnly && !isHardwareLoopbackAction && !isMcpLoopbackRequest && !isPrometheusLoopbackGet && !isWingHostWs && access is not null &&
                    context.Request.Path != "/login" && context.Request.Path != "/favicon.ico" &&
                    context.Request.Path != "/manifest.json" && context.Request.Path != "/sw.js" &&
                    context.Request.Path != "/icon.svg" && context.Request.Path != "/icon-192.png" &&
                    context.Request.Path != "/icon-512.png" && context.Request.Path != "/apple-touch-icon.png" &&
                    access.GetExpiry(context.Request.Cookies["hudnopy-session"]) is null)
                {
                    if (HttpMethods.IsGet(context.Request.Method) && context.Request.Path == "/")
                        context.Response.Redirect("/login");
                    else
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
                try
                {
                    await next(context);
                }
                catch (BadHttpRequestException ex) when (!context.RequestAborted.IsCancellationRequested)
                {
                    if (!context.Response.HasStarted)
                    {
                        context.Response.StatusCode = ex.StatusCode;
                        await WriteJsonAsync(context, new { ok = false, message = "Invalid or oversized request." });
                    }
                }
                catch (InvalidDataException) when (!context.RequestAborted.IsCancellationRequested)
                {
                    if (!context.Response.HasStarted)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        await WriteJsonAsync(context, new { ok = false, message = "Malformed request body." });
                    }
                }
                catch (Exception ex) when (!context.RequestAborted.IsCancellationRequested)
                {
                    // Log only Method + Path (never QueryString, Body, or Cookies) to protect privacy
                    AppDiagnosticsLogger.Error("WebServer.HTTP", $"Unhandled error on {context.Request.Method} {context.Request.Path}.", ex);
                    if (!context.Response.HasStarted)
                    {
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        await WriteJsonAsync(context, new { ok = false, message = "Internal server error." });
                    }
                }
            });
    }

    private async Task WriteLoginPageAsync(HttpContext context, string? errorKey)
    {
        string language;
        lock (ConfigService.StateSyncRoot)
            language = _configService.Current.InterfaceLanguage;
        var text = SettingsTranslations.ForLanguage(language);
        string Encode(string value) => HtmlEncoder.Default.Encode(value);
        string error = errorKey is null ? "" : $"<p role=\"alert\">{Encode(text[errorKey])}</p>";
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.WriteAsync($$"""
            <!doctype html><html lang="{{Encode(language)}}"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1"><link rel="icon" href="/favicon.ico" type="image/x-icon"><title>HUDnopy</title>
            <style>body{font:16px sans-serif;background:#090c10;color:#eee;display:grid;place-items:center;min-height:90vh}
            main{border:1px solid #ff7100;padding:24px;max-width:28rem}input,button{font:inherit;padding:10px;margin-top:12px}
            label{display:block}p{color:#ff8585}</style></head><body><main>
            <h1>{{Encode(text["accessLoginTitle"])}}</h1>{{error}}
            <form method="post" action="/login"><label for="code">{{Encode(text["accessCodeLabel"])}}</label>
            <input id="code" name="code" type="password" inputmode="numeric" pattern="[0-9]{8}" maxlength="8" required autocomplete="one-time-code">
            <button type="submit">{{Encode(text["accessLoginButton"])}}</button></form></main></body></html>
            """, context.RequestAborted);
    }

    private static byte[]? LoadFaviconBytes()
    {
        try
        {
            using Stream? stream = typeof(WebServerService).Assembly.GetManifestResourceStream("HUDnopy.HUDnopy.ico");
            if (stream is not null)
            {
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                return ms.ToArray();
            }
        }
        catch
        {
        }
        return null;
    }

}
