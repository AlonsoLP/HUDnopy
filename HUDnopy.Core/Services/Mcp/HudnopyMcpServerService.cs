// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Mcp/HudnopyMcpServerService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Transport-agnostic local Model Context Protocol (MCP) JSON-RPC 2.0
//              server exposing read-only telemetry tools/resources and an opt-in
//              write tool while enforcing Streamer Privacy redaction rules.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using HUDnopy.Models;

namespace HUDnopy.Services.Mcp;

/// <summary>
/// Bounded Server-Sent Events subscription attached to an active MCP Streamable HTTP session.
/// </summary>
public sealed class McpSseSubscription : IDisposable
{
    private readonly Lock _stateLock = new();
    private readonly CancellationTokenSource _cts = new();
    private bool _closed;
    private bool _disposed;

    internal McpSseSubscription(string sessionId)
    {
        SessionId = sessionId;
        Channel = System.Threading.Channels.Channel.CreateBounded<string>(new BoundedChannelOptions(McpServerConstants.MaxSseQueueDepth)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        CancellationToken = _cts.Token;
    }

    internal string SessionId { get; }
    public ChannelReader<string> Reader => Channel.Reader;
    public CancellationToken CancellationToken { get; }
    private Channel<string> Channel { get; }

    internal bool TryEnqueue(string jsonPayload)
    {
        lock (_stateLock)
        {
            if (_closed)
                return false;
        }
        return Channel.Writer.TryWrite(jsonPayload);
    }

    internal void Close()
    {
        bool shouldCancel;
        lock (_stateLock)
        {
            if (_closed)
                return;
            _closed = true;
            shouldCancel = !_disposed;
        }
        Channel.Writer.TryComplete();
        if (shouldCancel)
        {
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed)
                return;
            _closed = true;
            _disposed = true;
        }
        Channel.Writer.TryComplete();
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        _cts.Dispose();
    }
}

/// <summary>
/// Dispatches MCP JSON-RPC 2.0 requests against live HUDnopy telemetry snapshots and
/// local SQLite-backed stores while honoring <see cref="StreamerPrivacyService"/> redaction
/// and Streamable HTTP session/SSE notifications.
/// </summary>
public sealed class HudnopyMcpServerService : IDisposable
{
    private const long ShipStateThrottleMs = 1000;
    private const long SessionLedgerThrottleMs = 2000;

    private static readonly JsonSerializerOptions JsonOptions = HttpClientHeaderDefaults.CamelCaseJsonOptions;
    private static readonly object[][] ToolDefinitionSnapshots =
    [
        BuildToolDefinitions(writeToolsEnabled: false, spanshDumpEnabled: false),
        BuildToolDefinitions(writeToolsEnabled: false, spanshDumpEnabled: true),
        BuildToolDefinitions(writeToolsEnabled: true, spanshDumpEnabled: false),
        BuildToolDefinitions(writeToolsEnabled: true, spanshDumpEnabled: true)
    ];
    private static readonly object[] ResourceDefinitions =
    [
        new
        {
            uri = McpServerConstants.ResourceShipState,
            name = "Live Ship State",
            description = "Current sanitized Elite Dangerous ship telemetry snapshot.",
            mimeType = "application/json"
        },
        new
        {
            uri = McpServerConstants.ResourceAlerts,
            name = "Active Alerts",
            description = "Currently active HUDnopy telemetry and tactical alerts.",
            mimeType = "application/json"
        },
        new
        {
            uri = McpServerConstants.ResourceSessionLedger,
            name = "Session Ledger",
            description = "Live session earnings, CR/h breakdown, and recent archived sessions.",
            mimeType = "application/json"
        }
    ];

    private sealed class McpSession(string id, long nowTick)
    {
        public string Id { get; } = id;
        public long LastActivityTick { get; set; } = nowTick;
        public HashSet<string> SubscribedResources { get; } = new(StringComparer.Ordinal);
        public List<McpSseSubscription> Streams { get; } = new();
    }

    private readonly McpRuntimeContext _context;
    private readonly Lock _sessionLock = new();
    private readonly Dictionary<string, McpSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _lastResourceNotifyTick = new(StringComparer.Ordinal);
    private sealed class TrailingTimerEntry
    {
        public Timer? Timer { get; set; }
    }

    private readonly Dictionary<string, TrailingTimerEntry> _trailingNotifyTimers = new(StringComparer.Ordinal);

    private static readonly string ToolsListChangedNotificationJson =
        """{"jsonrpc":"2.0","method":"notifications/tools/list_changed"}""";

    private static readonly string ShipStateUpdatedNotificationJson =
        $"{{\"jsonrpc\":\"2.0\",\"method\":\"notifications/resources/updated\",\"params\":{{\"uri\":\"{McpServerConstants.ResourceShipState}\"}}}}";

    private static readonly string AlertsUpdatedNotificationJson =
        $"{{\"jsonrpc\":\"2.0\",\"method\":\"notifications/resources/updated\",\"params\":{{\"uri\":\"{McpServerConstants.ResourceAlerts}\"}}}}";

    private static readonly string SessionLedgerUpdatedNotificationJson =
        $"{{\"jsonrpc\":\"2.0\",\"method\":\"notifications/resources/updated\",\"params\":{{\"uri\":\"{McpServerConstants.ResourceSessionLedger}\"}}}}";

