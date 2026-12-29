// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/WebServer/WebServerService.Endpoints.Mcp.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Thin loopback-only Kestrel adapter for the opt-in local MCP server
//              (POST/GET/DELETE /mcp) with 64 KiB body bounds, Streamable HTTP
//              session tracking, and Server-Sent Events notifications.
// -----------------------------------------------------------------------------

using System;
using System.Buffers;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Services.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace HUDnopy.Services;

public partial class WebServerService
{
    private static readonly TimeSpan McpSseWriteTimeout = TimeSpan.FromSeconds(5);

    private HudnopyMcpServerService? _mcpServer;

    private HudnopyMcpServerService? GetOrCreateMcpServer()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return null;

        var existing = Volatile.Read(ref _mcpServer);
        if (existing is not null)
            return existing;

        var created = new HudnopyMcpServerService(new McpRuntimeContext
        {
            Config = _configService,
            FileWatcher = _fileWatcher,
            Alerts = _alertService,
            StreamerPrivacy = _streamerPrivacy,
            GetSessionLedger = () => _sessionLedger,
            GetFieldNotes = () => _fieldNotes,
            GetTacticalEncounters = () => _tacticalEncounters,
            GetRouteFeeder = () => _routeFeeder,
            GetShipAutonomy = () => _shipAutonomy,
            GetSpanshFactionsDump = () => SpanshFactionsDump
        });

        var winner = Interlocked.CompareExchange(ref _mcpServer, created, null);
        if (winner is not null)
        {
            created.Dispose();
            return Volatile.Read(ref _disposed) != 0 ? null : winner;
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            if (Interlocked.CompareExchange(ref _mcpServer, null, created) == created)
                created.Dispose();
            return null;
        }

