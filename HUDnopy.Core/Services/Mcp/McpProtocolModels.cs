// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Mcp/McpProtocolModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Constants, dispatch results, and runtime context for the local
//              opt-in Model Context Protocol (MCP) JSON-RPC 2.0 server.
// -----------------------------------------------------------------------------

using System;
using HUDnopy.Services.Integrations;

namespace HUDnopy.Services.Mcp;

/// <summary>
/// Protocol version, safety bounds, and standard JSON-RPC 2.0 error codes for HUDnopy's MCP server.
/// </summary>
public static class McpServerConstants
{
    public const string ProtocolVersion = "2025-03-26";
    public const string ServerName = "hudnopy";
    public const int MaxRequestBytes = 64 * 1024;

    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;
}

/// <summary>
/// Transport-agnostic result produced by <see cref="HudnopyMcpServerService.HandleJsonRpc"/>.
/// </summary>
/// <param name="HttpStatusCode">HTTP status code to return (<c>200</c>, <c>202</c>, or <c>400</c>).</param>
/// <param name="ResponseJson">Serialized JSON-RPC 2.0 response payload, or <see langword="null"/> for accepted notifications.</param>
public sealed record McpDispatchResult(int HttpStatusCode, string? ResponseJson);

/// <summary>
/// Dependency context wired into <see cref="HudnopyMcpServerService"/> without coupling the MCP engine to ASP.NET.
/// </summary>
public sealed class McpRuntimeContext
{
    public required ConfigService Config { get; init; }
    public required EliteFileWatcherService FileWatcher { get; init; }
    public required AlertService Alerts { get; init; }
    public StreamerPrivacyService? StreamerPrivacy { get; init; }
    public Func<SessionLedgerService?>? GetSessionLedger { get; init; }
    public Func<FieldNotesService?>? GetFieldNotes { get; init; }
    public Func<TacticalEncounterService?>? GetTacticalEncounters { get; init; }
    public Func<RouteFeederService?>? GetRouteFeeder { get; init; }
    public Func<ShipAutonomyService?>? GetShipAutonomy { get; init; }
    public Func<SpanshFactionsDumpService?>? GetSpanshFactionsDump { get; init; }
}