    private static string GetResourceUpdatedNotificationJson(string resourceUri) => resourceUri switch
    {
        McpServerConstants.ResourceShipState => ShipStateUpdatedNotificationJson,
        McpServerConstants.ResourceAlerts => AlertsUpdatedNotificationJson,
        McpServerConstants.ResourceSessionLedger => SessionLedgerUpdatedNotificationJson,
        _ => JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            method = "notifications/resources/updated",
            @params = new { uri = resourceUri }
        }, JsonOptions)
    };
    private readonly HashSet<string> _pendingTrailingUris = new(StringComparer.Ordinal);
    private int _activeSseCount;
    private int _totalResourceSubCount;
    private long _shipStateTrailingUntilTick;
    private int _disposed;
    private bool _lastWriteToolsEnabled;
    private bool _lastSpanshDumpEnabled;

    /// <summary>When <see langword="true"/>, bypasses per-resource notification throttling (used by unit tests).</summary>
    internal bool BypassThrottleForTests { get; set; }

    /// <summary>Creates a new MCP dispatcher backed by <paramref name="context"/>.</summary>
    public HudnopyMcpServerService(McpRuntimeContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _context.Config.Current;
            _lastWriteToolsEnabled = cfg.EnableMcpWriteTools;
            _lastSpanshDumpEnabled = cfg.EnableSpanshFactionsDump;
        }
    }

    /// <summary>
    /// Parses and dispatches a single MCP JSON-RPC 2.0 request or notification.
    /// Pass <paramref name="sessionId"/> when supplied via <see cref="McpServerConstants.SessionIdHeader"/>.
    /// </summary>
    public McpDispatchResult HandleJsonRpc(string rawJson, string? sessionId = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return ErrorResult(503, null, McpServerConstants.InternalError, "MCP server is shutting down.");

        if (string.IsNullOrWhiteSpace(rawJson))
            return ErrorResult(400, null, McpServerConstants.ParseError, "Parse error: empty request body.");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawJson);
        }
        catch (JsonException)
        {
            return ErrorResult(400, null, McpServerConstants.ParseError, "Parse error: invalid JSON.");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return ErrorResult(400, null, McpServerConstants.InvalidRequest, "Invalid Request: expected JSON object.");

            if (!root.TryGetProperty("jsonrpc", out var rpcVer) ||
                rpcVer.ValueKind != JsonValueKind.String ||
                !string.Equals(rpcVer.GetString(), "2.0", StringComparison.Ordinal))
            {
                return ErrorResult(400, null, McpServerConstants.InvalidRequest, "Invalid Request: jsonrpc must be \"2.0\".");
            }

            if (!root.TryGetProperty("method", out var methodProp) ||
                methodProp.ValueKind != JsonValueKind.String)
            {
                return ErrorResult(400, null, McpServerConstants.InvalidRequest, "Invalid Request: missing method string.");
            }

            string method = methodProp.GetString() ?? "";
            if (string.IsNullOrWhiteSpace(method))
                return ErrorResult(400, null, McpServerConstants.InvalidRequest, "Invalid Request: method cannot be empty.");

            string? normalizedSessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim();

            bool hasId = root.TryGetProperty("id", out var idElement) && idElement.ValueKind != JsonValueKind.Undefined;
            if (!hasId)
            {
                if (normalizedSessionId is not null && !TouchSession(normalizedSessionId))
                    return ErrorResult(404, null, McpServerConstants.InvalidRequest, "Session not found or expired.");

                // Per MCP Streamable HTTP specification, accepted notifications return 202 with no body.
                return new McpDispatchResult(202, null);
            }

            if (idElement.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null))
                return ErrorResult(400, null, McpServerConstants.InvalidRequest, "Invalid Request: id must be string, number, or null.");

            JsonElement? requestId = idElement.Clone();
            JsonElement paramsEl = default;
            if (root.TryGetProperty("params", out var p) && p.ValueKind != JsonValueKind.Null)
            {
                if (p.ValueKind != JsonValueKind.Object)
                    return ErrorResult(200, requestId, McpServerConstants.InvalidParams, "Invalid params: expected JSON object.");
                paramsEl = p;
            }

            try
            {
                if (method == "initialize")
                    return HandleInitialize(requestId, paramsEl);

                // Validate session if the caller sent Mcp-Session-Id; preserve stateless mode when omitted.
                if (normalizedSessionId is not null && !TouchSession(normalizedSessionId))
                    return ErrorResult(404, requestId, McpServerConstants.InvalidRequest, "Session not found or expired.");

                return method switch
                {
                    "ping" => SuccessResult(requestId, new { }),
                    "tools/list" => SuccessResult(requestId, new { tools = GetCurrentToolDefinitions() }),
                    "tools/call" => HandleToolCall(requestId, paramsEl),
                    "resources/list" => SuccessResult(requestId, new { resources = ResourceDefinitions }),
                    "resources/read" => HandleResourceRead(requestId, paramsEl),
                    "resources/subscribe" => HandleResourceSubscribe(requestId, paramsEl, normalizedSessionId),
                    "resources/unsubscribe" => HandleResourceUnsubscribe(requestId, paramsEl, normalizedSessionId),
                    _ => ErrorResult(200, requestId, McpServerConstants.MethodNotFound, $"Method not found: {method}")
                };
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("McpServer", $"Unhandled error while dispatching '{method}': {ex.Message}");
                return ErrorResult(200, requestId, McpServerConstants.InternalError, "Internal MCP server error.");
            }
        }
    }

    /// <summary>
    /// Attempts to open a bounded SSE notification stream for an active session.
    /// </summary>
    public McpSseOpenStatus TryOpenSseStream(string sessionId, out McpSseSubscription? subscription)
    {
        subscription = null;
        if (string.IsNullOrWhiteSpace(sessionId))
            return McpSseOpenStatus.SessionNotFound;
        if (Volatile.Read(ref _disposed) != 0)
            return McpSseOpenStatus.Disposed;

        List<McpSseSubscription>? prunedStreams = null;
        McpSseOpenStatus status;
        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return McpSseOpenStatus.Disposed;

            long nowTick = Environment.TickCount64;
            prunedStreams = PruneExpiredSessionsLocked(nowTick);

            if (!_sessions.TryGetValue(sessionId, out var session))
            {
                status = McpSseOpenStatus.SessionNotFound;
            }
            else if (_activeSseCount >= McpServerConstants.MaxSseClients ||
                     session.Streams.Count >= McpServerConstants.MaxSseClientsPerSession)
            {
                status = McpSseOpenStatus.TooManyClients;
            }
            else
            {
                session.LastActivityTick = nowTick;
                var created = new McpSseSubscription(sessionId);
                session.Streams.Add(created);
                Volatile.Write(ref _activeSseCount, _activeSseCount + 1);
                subscription = created;
                status = McpSseOpenStatus.Opened;
            }
        }

        CloseStreams(prunedStreams);
        return status;
    }

    /// <summary>
    /// Detaches and closes an SSE stream previously opened via <see cref="TryOpenSseStream"/>.
    /// Callers must call <see cref="McpSseSubscription.Dispose"/> after exiting the stream read loop.
    /// </summary>
    public void ReleaseSseStream(McpSseSubscription subscription)
    {
        if (subscription is null)
            return;

        lock (_sessionLock)
        {
            if (_sessions.TryGetValue(subscription.SessionId, out var session))
            {
                session.LastActivityTick = Environment.TickCount64;
                if (session.Streams.Remove(subscription) && _activeSseCount > 0)
                    Volatile.Write(ref _activeSseCount, _activeSseCount - 1);
            }
        }

        subscription.Close();
    }

    /// <summary>
    /// Terminates a session by ID and closes all of its attached SSE streams.
    /// </summary>
    public bool TerminateSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return false;

        List<McpSseSubscription>? toClose = null;
        bool removed;
        lock (_sessionLock)
        {
            removed = _sessions.Remove(sessionId, out var session);
            if (removed && session is not null)
            {
                if (session.SubscribedResources.Count > 0)
                    AdjustResourceSubCountLocked(-session.SubscribedResources.Count);
                if (session.Streams.Count > 0)
                {
                    toClose = [.. session.Streams];
                    session.Streams.Clear();
                    Volatile.Write(ref _activeSseCount, Math.Max(0, _activeSseCount - toClose.Count));
                }
            }
        }

        CloseStreams(toClose);
        return removed;
    }

    /// <summary>
    /// Closes all active sessions and detaches/completes every SSE stream outside internal locks.
    /// </summary>
    public void CloseAllSessions()
    {
        List<McpSseSubscription>? toClose = null;
        List<Timer>? timersToDispose = null;
        lock (_sessionLock)
        {
            if (_trailingNotifyTimers.Count > 0)
            {
                timersToDispose = _trailingNotifyTimers.Values.Select(static e => e.Timer).Where(static t => t is not null).Cast<Timer>().ToList();
                _trailingNotifyTimers.Clear();
            }
            _pendingTrailingUris.Clear();
            Volatile.Write(ref _totalResourceSubCount, 0);
            Interlocked.Exchange(ref _shipStateTrailingUntilTick, 0);

            if (_sessions.Count > 0 || _activeSseCount > 0)
            {
                toClose = new List<McpSseSubscription>(_activeSseCount);
                foreach (var session in _sessions.Values)
                {
                    if (session.Streams.Count > 0)
                    {
                        toClose.AddRange(session.Streams);
                        session.Streams.Clear();
                    }
                }
                _sessions.Clear();
                Volatile.Write(ref _activeSseCount, 0);
            }
        }

        DisposeTimers(timersToDispose);
        CloseStreams(toClose);
    }

    /// <summary>
    /// Publishes <c>notifications/resources/updated</c> containing only the resource URI (no telemetry or PII)
    /// to subscribed SSE clients, honoring per-resource throttling with a trailing-edge flush so final
    /// state transitions inside a burst are never silently lost.
    /// </summary>
    public void NotifyResourceUpdated(string resourceUri)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            Volatile.Read(ref _activeSseCount) == 0 ||
            Volatile.Read(ref _totalResourceSubCount) <= 0)
            return;
        if (!McpServerConstants.IsKnownResourceUri(resourceUri))
            return;

        if (!BypassThrottleForTests && string.Equals(resourceUri, McpServerConstants.ResourceShipState, StringComparison.Ordinal))
        {
            long trailingUntil = Interlocked.Read(ref _shipStateTrailingUntilTick);
            if (trailingUntil > 0 && Environment.TickCount64 < trailingUntil)
                return;
        }

        long throttleMs = BypassThrottleForTests ? 0 : resourceUri switch
        {
            McpServerConstants.ResourceShipState => ShipStateThrottleMs,
            McpServerConstants.ResourceSessionLedger => SessionLedgerThrottleMs,
            _ => 0
        };

        List<McpSseSubscription>? targets = null;
        List<McpSseSubscription>? prunedStreams = null;
        Timer? oldTimerToDispose = null;
        long scheduleDelayMs = 0;
        long nowTick = Environment.TickCount64;

        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || _activeSseCount == 0)
                return;

            prunedStreams = PruneExpiredSessionsLocked(nowTick);

            bool hasSubscribers = false;
            foreach (var session in _sessions.Values)
            {
                if (session.Streams.Count > 0 && session.SubscribedResources.Contains(resourceUri))
                {
                    hasSubscribers = true;
                    break;
                }
            }

            if (hasSubscribers)
            {
                if (throttleMs > 0 &&
                    _lastResourceNotifyTick.TryGetValue(resourceUri, out long lastTick) &&
                    nowTick - lastTick < throttleMs)
                {
                    _pendingTrailingUris.Add(resourceUri);
                    if (!_trailingNotifyTimers.ContainsKey(resourceUri))
                    {
                        scheduleDelayMs = Math.Max(15, throttleMs - (nowTick - lastTick));
                        var entry = new TrailingTimerEntry();
                        var timer = new Timer(
                            static state =>
                            {
                                var (self, uri, firingEntry) = ((HudnopyMcpServerService, string, TrailingTimerEntry))state!;
                                AppDiagnosticsLogger.RunSafeTimerCallback("MCP", "FlushTrailingResourceNotification", () => self.FlushTrailingResourceNotification(uri, firingEntry));
                            },
                            (this, resourceUri, entry),
                            Timeout.Infinite,
                            Timeout.Infinite);
                        entry.Timer = timer;
                        _trailingNotifyTimers[resourceUri] = entry;
                        timer.Change(scheduleDelayMs, Timeout.Infinite);
                    }
                    if (string.Equals(resourceUri, McpServerConstants.ResourceShipState, StringComparison.Ordinal))
                        Interlocked.Exchange(ref _shipStateTrailingUntilTick, lastTick + throttleMs);
                }
                else
                {
                    _pendingTrailingUris.Remove(resourceUri);
                    if (_trailingNotifyTimers.Remove(resourceUri, out var oldEntry))
                        oldTimerToDispose = oldEntry.Timer;
                    if (string.Equals(resourceUri, McpServerConstants.ResourceShipState, StringComparison.Ordinal))
                        Interlocked.Exchange(ref _shipStateTrailingUntilTick, 0);

                    targets = new List<McpSseSubscription>();
                    foreach (var session in _sessions.Values)
                    {
                        if (session.Streams.Count > 0 && session.SubscribedResources.Contains(resourceUri))
                            targets.AddRange(session.Streams);
                    }

                    if (targets.Count > 0)
                        _lastResourceNotifyTick[resourceUri] = nowTick;
                }
            }
        }

        oldTimerToDispose?.Dispose();
        CloseStreams(prunedStreams);
        if (targets is null || targets.Count == 0)
            return;

        string payload = GetResourceUpdatedNotificationJson(resourceUri);

        foreach (var stream in targets)
            stream.TryEnqueue(payload);
    }

    private void FlushTrailingResourceNotification(string resourceUri, TrailingTimerEntry expectedEntry)
    {
        Timer? timerToDispose = null;
        bool shouldFlush = false;
        lock (_sessionLock)
        {
            if (!_trailingNotifyTimers.TryGetValue(resourceUri, out var currentEntry) || !ReferenceEquals(currentEntry, expectedEntry))
            {
                // A newer timer replaced this one; only dispose our own firing timer.
                timerToDispose = expectedEntry.Timer;
            }
            else
            {
                _trailingNotifyTimers.Remove(resourceUri);
                timerToDispose = expectedEntry.Timer;
                if (string.Equals(resourceUri, McpServerConstants.ResourceShipState, StringComparison.Ordinal))
                    Interlocked.Exchange(ref _shipStateTrailingUntilTick, 0);
                shouldFlush = _pendingTrailingUris.Remove(resourceUri) &&
                              Volatile.Read(ref _disposed) == 0 &&
                              _activeSseCount > 0;
            }
        }
        timerToDispose?.Dispose();
        if (shouldFlush)
            NotifyResourceUpdated(resourceUri);
    }

    /// <summary>
    /// Broadcasts <c>notifications/tools/list_changed</c> to all active SSE streams.
    /// </summary>
    public void NotifyToolsListChanged()
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _activeSseCount) == 0)
            return;

        List<McpSseSubscription>? targets = null;
        List<McpSseSubscription>? prunedStreams = null;
        long nowTick = Environment.TickCount64;

        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || _activeSseCount == 0)
                return;

            prunedStreams = PruneExpiredSessionsLocked(nowTick);
            if (_activeSseCount > 0)
            {
                targets = new List<McpSseSubscription>(_activeSseCount);
                foreach (var session in _sessions.Values)
                {
                    if (session.Streams.Count > 0)
                        targets.AddRange(session.Streams);
                }
            }
        }

        CloseStreams(prunedStreams);
        if (targets is null || targets.Count == 0)
            return;

        foreach (var stream in targets)
            stream.TryEnqueue(ToolsListChangedNotificationJson);
    }

    /// <summary>
    /// Reacts to configuration updates: closes all sessions immediately when <c>EnableMcpServer</c> is turned off,
    /// or broadcasts <c>notifications/tools/list_changed</c> when tool-gating flags change.
    /// </summary>
    public void OnConfigChanged(AppConfig config)
    {
        bool mcpEnabled, writeToolsEnabled, spanshDumpEnabled;
        lock (ConfigService.StateSyncRoot)
        {
            mcpEnabled = config.EnableMcpServer;
            writeToolsEnabled = config.EnableMcpWriteTools;
            spanshDumpEnabled = config.EnableSpanshFactionsDump;
        }

        bool toolFlagsChanged;
        lock (_sessionLock)
        {
            toolFlagsChanged = writeToolsEnabled != _lastWriteToolsEnabled ||
                               spanshDumpEnabled != _lastSpanshDumpEnabled;
            _lastWriteToolsEnabled = writeToolsEnabled;
            _lastSpanshDumpEnabled = spanshDumpEnabled;
        }

        if (!mcpEnabled)
        {
            CloseAllSessions();
            return;
        }

        if (toolFlagsChanged)
            NotifyToolsListChanged();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        CloseAllSessions();
    }

    private McpDispatchResult HandleInitialize(JsonElement? requestId, JsonElement paramsEl)
    {
        string? newSessionId = CreateSession(out List<McpSseSubscription>? evictedStreams);
        CloseStreams(evictedStreams);
        if (newSessionId is null)
            return ErrorResult(503, requestId, McpServerConstants.InternalError, "MCP server is shutting down.");

        var result = SuccessResult(requestId, new
        {
            protocolVersion = McpServerConstants.NegotiateProtocolVersion(
                paramsEl.ValueKind == JsonValueKind.Object &&
                paramsEl.TryGetProperty("protocolVersion", out var requestedVersion) &&
                requestedVersion.ValueKind == JsonValueKind.String
                    ? requestedVersion.GetString()
                    : null),
            capabilities = new
            {
                tools = new { listChanged = true },
                resources = new { subscribe = true, listChanged = false }
            },
            serverInfo = new
            {
                name = McpServerConstants.ServerName,
                version = HttpClientHeaderDefaults.ProductVersion
            }
        });

        return result with { SessionId = newSessionId };
    }

    private McpDispatchResult HandleResourceSubscribe(JsonElement? requestId, JsonElement paramsEl, string? sessionId)
    {
        if (sessionId is null)
            return ErrorResult(400, requestId, McpServerConstants.InvalidRequest, "Mcp-Session-Id header is required for resources/subscribe.");

        if (paramsEl.ValueKind != JsonValueKind.Object ||
            !paramsEl.TryGetProperty("uri", out var uriProp) ||
            uriProp.ValueKind != JsonValueKind.String)
        {
            return ErrorResult(200, requestId, McpServerConstants.InvalidParams, "Invalid params: resource uri is required.");
        }

        string uri = (uriProp.GetString() ?? "").Trim();
        if (!McpServerConstants.IsKnownResourceUri(uri))
            return ErrorResult(200, requestId, McpServerConstants.InvalidParams, $"Unknown resource URI: {uri}");

        lock (_sessionLock)
        {
            if (!_sessions.TryGetValue(sessionId, out var session))
                return ErrorResult(404, requestId, McpServerConstants.InvalidRequest, "Session not found or expired.");
            session.LastActivityTick = Environment.TickCount64;
            if (session.SubscribedResources.Add(uri))
                AdjustResourceSubCountLocked(1);
        }

        return SuccessResult(requestId, new { });
    }

    private McpDispatchResult HandleResourceUnsubscribe(JsonElement? requestId, JsonElement paramsEl, string? sessionId)
    {
        if (sessionId is null)
            return ErrorResult(400, requestId, McpServerConstants.InvalidRequest, "Mcp-Session-Id header is required for resources/unsubscribe.");

        if (paramsEl.ValueKind != JsonValueKind.Object ||
            !paramsEl.TryGetProperty("uri", out var uriProp) ||
            uriProp.ValueKind != JsonValueKind.String)
        {
            return ErrorResult(200, requestId, McpServerConstants.InvalidParams, "Invalid params: resource uri is required.");
        }

        string uri = (uriProp.GetString() ?? "").Trim();
        if (!McpServerConstants.IsKnownResourceUri(uri))
            return ErrorResult(200, requestId, McpServerConstants.InvalidParams, $"Unknown resource URI: {uri}");

        lock (_sessionLock)
        {
            if (!_sessions.TryGetValue(sessionId, out var session))
                return ErrorResult(404, requestId, McpServerConstants.InvalidRequest, "Session not found or expired.");
            session.LastActivityTick = Environment.TickCount64;
            if (session.SubscribedResources.Remove(uri))
                AdjustResourceSubCountLocked(-1);
        }

        return SuccessResult(requestId, new { });
    }

    private string? CreateSession(out List<McpSseSubscription>? evictedStreams)
    {
        evictedStreams = null;
        string newId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        lock (_sessionLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return null;

            long nowTick = Environment.TickCount64;
            evictedStreams = PruneExpiredSessionsLocked(nowTick);

            while (_sessions.Count >= McpServerConstants.MaxSessions)
            {
                // Prefer evicting idle sessions without active SSE streams before touching live listeners.
                McpSession? oldestIdle = null;
                McpSession? oldestAny = null;
                foreach (var candidate in _sessions.Values)
                {
                    if (oldestAny is null || candidate.LastActivityTick < oldestAny.LastActivityTick)
                        oldestAny = candidate;
                    if (candidate.Streams.Count == 0 &&
                        (oldestIdle is null || candidate.LastActivityTick < oldestIdle.LastActivityTick))
                    {
                        oldestIdle = candidate;
                    }
                }

                McpSession? victim = oldestIdle ?? oldestAny;
                if (victim is null)
                    break;

                _sessions.Remove(victim.Id);
                if (victim.SubscribedResources.Count > 0)
                    AdjustResourceSubCountLocked(-victim.SubscribedResources.Count);
                if (victim.Streams.Count > 0)
                {
                    evictedStreams ??= new List<McpSseSubscription>();
                    evictedStreams.AddRange(victim.Streams);
                    Volatile.Write(ref _activeSseCount, Math.Max(0, _activeSseCount - victim.Streams.Count));
                    victim.Streams.Clear();
                }
            }

            _sessions[newId] = new McpSession(newId, nowTick);
            return newId;
        }
    }

    private bool TouchSession(string sessionId)
    {
        List<McpSseSubscription>? prunedStreams = null;
        bool valid;
        lock (_sessionLock)
        {
            long nowTick = Environment.TickCount64;
            prunedStreams = PruneExpiredSessionsLocked(nowTick);
            if (_sessions.TryGetValue(sessionId, out var session))
            {
                session.LastActivityTick = nowTick;
                valid = true;
            }
            else
            {
                valid = false;
            }
        }

        CloseStreams(prunedStreams);
        return valid;
    }

    private List<McpSseSubscription>? PruneExpiredSessionsLocked(long nowTick)
    {
        long timeoutMs = (long)McpServerConstants.SessionIdleTimeout.TotalMilliseconds;
        List<string>? expiredIds = null;
        foreach (var session in _sessions.Values)
        {
            // Keep sessions with active SSE streams alive; their idle window resumes when the stream closes.
            if (session.Streams.Count == 0 && nowTick - session.LastActivityTick >= timeoutMs)
            {
                expiredIds ??= new List<string>();
                expiredIds.Add(session.Id);
            }
        }

        if (expiredIds is null)
            return null;

        List<McpSseSubscription>? toClose = null;
        foreach (var id in expiredIds)
        {
            if (_sessions.Remove(id, out var removed))
            {
                if (removed.SubscribedResources.Count > 0)
                    AdjustResourceSubCountLocked(-removed.SubscribedResources.Count);
                if (removed.Streams.Count > 0)
                {
                    toClose ??= new List<McpSseSubscription>();
                    toClose.AddRange(removed.Streams);
                    Volatile.Write(ref _activeSseCount, Math.Max(0, _activeSseCount - removed.Streams.Count));
                    removed.Streams.Clear();
                }
            }
        }
        return toClose;
    }

    private void AdjustResourceSubCountLocked(int delta)
    {
        int next = Math.Max(0, _totalResourceSubCount + delta);
        Volatile.Write(ref _totalResourceSubCount, next);
        if (next == 0)
            Interlocked.Exchange(ref _shipStateTrailingUntilTick, 0);
    }

    private static void DisposeTimers(List<Timer>? timers)
    {
        if (timers is null)
            return;
        foreach (var timer in timers)
        {
            try { timer.Dispose(); } catch { }
        }
    }

    private object[] GetCurrentToolDefinitions()
    {
        bool writeEnabled, spanshEnabled;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _context.Config.Current;
            writeEnabled = cfg.EnableMcpWriteTools;
            spanshEnabled = cfg.EnableSpanshFactionsDump;
        }
        int idx = (writeEnabled ? 2 : 0) | (spanshEnabled ? 1 : 0);
        return ToolDefinitionSnapshots[idx];
    }

    private static void CloseStreams(List<McpSseSubscription>? streams)
    {
        if (streams is null)
            return;
        foreach (var stream in streams)
            stream.Close();
    }

    private McpDispatchResult HandleToolCall(JsonElement? requestId, JsonElement paramsEl)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object ||
            !paramsEl.TryGetProperty("name", out var nameProp) ||
            nameProp.ValueKind != JsonValueKind.String)
        {
            return ErrorResult(200, requestId, McpServerConstants.InvalidParams, "Invalid params: tool name is required.");
        }

        string toolName = (nameProp.GetString() ?? "").Trim();
        JsonElement args = paramsEl.TryGetProperty("arguments", out var argsProp) && argsProp.ValueKind == JsonValueKind.Object
            ? argsProp
            : default;

        return toolName switch
        {
            "get_ship_status" => ToolSuccess(requestId, BuildShipStatusPayload()),
            "get_navigation_and_route" => ToolSuccess(requestId, BuildNavigationPayload()),
            "get_cargo_and_missions" => ToolSuccess(requestId, BuildCargoAndMissionsPayload()),
            "get_session_ledger" => ToolSuccess(requestId, BuildSessionLedgerPayload()),
            "get_active_alerts" => ToolSuccess(requestId, BuildAlertsPayload()),
            "get_field_notes" => ToolSuccess(requestId, BuildFieldNotesPayload(args)),
            "search_tactical_encounters" => ToolSuccess(requestId, BuildTacticalEncountersPayload(args)),
            "search_spansh_factions" => HandleSearchSpanshFactions(requestId, args),
            "pin_field_note" => HandlePinFieldNote(requestId, args),
            _ => ErrorResult(200, requestId, McpServerConstants.InvalidParams, $"Unknown tool: {toolName}")
        };
    }

    private McpDispatchResult HandleResourceRead(JsonElement? requestId, JsonElement paramsEl)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object ||
            !paramsEl.TryGetProperty("uri", out var uriProp) ||
            uriProp.ValueKind != JsonValueKind.String)
        {
            return ErrorResult(200, requestId, McpServerConstants.InvalidParams, "Invalid params: resource uri is required.");
        }

        string uri = (uriProp.GetString() ?? "").Trim();
        object? payload = uri switch
        {
            McpServerConstants.ResourceShipState => BuildShipStatusPayload(),
            McpServerConstants.ResourceAlerts => BuildAlertsPayload(),
            McpServerConstants.ResourceSessionLedger => BuildSessionLedgerPayload(),
            _ => null
        };

        if (payload is null)
            return ErrorResult(200, requestId, McpServerConstants.InvalidParams, $"Unknown resource URI: {uri}");

        string json = JsonSerializer.Serialize(payload, JsonOptions);
        return SuccessResult(requestId, new
        {
            contents = new[]
            {
                new
                {
                    uri,
                    mimeType = "application/json",
                    text = json
                }
            }
        });
    }

    private (StreamerPrivacySettings Settings, bool Active, bool HideLocation, bool HideCarrier, bool HideTargetsAndCmdr, bool HideCredits) GetPrivacyFlags()
    {
        var privacy = _context.StreamerPrivacy;
        if (privacy is null)
            return (new StreamerPrivacySettings(false, "global", true, true, true, false, true), false, false, false, false, false);

        var settings = privacy.GetSettingsSnapshot();
        bool active = StreamerPrivacyService.ShouldRedact(settings, "web");
        return (
            settings,
            active,
            active && settings.HideLocation,
            active && settings.HideCarrier,
            active && settings.HideTargetsAndCmdr,
            active && settings.HideCredits);
    }

    private ShipState GetSanitizedState(out ShipState rawState, out StreamerPrivacySettings settings, out bool privacyActive)
    {
        rawState = _context.FileWatcher.State;
        var privacy = _context.StreamerPrivacy;
        if (privacy is null)
        {
            settings = new StreamerPrivacySettings(false, "global", true, true, true, false, true);
            privacyActive = false;
            return rawState;
        }

        settings = privacy.GetSettingsSnapshot();
        privacyActive = StreamerPrivacyService.ShouldRedact(settings, "web");
        return privacyActive
            ? privacy.CreateSanitizedSnapshot(rawState, settings, "web")
            : rawState;
    }

    private static double SanitizeFinite(double value, double fallback = 0) =>
        double.IsFinite(value) ? value : fallback;

    private object BuildShipStatusPayload()
    {
        var state = GetSanitizedState(out _, out var settings, out bool privacyActive);
        bool hideCredits = privacyActive && settings.HideCredits;
        double hullPct = state.HasHullTelemetry && double.IsFinite(state.HullHealth)
            ? Math.Round(Math.Clamp(state.HullHealth, 0, 100), 1)
            : -1;
        bool hasShipFuel = !state.InSRV && state.HasFuelTelemetry && double.IsFinite(state.FuelMain) && state.FuelMain >= 0;
        double fuelPct = hasShipFuel && state.HasFuelCapacity && double.IsFinite(state.FuelMax) && state.FuelMax > 0
            ? Math.Round(Math.Clamp(state.FuelMain / state.FuelMax * 100.0, 0, 100), 1)
            : -1;

        return new
        {
            privacyActive,
            isGameDetected = state.IsGameDetected,
            commanderName = state.CommanderName,
            shipName = state.ShipName,
            shipType = state.ShipType,
            shipIdent = state.ShipIdent,
            currentSystem = state.CurrentSystem,
            bodyName = state.BodyName,
            stationName = state.StationName,
            credits = hideCredits ? 0L : state.Credits,
            hullPercent = hullPct,
            shieldsUp = state.ShieldsUp,
            fuelMainTons = hasShipFuel ? Math.Round(state.FuelMain, 2) : -1,
            fuelMaxTons = state.HasFuelCapacity && double.IsFinite(state.FuelMax) ? Math.Round(state.FuelMax, 2) : -1,
            fuelPercent = fuelPct,
            pips = new
            {
                sys = Math.Clamp(SanitizeFinite(state.PipsSys), 0, 4),
                eng = Math.Clamp(SanitizeFinite(state.PipsEng), 0, 4),
                wep = Math.Clamp(SanitizeFinite(state.PipsWep), 0, 4)
            },
            overHeating = state.OverHeating,
            lowFuel = state.LowFuel,
            docked = state.Docked,
            supercruise = state.Supercruise,
            inSrv = state.InSRV,
            onFoot = state.OnFoot,
            activeAlertsCount = _context.Alerts.GetActiveBannerSeverityCounts().Total
        };
    }

    private object BuildNavigationPayload()
    {
        var state = GetSanitizedState(out var rawState, out var settings, out bool privacyActive);
        bool hideLocation = privacyActive && settings.HideLocation;

        var autonomy = _context.GetShipAutonomy?.Invoke()?.Current;
        var feeder = _context.GetRouteFeeder?.Invoke()?.Current;

        object[] waypoints = feeder is null
            ? []
            : feeder.Items
                .Take(25)
                .Select(w => (object)new
                {
                    index = w.Index,
                    systemName = hideLocation ? StreamerPrivacyService.RedactedTag : w.SystemName,
                    distanceLy = SanitizeFinite(w.DistanceLy),
                    completed = w.Completed,
                    isNeutron = w.IsNeutron,
                    starClass = w.StarClass
                })
                .ToArray();

        return new
        {
            privacyActive,
            currentSystem = state.CurrentSystem,
            bodyName = state.BodyName,
            stationName = state.StationName,
            destinationSystem = state.DestinationSystem,
            destinationBody = state.DestinationBody,
            starPos = !hideLocation && state.StarPos is { Length: 3 } sp &&
                      double.IsFinite(sp[0]) && double.IsFinite(sp[1]) && double.IsFinite(sp[2])
                ? sp
                : null,
            autonomy = autonomy is null
                ? null
                : new
                {
                    jumpRangeLy = SanitizeFinite(autonomy.CurrentJumpRangeLy),
                    totalRangeRemainingLy = SanitizeFinite(autonomy.TotalRangeRemainingLy),
                    maxJumpsRemaining = autonomy.MaxJumpsRemaining,
                    autonomyDisplay = privacyActive
                        ? StreamerPrivacyService.RedactFreeText(autonomy.AutonomyDisplay, rawState, settings, "web")
                        : autonomy.AutonomyDisplay
                },
            route = feeder is null
                ? null
                : new
                {
                    sourceName = hideLocation && !string.IsNullOrWhiteSpace(feeder.SourceName)
                        ? StreamerPrivacyService.RedactedTag
                        : feeder.SourceName,
                    totalCount = feeder.TotalCount,
                    completedCount = feeder.CompletedCount,
                    waypoints
                }
        };
    }

    private object BuildCargoAndMissionsPayload()
    {
        var state = GetSanitizedState(out var rawState, out var settings, out bool privacyActive);
        bool hideLocation = privacyActive && settings.HideLocation;
        bool hideCredits = privacyActive && settings.HideCredits;

        var cargoItems = state.CargoInventory
            .Take(50)
            .Select(c => new
            {
                name = !string.IsNullOrWhiteSpace(c.DisplayName) ? c.DisplayName : c.Name,
                count = c.Count,
                stolen = c.Stolen
            })
            .ToArray();

        var missions = state.ActiveMissions
            .Take(30)
            .Select(m => new
            {
                id = m.Id,
                name = privacyActive
                    ? StreamerPrivacyService.RedactFreeText(m.Name, rawState, settings, "web")
                    : m.Name,
                faction = hideLocation || (privacyActive && settings.HideTargetsAndCmdr)
                    ? StreamerPrivacyService.RedactedTag
                    : m.Faction,
                destinationSystem = hideLocation ? StreamerPrivacyService.RedactedTag : m.DestinationSystem,
                destinationStation = hideLocation ? StreamerPrivacyService.RedactedTag : m.DestinationStation,
                reward = hideCredits ? null : m.Reward,
                expiryUtc = m.Expiry?.ToString("O")
            })
            .ToArray();

        var topMaterials = state.MaterialsInventory
            .OrderByDescending(static m => m.Grade ?? 0)
            .ThenByDescending(static m => m.Count)
            .Take(25)
            .Select(m => new
            {
                name = !string.IsNullOrWhiteSpace(m.DisplayName) ? m.DisplayName : m.Name,
                category = m.Category,
                grade = m.Grade,
                count = m.Count,
                maxCapacity = m.MaxCapacity
            })
            .ToArray();

        return new
        {
            privacyActive,
            cargoUsed = state.CargoUsed,
            cargoCapacity = state.CargoCapacity,
            cargoValueAtRiskCredits = hideCredits ? 0L : state.CargoValueAtRiskCredits,
            cargoItems,
            activeMissionsCount = state.ActiveMissions.Count,
            missions,
            topMaterials
        };
    }

    private object BuildSessionLedgerPayload()
    {
        var (_, privacyActive, _, _, _, hideCredits) = GetPrivacyFlags();
        var ledger = _context.GetSessionLedger?.Invoke();
        if (ledger is null)
            return new { available = false, privacyActive };

        var snap = ledger.GetSnapshot(hideCredits);
        return new
        {
            available = true,
            privacyActive,
            startedAtUtc = snap.StartedAtUtc?.ToString("O"),
            elapsedMinutes = snap.ElapsedMinutes,
            totalNetCredits = snap.TotalNetCredits,
            totalCreditsPerHour = snap.TotalCreditsPerHour,
            historicalAvgCreditsPerHour = snap.HistoricalAvgCreditsPerHour,
            deltaVsAveragePercent = snap.DeltaVsAveragePercent,
            rareMaterialsCollected = snap.RareMaterialsCollected,
            topRareMaterials = snap.TopRareMaterials,
            activities = snap.Activities.Select(a => new
            {
                key = a.ActivityKey,
                label = a.ActivityLabel,
                netCredits = a.NetCredits,
                creditsPerHour = a.CreditsPerHour,
                eventCount = a.EventCount
            }).ToArray(),
            recentSessions = snap.RecentSessions.Select(s => new
            {
                startedAtUtc = s.StartedAtUtc.ToString("O"),
                endedAtUtc = s.EndedAtUtc.ToString("O"),
                durationMinutes = s.DurationMinutes,
                totalNetCredits = s.TotalNetCredits,
                creditsPerHour = s.CreditsPerHour,
                rareMaterialsCollected = s.RareMaterialsCollected,
                topActivity = s.TopActivity
            }).ToArray()
        };
    }

    private object BuildAlertsPayload()
    {
        var rawState = _context.FileWatcher.State;
        var (settings, privacyActive, _, _, _, _) = GetPrivacyFlags();

        var alerts = _context.Alerts.ActiveAlerts
            .Take(50)
            .Select(a => new
            {
                id = a.Id,
                alertId = a.AlertId,
                title = privacyActive
                    ? StreamerPrivacyService.RedactFreeText(a.Title, rawState, settings, "web")
                    : a.Title,
                message = privacyActive
                    ? StreamerPrivacyService.RedactFreeText(a.Message, rawState, settings, "web")
                    : a.Message,
                severity = a.Severity.ToString(),
                timestampUtc = a.Timestamp.ToString("O")
            })
            .ToArray();

        return new
        {
            privacyActive,
            count = alerts.Length,
            alerts
        };
    }

    private object BuildFieldNotesPayload(JsonElement args)
    {
        var fieldNotes = _context.GetFieldNotes?.Invoke();
        var (_, privacyActive, hideLocation, hideCarrier, hideTargets, _) = GetPrivacyFlags();
        if (fieldNotes is null)
            return new { available = false, privacyActive, notes = Array.Empty<object>() };

        string query = GetOptionalString(args, "query");
        int limit = GetClampedInt(args, "limit", defaultValue: 20, min: 1, max: 100);
        var snap = fieldNotes.CurrentSnapshot;

        bool redactNoteText = privacyActive && (hideLocation || hideTargets || hideCarrier);
        // Historical notes may mention past systems, CMDRs, or carriers absent from current ShipState.
        var projected = snap.Notes.Select(n => (
            Note: n,
            SafeText: redactNoteText
                ? StreamerPrivacyService.RedactedTag
                : n.NoteText));

        if (!string.IsNullOrWhiteSpace(query))
        {
            projected = projected.Where(p =>
                p.SafeText.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (!hideLocation && p.Note.StarSystem.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                (!hideLocation && p.Note.BodyName.Contains(query, StringComparison.OrdinalIgnoreCase)));
        }

        var notes = projected
            .Take(limit)
            .Select(p =>
            {
                var n = p.Note;
                return new
                {
                    id = n.Id,
                    createdUtc = n.CreatedUtc.ToString("O"),
                    starSystem = hideLocation ? StreamerPrivacyService.RedactedTag : n.StarSystem,
                    bodyName = hideLocation ? "" : n.BodyName,
                    latitude = hideLocation ? null : n.Latitude,
                    longitude = hideLocation ? null : n.Longitude,
                    locationDisplay = hideLocation ? StreamerPrivacyService.RedactedTag : n.LocationDisplay,
                    noteText = p.SafeText
                };
            })
            .ToArray();

        return new
        {
            available = true,
            privacyActive,
            totalCount = snap.TotalCount,
            returnedCount = notes.Length,
            notes
        };
    }

    private object BuildTacticalEncountersPayload(JsonElement args)
    {
        var encounters = _context.GetTacticalEncounters?.Invoke();
        var (_, privacyActive, hideLocation, _, hideTargets, _) = GetPrivacyFlags();
        if (encounters is null)
            return new { available = false, privacyActive, encounters = Array.Empty<object>() };

        string query = GetOptionalString(args, "query");
        bool watchlistOnly = GetOptionalBool(args, "watchlist_only");
        int limit = GetClampedInt(args, "limit", defaultValue: 25, min: 1, max: 100);

        IEnumerable<TacticalEncounterRecord> records = encounters.GetRecent(200, hideLocation, hideTargets);
        if (watchlistOnly)
            records = records.Where(static r => !string.IsNullOrWhiteSpace(r.WatchlistTag));
        if (!string.IsNullOrWhiteSpace(query))
        {
            records = records.Where(r =>
                r.PilotName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                r.LastSystem.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                r.LastShip.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                r.WatchlistNotes.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        var rows = records
            .Take(limit)
            .Select(r => new
            {
                pilotName = r.PilotName,
                isCommander = r.IsCommander,
                lastShip = r.LastShip,
                lastFaction = r.LastFaction,
                lastSystem = r.LastSystem,
                timesSeen = r.TimesSeen,
                interdictionsByPilot = r.InterdictionsByPilot,
                killsOfPilot = r.KillsOfPilot,
                watchlistTag = r.WatchlistTag,
                watchlistNotes = r.WatchlistNotes,
                lastSeenUtc = r.LastSeenUtc.ToString("O")
            })
            .ToArray();

        return new
        {
            available = true,
            privacyActive,
            returnedCount = rows.Length,
            encounters = rows
        };
    }

    private McpDispatchResult HandleSearchSpanshFactions(JsonElement? requestId, JsonElement args)
    {
        string query = GetOptionalString(args, "query");
        if (string.IsNullOrWhiteSpace(query))
            return ErrorResult(200, requestId, McpServerConstants.InvalidParams, "Invalid params: query string is required.");

        bool dumpEnabled;
        lock (ConfigService.StateSyncRoot)
            dumpEnabled = _context.Config.Current.EnableSpanshFactionsDump;
        if (!dumpEnabled)
        {
            return ToolTextResult(requestId, "Spansh Factions Dump is disabled in HUDnopy Settings (opt-in required).", isError: true);
        }

        var dumpService = _context.GetSpanshFactionsDump?.Invoke();
        if (dumpService is null || !dumpService.GetStatus().HasIndex)
        {
            return ToolSuccess(requestId, new
            {
                available = false,
                message = "Offline Spansh Factions SQLite FTS5 index is not downloaded yet.",
                results = Array.Empty<object>()
            });
        }

        int limit = GetClampedInt(args, "limit", defaultValue: 15, min: 1, max: 50);
        var hits = dumpService.SearchFactions(query, limit);
        return ToolSuccess(requestId, new
        {
            available = true,
            query,
            count = hits.Count,
            results = hits.Select(h => new
            {
                name = h.Name,
                allegiance = h.Allegiance,
                government = h.Government,
                systemCount = h.SystemCount
            }).ToArray()
        });
    }

    private McpDispatchResult HandlePinFieldNote(JsonElement? requestId, JsonElement args)
    {
        string text = GetOptionalString(args, "text");
        if (string.IsNullOrWhiteSpace(text))
            return ErrorResult(200, requestId, McpServerConstants.InvalidParams, "Invalid params: text string is required.");

        bool writeEnabled;
        lock (ConfigService.StateSyncRoot)
            writeEnabled = _context.Config.Current.EnableMcpWriteTools;
        if (!writeEnabled)
        {
            return ToolTextResult(
                requestId,
                "MCP write tools are disabled in HUDnopy Settings (EnableMcpWriteTools = false).",
                isError: true);
        }

        var fieldNotes = _context.GetFieldNotes?.Invoke();
        if (fieldNotes is null)
            return ToolTextResult(requestId, "FieldNotesService is not available.", isError: true);

        var (settings, privacyActive, hideLocation, hideCarrier, hideTargets, _) = GetPrivacyFlags();
        bool redactNoteText = privacyActive && (hideLocation || hideTargets || hideCarrier);
        var rawState = _context.FileWatcher.State;
        var (ok, note, message) = fieldNotes.AddNote(text, hideSensitiveLocation: hideLocation);
        if (!ok || note is null)
        {
            string errMsg = redactNoteText
                ? StreamerPrivacyService.RedactFreeText(message, rawState, settings, "web")
                : message;
            return ToolTextResult(requestId, errMsg, isError: true);
        }

        string safeMsg = privacyActive
            ? StreamerPrivacyService.RedactFreeText(message, rawState, settings, "web")
            : message;
        return ToolSuccess(requestId, new
        {
            ok = true,
            message = safeMsg,
            note = new
            {
                id = note.Id,
                createdUtc = note.CreatedUtc.ToString("O"),
                locationDisplay = hideLocation ? StreamerPrivacyService.RedactedTag : note.LocationDisplay,
                noteText = redactNoteText
                    ? StreamerPrivacyService.RedactFreeText(note.NoteText, rawState, settings, "web")
                    : note.NoteText
            }
        });
    }

    private static McpDispatchResult ToolSuccess(JsonElement? requestId, object payload)
    {
        string json = JsonSerializer.Serialize(payload, JsonOptions);
        return ToolTextResult(requestId, json, isError: false);
    }

    private static McpDispatchResult ToolTextResult(JsonElement? requestId, string text, bool isError) =>
        SuccessResult(requestId, new
        {
            content = new[] { new { type = "text", text } },
            isError
        });

    private static McpDispatchResult SuccessResult(JsonElement? requestId, object result)
    {
        string json = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = requestId,
            result
        }, JsonOptions);
        return new McpDispatchResult(200, json);
    }

    private static McpDispatchResult ErrorResult(int httpStatus, JsonElement? requestId, int code, string message)
    {
        string json = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = requestId,
            error = new { code, message }
        }, JsonOptions);
        return new McpDispatchResult(httpStatus, json);
    }

    private static string GetOptionalString(JsonElement args, string prop)
    {
        if (args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty(prop, out var el) &&
            el.ValueKind == JsonValueKind.String)
        {
            return (el.GetString() ?? "").Trim();
        }
        return "";
    }

    private static bool GetOptionalBool(JsonElement args, string prop) =>
        args.ValueKind == JsonValueKind.Object &&
        args.TryGetProperty(prop, out var el) &&
        el.ValueKind == JsonValueKind.True;

    private static int GetClampedInt(JsonElement args, string prop, int defaultValue, int min, int max)
    {
        if (args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty(prop, out var el) &&
            el.ValueKind == JsonValueKind.Number &&
            el.TryGetInt32(out int val))
        {
            return Math.Clamp(val, min, max);
        }
        return defaultValue;
    }

    private static object[] BuildToolDefinitions(bool writeToolsEnabled, bool spanshDumpEnabled) =>
    [
        new
        {
            name = "get_ship_status",
            description = "Returns the current sanitized Elite Dangerous ship telemetry snapshot.",
            inputSchema = new { type = "object", properties = new { }, additionalProperties = false }
        },
        new
        {
            name = "get_navigation_and_route",
            description = "Returns current location, fuel autonomy, and active route feeder waypoints (privacy-redacted when enabled).",
            inputSchema = new { type = "object", properties = new { }, additionalProperties = false }
        },
        new
        {
            name = "get_cargo_and_missions",
            description = "Returns cargo hold contents, active missions, and top engineering materials.",
            inputSchema = new { type = "object", properties = new { }, additionalProperties = false }
        },
        new
        {
            name = "get_session_ledger",
            description = "Returns live session profitability, CR/h breakdown, and recent archived sessions.",
            inputSchema = new { type = "object", properties = new { }, additionalProperties = false }
        },
        new
        {
            name = "get_active_alerts",
            description = "Returns currently active HUDnopy telemetry and tactical alerts.",
            inputSchema = new { type = "object", properties = new { }, additionalProperties = false }
        },
        new
        {
            name = "get_field_notes",
            description = "Returns pinned commander field notes, optionally filtered by keyword.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    query = new { type = "string", description = "Optional keyword filter." },
                    limit = new { type = "integer", minimum = 1, maximum = 100, description = "Max notes to return (default 20)." }
                },
                additionalProperties = false
            }
        },
        new
        {
            name = "search_tactical_encounters",
            description = "Searches recorded CMDR/NPC encounters and watchlist tags.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    query = new { type = "string", description = "Optional pilot, ship, system, or note filter." },
                    watchlist_only = new { type = "boolean", description = "When true, returns only tagged watchlist entries." },
                    limit = new { type = "integer", minimum = 1, maximum = 100, description = "Max records to return (default 25)." }
                },
                additionalProperties = false
            }
        },
        new
        {
            name = "search_spansh_factions",
            description = spanshDumpEnabled
                ? "Searches the local offline SQLite FTS5 Spansh factions dump."
                : "Searches the local offline SQLite FTS5 Spansh factions dump (requires EnableSpanshFactionsDump; currently disabled).",
            annotations = new { readOnlyHint = true, enabled = spanshDumpEnabled },
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    query = new { type = "string", description = "Faction name search query." },
                    limit = new { type = "integer", minimum = 1, maximum = 50, description = "Max matches to return (default 15)." }
                },
                required = new[] { "query" },
                additionalProperties = false
            }
        },
        new
        {
            name = "pin_field_note",
            description = writeToolsEnabled
                ? "Pins a new field note tagged with current system/body/coordinates."
                : "Pins a new field note tagged with current system/body/coordinates (requires EnableMcpWriteTools = true; currently disabled).",
            annotations = new { readOnlyHint = false, enabled = writeToolsEnabled },
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    text = new { type = "string", description = "Note text to pin." }
                },
                required = new[] { "text" },
                additionalProperties = false
            }
        }
    ];
}
