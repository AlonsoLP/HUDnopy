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
        using var tempScope = new TempTestDir("web");
        var cfgSvc = CreateIsolatedConfig(tempScope.Path);
        cfgSvc.Current.EnableSpanshSystemData = false;
        cfgSvc.Current.EnableEdsmSync = false;
        cfgSvc.Current.EnableInaraSync = false;
        cfgSvc.Current.EnableEddnUpload = false;

        await using var webScope = await TestWebServerScope.StartAsync(cfgSvc);
        var webServer = webScope.Server;
        var http = webScope.Http;
        Assert(webServer.IsRunning, "Expected WebServerService to report IsRunning=true in TestWebServerLoopbackHttpAsync.");
        string baseUrl = webServer.GetAccessUrls().FirstOrDefault()?.TrimEnd('/') ?? webScope.BaseUrl;
        {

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
                Assert((modRes.Content.Headers.ContentLength ?? 0) > 0, $"Expected positive Content-Length on /js/{modFile}.");
            }
            foreach (string pwaPath in new[] { "/icon.svg", "/sw.js" })
            {
                using var pwaReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}{pwaPath}");
                pwaReq.Headers.Add("Accept-Encoding", "br, gzip");
                using var pwaRes = await http.SendAsync(pwaReq);
                Assert(pwaRes.StatusCode == HttpStatusCode.OK, $"Expected 200 for {pwaPath}, got {pwaRes.StatusCode}.");
                Assert(pwaRes.Content.Headers.ContentEncoding.Contains("br"),
                    $"Expected Content-Encoding: br on {pwaPath}, got '{string.Join(",", pwaRes.Content.Headers.ContentEncoding)}'.");
                Assert((pwaRes.Content.Headers.ContentLength ?? 0) > 0, $"Expected positive Content-Length on {pwaPath}.");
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

            // 4. Same-origin POST /api/theme rejects invalid hex color and 8-digit #AARRGGBB hex with HTTP 400
            using var badHexReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/theme")
            {
                Content = new StringContent("""{"accentHex":"not-a-color"}""", Encoding.UTF8, "application/json")
            };
            badHexReq.Headers.Add("Origin", baseUrl);
            using var rBadHex = await http.SendAsync(badHexReq);
            Assert(rBadHex.StatusCode == HttpStatusCode.BadRequest, $"Expected 400 for invalid hex on /api/theme, got {rBadHex.StatusCode}.");

            using var alphaHexReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/theme")
            {
                Content = new StringContent("""{"accentHex":"#80FF7100"}""", Encoding.UTF8, "application/json")
            };
            alphaHexReq.Headers.Add("Origin", baseUrl);
            using var rAlphaHex = await http.SendAsync(alphaHexReq);
            Assert(rAlphaHex.StatusCode == HttpStatusCode.BadRequest, $"Expected 400 for 8-digit ARGB hex on /api/theme, got {rAlphaHex.StatusCode}.");

            // 5. Same-origin POST /api/galnet/speak and /api/mining/filter reject malformed/non-object JSON with HTTP 400
            foreach (string endpoint in new[] { "/api/galnet/speak", "/api/mining/filter" })
            {
                foreach (string body in new[] { "{bad", "[]" })
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}{endpoint}")
                    {
                        Content = new StringContent(body, Encoding.UTF8, "application/json")
                    };
                    req.Headers.Add("Origin", baseUrl);
                    using var res = await http.SendAsync(req);
                    Assert(res.StatusCode == HttpStatusCode.BadRequest,
                        $"Expected 400 for '{body}' on {endpoint}, got {res.StatusCode}.");
                }
            }

            await webServer.StopAsync();
        }
    }

    private static async Task TestWebSocketIntegrationAsync()
    {
        using var tempScope = new TempTestDir("ws");
        string tempDir = tempScope.Path;

        var cfgSvc = CreateIsolatedConfig(tempDir);
        cfgSvc.Current.EnableSpanshSystemData = false;
        cfgSvc.Current.EnableEdsmSync = false;
        cfgSvc.Current.EnableInaraSync = false;
        cfgSvc.Current.EnableEddnUpload = false;

        await using var webScope = await TestWebServerScope.StartAsync(cfgSvc);
        var webServer = webScope.Server;
        var watcher = webScope.Stack.Watcher;
        Assert(webServer.IsRunning, "Expected WebServerService to report IsRunning=true in TestWebSocketIntegrationAsync.");
        string baseUrl = webServer.GetAccessUrls().FirstOrDefault()?.TrimEnd('/') ?? webScope.BaseUrl;
        {
            var wsUri = new UriBuilder(baseUrl)
            {
                Scheme = baseUrl.StartsWith("https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws",
                Path = "/ws"
            }.Uri;

            // 0. Verify WebSocket rejects cross-origin & missing-origin CSRF attempts with 403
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
            using (var missingOriginWs = new ClientWebSocket())
            {
                missingOriginWs.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
                using var missingCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                bool rejectedMissingOrigin403 = false;
                try { await missingOriginWs.ConnectAsync(wsUri, missingCts.Token); }
                catch (WebSocketException ex) when (ex.Message.Contains("403", StringComparison.Ordinal)) { rejectedMissingOrigin403 = true; }
                Assert(rejectedMissingOrigin403, "Expected WebSocket /ws to reject missing Origin with HTTP 403.");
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
        using var tempScope = new TempTestDir("conc");
        string tempDir = tempScope.Path;

        var cfgSvc = CreateIsolatedConfig(tempDir);
        cfgSvc.Current.EnableSpanshSystemData = false;
        cfgSvc.Current.EnableEdsmSync = false;
        cfgSvc.Current.EnableInaraSync = false;
        cfgSvc.Current.EnableEddnUpload = false;

        await using var webScope = await TestWebServerScope.StartAsync(cfgSvc);
        var webServer = webScope.Server;
        var watcher = webScope.Stack.Watcher;
        Assert(webServer.IsRunning, "Expected WebServerService to report IsRunning=true in TestConcurrencyAndThreadSafetyAsync.");
        string baseUrl = webServer.GetAccessUrls().FirstOrDefault()?.TrimEnd('/') ?? webScope.BaseUrl;
        {
            var wsUri = new UriBuilder(baseUrl)
            {
                Scheme = baseUrl.StartsWith("https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws",
                Path = "/ws"
            }.Uri;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var sockets = new System.Collections.Concurrent.ConcurrentBag<ClientWebSocket>();
            try
            {
                var connectTasks = Enumerable.Range(0, 5).Select(async _ =>
                {
                    var ws = new ClientWebSocket();
                    sockets.Add(ws);
                    ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
                    ws.Options.SetRequestHeader("Origin", baseUrl);
                    await ws.ConnectAsync(wsUri, cts.Token);
                    string firstFrame = await ReceiveFullWebSocketTextAsync(ws, cts.Token);
                    Assert(firstFrame.Contains("\"state\"", StringComparison.Ordinal), "Missing initial snapshot frame.");
                    return ws;
                }).ToArray();

                var connected = await Task.WhenAll(connectTasks);

                var closeMidStream = Task.Run(async () =>
                {
                    await connected[0].CloseAsync(WebSocketCloseStatus.NormalClosure, "mid-stream", cts.Token);
                    await connected[1].CloseAsync(WebSocketCloseStatus.NormalClosure, "mid-stream", cts.Token);
                });

                string journalFile = Path.Combine(tempDir, "Journal.2026-11-22T021000.01.log");
                for (int i = 0; i < 10; i++)
                {
                    File.AppendAllText(journalFile,
                        $$"""{"timestamp":"2026-11-22T02:10:{{i:00}}Z","event":"FSDJump","StarSystem":"Stress-{{i}}","StarPos":[{{i}},0,0],"JumpDist":10.5}""" + Environment.NewLine);
                    watcher.RefreshStateForTest();
                }

                await closeMidStream;

                foreach (var ws in connected.Skip(2))
                {
                    bool sawStress = false;
                    for (int attempt = 0; attempt < 20 && !sawStress; attempt++)
                    {
                        string frame = await ReceiveFullWebSocketTextAsync(ws, cts.Token);
                        if (frame.Contains("Stress-", StringComparison.Ordinal))
                            sawStress = true;
                    }
                    Assert(sawStress, "Surviving WS client missed stress broadcast.");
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
    }

    private static async Task TestWebLanSecurityAndAuthAsync()
    {
        using var tempScope = new TempTestDir("lan");
        var cfgSvc = CreateIsolatedConfig(tempScope.Path);
        cfgSvc.Current.EnableSpanshSystemData = false;
        cfgSvc.Current.EnableEdsmSync = false;
        cfgSvc.Current.EnableInaraSync = false;
        cfgSvc.Current.EnableEddnUpload = false;

        await using var webScope = await TestWebServerScope.StartAsync(cfgSvc, accessMode: "code");
        var webServer = webScope.Server;
        int port = webScope.Port;
        string baseUrl = webScope.BaseUrl;
        Assert(webServer.IsRunning, "Expected WebServerService to report IsRunning=true in TestWebLanSecurityAndAuthAsync.");
        string? sessionCode = webServer.SessionCode;
        Assert(!string.IsNullOrWhiteSpace(sessionCode), "Expected LAN mode to generate a non-empty SessionCode.");
        {

            var cookieContainer = new CookieContainer();
            using var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
                AllowAutoRedirect = false,
                CookieContainer = cookieContainer
            };
            using var client = new HttpClient(handler);

            // 1. Unauthenticated GET / redirects (302) to /login and carries hardened security headers
            using var unauthRoot = await client.GetAsync($"{baseUrl}/");
            Assert(unauthRoot.StatusCode == HttpStatusCode.Redirect &&
                   unauthRoot.Headers.Location?.ToString() == "/login",
                $"Expected 302 redirect to /login, got {(int)unauthRoot.StatusCode}.");
            Assert(unauthRoot.Headers.TryGetValues("Content-Security-Policy", out var cspValues), "Missing Content-Security-Policy header.");
            string cspHeader = string.Join(" ", cspValues ?? []);
            Assert(cspHeader.Contains("script-src 'self';", StringComparison.Ordinal) &&
                   !cspHeader.Contains("script-src 'self' 'unsafe-inline'", StringComparison.Ordinal) &&
                   cspHeader.Contains($"connect-src 'self' wss://127.0.0.1:{port};", StringComparison.OrdinalIgnoreCase) &&
                   !cspHeader.Contains("connect-src 'self' wss:;", StringComparison.Ordinal) &&
                   cspHeader.Contains("style-src 'self' 'unsafe-inline'", StringComparison.Ordinal),
                $"Expected strict host-scoped CSP without script 'unsafe-inline', got: {cspHeader}");
            Assert(unauthRoot.Headers.TryGetValues("X-Content-Type-Options", out var xcto) && xcto.Contains("nosniff"),
                "Missing X-Content-Type-Options: nosniff.");
            Assert(unauthRoot.Headers.CacheControl?.NoStore == true, "Missing Cache-Control: no-store.");

            // 2. Unauthenticated API call returns 401
            using var unauthApi = await client.GetAsync($"{baseUrl}/api/logbook");
            Assert(unauthApi.StatusCode == HttpStatusCode.Unauthorized,
                $"Expected 401 on unauthenticated API call, got {(int)unauthApi.StatusCode}.");

            // 3. Valid login sets HttpOnly + Secure + SameSite=Strict cookie and unlocks GET /
            using var loginReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/login")
            {
                Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("code", sessionCode!)])
            };
            loginReq.Headers.Add("Origin", baseUrl);
            using var loginRes = await client.SendAsync(loginReq);
            Assert(loginRes.StatusCode == HttpStatusCode.Redirect &&
                   loginRes.Headers.Location?.ToString() == "/",
                $"Expected 302 redirect to / on valid login, got {(int)loginRes.StatusCode}.");
            Assert(loginRes.Headers.TryGetValues("Set-Cookie", out var setCookies) &&
                   setCookies.Any(c => c.Contains("hudnopy-session=", StringComparison.Ordinal) &&
                                       c.Contains("httponly", StringComparison.OrdinalIgnoreCase) &&
                                       c.Contains("secure", StringComparison.OrdinalIgnoreCase) &&
                                       c.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase)),
                "Expected hudnopy-session cookie with HttpOnly, Secure, and SameSite=Strict.");

            using var authRoot = await client.GetAsync($"{baseUrl}/");
            Assert(authRoot.StatusCode == HttpStatusCode.OK, $"Expected 200 on authenticated GET /, got {(int)authRoot.StatusCode}.");
            using var authJsMod = await client.GetAsync($"{baseUrl}/js/state.js");
            Assert(authJsMod.StatusCode == HttpStatusCode.OK, $"Expected 200 on authenticated GET /js/state.js, got {(int)authJsMod.StatusCode}.");

            // 4. Repeated invalid login attempts trigger 429 Too Many Requests brute-force lockout
            HttpStatusCode lastBadStatus = HttpStatusCode.OK;
            for (int attempt = 0; attempt < 8; attempt++)
            {
                using var badReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/login")
                {
                    Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("code", "WRONG-CODE")])
                };
                badReq.Headers.Add("Origin", baseUrl);
                using var badRes = await client.SendAsync(badReq);
                lastBadStatus = badRes.StatusCode;
                if (lastBadStatus == HttpStatusCode.TooManyRequests)
                    break;
            }
            Assert(lastBadStatus == HttpStatusCode.TooManyRequests,
                $"Expected 429 Too Many Requests after repeated bad logins, got {(int)lastBadStatus}.");

            // 5. WebAccessControl groups non-loopback IPv6 addresses by /64 prefix and protects loopback from saturation DoS
            var access = new WebAccessControl();
            for (int i = 1; i <= 5; i++)
                Assert(!access.TryLogin("00000000", $"2001:db8:abcd:1::{i}", out _, out _), "Expected wrong PIN to fail.");
            Assert(!access.TryLogin(access.Code, "2001:db8:abcd:1::99", out _, out bool v6SameSubnetBlocked) && v6SameSubnetBlocked,
                "Expected 5 failed logins in the same IPv6 /64 subnet to lock out sibling addresses.");
            Assert(access.TryLogin(access.Code, "2001:db8:abcd:2::1", out string? otherSubnetToken, out bool otherBlocked) &&
                   !otherBlocked && !string.IsNullOrEmpty(otherSubnetToken),
                "Expected different IPv6 /64 subnet to remain unblocked.");

            for (int net = 10; net < 275; net++)
            {
                string netIp = $"2001:db8:{net:x}:1::1";
                for (int attempt = 0; attempt < 5; attempt++)
                    access.TryLogin("00000000", netIp, out _, out _);
            }
            Assert(access.TryLogin(access.Code, "127.0.0.1", out string? loopbackToken, out bool loopbackBlocked) &&
                   !loopbackBlocked && !string.IsNullOrEmpty(loopbackToken),
                "Expected loopback 127.0.0.1 to remain immune to IPv6 LAN rate-limit table saturation.");

            // 6. Session IP blocklist: blocks non-loopback IPs, refuses loopback block, and unblocks cleanly
            Assert(await webServer.BlockIpAsync("198.51.100.77"), "Expected BlockIpAsync to accept non-loopback IP.");
            Assert(!await webServer.BlockIpAsync("127.0.0.1"), "Expected BlockIpAsync to refuse blocking loopback IP.");
            Assert(webServer.GetBlockedIps().Contains("198.51.100.77", StringComparer.OrdinalIgnoreCase),
                "Expected GetBlockedIps to include blocked IP.");
            Assert(webServer.UnblockIp("198.51.100.77") && webServer.GetBlockedIps().Count == 0,
                "Expected UnblockIp to clear blocked IP from session blocklist.");

            await webServer.StopAsync();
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

        using var zipScope = new TempTestDir("crash");
        string tempZip = zipScope.Combine("support.zip");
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

        // 2. Real WPF STA layout smoke-test: instantiate MainWindow in an isolated sandbox directory and run Measure/Arrange
        using var smokeScope = new TempTestDir("wpf_smoke");
        string smokeTempDir = smokeScope.Path;
        int smokeHttpHits = 0;
        using var smokeHttp = new MockHttpScope(_ =>
        {
            Interlocked.Increment(ref smokeHttpHits);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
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
                cfgSvc.SetSettingsExpandedPanel("ConfigInterfaceSection", "ExpInterfaceAppearance");
                using var services = new ApplicationServices(cfgSvc, autoStartBackgroundServices: false);
                HUDnopy.MainWindow? win = null;
                try
                {
                    win = new HUDnopy.MainWindow(services);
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

                    var sv = win.SettingsViewForSmokeTest!;
                    Assert(sv.ExpInterfaceAppearance.IsExpanded,
                        "RestoreSettingsExpandedPanels must restore saved expander state inside SettingsView's NameScope.");
                    double initialScale = sv.SldDesktopFontScale.Value;
                    sv.ExpInterfaceAppearance.UpdateLayout();
                    var stepPlusBtn = FindChildWithTag<System.Windows.Controls.Button>(sv.ExpInterfaceAppearance, "SldDesktopFontScale|10");
                    Assert(stepPlusBtn is not null, "Could not locate desktop font scale + stepper button in SettingsView.");
                    win.BtnStepSlider_Click(stepPlusBtn!, new System.Windows.RoutedEventArgs());
                    Assert(Math.Abs(sv.SldDesktopFontScale.Value - Math.Min(sv.SldDesktopFontScale.Maximum, initialScale + 10)) < 0.01,
                        $"SettingsView touch stepper must update SldDesktopFontScale inside SettingsView's NameScope (before={initialScale}, after={sv.SldDesktopFontScale.Value}).");

                    // Block 7 STA UI control contracts: InputConstraint precision/overflow/AllowEmpty + WpfThemeApplier opaque RGB
                    var decBox = new System.Windows.Controls.TextBox { Text = "12,345678" };
                    HUDnopy.InputConstraint.SetMode(decBox, HUDnopy.InputConstraintMode.Decimal);
                    HUDnopy.InputConstraint.SetMin(decBox, -90);
                    HUDnopy.InputConstraint.SetMax(decBox, 90);
                    Assert(HUDnopy.InputConstraint.NormalizeAndValidate(decBox) && decBox.Text == "12.345678",
                        $"InputConstraint Decimal must preserve comma-decimal precision, got '{decBox.Text}'.");

                    var reqIntBox = new System.Windows.Controls.TextBox { Text = "" };
                    HUDnopy.InputConstraint.SetMode(reqIntBox, HUDnopy.InputConstraintMode.Int);
                    HUDnopy.InputConstraint.SetAllowEmpty(reqIntBox, false);
                    Assert(!HUDnopy.InputConstraint.NormalizeAndValidate(reqIntBox),
                        "InputConstraint Int with AllowEmpty=false and Min=NaN must reject empty input.");

                    var ovfIntBox = new System.Windows.Controls.TextBox { Text = "999999999999" };
                    HUDnopy.InputConstraint.SetMode(ovfIntBox, HUDnopy.InputConstraintMode.Int);
                    HUDnopy.InputConstraint.SetMin(ovfIntBox, 1);
                    HUDnopy.InputConstraint.SetMax(ovfIntBox, 300);
                    Assert(HUDnopy.InputConstraint.NormalizeAndValidate(ovfIntBox) && ovfIntBox.Text == "300",
                        $"InputConstraint Int overflow must clamp cleanly to Max=300, got '{ovfIntBox.Text}'.");

                    var themeApplier = new HUDnopy.UI.WpfThemeApplier();
                    themeApplier.ApplyTheme("#00FF7100", "#0000D4FF");
                    Assert(System.Windows.Application.Current!.Resources["HudAccentColor"] is System.Windows.Media.Color accCol && accCol.A == 255,
                        "WpfThemeApplier must force opaque alpha=255 even when input includes #00 alpha.");
                    themeApplier.ApplyTheme("not-hex", "#FFB300");

                    // Block 8 STA UI control contracts:
                    // 1) NavigationView.GetTables includes BGS delta, Powerplay, and Wing tables
                    var navTables = win.ViewNavigation.GetTables().ToHashSet();
                    Assert(navTables.Contains(win.ViewNavigation.GridBgsWatchDeltas) &&
                           navTables.Contains(win.ViewNavigation.GridPowerplaySuggestions) &&
                           navTables.Contains(win.ViewNavigation.GridWingMembers),
                        "NavigationView.GetTables() must include GridBgsWatchDeltas, GridPowerplaySuggestions, and GridWingMembers.");

                    // 2) SettingsView AlertSettingsGrid maps all 82 alerts without duplicate ExpAlertCat_catOperations
                    var alertExpanders = sv.AlertSettingsGrid.Children
                        .OfType<System.Windows.Controls.Border>()
                        .Select(static b => b.Child)
                        .OfType<System.Windows.Controls.Expander>()
                        .ToList();
                    int opsExpanderCount = alertExpanders.Count(static e => string.Equals(e.Name, "ExpAlertCat_catOperations", StringComparison.Ordinal));
                    Assert(opsExpanderCount == 1,
                        $"AlertSettingsGrid must render exactly 1 ExpAlertCat_catOperations expander (got {opsExpanderCount}).");
                    var enAlerts = HUDnopy.Localization.AlertTranslations.ForLanguage("en-GB");
                    Assert(enAlerts.Count == 82, $"Expected 82 alert definitions in en-GB, got {enAlerts.Count}.");

                    // 3) WpfThemeApplier resilience to malformed optional hex palette colors
                    var badOptionalPalette = ColorAccessibilityCatalog.Resolve(ColorAccessibilityCatalog.ModeStandard, "#FF7100", "#00D4FF") with
                    {
                        OkHex = "not-a-color",
                        DangerHex = "###"
                    };
                    themeApplier.ApplyPalette(badOptionalPalette);
                    Assert(System.Windows.Application.Current!.Resources["HudAccentColor"] is System.Windows.Media.Color okAcc &&
                           okAcc.R == 0xFF && okAcc.G == 0x71 && okAcc.B == 0x00,
                        "WpfThemeApplier must preserve valid primary theme colors when optional palette hex strings are malformed.");

                    // 4) SecretInputBox clears hidden TextBox text when switched back to masked mode
                    var secretBox = new SecretInputBox { Text = "TOP_SECRET_999" };
                    var innerTextBox = secretBox.Children.OfType<System.Windows.Controls.TextBox>().FirstOrDefault();
                    Assert(innerTextBox is not null, "SecretInputBox must contain an inner TextBox.");
                    secretBox.IsRevealed = true;
                    Assert(innerTextBox!.Text == "TOP_SECRET_999", "Revealed SecretInputBox must populate inner TextBox.");
                    secretBox.IsRevealed = false;
                    Assert(string.IsNullOrEmpty(innerTextBox.Text) && secretBox.Text == "TOP_SECRET_999",
                        $"Masked SecretInputBox must clear hidden inner TextBox while preserving secret Text (inner='{innerTextBox.Text}').");

                    // 5) OperationsValueConverter fallback on unknown types and GalaxyHeatmapControl non-positive visits safety
                    var opsConv = new HUDnopy.UI.Converters.OperationsValueConverter("en-GB", HUDnopy.Localization.OperationsValue.MissionName);
                    object? convResult = opsConv.Convert("unexpected-item-type", typeof(string), null!, System.Globalization.CultureInfo.InvariantCulture);
                    Assert(Equals(convResult, ""), $"OperationsValueConverter must return empty string on unknown items (got '{convResult}').");

                    var heatmap = new HUDnopy.UI.Controls.GalaxyHeatmapControl();
                    heatmap.SetHeatmap(new CareerTrophyAndHeatmapSnapshot(
                        1, 1, 0, "Sol", 1.0, "Sol 3", 0, "", 10.0, "Sol", "Sol", 1,
                        Array.Empty<CareerTrophyRecord>(),
                        new[] { new GalacticHeatmapCell(0, 0, 0), new GalacticHeatmapCell(1, 2, -5) }));
                    heatmap.Measure(new System.Windows.Size(400, 220));
                    heatmap.Arrange(new System.Windows.Rect(0, 0, 400, 220));
                }
                finally
                {
                    try { win?.Close(); } catch { }
                    try { new HUDnopy.UI.WpfThemeApplier().ApplyTheme("#FF7100", "#FFB300"); } catch { }
                }

                static T? FindChildWithTag<T>(System.Windows.DependencyObject root, string tag) where T : System.Windows.FrameworkElement
                {
                    int count = root is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                        ? System.Windows.Media.VisualTreeHelper.GetChildrenCount(root)
                        : 0;
                    for (int i = 0; i < count; i++)
                    {
                        var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
                        if (child is T fe && string.Equals(fe.Tag as string, tag, StringComparison.Ordinal))
                            return fe;
                        if (FindChildWithTag<T>(child, tag) is { } nested)
                            return nested;
                    }
                    foreach (object childObj in System.Windows.LogicalTreeHelper.GetChildren(root))
                    {
                        if (childObj is not System.Windows.DependencyObject lChild)
                            continue;
                        if (lChild is T fe && string.Equals(fe.Tag as string, tag, StringComparison.Ordinal))
                            return fe;
                        if (FindChildWithTag<T>(lChild, tag) is { } nested)
                            return nested;
                    }
                    return null;
                }
            }
            catch (Exception ex)
            {
                wpfError = ex;
            }
            finally
            {
                try { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); } catch { }
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.IsBackground = true;
        staThread.Start();
        Assert(staThread.Join(TimeSpan.FromSeconds(15)), "WPF STA smoke-test timed out.");
        if (wpfError is not null)
        {
            var inner = wpfError;
            while (inner.InnerException is not null)
                inner = inner.InnerException;
            throw new InvalidOperationException(
                $"WPF MainWindow layout smoke-test failed: {wpfError.GetType().Name}: {wpfError.Message} | Inner: {inner.GetType().Name}: {inner.Message}\n{inner.StackTrace}",
                wpfError);
        }
        Assert(Volatile.Read(ref smokeHttpHits) == 0,
            $"WPF layout smoke-test must remain offline without background HTTP calls (hits={smokeHttpHits}).");
    }

    private static async Task TestSecurityAndSafetyHardeningAsync()
    {
        using var tempScope = new TempTestDir("sec38");
        string tempDir = tempScope.Path;
        string cfgPath = tempScope.Combine("config.json");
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
            using var inputSim = new InputSimulatorService(bindings, cfg)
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
    }

    private static async Task TestBlockFControlsInputSecurityConfigAsync()
    {
        using var tempScope = new TempTestDir("blockf");
        string tempDir = tempScope.Path;

        {
            // 1. QrCodeGenerator: ISO/IEC 18004 Copy 1 & Copy 2 format bits across all 8 valid EC-L masks
            bool[,]? qr = QrCodeGenerator.BuildMatrix("https://192.168.1.10:5050/");
            Assert(qr is not null, "QrCodeGenerator.BuildMatrix must produce a valid matrix.");
            int qrSize = qr!.GetLength(0);
            int copy1Format = 0;
            for (int i = 0; i <= 5; i++)
                if (qr[i, 8]) copy1Format |= 1 << i;
            if (qr[7, 8]) copy1Format |= 1 << 6;
            if (qr[8, 8]) copy1Format |= 1 << 7;
            if (qr[8, 7]) copy1Format |= 1 << 8;
            for (int i = 9; i < 15; i++)
                if (qr[8, 14 - i]) copy1Format |= 1 << i;

            int copy2Format = 0;
            for (int i = 0; i < 8; i++)
                if (qr[8, qrSize - 1 - i]) copy2Format |= 1 << i;
            for (int i = 8; i < 15; i++)
                if (qr[qrSize - 15 + i, 8]) copy2Format |= 1 << i;

            Assert(Array.IndexOf(QrCodeGenerator.EcLFormatWords, copy1Format) >= 0 &&
                   copy1Format == copy2Format,
                $"QR Copy 1 (0x{copy1Format:X4}) and Copy 2 (0x{copy2Format:X4}) format bits must match one of the 8 valid EC-L format strings.");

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

            using var sim = new InputSimulatorService(bindingsSvc, cfgService) { IsGameDetected = static () => true };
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

            string importContextsJson = JsonSerializer.Serialize(new[]
            {
                new DeckTabDefinition
                {
                    Id = "t_mining", Name = "Mining", AutoContext = "mining",
                    Buttons = new List<CustomDeckButtonItem> { new() { Id = "bm1", ActionId = "LandingGearToggle", Label = "Gear" } }
                },
                new DeckTabDefinition
                {
                    Id = "t_explore", Name = "Explore", AutoContext = "exploration",
                    Buttons = new List<CustomDeckButtonItem> { new() { Id = "be1", ActionId = "PlayerHUDModeToggle", Label = "HUD" } }
                }
            });
            Assert(DeckLayoutService.TryImportTabsJson(importContextsJson, out var ctxTabs, out _) &&
                   ctxTabs.Count == 2 &&
                   ctxTabs[0].AutoContext == "mining" &&
                   ctxTabs[1].AutoContext == "exploration",
                "DeckLayoutService.TryImportTabsJson must preserve 'mining' and 'exploration' AutoContext values.");

            Assert(HttpClientHeaderDefaults.CleanCommanderName("  CMDR Alpha CMDR Beta  ") == "Alpha CMDR Beta",
                "CleanCommanderName must strip only leading 'CMDR ' prefixes.");

            for (int logIdx = 0; logIdx < 36; logIdx++)
                AppDiagnosticsLogger.Info("Block6DedupTest", $"Unique rapid diagnostic message #{logIdx}");
            var dedupField = typeof(AppDiagnosticsLogger).GetField("RecentDedupKeys", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var dedupDict = dedupField?.GetValue(null) as System.Collections.ICollection;
            Assert(dedupDict is not null && dedupDict.Count <= 16,
                $"AppDiagnosticsLogger RecentDedupKeys must stay bounded <= 16 (got {dedupDict?.Count}).");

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
            using var watcher = new EliteFileWatcherService(cfgService, sim, hub, autoStart: false);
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

            TestBlock5ControlsConfigAndCoreHardening(tempDir);
        }
    }

    private static void TestBlock5ControlsConfigAndCoreHardening(string parentTempDir)
    {
        // 1. JournalEventHelpers.IsLifeSupportRepair: canopy, all, and non-object safety
        using (var canopyDoc = JsonDocument.Parse("""{"event":"Repair","Item":"canopy"}"""))
        using (var allDoc = JsonDocument.Parse("""{"event":"RepairAll","Items":["all"]}"""))
        using (var arrDoc = JsonDocument.Parse("""[1,2,3]"""))
        {
            Assert(JournalEventHelpers.IsLifeSupportRepair(canopyDoc.RootElement) &&
                   JournalEventHelpers.IsLifeSupportRepair(allDoc.RootElement) &&
                   !JournalEventHelpers.IsLifeSupportRepair(arrDoc.RootElement),
                "JournalEventHelpers.IsLifeSupportRepair must match 'canopy'/'all' and guard non-object JSON.");
        }

        // 2. AppDiagnosticsLogger.RedactSecrets: user path with spaces, id_token, JWT, ?code=, and non-redaction of Hotkey
        string rawDiag = """C:\Users\John Doe\Saved Games\file.log {"id_token":"tok_id_999"} https://localhost:5055/callback?code=oauth_code_123&state=s1 eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c Hotkey: Ctrl+Alt+V""";
        string redactedDiag = AppDiagnosticsLogger.RedactSecrets(rawDiag);
        Assert(redactedDiag.Contains(@"C:\Users\[USER]\Saved Games\file.log", StringComparison.Ordinal) &&
               !redactedDiag.Contains("John", StringComparison.Ordinal) &&
               !redactedDiag.Contains("Doe", StringComparison.Ordinal) &&
               !redactedDiag.Contains("tok_id_999", StringComparison.Ordinal) &&
               !redactedDiag.Contains("oauth_code_123", StringComparison.Ordinal) &&
               !redactedDiag.Contains("eyJhbGciOiJIUzI1NiJ9", StringComparison.Ordinal) &&
               redactedDiag.Contains("Hotkey: Ctrl+Alt+V", StringComparison.Ordinal),
            $"AppDiagnosticsLogger.RedactSecrets failed Block 5 rules: {redactedDiag}");

        // 3. ConfigService: 8-digit theme rejection, threshold ordering, non-finite overlay & English exception
        string cfgFile = Path.Combine(parentTempDir, "b5_cfg.json");
        File.WriteAllText(cfgFile, """{"ThemeAccentHex":"#80FF7100","FuelLowThresholdPercent":15,"FuelCriticalThresholdPercent":25,"MissionExpiryWarningHours":5,"MissionExpiryCriticalHours":10}""");
        var b5Cfg = new ConfigService(cfgFile);
        Assert(b5Cfg.Current.ThemeAccentHex == "#FF7100" &&
               b5Cfg.Current.FuelCriticalThresholdPercent < b5Cfg.Current.FuelLowThresholdPercent &&
               b5Cfg.Current.MissionExpiryCriticalHours < b5Cfg.Current.MissionExpiryWarningHours,
            "ConfigService must reject #AARRGGBB theme hex and enforce Fuel/Mission threshold invariants.");

        bool threwEnglishLang = false;
        try { b5Cfg.SetInterfaceLanguage("zz-ZZ"); }
        catch (ArgumentException ex) { threwEnglishLang = ex.Message.Contains("Unsupported language", StringComparison.Ordinal); }
        Assert(threwEnglishLang, "ConfigService.SetInterfaceLanguage must throw an English ArgumentException on unsupported language.");

        // 4. InputSimulatorService: IDisposable double-dispose, ISO Key_Hash/Key_F13 & modifier deduplication
        var b5Binds = new BindingsService(b5Cfg);
        using var b5Sim = new InputSimulatorService(b5Binds, b5Cfg);
        Assert(InputSimulatorService.TryResolveKeyboardCombo("Keyboard", "Key_Hash", ["Key_LeftShift", "Key_LeftShift", "Key_Hash"], out _, out var hashMods, out _) &&
               hashMods.Count == 1 &&
               InputSimulatorService.TryResolveKeyboardCombo("Keyboard", "Key_F13", null, out _, out _, out _),
            "InputSimulatorService must map Key_Hash/Key_F13 and deduplicate repeated/main-matching modifiers.");
        b5Sim.Dispose();
        b5Sim.Dispose();

        // 5. BindingsService: ignore Custom.backup.binds, prefer 4.1 over newer 3.0, preserve blank StartPreset.4.start line, ignore {NoDevice}
        string b5BindsDir = Path.Combine(parentTempDir, "BindsB5");
        Directory.CreateDirectory(b5BindsDir);
        string pBackup = Path.Combine(b5BindsDir, "Custom.backup.binds");
        string p30 = Path.Combine(b5BindsDir, "Custom.3.0.binds");
        string p41 = Path.Combine(b5BindsDir, "Custom.4.1.binds");
        string pFoot = Path.Combine(b5BindsDir, "FootCustom.4.0.binds");
        File.WriteAllText(pBackup, """<Root PresetName="Backup"><LandingGearToggle><Primary Device="Keyboard" Key="Key_Z" /></LandingGearToggle></Root>""");
        File.WriteAllText(p30, """<Root PresetName="Custom30"><LandingGearToggle><Primary Device="Keyboard" Key="Key_K" /></LandingGearToggle></Root>""");
        File.WriteAllText(p41, """<Root PresetName="Custom41"><LandingGearToggle><Primary Device="Keyboard" Key="Key_L"><Modifier Device="{NoDevice}" Key="Key_Z" /><Modifier Device="Keyboard" Key="Key_LeftAlt" /><Modifier Device="Keyboard" Key="Key_LeftAlt" /></Primary></LandingGearToggle></Root>""");
        File.WriteAllText(pFoot, """<Root PresetName="FootCustom"><HumanoidSprintButton><Primary Device="Keyboard" Key="Key_RightShift" /></HumanoidSprintButton></Root>""");
        File.SetLastWriteTimeUtc(p41, DateTime.UtcNow.AddMinutes(-10));
        File.SetLastWriteTimeUtc(p30, DateTime.UtcNow.AddMinutes(-2));
        File.SetLastWriteTimeUtc(pBackup, DateTime.UtcNow);
        File.WriteAllText(Path.Combine(b5BindsDir, "StartPreset.4.start"), "Custom\nCustom\n\nFootCustom\n");

        b5Cfg.Current.BindingsFolderPath = b5BindsDir;
        b5Cfg.Current.SelectedBindsFile = "";
        var strictBinds = new BindingsService(b5Cfg);
        var strictGear = strictBinds.Bindings.First(b => b.ActionId == "LandingGearToggle");
        var strictSprint = strictBinds.Bindings.First(b => b.ActionId == "HumanoidSprintButton");
        Assert(strictGear.PrimaryKey == "Key_L" &&
               strictGear.PrimaryModifiers.Count == 1 &&
               strictGear.PrimaryModifiers[0] == "Key_LeftAlt" &&
               strictSprint.PrimaryKey == "Key_RightShift" &&
               !strictBinds.ActivePresetName.Contains("Backup", StringComparison.OrdinalIgnoreCase),
            "BindingsService must select 4.1 over newer 3.0/Custom.backup.binds, preserve blank StartPreset.4.start lines, and strip {NoDevice}/duplicate modifiers.");

        // 6. DeckLayoutService: deterministic fallback ID, SizeScale <= 0 -> 1.0, AccentHex sanitization, Order & emoji Clamp
        var badBtn = new CustomDeckButtonItem { Id = "b1", ActionId = "LandingGearToggle", AccentHex = "bad-hex", SizeScale = -5 };
        Assert(badBtn.SizeScale == 1.0, $"CustomDeckButtonItem SizeScale <= 0 must default to 1.0, got {badBtn.SizeScale}.");
        b5Cfg.Current.UseCustomDeckLayout = true;
        b5Cfg.Current.DeckTabs = new List<DeckTabDefinition> { new() { Id = "", Name = "NoId", Buttons = [badBtn] } };
        var resolvedBlankId = DeckLayoutService.BuildResolvedTabs(b5Cfg.Current, strictBinds, new ShipState(), "en-GB", false);
        Assert(resolvedBlankId[0].Id == "tab_0" && resolvedBlankId[0].Buttons[0].AccentHex == "",
            $"BuildResolvedTabs must assign deterministic fallback tab ID and clear invalid AccentHex, got '{resolvedBlankId[0].Id}'.");

        string orderedImport = JsonSerializer.Serialize(new[]
        {
            new DeckTabDefinition { Id = "t2", Name = "Second", Order = 2, Icon = new string('A', 15) + "🎛" },
            new DeckTabDefinition { Id = "t1", Name = "First", Order = 1 }
        });
        Assert(DeckLayoutService.TryImportTabsJson(orderedImport, out var orderedTabs, out _) &&
               orderedTabs[0].Id == "t1" &&
               !char.IsHighSurrogate(orderedTabs[1].Icon[^1]),
            "TryImportTabsJson must honor explicit Order and avoid splitting UTF-16 surrogate emoji pairs.");

        // 7. GameHudThemeImportService: DTD prohibition & EDHM hint priority / luminance / #AARRGGBB
        const string dtdTheme = """<?xml version="1.0"?><!DOCTYPE GraphicsConfig [<!ENTITY x "y">]><GraphicsConfig><GUIColour><Default><MatrixRed>1,0,0</MatrixRed><MatrixGreen>0,1,0</MatrixGreen><MatrixBlue>0,0,1</MatrixBlue></Default></GUIColour></GraphicsConfig>""";
        Assert(!GameHudThemeImportService.TryParseGraphicsOverrideXml(dtdTheme, out _, out _),
            "GameHudThemeImportService must reject DTD declarations in XML.");
        const string edhmPriorityJson = """{"hudBackground":"#000000","mainColor":"#FF0000","accentColor":"#FF00E5FF"}""";
        Assert(GameHudThemeImportService.TryParseEdhmThemeJson(edhmPriorityJson, out string edhmPri, out _) &&
               edhmPri == "#00E5FF",
            $"TryParseEdhmThemeJson must prioritize accentColor over hudBackground/mainColor and strip #AA alpha, got '{edhmPri}'.");
        Assert(GameHudThemeImportService.TryParseEdhmThemeJson("""{"accentColor":"#010101"}""", out string liftedEdhm, out _) &&
               liftedEdhm != "#010101",
            "TryParseEdhmThemeJson must enforce minimum luminance floor on near-black accents.");

        // 8. QrCodeGenerator: Version 6/7 long URL (>106 UTF-8 bytes) with matching EC-L format bits
        string longUrl = "https://cockpit-telemetry.elite-commander.example.com:5050/session/alpha-bravo-charlie-delta-echo-foxtrot-golf-hotel?code=87654321";
        bool[,]? longQr = QrCodeGenerator.BuildMatrix(longUrl);
        Assert(longQr is not null && longQr.GetLength(0) >= 41,
            "QrCodeGenerator must encode ~135-byte URLs via QR Version 6/7.");
        int longSize = longQr!.GetLength(0);
        int lCopy1 = 0;
        for (int i = 0; i <= 5; i++) if (longQr[i, 8]) lCopy1 |= 1 << i;
        if (longQr[7, 8]) lCopy1 |= 1 << 6;
        if (longQr[8, 8]) lCopy1 |= 1 << 7;
        if (longQr[8, 7]) lCopy1 |= 1 << 8;
        for (int i = 9; i < 15; i++) if (longQr[8, 14 - i]) lCopy1 |= 1 << i;
        int lCopy2 = 0;
        for (int i = 0; i < 8; i++) if (longQr[8, longSize - 1 - i]) lCopy2 |= 1 << i;
        for (int i = 8; i < 15; i++) if (longQr[longSize - 15 + i, 8]) lCopy2 |= 1 << i;
        Assert(Array.IndexOf(QrCodeGenerator.EcLFormatWords, lCopy1) >= 0 && lCopy1 == lCopy2,
            $"Version 6/7 QR format bits must be valid and matching (0x{lCopy1:X4} vs 0x{lCopy2:X4}).");

        // 9. EliteFileWatcherService(autoStart: false) + Start(): deferred startup replay delivers historical LoadGame
        string watchDir = Path.Combine(parentTempDir, "DeferredReplay");
        Directory.CreateDirectory(watchDir);
        File.WriteAllText(Path.Combine(watchDir, "Journal.2026-12-05T110000.01.log"),
            """{"timestamp":"2026-12-05T11:00:00Z","event":"LoadGame","Commander":"DeferredTester","Ship":"Mandalay"}""" + "\n");
        string watchCfgPath = Path.Combine(parentTempDir, "watch_b5_cfg.json");
        var watchCfg = new ConfigService(watchCfgPath);
        watchCfg.Current.JournalFolderPath = watchDir;
        watchCfg.Current.CaptureUnhandledEvents = false;
        var watchHub = new GameEventHub();
        using var watchSim = new InputSimulatorService(strictBinds, watchCfg);
        using var deferredWatcher = new EliteFileWatcherService(watchCfg, watchSim, watchHub, autoStart: false);
        Assert(deferredWatcher.State.CommanderName != "CMDR DeferredTester" && !deferredWatcher.State.IsGameDetected,
            "EliteFileWatcherService(autoStart: false) must stay idle before Start()/subscribers attach.");
        int deferredEventsSeen = 0;
        watchHub.JournalEventReceived += ev =>
        {
            if (ev.EventType == "LoadGame" && ev.IsHistorical)
                Interlocked.Increment(ref deferredEventsSeen);
        };
        deferredWatcher.Start();
        deferredWatcher.RefreshStateForTest();
        Assert(Volatile.Read(ref deferredEventsSeen) >= 1 && deferredWatcher.State.CommanderName == "CMDR DeferredTester",
            "EliteFileWatcherService(autoStart: false) must deliver deferred historical LoadGame once started.");
    }

    private static async Task TestBlockGWebServerAndPwaHardeningAsync()
    {
        using var tempScope = new TempTestDir("blockg");
        string tempDir = tempScope.Path;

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
            var cfgSvc = CreateIsolatedConfig(tempDir);
            cfgSvc.Current.EnableObsOverlay = true;
            cfgSvc.Current.EnableSpanshSystemData = false;
            cfgSvc.Current.EnableEdsmSync = false;
            cfgSvc.Current.EnableInaraSync = false;
            cfgSvc.Current.EnableEddnUpload = false;

            using var testRadio = new CockpitRadioService(cfgSvc);
            await using var webScope = await TestWebServerScope.StartAsync(cfgSvc, accessMode: "code");
            using var testRouteFeeder = new RouteFeederService(
                cfgSvc,
                webScope.Stack.Watcher,
                webScope.Stack.Hub,
                Path.Combine(tempDir, "route-feeder-b7.json"));
            using var testPlugins = new DeclarativePluginService(
                cfgSvc,
                webScope.Stack.Watcher,
                webScope.Stack.Hub,
                Path.Combine(tempDir, "plugins-b7"));
            var webServer = webScope.Server;
            webServer.CockpitRadio = testRadio;
            webServer.RouteFeeder = testRouteFeeder;
            webServer.DeclarativePlugins = testPlugins;
            string? sessionCode = webServer.SessionCode;
            Assert(!string.IsNullOrWhiteSpace(sessionCode), "Expected active SessionCode after StartAsync.");
            string baseUrl = webScope.BaseUrl;

            var cookieContainer = new CookieContainer();
            using var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
                AllowAutoRedirect = false,
                CookieContainer = cookieContainer
            };
            using var client = new HttpClient(handler);

            // Authenticate first
            using var loginReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/login")
            {
                Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("code", sessionCode!)])
            };
            loginReq.Headers.Add("Origin", baseUrl);
            using var loginRes = await client.SendAsync(loginReq);
            Assert(loginRes.StatusCode == HttpStatusCode.Redirect,
                $"Expected 302 on valid login, got {(int)loginRes.StatusCode}.");

            // Check Referrer-Policy: no-referrer & X-Frame-Options: DENY + Accept-Encoding q=0 rejection (uncompressed)
            using var stateReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/state");
            stateReq.Headers.TryAddWithoutValidation("Accept-Encoding", "br;q=0, gzip;q=0");
            using var stateRes = await client.SendAsync(stateReq);
            Assert(stateRes.StatusCode == HttpStatusCode.OK,
                $"Expected 200 on authenticated /api/state, got {(int)stateRes.StatusCode}.");
            Assert(stateRes.Headers.TryGetValues("Referrer-Policy", out var refPol) && refPol.Contains("no-referrer"),
                "Expected Referrer-Policy: no-referrer.");
            Assert(stateRes.Headers.TryGetValues("X-Frame-Options", out var xfo) && xfo.Contains("DENY"),
                "Expected X-Frame-Options: DENY.");
            Assert(stateRes.Content.Headers.ContentEncoding.Count == 0,
                $"Expected uncompressed response when br;q=0, gzip;q=0 sent, got [{string.Join(",", stateRes.Content.Headers.ContentEncoding)}].");
            string stateJson = await stateRes.Content.ReadAsStringAsync();
            Assert(stateJson.Contains("\"bindings\":", StringComparison.Ordinal) &&
                   !stateJson.Contains("\"bindsVault\":", StringComparison.Ordinal) &&
                   !stateJson.Contains("\"spanshFactionsStatus\":", StringComparison.Ordinal),
                "GET /api/state must expose 'bindings' projection and omit removed desktop-only fields.");

            // Non-object JSON payloads ([], "str") on object-required mutating endpoints must return 400 and keep state untouched
            bool beforeAutoDeck = cfgSvc.Current.AutoContextDeck;
            foreach (string endpoint in new[] { "/api/radio", "/api/deck/auto-context", "/api/materials/wishlist/toggle", "/api/system-note" })
            {
                foreach (string badJson in new[] { "[]", "\"str\"" })
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}{endpoint}")
                    {
                        Content = new StringContent(badJson, Encoding.UTF8, "application/json")
                    };
                    req.Headers.Add("Origin", baseUrl);
                    using var res = await client.SendAsync(req);
                    Assert(res.StatusCode == HttpStatusCode.BadRequest,
                        $"Expected 400 BadRequest for {endpoint} with payload {badJson}, got {(int)res.StatusCode}.");
                }
            }
            Assert(cfgSvc.Current.AutoContextDeck == beforeAutoDeck,
                "AutoContextDeck should remain unchanged after rejected non-object JSON payloads.");

            // Oversized POST /login (> 4096 bytes) must return 413 Payload Too Large (not 500)
            var bigPayload = "code=" + new string('A', 5000);
            using var bigLoginReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/login")
            {
                Content = new StringContent(bigPayload, Encoding.UTF8, "application/x-www-form-urlencoded")
            };
            bigLoginReq.Headers.Add("Origin", baseUrl);
            using var bigLoginRes = await client.SendAsync(bigLoginReq);
            Assert(bigLoginRes.StatusCode == HttpStatusCode.RequestEntityTooLarge,
                $"Expected 413 RequestEntityTooLarge on oversized /login POST, got {(int)bigLoginRes.StatusCode}.");

            // Block 7 HTTP validation & cap regressions
            foreach (var badRadio in new[] { """{"action":"unknown"}""", """{"action":"volume"}""", """{"action":"sleep"}""" })
            {
                using var radioReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/radio")
                {
                    Content = new StringContent(badRadio, Encoding.UTF8, "application/json")
                };
                radioReq.Headers.Add("Origin", baseUrl);
                using var radioRes = await client.SendAsync(radioReq);
                Assert(radioRes.StatusCode == HttpStatusCode.BadRequest,
                    $"Expected 400 BadRequest on invalid /api/radio payload {badRadio}, got {(int)radioRes.StatusCode}.");
            }

            using var badPipsReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/pips/preset")
            {
                Content = new StringContent("{bad", Encoding.UTF8, "application/json")
            };
            badPipsReq.Headers.Add("Origin", baseUrl);
            using var badPipsRes = await client.SendAsync(badPipsReq);
            Assert(badPipsRes.StatusCode == HttpStatusCode.BadRequest,
                $"Expected 400 BadRequest on malformed JSON for /api/pips/preset, got {(int)badPipsRes.StatusCode}.");

            foreach (var badToggle in new[] { """{"id":"sample"}""", """{"id":"sample","enabled":"yes"}""" })
            {
                using var plgReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/plugins/toggle")
                {
                    Content = new StringContent(badToggle, Encoding.UTF8, "application/json")
                };
                plgReq.Headers.Add("Origin", baseUrl);
                using var plgRes = await client.SendAsync(plgReq);
                Assert(plgRes.StatusCode == HttpStatusCode.BadRequest,
                    $"Expected 400 BadRequest on non-boolean /api/plugins/toggle {badToggle}, got {(int)plgRes.StatusCode}.");
            }

            // /api/route-feeder/import accepts payloads > 4 KB (e.g. ~12 KB CSV) without 413 and RouteFeederService caps waypoints at MaxRouteWaypoints
            var csvLines = new StringBuilder("System Name,Distance\n");
            for (int i = 0; i < 320; i++)
                csvLines.Append("Col 285 Sector TestSystem-").Append(i).Append(",12.5\n");
            string largeCsvJson = JsonSerializer.Serialize(new { text = csvLines.ToString(), sourceName = "B7LargeCsv" });
            Assert(largeCsvJson.Length > 8192, $"Expected test CSV payload > 8 KB, got {largeCsvJson.Length} bytes.");
            using var importReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/route-feeder/import")
            {
                Content = new StringContent(largeCsvJson, Encoding.UTF8, "application/json")
            };
            importReq.Headers.Add("Origin", baseUrl);
            using var importRes = await client.SendAsync(importReq);
            Assert(importRes.StatusCode == HttpStatusCode.OK,
                $"Expected 200 OK on >4 KB /api/route-feeder/import, got {(int)importRes.StatusCode}.");
            var cappedRoutes = RouteFeederService.ParseRouteText(
                string.Join("\n", Enumerable.Range(0, RouteFeederService.MaxRouteWaypoints + 60).Select(i => $"B7-System-{i}")));
            Assert(cappedRoutes.Count == RouteFeederService.MaxRouteWaypoints,
                $"Expected RouteFeederService.ParseRouteText to cap at {RouteFeederService.MaxRouteWaypoints}, got {cappedRoutes.Count}.");

            // /api/obs-state handles NaN hull/fuel safely and /api/journal/events blocks invalid filename characters (NTFS ADS ':')
            var watcherState = webScope.Stack.Watcher.State;
            bool prevHasHull = watcherState.HasHullTelemetry;
            double prevHull = watcherState.HullHealth;
            double prevFuelMain = watcherState.FuelMain;
            double prevFuelMax = watcherState.FuelMax;
            try
            {
                watcherState.HasHullTelemetry = true;
                watcherState.HullHealth = double.NaN;
                watcherState.FuelMain = double.NaN;
                watcherState.FuelMax = 32;
                using var obsRes = await client.GetAsync($"{baseUrl}/api/obs-state");
                string obsJson = await obsRes.Content.ReadAsStringAsync();
                Assert(obsRes.StatusCode == HttpStatusCode.OK &&
                       obsJson.Contains("\"hullPercent\":-1", StringComparison.Ordinal) &&
                       obsJson.Contains("\"fuelPercent\":-1", StringComparison.Ordinal),
                    $"Expected finite -1 fallback in /api/obs-state for NaN telemetry, got {obsJson}.");
            }
            finally
            {
                watcherState.HasHullTelemetry = prevHasHull;
                watcherState.HullHealth = prevHull;
                watcherState.FuelMain = prevFuelMain;
                watcherState.FuelMax = prevFuelMax;
            }

            using var adsJournalRes = await client.GetAsync($"{baseUrl}/api/journal/events?file={Uri.EscapeDataString("Journal.2026:ads.log")}");
            Assert(adsJournalRes.StatusCode == HttpStatusCode.BadRequest,
                $"Expected 400 BadRequest for /api/journal/events with ':' ADS character, got {(int)adsJournalRes.StatusCode}.");

            // Block 8 regressions: privacy parity on /api/command, /api/journal/events, /api/session/ledger/export,
            // /api/state auxiliary panels, CreateSanitizedSnapshot caching, malformed JSON 400s, night-mode clamping,
            // afk-guardian non-numeric fuelThresholdPercent, CQC clamping, voice-macro update OOB, and discovery-card privacy.
            {
                var b8Privacy = new StreamerPrivacyService(cfgSvc);
                webServer.StreamerPrivacy = b8Privacy;
                using var b8Ledger = new SessionLedgerService(webScope.Stack.Hub, Path.Combine(tempDir, "b8-ledger.json"));
                webServer.SessionLedger = b8Ledger;
                using var b8Afk = new AfkGuardianService(webScope.Stack.Watcher, webScope.Stack.Hub, () => "en-GB");
                webServer.AfkGuardian = b8Afk;
                using var b8Cqc = new CqcTrackerService(Path.Combine(tempDir, "b8-cqc"), webScope.Stack.Watcher, webScope.Stack.Hub, () => "en-GB");
                webServer.CqcTracker = b8Cqc;

                using (var bountyDoc = JsonDocument.Parse("""{"event":"Bounty","TotalReward":500000,"VictimFaction":"Pirates"}"""))
                    webScope.Stack.Hub.Publish(new GameJournalEvent("Bounty", DateTimeOffset.UtcNow, bountyDoc.RootElement.Clone(), IsHistorical: false));

                string prevSys = watcherState.CurrentSystem;
                string prevCmdr = watcherState.CommanderName;
                var prevBodies = watcherState.ExplorationBodies;
                var prevBookmarks = cfgSvc.Current.SurfaceBookmarks?.ToList() ?? [];
                try
                {
                    watcherState.CurrentSystem = "B8SecretSystem";
                    watcherState.CommanderName = "CMDR B8Secret";
                    watcherState.ExplorationBodies =
                    [
                        new ExplorationBodyItem { BodyName = "B8SecretSystem 1", PlanetClass = "Earthlike body", Stations = ["B8SecretStation"] }
                    ];
                    lock (ConfigService.StateSyncRoot)
                    {
                        cfgSvc.Current.SurfaceBookmarks = [new SurfaceBookmarkItem { SystemName = "B8SecretSystem", BodyName = "B8SecretSystem 1", Label = "Base", Latitude = 1.0, Longitude = 2.0 }];
                        cfgSvc.Current.EnableInaraSync = true;
                    }
                    b8Privacy.SetPrivacy(enabled: true, scope: "global", hideLocation: true, hideCarrier: true, hideTargetsAndCmdr: true, hideCredits: true, redactAlertsAndTts: true);

                    // Cached sanitized snapshot returns exact same reference when inputs unchanged
                    var snap1 = b8Privacy.CreateSanitizedSnapshot(watcherState, "web");
                    var snap2 = b8Privacy.CreateSanitizedSnapshot(watcherState, "web");
                    Assert(ReferenceEquals(snap1, snap2) && snap1.ExplorationBodies[0].Stations.Count == 0,
                        "CreateSanitizedSnapshot must cache unchanged snapshots and strip body Stations when HideLocation is active.");

                    // POST /api/command must NOT leak raw ShipState
                    using (var b8CmdReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/command/LandingGearToggle"))
                    {
                        b8CmdReq.Headers.Add("Origin", baseUrl);
                        using var b8CmdRes = await client.SendAsync(b8CmdReq);
                        string b8CmdBody = await b8CmdRes.Content.ReadAsStringAsync();
                        Assert(b8CmdRes.StatusCode == HttpStatusCode.OK &&
                               !b8CmdBody.Contains("B8SecretSystem", StringComparison.OrdinalIgnoreCase) &&
                               !b8CmdBody.Contains("CMDR B8Secret", StringComparison.OrdinalIgnoreCase),
                            $"POST /api/command leaked raw telemetry under Streamer Privacy: {b8CmdBody}");
                    }

                    // GET /api/session/ledger/export redacts credits when HideCredits is ON
                    string ledgerCsv = await client.GetStringAsync($"{baseUrl}/api/session/ledger/export?format=csv");
                    string ledgerMd = await client.GetStringAsync($"{baseUrl}/api/session/ledger/export?format=md");
                    Assert(!ledgerCsv.Contains("500000", StringComparison.Ordinal) &&
                           !ledgerMd.Contains("500,000", StringComparison.Ordinal),
                        "GET /api/session/ledger/export must zero credits when HideCredits is active.");

                    // GET /api/state redacts auxiliary panels (surfaceBookmarks, inaraSystemUrl, systemMap stations)
                    string b8StateJson = await client.GetStringAsync($"{baseUrl}/api/state");
                    Assert(!b8StateJson.Contains("B8SecretSystem", StringComparison.OrdinalIgnoreCase) &&
                           !b8StateJson.Contains("B8SecretStation", StringComparison.OrdinalIgnoreCase) &&
                           !b8StateJson.Contains("CMDR B8Secret", StringComparison.OrdinalIgnoreCase),
                        "GET /api/state leaked sensitive tokens through auxiliary panels under Streamer Privacy.");

                    // POST /api/afk-guardian/control survives non-numeric fuelThresholdPercent & rejects malformed JSON
                    using (var badNumReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/afk-guardian/control"))
                    {
                        badNumReq.Headers.Add("Origin", baseUrl);
                        badNumReq.Content = new StringContent("""{"fuelThresholdPercent":"not-a-number"}""", Encoding.UTF8, "application/json");
                        using var badNumRes = await client.SendAsync(badNumReq);
                        Assert(badNumRes.StatusCode == HttpStatusCode.OK,
                            $"POST /api/afk-guardian/control must not 500 on non-numeric fuelThresholdPercent, got {(int)badNumRes.StatusCode}.");
                    }
                    using (var badJsonReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/afk-guardian/control"))
                    {
                        badJsonReq.Headers.Add("Origin", baseUrl);
                        badJsonReq.Content = new StringContent("{malformed", Encoding.UTF8, "application/json");
                        using var badJsonRes = await client.SendAsync(badJsonReq);
                        Assert(badJsonRes.StatusCode == HttpStatusCode.BadRequest,
                            $"POST /api/afk-guardian/control must reject malformed JSON with 400, got {(int)badJsonRes.StatusCode}.");
                    }

                    // POST /api/ui/night-mode clamps out-of-range hours and rejects malformed JSON
                    using (var nmReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/ui/night-mode"))
                    {
                        nmReq.Headers.Add("Origin", baseUrl);
                        nmReq.Content = new StringContent("""{"startHour":-50,"endHour":999}""", Encoding.UTF8, "application/json");
                        using var nmRes = await client.SendAsync(nmReq);
                        Assert(nmRes.StatusCode == HttpStatusCode.OK &&
                               cfgSvc.Current.NightModeStartHour == 0 &&
                               cfgSvc.Current.NightModeEndHour == 23,
                            $"POST /api/ui/night-mode must clamp hours to [0,23] (got {cfgSvc.Current.NightModeStartHour},{cfgSvc.Current.NightModeEndHour}).");
                    }
                    using (var nmBadReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/ui/night-mode"))
                    {
                        nmBadReq.Headers.Add("Origin", baseUrl);
                        nmBadReq.Content = new StringContent("{bad", Encoding.UTF8, "application/json");
                        using var nmBadRes = await client.SendAsync(nmBadReq);
                        Assert(nmBadRes.StatusCode == HttpStatusCode.BadRequest,
                            $"POST /api/ui/night-mode must reject malformed JSON with 400, got {(int)nmBadRes.StatusCode}.");
                    }

                    // POST /api/cqc/match clamps kills/deaths and bounds mode/map strings
                    using (var cqcReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/cqc/match"))
                    {
                        cqcReq.Headers.Add("Origin", baseUrl);
                        string longMode = new string('M', 120);
                        string longMap = new string('A', 200);
                        cqcReq.Content = new StringContent(
                            JsonSerializer.Serialize(new { mode = longMode, map = longMap, kills = 999999, deaths = -5, won = true }),
                            Encoding.UTF8,
                            "application/json");
                        using var cqcRes = await client.SendAsync(cqcReq);
                        Assert(cqcRes.StatusCode == HttpStatusCode.OK,
                            $"POST /api/cqc/match failed: {(int)cqcRes.StatusCode}.");
                        var m = b8Cqc.GetSnapshot("en-GB").RecentMatches[0];
                        Assert(m.Kills == 999 && m.Deaths == 0 && m.ModeName.Length == 48 && m.MapName.Length == 80,
                            $"POST /api/cqc/match did not clamp/bound fields (K={m.Kills}, D={m.Deaths}, modeLen={m.ModeName.Length}, mapLen={m.MapName.Length}).");
                    }

                    // POST /api/voice-macros action="update" with OOB index returns 400 without duplicating
                    int macroCountBefore;
                    lock (ConfigService.StateSyncRoot)
                        macroCountBefore = cfgSvc.Current.AiVoiceMacros?.Count ?? 0;
                    using (var vmReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/voice-macros"))
                    {
                        vmReq.Headers.Add("Origin", baseUrl);
                        vmReq.Content = new StringContent("""{"action":"update","index":99,"trigger":"oob test","steps":["LandingGearToggle"]}""", Encoding.UTF8, "application/json");
                        using var vmRes = await client.SendAsync(vmReq);
                        int macroCountAfter;
                        lock (ConfigService.StateSyncRoot)
                            macroCountAfter = cfgSvc.Current.AiVoiceMacros?.Count ?? 0;
                        Assert(vmRes.StatusCode == HttpStatusCode.BadRequest && macroCountAfter == macroCountBefore,
                            $"POST /api/voice-macros update with OOB index must return 400 without inserting (status={(int)vmRes.StatusCode}, before={macroCountBefore}, after={macroCountAfter}).");
                    }

                    // GET /api/screenshots/discovery-card/latest refuses unredacted card when privacy is active
                    using (var cardRes = await client.GetAsync($"{baseUrl}/api/screenshots/discovery-card/latest"))
                    {
                        Assert(cardRes.StatusCode == HttpStatusCode.NotFound,
                            $"Expected 404 for /api/screenshots/discovery-card/latest when no redacted card exists under active privacy, got {(int)cardRes.StatusCode}.");
                    }

                    // B8-P2.1 Spansh privacy gates when HideLocation is active
                    foreach (string locUrl in new[] { "/api/spansh/nearest?service=repair", "/api/spansh/bodies?query=Sol", "/api/spansh/carriers?service=repair" })
                    {
                        string locJson = await client.GetStringAsync($"{baseUrl}{locUrl}");
                        Assert(locJson.Contains("Privacy", StringComparison.OrdinalIgnoreCase),
                            $"Expected Streamer Privacy block on {locUrl}, got {locJson}");
                    }

                    // B8-P2.2 GET /api/obs-state returns fuelPercent == -1 when HasFuelTelemetry is false
                    bool b8ObsPrev = cfgSvc.Current.EnableObsOverlay;
                    bool b8ObsHasFuel = watcherState.HasFuelTelemetry;
                    double b8ObsFuelMax = watcherState.FuelMax;
                    double b8ObsFuelMain = watcherState.FuelMain;
                    try
                    {
                        lock (ConfigService.StateSyncRoot)
                            cfgSvc.Current.EnableObsOverlay = true;
                        watcherState.HasFuelTelemetry = false;
                        watcherState.FuelMax = 32;
                        watcherState.FuelMain = 0;
                        string obsJson = await client.GetStringAsync($"{baseUrl}/api/obs-state");
                        using var obsDoc = JsonDocument.Parse(obsJson);
                        Assert(obsDoc.RootElement.GetProperty("fuelPercent").GetInt32() == -1,
                            $"GET /api/obs-state must return fuelPercent=-1 when HasFuelTelemetry is false (body={obsJson}).");
                    }
                    finally
                    {
                        lock (ConfigService.StateSyncRoot)
                            cfgSvc.Current.EnableObsOverlay = b8ObsPrev;
                        watcherState.HasFuelTelemetry = b8ObsHasFuel;
                        watcherState.FuelMax = b8ObsFuelMax;
                        watcherState.FuelMain = b8ObsFuelMain;
                    }

                    // B8-P2.3 AX breakdown, GCZ, CQC & CarrierMarketMonitor privacy masking
                    using (var b8Ax = new AntiXenoTacticalService(webScope.Stack.Watcher, webScope.Stack.Hub, cfgSvc))
                    using (var b8Gcz = new GroundConflictZoneService(webScope.Stack.Watcher, webScope.Stack.Hub))
                    using (var b8CarrierOps = new CarrierOperationsAnalyticsService(cfgSvc, webScope.Stack.Watcher, webScope.Stack.Hub))
                    {
                        webServer.AntiXenoTactical = b8Ax;
                        webServer.GroundCz = b8Gcz;
                        webServer.CarrierAnalytics = b8CarrierOps;
                        try
                        {
                            using (var axBond = JsonDocument.Parse("""{"VictimFaction":"Thargoid","AwardingFaction":"$Faction_AX","Reward":8000000}"""))
                                webScope.Stack.Hub.Publish(new GameJournalEvent("FactionKillBond", DateTimeOffset.UtcNow, axBond.RootElement.Clone(), IsHistorical: false));
                            string axJson = await client.GetStringAsync($"{baseUrl}/api/tactical/ax");
                            Assert(axJson.Contains("\"credits\":0", StringComparison.Ordinal) &&
                                   !axJson.Contains("8,000,000", StringComparison.Ordinal) &&
                                   !axJson.Contains("8000000", StringComparison.Ordinal),
                                $"GET /api/tactical/ax leaked Breakdown credits under HideCredits: {axJson}");

                            using (var gczDeploy = JsonDocument.Parse("""{"StarSystem":"B8SecretSystem","Body":"B8SecretBase"}"""))
                                webScope.Stack.Hub.Publish(new GameJournalEvent("DropshipDeploy", DateTimeOffset.UtcNow, gczDeploy.RootElement.Clone(), IsHistorical: false));
                            using (var gczBond = JsonDocument.Parse("""{"Reward":95000}"""))
                                webScope.Stack.Hub.Publish(new GameJournalEvent("FactionKillBond", DateTimeOffset.UtcNow, gczBond.RootElement.Clone(), IsHistorical: false));
                            string gczJson = await client.GetStringAsync($"{baseUrl}/api/gcz/status");
                            Assert(!gczJson.Contains("95000", StringComparison.Ordinal) && !gczJson.Contains("95,000", StringComparison.Ordinal),
                                $"GET /api/gcz/status leaked bond credits under HideCredits: {gczJson}");

                            using (var cOrder = JsonDocument.Parse("""{"Commodity":"Tritium","PurchaseOrder":500,"Price":55000}"""))
                                webScope.Stack.Hub.Publish(new GameJournalEvent("CarrierTradeOrder", DateTimeOffset.UtcNow, cOrder.RootElement.Clone(), IsHistorical: false));
                            string carrierJson = await client.GetStringAsync($"{baseUrl}/api/carrier/analytics");
                            Assert(carrierJson.Contains("\"hasOrders\":false", StringComparison.Ordinal),
                                $"GET /api/carrier/analytics must hide marketMonitor when HideCarrier is active: {carrierJson}");
                        }
                        finally
                        {
                            webServer.AntiXenoTactical = null;
                            webServer.GroundCz = null;
                            webServer.CarrierAnalytics = null;
                        }
                    }

                    // B8-P2.4 FlightRecorder status masks ActiveFileName under HideLocation
                    using (var b8Rec = new FlightRecorderService(webScope.Stack.Watcher, webScope.Stack.Hub, Path.Combine(tempDir, "b8-rec")))
                    {
                        webServer.FlightRecorder = b8Rec;
                        try
                        {
                            var (started, _, _) = b8Rec.StartRecording();
                            Assert(started, "FlightRecorderService.StartRecording() must succeed in B8-P2.4 test.");
                            try
                            {
                                string recJson = await client.GetStringAsync($"{baseUrl}/api/recorder/status");
                                Assert(!recJson.Contains(".hudrec", StringComparison.OrdinalIgnoreCase) &&
                                       recJson.Contains(StreamerPrivacyService.RedactedTag, StringComparison.Ordinal),
                                    $"GET /api/recorder/status leaked ActiveFileName under HideLocation: {recJson}");
                            }
                            finally
                            {
                                b8Rec.StopRecording();
                            }
                        }
                        finally
                        {
                            webServer.FlightRecorder = null;
                        }
                    }

                    // B8-P2.5 Binds vault redacts absolute BackupDirectory paths on entries
                    string bindsSrcDir = Path.Combine(tempDir, "b8-binds-src");
                    Directory.CreateDirectory(bindsSrcDir);
                    File.WriteAllText(Path.Combine(bindsSrcDir, "Custom.4.1.binds"), "<Root PresetName=\"Custom\" />");
                    using (var b8Vault = new BindsProfileLauncherService(cfgSvc, webScope.Stack.Bindings, Path.Combine(tempDir, "b8-binds-vault")))
                    {
                        lock (ConfigService.StateSyncRoot)
                            cfgSvc.Current.BindingsFolderPath = bindsSrcDir;
                        b8Vault.CreateBackupIfChanged("b8test", force: true);
                        webServer.BindsLauncher = b8Vault;
                        try
                        {
                            string vaultJson = await client.GetStringAsync($"{baseUrl}/api/binds/vault");
                            Assert(!vaultJson.Contains(":\\\\", StringComparison.Ordinal),
                                $"GET /api/binds/vault leaked absolute local path: {vaultJson}");
                        }
                        finally
                        {
                            webServer.BindsLauncher = null;
                        }
                    }

                    // B8-P2.6 VoiceMacrosUpdated subscriber isolation on POST /api/voice-macros
                    int vmHits = 0;
                    Action badVm = () => throw new InvalidOperationException("BoomVm");
                    Action goodVm = () => vmHits++;
                    webServer.VoiceMacrosUpdated += badVm;
                    webServer.VoiceMacrosUpdated += goodVm;
                    try
                    {
                        using var vmOkReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/voice-macros")
                        {
                            Content = new StringContent("""{"action":"reset"}""", Encoding.UTF8, "application/json")
                        };
                        vmOkReq.Headers.Add("Origin", baseUrl);
                        using var vmOkRes = await client.SendAsync(vmOkReq);
                        Assert(vmOkRes.StatusCode == HttpStatusCode.OK && vmHits == 1,
                            $"VoiceMacrosUpdated must isolate throwing subscribers (status={(int)vmOkRes.StatusCode}, hits={vmHits}).");
                    }
                    finally
                    {
                        webServer.VoiceMacrosUpdated -= badVm;
                        webServer.VoiceMacrosUpdated -= goodVm;
                    }
                }
                finally
                {
                    b8Privacy.SetPrivacy(enabled: false);
                    watcherState.CurrentSystem = prevSys;
                    watcherState.CommanderName = prevCmdr;
                    watcherState.ExplorationBodies = prevBodies;
                    lock (ConfigService.StateSyncRoot)
                        cfgSvc.Current.SurfaceBookmarks = prevBookmarks;
                    webServer.StreamerPrivacy = null;
                    webServer.SessionLedger = null;
                    webServer.AfkGuardian = null;
                    webServer.CqcTracker = null;
                }
            }

            webServer.CockpitRadio = null;
            webServer.RouteFeeder = null;
            webServer.DeclarativePlugins = null;

            // Lifecycle idempotency: StartAsync (already started) -> RestartAsync -> StopAsync -> StopAsync -> Dispose -> Dispose
            await webServer.StartAsync();
            await webServer.RestartAsync();
            await webServer.StopAsync();
            await webServer.StopAsync();
            webServer.Dispose();
            webServer.Dispose();

            // 3. Static PWA, CSS & Web HUD JS hardening contract checks
            string repoRoot = FindRepoRoot();

            string swJs = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "sw.js"));
            Assert(swJs.Contains("url.origin !== self.location.origin", StringComparison.Ordinal),
                "Web/sw.js must reject cross-origin caching.");
            Assert(swJs.Contains("!resp.redirected", StringComparison.Ordinal) &&
                   swJs.Contains("no-store", StringComparison.Ordinal) &&
                   swJs.Contains("status: 503", StringComparison.Ordinal),
                "Web/sw.js must skip redirected/no-store responses and return 503 Response on offline miss.");

            string manifestJson = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "manifest.json"));
            Assert(!manifestJson.Contains("any maskable", StringComparison.Ordinal) &&
                   manifestJson.Contains("\"purpose\": \"any\"", StringComparison.Ordinal),
                "Web/manifest.json must declare purpose=\"any\" rather than combined \"any maskable\".");

            string stylesCss = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "styles.css"));
            Assert(!stylesCss.Contains("#33ffffff", StringComparison.OrdinalIgnoreCase),
                "Web/styles.css must not use invalid 8-digit hex #33ffffff.");
            Assert(stylesCss.Contains(".connection-badge.reconnectable", StringComparison.Ordinal) &&
                   stylesCss.Contains("min-height: 38px", StringComparison.Ordinal),
                "Web/styles.css must style .connection-badge.reconnectable with min-height: 38px.");

            string allWebJs = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "app.js")) + "\n" +
                string.Join("\n", WebServerService.JsModuleFiles.Select(f => ReadRepoPathCached(Path.Combine(repoRoot, "Web", "js", f))));
            Assert(allWebJs.Contains("function safeStorageGet(", StringComparison.Ordinal) &&
                   allWebJs.Contains("function safeStorageSet(", StringComparison.Ordinal) &&
                   allWebJs.Contains("function markWebWsBlocked(", StringComparison.Ordinal) &&
                   allWebJs.Contains("function safeHttpsUrl(", StringComparison.Ordinal) &&
                   allWebJs.Contains("function safeCsvCell(", StringComparison.Ordinal),
                "Web HUD JS modules must define hardened safeStorage*, markWebWsBlocked, safeHttpsUrl, and safeCsvCell helpers.");

            string renderCoreJs = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "js", "render-core.js"));
            Assert(!renderCoreJs.Contains("(t.IsMassacreTarget", StringComparison.Ordinal) &&
                   renderCoreJs.Contains("if (target.IsMassacreTarget)", StringComparison.Ordinal),
                "Web/js/render-core.js must read target.IsMassacreTarget instead of undefined t.IsMassacreTarget.");

            string opsImmersionJs = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "js", "ops-immersion.js"));
            int genIdx = opsImmersionJs.IndexOf("export async function generateWebLogbook", StringComparison.Ordinal);
            Assert(genIdx >= 0, "Could not locate generateWebLogbook in Web/js/ops-immersion.js.");
            int genEnd = opsImmersionJs.IndexOf("\nexport ", genIdx + 1, StringComparison.Ordinal);
            string genBody = genEnd > genIdx ? opsImmersionJs.Substring(genIdx, genEnd - genIdx) : opsImmersionJs.Substring(genIdx);
            Assert(genBody.Contains("const data = await postWebJson('/api/logbook/generate'", StringComparison.Ordinal) &&
                   !genBody.Contains("safeReadJson(", StringComparison.Ordinal),
                "Web/js/ops-immersion.js generateWebLogbook must not double-parse postWebJson output via safeReadJson.");

            string appJs = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "app.js"));
            Assert(appJs.Contains("IsPaused", StringComparison.Ordinal),
                "Web/app.js must check flightRecorder.IsPaused in replay-pause-toggle.");

            string avionicsMapsJs = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "js", "avionics-maps.js"));
            Assert(avionicsMapsJs.Contains("wp.X ?? wp.x", StringComparison.Ordinal),
                "Web/js/avionics-maps.js must accept PascalCase and camelCase Spansh route coordinates.");
        }

        // Block 8 Pass-2 re-audit regressions: privacy redaction across /api/state, checklist, AI, recorder, and astro summary
        {
            using var b8Scope = new TempTestDir("b8p2_privacy");
            var b8Cfg = CreateIsolatedConfig(b8Scope.Path);
            b8Cfg.Current.EnableAiCopilot = true;
            b8Cfg.Current.AiActiveProvider = "gemini";
            b8Cfg.Current.AiGeminiApiKey = "stub-key";
            b8Cfg.Current.AiSpeakReplies = false;
            b8Cfg.Current.StreamerPrivacyEnabled = true;
            b8Cfg.Current.StreamerPrivacyScope = "global";
            b8Cfg.Current.StreamerPrivacyHideLocation = true;
            b8Cfg.Current.StreamerPrivacyHideTargetsAndCmdr = true;
            b8Cfg.Current.StreamerPrivacyHideCredits = true;
            b8Cfg.Current.StreamerPrivacyRedactAlertsAndTts = true;

            var stubAi = new StubAiProviderClient
            {
                OnText = (_, _, _, _, _) => (true, "Dock at Sol right now.")
            };
            FlightChecklistService? checklist = null;
            FlightRecorderService? recorder = null;
            string checklistDir = Path.Combine(b8Scope.Path, "checklist");
            string recordingsDir = Path.Combine(b8Scope.Path, "recordings");
            Directory.CreateDirectory(checklistDir);
            Directory.CreateDirectory(recordingsDir);

            await using var b8Web = await TestWebServerScope.StartAsync(
                b8Cfg,
                accessMode: "local",
                providerClient: stubAi,
                attachWithStack: (stack, srv) =>
                {
                    srv.StreamerPrivacy = new StreamerPrivacyService(stack.Config);
                    checklist = new FlightChecklistService(stack.Watcher, stack.Hub, checklistDir);
                    recorder = new FlightRecorderService(stack.Watcher, stack.Hub, recordingsDir);
                    srv.FlightChecklist = checklist;
                    srv.FlightRecorder = recorder;
                });

            try
            {
                DateTimeOffset recentScan = DateTimeOffset.UtcNow.AddMinutes(-5);
                b8Web.Stack.Watcher.ApplyCapiEnrichment(s =>
                {
                    s.CurrentSystem = "Sol";
                    s.BodyName = "Sol";
                    s.Credits = 50_000_000;
                    s.ShipRebuyCost = 2_000_000;
                    s.LastLoadoutJson = """{"event":"Loadout","Ship":"anaconda","ShipName":"SecretShip","ShipIdent":"ABC-12","HullValue":100000000,"Rebuy":2000000,"Modules":[]}""";
                    s.ExplorationBodies =
                    [
                        new ExplorationBodyItem
                        {
                            BodyId = 10,
                            BodyName = "Earth",
                            PlanetClass = "Sudarsky class I gas giant",
                            RadiusMeters = 55_000_000.0,
                            Rings =
                            [
                                new ExplorationRingItem { Name = "A Ring", RingClass = "eRingClass_Metallic", InnerRadiusMeters = 70_000_000.0, OuterRadiusMeters = 140_000_000.0 }
                            ]
                        },
                        new ExplorationBodyItem
                        {
                            BodyId = 11,
                            ParentPlanetBodyId = 10,
                            Parents = [new ExplorationParentRef("Planet", 10)],
                            BodyName = "Moon",
                            PlanetClass = "Rocky body",
                            RadiusMeters = 1_200_000.0,
                            SemiMajorAxisMeters = 350_000_000.0,
                            OrbitalPeriodSeconds = 36_000.0,
                            OrbitalInclination = 14.0,
                            Periapsis = 10.0,
                            MeanAnomalyDegrees = 20.0,
                            Eccentricity = 0.01,
                            Landable = true,
                            ScanTimestampUtc = recentScan
                        },
                        new ExplorationBodyItem
                        {
                            BodyId = 12,
                            ParentPlanetBodyId = 10,
                            Parents = [new ExplorationParentRef("Planet", 10)],
                            BodyName = "Phobos",
                            PlanetClass = "Icy body",
                            RadiusMeters = 900_000.0,
                            SemiMajorAxisMeters = 420_000_000.0,
                            OrbitalPeriodSeconds = 40_000.0,
                            OrbitalInclination = 15.5,
                            Periapsis = 12.0,
                            MeanAnomalyDegrees = 21.0,
                            Eccentricity = 0.01,
                            Landable = false,
                            ScanTimestampUtc = recentScan
                        }
                    ];
                });

                string stateJson = await b8Web.Http.GetStringAsync($"{b8Web.BaseUrl}/api/state");
                using (var doc = JsonDocument.Parse(stateJson))
                {
                    var root = doc.RootElement;
                    Assert(root.TryGetProperty("loadoutLinks", out var ll) && ll.ValueKind == JsonValueKind.Null,
                        "/api/state must suppress loadoutLinks when HideTargetsAndCmdr or HideCredits is active.");

                    var rebuyItem = root.GetProperty("flightChecklist").GetProperty("Items").EnumerateArray()
                        .FirstOrDefault(i => i.GetProperty("Id").GetString() == "rebuy_ok");
                    Assert(rebuyItem.ValueKind == JsonValueKind.Object &&
                           rebuyItem.GetProperty("StatusDetail").GetString() == StreamerPrivacyService.RedactedTag,
                        "/api/state must redact flightChecklist rebuy_ok StatusDetail when HideCredits is active.");

                    var astro = root.GetProperty("astrophotography");
                    string astroSummary = astro.GetProperty("Summary").GetString() ?? "";
                    Assert(!astroSummary.Contains("Moon", StringComparison.OrdinalIgnoreCase) &&
                           !astroSummary.Contains("Phobos", StringComparison.OrdinalIgnoreCase) &&
                           !astroSummary.Contains("Earth", StringComparison.OrdinalIgnoreCase),
                        $"/api/state astrophotography.Summary must redact non-current body names under HideLocation (got '{astroSummary}').");
                }

                string clJson = await b8Web.Http.GetStringAsync($"{b8Web.BaseUrl}/api/checklist/state");
                Assert(clJson.Contains("\"[HIDDEN]\"", StringComparison.Ordinal) &&
                       !clJson.Contains("25.0x coverage", StringComparison.OrdinalIgnoreCase),
                    $"/api/checklist/state must redact rebuy_ok StatusDetail under HideCredits: {clJson}");

                using (var askReq = new HttpRequestMessage(HttpMethod.Post, $"{b8Web.BaseUrl}/api/ai/ask"))
                {
                    askReq.Headers.Add("Origin", b8Web.BaseUrl);
                    askReq.Content = new StringContent("""{"prompt":"where should I dock"}""", Encoding.UTF8, "application/json");
                    using var askRes = await b8Web.Http.SendAsync(askReq);
                    string askBody = await askRes.Content.ReadAsStringAsync();
                    Assert(askRes.StatusCode == HttpStatusCode.OK &&
                           askBody.Contains("[HIDDEN]", StringComparison.Ordinal) &&
                           !askBody.Contains("Sol", StringComparison.OrdinalIgnoreCase),
                        $"POST /api/ai/ask must redact reply text under Streamer Privacy: {askBody}");
                }

                using (var recStart = new HttpRequestMessage(HttpMethod.Post, $"{b8Web.BaseUrl}/api/recorder/record/toggle"))
                {
                    recStart.Headers.Add("Origin", b8Web.BaseUrl);
                    using var startRes = await b8Web.Http.SendAsync(recStart);
                    string startBody = await startRes.Content.ReadAsStringAsync();
                    Assert(startRes.StatusCode == HttpStatusCode.OK && !startBody.Contains("Sol", StringComparison.OrdinalIgnoreCase),
                        $"POST /api/recorder/record/toggle (start) must redact filename under HideLocation: {startBody}");
                }

                b8Web.Stack.Watcher.ApplyCapiEnrichment(s => { s.CurrentSystem = "Alpha Centauri"; s.BodyName = "Alpha Centauri"; });

                using (var recStop = new HttpRequestMessage(HttpMethod.Post, $"{b8Web.BaseUrl}/api/recorder/record/toggle"))
                {
                    recStop.Headers.Add("Origin", b8Web.BaseUrl);
                    using var stopRes = await b8Web.Http.SendAsync(recStop);
                    string stopBody = await stopRes.Content.ReadAsStringAsync();
                    Assert(stopRes.StatusCode == HttpStatusCode.OK &&
                           stopBody.Contains("[HIDDEN]", StringComparison.Ordinal) &&
                           !stopBody.Contains("Sol", StringComparison.OrdinalIgnoreCase),
                        $"POST /api/recorder/record/toggle (stop) must redact origin system in saved filename under HideLocation: {stopBody}");
                }

                // v1.1.0 B2: Strongly-typed WebFullStatePayload + WebSnapshotJsonContext byte-for-byte parity & benchmark
                b8Web.Stack.Watcher.ApplyCapiEnrichment(s =>
                {
                    s.CurrentSystem = "Colonia";
                    s.ShipType = "Anaconda";
                    s.RecentEvents =
                    [
                        new JournalEntryItem
                        {
                            Timestamp = "2026-12-27T10:00:00Z",
                            EventType = "FSDJump",
                            SummaryKey = "jump",
                            SummaryArguments = ["Colonia", 42, 123456789012L, 98.5, true, null]
                        }
                    ];
                    s.ExplorationBodies =
                    [
                        new ExplorationBodyItem
                        {
                            BodyName = "Colonia 1",
                            PlanetClass = "High metal content world",
                            DistanceFromArrivalLs = 123.4,
                            SurfaceGravity = 9.81,
                            EstimatedCredits = 150000
                        }
                    ];
                    s.ActiveMissions =
                    [
                        new MissionItem { Id = "1", Name = "Data Delivery", Expiry = DateTimeOffset.UtcNow.AddHours(12) }
                    ];
                });
                b8Web.Stack.Config.Current.StreamerPrivacyEnabled = false;
                b8Web.Stack.Alerts.NotifyPluginAlert("B2 Parity", "Test alert message");
                AppDiagnosticsLogger.Warn("B2Test", "Parity diagnostic issue");

                var typedPayload = b8Web.Server.BuildFullPayload();
                byte[] sourceGenBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                    typedPayload,
                    WebSnapshotJsonContext.Default.WebFullStatePayload);
                byte[] reflectionBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes<object>(typedPayload);
                Assert(sourceGenBytes.AsSpan().SequenceEqual(reflectionBytes),
                    $"WebSnapshotJsonContext output must match reflection byte-for-byte (sg={sourceGenBytes.Length} vs refl={reflectionBytes.Length}).");

                // Also verify camelCase HardwareTelemetrySnapshot parity on CoreJsonContext
                var hwDto = HardwareTelemetrySnapshotBuilder.Build(b8Web.Stack.Watcher.State, b8Web.Stack.Config.Current);
                byte[] hwSourceGen = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                    hwDto,
                    CoreJsonContext.Default.HardwareTelemetrySnapshot);
                byte[] hwReflection = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                    hwDto,
                    HttpClientHeaderDefaults.CamelCaseJsonOptions);
                Assert(hwSourceGen.AsSpan().SequenceEqual(hwReflection),
                    $"CoreJsonContext.HardwareTelemetrySnapshot output must match reflection CamelCaseJsonOptions byte-for-byte.");

                // Source-contract check: WebServer hot paths must use source-gen contexts (no untyped BuildFullPayload reflection).
                string snapshotSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "WebServer", "WebServerService.Snapshot.cs");
                string endpointsSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "WebServer", "WebServerService.Endpoints.cs");
                string hardwareEndpointsSrc = ReadRepoTextCached("HUDnopy.Core", "Services", "WebServer", "WebServerService.Endpoints.Hardware.cs");
                Assert(snapshotSrc.Contains("WebSnapshotJsonContext.Default.WebFullStatePayload", StringComparison.Ordinal) &&
                       snapshotSrc.Contains("CoreJsonContext.Default.HardwareTelemetrySnapshot", StringComparison.Ordinal) &&
                       snapshotSrc.Contains("PreSerializedJson.From(", StringComparison.Ordinal) &&
                       endpointsSrc.Contains("WebSnapshotJsonContext.Default.WebFullStatePayload", StringComparison.Ordinal) &&
                       hardwareEndpointsSrc.Contains("CoreJsonContext.Default.HardwareTelemetrySnapshot", StringComparison.Ordinal) &&
                       hardwareEndpointsSrc.Contains("CoreJsonContext.Default.HardwareCatalogResponse", StringComparison.Ordinal) &&
                       hardwareEndpointsSrc.Contains("CoreJsonContext.Default.HardwareActionResult", StringComparison.Ordinal) &&
                       !snapshotSrc.Contains("JsonSerializer.Serialize(writer, BuildFullPayload())", StringComparison.Ordinal) &&
                       !snapshotSrc.Contains("JsonSerializer.SerializeToUtf8Bytes(BuildFullPayload())", StringComparison.Ordinal),
                    "WebServer hot paths must serialize WebFullStatePayload and HardwareTelemetrySnapshot through source-gen contexts.");

                // Structural checks on PreSerializedJson sections and SummaryArguments primitive boxing.
                using (var fullDoc = System.Text.Json.JsonDocument.Parse(sourceGenBytes))
                {
                    var root = fullDoc.RootElement;
                    Assert(root.GetProperty("deckTabs").ValueKind == System.Text.Json.JsonValueKind.Array &&
                           root.GetProperty("deckTabs").GetArrayLength() > 0,
                        "Pre-serialized deckTabs must emit a non-empty JSON array.");
                    Assert(root.GetProperty("flightTranslations").ValueKind == System.Text.Json.JsonValueKind.Object &&
                           root.GetProperty("flightTranslations").EnumerateObject().Any(),
                        "Pre-serialized flightTranslations must emit a non-empty JSON object.");
                    Assert(root.GetProperty("operationsTranslations").ValueKind == System.Text.Json.JsonValueKind.Object &&
                           root.GetProperty("operationsTranslations").EnumerateObject().Any(),
                        "Pre-serialized operationsTranslations must emit a non-empty JSON object.");
                    Assert(root.GetProperty("engineeringCatalog").ValueKind == System.Text.Json.JsonValueKind.Array &&
                           root.GetProperty("engineeringCatalog").GetArrayLength() > 0 &&
                           root.GetProperty("engineeringCatalog")[0].TryGetProperty("Id", out _),
                        "Pre-serialized engineeringCatalog must emit PascalCase items.");
                    Assert(root.GetProperty("bindings").ValueKind == System.Text.Json.JsonValueKind.Array,
                        "Pre-serialized bindings must emit a JSON array.");
                    Assert(root.GetProperty("galnetArticles").ValueKind == System.Text.Json.JsonValueKind.Array,
                        "Pre-serialized galnetArticles must emit a JSON array.");
                    Assert(root.GetProperty("systemMap").ValueKind == System.Text.Json.JsonValueKind.Object &&
                           root.GetProperty("systemMap").TryGetProperty("nodes", out var mapNodes) &&
                           mapNodes.ValueKind == System.Text.Json.JsonValueKind.Array,
                        "Pre-serialized systemMap must emit a JSON object with camelCase nodes.");
                    Assert(root.GetProperty("loadoutLinks").ValueKind == System.Text.Json.JsonValueKind.Object &&
                           root.GetProperty("loadoutLinks").TryGetProperty("edsyUrl", out _) &&
                           root.GetProperty("loadoutLinks").TryGetProperty("coriolisUrl", out _),
                        "Pre-serialized loadoutLinks must emit a JSON object with edsyUrl and coriolisUrl when loadout JSON is present.");
                    foreach (string arrKey in new[] { "unifiedFactions", "unifiedStations", "unifiedOnFoot", "unifiedCarrierInventory", "activeSpanshRoute", "engineeringWishlist" })
                    {
                        Assert(root.GetProperty(arrKey).ValueKind == System.Text.Json.JsonValueKind.Array,
                            $"Pre-serialized '{arrKey}' must emit a JSON array.");
                    }
                    foreach (string objKey in new[] { "unlockRoadmap", "synthesisAdvisor", "storedModulesAnalysis", "passengerAdvisor" })
                    {
                        Assert(root.GetProperty(objKey).ValueKind == System.Text.Json.JsonValueKind.Object,
                            $"Pre-serialized '{objKey}' must emit a JSON object.");
                    }
                    var argsElem = root.GetProperty("state").GetProperty("RecentEvents")[0].GetProperty("SummaryArguments");
                    Assert(argsElem.ValueKind == System.Text.Json.JsonValueKind.Array &&
                           argsElem.GetArrayLength() == 6 &&
                           argsElem[0].GetString() == "Colonia" &&
                           argsElem[1].GetInt32() == 42 &&
                           argsElem[2].GetInt64() == 123456789012L &&
                           argsElem[4].GetBoolean() &&
                           argsElem[5].ValueKind == System.Text.Json.JsonValueKind.Null,
                        "RecentEvents[0].SummaryArguments primitive boxing round-trip must preserve exact values.");
                }

                // B2 cache-invalidation regressions: StarPos (SynthesisAdvisor), DockedStationType/Economy (UnifiedStations), Docked (StoredModules)
                b8Web.Stack.Watcher.ApplyCapiEnrichment(s =>
                {
                    s.MaterialsInventory =
                    [
                        new MaterialItem { Name = "carbon", DisplayName = "Carbon", Count = 10, Category = "Raw" },
                        new MaterialItem { Name = "vanadium", DisplayName = "Vanadium", Count = 10, Category = "Raw" },
                        new MaterialItem { Name = "germanium", DisplayName = "Germanium", Count = 10, Category = "Raw" }
                    ];
                    s.StarPos = [0.0, 0.0, 0.0];
                    s.RawFlags |= (uint)EliteStatusFlags.Docked;
                    s.StationName = "Jameson Memorial";
                    s.DockedStationType = "";
                    s.DockedStationEconomy = "";
                    s.StoredModules = [new StoredModuleItem { Name = "int_powerplant_size5_class5", DisplayName = "5A Power Plant", StarSystem = "Colonia", StationName = "Jameson Memorial" }];
                });
                byte[] invBeforeBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                    b8Web.Server.BuildFullPayload(), WebSnapshotJsonContext.Default.WebFullStatePayload);
                using (var d1 = System.Text.Json.JsonDocument.Parse(invBeforeBytes))
                {
                    Assert(!d1.RootElement.GetProperty("synthesisAdvisor").GetProperty("LowJumponiumEdgeWarning").GetBoolean(),
                        "Bubble StarPos with basic FSD injection must not trigger rim LowJumponiumEdgeWarning.");
                }
                b8Web.Stack.Watcher.ApplyCapiEnrichment(s =>
                {
                    s.StarPos = [0.0, 2000.0, 0.0];
                    s.DockedStationType = "Orbis";
                    s.DockedStationEconomy = "High Tech";
                    s.RawFlags &= ~(uint)EliteStatusFlags.Docked;
                });
                byte[] invAfterBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                    b8Web.Server.BuildFullPayload(), WebSnapshotJsonContext.Default.WebFullStatePayload);
                using (var d2 = System.Text.Json.JsonDocument.Parse(invAfterBytes))
                {
                    Assert(d2.RootElement.GetProperty("synthesisAdvisor").GetProperty("LowJumponiumEdgeWarning").GetBoolean(),
                        "SynthesisAdvisor cache must invalidate when StarPos enters low-density rim.");
                    string stationsRaw = d2.RootElement.GetProperty("unifiedStations").GetRawText();
                    Assert(stationsRaw.Contains("Orbis", StringComparison.Ordinal) &&
                           stationsRaw.Contains("High Tech", StringComparison.Ordinal),
                        $"UnifiedStations cache must invalidate on DockedStationType/Economy changes: {stationsRaw}");
                }

                // v1.1.0: GET /api/trade/rares/nearby unredacted proximity + Streamer Privacy anti-trilateration redaction
                b8Web.Stack.Watcher.ApplyCapiEnrichment(s =>
                {
                    s.CurrentSystem = "Lave";
                    s.StarPos = [75.75, 48.75, 70.75];
                });
                b8Web.Stack.Config.Current.StreamerPrivacyEnabled = false;
                string nearbyJson = await b8Web.Http.GetStringAsync($"{b8Web.BaseUrl}/api/trade/rares/nearby?maxLy=50&largePad=1&maxLs=5000");
                using (var nrDoc = JsonDocument.Parse(nearbyJson))
                {
                    var nrRoot = nrDoc.RootElement;
                    Assert(nrRoot.GetProperty("success").GetBoolean() &&
                           !nrRoot.GetProperty("redacted").GetBoolean() &&
                           nrRoot.GetProperty("usingLivePosition").GetBoolean() &&
                           nrRoot.GetProperty("referenceSystem").GetString() == "Lave" &&
                           nrRoot.GetProperty("items")[0].GetProperty("commodityName").GetString() == "Lavian Brandy",
                        $"GET /api/trade/rares/nearby must rank Lavian Brandy first from Lave: {nearbyJson}");
                }
                b8Web.Stack.Config.Current.StreamerPrivacyEnabled = true;
                b8Web.Stack.Config.Current.StreamerPrivacyScope = "global";
                b8Web.Stack.Config.Current.StreamerPrivacyHideLocation = true;
                string nearbyRedactedJson = await b8Web.Http.GetStringAsync($"{b8Web.BaseUrl}/api/trade/rares/nearby?maxLy=50");
                using (var nrRedactedDoc = JsonDocument.Parse(nearbyRedactedJson))
                {
                    var nrRedactedRoot = nrRedactedDoc.RootElement;
                    Assert(nrRedactedRoot.GetProperty("redacted").GetBoolean() &&
                           nrRedactedRoot.GetProperty("items").GetArrayLength() == 0 &&
                           nrRedactedRoot.GetProperty("referenceSystem").GetString() == StreamerPrivacyService.RedactedTag,
                        $"GET /api/trade/rares/nearby must redact distances/items under HideLocation: {nearbyRedactedJson}");
                }
                b8Web.Stack.Config.Current.StreamerPrivacyEnabled = false;

                // Negative maxLy/maxLs must keep safe defaults (not clamp to 0 = unlimited).
                string negParamsJson = await b8Web.Http.GetStringAsync($"{b8Web.BaseUrl}/api/trade/rares/nearby?maxLy=-10&maxLs=-5&q=Hutton");
                using (var negDoc = JsonDocument.Parse(negParamsJson))
                {
                    Assert(negDoc.RootElement.GetProperty("items").GetArrayLength() == 0,
                        $"Negative maxLy/maxLs must NOT expand search to unlimited (got: {negParamsJson}).");
                }

                // v1.2.0 M4: Web MFD offline voice endpoint validation (403 CSRF, 400 bad WAV, 413 oversized) & TTS clip privacy
                using (var csrfVoiceResp = await b8Web.Http.PostAsync(
                    $"{b8Web.BaseUrl}/api/ai/voice",
                    new ByteArrayContent("not-a-wav-file-at-all-01234567890123456789012345"u8.ToArray())))
                {
                    Assert(csrfVoiceResp.StatusCode == HttpStatusCode.Forbidden,
                        $"POST /api/ai/voice must enforce same-origin CSRF (got {(int)csrfVoiceResp.StatusCode}).");
                }
                using (var badWavReq = new HttpRequestMessage(HttpMethod.Post, $"{b8Web.BaseUrl}/api/ai/voice")
                {
                    Content = new ByteArrayContent("not-a-wav-file-at-all-01234567890123456789012345"u8.ToArray())
                })
                {
                    badWavReq.Headers.Add("Origin", b8Web.BaseUrl);
                    using var badWavResp = await b8Web.Http.SendAsync(badWavReq);
                    Assert(badWavResp.StatusCode == HttpStatusCode.BadRequest,
                        $"POST /api/ai/voice must return 400 on invalid WAV header (got {(int)badWavResp.StatusCode}).");
                }
                using (var hugeWavReq = new HttpRequestMessage(HttpMethod.Post, $"{b8Web.BaseUrl}/api/ai/voice")
                {
                    Content = new ByteArrayContent(new byte[(2 * 1024 * 1024) + 16])
                })
                {
                    hugeWavReq.Headers.Add("Origin", b8Web.BaseUrl);
                    try
                    {
                        using var hugeWavResp = await b8Web.Http.SendAsync(hugeWavReq);
                        Assert(hugeWavResp.StatusCode == HttpStatusCode.RequestEntityTooLarge,
                            $"POST /api/ai/voice must return 413 when payload exceeds 2 MiB (got {(int)hugeWavResp.StatusCode}).");
                    }
                    catch (HttpRequestException)
                    {
                        // Kestrel may reset the TCP connection immediately when rejecting an oversized Content-Length before reading the body.
                    }
                }
                using (var missingClipResp = await b8Web.Http.GetAsync($"{b8Web.BaseUrl}/api/audio/tts-clip/unknown_123"))
                {
                    Assert(missingClipResp.StatusCode == HttpStatusCode.NotFound,
                        $"GET /api/audio/tts-clip must return 404 for unknown ID (got {(int)missingClipResp.StatusCode}).");
                }
                byte[] dummyClip = new byte[128];
                "RIFF"u8.CopyTo(dummyClip);
                "WAVE"u8.CopyTo(dummyClip.AsSpan(8));
                string? storedClipId = b8Web.Server.StoreTtsClipAndBroadcast(dummyClip);
                Assert(!string.IsNullOrEmpty(storedClipId), "StoreTtsClipAndBroadcast must store valid WAV clip when privacy allows.");
                using (var clipResp = await b8Web.Http.GetAsync($"{b8Web.BaseUrl}/api/audio/tts-clip/{storedClipId}"))
                {
                    Assert(clipResp.StatusCode == HttpStatusCode.OK &&
                           clipResp.Content.Headers.ContentType?.MediaType == "audio/wav",
                        $"GET /api/audio/tts-clip/{storedClipId} must serve audio/wav (got {(int)clipResp.StatusCode}).");
                }
                using (var cspCheckResp = await b8Web.Http.GetAsync($"{b8Web.BaseUrl}/"))
                {
                    string csp = cspCheckResp.Headers.TryGetValues("Content-Security-Policy", out var vals) ? string.Join(" ", vals) : "";
                    Assert(csp.Contains("media-src 'self' https: blob:;", StringComparison.Ordinal),
                        $"Web HUD CSP must allow blob: in media-src for TTS mirror playback (got '{csp}').");
                }
                Assert(ReadRepoTextCached("HUDnopy.Core", "Services", "AiCopilot", "AiPromptBuilder.cs")
                           .Contains("WhisperModelId (tiny|base|small)", StringComparison.Ordinal),
                    "AiPromptBuilder system prompt must include small Whisper model.");
                b8Web.Stack.Config.Current.StreamerPrivacyEnabled = true;
                b8Web.Stack.Config.Current.StreamerPrivacyScope = "global";
                b8Web.Stack.Config.Current.StreamerPrivacyRedactAlertsAndTts = true;
                using (var redactedClipResp = await b8Web.Http.GetAsync($"{b8Web.BaseUrl}/api/audio/tts-clip/{storedClipId}"))
                {
                    Assert(redactedClipResp.StatusCode == HttpStatusCode.NotFound,
                        $"GET /api/audio/tts-clip must return 404 when RedactAlertsAndTts is active (got {(int)redactedClipResp.StatusCode}).");
                }
                b8Web.Stack.Config.Current.StreamerPrivacyEnabled = false;
            }
            finally
            {
                checklist?.Dispose();
                recorder?.Dispose();
            }
        }
    }

    private static void TestBlock8MainWindowAndPartialsHardening()
    {
        // 1. CockpitRadioService.SelectStation selects station without starting playback when stopped
        using var radioScope = new TempTestDir("b8_radio");
        {
            var radioCfg = new ConfigService(radioScope.Combine("radio-cfg.json"));
            using var radioSvc = new CockpitRadioService(radioCfg);
            bool selected = radioSvc.SelectStation("lave");
            var snap = radioSvc.GetStatus();
            Assert(selected && snap.StationId == "lave" && snap.StationName == "Lave Radio",
                $"Expected SelectStation(\"lave\") to update station cleanly, got selected={selected}, id={snap.StationId}.");
            Assert(!snap.IsPlaying && snap.SignalState == "standby",
                $"SelectStation must not initiate playback while stopped (IsPlaying={snap.IsPlaying}, SignalState={snap.SignalState}).");
            Assert(!radioSvc.SelectStation(null) && !radioSvc.SelectStation("nonexistent_station_xyz"),
                "SelectStation must return false for null or unknown station IDs.");
        }

        // 2. MainWindow.ResolveNextNavWaypoint returns next stop, null at destination (no wrap), and first non-current off-route
        var route = new List<RouteWaypoint>
        {
            new() { Index = 0, StarSystem = "Sol", IsCurrentSystem = true },
            new() { Index = 1, StarSystem = "Barnard's Star", IsCurrentSystem = false },
            new() { Index = 2, StarSystem = "Alpha Centauri", IsCurrentSystem = false }
        };
        Assert(MainWindow.ResolveNextNavWaypoint(route, 0)?.StarSystem == "Barnard's Star",
            "ResolveNextNavWaypoint(0) must return Barnard's Star.");
        Assert(MainWindow.ResolveNextNavWaypoint(route, 2) is null,
            "ResolveNextNavWaypoint at final waypoint must return null instead of wrapping to origin.");
        var offRoute = new List<RouteWaypoint>
        {
            new() { Index = 0, StarSystem = "Sol", IsCurrentSystem = false },
            new() { Index = 1, StarSystem = "Barnard's Star", IsCurrentSystem = false }
        };
        Assert(MainWindow.ResolveNextNavWaypoint(offRoute, -1)?.StarSystem == "Sol",
            "ResolveNextNavWaypoint off-route (-1) must return first non-current waypoint.");
        Assert(MainWindow.ResolveNextNavWaypoint(Array.Empty<RouteWaypoint>(), 0) is null,
            "ResolveNextNavWaypoint on empty route must return null.");

        // 3. MainWindow.UnwrapExplorationBody and UnwrapStationName unwrap wrapped view rows
        var rawBody = new ExplorationBodyItem { BodyName = "Sol 3", BodyId = 3 };
        var wrappedBody = new HUDnopy.Localization.ExplorationBodyView(
            rawBody, "6,371 km", "1.00 g", "288 K", "—", "—", "—", "—", "—", "—", "—", "—");
        Assert(ReferenceEquals(MainWindow.UnwrapExplorationBody(rawBody), rawBody) &&
               ReferenceEquals(MainWindow.UnwrapExplorationBody(wrappedBody), rawBody) &&
               MainWindow.UnwrapExplorationBody("other") is null,
            "UnwrapExplorationBody must unwrap both ExplorationBodyItem and ExplorationBodyView.");

        var spanshStation = new SpanshStationDisplay("Abraham Lincoln", "Coriolis", "Earth", "487 ls", "Sol Constitution Party");
        var unifiedStation = new UnifiedStationRow { Name = "Daedalus", Type = "Orbis", BodyName = "Mercury" };
        Assert(MainWindow.UnwrapStationName(spanshStation) == "Abraham Lincoln" &&
               MainWindow.UnwrapStationName(unifiedStation) == "Daedalus" &&
               MainWindow.UnwrapStationName(42) is null,
            "UnwrapStationName must support both SpanshStationDisplay and UnifiedStationRow.");

        // 4. MainWindow.ParseGlobalHotkey honors valid hotkeys, custom overlay fallback, and default fallback
        const uint ModAlt = 0x0001;
        const uint ModControl = 0x0002;
        const uint ModNoRepeat = 0x4000;
        var parsedOverlay = MainWindow.ParseGlobalHotkey("Ctrl+Alt+O");
        Assert(parsedOverlay == (ModControl | ModAlt | ModNoRepeat, (uint)'O'),
            $"Expected Ctrl+Alt+O, got mods=0x{parsedOverlay.Modifiers:X}, vk=0x{parsedOverlay.VirtualKey:X}.");
        var invalidWithOverlayFallback = MainWindow.ParseGlobalHotkey("???", "Ctrl+Alt+O");
        Assert(invalidWithOverlayFallback == (ModControl | ModAlt | ModNoRepeat, (uint)'O'),
            "Invalid hotkey with 'Ctrl+Alt+O' fallback must fall back to Ctrl+Alt+O.");
        var invalidDefaultFallback = MainWindow.ParseGlobalHotkey("???");
        Assert(invalidDefaultFallback == (ModControl | ModAlt | ModNoRepeat, (uint)'V'),
            "Invalid hotkey without explicit fallback must fall back to Ctrl+Alt+V.");

        // 5. MainWindow.IsValidMacroSequence accepts up to 32 clean steps and rejects empty/empty-step/control/oversized macros
        Assert(MainWindow.IsValidMacroSequence("LandingGearToggle, DELAY:150, ShipSpotLightToggle") &&
               MainWindow.IsValidMacroSequence("Seq:ToggleCargoScoop, DELAY:200"),
            "IsValidMacroSequence must accept valid single/multi-step and Seq:-prefixed macros.");
        Assert(!MainWindow.IsValidMacroSequence("") &&
               !MainWindow.IsValidMacroSequence("   ") &&
               !MainWindow.IsValidMacroSequence("LandingGearToggle, ") &&
               !MainWindow.IsValidMacroSequence("Bad\nStep") &&
               !MainWindow.IsValidMacroSequence(string.Join(", ", Enumerable.Repeat("F1", 33))),
            "IsValidMacroSequence must reject empty, trailing-comma, control-char, and >32-step macros.");

        // 6. SettingsView.xaml Block 8 zoom tick & Deck preview width contracts
        string repoRoot = FindRepoRoot();
        string settingsXaml = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "Views", "SettingsView.xaml"));
        Assert(settingsXaml.Contains("x:Name=\"SldDesktopFontScale\"", StringComparison.Ordinal) &&
               settingsXaml.Contains("TickFrequency=\"5\"", StringComparison.Ordinal),
            "SettingsView.xaml SldDesktopFontScale must use TickFrequency=\"5\" to match Ctrl+Wheel zoom.");
        Assert(settingsXaml.Contains("x:Name=\"DeckButtonPreviewBorder\"", StringComparison.Ordinal) &&
               settingsXaml.Contains("MinWidth=\"72\"", StringComparison.Ordinal),
            "SettingsView.xaml DeckButtonPreviewBorder must use MinWidth=\"72\" so compact button scales preview accurately.");

        // 7. RouteFeederService.LoadSpanshWaypoints preserves 3D coordinates, StarClass, and IsNeutron
        using var feederScope = new TempTestDir("b8_feeder");
        {
            var feederCfg = new ConfigService(feederScope.Combine("cfg.json"));
            feederCfg.Current.JournalFolderPath = feederScope.Path;
            var feederBindings = new BindingsService(feederCfg);
            using var feederInput = new InputSimulatorService(feederBindings, feederCfg);
            var feederHub = new GameEventHub();
            using var feederWatcher = new EliteFileWatcherService(feederCfg, feederInput, feederHub, autoStart: false);
            using var feeder = new RouteFeederService(feederCfg, feederWatcher, feederHub, feederScope.Combine("route-feeder.json"));
            var spanshSnap = feeder.LoadSpanshWaypoints(new[]
            {
                new SpanshRouteWaypoint(0, "Jackson's Lighthouse", "12.5 LY", "Neutron", true, false, 10.5, -20.25, 300.75, "N"),
                new SpanshRouteWaypoint(1, "Sol", "45.0 LY", "K2 V", false, false, 0.0, 0.0, 0.0, "K2 V")
            }, "Test Spansh");
            Assert(spanshSnap.Items.Count == 2 &&
                   spanshSnap.Items[0].IsNeutron &&
                   spanshSnap.Items[0].StarClass == "N" &&
                   spanshSnap.Items[0].X == 10.5 &&
                   spanshSnap.Items[0].Y == -20.25 &&
                   spanshSnap.Items[0].Z == 300.75,
                "RouteFeederService.LoadSpanshWaypoints must preserve IsNeutron, StarClass, and 3D coordinates.");
        }

        // 8. Companion ReloadFromDisk() across TacticalEncounterService, SessionLedgerService, and CommanderLogbookService
        using var reloadScope = new TempTestDir("b8_reload");
        {
            var reloadCfg = new ConfigService(reloadScope.Combine("cfg.json"));
            reloadCfg.Current.JournalFolderPath = reloadScope.Path;
            var reloadBindings = new BindingsService(reloadCfg);
            using var input1 = new InputSimulatorService(reloadBindings, reloadCfg);
            using var input2 = new InputSimulatorService(reloadBindings, reloadCfg);
            var hub1 = new GameEventHub();
            var hub2 = new GameEventHub();
            using var watcher1 = new EliteFileWatcherService(reloadCfg, input1, hub1, autoStart: false);
            using var watcher2 = new EliteFileWatcherService(reloadCfg, input2, hub2, autoStart: false);

            string encPath = reloadScope.Combine("encounters.json");
            using var enc1 = new TacticalEncounterService(hub1, watcher1, encPath);
            using (var enc2 = new TacticalEncounterService(hub2, watcher2, encPath))
            {
                Assert(enc2.SetWatchlistTag("CMDR RIVAL", "Hostile", "Test note"),
                    "TacticalEncounterService.SetWatchlistTag failed.");
            }
            enc1.ReloadFromDisk();
            Assert(enc1.Lookup("CMDR RIVAL")?.WatchlistTag == "Hostile",
                "TacticalEncounterService.ReloadFromDisk must load externally persisted encounters.");

            string ledgerPath = reloadScope.Combine("session-ledger.json");
            using var led1 = new SessionLedgerService(hub1, ledgerPath);
            using (var led2 = new SessionLedgerService(hub2, ledgerPath))
            {
                using var bountyDoc = JsonDocument.Parse("""{"Type":"Platinum"}""");
                hub2.Publish(new GameJournalEvent("MiningRefined", DateTimeOffset.UtcNow, bountyDoc.RootElement.Clone(), IsHistorical: false));
                Assert(led2.ArchiveAndResetSession(), "ArchiveAndResetSession should archive active session.");
            }
            led1.ReloadFromDisk();
            Assert(led1.GetSnapshot().RecentSessions.Count == 1,
                "SessionLedgerService.ReloadFromDisk must load externally archived sessions.");

            string lbJournal = reloadScope.Combine("Journal.2026-12-14T120000.01.log");
            File.WriteAllText(lbJournal,
                """{"timestamp":"2026-12-14T12:00:00Z","event":"Fileheader","part":1,"language":"English/UK","Odyssey":true}""" + "\n" +
                """{"timestamp":"2026-12-14T12:01:00Z","event":"LoadGame","Commander":"CmdrTest","FID":"F123456","Ship":"KraitMkII"}""" + "\n" +
                """{"timestamp":"2026-12-14T12:02:00Z","event":"FSDJump","StarSystem":"Sol","JumpDist":12.4}""" + "\n");
            string lbDir = reloadScope.Combine("logbook");
            var lb1 = new CommanderLogbookService(reloadCfg, watcher1, storageDirectoryOverride: lbDir);
            var lb2 = new CommanderLogbookService(reloadCfg, watcher2, storageDirectoryOverride: lbDir);
            var (lbOk, _, lbMsg) = lb2.GenerateEntryAsync("session", useAiNarrative: false).GetAwaiter().GetResult();
            Assert(lbOk, $"CommanderLogbookService.GenerateEntryAsync failed: {lbMsg}");
            lb1.ReloadFromDisk();
            Assert(lb1.GetEntries().Count == 1,
                "CommanderLogbookService.ReloadFromDisk must load externally generated logbook entries.");
        }

        // 9. Block 8 source & security contracts: DeckEditor lock order, no _hotkeyHwndSource disposal, TrySetClipboardText, catOperations alerts
        string deckEditorCs = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.DeckEditor.cs"));
        var deckLines = deckEditorCs.Split(["\r\n", "\n"], StringSplitOptions.None);
        for (int i = 0; i < deckLines.Length; i++)
        {
            if (deckLines[i].Contains("lock (DeckLayoutService.DeckTabsSyncRoot)", StringComparison.Ordinal))
            {
                Assert(i > 0 && deckLines[i - 1].Contains("lock (ConfigService.StateSyncRoot)", StringComparison.Ordinal),
                    $"MainWindow.DeckEditor.cs line {i + 1} acquires DeckTabsSyncRoot without preceding StateSyncRoot lock.");
            }
        }

        string mainWindowCs = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Desktop", "MainWindow.xaml.cs"));
        Assert(!mainWindowCs.Contains("_hotkeyHwndSource?.Dispose()", StringComparison.Ordinal),
            "MainWindow.xaml.cs must not dispose _hotkeyHwndSource directly because MainWindow owns the window HwndSource.");

        string uiRootDir = Path.Combine(repoRoot, "HUDnopy.Desktop", "UI");
        foreach (string csFile in Directory.EnumerateFiles(uiRootDir, "*.cs", SearchOption.AllDirectories))
        {
            string csText = File.ReadAllText(csFile);
            Assert(!csText.Contains("Clipboard.SetText(", StringComparison.Ordinal),
                $"UI file {Path.GetFileName(csFile)} must use TrySetClipboardText instead of raw Clipboard.SetText.");
        }

        string settingsAlertsCs = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.SettingsAndAlerts.cs"));
        Assert(settingsAlertsCs.Contains("\"bgs-watchlist-change\"", StringComparison.Ordinal) &&
               settingsAlertsCs.Contains("\"outfitting-match\"", StringComparison.Ordinal) &&
               settingsAlertsCs.Contains("\"rebuy-risk\"", StringComparison.Ordinal),
            "MainWindow.SettingsAndAlerts.cs catOperations must explicitly map bgs-watchlist-change, outfitting-match, and rebuy-risk.");

        // 10. Block 9 Web HUD regression & contract assertions
        string webRootDir = Path.Combine(repoRoot, "Web");
        string webIndexHtml = ReadRepoPathCached(Path.Combine(webRootDir, "index.html"));
        Assert(!webIndexHtml.Contains("#22FFFFFF", StringComparison.OrdinalIgnoreCase) &&
               !webIndexHtml.Contains("--hud-warn", StringComparison.Ordinal),
            "Web/index.html must not contain WPF hex #22FFFFFF or undefined --hud-warn CSS variable.");

        string webStylesCss = ReadRepoPathCached(Path.Combine(webRootDir, "styles.css"));
        Assert(webStylesCss.Contains("--hud-accent-dim:", StringComparison.Ordinal) &&
               !webStylesCss.Contains(".dashboard-summary", StringComparison.Ordinal),
            "Web/styles.css must define --hud-accent-dim and remove dead .dashboard-summary rules.");

        string webUtilsJs = ReadRepoPathCached(Path.Combine(webRootDir, "js", "utils.js"));
        Assert(webUtilsJs.Contains("createDocumentFragment", StringComparison.Ordinal) &&
               webUtilsJs.Contains("AbortController", StringComparison.Ordinal) &&
               webUtilsJs.Contains("navigateToTabSection", StringComparison.Ordinal) &&
               webUtilsJs.Contains("\\s*[=+\\-@]", StringComparison.Ordinal),
            "Web/js/utils.js must batch table rows with DocumentFragment, add AbortController timeout to postWebJson, expose navigateToTabSection, and guard leading whitespace/newlines in safeCsvCell.");

        string webWsJs = ReadRepoPathCached(Path.Combine(webRootDir, "js", "ws.js"));
        Assert(!webWsJs.Contains("unregisterLegacyServiceWorkers", StringComparison.Ordinal) &&
               webWsJs.Contains("lastWsMessageAt", StringComparison.Ordinal),
            "Web/js/ws.js must remove dead unregisterLegacyServiceWorkers and track lastWsMessageAt for stale socket recovery.");

        string webRenderCoreJs = ReadRepoPathCached(Path.Combine(webRootDir, "js", "render-core.js"));
        Assert(webRenderCoreJs.Contains("ShipCargoAmount", StringComparison.Ordinal) &&
               webRenderCoreJs.Contains("CarrierCargoAmount", StringComparison.Ordinal) &&
               !System.Text.RegularExpressions.Regex.IsMatch(webRenderCoreJs, @"\bm\.MissionId\b") &&
               !webRenderCoreJs.Contains("IsColonisationResource", StringComparison.Ordinal),
            "Web/js/render-core.js must compute Colonisation stock/net-to-buy from ShipCargoAmount/CarrierCargoAmount and avoid nonexistent m.MissionId / IsColonisationResource.");

        string webRenderExpJs = ReadRepoPathCached(Path.Combine(webRootDir, "js", "render-exploration.js"));
        Assert(webRenderExpJs.Contains("5.0", StringComparison.Ordinal) &&
               webRenderExpJs.Contains("Number.isFinite", StringComparison.Ordinal),
            "Web/js/render-exploration.js must align Jump Range Sandbox maxPerJump 5.0 fallback and finite guards with ShipAutonomyService.");

        string webAvionicsJs = ReadRepoPathCached(Path.Combine(webRootDir, "js", "avionics-maps.js"));
        Assert(!webAvionicsJs.Contains("rect.width || canvas.width", StringComparison.Ordinal) &&
               !webAvionicsJs.Contains("rect.height || canvas.height", StringComparison.Ordinal),
            "Web/js/avionics-maps.js must not fall back to canvas.width/canvas.height when sizing HiDPI canvases.");

        string webDetailPopupJs = ReadRepoPathCached(Path.Combine(webRootDir, "js", "detail-popup.js"));
        Assert(webDetailPopupJs.Contains("isRedactedValue", StringComparison.Ordinal) &&
               webDetailPopupJs.Contains("timeoutMs: 90000", StringComparison.Ordinal),
            "Web/js/detail-popup.js must suppress copy/Inara/intel for redacted values and use 90s timeout for COVAS follow-ups.");

        string webCovasJs = ReadRepoPathCached(Path.Combine(webRootDir, "js", "covas.js"));
        Assert(webCovasJs.Contains("timeoutMs: 90000", StringComparison.Ordinal),
            "Web/js/covas.js must use a 90s timeout for COVAS AI requests.");

        string webOpsJs = ReadRepoPathCached(Path.Combine(webRootDir, "js", "operations.js"));
        Assert(webOpsJs.Contains("1.4 * 1024 * 1024", StringComparison.Ordinal) &&
               webOpsJs.Contains("traderCategory", StringComparison.Ordinal),
            "Web/js/operations.js must cap raw CSV feeder uploads at 1.4 MB and map traderCategory for wishlist rows.");

        // 11. Block 10 Desktop MainWindow & StreamerPrivacy regression contracts
        string privacyCs = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Core", "Infrastructure", "StreamerPrivacyService.cs"));
        Assert(privacyCs.Contains("bCopy.SystemName = RedactedTag", StringComparison.Ordinal) &&
               privacyCs.Contains("bCopy.Rings[rIdx].Name", StringComparison.Ordinal),
            "StreamerPrivacyService.CreateSanitizedSnapshot must redact ExplorationBodyItem.SystemName and Ring names under HideLocation.");

        string locPartialCs = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.Localization.cs"));
        Assert(!locPartialCs.Contains("_overlayWindow.UpdateTelemetry(_fileWatcher.State", StringComparison.Ordinal),
            "MainWindow.Localization.cs must not pass raw _fileWatcher.State to _overlayWindow.UpdateTelemetry.");

        string overlayPartialCs = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.Overlay.cs"));
        Assert(!overlayPartialCs.Contains("_overlayWindow.UpdateTelemetry(_fileWatcher.State", StringComparison.Ordinal),
            "MainWindow.Overlay.cs must not pass raw _fileWatcher.State to _overlayWindow.UpdateTelemetry.");

        string detailInspectorCs = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.DetailInspector.cs"));
        Assert(detailInspectorCs.Contains("GetDesktopSanitizedState()", StringComparison.Ordinal) &&
               detailInspectorCs.Contains("StoredModuleRow", StringComparison.Ordinal) &&
               detailInspectorCs.Contains("_lastDetailCovasPrompt = prompt;", StringComparison.Ordinal),
            "MainWindow.DetailInspector.cs must use GetDesktopSanitizedState(), handle StoredModuleRow, and persist _lastDetailCovasPrompt.");

        string dashLayoutCs = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.DashboardLayout.cs"));
        Assert(dashLayoutCs.Contains("DashboardLayoutPreset = \"custom\"", StringComparison.Ordinal),
            "MainWindow.DashboardLayout.cs must switch DashboardLayoutPreset to \"custom\" on manual layout edits.");

        Assert(settingsAlertsCs.Contains("_hasActivePluginWidgets != prevHasWidgets", StringComparison.Ordinal) &&
               settingsAlertsCs.Contains("ship-integrity-wear", StringComparison.Ordinal) &&
               settingsAlertsCs.Contains("bulk-sales-tax", StringComparison.Ordinal),
            "MainWindow.SettingsAndAlerts.cs must guard RefreshPluginWidgetsUi relayout and classify ship-integrity-wear/bulk-sales-tax alerts.");

        string opsPartialCs = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.Operations.cs"));
        Assert(opsPartialCs.Contains("maskBody", StringComparison.Ordinal) &&
               opsPartialCs.Contains("UpdateCommsHubUi", StringComparison.Ordinal),
            "MainWindow.Operations.cs UpdateCommsHubUi must pass maskBody under privacy settings.");

        string expLoreCs = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.ExplorationAndLore.cs"));
        Assert(expLoreCs.Contains("Math.Round(ViewNavigation.SldJumpSandboxFuel.Value, 2)", StringComparison.Ordinal) &&
               !expLoreCs.Contains("\" AL\"", StringComparison.Ordinal) &&
               !expLoreCs.Contains("flight[\"lightYears\"]", StringComparison.Ordinal),
            "MainWindow.ExplorationAndLore.cs must round Jump Sandbox fuel to 2 decimals, avoid hardcoded \" AL\" units, and read \"lightYears\" from DashboardTranslations.");

        string spanshPartialCs = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.Spansh.cs"));
        Assert(!spanshPartialCs.Contains("fl[\"lightYears\"]", StringComparison.Ordinal) &&
               spanshPartialCs.Contains("DashboardTranslations.ForLanguage(lang)[\"lightYears\"]", StringComparison.Ordinal),
            "MainWindow.Spansh.cs must read \"lightYears\" from DashboardTranslations instead of FlightTranslations.");

        string diagAboutCs = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "MainWindow", "MainWindow.DiagnosticsAndAbout.cs"));
        Assert(diagAboutCs.Contains("dl.Sha256.Length > 16", StringComparison.Ordinal) &&
               diagAboutCs.Contains("_journalArchiverBusy", StringComparison.Ordinal),
            "MainWindow.DiagnosticsAndAbout.cs must guard dl.Sha256 slicing length and serialize journal archiver actions.");

        // 12. Block 11 Desktop UI Views, Windows, Controls, Platform & Theme Parity contracts
        string inputConstraintCs = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "Controls", "InputConstraint.cs"));
        Assert(inputConstraintCs.Contains("(!double.IsFinite(min) || iv >=", StringComparison.Ordinal) &&
               inputConstraintCs.Contains("(!double.IsFinite(max) || iv <=", StringComparison.Ordinal),
            "InputConstraint.cs Int validation must guard non-finite min/max bounds instead of casting NaN to long.");

        string discoveryRendererCs = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "Platform", "WpfDiscoveryCardRenderer.cs"));
        Assert(!discoveryRendererCs.Contains("appDispatcher.Invoke", StringComparison.Ordinal) &&
               !discoveryRendererCs.Contains("mutedBrush", StringComparison.Ordinal) &&
               discoveryRendererCs.Contains("Math.Min(3840.0 / srcW, 2160.0 / srcH)", StringComparison.Ordinal),
            "WpfDiscoveryCardRenderer.cs must render off-UI via STA thread, remove unused mutedBrush, and preserve aspect ratio when scaling.");

        string wizardCs = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "Windows", "FirstRunWizardWindow.cs"));
        Assert(wizardCs.Contains("using var cert = WebHttpsCertificate.LoadOrCreate", StringComparison.Ordinal) &&
               wizardCs.Contains("lock (ConfigService.StateSyncRoot)", StringComparison.Ordinal),
            "FirstRunWizardWindow.cs must dispose LoadOrCreate cert and lock ConfigService.StateSyncRoot in SaveAndClose.");

        string screenCapCs = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "Platform", "WindowsScreenCaptureProvider.cs"));
        Assert(screenCapCs.Contains("using var qualityParam = new System.Drawing.Imaging.EncoderParameter", StringComparison.Ordinal),
            "WindowsScreenCaptureProvider.cs must dispose EncoderParameter explicitly.");

        string overlayWindowCs = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "Windows", "HudOverlayWindow.cs"));
        Assert(overlayWindowCs.Contains("bool hideCredits = false", StringComparison.Ordinal) &&
               overlayWindowCs.Contains("double.IsFinite(s.FuelMain)", StringComparison.Ordinal) &&
               overlayWindowCs.Contains("lock (ConfigService.StateSyncRoot)", StringComparison.Ordinal),
            "HudOverlayWindow.cs must support hideCredits masking, guard FuelMain finiteness, and lock StateSyncRoot.");

        string routeMapCs = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "Controls", "RouteStarMapControl.cs"));
        Assert(!routeMapCs.Contains(" AL", StringComparison.Ordinal) &&
               !routeMapCs.Contains("_cachedDssaCount", StringComparison.Ordinal) &&
               !routeMapCs.Contains("ReferenceEquals(_navRoute, nextNav)", StringComparison.Ordinal),
            "RouteStarMapControl.cs must use LY units, remove dead _cachedDssaCount, and avoid ReferenceEquals on cloned snapshot lists.");

        Assert(spanshPartialCs.Contains("hideLocation ? Array.Empty<SpanshRouteWaypoint>() : _spanshRouteWaypoints", StringComparison.Ordinal),
            "MainWindow.Spansh.cs must suppress Spansh route waypoints on RouteStarMapControl when HideLocation is active.");

        string avionicsCs = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "Controls", "AvionicsVisualControls.cs"));
        Assert(!avionicsCs.Contains("route.Take(14)", StringComparison.Ordinal) &&
               avionicsCs.Contains("Math.Clamp(currentIdx - 2, 0, route.Count - 14)", StringComparison.Ordinal),
            "AvionicsVisualControls.cs RouteFlightStripControl must slide its 14-jump window around IsCurrentSystem.");

        string navViewXaml = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "Views", "NavigationView.xaml"));
        Assert(navViewXaml.Contains("PanningMode=\"HorizontalOnly\"", StringComparison.Ordinal),
            "NavigationView.xaml must set PanningMode=\"HorizontalOnly\" on the RouteFlightStrip ScrollViewer.");

        string settingsViewXaml = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "Views", "SettingsView.xaml"));
        Assert(settingsViewXaml.Contains("x:Name=\"TxtHeadTrackingPort\" Width=\"80\" MinHeight=\"38\" MaxLength=\"5\" local:InputConstraint.Mode=\"Int\"", StringComparison.Ordinal) &&
               settingsViewXaml.Contains("x:Name=\"TxtHeadTrackingYaw\" Width=\"62\" MinHeight=\"38\" MaxLength=\"2\" local:InputConstraint.Mode=\"Int\"", StringComparison.Ordinal) &&
               settingsViewXaml.Contains("x:Name=\"TxtHeadTrackingPitch\" Width=\"62\" MinHeight=\"38\" MaxLength=\"2\" local:InputConstraint.Mode=\"Int\"", StringComparison.Ordinal),
            "SettingsView.xaml must apply dark HUD theme styling and Int InputConstraint to TxtHeadTrackingPort/Yaw/Pitch.");

        string appXaml = ReadRepoPathCached(Path.Combine(repoRoot, "HUDnopy.Desktop", "App.xaml"));
        Assert(appXaml.Contains("<Setter Property=\"CaretBrush\" Value=\"{DynamicResource HudAccentBrush}\" />", StringComparison.Ordinal),
            "App.xaml implicit TextBox style must set CaretBrush to HudAccentBrush.");

        string viewsRootDir = Path.Combine(repoRoot, "HUDnopy.Desktop", "UI", "Views");
        foreach (string xamlFile in Directory.EnumerateFiles(viewsRootDir, "*.xaml"))
        {
            string xamlText = File.ReadAllText(xamlFile);
            Assert(!xamlText.Contains("#090C10", StringComparison.OrdinalIgnoreCase) &&
                   !xamlText.Contains("#0E131A", StringComparison.OrdinalIgnoreCase) &&
                   !xamlText.Contains("#131922", StringComparison.OrdinalIgnoreCase) &&
                   !xamlText.Contains("#080A0E", StringComparison.OrdinalIgnoreCase),
                $"View XAML {Path.GetFileName(xamlFile)} must use dynamic HUD theme brushes instead of hardcoded dark-slate hexes.");
        }

        // 13. Block 9 second-pass Web HUD contracts (B9-P2.1 .. B9-P2.8)
        string avionicsMapsJs = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "js", "avionics-maps.js"));
        Assert(avionicsMapsJs.Contains("planets.some(({ node: p }) => Number(p.semiMajorAxisMeters) > 0)", StringComparison.Ordinal) &&
               avionicsMapsJs.Contains("getComputedStyle(document.body).getPropertyValue('--hud-accent')", StringComparison.Ordinal) &&
               avionicsMapsJs.Contains("requestAnimationFrame(", StringComparison.Ordinal),
            "B9-P2.1: avionics-maps.js must destructure Orrery planets for semiMajorAxisMeters, read --hud-accent from body, and throttle heatmap resize.");

        string covasJs = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "js", "covas.js"));
        Assert(covasJs.Contains("scheduleWebAiHandsFreeRestart(600)", StringComparison.Ordinal) &&
               covasJs.Contains("scheduleWebAiHandsFreeRestart(250)", StringComparison.Ordinal),
            "B9-P2.2: covas.js must reschedule hands-free polling when busy and resume after replies finish.");

        string layoutEditorJs = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "js", "layout-editor.js"));
        Assert(layoutEditorJs.Contains("if (chipsAdded === 0)", StringComparison.Ordinal),
            "B9-P2.3: layout-editor.js must keep #webLayoutHiddenTray hidden when no visible user-hidden chips are rendered.");

        string utilsJs = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "js", "utils.js"));
        Assert(utilsJs.Contains("export function isRedactedValue(", StringComparison.Ordinal) &&
               utilsJs.Contains("if (isRedactedValue(sys)) return;", StringComparison.Ordinal) &&
               utilsJs.Contains("if (data.success === false || data.ok === false)", StringComparison.Ordinal),
            "B9-P2.4: utils.js must export isRedactedValue, guard openWebInaraCurrentSystem, and surface data.success === false in runWebTableQuery.");

        foreach (string jsPath in Directory.EnumerateFiles(Path.Combine(repoRoot, "Web", "js"), "*.js"))
        {
            if (string.Equals(Path.GetFileName(jsPath), "utils.js", StringComparison.OrdinalIgnoreCase))
                continue;
            string jsText = File.ReadAllText(jsPath);
            Assert(!jsText.Contains("navigator.clipboard", StringComparison.Ordinal),
                $"B9-P2.4: {Path.GetFileName(jsPath)} must delegate clipboard writes to copyWebQuickText in utils.js.");
        }

        string detailPopupJs = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "js", "detail-popup.js"));
        Assert(detailPopupJs.Contains("function getVisibleDashboardCardIds()", StringComparison.Ordinal) &&
               detailPopupJs.Contains("isRedactedValue(body.BodyName)", StringComparison.Ordinal) &&
               detailPopupJs.Contains("isRedactedValue(dest)", StringComparison.Ordinal),
            "B9-P2.5: detail-popup.js must step over visible DOM dashboard cards and guard contextual copy actions with isRedactedValue.");

        string renderOpsJs = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "js", "render-operations.js"));
        Assert(renderOpsJs.Contains("playWebAfkSirenBeep", StringComparison.Ordinal) &&
               renderOpsJs.Contains("triggerWebHaptic('warn')", StringComparison.Ordinal) &&
               !renderOpsJs.Contains("new AudioCtx()", StringComparison.Ordinal),
            "B9-P2.6: render-operations.js must reuse shared AFK siren and haptic helpers from audio-radio.js.");

        string renderCoreJs = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "js", "render-core.js"));
        Assert(renderCoreJs.Contains("rootStyle.removeProperty(v)", StringComparison.Ordinal) &&
               renderCoreJs.Contains("nightOn ? '#D93636'", StringComparison.Ordinal) &&
               !renderCoreJs.Contains("const noteCard = document.getElementById('webSystemNoteCard')", StringComparison.Ordinal) &&
               renderCoreJs.Contains("const prioPower = [0, 0, 0, 0, 0, 0];", StringComparison.Ordinal),
            "B9-P2.7: render-core.js must clear optional theme vars on reset, sync pwaThemeColor with Night Red Shift, drop dead noteCard toggle, and memoize shipModules power summary.");

        string indexHtml = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "index.html"));
        Assert(indexHtml.Contains("<button type=\"button\" class=\"pip-col\" data-action=\"send-cmd\" data-arg=\"IncreaseSystemsPower\">", StringComparison.Ordinal) &&
               indexHtml.Contains("<button type=\"button\" class=\"pip-col\" data-action=\"send-cmd\" data-arg=\"ResetPowerDistribution\">", StringComparison.Ordinal),
            "B9-P2.8: Web/index.html must use native <button type=\"button\" class=\"pip-col\"> elements for keyboard-accessible Pips controls.");

        // Block 9 pass-2 Web HUD contracts (B9-P3.1 .. B9-P3.5)
        Assert(indexHtml.Contains("<th data-translation-key=\"actionCol\">Share</th>", StringComparison.Ordinal) &&
               !indexHtml.Contains("<th>Share</th>", StringComparison.Ordinal),
            "B9-P3.1: Web/index.html Pioneer Finds action header must use data-translation-key=\"actionCol\".");

        string b9OpsJs = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "js", "operations.js"));
        Assert(b9OpsJs.Contains("isRedactedValue(targetStation)", StringComparison.Ordinal) &&
               b9OpsJs.Contains("fetchWithTimeout(", StringComparison.Ordinal) &&
               b9OpsJs.Contains("if (resp.status === 401)", StringComparison.Ordinal),
            "B9-P3.2: Web/js/operations.js must guard Galpedia Inara URL with isRedactedValue(targetStation) and use fetchWithTimeout with 401 redirects.");

        string b9ImmersionJs = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "js", "ops-immersion.js"));
        Assert(b9ImmersionJs.Contains("const res = await postWebJson('/api/vision/pioneer-clear', {});", StringComparison.Ordinal) &&
               b9ImmersionJs.Contains("if (res?.ok)", StringComparison.Ordinal) &&
               b9ImmersionJs.Contains("if (_cheatsheetAbort === ac) _cheatsheetAbort = null;", StringComparison.Ordinal) &&
               b9ImmersionJs.Contains("btn.setAttribute('aria-pressed', res.enabled ? 'true' : 'false');", StringComparison.Ordinal),
            "B9-P3.3: Web/js/ops-immersion.js must check res?.ok on pioneer clear, clear _cheatsheetAbort in finally, and update aria-pressed on privacy toggle.");

        Assert(detailPopupJs.Contains("let _routeIntelAbort = null;", StringComparison.Ordinal) &&
               detailPopupJs.Contains("if (_routeIntelAbort === ac) _routeIntelAbort = null;", StringComparison.Ordinal) &&
               detailPopupJs.Contains("if (r.status === 401)", StringComparison.Ordinal),
            "B9-P3.4: Web/js/detail-popup.js must abort stale _routeIntelAbort requests on navigation, close, and pagehide with 401 handling.");

        string b9RenderPanelsJs = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "js", "render-panels.js"));
        Assert(!renderCoreJs.Contains("Faltan las traducciones", StringComparison.Ordinal) &&
               !b9RenderPanelsJs.Contains("Falta la presentación", StringComparison.Ordinal),
            "B9-P3.5: Web/js/render-core.js and render-panels.js console.error messages must be in English.");

        // Block 9 pass-3 Web HUD audit fixes (B9-P4.1 .. B9-P4.6)
        string b9StateJs = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "js", "state.js"));
        string b9OpsTacticalJs = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "js", "ops-tactical.js"));
        Assert(b9StateJs.Contains("lastNearbyRareTriggerSig: ''", StringComparison.Ordinal) &&
               b9StateJs.Contains("nearbyRareRetryAfterMs: 0", StringComparison.Ordinal) &&
               !b9OpsTacticalJs.Contains("_lastNearbyRareTriggerSig", StringComparison.Ordinal) &&
               !renderCoreJs.Contains("_lastNearbyRareTriggerSig", StringComparison.Ordinal) &&
               b9OpsTacticalJs.Contains("state.nearbyRareRetryAfterMs = Date.now() + 15000;", StringComparison.Ordinal) &&
               b9OpsTacticalJs.Contains("if (!sys || isRedactedValue(sys)) return;", StringComparison.Ordinal) &&
               renderCoreJs.Contains("Date.now() >= (state.nearbyRareRetryAfterMs || 0)", StringComparison.Ordinal) &&
               renderCoreJs.Contains("formatDecimal(value || 0, digits, digits, false)", StringComparison.Ordinal) &&
               utilsJs.Contains("formatter.format(Number(value ?? 0))", StringComparison.Ordinal),
            "B9-P4.1: Nearby Rare Goods must declare state keys, back off on errors, guard redacted repair copy, and coerce surfaceNumber.");

        string b9OpsExplorationJs = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "js", "ops-exploration.js"));
        Assert(b9OpsJs.Contains("if (firstSys && !isRedactedValue(firstSys)) copyWebQuickText(firstSys, null, true);", StringComparison.Ordinal) &&
               b9OpsJs.Contains("if (action === 'copy' && sys && !isRedactedValue(sys))", StringComparison.Ordinal) &&
               b9OpsJs.Contains("const jBody = document.getElementById('journalTableBody');", StringComparison.Ordinal) &&
               b9OpsExplorationJs.Contains("if (!next || isRedactedValue(next)) return;", StringComparison.Ordinal) &&
               b9OpsExplorationJs.Contains("if (data.nextCandidate && !isRedactedValue(data.nextCandidate))", StringComparison.Ordinal),
            "B9-P4.2: Web operations and exploration clipboard copies must guard redacted values and null-guard journalTableBody.");

        Assert(b9RenderPanelsJs.Contains("function syncDeckButtonsById(", StringComparison.Ordinal) &&
               !b9RenderPanelsJs.Contains(".find(el => el.dataset.deckBtnId === targetBtnId)", StringComparison.Ordinal),
            "B9-P4.3: render-panels.js must synchronize all duplicate Control Deck button copies during RequireConfirmation.");

        Assert(detailPopupJs.Contains("function isWebCreditsHidden()", StringComparison.Ordinal) &&
               detailPopupJs.Contains("isWebCreditsHidden() ? '[HIDDEN]'", StringComparison.Ordinal),
            "B9-P4.4: detail-popup.js must mask credits as [HIDDEN] when Streamer Privacy HideCredits is active.");

        string b9UtilsJs = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "js", "utils.js"));
        Assert(b9ImmersionJs.Contains("let _trophiesBusy = false;", StringComparison.Ordinal) &&
               b9ImmersionJs.Contains("fetchWithTimeout('/api/career/trophies', {}, 60000)", StringComparison.Ordinal) &&
               !b9UtilsJs.Contains("tbody.innerHTML = items.map(rowBuilder).join('');", StringComparison.Ordinal),
            "B9-P4.5: analyzeWebTrophies must use timeout + reentrancy guard, and runWebTableQuery must drop dead tbody.innerHTML sink.");

        string b9AppJs = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "app.js"));
        string b9LayoutEditorJs = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "js", "layout-editor.js"));
        string b9AvionicsJs = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "js", "avionics-maps.js"));
        string b9StylesCss = ReadRepoPathCached(Path.Combine(repoRoot, "Web", "styles.css"));
        int telemetryPillRuleCount = System.Text.RegularExpressions.Regex.Matches(b9StylesCss, @"(?m)^  \.telemetry-pill\s*\{").Count;
        Assert(!b9AppJs.Contains("  refreshWebNearbyRareGoods();\r\n", StringComparison.Ordinal) &&
               !b9AppJs.Contains("  refreshWebNearbyRareGoods();\n", StringComparison.Ordinal) &&
               b9LayoutEditorJs.Contains("const orderedSet = new Set(orderedIds);", StringComparison.Ordinal) &&
               b9AvionicsJs.Contains("_lastGalaxyHeatmapRenderSig", StringComparison.Ordinal) &&
               telemetryPillRuleCount == 1,
            $"B9-P4.6: bootstrap() must skip premature rare-goods fetch, layout-editor must use Set(orderedIds), heatmap must memoize resizes, and .telemetry-pill must have 1 rule (found {telemetryPillRuleCount}).");

        // 14. Block 10 second-pass Desktop MainWindow contracts (B10-P2.1 .. B10-P2.10)
        string b10DesktopRoot = Path.Combine(repoRoot, "HUDnopy.Desktop");
        string b10MainWindowCs = ReadRepoPathCached(Path.Combine(b10DesktopRoot, "MainWindow.xaml.cs"));
        Assert(b10MainWindowCs.Contains("_groundCz.GetSnapshot(p.HideLocation, p.HideCredits)", StringComparison.Ordinal) &&
               b10MainWindowCs.Contains("_groundCz.GetSnapshot(privacy.HideLocation, privacy.HideCredits)", StringComparison.Ordinal) &&
               b10MainWindowCs.Contains("ApplyAntiXenoToUi();", StringComparison.Ordinal) &&
               b10MainWindowCs.Contains("CloseRowDetailOverlay();", StringComparison.Ordinal) &&
               (b10MainWindowCs.Contains("lock (ConfigService.StateSyncRoot)\r\n            _configService.Current.DesktopFontScalePercent = percent;", StringComparison.Ordinal) ||
                b10MainWindowCs.Contains("lock (ConfigService.StateSyncRoot)\n            _configService.Current.DesktopFontScalePercent = percent;", StringComparison.Ordinal)),
            "B10-P2.1: MainWindow.xaml.cs must pass HideCredits to Ground CZ, refresh Anti-Xeno and close RowDetailOverlay on privacy changes, and lock DesktopFontScalePercent.");

        string b10MainWindowXaml = ReadRepoPathCached(Path.Combine(b10DesktopRoot, "MainWindow.xaml"));
        foreach (string bannedHex in new[] { "#090C10", "#0E131A", "#131922", "#0A0D12", "#0A0E14", "#0D080A", "#05070A" })
        {
            Assert(!b10MainWindowXaml.Contains(bannedHex, StringComparison.OrdinalIgnoreCase),
                $"B10-P2.2: MainWindow.xaml must not contain hardcoded dark surface hex {bannedHex}; use dynamic HUD theme brushes.");
        }

        string b10SettingsAlertsCs = ReadRepoPathCached(Path.Combine(b10DesktopRoot, "UI", "MainWindow", "MainWindow.SettingsAndAlerts.cs"));
        Assert(b10SettingsAlertsCs.Contains("string displayTitle = shouldRedact ? _streamerPrivacy.RedactFreeText(alert.Title, rawState, \"desktop\") : alert.Title;", StringComparison.Ordinal) &&
               b10SettingsAlertsCs.Contains("_trayIcon?.ShowBalloonTip(displayTitle, displayMessage, TrayBalloonIcon.Warning);", StringComparison.Ordinal) &&
               b10SettingsAlertsCs.Contains("ApplyDesktopDashboardLayout();", StringComparison.Ordinal),
            "B10-P2.3: MainWindow.SettingsAndAlerts.cs must redact alert toasts and tray balloons under Streamer Privacy and reapply dashboard layout after profile import.");

        string b10DetailInspectorCs = ReadRepoPathCached(Path.Combine(b10DesktopRoot, "UI", "MainWindow", "MainWindow.DetailInspector.cs"));
        Assert(b10DetailInspectorCs.Contains("if (!IsRedactedText(mission.DestinationSystem))", StringComparison.Ordinal) &&
               b10DetailInspectorCs.Contains("GetInspectableDashboardCardIds()", StringComparison.Ordinal) &&
               b10DetailInspectorCs.Contains("_streamerPrivacy.RedactFreeText(al.Message, rawAlertState, \"desktop\")", StringComparison.Ordinal),
            "B10-P2.4: MainWindow.DetailInspector.cs must guard MissionItem copy, redact ActiveAlerts details, and step over visible dashboard cards dynamically.");

        string b10TacticalCs = ReadRepoPathCached(Path.Combine(b10DesktopRoot, "UI", "MainWindow", "MainWindow.TacticalAndUtilities.cs"));
        Assert(b10TacticalCs.Contains("_slfCrewTracker.GetSnapshot(_uiLanguage, hideCredits: hideCredits)", StringComparison.Ordinal) &&
               b10TacticalCs.Contains("hideCredits: hideCredits);", StringComparison.Ordinal) &&
               b10TacticalCs.Contains("_cqcTracker.GetSnapshot(_uiLanguage, hideCredits: hideCredits)", StringComparison.Ordinal) &&
               (b10TacticalCs.Contains("if (hideCarrier)\r\n            {\r\n                ViewNavigation.GridCarrierMarketOrders.ItemsSource = Array.Empty<CarrierOrderMonitorItem>();", StringComparison.Ordinal) ||
                b10TacticalCs.Contains("if (hideCarrier)\n            {\n                ViewNavigation.GridCarrierMarketOrders.ItemsSource = Array.Empty<CarrierOrderMonitorItem>();", StringComparison.Ordinal)),
            "B10-P2.5: MainWindow.TacticalAndUtilities.cs must pass hideCredits to SLF/PostMortem/CQC snapshots and hide carrier market orders under hideCarrier.");

        string b10OpsCs = ReadRepoPathCached(Path.Combine(b10DesktopRoot, "UI", "MainWindow", "MainWindow.Operations.cs"));
        Assert(b10OpsCs.Contains("_asteroidRespawns.GetSnapshot(language: _uiLanguage, hideSensitiveLocation: privacyHide)", StringComparison.Ordinal) &&
               (b10OpsCs.Contains("internal async void BtnQuickFlipFindArdent_Click(object sender, RoutedEventArgs e) =>\r\n        await RunUiAsync(", StringComparison.Ordinal) ||
                b10OpsCs.Contains("internal async void BtnQuickFlipFindArdent_Click(object sender, RoutedEventArgs e) =>\n        await RunUiAsync(", StringComparison.Ordinal)) &&
               (b10OpsCs.Contains("internal async void BtnBulkTaxFindArdent_Click(object sender, RoutedEventArgs e) =>\r\n        await RunUiAsync(", StringComparison.Ordinal) ||
                b10OpsCs.Contains("internal async void BtnBulkTaxFindArdent_Click(object sender, RoutedEventArgs e) =>\n        await RunUiAsync(", StringComparison.Ordinal)),
            "B10-P2.6: MainWindow.Operations.cs must pass hideSensitiveLocation to AsteroidRespawns and wrap QuickFlip/BulkTax Ardent clicks in RunUiAsync.");

        string b10SpanshCs = ReadRepoPathCached(Path.Combine(b10DesktopRoot, "UI", "MainWindow", "MainWindow.Spansh.cs"));
        Assert(b10SpanshCs.Contains("private bool IsGalpediaTargetRedacted(string? stationName)", StringComparison.Ordinal) &&
               b10SpanshCs.Contains("if (privacy.HideLocation)", StringComparison.Ordinal) &&
               (b10SpanshCs.Contains("internal void BtnSpeakGalpedia_Click(object sender, RoutedEventArgs e)\r\n    {\r\n        var entry = _galpedia.CurrentEntry;\r\n        if (entry is null || !entry.Found || string.IsNullOrWhiteSpace(entry.Summary) || IsGalpediaTargetRedacted(entry.StationName))", StringComparison.Ordinal) ||
                b10SpanshCs.Contains("internal void BtnSpeakGalpedia_Click(object sender, RoutedEventArgs e)\n    {\n        var entry = _galpedia.CurrentEntry;\n        if (entry is null || !entry.Found || string.IsNullOrWhiteSpace(entry.Summary) || IsGalpediaTargetRedacted(entry.StationName))", StringComparison.Ordinal)),
            "B10-P2.7: MainWindow.Spansh.cs must guard BtnSpeakGalpedia_Click with IsGalpediaTargetRedacted (HideLocation + HideCarrier).");

        string b10DeckEditorCs = ReadRepoPathCached(Path.Combine(b10DesktopRoot, "UI", "MainWindow", "MainWindow.DeckEditor.cs"));
        Assert(b10DeckEditorCs.Contains("{b.FormattedBind}:{b.Label}:{b.AccentHex}", StringComparison.Ordinal) &&
               !b10DeckEditorCs.Contains("DeckBindBadgeBgBrush", StringComparison.Ordinal),
            "B10-P2.8: MainWindow.DeckEditor.cs must include FormattedBind/Label/AccentHex in BuildDeckLiveSignature and use dynamic theme brushes for keybind badges.");

        string b10DashLayoutCs = ReadRepoPathCached(Path.Combine(b10DesktopRoot, "UI", "MainWindow", "MainWindow.DashboardLayout.cs"));
        Assert(!b10DashLayoutCs.Contains("FallbackLabel", StringComparison.Ordinal) &&
               b10DashLayoutCs.Contains("configured = _configService.Current.DashboardCardOrder?.ToList() ?? [];", StringComparison.Ordinal),
            "B10-P2.9: MainWindow.DashboardLayout.cs must remove dead FallbackLabel and lock ConfigService.StateSyncRoot when reading dashboard layout lists.");

        foreach (string mwPartial in Directory.EnumerateFiles(Path.Combine(b10DesktopRoot, "UI", "MainWindow"), "*.cs"))
        {
            string headerText = File.ReadAllText(mwPartial);
            Assert(headerText.Contains($"// File:        HUDnopy.Desktop/UI/MainWindow/{Path.GetFileName(mwPartial)}", StringComparison.Ordinal),
                $"B10-P2.10: {Path.GetFileName(mwPartial)} must use repo-relative File header 'HUDnopy.Desktop/UI/MainWindow/{Path.GetFileName(mwPartial)}'.");
        }

        // Block 10 pass-2 Desktop contracts (B10-P3.1 .. B10-P3.7)
        string b10IntegrationsCs = ReadRepoPathCached(Path.Combine(b10DesktopRoot, "UI", "MainWindow", "MainWindow.Integrations.cs"));
        Assert(!b10IntegrationsCs.Contains("generated[..6]", StringComparison.Ordinal) &&
               b10IntegrationsCs.Contains("RandomNumberGenerator.GetBytes(4)", StringComparison.Ordinal) &&
               b10IntegrationsCs.Contains("ApplyEdsmDiscoveryIntel(EdsmSystemDiscoveryIntel intel, bool allowSpeech = true)", StringComparison.Ordinal) &&
               b10IntegrationsCs.Contains("if (GetDesktopPrivacyFlags().HideLocation)", StringComparison.Ordinal) &&
               b10IntegrationsCs.Contains("if (GetDesktopPrivacyFlags().HideTargetsAndCmdr)", StringComparison.Ordinal),
            "B10-P3.1: MainWindow.Integrations.cs must generate independent Room ID bytes, gate EDSM discovery TTS with allowSpeech, and guard Ardent/Inara privacy.");

        string b10ExplorationCs = ReadRepoPathCached(Path.Combine(b10DesktopRoot, "UI", "MainWindow", "MainWindow.ExplorationAndLore.cs"));
        Assert(b10ExplorationCs.Contains("if (!_syncingSurfaceTargetUi && !GetDesktopPrivacyFlags().HideLocation)", StringComparison.Ordinal) &&
               b10ExplorationCs.Contains("Label = StreamerPrivacyService.RedactedTag,", StringComparison.Ordinal),
            "B10-P3.2: MainWindow.ExplorationAndLore.cs must not wipe planetary nav targets under HideLocation and must redact bookmark labels.");

        string b10DiscoveryRendererCs = ReadRepoPathCached(Path.Combine(b10DesktopRoot, "UI", "Platform", "WpfDiscoveryCardRenderer.cs"));
        Assert(b10DiscoveryRendererCs.Contains("Dispatcher.FromThread(Thread.CurrentThread)?.InvokeShutdown();", StringComparison.Ordinal),
            "B10-P3.3: WpfDiscoveryCardRenderer.cs must shut down throwaway STA Dispatcher in finally.");

        string b10SecretBoxCs = ReadRepoPathCached(Path.Combine(b10DesktopRoot, "UI", "Controls", "SecretInputBox.cs"));
        Assert(b10SecretBoxCs.Contains("IsVisibleChanged +=", StringComparison.Ordinal) &&
               b10SecretBoxCs.Contains("Unloaded +=", StringComparison.Ordinal) &&
               b10SecretBoxCs.Contains("string coerced = _textBox.Text ?? \"\";", StringComparison.Ordinal),
            "B10-P3.4: SecretInputBox.cs must reset IsRevealed on hide/unload and re-sync coerced text.");

        string b10NavViewXaml = ReadRepoPathCached(Path.Combine(b10DesktopRoot, "UI", "Views", "NavigationView.xaml"));
        string b10SettingsViewXaml = ReadRepoPathCached(Path.Combine(b10DesktopRoot, "UI", "Views", "SettingsView.xaml"));
        Assert(!b10NavViewXaml.Contains("#18FFFFFF", StringComparison.OrdinalIgnoreCase) &&
               !b10NavViewXaml.Contains("#18FF7100", StringComparison.OrdinalIgnoreCase) &&
               b10SettingsViewXaml.Contains("local:UiText.Key=\"obsWidgetShip\"", StringComparison.Ordinal) &&
               b10SettingsViewXaml.Contains("local:UiText.Key=\"obsWidgetRadio\"", StringComparison.Ordinal),
            "B10-P3.5: NavigationView.xaml must use dynamic brushes and SettingsView.xaml must localize OBS widget checkboxes.");

        Assert(b10DetailInspectorCs.Contains("or DataGridRow", StringComparison.Ordinal) &&
               b10DetailInspectorCs.Contains("Math.Max(0, state.NavRoute.Count - 1 - Math.Max(0, curRouteIdx))", StringComparison.Ordinal),
            "B10-P3.6: MainWindow.DetailInspector.cs must ignore DataGridRow clicks inside Dashboard cards and subtract current waypoint index for jumpsRemaining.");

        Assert(b10TacticalCs.Contains("EmergencyRescueService.BuildSnapshot(GetDesktopSanitizedState(), _canopyBreach.GetSnapshot(hideLoc))", StringComparison.Ordinal) &&
               b10TacticalCs.Contains("_fieldNotes.AddNote(text, hideSensitiveLocation: privacy.HideLocation)", StringComparison.Ordinal),
            "B10-P3.7: MainWindow.TacticalAndUtilities.cs must sanitize Fuel Rats / Hull Seals copy and pass hideSensitiveLocation to AddNote.");

        // Block 10 pass-3 Desktop privacy, locking, symlink & optimization fixes (B10-P4.1 .. B10-P4.6)
        var testPrivacyCfg = new StreamerPrivacySettings(true, "global", HideLocation: true, HideCarrier: true, HideTargetsAndCmdr: true, HideCredits: true, RedactAlertsAndTts: true);
        var testRawState = new ShipState { CurrentSystem = "Sol", ShipName = "Valkyrie" };
        var maskedIntegrity = StreamerPrivacyService.MaskShipIntegrity(
            new ShipIntegritySnapshot("k1", "Valkyrie", 80, 94, 0, 0, false, false, "Valkyrie integrity 80%", "", true, false, "Valkyrie paint guard"),
            testRawState, testPrivacyCfg, hideTargetsAndCmdr: true, "desktop");
        Assert(maskedIntegrity.ShipLabel == StreamerPrivacyService.RedactedTag &&
               !maskedIntegrity.StatusSummary.Contains("Valkyrie", StringComparison.OrdinalIgnoreCase) &&
               !maskedIntegrity.PaintGuardMessage.Contains("Valkyrie", StringComparison.OrdinalIgnoreCase),
            "B10-P4.1a: StreamerPrivacyService.MaskShipIntegrity must redact ship label and summaries.");

        var maskedChecklist = StreamerPrivacyService.MaskFlightChecklist(
            new FlightChecklistSnapshot("std", "Standard", 1, 2, 0, "Fuel",
            [
                new FlightChecklistItemSnapshot("rebuy_ok", "Rebuy OK", true, true, false, true, "12,500,000 CR"),
                new FlightChecklistItemSnapshot("fuel", "Fuel", true, false, false, false, "100%")
            ], "Ready"), hideCredits: true);
        Assert(maskedChecklist.Items[0].StatusDetail == StreamerPrivacyService.RedactedTag &&
               maskedChecklist.Items[1].StatusDetail == "100%",
            "B10-P4.1b: StreamerPrivacyService.MaskFlightChecklist must mask only rebuy_ok credit details.");

        var maskedRec = StreamerPrivacyService.MaskFlightRecorder(
            new FlightRecorderStatus(true, false, false, 1.0, 10, 0, 0, "Sol-2026.hrec", "Recording Sol-2026.hrec in Sol"),
            testRawState, testPrivacyCfg, hideLocation: true, "desktop");
        Assert(maskedRec.ActiveFileName == StreamerPrivacyService.RedactedTag &&
               !maskedRec.StatusText.Contains("Sol-2026.hrec", StringComparison.OrdinalIgnoreCase) &&
               !maskedRec.StatusText.Contains("Sol", StringComparison.OrdinalIgnoreCase),
            "B10-P4.1c: StreamerPrivacyService.MaskFlightRecorder must redact active filename and system references.");

        string b10TelemetryCs = ReadRepoPathCached(Path.Combine(b10DesktopRoot, "UI", "MainWindow", "MainWindow.Telemetry.cs"));
        Assert(b10TelemetryCs.Contains("_lastShipIntegrityHidden", StringComparison.Ordinal) &&
               b10TelemetryCs.Contains("StreamerPrivacyService.MaskShipIntegrity(", StringComparison.Ordinal) &&
               b10TelemetryCs.Contains("_lastChecklistHiddenCredits", StringComparison.Ordinal) &&
               b10TelemetryCs.Contains("StreamerPrivacyService.MaskFlightChecklist(", StringComparison.Ordinal) &&
               b10TelemetryCs.Contains("bool maskCred = hideCredits &&", StringComparison.Ordinal),
            "B10-P4.2: MainWindow.Telemetry.cs must mask ShipIntegrity, FlightChecklist, and CareerTrophies under Streamer Privacy.");

        string b10AiCs = ReadRepoPathCached(Path.Combine(b10DesktopRoot, "UI", "MainWindow", "MainWindow.AiCopilot.cs"));
        Assert(b10AiCs.Contains("bool hideVision = hideLocation || hideCredits;", StringComparison.Ordinal) &&
               b10AiCs.Contains("PriceCredits = hideCredits ? 0 : f.PriceCredits", StringComparison.Ordinal) &&
               b10AiCs.Contains("_streamerPrivacy.RedactFreeText(msg, _fileWatcher.State, \"desktop\")", StringComparison.Ordinal) &&
               b10SpanshCs.Contains("if (GetDesktopPrivacyFlags().HideLocation)", StringComparison.Ordinal) &&
               b10SettingsAlertsCs.Contains("StreamerPrivacyService.MaskFlightRecorder(", StringComparison.Ordinal),
            "B10-P4.3: AiCopilot, Spansh Boxel, and FlightRecorder UI must enforce Streamer Privacy redaction.");

        Assert(b10DetailInspectorCs.Contains("bool hideUnsoldCredits = GetDesktopPrivacyFlags().HideCredits;", StringComparison.Ordinal) &&
               b10DetailInspectorCs.Contains("privacy.HideCredits ? StreamerPrivacyService.RedactedTag", StringComparison.Ordinal),
            "B10-P4.4: MainWindow.DetailInspector.cs must mask unsold, commander, and session credits as [HIDDEN].");

        string b10OverlayCs = ReadRepoPathCached(Path.Combine(b10DesktopRoot, "UI", "MainWindow", "MainWindow.Overlay.cs"));
        Assert(b10DeckEditorCs.Contains("JournalEventHelpers.HasReparsePointInPath(dlg.FileName)", StringComparison.Ordinal) &&
               b10MainWindowCs.Contains("if (privacyNow.HideCredits && ViewActivity.GridCareerTrophies is not null)", StringComparison.Ordinal) &&
               b10MainWindowCs.Contains("RefreshFlightRecorderUi();", StringComparison.Ordinal) &&
               b10MainWindowCs.Contains("currentRoute.Count != s.NavRoute.Count", StringComparison.Ordinal) &&
               b10MainWindowCs.Contains("!privacy.HideLocation && !(privacy.HideCarrier && GalpediaService.IsFleetCarrierName(rawState.StationName))", StringComparison.Ordinal) &&
               b10OverlayCs.Contains("configuredHotkey = _configService.Current.OverlayToggleHotkey;", StringComparison.Ordinal),
            "B10-P4.5: DeckEditor must guard reparse points; MainWindow must optimize privacy/NavRoute checks; Overlay must lock config reads.");

        // 15. Block 11 second-pass Desktop UI views, windows, controls & platform contracts (B11-P2.1 .. B11-P2.6)
        string b11UiRoot = Path.Combine(b10DesktopRoot, "UI");
        string b11RouteMapCs = ReadRepoPathCached(Path.Combine(b11UiRoot, "Controls", "RouteStarMapControl.cs"));
        Assert(b11RouteMapCs.Contains("int nextHash = ComputeDataHash(_navRoute, _spanshRoute, _recentVisited, _dssa, _currentSystem, _useSpansh);", StringComparison.Ordinal) &&
               b11RouteMapCs.Contains("_projectedScratch.Sort(", StringComparison.Ordinal) &&
               b11RouteMapCs.Contains("_summaryText.SetResourceReference(TextBlock.ForegroundProperty, _cachedWarn ? \"HudDangerBrush\" : \"HudTextBrush\");", StringComparison.Ordinal) &&
               !b11RouteMapCs.Contains("LabelBrush", StringComparison.Ordinal) &&
               !b11RouteMapCs.Contains("WarnBrush", StringComparison.Ordinal),
            "B11-P2.1: RouteStarMapControl.cs must recompute data hash in SetSourceMode, sort in-place using _projectedScratch, and use dynamic theme brushes.");

        string b11SurfaceSiteCs = ReadRepoPathCached(Path.Combine(b11UiRoot, "Controls", "SurfaceSiteSchematicControl.cs"));
        Assert(b11SurfaceSiteCs.Contains("nodeLabel.SetResourceReference(TextBlock.ForegroundProperty, \"HudTextBrush\");", StringComparison.Ordinal) &&
               !b11SurfaceSiteCs.Contains("SolidColorBrush TextBrush", StringComparison.Ordinal),
            "B11-P2.2: SurfaceSiteSchematicControl.cs must use dynamic HudTextBrush for node labels instead of a hardcoded TextBrush.");

        foreach (var (viewFile, bannedHexes) in new[]
        {
            ("SettingsView.xaml", new[] { "#111722" }),
            ("NavigationView.xaml", new[] { "#0B1018", "#0A0E14", "#090D14", "#26FFFFFF" }),
            ("OperationsView.xaml", new[] { "#0A0E14", "#FFB020" })
        })
        {
            string viewText = ReadRepoPathCached(Path.Combine(b11UiRoot, "Views", viewFile));
            foreach (string bannedHex in bannedHexes)
            {
                Assert(!viewText.Contains(bannedHex, StringComparison.OrdinalIgnoreCase),
                    $"B11-P2.3: {viewFile} must not contain hardcoded dark surface/warning hex {bannedHex}; use dynamic HUD theme brushes.");
            }
        }

        string b11DiscoveryCs = ReadRepoPathCached(Path.Combine(b11UiRoot, "Platform", "WpfDiscoveryCardRenderer.cs"));
        string b11ScreenshotCs = ReadRepoPathCached(Path.Combine(b11UiRoot, "Platform", "WpfScreenshotImageConverter.cs"));
        Assert(b11DiscoveryCs.Contains("overlay.GravityG is double gravVal && double.IsFinite(gravVal)", StringComparison.Ordinal) &&
               b11DiscoveryCs.Contains("overlay.DistanceToSolLy is double solVal && double.IsFinite(solVal)", StringComparison.Ordinal) &&
               b11ScreenshotCs.Contains("m.Latitude is double lat && double.IsFinite(lat) && m.Longitude is double lon && double.IsFinite(lon)", StringComparison.Ordinal),
            "B11-P2.4: WpfDiscoveryCardRenderer and WpfScreenshotImageConverter must guard floating-point metadata with double.IsFinite.");

        string b11OverlayCs = ReadRepoPathCached(Path.Combine(b11UiRoot, "Windows", "HudOverlayWindow.cs"));
        Assert(b11OverlayCs.Contains("lock (ConfigService.StateSyncRoot)", StringComparison.Ordinal) &&
               b11OverlayCs.Contains("rawOpacity = _configService.Current.OverlayOpacity;", StringComparison.Ordinal) &&
               b11OverlayCs.Contains("fontScalePercent = cfg.OverlayFontScalePercent;", StringComparison.Ordinal),
            "B11-P2.5: HudOverlayWindow.cs must lock ConfigService.StateSyncRoot when reading Overlay preferences.");

        foreach (string sub in new[] { "Windows", "Platform" })
        {
            foreach (string csPath in Directory.EnumerateFiles(Path.Combine(b11UiRoot, sub), "*.cs"))
            {
                string fileName = Path.GetFileName(csPath);
                string headerText = File.ReadAllText(csPath);
                Assert(headerText.Contains($"// File:        HUDnopy.Desktop/UI/{sub}/{fileName}", StringComparison.Ordinal),
                    $"B11-P2.6: {sub}/{fileName} must use repo-relative File header 'HUDnopy.Desktop/UI/{sub}/{fileName}'.");
            }
        }

        // 16. Block 11 pass-3 fixes: symlink/empty-path guards, synchronized window ctors, centralized avionics theme hooks, cached CultureInfo (B11-P3.1 .. B11-P3.4)
        Assert(b11DiscoveryCs.Contains("Output discovery card path is empty.", StringComparison.Ordinal) &&
               b11DiscoveryCs.Contains("JournalEventHelpers.HasReparsePointInPath(sourceImagePath)", StringComparison.Ordinal) &&
               b11DiscoveryCs.Contains("JournalEventHelpers.HasReparsePointInPath(outputPngPath)", StringComparison.Ordinal) &&
               b11DiscoveryCs.Contains("FileMode.CreateNew", StringComparison.Ordinal) &&
               b11DiscoveryCs.Contains("private static readonly SolidColorBrush BannerBgBrush", StringComparison.Ordinal) &&
               b11DiscoveryCs.Contains("private static readonly SolidColorBrush BannerTextBrush", StringComparison.Ordinal) &&
               b11DiscoveryCs.Contains("private static readonly Typeface TitleTypeface", StringComparison.Ordinal) &&
               b11DiscoveryCs.Contains("private static readonly Typeface SubtitleTypeface", StringComparison.Ordinal) &&
               b11ScreenshotCs.Contains("Output screenshot path is empty.", StringComparison.Ordinal) &&
               b11ScreenshotCs.Contains("JournalEventHelpers.HasReparsePointInPath(sourceBmpPath)", StringComparison.Ordinal) &&
               b11ScreenshotCs.Contains("JournalEventHelpers.HasReparsePointInPath(targetPath)", StringComparison.Ordinal) &&
               b11ScreenshotCs.Contains("FileMode.CreateNew", StringComparison.Ordinal),
            "B11-P3.1: WpfDiscoveryCardRenderer and WpfScreenshotImageConverter must validate empty paths, reject reparse points across the full ancestor chain, write temp files with FileMode.CreateNew, and cache frozen static card resources.");

        string b11OverlayCtor = b11OverlayCs[b11OverlayCs.IndexOf("public HudOverlayWindow(", StringComparison.Ordinal)..b11OverlayCs.IndexOf("_txtHeader = new TextBlock", StringComparison.Ordinal)];
        string b11WizardCs = ReadRepoPathCached(Path.Combine(b11UiRoot, "Windows", "FirstRunWizardWindow.cs"));
        string b11WizardCtor = b11WizardCs[b11WizardCs.IndexOf("public FirstRunWizardWindow(", StringComparison.Ordinal)..b11WizardCs.IndexOf("private void ShowStep(", StringComparison.Ordinal)];
        Assert(b11OverlayCtor.Contains("lock (ConfigService.StateSyncRoot)", StringComparison.Ordinal) &&
               b11OverlayCtor.Split("configService.Current").Length == 2 &&
               b11WizardCtor.Contains("lock (ConfigService.StateSyncRoot)", StringComparison.Ordinal) &&
               b11WizardCtor.Split("_configService.Current").Length == 2,
            "B11-P3.2: HudOverlayWindow and FirstRunWizardWindow constructors must snapshot configService.Current once inside lock (ConfigService.StateSyncRoot).");

        string b11AvionicsCs = ReadRepoPathCached(Path.Combine(b11UiRoot, "Controls", "AvionicsVisualControls.cs"));
        int registerHookCalls = b11AvionicsCs.Split("AvionicsBrushHelper.RegisterThemeHooks(this,").Length - 1;
        Assert(b11AvionicsCs.Contains("public static void RegisterThemeHooks(FrameworkElement element, Action onThemeChanged)", StringComparison.Ordinal) &&
               b11AvionicsCs.Contains("\"HudAccentBrush\"", StringComparison.Ordinal) &&
               b11AvionicsCs.Contains("\"HudSecondaryBrush\"", StringComparison.Ordinal) &&
               b11AvionicsCs.Contains("\"HudOkBrush\"", StringComparison.Ordinal) &&
               b11AvionicsCs.Contains("\"HudDangerBrush\"", StringComparison.Ordinal) &&
               b11AvionicsCs.Contains("\"HudMutedBrush\"", StringComparison.Ordinal) &&
               b11AvionicsCs.Contains("\"HudTextBrush\"", StringComparison.Ordinal) &&
               b11AvionicsCs.Contains("\"HudBgBrush\"", StringComparison.Ordinal) &&
               registerHookCalls == 7 &&
               !b11AvionicsCs.Contains("AccentBrushHookProperty", StringComparison.Ordinal),
            $"B11-P3.3: AvionicsVisualControls.cs must centralize all 7 theme brush hooks via AvionicsBrushHelper.RegisterThemeHooks and wire all 7 controls (found {registerHookCalls}).");

        string b11ConvertersCs = ReadRepoPathCached(Path.Combine(b11UiRoot, "Converters", "LocalizationConverters.cs"));
        Assert(b11ConvertersCs.Contains("LanguageCatalog.GetCulture(language)", StringComparison.Ordinal) &&
               !b11ConvertersCs.Contains("CultureInfo.GetCultureInfo(", StringComparison.Ordinal),
            "B11-P3.4: LocalizationConverters.cs must reuse LanguageCatalog.GetCulture(language) instead of CultureInfo.GetCultureInfo.");
    }
}
