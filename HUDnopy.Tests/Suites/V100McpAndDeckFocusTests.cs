// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Tests/Suites/V100McpAndDeckFocusTests.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Regression suite #82 covering the opt-in local MCP server
//              (POST /mcp JSON-RPC 2.0, loopback/CSRF/size guards, Streamer Privacy,
//              write-tool opt-in) and WPF Control Deck Focusable="False" contracts.
// -----------------------------------------------------------------------------

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using HUDnopy.Models;
using HUDnopy.Services;
using HUDnopy.Services.Mcp;

namespace HUDnopy.Tests;

internal static partial class Program
{
    private static async Task TestV100Block2McpServerAndDeckFocusAsync()
    {
        // 1. Opt-in defaults must be strictly false
        var defaultCfg = new AppConfig();
        Assert(!defaultCfg.EnableMcpServer && !defaultCfg.EnableMcpWriteTools,
            "EnableMcpServer and EnableMcpWriteTools must default to false (opt-in, read-only by default).");

        using var scope = new TempTestDir("v100_mcp");
        var cfg = CreateIsolatedConfig(scope.Path, "mcp-cfg.json");
        await using var webScope = await TestWebServerScope.StartAsync(cfg);

        var privacy = new StreamerPrivacyService(cfg);
        using var ledger = new SessionLedgerService(webScope.Stack.Hub, Path.Combine(scope.Path, SessionLedgerService.LegacyFileName));
        using var notes = new FieldNotesService(cfg, webScope.Stack.Watcher, scope.Path);
        using var encounters = new TacticalEncounterService(webScope.Stack.Hub, webScope.Stack.Watcher, Path.Combine(scope.Path, TacticalEncounterService.LegacyFileName));

        webScope.Server.StreamerPrivacy = privacy;
        webScope.Server.SessionLedger = ledger;
        webScope.Server.FieldNotes = notes;
        webScope.Server.TacticalEncounters = encounters;

        webScope.Stack.Watcher.ApplyCapiEnrichment(s =>
        {
            s.IsGameDetected = true;
            s.CommanderName = "CMDR SECRET";
            s.ShipName = "Shadow Hawk";
            s.ShipIdent = "SH-01";
            s.ShipType = "KraitMkII";
            s.CurrentSystem = "Raxxla";
            s.BodyName = "Raxxla 1 A";
            s.StationName = "Secret Port";
            s.Credits = 987_654_321;
            s.HasHullTelemetry = true;
            s.HullHealth = 92.5;
            s.HasFuelTelemetry = true;
            s.HasFuelCapacity = true;
            s.FuelMain = 24.0;
            s.FuelMax = 32.0;
            s.StarPos = [100.0, 200.0, 300.0];
        });

        Assert(notes.AddNote("Hidden cache at Raxxla crater").Ok, "Seed field note failed.");
        Assert(encounters.SetWatchlistTag("CMDR TARGET", "Hostile", "Seen in Raxxla"), "Seed encounter failed.");
        webScope.Stack.Alerts.NotifyPluginAlert("Raxxla Alert", "CMDR SECRET spotted at Secret Port in Raxxla");

        string mcpUrl = $"{webScope.BaseUrl}/mcp";

        static HttpRequestMessage MakeMcpRequest(string url, string body, string? origin = null)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            if (origin is not null)
                req.Headers.TryAddWithoutValidation("Origin", origin);
            return req;
        }