        return created;
    }

    private void MapMcpEndpoints(WebApplication app)
    {
        app.MapPost("/mcp", async context =>
        {
            var (ok, sessionId) = await TryValidateMcpRequestHeadersAsync(context).ConfigureAwait(false);
            if (!ok)
                return;

            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } maxBody)
                maxBody.MaxRequestBodySize = McpServerConstants.MaxRequestBytes + 1;

            if (context.Request.ContentLength is long contentLen && contentLen > McpServerConstants.MaxRequestBytes)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                await WriteJsonAsync(context, new { error = "MCP request payload exceeds 64 KiB limit." }).ConfigureAwait(false);
                return;
            }

            var (tooLarge, rawJson) = await ReadBoundedUtf8BodyAsync(context.Request.Body, McpServerConstants.MaxRequestBytes, context.RequestAborted)
                .ConfigureAwait(false);
            if (tooLarge)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                await WriteJsonAsync(context, new { error = "MCP request payload exceeds 64 KiB limit." }).ConfigureAwait(false);
                return;
            }

            bool mcpStillEnabled;
            lock (ConfigService.StateSyncRoot)
                mcpStillEnabled = _configService.Current.EnableMcpServer;
            if (!mcpStillEnabled)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var mcpServer = GetOrCreateMcpServer();
            if (mcpServer is null)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }

            var result = mcpServer.HandleJsonRpc(rawJson, sessionId);
            context.Response.StatusCode = result.HttpStatusCode;
            if (result.SessionId is not null)
                context.Response.Headers[McpServerConstants.SessionIdHeader] = result.SessionId;

            if (result.ResponseJson is not null)
            {
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsync(result.ResponseJson, Encoding.UTF8, context.RequestAborted).ConfigureAwait(false);
            }
        });

        app.MapGet("/mcp", async context =>
        {
            var (ok, sessionId) = await TryValidateMcpRequestHeadersAsync(context).ConfigureAwait(false);
            if (!ok)
                return;

            if (!AcceptsEncoding(context.Request.Headers.Accept.ToString(), "text/event-stream"))
            {
                context.Response.StatusCode = StatusCodes.Status406NotAcceptable;
                await WriteJsonAsync(context, new { error = "Accept header must include text/event-stream." }).ConfigureAwait(false);
                return;
            }

            if (string.IsNullOrEmpty(sessionId))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(context, new { error = $"{McpServerConstants.SessionIdHeader} header is required." }).ConfigureAwait(false);
                return;
            }

            var server = Volatile.Read(ref _mcpServer);
            if (server is null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            bool sseStillEnabled;
            lock (ConfigService.StateSyncRoot)
                sseStillEnabled = _configService.Current.EnableMcpServer;
            if (!sseStillEnabled)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var openStatus = server.TryOpenSseStream(sessionId, out var stream);
            if (openStatus != McpSseOpenStatus.Opened || stream is null)
            {
                context.Response.StatusCode = openStatus switch
                {
                    McpSseOpenStatus.SessionNotFound => StatusCodes.Status404NotFound,
                    McpSseOpenStatus.TooManyClients => StatusCodes.Status429TooManyRequests,
                    _ => StatusCodes.Status503ServiceUnavailable
                };
                return;
            }

            try
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = "text/event-stream; charset=utf-8";
                context.Response.Headers.CacheControl = "no-store, no-cache";
                context.Response.Headers["X-Accel-Buffering"] = "no";
                context.Response.Headers[McpServerConstants.SessionIdHeader] = sessionId;
                context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stream.CancellationToken);
                var linkedCt = linkedCts.Token;

                await WriteSseFrameAsync(context.Response, ": connected\n\n", linkedCt).ConfigureAwait(false);

                var reader = stream.Reader;
                var batch = new StringBuilder();
                while (!linkedCt.IsCancellationRequested)
                {
                    batch.Clear();
                    while (reader.TryRead(out string? readyPayload))
                    {
                        batch.Append("event: message\ndata: ").Append(readyPayload).Append("\n\n");
                    }
                    if (batch.Length > 0)
                    {
                        await WriteSseFrameAsync(context.Response, batch.ToString(), linkedCt).ConfigureAwait(false);
                        continue;
                    }

                    using var keepAliveCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCt);
                    keepAliveCts.CancelAfter(McpServerConstants.SseKeepAliveInterval);

                    bool hasItem;
                    try
                    {
                        hasItem = await reader.WaitToReadAsync(keepAliveCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!linkedCt.IsCancellationRequested)
                    {
                        await WriteSseFrameAsync(context.Response, ": ping\n\n", linkedCt).ConfigureAwait(false);
                        continue;
                    }

                    if (!hasItem)
                        break;

                    while (reader.TryRead(out string? payload))
                    {
                        batch.Append("event: message\ndata: ").Append(payload).Append("\n\n");
                    }
                    if (batch.Length > 0)
                        await WriteSseFrameAsync(context.Response, batch.ToString(), linkedCt).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on client disconnect, DELETE /mcp, or server shutdown.
            }
            catch (IOException)
            {
                // Client dropped the TCP connection mid-write.
            }
            finally
            {
                server.ReleaseSseStream(stream);
                stream.Dispose();
            }
        });

        app.MapDelete("/mcp", async context =>
        {
            var (ok, sessionId) = await TryValidateMcpRequestHeadersAsync(context).ConfigureAwait(false);
            if (!ok)
                return;

            if (string.IsNullOrEmpty(sessionId))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonAsync(context, new { error = $"{McpServerConstants.SessionIdHeader} header is required." }).ConfigureAwait(false);
                return;
            }

            bool removed = Volatile.Read(ref _mcpServer)?.TerminateSession(sessionId) ?? false;
            context.Response.StatusCode = removed
                ? StatusCodes.Status204NoContent
                : StatusCodes.Status404NotFound;
        });
    }

    private async Task<(bool Ok, string? SessionId)> TryValidateMcpRequestHeadersAsync(HttpContext context)
    {
        bool mcpEnabled;
        lock (ConfigService.StateSyncRoot)
            mcpEnabled = _configService.Current.EnableMcpServer;
        if (!mcpEnabled)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return (false, null);
        }

        string remoteIp = NormalizeRemoteIp(context.Connection.RemoteIpAddress);
        if (!IsLoopbackIp(remoteIp))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return (false, null);
        }

        // MCP 2025-06-18+ Streamable HTTP: an invalid or unsupported MCP-Protocol-Version header MUST yield 400.
        // A missing header is tolerated (the transport then assumes the 2025-03-26 revision).
        string? requestedProtocolHeader = context.Request.Headers[McpServerConstants.ProtocolVersionHeader].ToString();
        if (!string.IsNullOrWhiteSpace(requestedProtocolHeader) &&
            !McpServerConstants.IsSupportedProtocolVersion(requestedProtocolHeader.Trim()))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new
            {
                error = "Unsupported MCP-Protocol-Version.",
                supported = McpServerConstants.SupportedProtocolVersions
            }).ConfigureAwait(false);
            return (false, null);
        }

        var sessionValues = context.Request.Headers[McpServerConstants.SessionIdHeader];
        if (sessionValues.Count > 1)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonAsync(context, new { error = $"Duplicate {McpServerConstants.SessionIdHeader} header." }).ConfigureAwait(false);
            return (false, null);
        }

        string? sessionId = null;
        if (sessionValues.Count == 1)
        {
            string rawSession = (sessionValues[0] ?? "").Trim();
            if (rawSession.Length > 0)
            {
                if (rawSession.Length > 128 || !IsSafeHeaderToken(rawSession))
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new { error = $"Invalid {McpServerConstants.SessionIdHeader} header." }).ConfigureAwait(false);
                    return (false, null);
                }
                sessionId = rawSession;
            }
        }

        return (true, sessionId);
    }

    private static async Task WriteSseFrameAsync(HttpResponse response, string frame, CancellationToken linkedCt)
    {
        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCt);
        writeCts.CancelAfter(McpSseWriteTimeout);
        await response.WriteAsync(frame, Encoding.UTF8, writeCts.Token).ConfigureAwait(false);
        await response.Body.FlushAsync(writeCts.Token).ConfigureAwait(false);
    }

    private static bool IsSafeHeaderToken(string value)
    {
        foreach (char c in value)
        {
            if (c <= 0x20 || c >= 0x7F)
                return false;
        }
        return true;
    }

    private static async Task<(bool TooLarge, string Text)> ReadBoundedUtf8BodyAsync(Stream body, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            int totalRead = 0;
            int read;
            while ((read = await body.ReadAsync(buffer.AsMemory(0, 8192), ct).ConfigureAwait(false)) > 0)
            {
                totalRead += read;
                if (totalRead > maxBytes)
                    return (true, "");
                ms.Write(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        string text = ms.TryGetBuffer(out ArraySegment<byte> seg)
            ? Encoding.UTF8.GetString(seg.AsSpan())
            : Encoding.UTF8.GetString(ms.ToArray());
        return (false, text);
    }
}
