// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Tests/Suites/WebServerSecurityAndDesktopTests.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Regression tests for WebServerService HTTP/WebSocket concurrency, LAN auth/CSRF/CSP,
//              DPAPI secrets, QR matrix, bindings/input/deck security, crash sanitization, and WPF STA smoke.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;
using HUDnopy.Services;

namespace HUDnopy.Tests;

internal static partial class Program
{
    private static async Task TestWebServerLoopbackHttpAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_web_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        int port;
        using (var tcp = new TcpListener(IPAddress.Loopback, 0))
        {
            tcp.Start();
            port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        }

        var cfgSvc = new ConfigService();
        cfgSvc.Current.JournalFolderPath = tempDir;
        cfgSvc.Current.CaptureUnhandledEvents = false;
        cfgSvc.Current.WebAccessMode = "local";
        cfgSvc.Current.WebServerPort = port;
        cfgSvc.Current.EnableSpanshSystemData = false;
        cfgSvc.Current.EnableEdsmSync = false;
        cfgSvc.Current.EnableInaraSync = false;
        cfgSvc.Current.EnableEddnUpload = false;

        var bindings = new BindingsService(cfgSvc);
        var inputSim = new InputSimulatorService(bindings, cfgSvc);
        var hub = new GameEventHub();
        using var watcher = new EliteFileWatcherService(cfgSvc, inputSim, hub);
        var alerts = new AlertService(cfgSvc, watcher, hub);
        using var piper = new PiperTtsService();
        var speech = new AlertSpeechService(alerts, cfgSvc, piper);
        using var spansh = new SpanshSystemDataService(cfgSvc, watcher);
        using var commSync = new CommunitySyncService(cfgSvc, watcher, hub);
        using var galnet = new GalnetService();
        using var galaxy = new GalaxyStatusService();
        using var copilot = new AiCopilotService(cfgSvc, watcher, bindings, inputSim, spansh, commSync, galnet, galaxy, speech, hub);
        using var webServer = new WebServerService(cfgSvc, watcher, bindings, inputSim, alerts, spansh, copilot, galaxy, galnet);

