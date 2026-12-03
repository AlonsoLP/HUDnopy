// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Tests/ResilienceAndSecurityTests.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Mature .NET test patterns inspired by EDDiscovery, EDDI, Jellyfin,
//              and PowerToys: deterministic fuzzing, property-based invariants,
//              WebSocket/EventHub concurrency stress, EDDN sanitization & dedup,
//              and LAN authentication / rate-limiting / security-header tests.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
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
using HUDnopy.Localization;
using HUDnopy.Models;
using HUDnopy.Services;
using HUDnopy.Services.Integrations;
using NAudio.Wave;

namespace HUDnopy.Tests;

internal static partial class Program
{
    private static void TestDeterministicFuzzingAndCorruptionResilience()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_fuzz_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // 1. Corrupt/truncated/wrong-type Journal lines mixed with a valid final event
            string journalPath = Path.Combine(tempDir, "Journal.2026-11-22T020000.01.log");
            File.WriteAllLines(journalPath,
            [
                "",
                "   ",
                "{truncated json without closing brace",
                "NOT_JSON_AT_ALL_!@#$%^&*()",
                """{"event":12345,"timestamp":null}""",
                """{"timestamp":"2026-11-22T02:00:00Z","event":"LoadGame","Commander":null,"FuelLevel":"nan","FuelCapacity":-5,"Credits":"oops"}""",
                """{"timestamp":"2026-11-22T02:00:01Z","event":"Location","StarSystem":null,"StarPos":"not-an-array","Docked":"maybe"}""",
                """{"timestamp":"2026-11-22T02:00:02Z","event":"DockingGranted","LandingPad":-999,"StationName":12345}""",
                """{"timestamp":"2026-11-22T02:00:03Z","event":"Scan","BodyName":null,"DistanceFromArrivalLS":"inf","WasDiscovered":"yes"}""",
                """{"timestamp":"2026-11-22T02:00:04Z","event":"FSDJump","StarSystem":"Beagle Point","StarPos":[-1111.56,-134.22,65269.75],"JumpDist":64.2}"""
            ]);

            // Corrupt Status.json and Cargo.json must not crash watcher
            File.WriteAllText(Path.Combine(tempDir, "Status.json"), "{ \"Flags\": \"broken\", ");
            File.WriteAllText(Path.Combine(tempDir, "Cargo.json"), "[]");

