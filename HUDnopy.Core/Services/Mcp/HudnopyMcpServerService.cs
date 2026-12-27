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
using System.Text.Json;
using HUDnopy.Models;

namespace HUDnopy.Services.Mcp;

/// <summary>
/// Dispatches MCP JSON-RPC 2.0 requests against live HUDnopy telemetry snapshots and
/// local SQLite-backed stores while honoring <see cref="StreamerPrivacyService"/> redaction.
/// </summary>
public sealed class HudnopyMcpServerService
{
    private const string ResourceShipState = "hudnopy://telemetry/ship-state";
    private const string ResourceAlerts = "hudnopy://telemetry/alerts";
    private const string ResourceSessionLedger = "hudnopy://telemetry/session-ledger";

    private static readonly JsonSerializerOptions JsonOptions = HttpClientHeaderDefaults.CamelCaseJsonOptions;
    private static readonly object[] ToolDefinitions = BuildToolDefinitions();
    private static readonly object[] ResourceDefinitions =
    [
        new
        {
            uri = ResourceShipState,
            name = "Live Ship State",
            description = "Current sanitized Elite Dangerous ship telemetry snapshot.",
            mimeType = "application/json"
        },
        new
        {
            uri = ResourceAlerts,
            name = "Active Alerts",
            description = "Currently active HUDnopy telemetry and tactical alerts.",
            mimeType = "application/json"
        },
        new
        {
            uri = ResourceSessionLedger,
            name = "Session Ledger",
            description = "Live session earnings, CR/h breakdown, and recent archived sessions.",
            mimeType = "application/json"
        }
    ];

    private readonly McpRuntimeContext _context;

    /// <summary>Creates a new MCP dispatcher backed by <paramref name="context"/>.</summary>
    public HudnopyMcpServerService(McpRuntimeContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    /// <summary>
    /// Parses and dispatches a single MCP JSON-RPC 2.0 request or notification.
    /// </summary>
    public McpDispatchResult HandleJsonRpc(string rawJson)
    {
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

            bool hasId = root.TryGetProperty("id", out var idElement) && idElement.ValueKind != JsonValueKind.Undefined;
            if (!hasId)
            {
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
                return method switch
                {
                    "initialize" => SuccessResult(requestId, new
                    {
                        protocolVersion = McpServerConstants.NegotiateProtocolVersion(
                            paramsEl.ValueKind == JsonValueKind.Object &&
                            paramsEl.TryGetProperty("protocolVersion", out var requestedVersion) &&
                            requestedVersion.ValueKind == JsonValueKind.String
                                ? requestedVersion.GetString()
                                : null),
                        capabilities = new
                        {
                            tools = new { listChanged = false },
                            resources = new { subscribe = false, listChanged = false }
                        },
                        serverInfo = new
                        {
                            name = McpServerConstants.ServerName,
                            version = HttpClientHeaderDefaults.ProductVersion
                        }
                    }),
                    "ping" => SuccessResult(requestId, new { }),
                    "tools/list" => SuccessResult(requestId, new { tools = ToolDefinitions }),
                    "tools/call" => HandleToolCall(requestId, paramsEl),
                    "resources/list" => SuccessResult(requestId, new { resources = ResourceDefinitions }),
                    "resources/read" => HandleResourceRead(requestId, paramsEl),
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
            ResourceShipState => BuildShipStatusPayload(),
            ResourceAlerts => BuildAlertsPayload(),
            ResourceSessionLedger => BuildSessionLedgerPayload(),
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

    private object BuildShipStatusPayload()
    {
        var state = GetSanitizedState(out _, out var settings, out bool privacyActive);
        bool hideCredits = privacyActive && settings.HideCredits;
        double hullPct = state.HasHullTelemetry && double.IsFinite(state.HullHealth)
            ? Math.Round(Math.Clamp(state.HullHealth, 0, 100), 1)
            : -1;
        double fuelPct = state.HasFuelTelemetry && double.IsFinite(state.FuelMax) && state.FuelMax > 0 && double.IsFinite(state.FuelMain)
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
            fuelMainTons = state.HasFuelTelemetry && double.IsFinite(state.FuelMain) ? Math.Round(state.FuelMain, 2) : -1,
            fuelMaxTons = state.HasFuelCapacity && double.IsFinite(state.FuelMax) ? Math.Round(state.FuelMax, 2) : -1,
            fuelPercent = fuelPct,
            pips = new { sys = state.PipsSys, eng = state.PipsEng, wep = state.PipsWep },
            overHeating = state.OverHeating,
            lowFuel = state.LowFuel,
            docked = state.Docked,
            supercruise = state.Supercruise,
            inSrv = state.InSRV,
            onFoot = state.OnFoot,
            activeAlertsCount = _context.Alerts.Alerts.Count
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
                    distanceLy = w.DistanceLy,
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
            starPos = hideLocation ? null : state.StarPos,
            autonomy = autonomy is null
                ? null
                : new
                {
                    jumpRangeLy = autonomy.CurrentJumpRangeLy,
                    totalRangeRemainingLy = autonomy.TotalRangeRemainingLy,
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
                faction = privacyActive && settings.HideTargetsAndCmdr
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

        var alerts = _context.Alerts.Alerts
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
        var rawState = _context.FileWatcher.State;
        var (settings, privacyActive, hideLocation, _, hideTargets, _) = GetPrivacyFlags();
        if (fieldNotes is null)
            return new { available = false, privacyActive, notes = Array.Empty<object>() };

        string query = GetOptionalString(args, "query");
        int limit = GetClampedInt(args, "limit", defaultValue: 20, min: 1, max: 100);
        var snap = fieldNotes.CurrentSnapshot;

        bool redactNoteText = privacyActive && (hideLocation || hideTargets);
        var projected = snap.Notes.Select(n => (
            Note: n,
            SafeText: redactNoteText
                ? StreamerPrivacyService.RedactFreeText(n.NoteText, rawState, settings, "web")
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

        var (settings, privacyActive, hideLocation, _, hideTargets, _) = GetPrivacyFlags();
        var rawState = _context.FileWatcher.State;
        var (ok, note, message) = fieldNotes.AddNote(text, hideSensitiveLocation: hideLocation);
        if (!ok || note is null)
            return ToolTextResult(requestId, message, isError: true);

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
                noteText = privacyActive && (hideLocation || hideTargets)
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

    private static object[] BuildToolDefinitions() =>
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
            description = "Searches the local offline SQLite FTS5 Spansh factions dump (requires EnableSpanshFactionsDump).",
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
            description = "Pins a new field note tagged with current system/body/coordinates (requires EnableMcpWriteTools = true).",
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