        try
        {
            await webServer.StartAsync();
            string baseUrl = webServer.GetAccessUrls().FirstOrDefault()?.TrimEnd('/') ?? $"https://127.0.0.1:{port}";
            using var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

            // 1. HTML + CSS + JS assets return 200 OK (and Brotli pre-compression when Accept-Encoding: br is sent)
            using var rHtml = await http.GetAsync($"{baseUrl}/");
            Assert(rHtml.StatusCode == HttpStatusCode.OK, $"Expected 200 for /, got {rHtml.StatusCode}.");
            using var brReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/app.js");
            brReq.Headers.Add("Accept-Encoding", "br, gzip");
            using var rJs = await http.SendAsync(brReq);
            Assert(rJs.StatusCode == HttpStatusCode.OK, $"Expected 200 for /app.js, got {rJs.StatusCode}.");
            Assert(rJs.Content.Headers.ContentEncoding.Contains("br"),
                $"Expected Content-Encoding: br on /app.js, got '{string.Join(",", rJs.Content.Headers.ContentEncoding)}'.");

            foreach (string modFile in WebServerService.JsModuleFiles)
            {
                using var modReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/js/{modFile}");
                modReq.Headers.Add("Accept-Encoding", "br, gzip");
                using var modRes = await http.SendAsync(modReq);
                Assert(modRes.StatusCode == HttpStatusCode.OK, $"Expected 200 for /js/{modFile}, got {modRes.StatusCode}.");
                Assert(modRes.Content.Headers.ContentEncoding.Contains("br"),
                    $"Expected Content-Encoding: br on /js/{modFile}, got '{string.Join(",", modRes.Content.Headers.ContentEncoding)}'.");
            }
            using var rMissingMod = await http.GetAsync($"{baseUrl}/js/nonexistent.js");
            Assert(rMissingMod.StatusCode == HttpStatusCode.NotFound,
                $"Expected 404 for unknown /js module, got {rMissingMod.StatusCode}.");
            using var rTraversalMod = await http.GetAsync($"{baseUrl}/js/..%2Fapp.js");
            Assert(rTraversalMod.StatusCode == HttpStatusCode.NotFound,
                $"Expected 404 for traversal /js request, got {rTraversalMod.StatusCode}.");

            using var rState = await http.GetAsync($"{baseUrl}/api/state");
            Assert(rState.StatusCode == HttpStatusCode.OK, $"Expected 200 for /api/state, got {rState.StatusCode}.");
            string stateJson = await rState.Content.ReadAsStringAsync();
            using var stateDoc = JsonDocument.Parse(stateJson);
            Assert(stateDoc.RootElement.ValueKind == JsonValueKind.Object && stateDoc.RootElement.TryGetProperty("state", out _),
                "Expected /api/state to return a valid JSON object with a 'state' property.");

            // 2. POST without same-origin header is rejected with HTTP 403 (CSRF protection)
            using var csrfContent = new StringContent("{}", Encoding.UTF8, "application/json");
            using var rCsrf = await http.PostAsync($"{baseUrl}/api/theme", csrfContent);
            Assert(rCsrf.StatusCode == HttpStatusCode.Forbidden, $"Expected 403 for missing Origin header on POST /api/theme, got {rCsrf.StatusCode}.");

            // 3. Same-origin POST /api/theme rejects malformed JSON with HTTP 400
            using var badJsonReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/theme")
            {
                Content = new StringContent("{not-json", Encoding.UTF8, "application/json")
            };
            badJsonReq.Headers.Add("Origin", baseUrl);
            using var rBadJson = await http.SendAsync(badJsonReq);
            Assert(rBadJson.StatusCode == HttpStatusCode.BadRequest, $"Expected 400 for malformed JSON on /api/theme, got {rBadJson.StatusCode}.");

            // 4. Same-origin POST /api/theme rejects invalid hex color with HTTP 400
            using var badHexReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/theme")
            {
                Content = new StringContent("""{"accentHex":"not-a-color"}""", Encoding.UTF8, "application/json")
            };
            badHexReq.Headers.Add("Origin", baseUrl);
            using var rBadHex = await http.SendAsync(badHexReq);
            Assert(rBadHex.StatusCode == HttpStatusCode.BadRequest, $"Expected 400 for invalid hex on /api/theme, got {rBadHex.StatusCode}.");

            await webServer.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task TestWebSocketIntegrationAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_ws_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        int port;
        using (var tcp = new TcpListener(IPAddress.Loopback, 0))
        {
            tcp.Start();
            port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        }

        var cfgSvc = new ConfigService();
        cfgSvc.Current.JournalFolderPath = tempDir;
        cfgSvc.Current.CaptureUnhandledEvents = false;
        cfgSvc.Current.WebAccessMode = "local";
        cfgSvc.Current.WebServerPort = port;
        cfgSvc.Current.EnableSpanshSystemData = false;
        cfgSvc.Current.EnableEdsmSync = false;
        cfgSvc.Current.EnableInaraSync = false;
        cfgSvc.Current.EnableEddnUpload = false;

        var bindings = new BindingsService(cfgSvc);
        var inputSim = new InputSimulatorService(bindings, cfgSvc);
        var hub = new GameEventHub();
        using var watcher = new EliteFileWatcherService(cfgSvc, inputSim, hub);
        var alerts = new AlertService(cfgSvc, watcher, hub);
        using var piper = new PiperTtsService();
        var speech = new AlertSpeechService(alerts, cfgSvc, piper);
        using var spansh = new SpanshSystemDataService(cfgSvc, watcher);
        using var commSync = new CommunitySyncService(cfgSvc, watcher, hub);
        using var galnet = new GalnetService();
        using var galaxy = new GalaxyStatusService();
        using var copilot = new AiCopilotService(cfgSvc, watcher, bindings, inputSim, spansh, commSync, galnet, galaxy, speech, hub);
        using var webServer = new WebServerService(cfgSvc, watcher, bindings, inputSim, alerts, spansh, copilot, galaxy, galnet);

        try
        {
            await webServer.StartAsync();
            string baseUrl = webServer.GetAccessUrls().FirstOrDefault()?.TrimEnd('/') ?? $"https://127.0.0.1:{port}";
            var wsUri = new UriBuilder(baseUrl)
            {
                Scheme = baseUrl.StartsWith("https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws",
                Path = "/ws"
            }.Uri;

            // 0. Verify WebSocket rejects cross-origin / missing-origin CSRF attempts with 403
            using (var badWs = new ClientWebSocket())
            {
                badWs.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
                badWs.Options.SetRequestHeader("Origin", "https://evil.example");
                using var badCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                bool rejected403 = false;
                try { await badWs.ConnectAsync(wsUri, badCts.Token); }
                catch (WebSocketException ex) when (ex.Message.Contains("403", StringComparison.Ordinal)) { rejected403 = true; }
                Assert(rejected403, "Expected WebSocket /ws to reject mismatched Origin with HTTP 403.");
            }

            using var ws = new ClientWebSocket();
            ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
            ws.Options.SetRequestHeader("Origin", baseUrl);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await ws.ConnectAsync(wsUri, cts.Token);
            Assert(ws.State == WebSocketState.Open, $"Expected WebSocket Open, got {ws.State}.");

            // 1. Verify initial state snapshot contract
            string initialJson = await ReceiveFullWebSocketTextAsync(ws, cts.Token);
            using var doc = JsonDocument.Parse(initialJson);
            string[] requiredKeys =
            [
                "state", "appVersion", "enabledIntegrations", "operationsView",
                "flightTranslations", "dashboardTranslations", "inputTranslations",
                "galnetArticles", "engineeringWishlist"
            ];
            foreach (string key in requiredKeys)
                Assert(doc.RootElement.TryGetProperty(key, out _), $"WebSocket initial snapshot missing required key '{key}'.");

            // 2. Trigger live state update and verify broadcast frame arrives
            File.WriteAllText(Path.Combine(tempDir, "Journal.2026-11-22T010000.01.log"),
                """{"timestamp":"2026-11-22T01:00:00Z","event":"Location","StarSystem":"Colonia","StarPos":[-9530.5,-910.28,19808.12],"Docked":false}""" + Environment.NewLine);
            watcher.RefreshStateForTest();

            string updateJson = await ReceiveFullWebSocketTextAsync(ws, cts.Token);
            Assert(updateJson.Contains("Colonia", StringComparison.Ordinal),
                "Expected WebSocket live broadcast to reflect updated StarSystem 'Colonia'.");

            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", cts.Token);
            await webServer.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task TestConcurrencyAndThreadSafetyAsync()
    {
        // 1. Concurrent GameEventHub publish + subscribe/unsubscribe stress test (8 parallel publishers)
        var hub = new GameEventHub();
        int receivedCount = 0;
        Action<GameJournalEvent> persistentHandler = _ => Interlocked.Increment(ref receivedCount);
        hub.JournalEventReceived += persistentHandler;

        using var sampleDoc = JsonDocument.Parse("""{"event":"FSDJump","StarSystem":"Sol"}""");
        var publishTasks = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (int i = 0; i < 40; i++)
            {
                Action<GameJournalEvent> tempHandler = _ => { };
                hub.JournalEventReceived += tempHandler;
                hub.Publish(new GameJournalEvent("FSDJump", DateTimeOffset.UtcNow, sampleDoc.RootElement.Clone(), IsHistorical: false));
                hub.JournalEventReceived -= tempHandler;
            }
        })).ToArray();

        await Task.WhenAll(publishTasks);
        hub.JournalEventReceived -= persistentHandler;
        Assert(receivedCount == 320, $"Expected 320 concurrent GameEventHub deliveries, got {receivedCount}.");

        // 2. Concurrent multi-client WebSocket broadcast stress test (5 simultaneous clients)
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_conc_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        int port;
        using (var tcp = new TcpListener(IPAddress.Loopback, 0))
        {
            tcp.Start();
            port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        }

        var cfgSvc = new ConfigService();
        cfgSvc.Current.JournalFolderPath = tempDir;
        cfgSvc.Current.CaptureUnhandledEvents = false;
        cfgSvc.Current.WebAccessMode = "local";
        cfgSvc.Current.WebServerPort = port;
        cfgSvc.Current.EnableSpanshSystemData = false;
        cfgSvc.Current.EnableEdsmSync = false;
        cfgSvc.Current.EnableInaraSync = false;
        cfgSvc.Current.EnableEddnUpload = false;

        var bindings = new BindingsService(cfgSvc);
        var inputSim = new InputSimulatorService(bindings, cfgSvc);
        using var watcher = new EliteFileWatcherService(cfgSvc, inputSim, hub);
        var alerts = new AlertService(cfgSvc, watcher, hub);
        using var piper = new PiperTtsService();
        var speech = new AlertSpeechService(alerts, cfgSvc, piper);
        using var spansh = new SpanshSystemDataService(cfgSvc, watcher);
        using var commSync = new CommunitySyncService(cfgSvc, watcher, hub);
        using var galnet = new GalnetService();
        using var galaxy = new GalaxyStatusService();
        using var copilot = new AiCopilotService(cfgSvc, watcher, bindings, inputSim, spansh, commSync, galnet, galaxy, speech, hub);
        using var webServer = new WebServerService(cfgSvc, watcher, bindings, inputSim, alerts, spansh, copilot, galaxy, galnet);

        try
        {
            await webServer.StartAsync();
            string baseUrl = webServer.GetAccessUrls().FirstOrDefault()?.TrimEnd('/') ?? $"https://127.0.0.1:{port}";
            var wsUri = new UriBuilder(baseUrl) { Scheme = "wss", Path = "/ws" }.Uri;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var sockets = new List<ClientWebSocket>();
            try
            {
                var connectTasks = Enumerable.Range(0, 5).Select(async _ =>
                {
                    var ws = new ClientWebSocket();
                    ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
                    ws.Options.SetRequestHeader("Origin", baseUrl);
                    await ws.ConnectAsync(wsUri, cts.Token);
                    string firstFrame = await ReceiveFullWebSocketTextAsync(ws, cts.Token);
                    Assert(firstFrame.Contains("\"state\"", StringComparison.Ordinal), "Missing initial snapshot frame.");
                    return ws;
                }).ToArray();

                sockets.AddRange(await Task.WhenAll(connectTasks));

                var closeMidStream = Task.Run(async () =>
                {
                    await sockets[0].CloseAsync(WebSocketCloseStatus.NormalClosure, "mid-stream", cts.Token);
                    await sockets[1].CloseAsync(WebSocketCloseStatus.NormalClosure, "mid-stream", cts.Token);
                });

                string journalFile = Path.Combine(tempDir, "Journal.2026-11-22T021000.01.log");
                for (int i = 0; i < 10; i++)
                {
                    File.AppendAllText(journalFile,
                        $$"""{"timestamp":"2026-11-22T02:10:{{i:00}}Z","event":"FSDJump","StarSystem":"Stress-{{i}}","StarPos":[{{i}},0,0],"JumpDist":10.5}""" + Environment.NewLine);
                    watcher.RefreshStateForTest();
                }

                await closeMidStream;

                foreach (var ws in sockets.Skip(2))
                {
                    string frame = await ReceiveFullWebSocketTextAsync(ws, cts.Token);
                    Assert(frame.Contains("Stress-", StringComparison.Ordinal), "Surviving WS client missed stress broadcast.");
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", cts.Token);
                }
            }
            finally
            {
                foreach (var ws in sockets)
                    ws.Dispose();
            }

            await webServer.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task TestWebLanSecurityAndAuthAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_lan_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        int port;
        using (var tcp = new TcpListener(IPAddress.Loopback, 0))
        {
            tcp.Start();
            port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        }

        var cfgSvc = new ConfigService();
        cfgSvc.Current.JournalFolderPath = tempDir;
        cfgSvc.Current.CaptureUnhandledEvents = false;
        cfgSvc.Current.WebAccessMode = "code";
        cfgSvc.Current.WebServerPort = port;
        cfgSvc.Current.EnableSpanshSystemData = false;
        cfgSvc.Current.EnableEdsmSync = false;
        cfgSvc.Current.EnableInaraSync = false;
        cfgSvc.Current.EnableEddnUpload = false;

        var bindings = new BindingsService(cfgSvc);
        var inputSim = new InputSimulatorService(bindings, cfgSvc);
        var hub = new GameEventHub();
        using var watcher = new EliteFileWatcherService(cfgSvc, inputSim, hub);
        var alerts = new AlertService(cfgSvc, watcher, hub);
        using var piper = new PiperTtsService();
        var speech = new AlertSpeechService(alerts, cfgSvc, piper);
        using var spansh = new SpanshSystemDataService(cfgSvc, watcher);
        using var commSync = new CommunitySyncService(cfgSvc, watcher, hub);
        using var galnet = new GalnetService();
        using var galaxy = new GalaxyStatusService();
        using var copilot = new AiCopilotService(cfgSvc, watcher, bindings, inputSim, spansh, commSync, galnet, galaxy, speech, hub);
        using var webServer = new WebServerService(cfgSvc, watcher, bindings, inputSim, alerts, spansh, copilot, galaxy, galnet);

        try
        {
            await webServer.StartAsync();
            string? sessionCode = webServer.SessionCode;
            Assert(!string.IsNullOrWhiteSpace(sessionCode), "Expected LAN mode to generate a non-empty SessionCode.");
            string baseUrl = $"https://127.0.0.1:{port}";

            var cookieContainer = new CookieContainer();
            using var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
                AllowAutoRedirect = false,
                CookieContainer = cookieContainer
            };
            using var client = new HttpClient(handler);

            // 1. Unauthenticated GET / redirects (302) to /login and carries hardened security headers
            var unauthRoot = await client.GetAsync($"{baseUrl}/");
            Assert(unauthRoot.StatusCode == HttpStatusCode.Redirect &&
                   unauthRoot.Headers.Location?.ToString() == "/login",
                $"Expected 302 redirect to /login, got {(int)unauthRoot.StatusCode}.");
            Assert(unauthRoot.Headers.TryGetValues("Content-Security-Policy", out var cspValues), "Missing Content-Security-Policy header.");
            string cspHeader = string.Join(" ", cspValues ?? []);
            Assert(cspHeader.Contains("script-src 'self';", StringComparison.Ordinal) &&
                   !cspHeader.Contains("script-src 'self' 'unsafe-inline'", StringComparison.Ordinal) &&
                   cspHeader.Contains("style-src 'self' 'unsafe-inline'", StringComparison.Ordinal),
                $"Expected strict CSP without script 'unsafe-inline', got: {cspHeader}");
            Assert(unauthRoot.Headers.TryGetValues("X-Content-Type-Options", out var xcto) && xcto.Contains("nosniff"),
                "Missing X-Content-Type-Options: nosniff.");
            Assert(unauthRoot.Headers.CacheControl?.NoStore == true, "Missing Cache-Control: no-store.");

            // 2. Unauthenticated API call returns 401
            var unauthApi = await client.GetAsync($"{baseUrl}/api/logbook");
            Assert(unauthApi.StatusCode == HttpStatusCode.Unauthorized,
                $"Expected 401 on unauthenticated API call, got {(int)unauthApi.StatusCode}.");

            // 3. Valid login sets HttpOnly + Secure + SameSite=Strict cookie and unlocks GET /
            var loginReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/login")
            {
                Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("code", sessionCode!)])
            };
            loginReq.Headers.Add("Origin", baseUrl);
            var loginRes = await client.SendAsync(loginReq);
            Assert(loginRes.StatusCode == HttpStatusCode.Redirect &&
                   loginRes.Headers.Location?.ToString() == "/",
                $"Expected 302 redirect to / on valid login, got {(int)loginRes.StatusCode}.");
            Assert(loginRes.Headers.TryGetValues("Set-Cookie", out var setCookies) &&
                   setCookies.Any(c => c.Contains("hudnopy-session=", StringComparison.Ordinal) &&
                                       c.Contains("httponly", StringComparison.OrdinalIgnoreCase) &&
                                       c.Contains("secure", StringComparison.OrdinalIgnoreCase) &&
                                       c.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase)),
                "Expected hudnopy-session cookie with HttpOnly, Secure, and SameSite=Strict.");

            var authRoot = await client.GetAsync($"{baseUrl}/");
            Assert(authRoot.StatusCode == HttpStatusCode.OK, $"Expected 200 on authenticated GET /, got {(int)authRoot.StatusCode}.");
            var authJsMod = await client.GetAsync($"{baseUrl}/js/state.js");
            Assert(authJsMod.StatusCode == HttpStatusCode.OK, $"Expected 200 on authenticated GET /js/state.js, got {(int)authJsMod.StatusCode}.");

            // 4. Repeated invalid login attempts trigger 429 Too Many Requests brute-force lockout
            HttpStatusCode lastBadStatus = HttpStatusCode.OK;
            for (int attempt = 0; attempt < 8; attempt++)
            {
                var badReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/login")
                {
                    Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("code", "WRONG-CODE")])
                };
                badReq.Headers.Add("Origin", baseUrl);
                var badRes = await client.SendAsync(badReq);
                lastBadStatus = badRes.StatusCode;
                if (lastBadStatus == HttpStatusCode.TooManyRequests)
                    break;
            }
            Assert(lastBadStatus == HttpStatusCode.TooManyRequests,
                $"Expected 429 Too Many Requests after repeated bad logins, got {(int)lastBadStatus}.");

            await webServer.StopAsync();
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void TestCrashSanitizationAndWpfLayoutSmoke()
    {
        // 1. Verify crash report sanitization and Support ZIP bundling
        var fakeEx = new InvalidOperationException(@"Failed at C:\Users\alons\secret.txt with api_key=SUPERSECRET123 and Bearer tok_xyz999");
        var cfg = new AppConfig();
        string report = AppDiagnosticsLogger.BuildSanitizedCrashReport(fakeEx, "Test.Source", cfg);
        Assert(!report.Contains("alons", StringComparison.OrdinalIgnoreCase), $"Username leaked in crash report: {report}");
        Assert(!report.Contains("SUPERSECRET123", StringComparison.Ordinal), "API key leaked in crash report.");
        Assert(!report.Contains("tok_xyz999", StringComparison.Ordinal), "Bearer token leaked in crash report.");
        Assert(report.Contains("[USER]", StringComparison.Ordinal) && report.Contains("[REMOVED]", StringComparison.Ordinal), "Redaction markers missing.");

        string issueUrl = AppDiagnosticsLogger.BuildGitHubIssueUrl(fakeEx, "Test.Source", cfg);
        Assert(issueUrl.StartsWith("https://github.com/AlonsoLP/HUDnopy/issues/new?", StringComparison.Ordinal), "Invalid GitHub Issue URL.");
        Assert(!issueUrl.Contains("SUPERSECRET123", StringComparison.Ordinal), "Secret leaked in GitHub Issue URL.");

        string tempZip = Path.Combine(Path.GetTempPath(), $"hudnopy_crash_test_{Guid.NewGuid():N}.zip");
        try
        {
            AppDiagnosticsLogger.ExportSupportBundle(cfg, tempZip, crashReportText: report);
            Assert(File.Exists(tempZip), "Support ZIP was not created.");
            using var zip = ZipFile.OpenRead(tempZip);
            var crashEntry = zip.GetEntry("crash-report.txt");
            var cfgEntry = zip.GetEntry("config.sanitized.json");
            Assert(crashEntry is not null && cfgEntry is not null, "crash-report.txt or config.sanitized.json missing from Support ZIP.");
            using var sr = new StreamReader(crashEntry!.Open());
            string zipCrashText = sr.ReadToEnd();
            Assert(!zipCrashText.Contains("SUPERSECRET123", StringComparison.Ordinal) && !zipCrashText.Contains("alons", StringComparison.OrdinalIgnoreCase),
                "Personal data leaked inside crash-report.txt in Support ZIP.");
            using var cfgSr = new StreamReader(cfgEntry!.Open());
            string zipCfgText = cfgSr.ReadToEnd();
            Assert(zipCfgText.Contains("\"AiSttEngine\"", StringComparison.Ordinal) &&
                   zipCfgText.Contains("\"UseCustomDeckLayout\"", StringComparison.Ordinal) &&
                   zipCfgText.Contains("\"OverlayClickThrough\"", StringComparison.Ordinal),
                "Expected v0.5.0 technical diagnostic fields in config.sanitized.json.");

            // Verify recent diagnostic issues snapshot, storm deduplication with Exception & reportable exception helper
            AppDiagnosticsLogger.ClearRecentIssues();
            var stormEx = new InvalidOperationException("Repeated transient fault");
            AppDiagnosticsLogger.Error("TestDiagnostics", "Synthetic storm fault", stormEx);
            AppDiagnosticsLogger.Error("TestDiagnostics", "Synthetic storm fault", stormEx);
            AppDiagnosticsLogger.Error("TestDiagnostics", "Synthetic storm fault", stormEx);
            var recentIssues = AppDiagnosticsLogger.GetRecentIssuesSnapshot();
            Assert(recentIssues.Count == 1 && recentIssues[0].Category == "TestDiagnostics" && recentIssues[0].Occurrences == 3,
                $"Expected storm deduplication to collapse 3 identical Exception logs into 1 entry with Occurrences=3 (got Count={recentIssues.Count}, Occurrences={recentIssues.FirstOrDefault()?.Occurrences}).");
            var (reportEx, reportSrc) = AppDiagnosticsLogger.GetLastReportableException();
            Assert(reportEx is not null && !string.IsNullOrWhiteSpace(reportSrc),
                "Expected AppDiagnosticsLogger.GetLastReportableException() to return a valid reportable exception.");
            Assert(!HUDnopy.App.IsCorruptedStateException(stormEx) && HUDnopy.App.IsCorruptedStateException(new OutOfMemoryException()),
                "Expected App.IsCorruptedStateException to distinguish recoverable exceptions from corrupted process state.");
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
        }

        // 2. Real WPF STA layout smoke-test: instantiate MainWindow in an isolated sandbox directory and run Measure/Arrange
        string smokeTempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_wpf_smoke_{Guid.NewGuid():N}");
        Directory.CreateDirectory(smokeTempDir);
        Exception? wpfError = null;
        var staThread = new Thread(() =>
        {
            try
            {
                if (System.Windows.Application.Current is null)
                {
                    var app = new HUDnopy.App();
                    app.InitializeComponent();
                }
                var cfgSvc = new ConfigService(Path.Combine(smokeTempDir, "config.json"));
                cfgSvc.Current.JournalFolderPath = smokeTempDir;
                cfgSvc.Current.BindingsFolderPath = smokeTempDir;
                cfgSvc.Current.CaptureUnhandledEvents = false;
                cfgSvc.Current.EnableFrontierCapi = false;
                cfgSvc.Current.EnableSpanshSystemData = false;
                cfgSvc.Current.EnableEdsmSync = false;
                cfgSvc.Current.EnableInaraSync = false;
                cfgSvc.Current.EnableEliteBgsWatchlist = false;
                cfgSvc.Current.EnableEdastroDssa = false;
                cfgSvc.Current.EnableDiscord = false;
                using var services = new ApplicationServices(cfgSvc);
                var win = new HUDnopy.MainWindow(services);
                Assert(!win.IsSettingsViewLoaded, "SettingsView must remain lazy-loaded on MainWindow startup.");
                foreach (int viewIdx in new[] { 0, 2, 4, 5 })
                {
                    if (viewIdx != 0)
                        win.SelectViewForSmokeTest(viewIdx);
                    win.Measure(new System.Windows.Size(1280, 720));
                    win.Arrange(new System.Windows.Rect(0, 0, 1280, 720));
                    win.UpdateLayout();
                }
                win.OpenSettingsViewForSmokeTest();
                Assert(win.IsSettingsViewLoaded, "SettingsView must load on demand when Settings is opened.");
                win.Measure(new System.Windows.Size(1280, 720));
                win.Arrange(new System.Windows.Rect(0, 0, 1280, 720));
                win.UpdateLayout();
                win.Close();
                services.Dispose();
            }
            catch (Exception ex)
            {
                wpfError = ex;
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        try
        {
            Assert(staThread.Join(TimeSpan.FromSeconds(15)), "WPF STA smoke-test timed out.");
        }
        finally
        {
            try { Directory.Delete(smokeTempDir, recursive: true); } catch { }
        }
        if (wpfError is not null)
            throw new InvalidOperationException($"WPF MainWindow layout smoke-test failed: {wpfError.GetType().Name}: {wpfError.Message}\n{wpfError.StackTrace}", wpfError);
    }

    private static async Task TestSecurityAndSafetyHardeningAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_sec38_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string cfgPath = Path.Combine(tempDir, "config.json");
        try
        {
            // 1. ConfigService DPAPI encryption at rest + transparent reload + corrupt secret recovery
            var cfg = new ConfigService(cfgPath);
            cfg.Current.JournalFolderPath = tempDir;
            cfg.Current.CaptureUnhandledEvents = false;
            const string edsmSecret = "edsm-super-secret-key-1234";
            const string geminiSecret = "AIzaSyTestSecretKeyForUnitTest0001";
            const string discordSecret = "https://discord.com/api/webhooks/123456/abcdefg";

            cfg.Current.EdsmApiKey = edsmSecret;
            cfg.Current.AiGeminiApiKey = geminiSecret;
            cfg.Current.DiscordWebhookUrl = discordSecret;
            cfg.Save();

            string diskJson = File.ReadAllText(cfgPath);
            Assert(diskJson.Contains("dpapi:", StringComparison.Ordinal),
                "ConfigService.Save() must encrypt API secrets with DPAPI ('dpapi:' prefix) on disk.");
            Assert(!diskJson.Contains(edsmSecret, StringComparison.Ordinal) &&
                   !diskJson.Contains(geminiSecret, StringComparison.Ordinal) &&
                   !diskJson.Contains(discordSecret, StringComparison.Ordinal),
                "Plaintext API keys/webhook leaked into config.json on disk.");
            Assert(cfg.Current.EdsmApiKey == edsmSecret && cfg.Current.AiGeminiApiKey == geminiSecret && cfg.Current.DiscordWebhookUrl == discordSecret,
                "In-memory plaintext secrets must remain intact after DPAPI disk save.");

            var reloaded = new ConfigService(cfgPath);
            Assert(reloaded.Current.EdsmApiKey == edsmSecret &&
                   reloaded.Current.AiGeminiApiKey == geminiSecret &&
                   reloaded.Current.DiscordWebhookUrl == discordSecret,
                "ConfigService.Load() failed DPAPI secret round-trip.");

            // Corrupt a dpapi: secret cleanly (valid JSON, invalid ciphertext) and verify graceful recovery
            string corruptedJson = diskJson.Replace("\"dpapi:", "\"dpapi:NOT_VALID_BASE64!", StringComparison.Ordinal);
            File.WriteAllText(cfgPath, corruptedJson);
            var recovered = new ConfigService(cfgPath);
            Assert(string.IsNullOrEmpty(recovered.Current.EdsmApiKey) &&
                   string.IsNullOrEmpty(recovered.Current.AiGeminiApiKey) &&
                   string.IsNullOrEmpty(recovered.Current.DiscordWebhookUrl),
                "Corrupt dpapi: secret should safely clear unreadable secrets on Load().");

            // 2. InputSimulatorService macro mutual recursion guard + null/blank actionId guard
            cfg.Current.CustomMacros = new List<DeckMacroDefinition>
            {
                new() { Id = "Loop", Name = "Recursive Loop", Steps = "Seq:Macro:Loop" }
            };
            var bindings = new BindingsService(cfg);
            var inputSim = new InputSimulatorService(bindings, cfg)
            {
                IsGameDetected = static () => true
            };

            var (nullOk, _) = await inputSim.ExecuteActionAsync(null);
            Assert(!nullOk, "ExecuteActionAsync(null) must cleanly return false without throwing.");
            var (loopOk, _) = await inputSim.ExecuteActionAsync("Macro:Loop");
            Assert(!loopOk, "Self-recursive macro must return false when all steps are blocked by recursion guard.");
            var (missingStepOk, _) = await inputSim.ExecuteActionAsync("Seq:NonExistentAction1,NonExistentAction2");
            Assert(!missingStepOk, "Inline sequence with invalid actions must return false.");

            // 3. WebAccessControl per-IP lockout isolation + RegenerateCode() reset
            var access = new WebAccessControl();
            bool blocked = false;
            for (int i = 0; i < 5; i++)
            {
                bool loginOk = access.TryLogin("00000000", "192.168.1.50", out _, out blocked);
                Assert(!loginOk, "Wrong code must not succeed.");
            }
            Assert(blocked, "5 failed logins from 192.168.1.50 must lock out that IP.");

            bool otherIpOk = access.TryLogin(access.Code, "127.0.0.1", out string? otherToken, out bool otherBlocked);
            Assert(otherIpOk && !otherBlocked && !string.IsNullOrEmpty(otherToken),
                "Per-IP lockout on 192.168.1.50 must NOT block 127.0.0.1.");

            string newCode = access.RegenerateCode();
            bool unblockedOk = access.TryLogin(newCode, "192.168.1.50", out string? newToken, out bool stillBlocked);
            Assert(unblockedOk && !stillBlocked && !string.IsNullOrEmpty(newToken),
                "RegenerateCode() must clear prior IP lockouts and accept the regenerated code.");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task TestBlockFControlsInputSecurityConfigAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy-blockf-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            // 1. QrCodeGenerator: ISO/IEC 18004 Copy 1 & Copy 2 format bits (0x77C4)
            bool[,]? qr = QrCodeGenerator.BuildMatrix("https://192.168.1.10:5050/");
            Assert(qr is not null, "QrCodeGenerator.BuildMatrix must produce a valid matrix.");
            const int expectedFormat = 0x77C4;
            int qrSize = qr!.GetLength(0);
            for (int i = 0; i <= 5; i++)
                Assert(qr[i, 8] == (((expectedFormat >> i) & 1) != 0), $"QR Copy 1 format bit {i} must be at [i, 8].");
            Assert(qr[7, 8] == (((expectedFormat >> 6) & 1) != 0) &&
                   qr[8, 8] == (((expectedFormat >> 7) & 1) != 0) &&
                   qr[8, 7] == (((expectedFormat >> 8) & 1) != 0),
                "QR Copy 1 format bits 6..8 must follow ISO/IEC 18004 coordinates.");
            for (int i = 9; i < 15; i++)
                Assert(qr[8, 14 - i] == (((expectedFormat >> i) & 1) != 0), $"QR Copy 1 format bit {i} must be at [8, 14 - i].");
            Assert(qr[8, qrSize - 1] == ((expectedFormat & 1) != 0) &&
                   qr[qrSize - 1, 8] == (((expectedFormat >> 14) & 1) != 0),
                "QR Copy 2 format bits must remain valid.");

            // 2. BindingsService: Odyssey StartPreset.4.start slot isolation, DTD prohibition, path traversal & null macros
            string bindsDir = Path.Combine(tempDir, "Bindings");
            Directory.CreateDirectory(bindsDir);
            string outsideBinds = Path.Combine(tempDir, "evil.binds");
            File.WriteAllText(outsideBinds, "<Root PresetName=\"Evil\"><LandingGearToggle><Primary Device=\"Keyboard\" Key=\"Key_Z\" /></LandingGearToggle></Root>");

            File.WriteAllText(Path.Combine(bindsDir, "MyHotas.4.0.binds"), """
                <Root PresetName="MyHotas">
                  <LandingGearToggle><Primary Device="ThrustMaster" Key="Joy_7" /></LandingGearToggle>
                  <GalaxyMapOpen><Primary Device="Keyboard" Key="Key_M" /></GalaxyMapOpen>
                  <ExplorationFSSEnter><Primary Device="Keyboard" Key="Key_Apostrophe" /></ExplorationFSSEnter>
                  <HumanoidSprintButton><Primary Device="Keyboard" Key="Key_J" /></HumanoidSprintButton>
                </Root>
                """);
            File.WriteAllText(Path.Combine(bindsDir, "KeyboardMouse.4.0.binds"), """
                <Root PresetName="KeyboardMouse">
                  <LandingGearToggle><Primary Device="Keyboard" Key="Key_L" /></LandingGearToggle>
                  <GalaxyMapOpen><Primary Device="Keyboard" Key="Key_N" /></GalaxyMapOpen>
                  <ExplorationFSSEnter><Primary Device="Keyboard" Key="Key_P" /></ExplorationFSSEnter>
                  <HumanoidSprintButton><Primary Device="Keyboard" Key="Key_LeftShift" /></HumanoidSprintButton>
                </Root>
                """);
            File.WriteAllText(Path.Combine(bindsDir, "DtdInjected.binds"), """
                <?xml version="1.0" encoding="utf-8"?>
                <!DOCTYPE Root [ <!ENTITY boom "crash"> ]>
                <Root PresetName="DtdInjected"><LandingGearToggle><Primary Device="Keyboard" Key="Key_K" /></LandingGearToggle></Root>
                """);
            File.WriteAllText(Path.Combine(bindsDir, "StartPreset.4.start"), "KeyboardMouse\nMyHotas\nMyHotas\nKeyboardMouse\n");

            string cfgPath = Path.Combine(tempDir, "config.json");
            File.WriteAllText(cfgPath, """{"HeaderModules": null}""");
            var cfgService = new ConfigService(cfgPath);
            cfgService.Current.BindingsFolderPath = bindsDir;
            cfgService.Current.SelectedBindsFile = @"\..\..\evil.binds";
            cfgService.Current.CustomMacros = new List<DeckMacroDefinition> { null! };

            var bindingsSvc = new BindingsService(cfgService);
            var gearBind = bindingsSvc.Bindings.First(b => b.ActionId == "LandingGearToggle");
            var galMapBind = bindingsSvc.Bindings.First(b => b.ActionId == "GalaxyMapOpen");
            var fssBind = bindingsSvc.Bindings.First(b => b.ActionId == "ExplorationFSSEnter");
            var sprintBind = bindingsSvc.Bindings.First(b => b.ActionId == "HumanoidSprintButton");
            Assert(string.Equals(gearBind.PrimaryDevice, "ThrustMaster", StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(gearBind.PrimaryKey, "Joy_7", StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(galMapBind.PrimaryKey, "Key_M", StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(fssBind.PrimaryKey, "Key_Apostrophe", StringComparison.OrdinalIgnoreCase),
                "Odyssey General/OnFoot presets must not overwrite Ship LandingGearToggle/Mode Switch bindings from Ship preset.");
            Assert(string.Equals(sprintBind.PrimaryKey, "Key_LeftShift", StringComparison.OrdinalIgnoreCase),
                "Odyssey OnFoot preset must supply HumanoidSprintButton.");

            cfgService.Current.SelectedBindsFile = "DtdInjected.binds";
            bindingsSvc.ReloadBindings();
            Assert(bindingsSvc.UsingDefaultBindings,
                "BindingsService must reject XML files containing DOCTYPE/DTD declarations.");
            cfgService.Current.SelectedBindsFile = "";
            bindingsSvc.ReloadBindings();

            // 3. InputSimulatorService: Primary -> Secondary fallback & 0-step macro rejection
            var gearCombo = new GameBinding
            {
                ActionId = "TestFallback",
                PrimaryDevice = "Keyboard",
                PrimaryKey = "ISO_UNMAPPED_KEY",
                SecondaryDevice = "Keyboard",
                SecondaryKey = "Key_L"
            };
            bool primaryOk = InputSimulatorService.TryResolveKeyboardCombo(
                gearCombo.PrimaryDevice, gearCombo.PrimaryKey, gearCombo.PrimaryModifiers, out _, out _, out string? failTok);
            bool secondaryOk = InputSimulatorService.TryResolveKeyboardCombo(
                gearCombo.SecondaryDevice, gearCombo.SecondaryKey, gearCombo.SecondaryModifiers, out _, out _, out _);
            Assert(!primaryOk && failTok == "ISO_UNMAPPED_KEY" && secondaryOk,
                "InputSimulatorService must allow clean fallback from unsimulatable Primary Keyboard bind to Secondary.");

            var sim = new InputSimulatorService(bindingsSvc, cfgService) { IsGameDetected = static () => true };
            var (seqOk, _) = await sim.ExecuteActionAsync("Seq:DELAY:20,Macro:CombatPosture,DELAY:20");
            Assert(!seqOk, "ExecuteActionAsync must return failure when zero executable steps run.");

            // 4. DeckLayoutService: EnsureEditableTabs null cleanup & TryImportTabsJson bounds/validation
            cfgService.Current.DeckTabs = new List<DeckTabDefinition>
            {
                null!,
                new DeckTabDefinition { Id = "t1", Name = "Custom", Buttons = null! }
            };
            var sanitizedTabs = DeckLayoutService.EnsureEditableTabs(cfgService.Current, bindingsSvc);
            Assert(sanitizedTabs.Count == 1 && sanitizedTabs[0].Buttons is not null,
                "EnsureEditableTabs must remove null tabs and initialize null Buttons collections.");

            string importJson = JsonSerializer.Serialize(new[]
            {
                new DeckTabDefinition
                {
                    Id = "t1",
                    Name = new string('A', 120),
                    AutoContext = "invalid_context",
                    Buttons = new List<CustomDeckButtonItem>
                    {
                        new() { Id = "b0", ActionId = "  ", Label = "Empty" },
                        new() { Id = "b1", ActionId = "LandingGearToggle", Label = "Gear", AccentHex = "not-a-color", SizeScale = 10.0 }
                    }
                }
            });
            Assert(DeckLayoutService.TryImportTabsJson(importJson, out var importedTabs, out _) &&
                   importedTabs.Count == 1 &&
                   importedTabs[0].Name.Length == 64 &&
                   importedTabs[0].AutoContext == "" &&
                   importedTabs[0].Buttons.Count == 1 &&
                   importedTabs[0].Buttons[0].AccentHex == "" &&
                   importedTabs[0].Buttons[0].SizeScale == DeckLayoutService.SizeScalePresets[^1],
                "DeckLayoutService.TryImportTabsJson must enforce string bounds, AutoContext, AccentHex, and non-empty ActionId.");

            // 5. WebAccessControl: locked-out IP eviction immunity & IPv4-mapped IPv6 normalization
            var access = new WebAccessControl();
            for (int ipIdx = 0; ipIdx < 256; ipIdx++)
            {
                for (int attempt = 0; attempt < 5; attempt++)
                    access.TryLogin("00000000", $"10.0.{ipIdx / 250}.{ipIdx % 250}", out _, out _);
            }
            bool overflowAllowed = access.TryLogin(access.Code, "10.0.2.1", out _, out bool overflowBlocked);
            Assert(!overflowAllowed && overflowBlocked,
                "WebAccessControl must fail closed when all MaxTrackedIps entries are actively locked out.");

            Assert(!access.TryLogin("00000000", "10.0.0.0", out _, out bool mappedLock) && mappedLock &&
                   !access.TryLogin(access.Code, "::ffff:10.0.0.0", out _, out bool ipv6MappedLock) && ipv6MappedLock,
                "WebAccessControl must map ::ffff:IPv4 onto the same lockout bucket without evicting locked-out IPs.");
            Assert(!access.TryLogin(null!, "::ffff:192.168.1.99", out _, out _),
                "WebAccessControl.TryLogin must handle null code safely.");
            Assert(WebServerService.IsLoopbackIp("::ffff:127.0.0.1"),
                "WebServerService.IsLoopbackIp must treat ::ffff:127.0.0.1 as loopback.");

            // 6. AppDiagnosticsLogger.RedactSecrets: versioned webhooks, Basic auth, URL userinfo, session cookies & DPAPI
            string noisy = "err https://discord.com/api/v10/webhooks/123456789012345678/super_secret_webhook_token_12345 " +
                           "https://pilot:topsecret@relay.example/api Authorization: Basic QWxhZGRpbjpvcGVuIHNlc2FtZQ== " +
                           "Cookie: hudnopy-session=abcdef1234567890 session_code=87654321 code_verifier=pkce123 " +
                           "dpapi:AQAAANCMnd8BFdERjHoAwE/Cl+sBAAAA";
            string redacted = AppDiagnosticsLogger.RedactSecrets(noisy);
            Assert(!redacted.Contains("super_secret_webhook_token_12345", StringComparison.Ordinal) &&
                   !redacted.Contains("pilot:topsecret", StringComparison.Ordinal) &&
                   !redacted.Contains("QWxhZGRpbjpvcGVuIHNlc2FtZQ==", StringComparison.Ordinal) &&
                   !redacted.Contains("abcdef1234567890", StringComparison.Ordinal) &&
                   !redacted.Contains("87654321", StringComparison.Ordinal) &&
                   !redacted.Contains("pkce123", StringComparison.Ordinal) &&
                   !redacted.Contains("AQAAANCMnd8BFdERjHoAwE", StringComparison.Ordinal),
                $"RedactSecrets missed one or more secret tokens: {redacted}");

            // 7. ConfigService & AlertService.Dispose: valid HeaderModules fallback, port 1024/65535 & handler cleanup
            Assert(!cfgService.Current.HeaderModules.Contains("heat", StringComparer.OrdinalIgnoreCase) &&
                   cfgService.Current.HeaderModules.Contains("system", StringComparer.Ordinal) &&
                   cfgService.Current.HeaderModules.Contains("credits", StringComparer.Ordinal),
                "ConfigService must not inject invalid 'heat' into null HeaderModules fallback.");
            cfgService.SetHeaderModules(cfgService.Current.HeaderModules);
            cfgService.SetWebSettings(1024, "local", "");
            cfgService.SetWebSettings(65535, "local", "");
            Assert(cfgService.Current.WebServerPort == 65535,
                "SetWebSettings must permit ports 1024 and 65535 matching AppConfig normalization.");

            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfgService, sim, hub);
            int alertsChangedCount = 0;
            using (var alertSvc = new AlertService(cfgService, watcher, hub))
            {
                alertSvc.AlertsChanged += () => alertsChangedCount++;
                cfgService.Save();
            }
            int beforeDisposeSaves = alertsChangedCount;
            cfgService.Save();
            Assert(beforeDisposeSaves == 1 && alertsChangedCount == 1,
                "AlertService.Dispose must unsubscribe from ConfigChanged, StateUpdated, and JournalEventReceived.");

            // 8. SurfaceHsiCompassControl: NaN/Infinity angles must not throw ArgumentException in WPF geometry
            Exception? staEx = null;
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var staThread = new Thread(() =>
            {
                try
                {
                    var hsi = new HUDnopy.UI.Controls.SurfaceHsiCompassControl();
                    hsi.Update(double.NaN, double.PositiveInfinity, "1.2 km");
                    hsi.Update(180.0, double.NegativeInfinity, "0.5 km");
                    tcs.TrySetResult(true);
                }
                catch (Exception ex)
                {
                    staEx = ex;
                    tcs.TrySetResult(false);
                }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.IsBackground = true;
            staThread.Start();
            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert(staEx is null, $"SurfaceHsiCompassControl.Update threw on non-finite angles: {staEx}");
        }
        finally
        {
            WebHttpsCertificate.DisposeCachedCertificate();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task TestBlockGWebServerAndPwaHardeningAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_blockg_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            // 1. WebAccessControl.RevokeTokensForIp: IPv4 / ::ffff: IPv6 isolation & non-matching preservation
            var acl = new WebAccessControl();
            string code = acl.RegenerateCode();
            Assert(acl.TryLogin(code, "192.168.1.42", out string? tokClientA, out bool blockedA) && !blockedA && !string.IsNullOrEmpty(tokClientA),
                "Expected valid session token for client A.");
            Assert(acl.TryLogin(code, "192.168.1.99", out string? tokClientB, out bool blockedB) && !blockedB && !string.IsNullOrEmpty(tokClientB),
                "Expected valid session token for client B.");

            int revoked = acl.RevokeTokensForIp("::ffff:192.168.1.42");
            Assert(revoked == 1, $"Expected 1 revoked token for ::ffff:192.168.1.42, got {revoked}.");
            Assert(acl.GetExpiry(tokClientA) is null, "Revoked client A token should no longer validate.");
            Assert(acl.GetExpiry(tokClientB) is not null, "Unrelated client B token must remain valid.");

            // 2. Live WebServerService: headers, q=0 Accept-Encoding, non-object JSON 400, oversized /login 413 & lifecycle idempotency
            int port;
            using (var tcp = new TcpListener(IPAddress.Loopback, 0))
            {
                tcp.Start();
                port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            }

            var cfgSvc = new ConfigService(Path.Combine(tempDir, "config.json"));
            cfgSvc.Current.JournalFolderPath = tempDir;
            cfgSvc.Current.CaptureUnhandledEvents = false;
            cfgSvc.Current.WebAccessMode = "code";
            cfgSvc.Current.WebServerPort = port;
            cfgSvc.Current.EnableSpanshSystemData = false;
            cfgSvc.Current.EnableEdsmSync = false;
            cfgSvc.Current.EnableInaraSync = false;
            cfgSvc.Current.EnableEddnUpload = false;

            var bindings = new BindingsService(cfgSvc);
            var inputSim = new InputSimulatorService(bindings, cfgSvc);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfgSvc, inputSim, hub);
            var alerts = new AlertService(cfgSvc, watcher, hub);
            using var piper = new PiperTtsService();
            var speech = new AlertSpeechService(alerts, cfgSvc, piper);
            using var spansh = new SpanshSystemDataService(cfgSvc, watcher);
            using var commSync = new CommunitySyncService(cfgSvc, watcher, hub);
            using var galnet = new GalnetService();
            using var galaxy = new GalaxyStatusService();
            using var copilot = new AiCopilotService(cfgSvc, watcher, bindings, inputSim, spansh, commSync, galnet, galaxy, speech, hub);
            using var webServer = new WebServerService(cfgSvc, watcher, bindings, inputSim, alerts, spansh, copilot, galaxy, galnet);

            await webServer.StartAsync();
            string? sessionCode = webServer.SessionCode;
            Assert(!string.IsNullOrWhiteSpace(sessionCode), "Expected active SessionCode after StartAsync.");
            string baseUrl = $"https://127.0.0.1:{port}";

            var cookieContainer = new CookieContainer();
            using var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
                AllowAutoRedirect = false,
                CookieContainer = cookieContainer
            };
            using var client = new HttpClient(handler);

            // Authenticate first
            var loginReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/login")
            {
                Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("code", sessionCode!)])
            };
            loginReq.Headers.Add("Origin", baseUrl);
            var loginRes = await client.SendAsync(loginReq);
            Assert(loginRes.StatusCode == HttpStatusCode.Redirect,
                $"Expected 302 on valid login, got {(int)loginRes.StatusCode}.");

            // Check Referrer-Policy: no-referrer & X-Frame-Options: DENY + Accept-Encoding q=0 rejection (uncompressed)
            var stateReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/state");
            stateReq.Headers.TryAddWithoutValidation("Accept-Encoding", "br;q=0, gzip;q=0");
            var stateRes = await client.SendAsync(stateReq);
            Assert(stateRes.StatusCode == HttpStatusCode.OK,
                $"Expected 200 on authenticated /api/state, got {(int)stateRes.StatusCode}.");
            Assert(stateRes.Headers.TryGetValues("Referrer-Policy", out var refPol) && refPol.Contains("no-referrer"),
                "Expected Referrer-Policy: no-referrer.");
            Assert(stateRes.Headers.TryGetValues("X-Frame-Options", out var xfo) && xfo.Contains("DENY"),
                "Expected X-Frame-Options: DENY.");
            Assert(stateRes.Content.Headers.ContentEncoding.Count == 0,
                $"Expected uncompressed response when br;q=0, gzip;q=0 sent, got [{string.Join(",", stateRes.Content.Headers.ContentEncoding)}].");

            // Non-object JSON payloads ([], "str") on object-required mutating endpoints must return 400 and keep state untouched
            bool beforeAutoDeck = cfgSvc.Current.AutoContextDeck;
            foreach (string endpoint in new[] { "/api/radio", "/api/deck/auto-context", "/api/materials/wishlist/toggle", "/api/system-note" })
            {
                foreach (string badJson in new[] { "[]", "\"str\"" })
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}{endpoint}")
                    {
                        Content = new StringContent(badJson, Encoding.UTF8, "application/json")
                    };
                    req.Headers.Add("Origin", baseUrl);
                    var res = await client.SendAsync(req);
                    Assert(res.StatusCode == HttpStatusCode.BadRequest,
                        $"Expected 400 BadRequest for {endpoint} with payload {badJson}, got {(int)res.StatusCode}.");
                }
            }
            Assert(cfgSvc.Current.AutoContextDeck == beforeAutoDeck,
                "AutoContextDeck should remain unchanged after rejected non-object JSON payloads.");

            // Oversized POST /login (> 4096 bytes) must return 413 Payload Too Large (not 500)
            var bigPayload = "code=" + new string('A', 5000);
            var bigLoginReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/login")
            {
                Content = new StringContent(bigPayload, Encoding.UTF8, "application/x-www-form-urlencoded")
            };
            bigLoginReq.Headers.Add("Origin", baseUrl);
            var bigLoginRes = await client.SendAsync(bigLoginReq);
            Assert(bigLoginRes.StatusCode == HttpStatusCode.RequestEntityTooLarge,
                $"Expected 413 RequestEntityTooLarge on oversized /login POST, got {(int)bigLoginRes.StatusCode}.");

            // Lifecycle idempotency: StartAsync (already started) -> RestartAsync -> StopAsync -> StopAsync -> Dispose -> Dispose
            await webServer.StartAsync();
            await webServer.RestartAsync();
            await webServer.StopAsync();
            await webServer.StopAsync();
            webServer.Dispose();
            webServer.Dispose();

            // 3. Static PWA, CSS & Web HUD JS hardening contract checks
            string repoRoot = FindRepoRoot();

            string swJs = File.ReadAllText(Path.Combine(repoRoot, "Web", "sw.js"));
            Assert(swJs.Contains("url.origin !== self.location.origin", StringComparison.Ordinal),
                "Web/sw.js must reject cross-origin caching.");
            Assert(swJs.Contains("!resp.redirected", StringComparison.Ordinal) &&
                   swJs.Contains("no-store", StringComparison.Ordinal) &&
                   swJs.Contains("status: 503", StringComparison.Ordinal),
                "Web/sw.js must skip redirected/no-store responses and return 503 Response on offline miss.");

            string manifestJson = File.ReadAllText(Path.Combine(repoRoot, "Web", "manifest.json"));
            Assert(!manifestJson.Contains("any maskable", StringComparison.Ordinal) &&
                   manifestJson.Contains("\"purpose\": \"any\"", StringComparison.Ordinal),
                "Web/manifest.json must declare purpose=\"any\" rather than combined \"any maskable\".");

            string stylesCss = File.ReadAllText(Path.Combine(repoRoot, "Web", "styles.css"));
            Assert(!stylesCss.Contains("#33ffffff", StringComparison.OrdinalIgnoreCase),
                "Web/styles.css must not use invalid 8-digit hex #33ffffff.");
            Assert(stylesCss.Contains(".connection-badge.reconnectable", StringComparison.Ordinal) &&
                   stylesCss.Contains("min-height: 38px", StringComparison.Ordinal),
                "Web/styles.css must style .connection-badge.reconnectable with min-height: 38px.");

            string allWebJs = File.ReadAllText(Path.Combine(repoRoot, "Web", "app.js")) + "\n" +
                string.Join("\n", WebServerService.JsModuleFiles.Select(f => File.ReadAllText(Path.Combine(repoRoot, "Web", "js", f))));
            Assert(allWebJs.Contains("function safeStorageGet(", StringComparison.Ordinal) &&
                   allWebJs.Contains("function safeStorageSet(", StringComparison.Ordinal) &&
                   allWebJs.Contains("function markWebWsBlocked(", StringComparison.Ordinal) &&
                   allWebJs.Contains("function safeHttpsUrl(", StringComparison.Ordinal) &&
                   allWebJs.Contains("function safeCsvCell(", StringComparison.Ordinal),
                "Web HUD JS modules must define hardened safeStorage*, markWebWsBlocked, safeHttpsUrl, and safeCsvCell helpers.");
        }
        finally
        {
            WebHttpsCertificate.DisposeCachedCertificate();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
