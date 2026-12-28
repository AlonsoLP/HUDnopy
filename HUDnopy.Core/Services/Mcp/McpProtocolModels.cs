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
    /// <summary>Latest MCP specification revision implemented by this server (returned when the client requests none or an unknown revision).</summary>
    public const string ProtocolVersion = "2025-11-25";

    /// <summary>Name of the HTTP header MCP clients send on every request after <c>initialize</c> (revision 2025-06-18+).</summary>
    public const string ProtocolVersionHeader = "MCP-Protocol-Version";

    /// <summary>
    /// Revision assumed by the Streamable HTTP transport when a client omits <see cref="ProtocolVersionHeader"/>
    /// (required by the 2025-06-18+ specification for backwards compatibility).
    /// </summary>
    public const string DefaultAssumedProtocolVersion = "2025-03-26";

    /// <summary>
    /// MCP revisions this server can speak. HUDnopy only exposes <c>tools</c> and <c>resources</c> over plain JSON
    /// responses, which are wire-compatible across all of these revisions.
    /// </summary>
    public static readonly string[] SupportedProtocolVersions =
    [
        "2025-11-25",
        "2025-06-18",
        "2025-03-26",
        "2024-11-05"
    ];

    /// <summary>Name of the HTTP header carrying the MCP Streamable HTTP session identifier.</summary>
    public const string SessionIdHeader = "Mcp-Session-Id";

    /// <summary>Canonical URI for the live sanitized ship telemetry resource.</summary>
    public const string ResourceShipState = "hudnopy://telemetry/ship-state";

    /// <summary>Canonical URI for the active telemetry and tactical alerts resource.</summary>
    public const string ResourceAlerts = "hudnopy://telemetry/alerts";

    /// <summary>Canonical URI for the live session profitability ledger resource.</summary>
    public const string ResourceSessionLedger = "hudnopy://telemetry/session-ledger";

    public const string ServerName = "hudnopy";
    public const int MaxRequestBytes = 64 * 1024;
    public const int MaxSessions = 16;
    public const int MaxSseClients = 8;
    public const int MaxSseClientsPerSession = 2;
    public const int MaxSseQueueDepth = 32;
    public static readonly TimeSpan SessionIdleTimeout = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan SseKeepAliveInterval = TimeSpan.FromSeconds(25);

    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;

    /// <summary>Returns <see langword="true"/> when <paramref name="version"/> is one of <see cref="SupportedProtocolVersions"/>.</summary>
    public static bool IsSupportedProtocolVersion(string? version) =>
        !string.IsNullOrEmpty(version) && Array.IndexOf(SupportedProtocolVersions, version) >= 0;

    /// <summary>
    /// Negotiates the protocol revision for <c>initialize</c>: echoes the client's requested revision when supported,
    /// otherwise answers with the latest revision this server implements (per the MCP lifecycle specification).
    /// </summary>
    public static string NegotiateProtocolVersion(string? requestedVersion) =>
        IsSupportedProtocolVersion(requestedVersion) ? requestedVersion! : ProtocolVersion;

    /// <summary>Returns <see langword="true"/> when <paramref name="uri"/> matches one of the exposed telemetry resources.</summary>
    public static bool IsKnownResourceUri(string? uri) =>
        string.Equals(uri, ResourceShipState, StringComparison.Ordinal) ||
        string.Equals(uri, ResourceAlerts, StringComparison.Ordinal) ||
        string.Equals(uri, ResourceSessionLedger, StringComparison.Ordinal);
}

/// <summary>
/// Transport-agnostic result produced by <see cref="HudnopyMcpServerService.HandleJsonRpc"/>.
/// </summary>
/// <param name="HttpStatusCode">HTTP status code to return (<c>200</c>, <c>202</c>, <c>400</c>, <c>404</c>, or <c>503</c>).</param>
/// <param name="ResponseJson">Serialized JSON-RPC 2.0 response payload, or <see langword="null"/> for accepted notifications.</param>
/// <param name="SessionId">Session identifier to echo in <see cref="McpServerConstants.SessionIdHeader"/> when a new session is created.</param>
public sealed record McpDispatchResult(int HttpStatusCode, string? ResponseJson, string? SessionId = null);

/// <summary>
/// Result returned when attempting to open a <c>GET /mcp</c> Server-Sent Events stream for a session.
/// </summary>
public enum McpSseOpenStatus
{
    Opened,
    SessionNotFound,
    TooManyClients,
    Disposed
}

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