        // 2. Disabled gate -> 404 Not Found
        using (var req = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":1,"method":"ping"}"""))
        using (var res = await webScope.Http.SendAsync(req))
        {
            Assert(res.StatusCode == HttpStatusCode.NotFound,
                $"Disabled MCP endpoint must return 404, got {res.StatusCode}.");
        }

        // Enable MCP server (still read-only: EnableMcpWriteTools = false)
        cfg.Current.EnableMcpServer = true;

        // 3. Cross-Origin CSRF check -> 403 Forbidden
        using (var req = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":1,"method":"ping"}""", origin: "https://evil.example"))
        using (var res = await webScope.Http.SendAsync(req))
        {
            Assert(res.StatusCode == HttpStatusCode.Forbidden,
                $"Cross-origin POST /mcp must return 403 Forbidden, got {res.StatusCode}.");
        }

        // 4. Oversized body (> 64 KiB) -> 413 Payload Too Large
        string oversized = new('a', McpServerConstants.MaxRequestBytes + 1024);
        using (var req = MakeMcpRequest(mcpUrl, oversized))
        using (var res = await webScope.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead))
        {
            Assert(res.StatusCode == HttpStatusCode.RequestEntityTooLarge,
                $"Oversized POST /mcp body must return 413, got {res.StatusCode}.");
        }

        // 4b. Block 8: Valid MCP request > 4 KiB and <= 64 KiB (~10 KiB) must succeed (not hit Kestrel global 4 KiB cap)
        string padding = new('x', 10 * 1024);
        string mediumInit = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = "med",
            method = "initialize",
            @params = new { clientInfo = new { name = "test", pad = padding } }
        });
        using (var req = MakeMcpRequest(mcpUrl, mediumInit))
        using (var res = await webScope.Http.SendAsync(req))
        {
            string body = await res.Content.ReadAsStringAsync();
            Assert(res.StatusCode == HttpStatusCode.OK && body.Contains(McpServerConstants.ProtocolVersion, StringComparison.Ordinal),
                $"Valid ~10 KiB MCP request must return 200 OK, got ({res.StatusCode}) {body}");
        }

        // 5. MCP JSON-RPC 2.0 protocol lifecycle
        using (var initReq = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}"""))
        using (var initRes = await webScope.Http.SendAsync(initReq))
        {
            string body = await initRes.Content.ReadAsStringAsync();
            Assert(initRes.StatusCode == HttpStatusCode.OK &&
                   body.Contains(McpServerConstants.ProtocolVersion, StringComparison.Ordinal) &&
                   body.Contains("\"name\":\"hudnopy\"", StringComparison.Ordinal),
                $"MCP initialize failed ({initRes.StatusCode}): {body}");
        }

        // 5a. v1.0.1: MCP protocol revision negotiation (echo supported revisions, fall back to latest) + MCP-Protocol-Version header guard
        Assert(McpServerConstants.SupportedProtocolVersions.Contains(McpServerConstants.ProtocolVersion) &&
               McpServerConstants.SupportedProtocolVersions.Contains(McpServerConstants.DefaultAssumedProtocolVersion) &&
               McpServerConstants.SupportedProtocolVersions[0] == McpServerConstants.ProtocolVersion &&
               McpServerConstants.NegotiateProtocolVersion(null) == McpServerConstants.ProtocolVersion &&
               McpServerConstants.NegotiateProtocolVersion("") == McpServerConstants.ProtocolVersion &&
               McpServerConstants.NegotiateProtocolVersion("1999-01-01") == McpServerConstants.ProtocolVersion &&
               McpServerConstants.NegotiateProtocolVersion("2025-06-18") == "2025-06-18",
            "McpServerConstants must expose latest-first SupportedProtocolVersions and negotiate unknown/empty revisions to the latest.");

        foreach (string requested in new[] { "2024-11-05", "2025-03-26", "2025-06-18", "2025-11-25" })
        {
            string initBody = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = "nv",
                method = "initialize",
                @params = new { protocolVersion = requested }
            });
            using var negReq = MakeMcpRequest(mcpUrl, initBody);
            using var negRes = await webScope.Http.SendAsync(negReq);
            string negBody = await negRes.Content.ReadAsStringAsync();
            Assert(negRes.StatusCode == HttpStatusCode.OK &&
                   negBody.Contains($"\"protocolVersion\":\"{requested}\"", StringComparison.Ordinal),
                $"MCP initialize must echo supported revision '{requested}', got: {negBody}");
        }

        using (var unknownVerReq = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":"nu","method":"initialize","params":{"protocolVersion":"1999-01-01"}}"""))
        using (var unknownVerRes = await webScope.Http.SendAsync(unknownVerReq))
        {
            string body = await unknownVerRes.Content.ReadAsStringAsync();
            Assert(unknownVerRes.StatusCode == HttpStatusCode.OK &&
                   body.Contains($"\"protocolVersion\":\"{McpServerConstants.ProtocolVersion}\"", StringComparison.Ordinal),
                $"MCP initialize with an unsupported revision must answer with the latest supported revision, got: {body}");
        }

        using (var badHeaderReq = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":"h1","method":"ping"}"""))
        {
            badHeaderReq.Headers.TryAddWithoutValidation(McpServerConstants.ProtocolVersionHeader, "1999-01-01");
            using var badHeaderRes = await webScope.Http.SendAsync(badHeaderReq);
            Assert(badHeaderRes.StatusCode == HttpStatusCode.BadRequest,
                $"Unsupported MCP-Protocol-Version header must return 400, got {badHeaderRes.StatusCode}.");
        }

        using (var goodHeaderReq = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":"h2","method":"ping"}"""))
        {
            goodHeaderReq.Headers.TryAddWithoutValidation(McpServerConstants.ProtocolVersionHeader, "2025-06-18");
            using var goodHeaderRes = await webScope.Http.SendAsync(goodHeaderReq);
            Assert(goodHeaderRes.StatusCode == HttpStatusCode.OK,
                $"Supported MCP-Protocol-Version header must be accepted, got {goodHeaderRes.StatusCode}.");
        }

        using (var notifReq = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","method":"notifications/initialized"}"""))
        using (var notifRes = await webScope.Http.SendAsync(notifReq))
        {
            Assert(notifRes.StatusCode == HttpStatusCode.Accepted,
                $"MCP notification must return 202 Accepted, got {notifRes.StatusCode}.");
        }

        using (var pingReq = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":"p1","method":"ping"}"""))
        using (var pingRes = await webScope.Http.SendAsync(pingReq))
        {
            string body = await pingRes.Content.ReadAsStringAsync();
            Assert(pingRes.StatusCode == HttpStatusCode.OK &&
                   body.Contains("\"id\":\"p1\"", StringComparison.Ordinal) &&
                   body.Contains("\"result\":{}", StringComparison.Ordinal),
                $"MCP ping failed: {body}");
        }

        using (var toolsReq = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":2,"method":"tools/list"}"""))
        using (var toolsRes = await webScope.Http.SendAsync(toolsReq))
        {
            string body = await toolsRes.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            var toolNames = doc.RootElement.GetProperty("result").GetProperty("tools")
                .EnumerateArray()
                .Select(static t => t.GetProperty("name").GetString() ?? "")
                .ToHashSet(StringComparer.Ordinal);
            string[] expectedTools =
            [
                "get_ship_status",
                "get_navigation_and_route",
                "get_cargo_and_missions",
                "get_session_ledger",
                "get_active_alerts",
                "get_field_notes",
                "search_tactical_encounters",
                "search_spansh_factions",
                "pin_field_note"
            ];
            Assert(expectedTools.All(toolNames.Contains),
                $"MCP tools/list missing expected tools. Got: {string.Join(", ", toolNames)}");
        }

        using (var resListReq = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":3,"method":"resources/list"}"""))
        using (var resListRes = await webScope.Http.SendAsync(resListReq))
        {
            string body = await resListRes.Content.ReadAsStringAsync();
            Assert(resListRes.StatusCode == HttpStatusCode.OK &&
                   body.Contains("hudnopy://telemetry/ship-state", StringComparison.Ordinal) &&
                   body.Contains("hudnopy://telemetry/alerts", StringComparison.Ordinal) &&
                   body.Contains("hudnopy://telemetry/session-ledger", StringComparison.Ordinal),
                $"MCP resources/list missing expected URIs: {body}");
        }

        using (var readReq = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":4,"method":"resources/read","params":{"uri":"hudnopy://telemetry/ship-state"}}"""))
        using (var readRes = await webScope.Http.SendAsync(readReq))
        {
            string body = await readRes.Content.ReadAsStringAsync();
            Assert(readRes.StatusCode == HttpStatusCode.OK && body.Contains("Raxxla", StringComparison.Ordinal),
                $"MCP resources/read ship-state failed: {body}");
        }

        // Error codes: parse error (-32700), method not found (-32601), unknown tool (-32602), unknown URI (-32602)
        using (var badJsonReq = MakeMcpRequest(mcpUrl, "{broken-json"))
        using (var badJsonRes = await webScope.Http.SendAsync(badJsonReq))
        {
            string body = await badJsonRes.Content.ReadAsStringAsync();
            Assert(badJsonRes.StatusCode == HttpStatusCode.BadRequest && body.Contains("-32700", StringComparison.Ordinal),
                $"Expected -32700 parse error, got ({badJsonRes.StatusCode}) {body}");
        }

        using (var unknownMethodReq = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":5,"method":"nope/method"}"""))
        using (var unknownMethodRes = await webScope.Http.SendAsync(unknownMethodReq))
        {
            string body = await unknownMethodRes.Content.ReadAsStringAsync();
            Assert(body.Contains("-32601", StringComparison.Ordinal),
                $"Expected -32601 method not found, got {body}");
        }

        using (var unknownToolReq = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"does_not_exist"}}"""))
        using (var unknownToolRes = await webScope.Http.SendAsync(unknownToolReq))
        {
            string body = await unknownToolRes.Content.ReadAsStringAsync();
            Assert(body.Contains("-32602", StringComparison.Ordinal),
                $"Expected -32602 for unknown tool, got {body}");
        }

        using (var unknownUriReq = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":7,"method":"resources/read","params":{"uri":"hudnopy://unknown"}}"""))
        using (var unknownUriRes = await webScope.Http.SendAsync(unknownUriReq))
        {
            string body = await unknownUriRes.Content.ReadAsStringAsync();
            Assert(body.Contains("-32602", StringComparison.Ordinal),
                $"Expected -32602 for unknown resource URI, got {body}");
        }

        // 6. Streamer Privacy enforcement across tools & resources
        privacy.SetPrivacy(
            enabled: true,
            scope: "global",
            hideLocation: true,
            hideCarrier: true,
            hideTargetsAndCmdr: true,
            hideCredits: true,
            redactAlertsAndTts: true);

        using (var privShipReq = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"get_ship_status"}}"""))
        using (var privShipRes = await webScope.Http.SendAsync(privShipReq))
        {
            string body = await privShipRes.Content.ReadAsStringAsync();
            Assert(!body.Contains("Raxxla", StringComparison.OrdinalIgnoreCase) &&
                   !body.Contains("CMDR SECRET", StringComparison.OrdinalIgnoreCase) &&
                   !body.Contains("SH-01", StringComparison.OrdinalIgnoreCase) &&
                   !body.Contains("Secret Port", StringComparison.OrdinalIgnoreCase) &&
                   !body.Contains("987654321", StringComparison.Ordinal) &&
                   body.Contains(StreamerPrivacyService.RedactedTag, StringComparison.Ordinal),
                $"MCP get_ship_status leaked sensitive data under Streamer Privacy: {body}");
        }

        using (var privNotesReq = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"get_field_notes"}}"""))
        using (var privNotesRes = await webScope.Http.SendAsync(privNotesReq))
        {
            string body = await privNotesRes.Content.ReadAsStringAsync();
            Assert(!body.Contains("Raxxla", StringComparison.OrdinalIgnoreCase) &&
                   body.Contains(StreamerPrivacyService.RedactedTag, StringComparison.Ordinal),
                $"MCP get_field_notes leaked location under Streamer Privacy: {body}");
        }

        using (var privEncReq = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"search_tactical_encounters"}}"""))
        using (var privEncRes = await webScope.Http.SendAsync(privEncReq))
        {
            string body = await privEncRes.Content.ReadAsStringAsync();
            Assert(!body.Contains("CMDR TARGET", StringComparison.OrdinalIgnoreCase) &&
                   !body.Contains("Raxxla", StringComparison.OrdinalIgnoreCase),
                $"MCP search_tactical_encounters leaked target/system under Streamer Privacy: {body}");
        }

        using (var privResReq = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":11,"method":"resources/read","params":{"uri":"hudnopy://telemetry/ship-state"}}"""))
        using (var privResRes = await webScope.Http.SendAsync(privResReq))
        {
            string body = await privResRes.Content.ReadAsStringAsync();
            Assert(!body.Contains("Raxxla", StringComparison.OrdinalIgnoreCase) &&
                   !body.Contains("987654321", StringComparison.Ordinal),
                $"MCP resources/read leaked sensitive data under Streamer Privacy: {body}");
        }

        // 6b. Block 8: GET /api/state alerts & activeAlerts must redact sensitive text under Streamer Privacy
        using (var stateRes = await webScope.Http.GetAsync($"{webScope.BaseUrl}/api/state"))
        {
            string stateJson = await stateRes.Content.ReadAsStringAsync();
            Assert(stateRes.StatusCode == HttpStatusCode.OK, $"GET /api/state failed: {stateRes.StatusCode}");
            using var stateDoc = JsonDocument.Parse(stateJson);
            string alertsJson = stateDoc.RootElement.GetProperty("alerts").GetRawText();
            string activeAlertsJson = stateDoc.RootElement.GetProperty("activeAlerts").GetRawText();
            Assert(!alertsJson.Contains("Raxxla", StringComparison.OrdinalIgnoreCase) &&
                   !alertsJson.Contains("CMDR SECRET", StringComparison.OrdinalIgnoreCase) &&
                   !alertsJson.Contains("Secret Port", StringComparison.OrdinalIgnoreCase) &&
                   alertsJson.Contains(StreamerPrivacyService.RedactedTag, StringComparison.Ordinal) &&
                   !activeAlertsJson.Contains("Raxxla", StringComparison.OrdinalIgnoreCase) &&
                   !activeAlertsJson.Contains("CMDR SECRET", StringComparison.OrdinalIgnoreCase) &&
                   !activeAlertsJson.Contains("Secret Port", StringComparison.OrdinalIgnoreCase),
                $"Web HUD /api/state leaked sensitive alert data under Streamer Privacy. alerts={alertsJson} activeAlerts={activeAlertsJson}");
        }

        // 6c. Block 8: POST /api/field-notes must redact its HTTP response while preserving the note locally
        using (var webNoteReq = MakeMcpRequest($"{webScope.BaseUrl}/api/field-notes", """{"text":"Web privacy note"}""", origin: webScope.BaseUrl))
        using (var webNoteRes = await webScope.Http.SendAsync(webNoteReq))
        {
            string webNoteBody = await webNoteRes.Content.ReadAsStringAsync();
            Assert(webNoteRes.StatusCode == HttpStatusCode.OK &&
                   webNoteBody.Contains("\"ok\":true", StringComparison.Ordinal) &&
                   webNoteBody.Contains("\"note\":null", StringComparison.Ordinal) &&
                   !webNoteBody.Contains("Raxxla", StringComparison.OrdinalIgnoreCase) &&
                   notes.CurrentSnapshot.Notes.Any(n => n.NoteText == "Web privacy note"),
                $"POST /api/field-notes leaked location or failed to save note: ({webNoteRes.StatusCode}) {webNoteBody}");
        }

        // 6d. Block 8: MCP get_ship_status must handle non-finite FuelMain (NaN) without JSON serialization error
        webScope.Stack.Watcher.ApplyCapiEnrichment(s => s.FuelMain = double.NaN);
        try
        {
            using var nanReq = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":"nan","method":"tools/call","params":{"name":"get_ship_status"}}""");
            using var nanRes = await webScope.Http.SendAsync(nanReq);
            string nanBody = await nanRes.Content.ReadAsStringAsync();
            using var nanOuter = JsonDocument.Parse(nanBody);
            string innerText = nanOuter.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString() ?? "";
            using var nanInner = JsonDocument.Parse(innerText);
            Assert(nanRes.StatusCode == HttpStatusCode.OK &&
                   nanInner.RootElement.GetProperty("fuelMainTons").GetDouble() == -1,
                $"MCP get_ship_status must return fuelMainTons:-1 for NaN FuelMain, got ({nanRes.StatusCode}) {innerText}");
        }
        finally
        {
            webScope.Stack.Watcher.ApplyCapiEnrichment(s => s.FuelMain = 24.0);
        }

        // 6e. Block 8: MCP non-object/non-null params returns -32602 while params:null is tolerated
        using (var badParamsReq = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":"bp1","method":"ping","params":[1,2]}"""))
        using (var badParamsRes = await webScope.Http.SendAsync(badParamsReq))
        {
            string body = await badParamsRes.Content.ReadAsStringAsync();
            Assert(body.Contains("-32602", StringComparison.Ordinal),
                $"Expected -32602 for non-object JSON-RPC params, got ({badParamsRes.StatusCode}) {body}");
        }
        using (var nullParamsReq = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":"bp2","method":"ping","params":null}"""))
        using (var nullParamsRes = await webScope.Http.SendAsync(nullParamsReq))
        {
            string body = await nullParamsRes.Content.ReadAsStringAsync();
            Assert(nullParamsRes.StatusCode == HttpStatusCode.OK && body.Contains("\"result\":{}", StringComparison.Ordinal),
                $"Expected 200 OK for params:null on ping, got ({nullParamsRes.StatusCode}) {body}");
        }

        // 6f. Block 8: MCP get_field_notes must filter after redaction (no search oracle leak)
        using (var oracleReq = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":"fn-oracle","method":"tools/call","params":{"name":"get_field_notes","arguments":{"query":"Raxxla"}}}"""))
        using (var oracleRes = await webScope.Http.SendAsync(oracleReq))
        {
            string oracleBody = await oracleRes.Content.ReadAsStringAsync();
            using var outer = JsonDocument.Parse(oracleBody);
            string innerText = outer.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString() ?? "";
            using var inner = JsonDocument.Parse(innerText);
            Assert(oracleRes.StatusCode == HttpStatusCode.OK &&
                   inner.RootElement.GetProperty("returnedCount").GetInt32() == 0,
                $"MCP get_field_notes must not leak redacted system tokens via query filter: {innerText}");
        }

        // 6g. Block 8: MCP get_navigation_and_route redacts route.sourceName under HideLocation
        var routeFeeder = new RouteFeederService(cfg, webScope.Stack.Watcher, webScope.Stack.Hub);
        try
        {
            webScope.Server.RouteFeeder = routeFeeder;
            routeFeeder.ImportRouteText("Raxxla\nSol", "SecretRoute-Raxxla.csv");
            using var navReq = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":"nav-priv","method":"tools/call","params":{"name":"get_navigation_and_route"}}""");
            using var navRes = await webScope.Http.SendAsync(navReq);
            string navBody = await navRes.Content.ReadAsStringAsync();
            Assert(navRes.StatusCode == HttpStatusCode.OK &&
                   !navBody.Contains("SecretRoute-Raxxla", StringComparison.OrdinalIgnoreCase) &&
                   navBody.Contains(StreamerPrivacyService.RedactedTag, StringComparison.Ordinal),
                $"MCP get_navigation_and_route must redact route.sourceName under HideLocation: {navBody}");
        }
        finally
        {
            webScope.Server.RouteFeeder = null;
            routeFeeder.Dispose();
        }

        // 6h. Block 8: WebServerService.BuildFullPayload() redacts ShipIntegrity.ShipLabel under HideTargetsAndCmdr
        using (var siSvc = new ShipIntegrityService(webScope.Stack.Watcher, webScope.Stack.Hub, Path.Combine(scope.Path, "b8-ship-integrity.json")))
        {
            webScope.Server.ShipIntegrity = siSvc;
            try
            {
                siSvc.SetProtectZeroPaintjob(true);
                var maskedPayload = webScope.Server.BuildFullPayload();
                Assert(string.IsNullOrEmpty(maskedPayload.ShipIntegrity.ShipLabel) ||
                       maskedPayload.ShipIntegrity.ShipLabel == StreamerPrivacyService.RedactedTag,
                    $"BuildFullPayload must redact ShipIntegrity.ShipLabel under HideTargetsAndCmdr (got '{maskedPayload.ShipIntegrity.ShipLabel}').");
            }
            finally
            {
                webScope.Server.ShipIntegrity = null;
            }
        }

        // 7. Write-tool opt-in gate (EnableMcpWriteTools)
        int notesCountBeforeWriteGate = notes.CurrentSnapshot.TotalCount;
        using (var deniedWriteReq = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":12,"method":"tools/call","params":{"name":"pin_field_note","arguments":{"text":"Should fail"}}}"""))
        using (var deniedWriteRes = await webScope.Http.SendAsync(deniedWriteReq))
        {
            string body = await deniedWriteRes.Content.ReadAsStringAsync();
            Assert(body.Contains("\"isError\":true", StringComparison.Ordinal) && notes.CurrentSnapshot.TotalCount == notesCountBeforeWriteGate,
                $"pin_field_note must reject when EnableMcpWriteTools is false: {body}");
        }

        cfg.Current.EnableMcpWriteTools = true;
        using (var allowedWriteReq = MakeMcpRequest(mcpUrl, """{"jsonrpc":"2.0","id":13,"method":"tools/call","params":{"name":"pin_field_note","arguments":{"text":"MCP pinned crater"}}}"""))
        using (var allowedWriteRes = await webScope.Http.SendAsync(allowedWriteReq))
        {
            string body = await allowedWriteRes.Content.ReadAsStringAsync();
            Assert(body.Contains("\"isError\":false", StringComparison.Ordinal) && notes.CurrentSnapshot.TotalCount == notesCountBeforeWriteGate + 1,
                $"pin_field_note must succeed when EnableMcpWriteTools is true: {body}");
        }

        // 8. WPF Control Deck Focusable="False" source contracts
        string repoRoot = FindRepoRoot();
        string deckEditorCs = await File.ReadAllTextAsync(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.DeckEditor.cs"));
        string operationsCs = await File.ReadAllTextAsync(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.Operations.cs"));
        string mainWindowXaml = await File.ReadAllTextAsync(Path.Combine(repoRoot, "HUDnopy.Desktop", "MainWindow.xaml"));

        Assert(deckEditorCs.Contains("Focusable = false,", StringComparison.Ordinal),
            "MainWindow.DeckEditor.cs must set Focusable = false on Control Deck action buttons.");
        Assert(operationsCs.Contains("Focusable = false,", StringComparison.Ordinal),
            "MainWindow.Operations.cs must set Focusable = false on Control Deck category buttons.");
        Assert(mainWindowXaml.Contains("x:Name=\"ChkAutoContextDeck\"", StringComparison.Ordinal) &&
               mainWindowXaml.Contains("ChkAutoContextDeck\" Grid.Column=\"1\" Content=\"Cambio contextual automático\" local:UiText.Key=\"autoContext\" Foreground=\"{DynamicResource HudTextBrush}\" Focusable=\"False\"", StringComparison.Ordinal),
            "MainWindow.xaml must set Focusable=\"False\" on ChkAutoContextDeck.");

        // 9. Block 10 Desktop WPF audit source contracts
        string detailInspectorCs = await File.ReadAllTextAsync(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.DetailInspector.cs"));
        string settingsAlertsCs = await File.ReadAllTextAsync(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.SettingsAndAlerts.cs"));
        string explorationLoreCs = await File.ReadAllTextAsync(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.ExplorationAndLore.cs"));

        Assert(detailInspectorCs.Contains("gMs2 / 9.80665:F2", StringComparison.Ordinal) &&
               !detailInspectorCs.Contains("$\"{g:F2} G\"", StringComparison.Ordinal),
            "MainWindow.DetailInspector.cs must convert SurfaceGravity from m/s² to G (divide by 9.80665).");
        Assert(settingsAlertsCs.Contains("if (!mcpEnabled)\n                sv.ChkEnableMcpWriteTools.IsChecked = false;", StringComparison.Ordinal) ||
               settingsAlertsCs.Contains("if (!mcpEnabled)\r\n                sv.ChkEnableMcpWriteTools.IsChecked = false;", StringComparison.Ordinal),
            "MainWindow.SettingsAndAlerts.cs must uncheck ChkEnableMcpWriteTools when disabling EnableMcpServer.");
        Assert(mainWindowXaml.Contains("Focusable=\"False\" Click=\"BtnAction_Click\" Tag=\"Supercruise\"", StringComparison.Ordinal) &&
               mainWindowXaml.Contains("Focusable=\"False\" Click=\"BtnAction_Click\" Tag=\"IncreaseSystemsPower\"", StringComparison.Ordinal) &&
               mainWindowXaml.Contains("BtnPipCombat\" Tag=\"combat\"", StringComparison.Ordinal) &&
               mainWindowXaml.Contains("Focusable=\"False\" Click=\"BtnPipPreset_Click\"", StringComparison.Ordinal),
            "MainWindow.xaml must set Focusable=\"False\" on Quick Flight and PIP buttons.");
        Assert(explorationLoreCs.Contains("StreamerPrivacyService.RedactedTag, StringComparison.Ordinal", StringComparison.Ordinal),
            "MainWindow.ExplorationAndLore.cs must resolve redacted surface bookmarks by index + CreatedAt under Streamer Privacy.");
    }
}
