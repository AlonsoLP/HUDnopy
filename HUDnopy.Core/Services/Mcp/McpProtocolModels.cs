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

    public const string ServerName = "hudnopy";
    public const int MaxRequestBytes = 64 * 1024;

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
