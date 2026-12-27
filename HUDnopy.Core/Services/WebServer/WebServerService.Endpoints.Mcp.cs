// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/WebServer/WebServerService.Endpoints.Mcp.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Thin loopback-only Kestrel adapter for the opt-in local MCP server
//              (POST /mcp) with strict 64 KiB body bounds.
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
    private HudnopyMcpServerService? _mcpServer;

    private HudnopyMcpServerService GetOrCreateMcpServer()
    {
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

        return Interlocked.CompareExchange(ref _mcpServer, created, null) ?? created;
    }

    private void MapMcpEndpoints(WebApplication app)
    {
        app.MapPost("/mcp", async context =>
        {
            bool mcpEnabled;
            lock (ConfigService.StateSyncRoot)
                mcpEnabled = _configService.Current.EnableMcpServer;
            if (!mcpEnabled)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            string remoteIp = NormalizeRemoteIp(context.Connection.RemoteIpAddress);
            if (!IsLoopbackIp(remoteIp))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } maxBody)
                maxBody.MaxRequestBodySize = McpServerConstants.MaxRequestBytes + 1;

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
                return;
            }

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

            var result = GetOrCreateMcpServer().HandleJsonRpc(rawJson);
            context.Response.StatusCode = result.HttpStatusCode;
            if (result.ResponseJson is not null)
            {
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsync(result.ResponseJson, Encoding.UTF8, context.RequestAborted).ConfigureAwait(false);
            }
        });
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