            var cfgSvc = new ConfigService(Path.Combine(tempDir, "config.json"));
            cfgSvc.Current.JournalFolderPath = tempDir;
            cfgSvc.Current.CaptureUnhandledEvents = false;
            cfgSvc.Current.EnableEdsmSync = false;
            var bindings = new BindingsService(cfgSvc);
            var inputSim = new InputSimulatorService(bindings, cfgSvc);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfgSvc, inputSim, hub);
            watcher.RefreshStateForTest();

            Assert(watcher.State.CurrentSystem == "Beagle Point",
                $"Watcher failed to recover from corrupt journal lines; got '{watcher.State.CurrentSystem}'.");

            // 2. Corrupt/empty .binds XML must fall back cleanly without throwing
            File.WriteAllText(Path.Combine(tempDir, "Broken.4.0.binds"), "<Root><BrokenTag attr=\"unterminated");
            cfgSvc.Current.BindingsFolderPath = tempDir;
            cfgSvc.Current.SelectedBindsFile = "Broken.4.0.binds";
            var brokenBindings = new BindingsService(cfgSvc);
            Assert(brokenBindings.Bindings is not null, "BindingsService should remain non-null after corrupt XML.");

            // 3. Adversarial inputs to COVAS AI helpers & tag sanitizer
            string[] adversarial =
            [
                "",
                "   \t\r\n  ",
                new string('[', 500) + "ACTION:TEST" + new string(']', 500),
                "[[QUERY:SYSTEM_INTEL]] [[ACTION:PIP_PRESET:SYS]] [QUERY:INVALID] \0\uFFFD🚀",
                "a".PadRight(8192, 'x')
            ];
            foreach (string input in adversarial)
            {
                string sanitized = AiCopilotService.StripInternalTags(input);
                Assert(sanitized is not null, "StripInternalTags returned null on adversarial input.");
                _ = AiCopilotService.IsRepeatVoiceCommand(input, "COVAS");
                _ = AiCopilotService.IsSilenceVoiceCommand(input);
                _ = AiCopilotService.IsScreenVisionPrompt(input, "COVAS");
            }

            // 4. AppDiagnosticsLogger writes daily rolling log, redacts secrets, formats AggregateException/HResult, and prunes old logs
            string logsDir = Path.Combine(tempDir, "diag-logs");
            string prevLogsDir = AppDiagnosticsLogger.LogsDirectory;
            try
            {
                Directory.CreateDirectory(logsDir);
                string staleLog = Path.Combine(logsDir, "hudnopy-2020-01-01.log");
                File.WriteAllText(staleLog, "old");
                AppDiagnosticsLogger.LogsDirectory = logsDir;

                AppDiagnosticsLogger.LogStartupBanner(cfgSvc.Current);
                AppDiagnosticsLogger.RecordBreadcrumb("UI", "TestAction");
                for (int r = 0; r < 5; r++)
                    AppDiagnosticsLogger.Warn("StormTest", "Repeated transient warning");
                var aggEx = new AggregateException(new InvalidOperationException(@"Webhook failed at https://discord.com/api/webhooks/123456/SUPER_SECRET_TOKEN in C:\Users\PrivateUser\Saved Games with apiKey=MY_PRIVATE_KEY and Bearer eyJhbGciOi.secret"));
                AppDiagnosticsLogger.Error("TestSuite", "Synthetic diagnostic error apiKey=TOPSECRET", aggEx);

                string todayLog = AppDiagnosticsLogger.CurrentLogFilePath;
                Assert(File.Exists(todayLog), "Expected AppDiagnosticsLogger to write today's rolling log file.");
                string logContent = File.ReadAllText(todayLog);
                Assert(logContent.Contains("Synthetic diagnostic error", StringComparison.Ordinal) &&
                       logContent.Contains("HResult=0x", StringComparison.Ordinal) &&
                       logContent.Contains("AggregateException (1 inner):", StringComparison.Ordinal) &&
                       logContent.Contains("Recent breadcrumbs:", StringComparison.Ordinal) &&
                       logContent.Contains("[UI] TestAction", StringComparison.Ordinal) &&
                       logContent.Contains("Suppressed 4 identical repeated log message(s)", StringComparison.Ordinal),
                    "Expected enriched HResult, flattened AggregateException, breadcrumbs, and storm deduplication in diagnostic log.");
                Assert(!logContent.Contains("SUPER_SECRET_TOKEN", StringComparison.Ordinal) &&
                       !logContent.Contains("MY_PRIVATE_KEY", StringComparison.Ordinal) &&
                       !logContent.Contains("TOPSECRET", StringComparison.Ordinal) &&
                       !logContent.Contains("eyJhbGciOi.secret", StringComparison.Ordinal) &&
                       !logContent.Contains("PrivateUser", StringComparison.Ordinal) &&
                       logContent.Contains("[REMOVED]", StringComparison.Ordinal) &&
                       logContent.Contains("[USER]", StringComparison.Ordinal),
                    "AppDiagnosticsLogger failed to strip secrets or Windows username from log output.");
                Assert(!File.Exists(staleLog), "Expected AppDiagnosticsLogger to prune logs older than 7 days.");

                // 5. Support ZIP bundle export must use strict allowlist (zero personal info, commander names, memories, notes, or keys)
                cfgSvc.Current.EdsmCommanderName = "CMDR_PRIVATE_IDENTITY";
                cfgSvc.Current.EdsmApiKey = "EDSM_SUPER_SECRET_KEY";
                cfgSvc.Current.InaraCommanderName = "INARA_PRIVATE_NAME";
                cfgSvc.Current.DiscordWebhookUrl = "https://discord.com/api/webhooks/999/WEBHOOK_SECRET";
                cfgSvc.Current.AiCommanderMemory.Add("My secret home address");
                cfgSvc.Current.SystemNotes["Sol"] = "Private commander note";
                cfgSvc.Current.EliteBgsWatchedFactions = "Secret Squadron Faction";
                string zipPath = AppDiagnosticsLogger.ExportSupportBundle(cfgSvc.Current, Path.Combine(tempDir, "support.zip"));
                Assert(File.Exists(zipPath), "Expected Support ZIP bundle to be created.");
                using var zip = ZipFile.OpenRead(zipPath);
                var cfgEntry = zip.GetEntry("config.sanitized.json");
                Assert(zip.GetEntry("environment.txt") is not null && cfgEntry is not null,
                    "Support ZIP missing environment.txt or config.sanitized.json.");
                using var cfgReader = new StreamReader(cfgEntry!.Open(), Encoding.UTF8);
                string safeCfg = cfgReader.ReadToEnd();
                string[] forbiddenInZip =
                [
                    "CMDR_PRIVATE_IDENTITY", "EDSM_SUPER_SECRET_KEY", "INARA_PRIVATE_NAME",
                    "WEBHOOK_SECRET", "My secret home address", "Private commander note", "Secret Squadron Faction"
                ];
                foreach (string secret in forbiddenInZip)
                    Assert(!safeCfg.Contains(secret, StringComparison.Ordinal),
                        $"Support ZIP leaked personal/private data '{secret}' in config.sanitized.json.");
                Assert(safeCfg.Contains("\"HasEdsmCredentials\": true", StringComparison.Ordinal),
                    "Expected sanitized config to preserve boolean diagnostic flags.");
            }
            finally
            {
                AppDiagnosticsLogger.LogsDirectory = prevLogsDir;
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void TestPropertyBasedInvariants()
    {
        var rng = new Random(42);

        // 1. SurfaceNavigationService invariants across 200 random planetary coordinate pairs
        for (int i = 0; i < 200; i++)
        {
            double lat1 = rng.NextDouble() * 178.0 - 89.0;
            double lon1 = rng.NextDouble() * 360.0 - 180.0;
            double lat2 = rng.NextDouble() * 178.0 - 89.0;
            double lon2 = rng.NextDouble() * 360.0 - 180.0;
            double radius = 200_000.0 + rng.NextDouble() * 10_000_000.0;
            double heading = rng.NextDouble() * 360.0;

            double d12 = SurfaceNavigationService.CalculateDistanceMeters(lat1, lon1, lat2, lon2, radius);
            double d21 = SurfaceNavigationService.CalculateDistanceMeters(lat2, lon2, lat1, lon1, radius);
            double dSelf = SurfaceNavigationService.CalculateDistanceMeters(lat1, lon1, lat1, lon1, radius);

            Assert(double.IsFinite(d12) && d12 >= 0, $"Invalid distance {d12}.");
            Assert(Math.Abs(d12 - d21) <= Math.Max(1e-3, d12 * 1e-9), $"Distance asymmetry: {d12} vs {d21}.");
            Assert(dSelf < 1e-6, $"Self distance must be 0, got {dSelf}.");

            var sol = SurfaceNavigationService.Compute(lat1, lon1, heading, lat2, lon2, radius);
            Assert(sol.BearingDegrees >= 0.0 && sol.BearingDegrees < 360.0, $"Bearing out of range: {sol.BearingDegrees}.");
            Assert(sol.TurnDeltaDegrees >= -180.0 && sol.TurnDeltaDegrees <= 180.0, $"TurnDelta out of range: {sol.TurnDeltaDegrees}.");
            Assert(!string.IsNullOrEmpty(sol.CompassTape) && !string.IsNullOrEmpty(sol.SteeringArrow), "Empty steering output.");
        }

        // Antipodal pole distance invariant: North Pole to South Pole = pi * R
        double poleDist = SurfaceNavigationService.CalculateDistanceMeters(90, 0, -90, 0, 1_000_000.0);
        Assert(Math.Abs(poleDist - Math.PI * 1_000_000.0) < 1.0, $"Expected pi*R, got {poleDist}.");

        // 2. LandingPadLocatorService invariants: all 45 pads x 5 station types x 6 languages
        string[] stationTypes = ["Coriolis", "Orbis", "Ocellus", "Outpost", "FleetCarrier"];
        string[] langs = ["en-GB", "es-ES", "fr-FR", "de-DE", "ru-RU", "pt-BR"];
        for (int pad = 1; pad <= 45; pad++)
        {
            foreach (string stType in stationTypes)
            {
                var info = LandingPadLocatorService.Resolve(pad, stType);
                Assert(info.PadNumber == pad, $"Pad mismatch for {pad}/{stType}.");
                foreach (string lang in langs)
                {
                    string g = info.FormatGuidance(lang);
                    Assert(!string.IsNullOrWhiteSpace(g), $"Empty guidance for pad {pad}, {stType}, {lang}.");
                }
            }
        }

        // 3. 3D Galactic coordinate distance invariants: non-negativity, symmetry, triangle inequality
        static double Dist3D(double[] a, double[] b)
        {
            double dx = a[0] - b[0], dy = a[1] - b[1], dz = a[2] - b[2];
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }
        for (int i = 0; i < 100; i++)
        {
            double[] a = [rng.NextDouble() * 40000 - 20000, rng.NextDouble() * 4000 - 2000, rng.NextDouble() * 65000 - 10000];
            double[] b = [rng.NextDouble() * 40000 - 20000, rng.NextDouble() * 4000 - 2000, rng.NextDouble() * 65000 - 10000];
            double[] c = [rng.NextDouble() * 40000 - 20000, rng.NextDouble() * 4000 - 2000, rng.NextDouble() * 65000 - 10000];
            double dab = Dist3D(a, b), dbc = Dist3D(b, c), dac = Dist3D(a, c);
            Assert(dab >= 0 && Math.Abs(dab - Dist3D(b, a)) < 1e-9, "3D distance symmetry violated.");
            Assert(dac <= dab + dbc + 1e-6, $"Triangle inequality violated: {dac} > {dab} + {dbc}.");
        }

        // 4. ShipLoadoutExportService GZip+Base64 URL round-trip invariant
        string sampleLoadout = """{"event":"Loadout","Ship":"Mandalay","ShipName":"Explorer","Modules":[{"Slot":"FrameShiftDrive","Item":"int_hyperdrive_overcharge_size5_class5"}]}""";
        string? edsyUrl = ShipLoadoutExportService.BuildEdsyUrl(sampleLoadout);
        Assert(!string.IsNullOrEmpty(edsyUrl) && edsyUrl.StartsWith("https://edsy.org/#/I=", StringComparison.Ordinal), "Unexpected EDSY URL prefix.");
        string b64 = Uri.UnescapeDataString(edsyUrl!["https://edsy.org/#/I=".Length..]);
        byte[] gzBytes = Convert.FromBase64String(b64);
        using var gzStream = new GZipStream(new MemoryStream(gzBytes), CompressionMode.Decompress);
        using var reader = new StreamReader(gzStream, Encoding.UTF8);
        string decoded = reader.ReadToEnd();
        using var parsed = JsonDocument.Parse(decoded);
        Assert(parsed.RootElement.GetProperty("Ship").GetString() == "Mandalay", "EDSY GZip round-trip JSON mismatch.");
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
                // Connect 5 clients concurrently and read initial snapshot on all 5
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

                // Trigger 10 rapid state updates while closing 2 clients mid-stream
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

                // Remaining 3 sockets must still be open and receive broadcast updates cleanly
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

    private static async Task TestEddnSanitizationAndDeduplicationAsync()
    {
        var capturedPayloads = new ConcurrentQueue<string>();
        using var eddnSignal = new SemaphoreSlim(0);

        HttpClientHeaderDefaults.TestHttpHandlerFactory = () => new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri?.ToString() ?? "";
            if (url.Contains("eddn.edcd.io", StringComparison.OrdinalIgnoreCase))
            {
                string body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
                capturedPayloads.Enqueue(body);
                eddnSignal.Release();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("OK") };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_eddn_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var cfgSvc = new ConfigService(Path.Combine(tempDir, "config.json"));
            cfgSvc.Current.JournalFolderPath = tempDir;
            cfgSvc.Current.CaptureUnhandledEvents = false;
            cfgSvc.Current.EnableEddnUpload = true;
            cfgSvc.Current.EnableEdsmSync = false;
            cfgSvc.Current.EnableInaraSync = false;

            var bindings = new BindingsService(cfgSvc);
            var inputSim = new InputSimulatorService(bindings, cfgSvc);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfgSvc, inputSim, hub);
            using var commSync = new CommunitySyncService(cfgSvc, watcher, hub);

            // 1. ApproachSettlement with forbidden personal fields + Latitude/Longitude (must preserve Lat/Lon, strip personal keys)
            using var approachDoc = JsonDocument.Parse(
                """
                {
                  "timestamp":"2026-11-22T02:20:00Z",
                  "event":"ApproachSettlement",
                  "Name":"Dav's Hope",
                  "Name_Localised":"Dav's Hope",
                  "SystemAddress":123456789,
                  "BodyID":4,
                  "BodyName":"Hyades Sector DR-V c2-23 A 5",
                  "Latitude":44.818,
                  "Longitude":-31.389,
                  "Taxi":true,
                  "Multicrew":false,
                  "InSRV":true,
                  "OnFoot":false,
                  "Wanted":true,
                  "ActiveFine":true,
                  "CockpitBreach":true
                }
                """);
            hub.Publish(new GameJournalEvent("ApproachSettlement", DateTimeOffset.UtcNow, approachDoc.RootElement.Clone(), IsHistorical: false));
            Assert(await eddnSignal.WaitAsync(TimeSpan.FromSeconds(3)), "Expected EDDN ApproachSettlement POST.");
            Assert(capturedPayloads.TryDequeue(out string? approachPayload) && !string.IsNullOrEmpty(approachPayload), "Empty EDDN payload.");

            using (var doc = JsonDocument.Parse(approachPayload!))
            {
                var msg = doc.RootElement.GetProperty("message");
                string[] forbidden = ["Name_Localised", "Taxi", "Multicrew", "InSRV", "OnFoot", "Wanted", "ActiveFine", "CockpitBreach"];
                foreach (string key in forbidden)
                    Assert(!msg.TryGetProperty(key, out _), $"EDDN payload leaked forbidden personal key '{key}'.");

                Assert(msg.TryGetProperty("Latitude", out _) && msg.TryGetProperty("Longitude", out _),
                    "EDDN ApproachSettlement must preserve Latitude and Longitude.");
            }

            // 2. Identical Market snapshot updated twice -> SHA-256 deduplication must only send ONCE
            File.WriteAllText(Path.Combine(tempDir, "Journal.2026-11-22T022000.01.log"),
                """{"timestamp":"2026-11-22T02:20:00Z","event":"LoadGame","Commander":"EddnTester","Ship":"Mandalay","Odyssey":true,"Horizons":true}""" + Environment.NewLine);
            string marketPath = Path.Combine(tempDir, "Market.json");
            // Initial read establishes the historical baseline stamp (skipped by EDDN)
            File.WriteAllText(marketPath, """{"timestamp":"2026-11-22T02:20:00Z","event":"Market","MarketID":3228826880,"StationName":"Galileo","StarSystem":"Sol","Items":[]}""");
            watcher.RefreshStateForTest();

            string marketJson =
                """
                {
                  "timestamp":"2026-11-22T02:21:00Z",
                  "event":"Market",
                  "MarketID":3228826880,
                  "StationName":"Galileo",
                  "StarSystem":"Sol",
                  "Items":[{"Name":"$platinum_name;","Category":"$MARKET_category_metals;","MeanPrice":60000,"BuyPrice":0,"Stock":0,"StockBracket":0,"SellPrice":280000,"Demand":500,"DemandBracket":3}]
                }
                """;
            File.WriteAllText(marketPath, marketJson);
            File.SetLastWriteTimeUtc(marketPath, DateTime.UtcNow.AddSeconds(2));
            watcher.RefreshStateForTest();
            Assert(await eddnSignal.WaitAsync(TimeSpan.FromSeconds(3)), "Expected first EDDN Market snapshot POST.");
            Assert(capturedPayloads.TryDequeue(out _), "Expected dequeued Market payload.");

            // Touching file with identical content triggers watcher re-read, but SHA-256 deduplication must block a second POST
            File.SetLastWriteTimeUtc(marketPath, DateTime.UtcNow.AddSeconds(4));
            watcher.RefreshStateForTest();
            bool duplicateSent = await eddnSignal.WaitAsync(TimeSpan.FromMilliseconds(200));
            Assert(!duplicateSent, "EDDN SHA-256 deduplication failed: duplicate identical Market snapshot was sent twice.");
        }
        finally
        {
            HttpClientHeaderDefaults.TestHttpHandlerFactory = null;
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
            Assert(unauthRoot.Headers.Contains("Content-Security-Policy"), "Missing Content-Security-Policy header.");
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

    private static Task TestBlockATelemetryAndModelHardeningAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_blocka_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string cfgPath = Path.Combine(tempDir, "config.json");
        try
        {
            var cfg = new ConfigService(cfgPath);
            cfg.Current.JournalFolderPath = tempDir;
            cfg.Current.CaptureUnhandledEvents = false;
            cfg.Current.JournalFolderPath = tempDir;
            cfg.Current.SystemNotes["Sol"] = "Capital";
            cfg.Current.MaterialWishlist["raw:iron"] = 150;
            cfg.Save();

            // 1. ConfigService reload preserves StringComparer.OrdinalIgnoreCase
            var reloadedCfg = new ConfigService(cfgPath);
            Assert(reloadedCfg.Current.SystemNotes.TryGetValue("SOL", out string? solNote) && solNote == "Capital",
                "ConfigService.SystemNotes must remain case-insensitive after JSON reload.");
            Assert(reloadedCfg.Current.MaterialWishlist.TryGetValue("RAW:IRON", out int ironTarget) && ironTarget == 150,
                "ConfigService.MaterialWishlist must remain case-insensitive after JSON reload.");

            // 2. Telemetry: snapshot publication before GameEventHub, Backpack.json preservation,
            //    ModulesInfo passive slot preservation, LoadGame Rank preservation, RedeemVoucher selective zero,
            //    ColonisationContribution CommodityMatches + MarketID, ReplaceMaterialInventory partial categories, MissionRedirected.
            string backpackJson = """
                {
                  "timestamp":"2026-12-01T10:00:05Z",
                  "event":"Backpack",
                  "Items":[{"Name":"healthpack","Name_Localised":"Medkit","Count":2}]
                }
                """;
            File.WriteAllText(Path.Combine(tempDir, "Backpack.json"), backpackJson);

            string modulesInfoJson = """
                {
                  "timestamp":"2026-12-01T10:00:06Z",
                  "event":"ModulesInfo",
                  "Modules":[{"Slot":"MainEngines","Item":"int_engine_size5_class5","Power":6.2,"Priority":0}]
                }
                """;
            File.WriteAllText(Path.Combine(tempDir, "ModulesInfo.json"), modulesInfoJson);

            string journalPath = Path.Combine(tempDir, "Journal.2026-12-01T100000.01.log");
            File.WriteAllLines(journalPath,
            [
                """{"timestamp":"2026-12-01T10:00:00Z","event":"Fileheader","part":1,"gameversion":"3.8.0.400","build":"r280000","Odyssey":false}""",
                """{"timestamp":"2026-12-01T10:00:01Z","event":"Rank","Combat":5,"Trade":4,"Explore":6}""",
                """{"timestamp":"2026-12-01T10:00:02Z","event":"LoadGame","Commander":"BlockATest","Ship":"Python","ShipID":42,"Credits":1000000,"FuelCapacity":32.0}""",
                """{"timestamp":"2026-12-01T10:00:03Z","event":"Loadout","Ship":"Python","ShipID":42,"HullHealth":0.005,"CargoCapacity":64,"Modules":[{"Slot":"Armour","Item":"python_armour_grade1","On":true,"Priority":0,"Health":1.0},{"Slot":"MainEngines","Item":"int_engine_size5_class5","On":true,"Priority":0,"Health":1.0}]}""",
                """{"timestamp":"2026-12-01T10:00:04Z","event":"FSDJump","StarSystem":"Achenar","SystemAddress":999,"StarPos":[10.0,20.0,30.0]}""",
                """{"timestamp":"2026-12-01T10:00:05Z","event":"Backpack"}""",
                """{"timestamp":"2026-12-01T10:00:07Z","event":"Materials","Raw":[{"Name":"iron","Count":40}]}""",
                """{"timestamp":"2026-12-01T10:00:08Z","event":"MissionAccepted","MissionID":777,"Name":"Courier Run","DestinationSystem":"Sol","DestinationStation":"Galileo"}""",
                """{"timestamp":"2026-12-01T10:00:09Z","event":"MissionRedirected","MissionID":777,"NewDestinationSystem":"Sirius","NewDestinationStation":"Patterson Enterprise"}""",
                """{"timestamp":"2026-12-01T10:00:10Z","event":"Bounty","AwardingFaction":"Faction A","TotalReward":100000}""",
                """{"timestamp":"2026-12-01T10:00:11Z","event":"Bounty","AwardingFaction":"Faction B","TotalReward":250000}""",
                """{"timestamp":"2026-12-01T10:00:12Z","event":"RedeemVoucher","Type":"bounty","Factions":[{"Faction":"Faction A","Amount":100000}]}""",
                """{"timestamp":"2026-12-01T10:00:13Z","event":"ColonisationConstructionDepot","MarketID":555,"ResourcesRequired":[{"Name":"$ceramiccomposites_name;","Name_Localised":"Ceramic Composites","RequiredAmount":100,"ProvidedAmount":10,"Payment":500}]}""",
                """{"timestamp":"2026-12-01T10:00:14Z","event":"ColonisationContribution","MarketID":555,"Contributions":[{"Name":"CeramicComposites","Amount":25}]}""",
                """{"timestamp":"2026-12-01T10:00:15Z","event":"ColonisationContribution","MarketID":999,"Contributions":[{"Name":"CeramicComposites","Amount":50}]}"""
            ]);

            var hub = new GameEventHub();
            bool? hubSawLegacy = null;
            string? hubSawSystem = null;

            var bindings = new BindingsService(reloadedCfg);
            var inputSim = new InputSimulatorService(bindings, reloadedCfg);
            using var watcher = new EliteFileWatcherService(reloadedCfg, inputSim, hub);
            hub.JournalEventReceived += e =>
            {
                if (e.EventType == "FSDJump")
                {
                    hubSawLegacy = watcher.State.IsLegacyGalaxy;
                    hubSawSystem = watcher.State.CurrentSystem;
                }
            };

            watcher.RefreshStateForTest();
            var st = watcher.State;

            Assert(hubSawLegacy == true && hubSawSystem == "Achenar",
                $"GameEventHub must see up-to-date State (Legacy=true, Achenar), got Legacy={hubSawLegacy}, Sys={hubSawSystem}.");
            Assert(st.CommanderProfile.Any(p => p.CategoryKey == "Rank" && p.Name == "Combat" && p.Value == "5"),
                "CommanderProfile ranks must survive LoadGame reconstruction.");
            Assert(st.BackpackInventory.Count == 1 && st.BackpackInventory[0].DisplayName == "Medkit",
                "Backpack.json must populate BackpackInventory and ignore empty Odyssey Backpack journal stub.");
            Assert(st.ShipModules.Any(m => m.Slot == "Armour") && st.ShipModules.Any(m => m.Slot == "MainEngines"),
                "ModulesInfo.json must not delete passive Loadout modules like Armour.");
            Assert(st.MaterialsInventory.Any(m => m.Name == "iron" && m.Count == 40),
                "ReplaceMaterialInventory must not discard Raw when Manufactured/Encoded are absent.");
            Assert(st.ActiveMissions.Any(m => m.Id == "777" && m.DestinationSystem == "Sirius" && m.DestinationStation == "Patterson Enterprise"),
                "MissionRedirected must update DestinationSystem and DestinationStation.");
            Assert(st.CombatSession.PendingCredits == 250000 &&
                   st.CombatSession.ByFaction.Any(f => f.Faction == "Faction A" && f.PendingCredits == 0) &&
                   st.CombatSession.ByFaction.Any(f => f.Faction == "Faction B" && f.PendingCredits == 250000),
                $"RedeemVoucher must clear only Faction A credits, leaving 250000 (got {st.CombatSession.PendingCredits}).");
            Assert(st.Colonisation.Resources.Count == 1 && st.Colonisation.Resources[0].ProvidedAmount == 35,
                $"ColonisationContribution must match commodity key & MarketID (expected 35, got {st.Colonisation.Resources.FirstOrDefault()?.ProvidedAmount}).");

            // 3. HeaderTelemetry 0.5% hull & mid-route remaining jumps
            var headerState = new ShipState
            {
                CommanderName = "CMDR BlockA",
                HasHullTelemetry = true,
                HullHealth = 0.5,
                CurrentSystem = "Sol",
                NavRoute =
                [
                    new RouteWaypoint { Index = 1, StarSystem = "Lave", IsCurrentSystem = true },
                    new RouteWaypoint { Index = 2, StarSystem = "Sol", IsCurrentSystem = false },
                    new RouteWaypoint { Index = 3, StarSystem = "Alpha Centauri", IsCurrentSystem = false },
                    new RouteWaypoint { Index = 4, StarSystem = "Achenar", IsCurrentSystem = false }
                ]
            };
            var modules = HeaderTelemetry.Present(headerState, reloadedCfg.Current, "en-GB");
            var hullMod = modules.First(m => m.Id == "hullShield");
            var jumpsMod = modules.First(m => m.Id == "jumps");
            var routeMod = modules.First(m => m.Id == "route");
            Assert(hullMod.Value.Contains("0.5%", StringComparison.Ordinal) && Math.Abs(hullMod.Percent - 0.5) < 0.01,
                $"Header hull 0.5% must NOT be multiplied by 100 (got '{hullMod.Value}', pct={hullMod.Percent}).");
            Assert(jumpsMod.Value == "2" && routeMod.Value == "Achenar",
                $"Header mid-route jumps expected '2' to 'Achenar', got Jumps='{jumpsMod.Value}', Route='{routeMod.Value}'.");

            // 4. Exobiology ±180° antimeridian wrap & ExplorationBodyItem decimals/star types
            var antimeridianPts = ExobiologyTrackerState.ProjectSamplePoints(
                [(0.0, 179.99)], playerLat: 0.0, playerLon: -179.99, headingDeg: 0.0, planetRadiusMeters: 1_000_000.0);
            Assert(antimeridianPts.Count == 1 && antimeridianPts[0].DistanceMeters < 1000.0 && antimeridianPts[0].RelativeX < 0,
                $"Antimeridian sample distance should be <1000m west, got dist={antimeridianPts[0].DistanceMeters}, x={antimeridianPts[0].RelativeX}.");

            var wrBody = new ExplorationBodyItem { StarType = "WN", Eccentricity = 0.25 };
            var smbBody = new ExplorationBodyItem { StarType = "SupermassiveBlackHole" };
            Assert(wrBody.IsInteresting && smbBody.IsInteresting && wrBody.OrbitalDetailsDisplay.Contains("0,25", StringComparison.Ordinal),
                $"ExplorationBodyItem WN/SupermassiveBlackHole interest or Eccentricity decimals failed ('{wrBody.OrbitalDetailsDisplay}').");

            // 5. UnifiedDataMerger faction dedup/Live badge & carrier Sell+Buy orders
            var mergeState = new ShipState
            {
                CurrentSystem = "Sol",
                SystemFactions = [new SystemFactionItem { Name = "Mother Gaia", InfluencePercent = 55, FactionState = "Boom", DataSource = "Journal" }]
            };
            var watchList = new List<EliteBgsFactionWatchItem>
            {
                new() { FactionName = "Mother Gaia", SystemName = "Sol", UpdatedAtUtc = DateTimeOffset.UtcNow.AddHours(-6) },
                new() { FactionName = "Remote Co", SystemName = "Sirius", UpdatedAtUtc = DateTimeOffset.UtcNow.AddHours(-2) },
                new() { FactionName = "Remote Co", SystemName = "Sirius", UpdatedAtUtc = DateTimeOffset.UtcNow.AddHours(-1) }
            };
            var facs = UnifiedDataMerger.BuildUnifiedFactions(mergeState, watchList, includeRemoteWatchlist: true);
            Assert(facs.Count == 2 && facs[0].UpdatedDisplay == "Live",
                $"UnifiedDataMerger factions must deduplicate remote entries (count={facs.Count}) and keep 'Live' for Journal factions ('{facs[0].UpdatedDisplay}').");

            var carrierInv = UnifiedDataMerger.BuildUnifiedCarrierInventory(
                [new CarrierCargoItem { Commodity = "Tritium", Quantity = 100 }],
                [
                    new CarrierMarketOrderItem { Commodity = "Tritium", OrderType = "Sell", Quantity = 50, Price = 60000 },
                    new CarrierMarketOrderItem { Commodity = "Tritium", OrderType = "Buy", Quantity = 200, Price = 40000 }
                ]);
            Assert(carrierInv.Count == 2 &&
                   carrierInv.Any(r => r.OrderType == "Sell" && r.OrderPrice == 60000) &&
                   carrierInv.Any(r => r.OrderType == "Buy" && r.OrderPrice == 40000),
                $"BuildUnifiedCarrierInventory must preserve both Sell and Buy orders (got {carrierInv.Count} rows).");

            return Task.CompletedTask;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class NaNTestSampleProvider : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(44100, 1);
        public int Read(Span<float> buffer)
        {
            for (int i = 0; i < buffer.Length; i++)
                buffer[i] = i == 0 ? float.NaN : (i == 1 ? float.PositiveInfinity : 0.25f);
            return buffer.Length;
        }
    }

    private static Task TestBlockBAlertsAudioAndRadioHardeningAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_blockb_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string cfgPath = Path.Combine(tempDir, "config.json");
        try
        {
            var cfg = new ConfigService(cfgPath);
            cfg.Current.JournalFolderPath = tempDir;
            cfg.Current.CaptureUnhandledEvents = false;
            cfg.Current.JournalFolderPath = tempDir;
            cfg.Current.CaptureUnhandledEvents = false;
            cfg.Current.MaterialWishlist["guardian_powercell"] = 10;
            // Ensure test alerts are visible banners where asserted
            cfg.Current.AlertPreferences["high-gravity"] = new AlertChannelPreferences { VisualEnabled = true, VisualStyle = "banner" };
            cfg.Current.AlertPreferences["silent-running"] = new AlertChannelPreferences { VisualEnabled = true, VisualStyle = "banner" };
            cfg.Current.AlertPreferences["carrier-tritium-low"] = new AlertChannelPreferences { VisualEnabled = true, VisualStyle = "banner" };
            cfg.Current.AlertPreferences["shields-down"] = new AlertChannelPreferences { VisualEnabled = true, VisualStyle = "banner" };

            // Seed initial game journal (shieldless -> SRV -> main ship with shields)
            string journalPath = Path.Combine(tempDir, "Journal.2026-12-01T190000.01.log");
            File.WriteAllLines(journalPath,
            [
                """{"timestamp":"2026-12-01T19:00:00Z","event":"Fileheader","part":1,"gameversion":"4.0.0","Odyssey":true}""",
                """{"timestamp":"2026-12-01T19:00:01Z","event":"LoadGame","Commander":"BlockBTest","Ship":"Sidewinder","ShipID":10,"Credits":500000,"FuelCapacity":32.0}""",
                """{"timestamp":"2026-12-01T19:00:02Z","event":"Loadout","Ship":"Sidewinder","ShipID":10,"HullHealth":1.0,"CargoCapacity":16,"Modules":[{"Slot":"Slot01_Size2","Item":"int_shieldgenerator_size2_class1","On":true,"Priority":0,"Health":1.0}]}""",
                """{"timestamp":"2026-12-01T19:00:03Z","event":"Materials","Raw":[{"Name":"guardian_powercell","Count":200}],"Manufactured":[],"Encoded":[]}"""
            ]);
            string statusPath = Path.Combine(tempDir, "Status.json");
            // Start in Main Ship with ShieldsUp, Fuel 20/32 (healthy)
            uint mainShipShieldsFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.ShieldsUp);
            File.WriteAllText(statusPath,
                $"{{\"timestamp\":\"2026-12-01T19:00:04Z\",\"Flags\":{mainShipShieldsFlags},\"Flags2\":0,\"Fuel\":{{\"FuelMain\":20.0,\"FuelReservoir\":0.5}},\"Balance\":1}}");

            var bindings = new BindingsService(cfg);
            var inputSim = new InputSimulatorService(bindings, cfg);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub);
            var alerts = new AlertService(cfg, watcher, hub);
            watcher.RefreshStateForTest();

            var raisedIds = new List<string>();
            alerts.AlertRaised += a => raisedIds.Add(a.AlertId);

            // 1. Real shields drop (true -> false in MainShip) MUST fire shields-down; steady false -> false MUST NOT re-fire
            uint mainShipNoShieldsFlags = (uint)EliteStatusFlags.InMainShip;
            File.WriteAllText(statusPath,
                $"{{\"timestamp\":\"2026-12-01T19:00:05Z\",\"Flags\":{mainShipNoShieldsFlags},\"Flags2\":0,\"Fuel\":{{\"FuelMain\":20.0,\"FuelReservoir\":0.5}},\"Balance\":12}}");
            watcher.RefreshStateForTest();
            Assert(alerts.ActiveAlerts.Any(a => a.AlertId == "shields-down"),
                "Expected shields-down when shields transition true -> false in main ship.");

            // Dismiss shields-down and keep shields down on next poll: must remain suppressed!
            var sdActive = alerts.ActiveAlerts.First(a => a.AlertId == "shields-down");
            Assert(alerts.DismissActiveAlert(sdActive.Id), "DismissActiveAlert must return true.");
            File.WriteAllText(statusPath,
                $"{{\"timestamp\":\"2026-12-01T19:00:06Z\",\"Flags\":{mainShipNoShieldsFlags},\"Flags2\":0,\"Fuel\":{{\"FuelMain\":19.9,\"FuelReservoir\":0.5}},\"Balance\":123}}");
            watcher.RefreshStateForTest();
            Assert(!alerts.ActiveAlerts.Any(a => a.AlertId == "shields-down"),
                "Dismissed shields-down must stay suppressed on steady poll cycles while still down.");

            // 2. Deploying SRV with FuelMain: 0.0 must NOT fire fuel-critical or shields-down
            uint srvFlags = (uint)EliteStatusFlags.InSRV;
            File.WriteAllText(statusPath,
                $"{{\"timestamp\":\"2026-12-01T19:00:07Z\",\"Flags\":{srvFlags},\"Flags2\":0,\"Fuel\":{{\"FuelMain\":0.0,\"FuelReservoir\":0.45}},\"Balance\":1234}}");
            watcher.RefreshStateForTest();
            Assert(!alerts.ActiveAlerts.Any(a => a.AlertId is "fuel-critical" or "shields-down"),
                "Deploying SRV with FuelMain=0.0 must NOT trigger main-ship fuel-critical or shields-down.");

            // 3. Silent Running banner must auto-clear when disabled
            uint silentFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.SilentRunning);
            File.WriteAllText(statusPath,
                $"{{\"timestamp\":\"2026-12-01T19:00:08Z\",\"Flags\":{silentFlags},\"Flags2\":0,\"Fuel\":{{\"FuelMain\":20.0,\"FuelReservoir\":0.5}},\"Balance\":12345}}");
            watcher.RefreshStateForTest();
            Assert(alerts.ActiveAlerts.Any(a => a.AlertId == "silent-running"),
                "Silent Running should add active banner when enabled.");
            File.WriteAllText(statusPath,
                $"{{\"timestamp\":\"2026-12-01T19:00:09Z\",\"Flags\":{mainShipShieldsFlags},\"Flags2\":0,\"Fuel\":{{\"FuelMain\":20.0,\"FuelReservoir\":0.5}},\"Balance\":123456}}");
            watcher.RefreshStateForTest();
            Assert(!alerts.ActiveAlerts.Any(a => a.AlertId == "silent-running"),
                "Silent Running active banner must auto-clear when Silent Running ends.");

            // 4. IsScoopableStarClass rejects AeBe and MS while accepting G/K_OrangeGiant
            Assert(!EliteFileWatcherService.IsScoopableStarClass("AeBe") &&
                   !EliteFileWatcherService.IsScoopableStarClass("MS") &&
                   EliteFileWatcherService.IsScoopableStarClass("G") &&
                   EliteFileWatcherService.IsScoopableStarClass("K_OrangeGiant"),
                "IsScoopableStarClass must reject AeBe/MS and accept G/K_OrangeGiant.");

            // 5. Historical journal event must be ignored, while live MaterialCollected / Promotion Soldier / FSSDiscoveryScan BodyCount / wanted-target dedup work
            using (var histDoc = JsonDocument.Parse("""{"timestamp":"2026-12-01T19:00:10Z","event":"UnderAttack","Target":"You"}"""))
                hub.Publish(new GameJournalEvent("UnderAttack", DateTimeOffset.UtcNow, histDoc.RootElement.Clone(), IsHistorical: true));
            Assert(!alerts.Alerts.Any(a => a.AlertId == "under-attack"),
                "AlertService must ignore Journal events marked IsHistorical=true.");

            using (var matDoc = JsonDocument.Parse("""{"timestamp":"2026-12-01T19:00:11Z","event":"MaterialCollected","Category":"Raw","Name":"guardian_powercell","Count":3}"""))
                hub.Publish(new GameJournalEvent("MaterialCollected", DateTimeOffset.UtcNow, matDoc.RootElement.Clone(), IsHistorical: false));
            Assert(alerts.Alerts.Any(a => a.AlertId == "wishlist-material"),
                "MaterialCollected with guardian_powercell must match MaterialWishlist with underscores intact.");

            using (var promDoc = JsonDocument.Parse("""{"timestamp":"2026-12-01T19:00:12Z","event":"Promotion","Soldier":4}"""))
                hub.Publish(new GameJournalEvent("Promotion", DateTimeOffset.UtcNow, promDoc.RootElement.Clone(), IsHistorical: false));
            Assert(alerts.Alerts.Any(a => a.AlertId == "rank-promotion" && a.Message.Contains("Mercenary (4)", StringComparison.Ordinal)),
                "Promotion 'Soldier' must fire rank-promotion as Mercenary.");

            using (var fssDoc = JsonDocument.Parse("""{"timestamp":"2026-12-01T19:00:13Z","event":"FSSDiscoveryScan","BodyCount":24,"NonBodyCount":2}"""))
                hub.Publish(new GameJournalEvent("FSSDiscoveryScan", DateTimeOffset.UtcNow, fssDoc.RootElement.Clone(), IsHistorical: false));
            Assert(alerts.Alerts.Any(a => a.AlertId == "exploration-activity" && a.Message.Contains("24", StringComparison.Ordinal)),
                "FSSDiscoveryScan must read BodyCount=24.");

            // wanted-target dedup on same pilot+ship
            int wantedBefore = alerts.Alerts.Count(a => a.AlertId == "wanted-target");
            using (var tgtDoc = JsonDocument.Parse("""{"timestamp":"2026-12-01T19:00:14Z","event":"ShipTargeted","TargetLocked":true,"Ship":"ferdelance","PilotName":"Red Beard","ScanStage":3,"LegalStatus":"Wanted","Bounty":350000,"HullHealth":90.0}"""))
            {
                hub.Publish(new GameJournalEvent("ShipTargeted", DateTimeOffset.UtcNow, tgtDoc.RootElement.Clone(), IsHistorical: false));
                hub.Publish(new GameJournalEvent("ShipTargeted", DateTimeOffset.UtcNow, tgtDoc.RootElement.Clone(), IsHistorical: false));
            }
            int wantedAfter = alerts.Alerts.Count(a => a.AlertId == "wanted-target");
            Assert(wantedAfter - wantedBefore == 1,
                $"wanted-target must fire once per locked target instead of spamming (fired {wantedAfter - wantedBefore} times).");

            // Galnet news seed + new article trigger & invalid culture resilience
            alerts.NotifyGalnetArticles([new GalnetArticle("g1", "01 DEC 3312", "Seed Article", "Body")]);
            Assert(!alerts.Alerts.Any(a => a.AlertId == "galnet-news"), "First GalNet batch must seed silently.");
            alerts.NotifyGalnetArticles([new GalnetArticle("g2", "01 DEC 3312", "Breaking News", "Body"), new GalnetArticle("g1", "01 DEC 3312", "Seed Article", "Body")]);
            Assert(alerts.Alerts.Any(a => a.AlertId == "galnet-news"), "New unseen GalNet article must raise galnet-news alert.");

            var badCultureSpeech = AlertSpeechTranslations.FormatAlert(
                new AlertNotification("1", "overheating", "Overheating", "Hot", AlertSeverity.Critical, DateTimeOffset.Now)
                { Localization = new AlertLocalization("overheating") },
                "invalid-xx-ZZ");
            Assert(!string.IsNullOrWhiteSpace(badCultureSpeech), "AlertSpeechTranslations must normalize unknown language strings.");

            // 6. CockpitRadio ICY apostrophe regex & DSP NaN/Infinity sanitization
            string parsedTitle = CockpitRadioService.ParseIcyMetadataTitle("StreamTitle='Guns N' Roses - Don't Cry';StreamUrl='';");
            Assert(parsedTitle == "Guns N' Roses - Don't Cry",
                $"ParseIcyMetadataTitle must preserve apostrophes (got '{parsedTitle}').");

            var src = new NaNTestSampleProvider();
            var radioDsp = new CockpitRadioService.RadioDspSampleProvider(src, "cockpit", 1.0f, 0);
            float[] dspBuf = new float[1024];
            radioDsp.Read(dspBuf);
            Assert(dspBuf.All(float.IsFinite), "RadioDspSampleProvider output must remain finite after NaN/Infinity input samples.");
            Assert(radioDsp.GetSpectrumSnapshot().All(float.IsFinite), "RadioDspSampleProvider FFT bands must remain finite.");

            var voiceDsp = new AudioPlaybackHelper.VoiceDspSampleProvider(src, "covas", 1.0f, false);
            float[] vBuf = new float[1024];
            voiceDsp.Read(vBuf);
            Assert(vBuf.All(float.IsFinite), "VoiceDspSampleProvider output must remain finite after NaN/Infinity input samples.");
            Assert(voiceDsp.GetSpectrumSnapshot().All(float.IsFinite), "VoiceDspSampleProvider FFT bands must remain finite.");

            // 7. IDisposable cleanup on AlertSoundService & AlertSpeechService
            using var soundSvc = new AlertSoundService(alerts, cfg);
            using var piperSvc = new PiperTtsService();
            using var speechSvc = new AlertSpeechService(alerts, cfg, piperSvc);
            using var whisperSvc = new WhisperSttService();

            return Task.CompletedTask;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task TestBlockCCovasHardeningAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy-blockc-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var cfg = new ConfigService(Path.Combine(tempDir, "config.json"));
            cfg.Current.JournalFolderPath = tempDir;
            cfg.Current.CaptureUnhandledEvents = false;
            cfg.Current.EnableAiCopilot = true;
            cfg.Current.AiSpeakReplies = false;
            cfg.Current.EliteBgsWatchedFactions = "Sirius Corporation, Pilot Syndicate";
            cfg.Current.CustomMacros = new List<DeckMacroDefinition>
            {
                new() { Id = "Macro:PanicDump", Name = "Panic", Steps = "DeployHeatSink, EjectAllCargo" },
                new() { Id = "Macro:SafeDock", Name = "Safe Dock", Steps = "LandingGearToggle, ShipSpotLightToggle" }
            };

            // 1. Recursive DangerousHandsFreeBindings enforcement across Seq: / comma / custom macros
            Assert(AiCopilotService.IsDangerousHandsFreeAction(cfg.Current, "EjectAllCargo"),
                "Direct EjectAllCargo must be blocked hands-free.");
            Assert(AiCopilotService.IsDangerousHandsFreeAction(cfg.Current, "Macro:SilentEscape"),
                "Built-in Macro:SilentEscape must be blocked hands-free.");
            Assert(AiCopilotService.IsDangerousHandsFreeAction(cfg.Current, "Seq:LandingGearToggle,EjectAllCargo"),
                "Inline Seq containing EjectAllCargo must be blocked hands-free.");
            Assert(AiCopilotService.IsDangerousHandsFreeAction(cfg.Current, "LandingGearToggle,SilentRunning"),
                "Comma sequence containing SilentRunning must be blocked hands-free.");
            Assert(AiCopilotService.IsDangerousHandsFreeAction(cfg.Current, "Macro:PanicDump"),
                "Custom macro containing EjectAllCargo must be blocked hands-free.");
            Assert(!AiCopilotService.IsDangerousHandsFreeAction(cfg.Current, "Macro:SafeDock"),
                "Safe custom macro must remain allowed hands-free.");
            Assert(!AiCopilotService.IsDangerousHandsFreeAction(cfg.Current, "Seq:LandingGearToggle,NightVisionToggle"),
                "Safe inline sequence must remain allowed hands-free.");

            // 2. ExtractGeminiReplyText skips thought parts and joins multiple visible parts
            using (var thoughtOnly = JsonDocument.Parse("""{"candidates":[{"content":{"parts":[{"text":"internal chain of thought","thought":true}]}}]}"""))
            {
                Assert(AiCopilotService.ExtractGeminiReplyText(thoughtOnly.RootElement) is null,
                    "ExtractGeminiReplyText must never fall back to thought:true text.");
            }
            using (var multiPart = JsonDocument.Parse("""{"candidates":[{"content":{"parts":[{"text":"thinking","thought":true},{"text":"Hello "},{"text":"Commander."}]}}]}"""))
            {
                string? extracted = AiCopilotService.ExtractGeminiReplyText(multiPart.RootElement, preserveWhitespace: true);
                Assert(extracted == "Hello Commander.",
                    $"ExtractGeminiReplyText must concatenate visible parts, got '{extracted}'.");
            }
            using (var arrayRoot = JsonDocument.Parse("[]"))
            {
                Assert(AiCopilotService.ExtractGeminiReplyText(arrayRoot.RootElement) is null,
                    "ExtractGeminiReplyText must safely return null on non-object JSON.");
            }

            // 3. Tag stripping, apostrophe quote trimming, and Russian/English voice normalization
            string stripped = AiCopilotService.StripInternalTags("Hola [[WAKE]] [[ACTION:COPY|\"Barnard's Loop\"]] [[QUERY:SYSTEM|Sol]]");
            Assert(stripped == "Hola", $"StripInternalTags must remove [[WAKE]], ACTION, and QUERY cleanly, got '{stripped}'.");
            Assert(AiCopilotService.TrimOuterQuotes("\"Barnard's Loop\"") == "Barnard's Loop",
                "TrimOuterQuotes must preserve internal apostrophes.");
            Assert(AiCopilotService.ClassifyPendingProposalVoiceCommand("применяй", "COVAS", allowShortYesNo: false) == AiCopilotService.ProposalVoiceAction.ConfirmOne,
                "Russian 'применяй' must preserve Cyrillic 'й' and classify as ConfirmOne.");
            Assert(AiCopilotService.ClassifyPendingProposalVoiceCommand("don't apply", "COVAS", allowShortYesNo: false) == AiCopilotService.ProposalVoiceAction.DismissOne,
                "English 'don't apply' must classify as DismissOne.");
            Assert(AiCopilotService.IsScreenVisionPrompt("Hey COVAS, what's on my screen?", "COVAS"),
                "IsScreenVisionPrompt must match contracted 'what's on my screen'.");
            Assert(AiCopilotService.NormalizeVoiceMatchText("Hey Cobas, combustible", "COVAS") == "combustible",
                "NormalizeVoiceMatchText must strip leading filler and phonetic wake word.");

            // 4. Endpoint URI validation + HTTPS enforcement for API keys
            Assert(!AiCopilotService.TryBuildAiEndpointUri("http://api.example.com/v1", "/chat/completions", "secret-key", out _, out _),
                "Non-loopback HTTP endpoint with API key must be rejected.");
            Assert(AiCopilotService.TryBuildAiEndpointUri("http://localhost:11434/v1", "/chat/completions", "", out Uri? localUri, out _) &&
                   localUri!.AbsoluteUri == "http://localhost:11434/v1/chat/completions",
                $"Expected valid loopback Ollama URI, got '{localUri?.AbsoluteUri}'.");
            Assert(AiCopilotService.TryBuildAiEndpointUri("https://api.example.com/openai?api-version=2024", "/chat/completions", "secret", out Uri? qUri, out _) &&
                   qUri!.Query == "?api-version=2024",
                $"Expected preserved query string on OpenAI URI, got '{qUri?.Query}'.");

            // 5. Coordinate preservation in NormalizeTextForSpeech
            string spokenCoords = AiCopilotService.NormalizeTextForSpeech("LAT 12.345, LON -45.678 · 1,250,000 CR", "en-GB");
            Assert(spokenCoords.Contains("12.345", StringComparison.Ordinal) &&
                   spokenCoords.Contains("-45.678", StringComparison.Ordinal) &&
                   spokenCoords.Contains("1250000", StringComparison.Ordinal),
                $"NormalizeTextForSpeech corrupted coordinates or thousands separator: '{spokenCoords}'.");

            // 6. Bool mute guard, multi-faction proposal queue & safe RemoveBgsFaction
            Assert(!AiCopilotService.TryParseFlexibleBool("mute", out _, allowMuteWords: false),
                "'mute' must not parse as true for non-muted booleans.");
            Assert(AiCopilotService.TryParseFlexibleBool("mute", out bool mutedVal, allowMuteWords: true) && mutedVal,
                "'mute' must parse as true for *Muted settings.");

            using var galpedia = new GalpediaService(null, Path.Combine(tempDir, "galpedia.json"));
            using var fx = new TestAiQueryFixture(cfg, galpedia);
            var ai = fx.Ai;

            string twoFactions = "[[PROPOSE_CONFIG|AddBgsFaction|Faction Alpha|¿Añadir Alpha?]] [[PROPOSE_CONFIG|AddBgsFaction|Faction Beta|¿Añadir Beta?]]";
            ai.ExtractConfigProposals(ref twoFactions);
            Assert(ai.GetPendingConfigProposals().Count == 2,
                $"Multiple AddBgsFaction proposals must stay queued, got {ai.GetPendingConfigProposals().Count}.");
            ai.DismissAllConfigProposals();

            string safeRemove = "[[PROPOSE_CONFIG|RemoveBgsFaction|Corporation|¿Quitar Corporation?]]";
            ai.ExtractConfigProposals(ref safeRemove);
            var (removedGenericCount, _) = ai.ApplyAllConfigProposals();
            Assert(removedGenericCount == 0 &&
                   cfg.Current.EliteBgsWatchedFactions.Contains("Sirius Corporation", StringComparison.OrdinalIgnoreCase) &&
                   cfg.Current.EliteBgsWatchedFactions.Contains("Pilot Syndicate", StringComparison.OrdinalIgnoreCase),
                $"Generic/unmatched RemoveBgsFaction must fail (applied={removedGenericCount}) and preserve both watched factions, got '{cfg.Current.EliteBgsWatchedFactions}'.");

            // 7. Dispose idempotency & post-Dispose AskAsync returns cleanly without ObjectDisposedException
            ai.Dispose();
            ai.Dispose();
            var (postOk, _) = await ai.AskAsync("dame un resumen tactico completo");
            Assert(!postOk, "AskAsync after Dispose must return cleanly without throwing.");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    // 42. Block D Exploration, Map, Exobiology, Nav & Calculators Hardening
    // ─────────────────────────────────────────────────────────────────────
    private static async Task TestBlockDExplorationMapNavAndCalculatorsAsync()
    {
        // 1. SystemMapLayoutBuilder: StripSystemPrefix exact/word-boundary, Sirius B companion root star,
        //    parent cycle resilience, and deterministic BodyId sibling ordering.
        var mapBodies = new List<ExplorationBodyItem>
        {
            new() { BodyId = 0, BodyName = "Sirius", SystemName = "Sirius", StarType = "A", StellarMass = 2.1 },
            new() { BodyId = 1, BodyName = "Sirius B", SystemName = "Sirius", StarType = "DA", HostStarBodyId = 0, StellarMass = 1.0 }
        };
        var siriusMap = SystemMapLayoutBuilder.Build(mapBodies, "Sirius");
        var siriusB = siriusMap.Nodes.FirstOrDefault(n => n.Body.BodyName == "Sirius B");
        Assert(siriusB is not null && siriusB.IsRootStar && siriusB.StarBandIndex > 0,
            "Pure companion letter star (Sirius B) must be promoted to its own root star band.");

        var prefixBodies = new List<ExplorationBodyItem>
        {
            new() { BodyId = 0, BodyName = "HIP 36601", SystemName = "HIP 36601", StarType = "K" },
            new() { BodyId = 1, BodyName = "HIP 366010", SystemName = "HIP 36601", PlanetClass = "Rocky body", DirectParentBodyId = 0, HostStarBodyId = 0 }
        };
        var prefixMap = SystemMapLayoutBuilder.Build(prefixBodies, "HIP 36601");
        Assert(prefixMap.Nodes.Any(n => n.ShortLabel == "HIP 366010"),
            $"StripSystemPrefix must not mangle HIP 366010 into '{string.Join(", ", prefixMap.Nodes.Select(n => n.ShortLabel))}'.");

        var cycleBodies = new List<ExplorationBodyItem>
        {
            new() { BodyId = 0, BodyName = "CycleSys", SystemName = "CycleSys", StarType = "K" },
            new() { BodyId = 1, BodyName = "CycleSys 1", SystemName = "CycleSys", PlanetClass = "Rocky body", DirectParentBodyId = 0, HostStarBodyId = 0, SemiMajorAxisMeters = 9_000_000 },
            new() { BodyId = 2, BodyName = "CycleSys 2", SystemName = "CycleSys", PlanetClass = "Icy body", DirectParentBodyId = 0, HostStarBodyId = 0, SemiMajorAxisMeters = 1_000_000 },
            new() { BodyId = 10, BodyName = "CycleSys 10", SystemName = "CycleSys", PlanetClass = "Icy body", DirectParentBodyId = 11, HostStarBodyId = 0 },
            new() { BodyId = 11, BodyName = "CycleSys 11", SystemName = "CycleSys", PlanetClass = "Icy body", DirectParentBodyId = 10, HostStarBodyId = 0 }
        };
        var cycleMap = SystemMapLayoutBuilder.Build(cycleBodies, "CycleSys");
        Assert(cycleMap.Nodes.Count == 5,
            $"Parent-cycle bodies must not be dropped (expected 5 nodes, got {cycleMap.Nodes.Count}).");
        var cycleBody1 = cycleMap.Nodes.First(n => n.Body.BodyId == 1);
        var cycleBody2 = cycleMap.Nodes.First(n => n.Body.BodyId == 2);
        Assert(cycleBody1.X < cycleBody2.X,
            "Sibling ordering must sort deterministically by BodyId before SemiMajorAxisMeters.");

        // 2. ExplorationValueEstimator: 500 Cr floor before 2.6x First Discovery & mapping on WasMapped=true && WasDiscovered=false
        var lowBody = new ExplorationBodyItem
        {
            BodyName = "Test Icy 1",
            PlanetClass = "Icy body",
            MassEarth = 0.005,
            HasCompletedMapping = true,
            WasMapped = true,
            WasDiscovered = false,
            MappingWasEfficient = true
        };
        ExplorationValueEstimator.UpdateEstimate(lowBody);
        Assert(lowBody.EstimatedCredits >= 1300,
            $"Undiscovered mapped body must apply 500 Cr floor before 2.6x FD bonus (>=1300, got {lowBody.EstimatedCredits}).");

        // 3. ExobiologyPredictor & ExobiologyTrackerState: Stratum values, airless Horizons handling, spherical projection
        Assert(ExobiologyPredictor.EstimateSpeciesCredits("Stratum Paleas", false) == 1_362_000,
            "Stratum Paleas base payout must be 1,362,000 Cr.");
        Assert(ExobiologyPredictor.EstimateSpeciesCredits("Stratum Tectonicas", false) == 19_010_800,
            "Stratum Tectonicas base payout must be 19,010,800 Cr.");
        Assert(ExobiologyPredictor.GetRequiredDistanceMeters("$Codex_Ent_Sphere_Name;") == 100,
            "Horizons Brain Tree (_Sphere_) token must use 100 m CCR.");

        var airlessRockyIce = new ExplorationBodyItem
        {
            BodyName = "Airless Rocky Ice",
            PlanetClass = "Rocky ice body",
            Landable = true,
            AtmosphereType = "None",
            SurfacePressure = 0,
            SurfaceTemperatureKelvin = 160,
            SurfaceGravity = 2.0,
            BiologicalSignalCount = 1
        };
        ExobiologyPredictor.UpdateBodyInsights(airlessRockyIce);
        Assert(!airlessRockyIce.PredictedExobiology.Contains("Fonticulua", StringComparison.OrdinalIgnoreCase) &&
               !airlessRockyIce.PredictedExobiology.Contains("Bacterium", StringComparison.OrdinalIgnoreCase),
            $"Airless body must not predict Odyssey atmospheric genera, got '{airlessRockyIce.PredictedExobiology}'.");

        var oxygenIcy = new ExplorationBodyItem
        {
            BodyName = "Oxygen Bio 1",
            PlanetClass = "Rocky ice body",
            Landable = true,
            AtmosphereType = "Oxygen",
            SurfacePressure = 1000,
            SurfaceTemperatureKelvin = 175,
            SurfaceGravity = 1.5,
            BiologicalSignalCount = 2
        };
        ExobiologyPredictor.UpdateBodyInsights(oxygenIcy);
        Assert(oxygenIcy.PredictedExobiology.Contains("Fonticulua Fluctus", StringComparison.OrdinalIgnoreCase) &&
               !oxygenIcy.PredictedExobiology.Contains("Tussock", StringComparison.OrdinalIgnoreCase),
            $"Oxygen rocky ice body at 175K/0.15G must predict Fonticulua Fluctus without rocky Tussock, got '{oxygenIcy.PredictedExobiology}'.");

        var projected = ExobiologyTrackerState.ProjectSamplePoints(new[] { (60.0, 0.01) }, 60.0, 0.0, 0.0, 1_000_000.0);
        double expectedSphericalDist = SurfaceNavigationService.CalculateDistanceMeters(60.0, 0.0, 60.0, 0.01, 1_000_000.0);
        double projectedHypot = Math.Sqrt(projected[0].RelativeX * projected[0].RelativeX + projected[0].RelativeY * projected[0].RelativeY);
        Assert(projected.Count == 1 &&
               Math.Abs(projected[0].DistanceMeters - Math.Round(expectedSphericalDist, 0)) < 0.01 &&
               Math.Abs(projectedHypot - expectedSphericalDist) < 0.25,
            $"Exobiology sample projection must match spherical distance ({expectedSphericalDist:0.0} m vs dist={projected[0].DistanceMeters:0.0} m, hypot={projectedHypot:0.0} m).");

        // 4. ExpeditionAnalyticsService: non-numeric JSON guards + exact system grouping in QueryLogbookAsync
        string tempDir = Path.Combine(Path.GetTempPath(), $"HUDnopy_BlockD_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string journalPath = Path.Combine(tempDir, "Journal.2026-12-01T120000.01.log");
            await File.WriteAllLinesAsync(journalPath, new[]
            {
                "{\"timestamp\":\"2026-12-01T12:00:00Z\",\"event\":\"FSDJump\",\"StarSystem\":\"HIP 36601\",\"JumpDist\":\"NaN\"}",
                "{\"timestamp\":\"2026-12-01T12:01:00Z\",\"event\":\"Scan\",\"BodyName\":\"HIP 36601 1\",\"PlanetClass\":\"Earthlike body\"}",
                "{\"timestamp\":\"2026-12-01T12:05:00Z\",\"event\":\"FSDJump\",\"StarSystem\":\"HIP 366010\",\"JumpDist\":22.5}",
                "{\"timestamp\":\"2026-12-01T12:06:00Z\",\"event\":\"Scan\",\"BodyName\":\"HIP 366010 1\",\"PlanetClass\":\"Earthlike body\"}"
            });

            var stats = await ExpeditionAnalyticsService.AnalyzeFolderAsync(tempDir);
            Assert(stats.TotalJumps == 2 && Math.Abs(stats.TotalDistanceLy - 22.5) < 0.01,
                $"Analytics must ignore non-numeric JumpDist cleanly (jumps={stats.TotalJumps}, dist={stats.TotalDistanceLy}).");

            string logbookExact = await ExpeditionAnalyticsService.QueryLogbookAsync(tempDir, "HIP 36601");
            Assert(logbookExact.Contains("Sistema 'HIP 36601': 1 visita(s)", StringComparison.OrdinalIgnoreCase) &&
                   logbookExact.Contains("detectados ahí: 1", StringComparison.OrdinalIgnoreCase) &&
                   !logbookExact.Contains("HIP 366010", StringComparison.OrdinalIgnoreCase),
                $"Exact logbook query must isolate HIP 36601 without merging HIP 366010, got '{logbookExact}'.");

            string logbookPartial = await ExpeditionAnalyticsService.QueryLogbookAsync(tempDir, "HIP 366");
            Assert(logbookPartial.Contains("HIP 36601: 1 visita(s)", StringComparison.OrdinalIgnoreCase) &&
                   logbookPartial.Contains("HIP 366010: 1 visita(s)", StringComparison.OrdinalIgnoreCase),
                $"Partial logbook query must list HIP 36601 and HIP 366010 as separate buckets, got '{logbookPartial}'.");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }

        // 5. MaterialMetadataCatalog: tg_shutdowndata category correction
        Assert(MaterialMetadataCatalog.TryGetGrade("encoded", "tg_shutdowndata", out int sdGrade) && sdGrade == 3 &&
               !MaterialMetadataCatalog.TryGetGrade("manufactured", "tg_shutdowndata", out _),
            "tg_shutdowndata must be cataloged as Encoded G3, not Manufactured.");

        // 6. LandingPadLocatorService: canonical 4,4,2,5 sector layout + explicit rotational starport check
        var pad10 = LandingPadLocatorService.Resolve(10, "Coriolis Starport");
        var pad11 = LandingPadLocatorService.Resolve(11, "Orbis Starport");
        var pad25 = LandingPadLocatorService.Resolve(25, "Ocellus Starport");
        var pad40 = LandingPadLocatorService.Resolve(40, "Coriolis Starport");
        Assert(pad10.ClockHour == 8 && pad10.PadSize == "L" &&
               pad11.ClockHour == 9 && pad11.PadSize == "M" &&
               pad25.ClockHour == 12 && pad25.PadSize == "L" &&
               pad40.ClockHour == 4 && pad40.PadSize == "L" &&
               !LandingPadLocatorService.Resolve(10, null).IsStandardStarport,
            "LandingPadLocatorService must match the 4,4,2,5 rotational layout and reject empty stationType.");

        // 7. SurfaceNavigationService: negative heading wrap & NaN/Infinity guards
        var navSol = SurfaceNavigationService.Compute(0, 0, -45.0, 0, 1, 1_000_000.0);
        Assert(navSol.CompassTape.Contains("HDG 315°", StringComparison.Ordinal),
            $"Negative heading -45 must wrap to 315°, got '{navSol.CompassTape}'.");
        Assert(SurfaceNavigationService.FormatDistance(double.NaN) == "0 m" &&
               double.IsFinite(SurfaceNavigationService.Compute(double.NaN, 0, double.NaN, 1, 1, 1000).DistanceMeters),
            "SurfaceNavigationService must sanitize non-finite coordinates and distances.");

        // 8. EngineeringWishlistService & ModuleDisplayCatalog
        var fsdBp = EngineeringWishlistService.Catalog.First(b => b.Id == "fsd_range_g5");
        Assert(!fsdBp.Ingredients.ContainsKey("Magnetic Emitter Coil"),
            "fsd_range_g5 must not include erroneous Magnetic Emitter Coil commodity.");

        var invState = new ShipState();
        invState.MaterialsInventory.Add(new MaterialItem { Name = "industrialfirmware", DisplayName = "Cracked Industrial Firmware", Category = "Encoded", Count = 10 });
        invState.MaterialsInventory.Add(new MaterialItem { Name = "fedcorecomposites", DisplayName = "Core Dynamics Composites", Category = "Manufactured", Count = 7 });
        var wishRows = EngineeringWishlistService.Evaluate(new[] { "thrusters_dirty_g5", "hull_heavy_g5" }, invState);
        Assert(wishRows.Any(r => r.MaterialName == "Cracked Industrial Firmware" && r.Owned == 10) &&
               wishRows.Any(r => r.MaterialName == "Core Dynamics Composites" && r.Owned == 7),
            "Internal material aliases must map industrialfirmware and fedcorecomposites cleanly.");

        Assert(ModuleDisplayCatalog.Format("hpt_guardian_gausscannon_fixed_medium", "en-GB").Contains("Gauss", StringComparison.OrdinalIgnoreCase) &&
               ModuleDisplayCatalog.Format("int_shieldgenerator_size5_class5_strong", "en-GB").Contains("Prismatic", StringComparison.OrdinalIgnoreCase) &&
               ModuleDisplayCatalog.Format("int_shieldgenerator_size5_class3_fast", "en-GB").Contains("Bi-Weave", StringComparison.OrdinalIgnoreCase),
            "ModuleDisplayCatalog must match Guardian Gauss/Shard cannons before Cannon and strip size/class tokens for Prismatic/Bi-Weave shields.");

        // 9. ShipLoadoutExportService: cosmetic/livery slot stripping
        const string sampleLoadoutJson =
            """{"Ship":"Mandalay","Modules":[{"Slot":"PowerPlant","Item":"int_powerplant_size5_class5"},{"Slot":"PaintJob","Item":"paint_01"},{"Slot":"Decal1","Item":"decal_01"},{"Slot":"ShipKitSpoiler","Item":"kit_01"},{"Slot":"Bobble01","Item":"bobble_01"},{"Slot":"ShipNameplate0","Item":"nameplate"},{"Slot":"WeaponColour","Item":"wc_01"},{"Slot":"EngineColour","Item":"ec_01"},{"Slot":"Voicepack","Item":"vp_01"},{"Slot":"VesselVoice","Item":"vv_01"},{"Slot":"StringLights","Item":"sl_01"},{"Slot":"CockpitBanner","Item":"cb_01"}]}""";
        string? edsyUrl = ShipLoadoutExportService.BuildEdsyUrl(sampleLoadoutJson);
        Assert(!string.IsNullOrWhiteSpace(edsyUrl) && edsyUrl.Contains("#/I=", StringComparison.Ordinal),
            "BuildEdsyUrl must return a valid compressed payload URL.");
        byte[] gzBytes = Convert.FromBase64String(Uri.UnescapeDataString(edsyUrl!.Split("#/I=")[1]));
        using var gzStream = new GZipStream(new MemoryStream(gzBytes), CompressionMode.Decompress);
        using var sr = new StreamReader(gzStream, Encoding.UTF8);
        string decodedLoadout = sr.ReadToEnd();
        Assert(decodedLoadout.Contains("PowerPlant", StringComparison.Ordinal) &&
               !decodedLoadout.Contains("PaintJob", StringComparison.Ordinal) &&
               !decodedLoadout.Contains("CockpitBanner", StringComparison.Ordinal) &&
               !decodedLoadout.Contains("StringLights", StringComparison.Ordinal),
            "ShipLoadoutExportService must strip cosmetic/livery slots while preserving functional modules.");

        // 10. GameHudThemeImportService: NaN vector guard, luminance lift, and <GUIColour>/<Default> scoping
        const string nanXml = "<GraphicsConfig><GUIColour><Default><MatrixRed>NaN, 0, 0</MatrixRed><MatrixGreen>0, 1, 0</MatrixGreen><MatrixBlue>0, 0, 1</MatrixBlue></Default></GUIColour></GraphicsConfig>";
        Assert(!GameHudThemeImportService.TryParseGraphicsOverrideXml(nanXml, out _, out _),
            "TryParseGraphicsOverrideXml must reject non-finite NaN vectors.");

        const string blackXml = "<GraphicsConfig><GUIColour><Default><MatrixRed>0, 0, 0</MatrixRed><MatrixGreen>0, 0, 0</MatrixGreen><MatrixBlue>0, 0, 0</MatrixBlue></Default></GUIColour></GraphicsConfig>";
        Assert(GameHudThemeImportService.TryParseGraphicsOverrideXml(blackXml, out string liftPrimary, out _) &&
               !string.Equals(liftPrimary, "#000000", StringComparison.OrdinalIgnoreCase),
            $"Zero/black matrix must be lifted for legibility, got '{liftPrimary}'.");

        const string scopedXml = "<GraphicsConfig><OtherSection><Default><MatrixRed>0, 1, 0</MatrixRed><MatrixGreen>0, 1, 0</MatrixGreen><MatrixBlue>0, 1, 0</MatrixBlue></Default></OtherSection><GUIColour><Default><MatrixRed>0, 0, 1</MatrixRed><MatrixGreen>0, 1, 0</MatrixGreen><MatrixBlue>1, 0, 0</MatrixBlue></Default></GUIColour></GraphicsConfig>";
        Assert(GameHudThemeImportService.TryParseGraphicsOverrideXml(scopedXml, out string scopedPrimary, out _) &&
               string.Equals(scopedPrimary, "#0071FF", StringComparison.OrdinalIgnoreCase),
            $"GUIColour/Default must take precedence over unrelated Default nodes, got '{scopedPrimary}'.");
    }

    // ─────────────────────────────────────────────────────────────────────
    // 43. Block E Integrations, Discord, Galpedia, Spansh, CAPI & Update Hardening
    // ─────────────────────────────────────────────────────────────────────
    private sealed class LambdaHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private static async Task TestBlockEIntegrationsHardeningAsync()
    {
        // 1. JsonElementExtensions non-object & NaN/Infinity guards
        using (var nullDoc = JsonDocument.Parse("null"))
        {
            Assert(JsonElementExtensions.GetStr(nullDoc.RootElement, "x") is null &&
                   JsonElementExtensions.GetInt(nullDoc.RootElement, "x") is null &&
                   JsonElementExtensions.GetLong(nullDoc.RootElement, "x") is null &&
                   JsonElementExtensions.GetDouble(nullDoc.RootElement, "x") is null,
                "JsonElementExtensions must return null safely on non-Object JsonElement.");
        }
        using (var nanDoc = JsonDocument.Parse("""{"d":"NaN","inf":"Infinity","ok":42.5}"""))
        {
            Assert(JsonElementExtensions.GetDouble(nanDoc.RootElement, "d") is null &&
                   JsonElementExtensions.GetDouble(nanDoc.RootElement, "inf") is null &&
                   JsonElementExtensions.GetDouble(nanDoc.RootElement, "ok") == 42.5,
                "JsonElementExtensions.GetDouble must reject NaN and Infinity.");
        }

        // 2. DiscordIntegrationService: webhook validation, IPC CLOSE/oversized framing, clamping & filename sanitization
        Assert(DiscordIntegrationService.IsValidDiscordWebhookUrl("https://discord.com/api/webhooks/123456789012345678/AbCdEfGhIjKlMnOpQrStUvWxYz012345", out _),
            "Valid Discord webhook URL must be accepted.");
        Assert(!DiscordIntegrationService.IsValidDiscordWebhookUrl("https://evil.discord.com/api/webhooks/123456789012345678/AbCdEfGhIjKlMnOpQrStUvWxYz012345", out _) &&
               !DiscordIntegrationService.IsValidDiscordWebhookUrl("https://discord.com:8443/api/webhooks/123456789012345678/AbCdEfGhIjKlMnOpQrStUvWxYz012345", out _) &&
               !DiscordIntegrationService.IsValidDiscordWebhookUrl("https://user@discord.com/api/webhooks/123456789012345678/AbCdEfGhIjKlMnOpQrStUvWxYz012345", out _) &&
               !DiscordIntegrationService.IsValidDiscordWebhookUrl("https://discord.com/api/vfoo/other/webhooks/bad", out _),
            "Unauthorized Discord subdomain, non-default port, UserInfo, or malformed path must be rejected.");

        byte[] closeFrame = DiscordIntegrationService.BuildIpcFrame(2, "{}");
        using (var closeMs = new MemoryStream(closeFrame))
            Assert(!await DiscordIntegrationService.DrainIpcResponseAsync(closeMs, CancellationToken.None),
                "Discord IPC CLOSE frame (opCode=2) must fail handshake drain.");

        byte[] hugeHeader = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(hugeHeader.AsSpan(0, 4), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(hugeHeader.AsSpan(4, 4), 100_000);
        using (var hugeMs = new MemoryStream(hugeHeader))
            Assert(!await DiscordIntegrationService.DrainIpcResponseAsync(hugeMs, CancellationToken.None),
                "Oversized Discord IPC frame (>65536 bytes) must fail cleanly.");

        Assert(DiscordIntegrationService.SanitizeAttachmentFileName("..\\..\\evil\"pic\r\n.jpg") == "evil_pic_.jpg",
            "Discord attachment filename must strip path separators, quotes, and CR/LF.");
        Assert(DiscordIntegrationService.ClampPresenceField("X").Length == 2 &&
               DiscordIntegrationService.ClampPresenceField(new string('A', 200)).Length == 128,
            "Discord presence fields must clamp cleanly to 2..128 characters.");

        // 3. GalpediaService: URL sanitization (remote & disk cache), opt-in enforcement, short-token fix, CuratedLore precedence
        Assert(GalpediaService.SanitizeHttpsUrl("file:///C:/Windows/System32/cmd.exe", "wikipedia.org") == "" &&
               GalpediaService.SanitizeHttpsUrl("https://evil.example.com/wiki/Test", "wikipedia.org") == "" &&
               GalpediaService.SanitizeHttpsUrl("https://en.wikipedia.org/wiki/Galileo_Galilei", "wikipedia.org").StartsWith("https://en.wikipedia.org/", StringComparison.Ordinal),
            "GalpediaService.SanitizeHttpsUrl must only permit clean HTTPS URLs on allowlisted domains.");

        string tempDir = Path.Combine(Path.GetTempPath(), $"HUDnopy_BlockE_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string badCachePath = Path.Combine(tempDir, "galpedia_cache.json");
            await File.WriteAllTextAsync(badCachePath,
                """{"en|Fake Station":{"StationName":"Fake Station","QueryName":"Fake","Title":"Fake","Subtitle":"","Summary":"Ok","Source":"Wikipedia (en)","ArticleUrl":"file:///C:/calc.exe","InaraUrl":"http://evil.local","ThumbnailUrl":"javascript:alert(1)","Language":"en-GB","Found":true}}""");
            int galpediaHttpHits = 0;
            using var countingHttp = new HttpClient(new LambdaHttpMessageHandler(_ =>
            {
                Interlocked.Increment(ref galpediaHttpHits);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));
            using (var galDisabled = new GalpediaService(countingHttp, badCachePath, isEnabled: () => false))
            {
                var cachedEvil = await galDisabled.LookupStationAsync("Fake Station", "en-GB");
                Assert(cachedEvil.ArticleUrl == "" && cachedEvil.ThumbnailUrl == "" && cachedEvil.InaraUrl.StartsWith("https://inara.cz/", StringComparison.Ordinal),
                    "Malicious URLs loaded from Galpedia disk cache must be stripped.");

                var curatedOffline = await galDisabled.LookupStationAsync("Galileo's Rest", "en-GB");
                Assert(!curatedOffline.Found && galpediaHttpHits == 0,
                    "Opt-out Galpedia must execute 0 HTTP requests for non-curated lookup.");
                var iconicCurated = await galDisabled.LookupStationAsync("Jameson Memorial", "en-GB");
                Assert(iconicCurated.Found && galpediaHttpHits == 0,
                    "CuratedLore must still resolve offline with 0 HTTP requests.");
            }

            // Negative disk cache entry must NOT shadow CuratedLore & search short tokens must NOT vacuously match
            await File.WriteAllTextAsync(badCachePath,
                """{"en|Jameson Memorial":{"StationName":"Jameson Memorial","QueryName":"Jameson","Title":"Jameson Memorial","Subtitle":"","Summary":"","Source":"","ArticleUrl":"","InaraUrl":"","ThumbnailUrl":"","Language":"en-GB","Found":false}}""");
            using (var galShortTok = new GalpediaService(countingHttp, badCachePath, isEnabled: () => true))
            {
                var lorePriority = await galShortTok.LookupStationAsync("Jameson Memorial", "en-GB");
                Assert(lorePriority.Found && lorePriority.Source == "Elite Lore",
                    "CuratedLore must take priority over stale cached negative entries.");
            }

            // Verify HTTP search result title check rejects unrelated articles for short tokens like "J. K. Station"
            string cleanCache = Path.Combine(tempDir, "galpedia_short.json");
            using var searchHttp = new HttpClient(new LambdaHttpMessageHandler(req =>
            {
                string u = req.RequestUri!.AbsoluteUri;
                if (u.Contains("/api.php?", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"query":{"search":[{"title":"Completely Unrelated Topic"}]}}""", Encoding.UTF8, "application/json")
                    };
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));
            using (var galSearch = new GalpediaService(searchHttp, cleanCache, isEnabled: () => true))
            {
                var shortRes = await galSearch.LookupStationAsync("J. K. Terminal", "en-GB");
                Assert(!shortRes.Found, "Short-token Galpedia subject must not vacuously match unrelated Wikipedia titles.");
            }

            // 4. EdastroCanonnService: skip missing/non-finite DSSA coords + NaN SortByDistance resilience
            string dssaJson = """[{"callsign":"NO-COORDS","name":"Missing","system":"S1"},{"callsign":"NAN-01","name":"Bad","system":"S2","x":"NaN","y":1,"z":2},{"callsign":"OK-01","name":"Good","system":"Sol","x":3,"y":4,"z":0}]""";
            var parsedDssa = EdastroCanonnService.ParseDssaJson(dssaJson);
            Assert(parsedDssa.Count == 1 && parsedDssa[0].Callsign == "OK-01",
                $"ParseDssaJson must skip carriers lacking finite 3D coords, got {parsedDssa.Count}.");
            var sortedNaN = EdastroCanonnService.SortByDistance(
                new[] { new DssaCarrierItem("BAD", "B", "S", "R", "Op", 0, double.NaN, 0, 0), parsedDssa[0] }, 0, 0, 0, 10);
            Assert(sortedNaN.Count == 1 && sortedNaN[0].Callsign == "OK-01" && sortedNaN[0].DistanceLy == 5.0,
                "SortByDistance must filter non-finite carrier coordinates cleanly.");

            // 5. ArdentMarketService: path traversal guard + malformed JSON does not overwrite offers + non-finite distance guard
            Assert(!ArdentMarketService.TryParseOffers("Platinum", "sell", "NOT JSON", out _),
                "Malformed Ardent response must return false from TryParseOffers.");
            var ardentGood = ArdentMarketService.ParseOffers("Platinum", "sell", """[{"systemName":"Lave","stationName":"Lave Station","distance":"NaN","sellPrice":250000,"demand":100}]""");
            Assert(ardentGood.Count == 1 && double.IsFinite(ardentGood[0].DistanceLy) && ardentGood[0].DistanceLy == 0,
                "ArdentMarketService must normalize non-finite distance to 0.");

            var cfgPath = Path.Combine(tempDir, "cfg_blocke.json");
            var cfg = new ConfigService(cfgPath);
            cfg.Current.JournalFolderPath = tempDir;
            cfg.Current.CaptureUnhandledEvents = false;
            var bindings = new BindingsService(cfg);
            var inputSim = new InputSimulatorService(bindings, cfg);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub);

            var prevFactory = HttpClientHeaderDefaults.TestHttpHandlerFactory;
            try
            {
                int bgsMode = 0;
                int bgsHits = 0;
                int bgsConflictEvents = 0;
                int ardentHits = 0;
                HttpClientHeaderDefaults.TestHttpHandlerFactory = () => new LambdaHttpMessageHandler(req =>
                {
                    string u = req.RequestUri!.AbsoluteUri;
                    if (u.Contains("elitebgs.app", StringComparison.OrdinalIgnoreCase))
                    {
                        Interlocked.Increment(ref bgsHits);
                        if (bgsMode == 0)
                        {
                            return new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent("""{"docs":[{"name":"Sirius Corp","faction_presence":[{"system_name":"Sirius","influence":0.55,"state":"War"}]}]}""", Encoding.UTF8, "application/json")
                            };
                        }
                        return new HttpResponseMessage(bgsMode == 2 ? HttpStatusCode.TooManyRequests : HttpStatusCode.InternalServerError);
                    }
                    if (u.Contains("ardent-insight.com", StringComparison.OrdinalIgnoreCase))
                    {
                        Interlocked.Increment(ref ardentHits);
                        return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                    }
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                });

                cfg.Current.EnableEliteBgsWatchlist = true;
                cfg.Current.EliteBgsWatchedFactions = "Sirius Corp";
                using (var bgs = new EliteBgsWatchlistService(cfg, watcher))
                {
                    bgs.ConflictDetected += _ => Interlocked.Increment(ref bgsConflictEvents);
                    var (ok1, items1, _) = await bgs.RefreshAsync();
                    Assert(ok1 && items1.Count == 1 && bgsConflictEvents == 1, "Initial BGS poll should record Sirius Corp conflict.");

                    bgsMode = 1; // 500 transient error (no rate-limit cooldown)
                    var (ok2, items2, _) = await bgs.RefreshAsync();
                    Assert(!ok2 && items2.Count == 1, "Transient 500 failure must preserve previous BGS presences.");

                    bgsMode = 0; // immediate recovery
                    var (ok3, _, _) = await bgs.RefreshAsync();
                    Assert(ok3 && bgsConflictEvents == 1, "Conflict notifications must NOT re-fire after transient failure recovery.");

                    bgsMode = 2; // 429 triggers active cooldown
                    var (ok4, items4, _) = await bgs.RefreshAsync();
                    int hitsAfter429 = Volatile.Read(ref bgsHits);
                    var (ok5, _, _) = await bgs.RefreshAsync();
                    Assert(!ok4 && items4.Count == 1 && !ok5 && Volatile.Read(ref bgsHits) == hitsAfter429,
                        "HTTP 429 must activate cooldown and skip immediate redundant BGS queries.");
                }

                cfg.Current.EnableArdentMarketApi = true;
                using (var ardent = new ArdentMarketService(cfg, watcher))
                {
                    var (dotOk, _, _) = await ardent.SearchCommodityAsync("..", "sell", "Sol");
                    Assert(!dotOk && ardentHits == 0, "Dot-segment commodity '..' must be rejected locally.");

                    var (errOk, _, _) = await ardent.SearchCommodityAsync("Low Temperature Diamonds", "sell", "Sol");
                    Assert(!errOk && ardentHits == 1, "Non-404 (500) Ardent failure must NOT fire duplicate fallback request.");
                }
            }
            finally
            {
                HttpClientHeaderDefaults.TestHttpHandlerFactory = prevFactory;
            }

            // 6. GalnetService: HTML entity decoding + script/style removal
            Assert(GalnetService.CleanPlainText("GalNet &amp; Co&#039;s <b>News</b>") == "GalNet & Co's News" &&
                   GalnetService.CleanHtml("<script>alert(1)</script><style>.x{}</style><p>Line 1<br/>Line 2</p>\r\n\r\n<!--c-->") == "Line 1\nLine 2",
                "GalnetService must decode entities in titles and strip script/style/comments cleanly.");

            // 7. CommunitySyncService: sentinel rejection, EDDN codex/fssdiscovery schemas, inaraURL validation
            var msgCodex = new Dictionary<string, object?> { ["event"] = "CodexEntry" };
            var stCodex = new ShipState { CurrentSystem = "Sol", StarPos = [0, 0, 0], SystemAddress = "10477373803" };
            CommunitySyncService.AugmentEddnJournalMessage(msgCodex, "https://eddn.edcd.io/schemas/codexentry/1", stCodex);
            Assert(msgCodex.ContainsKey("System") && !msgCodex.ContainsKey("StarSystem") && msgCodex.ContainsKey("StarPos"),
                "codexentry/1 must inject 'System' and 'StarPos' (not 'StarSystem').");

            var msgFss = new Dictionary<string, object?> { ["event"] = "FSSDiscoveryScan" };
            CommunitySyncService.AugmentEddnJournalMessage(msgFss, "https://eddn.edcd.io/schemas/fssdiscoveryscan/1", new ShipState { CurrentSystem = "---", StarPos = [1, 2, 3] });
            Assert(!msgFss.ContainsKey("StarSystem") && msgFss.ContainsKey("StarPos"),
                "fssdiscoveryscan/1 must reject '---' sentinel StarSystem while injecting finite StarPos.");

            Assert(!HttpClientHeaderDefaults.IsValidCommanderName("CMDR DESCONOCIDO") &&
                   HttpClientHeaderDefaults.IsValidCommanderName("CMDR AlonsoLP"),
                "Sentinel commander name 'CMDR DESCONOCIDO' must be rejected.");

            Assert(CommunitySyncService.SanitizeInaraProfileUrl("file:///C:/evil.exe", "AlonsoLP").StartsWith("https://inara.cz/elite/cmdr/?search=AlonsoLP", StringComparison.Ordinal) &&
                   CommunitySyncService.SanitizeInaraProfileUrl("https://inara.cz/elite/cmdr/12345/", "AlonsoLP") == "https://inara.cz/elite/cmdr/12345/",
                "SanitizeInaraProfileUrl must enforce https://inara.cz host.");

            // 8. SpanshSystemDataService: carrier service object without 'name', null source/dest, finite checks
            using (var carrierDoc = JsonDocument.Parse("""{"results":[{"name":"X1Y-2Z3","system_name":"Sol","distance":"NaN","services":[{"id":1},"Refuel"]}]}"""))
            {
                var carriers = SpanshSystemDataService.ParseCarrierSearchResults(carrierDoc.RootElement);
                Assert(carriers.Count == 1 && carriers[0].ServicesSummary == "Refuel",
                    "ParseCarrierSearchResults must survive service objects missing 'name'.");
            }
            using (var tradeDoc = JsonDocument.Parse("""{"result":[{"source":null,"destination":null,"distance":12.3,"total_profit":50000,"commodities":[null,{"name":"Gold","amount":10}]}]}"""))
            {
                var hops = SpanshSystemDataService.ParseTradeRouteHops(tradeDoc.RootElement);
                Assert(hops.Count == 1 && hops[0].Commodity.Contains("Gold ×10", StringComparison.Ordinal),
                    "ParseTradeRouteHops must handle null source/destination and null commodity items.");
            }

            // 9. UpdateCheckService: full SemVer 2.0.0 pre-release & repo URL validation
            Assert(UpdateCheckService.IsNewerVersion("3.1.0-beta.1", "v3.1.0-beta.2") &&
                   UpdateCheckService.IsNewerVersion("3.1.0-beta.2", "v3.1.0-rc.1") &&
                   UpdateCheckService.IsNewerVersion("3.1.0-rc.1", "v3.1.0") &&
                   !UpdateCheckService.IsNewerVersion("3.1.0", "vv3.2.0") &&
                   !UpdateCheckService.IsNewerVersion("3.1.0", "3.2.0-"),
                "UpdateCheckService.IsNewerVersion must implement SemVer 2.0.0 pre-release ordering and reject malformed tags.");

            Assert(UpdateCheckService.SanitizeReleaseUrl("https://github.com/attacker/malware/releases/latest") == "https://github.com/AlonsoLP/HUDnopy/releases/latest" &&
                   UpdateCheckService.SanitizeReleaseUrl("https://github.com/AlonsoLP/HUDnopy/releases/tag/v1.0.0") == "https://github.com/AlonsoLP/HUDnopy/releases/tag/v1.0.0",
                "UpdateCheckService.SanitizeReleaseUrl must restrict release links to /AlonsoLP/HUDnopy/releases/.");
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
            // Drive-relative traversal & NUL char must not override or crash folder resolution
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
            string? repoRoot = null;
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "HUDnopy.csproj")))
                {
                    repoRoot = dir.FullName;
                    break;
                }
            }
            Assert(repoRoot is not null, "Could not locate repository root containing HUDnopy.csproj.");

            string swJs = File.ReadAllText(Path.Combine(repoRoot!, "Web", "sw.js"));
            Assert(swJs.Contains("url.origin !== self.location.origin", StringComparison.Ordinal),
                "Web/sw.js must reject cross-origin caching.");
            Assert(swJs.Contains("!resp.redirected", StringComparison.Ordinal) &&
                   swJs.Contains("no-store", StringComparison.Ordinal) &&
                   swJs.Contains("status: 503", StringComparison.Ordinal),
                "Web/sw.js must skip redirected/no-store responses and return 503 Response on offline miss.");

            string manifestJson = File.ReadAllText(Path.Combine(repoRoot!, "Web", "manifest.json"));
            Assert(!manifestJson.Contains("any maskable", StringComparison.Ordinal) &&
                   manifestJson.Contains("\"purpose\": \"any\"", StringComparison.Ordinal),
                "Web/manifest.json must declare purpose=\"any\" rather than combined \"any maskable\".");

            string stylesCss = File.ReadAllText(Path.Combine(repoRoot!, "Web", "styles.css"));
            Assert(!stylesCss.Contains("#33ffffff", StringComparison.OrdinalIgnoreCase),
                "Web/styles.css must not use invalid 8-digit hex #33ffffff.");
            Assert(stylesCss.Contains(".connection-badge.reconnectable", StringComparison.Ordinal) &&
                   stylesCss.Contains("min-height: 38px", StringComparison.Ordinal),
                "Web/styles.css must style .connection-badge.reconnectable with min-height: 38px.");

            string appJs = File.ReadAllText(Path.Combine(repoRoot!, "Web", "app.js"));
            Assert(appJs.Contains("function safeStorageGet(", StringComparison.Ordinal) &&
                   appJs.Contains("function safeStorageSet(", StringComparison.Ordinal) &&
                   appJs.Contains("function markWebWsBlocked(", StringComparison.Ordinal) &&
                   appJs.Contains("function safeHttpsUrl(", StringComparison.Ordinal) &&
                   appJs.Contains("function safeCsvCell(", StringComparison.Ordinal),
                "Web/app.js must define hardened safeStorage*, markWebWsBlocked, safeHttpsUrl, and safeCsvCell helpers.");
        }
        finally
        {
            WebHttpsCertificate.DisposeCachedCertificate();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static Task TestBlockHDesktopUiLocalizationAndDocsAsync()
    {
        // 1. LanguageCatalog boundary normalization & ResolveOrDefault safety
        Assert(!LanguageCatalog.TryNormalize("default", out _), "LanguageCatalog must reject 'default' instead of matching 'de-DE'.");
        Assert(!LanguageCatalog.TryNormalize("debug", out _), "LanguageCatalog must reject 'debug'.");
        Assert(!LanguageCatalog.TryNormalize("est", out _), "LanguageCatalog must reject ISO-639-2 'est' instead of matching 'es-ES'.");
        Assert(!LanguageCatalog.TryNormalize("fry", out _), "LanguageCatalog must reject 'fry' instead of matching 'fr-FR'.");
        Assert(LanguageCatalog.TryNormalize("de", out string deNorm) && deNorm == "de-DE", $"Expected 'de' -> 'de-DE', got '{deNorm}'.");
        Assert(LanguageCatalog.TryNormalize("es_MX", out string esNorm) && esNorm == "es-ES", $"Expected 'es_MX' -> 'es-ES', got '{esNorm}'.");
        Assert(LanguageCatalog.ResolveOrDefault("not-a-locale") == "en-GB", "ResolveOrDefault must fall back to 'en-GB' on invalid tag.");
        Assert(LanguageCatalog.ResolveOrDefault(null) == "en-GB", "ResolveOrDefault must fall back to 'en-GB' on null.");

        // 2. Malformed/null language resilience across CultureInfo-using Localization formatters
        var journalSample = new JournalEntryItem
        {
            Timestamp = "12:00:00",
            EventType = "FSDJump",
            SummaryKey = "fssCount",
            SummaryArguments = new object?[] { 12L },
            Summary = "12 bodies"
        };
        _ = JournalTranslations.Summary(journalSample, "not-a-culture");
        _ = OperationsTranslations.Expiry(DateTimeOffset.UtcNow, "invalid-locale");
        _ = SpanshTranslations.Present(new SpanshSystemDataState(SpanshSystemDataStatus.Ready, null, false), "invalid-locale");
        Assert(AlertTranslations.GetName("non-existent-alert", "invalid-locale") == "non-existent-alert",
            "AlertTranslations.GetName must return alertId fallback for unknown alert/locale without throwing.");

        // 3. ExplorationTranslations: Earthlike body, SupermassiveBlackHole, Wolf-Rayet subtypes, and decimal Eccentricity
        var sgrA = new ExplorationBodyItem
        {
            BodyName = "Sagittarius A*",
            StarType = "SupermassiveBlackHole",
            Eccentricity = 0.042
        };
        var sgrAView = ExplorationTranslations.Present(sgrA, "invalid-locale");
        Assert(sgrAView.Orbital.Contains("0.042", StringComparison.Ordinal),
            $"Expected decimal Eccentricity '0.042', got Orbital='{sgrAView.Orbital}'.");
        string blackHoleLabel = ExplorationTranslations.ForLanguage("en-GB")["blackHole"];
        Assert(sgrAView.Interest.Contains(blackHoleLabel, StringComparison.Ordinal),
            $"Expected SupermassiveBlackHole to be labeled '{blackHoleLabel}', got '{sgrAView.Interest}'.");

        var elw = new ExplorationBodyItem { BodyName = "Sol 3", PlanetClass = "Earthlike body" };
        var elwView = ExplorationTranslations.Present(elw, "en-GB");
        string elwLabel = ExplorationTranslations.ForLanguage("en-GB")["earthLike"];
        Assert(elwView.Interest.Contains(elwLabel, StringComparison.Ordinal),
            $"Expected 'Earthlike body' to match '{elwLabel}', got '{elwView.Interest}'.");

        var wnStar = new ExplorationBodyItem { BodyName = "WR Test", StarType = "WN" };
        var wnView = ExplorationTranslations.Present(wnStar, "en-GB");
        string wrLabel = ExplorationTranslations.ForLanguage("en-GB")["wolfRayet"];
        Assert(wnView.Interest.Contains(wrLabel, StringComparison.Ordinal),
            $"Expected StarType 'WN' to match '{wrLabel}', got '{wnView.Interest}'.");

        // 4. MainWindow.ParseGlobalHotkey supports Ctrl+Alt+O distinct from Ctrl+Alt+V, lowercase F-keys, and rejects modifierless/unknown keys
        var (_, vkOverlay) = HUDnopy.MainWindow.ParseGlobalHotkey("Ctrl+Alt+O");
        var (modsPtt, vkPtt) = HUDnopy.MainWindow.ParseGlobalHotkey("Ctrl+Alt+V");
        var (_, vkLowerF13) = HUDnopy.MainWindow.ParseGlobalHotkey("f13");
        var (modsBareV, vkBareV) = HUDnopy.MainWindow.ParseGlobalHotkey("V");
        var (modsTypo, vkTypo) = HUDnopy.MainWindow.ParseGlobalHotkey("ctlr+V");
        var (_, vkSignedF) = HUDnopy.MainWindow.ParseGlobalHotkey("F+1");
        Assert(vkOverlay == 0x4F && vkPtt == 0x56 && vkOverlay != vkPtt,
            $"Expected Ctrl+Alt+O -> 0x4F and Ctrl+Alt+V -> 0x56, got 0x{vkOverlay:X} and 0x{vkPtt:X}.");
        Assert(vkLowerF13 == 0x7C && (modsBareV, vkBareV) == (modsPtt, vkPtt) && (modsTypo, vkTypo) == (modsPtt, vkPtt) && vkSignedF == vkPtt,
            "ParseGlobalHotkey must accept lowercase F13 and fall back to default Ctrl+Alt+V on modifierless/typo/F+1 specs.");

        // 5. Static contracts: docs/callback.html, CI/release workflows, installer & MainWindow safe tree walk
        string? repoRoot = null;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "HUDnopy.csproj")))
            {
                repoRoot = dir.FullName;
                break;
            }
        }
        Assert(repoRoot is not null, "Could not locate repository root containing HUDnopy.csproj.");

        string callbackHtml = File.ReadAllText(Path.Combine(repoRoot!, "docs", "callback.html"));
        Assert(callbackHtml.Contains(@"/^\d{4,5}$/", StringComparison.Ordinal) &&
               callbackHtml.Contains("hasOwnProperty.call(i18n", StringComparison.Ordinal) &&
               callbackHtml.Contains("error_description", StringComparison.Ordinal),
            "docs/callback.html must validate port syntax cleanly, guard prototype lookup, and allowlist OAuth query parameters.");

        string ciYml = File.ReadAllText(Path.Combine(repoRoot!, ".github", "workflows", "ci.yml"));
        string relYml = File.ReadAllText(Path.Combine(repoRoot!, ".github", "workflows", "release.yml"));
        Assert(ciYml.Contains("node --check Web/sw.js", StringComparison.Ordinal) &&
               relYml.Contains("node --check Web/sw.js", StringComparison.Ordinal),
            "Both ci.yml and release.yml must verify Web/sw.js JS syntax.");

        string iss = File.ReadAllText(Path.Combine(repoRoot!, "installer", "HUDnopy.iss"));
        Assert(iss.Contains("[UninstallDelete]", StringComparison.Ordinal) &&
               iss.Contains("web-certificate.dat", StringComparison.Ordinal),
            "installer/HUDnopy.iss must clean transient runtime files in [UninstallDelete].");

        string mainXaml = File.ReadAllText(Path.Combine(repoRoot!, "MainWindow.xaml"));
        Assert(!mainXaml.Contains("{StaticResource HudSecondaryBrush}", StringComparison.Ordinal),
            "MainWindow.xaml must use DynamicResource for HudSecondaryBrush.");

        string v6Cs = File.ReadAllText(Path.Combine(repoRoot!, "UI", "MainWindow.V6Features.cs"));
        Assert(v6Cs.Contains("GetParentSafe(", StringComparison.Ordinal) &&
               v6Cs.Contains("LogicalTreeHelper.GetParent", StringComparison.Ordinal),
            "MainWindow.V6Features.cs must handle ContentElement nodes safely before VisualTreeHelper.GetParent.");

        return Task.CompletedTask;
    }

    private sealed class RecordingThemeApplier : IHudThemeApplier
    {
        public string? AccentHex { get; private set; }
        public string? SecondaryHex { get; private set; }
        public int CallCount { get; private set; }

        public void ApplyTheme(string accentHex, string secondaryHex)
        {
            AccentHex = accentHex;
            SecondaryHex = secondaryHex;
            CallCount++;
        }
    }

    private sealed class StubScreenCaptureProvider(byte[] payload) : IScreenCaptureProvider
    {
        public int LastMaxWidth { get; private set; }
        public long LastJpegQuality { get; private set; }

        public byte[]? CapturePrimaryScreenJpeg(int maxWidth = 1280, long jpegQuality = 78)
        {
            LastMaxWidth = maxWidth;
            LastJpegQuality = jpegQuality;
            return payload;
        }
    }

    private static void TestCoreArchitectureIsolation()
    {
        var coreAsm = typeof(ApplicationServices).Assembly;
        Assert(string.Equals(coreAsm.GetName().Name, "HUDnopy.Core", StringComparison.Ordinal),
            $"Expected core assembly 'HUDnopy.Core', got '{coreAsm.GetName().Name}'.");

        var forbiddenDesktopAssemblies = new[]
        {
            "PresentationFramework",
            "PresentationCore",
            "WindowsBase",
            "System.Windows.Forms",
            "System.Drawing",
            "System.Drawing.Common"
        };

        var coreRefs = coreAsm.GetReferencedAssemblies()
            .Select(static a => a.Name ?? "")
            .ToArray();

        foreach (string forbidden in forbiddenDesktopAssemblies)
        {
            Assert(!coreRefs.Any(r => string.Equals(r, forbidden, StringComparison.OrdinalIgnoreCase)),
                $"HUDnopy.Core must stay free of desktop UI framework reference '{forbidden}'.");
        }

        // Verify Directory.Build.props version parity between HUDnopy.Core and Desktop HUDnopy
        var desktopAsm = typeof(HUDnopy.App).Assembly;
        string? desktopInfo = desktopAsm
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;
        string expectedDesktopVer = string.IsNullOrWhiteSpace(desktopInfo)
            ? "0.0.0"
            : (desktopInfo.IndexOf('+') is int plus && plus >= 0 ? desktopInfo[..plus] : desktopInfo).Trim();

        Assert(!string.IsNullOrWhiteSpace(HttpClientHeaderDefaults.ProductVersion) &&
               HttpClientHeaderDefaults.ProductVersion != "0.0.0" &&
               HttpClientHeaderDefaults.ProductVersion != "1.0.0",
            $"HttpClientHeaderDefaults.ProductVersion must reflect Directory.Build.props version, got '{HttpClientHeaderDefaults.ProductVersion}'.");
        Assert(string.Equals(HttpClientHeaderDefaults.ProductVersion, expectedDesktopVer, StringComparison.Ordinal),
            $"Version mismatch between HUDnopy.Core ('{HttpClientHeaderDefaults.ProductVersion}') and Desktop ('{expectedDesktopVer}').");

        // Verify Web HUD favicon is embedded directly in HUDnopy.Core without WPF Application.GetResourceStream
        using (var icoStream = coreAsm.GetManifestResourceStream("HUDnopy.HUDnopy.ico"))
        {
            Assert(icoStream is not null, "HUDnopy.Core must embed HUDnopy.HUDnopy.ico for headless /favicon.ico serving.");
            byte[] header = new byte[4];
            int read = icoStream!.Read(header, 0, 4);
            Assert(read == 4 && header[0] == 0x00 && header[1] == 0x00 && header[2] == 0x01 && header[3] == 0x00,
                "Embedded HUDnopy.HUDnopy.ico stream must start with a valid ICO header.");
        }

        // Verify IHudThemeApplier & IScreenCaptureProvider ports decouple Core from WPF/WinForms
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_arch_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var themeApplier = new RecordingThemeApplier();
            var cfgSvc = new ConfigService(Path.Combine(tempDir, "config.json"), themeApplier);
            cfgSvc.ApplyThemeToApplication();
            Assert(themeApplier.CallCount == 1 &&
                   string.Equals(themeApplier.AccentHex, cfgSvc.Current.ThemeAccentHex, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(themeApplier.SecondaryHex, cfgSvc.Current.ThemeSecondaryHex, StringComparison.OrdinalIgnoreCase),
                "ConfigService.ApplyThemeToApplication() must delegate to injected IHudThemeApplier.");

            byte[] stubJpeg = { 0xFF, 0xD8, 0xFF, 0xE0 };
            var captureStub = new StubScreenCaptureProvider(stubJpeg);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfgSvc, new InputSimulatorService(new BindingsService(cfgSvc), cfgSvc), hub);
            var bindings = new BindingsService(cfgSvc);
            var inputSim = new InputSimulatorService(bindings, cfgSvc);
            using var spansh = new SpanshSystemDataService(cfgSvc, watcher);
            using var comm = new CommunitySyncService(cfgSvc, watcher, hub);
            using var galnet = new GalnetService();
            using var galStatus = new GalaxyStatusService();
            using var alerts = new AlertService(cfgSvc, watcher, hub);
            using var piper = new PiperTtsService();
            var speech = new AlertSpeechService(alerts, cfgSvc, piper);
            using var ai = new AiCopilotService(cfgSvc, watcher, bindings, inputSim, spansh, comm, galnet, galStatus, speech, hub)
            {
                ScreenCaptureProvider = captureStub
            };

            byte[]? captured = ai.CapturePrimaryScreenJpeg(640, 75);
            Assert(captured is not null && captured.SequenceEqual(stubJpeg) &&
                   captureStub.LastMaxWidth == 640 && captureStub.LastJpegQuality == 75,
                "AiCopilotService.CapturePrimaryScreenJpeg() must delegate cleanly to IScreenCaptureProvider.");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
