// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Tests/Suites/IntegrationsAndSyncTests.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Regression tests for opt-in community integrations (EDDN, EDSM, Inara, Spansh,
//              BGS, Ardent, EDAstro/Canonn, Discord, Galpedia, GalNet, UpdateCheck) and Block E.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;
using HUDnopy.Services;
using HUDnopy.Services.AiCopilot;
using HUDnopy.Services.Integrations;

namespace HUDnopy.Tests;

internal static partial class Program
{
    private static void TestExternalIntegrationsV3()
    {
        // 1. All external APIs must have unified opt-in toggles defaulting to false
        var cfg = new AppConfig();
        Assert(!cfg.EnableFrontierCapi, "EnableFrontierCapi should default to false.");
        Assert(!cfg.EnableEdsmSync, "EnableEdsmSync should default to false.");
        Assert(!cfg.EnableInaraSync, "EnableInaraSync should default to false.");
        Assert(!cfg.EnableEliteBgsWatchlist, "EnableEliteBgsWatchlist should default to false.");
        Assert(!cfg.EnableArdentMarketApi, "EnableArdentMarketApi should default to false.");
        Assert(!cfg.EnableEdastroDssa, "EnableEdastroDssa should default to false.");
        Assert(!cfg.EnableCanonnUpload, "EnableCanonnUpload should default to false.");
        Assert(!cfg.EnableDiscord, "EnableDiscord should default to false.");

        // 2. EliteBGS Watchlist parser & conflict detection
        var names = EliteBgsWatchlistService.ParseWatchedFactionNames("Pilots Federation, Dark Wheel; Sirius Corp");
        Assert(names.Count == 3, $"Expected 3 parsed factions, got {names.Count}.");
        using var bgsDoc = JsonDocument.Parse("""
            {"docs":[{"name":"The Dark Wheel","faction_presence":[{"system_name":"Shinrarta Dezhra","influence":0.425,"state":"War","active_states":[{"state":"War"}],"pending_states":[]}]}]}
            """);
        var bgsItems = EliteBgsWatchlistService.ParseFactionResponse(bgsDoc.RootElement);
        Assert(bgsItems.Count == 1 && bgsItems[0].HasConflict && bgsItems[0].InfluencePercent == 42.5,
            "EliteBGS parser failed to parse faction presence and conflict flag.");

        // 3. Ardent Insight parser & sorting
        string ardentJson = """
            [
              {"systemName":"Sol","stationName":"Abraham Lincoln","distance":12.4,"sellPrice":280000,"demand":500,"maxLandingPadSize":"L"},
              {"systemName":"Lave","stationName":"Lave Station","distance":80.0,"sellPrice":310000,"demand":1200,"maxLandingPadSize":"L"}
            ]
            """;
        var offers = ArdentMarketService.ParseOffers("Platinum", "sell", ardentJson);
        Assert(offers.Count == 2 && offers[0].SystemName == "Lave" && offers[0].Price == 310000,
            "Ardent Market parser failed to sort sell offers by highest price.");

        // 4. EDAstro DSSA 3D Euclidean distance sorting
        var carriers = new[]
        {
            new DssaCarrierItem("X1A-001", "Far Carrier", "Beagle Point", "The Abyss", "Operational", 0, 1000, 0, 0),
            new DssaCarrierItem("X2B-002", "Near Carrier", "Colonia", "Inner Orion Spur", "Operational", 0, 3, 4, 0)
        };
        var sortedDssa = EdastroCanonnService.SortByDistance(carriers, 0, 0, 0, 5);
        Assert(sortedDssa.Count == 2 && sortedDssa[0].Callsign == "X2B-002" && Math.Abs(sortedDssa[0].DistanceLy - 5.0) < 0.01,
            "DSSA 3D Euclidean distance sorting failed.");

        // 5. Discord IPC binary framing & presence text
        byte[] frame = DiscordIntegrationService.BuildIpcFrame(1, "{\"ok\":true}");
        Assert(frame.Length == 8 + 11 && frame[0] == 1 && frame[4] == 11, "Discord IPC frame header encoding mismatch.");
        var (details, stateLine) = DiscordIntegrationService.BuildPresenceText(new ShipState
        {
            CurrentSystem = "Sol",
            StationName = "Galileo",
            ShipType = "Krait MkII",
            RawFlags = (uint)EliteStatusFlags.Docked
        });
        Assert(details.Contains("Galileo") && stateLine.Contains("Krait MkII"), "Discord presence text formatting mismatch.");

        // 6. Inara deep-link URL builder
        string inaraUrl = CommunitySyncService.BuildInaraDeepLink("system", "Shinrarta Dezhra");
        Assert(inaraUrl == "https://inara.cz/elite/starsystem/?search=Shinrarta%20Dezhra", $"Unexpected Inara URL: {inaraUrl}");
    }

    private static async Task TestOptInIsolationAndDisposeAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_optin_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var cfgSvc = CreateIsolatedConfig(tempDir);
            cfgSvc.Current.EnableFrontierCapi = false;
            cfgSvc.Current.EnableEddnUpload = false;
            cfgSvc.Current.EnableEdsmSync = false;
            cfgSvc.Current.EnableInaraSync = false;
            cfgSvc.Current.EnableSpanshSystemData = false;
            cfgSvc.Current.EnableEliteBgsWatchlist = false;
            cfgSvc.Current.EnableArdentMarketApi = false;
            cfgSvc.Current.EnableEdastroDssa = false;
            cfgSvc.Current.EnableCanonnUpload = false;
            cfgSvc.Current.EnableDiscord = false;

            var bindings = new BindingsService(cfgSvc);
            using var inputSim = new InputSimulatorService(bindings, cfgSvc);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfgSvc, inputSim, hub);
            using var spansh = new SpanshSystemDataService(cfgSvc, watcher);
            using var commSync = new CommunitySyncService(cfgSvc, watcher, hub);
            using var capi = new FrontierCapiService(cfgSvc, watcher, hub);
            using var bgs = new EliteBgsWatchlistService(cfgSvc, watcher);
            using var ardent = new ArdentMarketService(cfgSvc, watcher);
            using var edastro = new EdastroCanonnService(cfgSvc, watcher, hub);
            using var discord = new DiscordIntegrationService(cfgSvc, watcher, hub, bgs);

            var sw = Stopwatch.StartNew();
            Assert(!(await spansh.SearchNearestServicesAsync("tritium", "Sol", null)).Success, "Spansh nearest must block when disabled.");
            Assert(!(await spansh.PlotSpanshRouteAsync("neutron", "Sol", "Colonia", 50)).Success, "Spansh route must block when disabled.");
            Assert(!(await spansh.PlotTradeRouteAsync("Sol", "Galileo", 100, 1_000_000, 30, true)).Success, "Spansh trade must block when disabled.");
            Assert(await commSync.FetchEdsmSystemIntelAsync("Sol") is null, "EDSM intel must return null when disabled.");
            Assert(await commSync.FetchEdsmDiscoveryAndFactionsAsync("Sol") is null, "EDSM discovery must return null when disabled.");
            Assert(!(await commSync.FetchInaraCommanderProfileAsync("Test")).Success, "Inara profile must block when disabled.");
            Assert(!(await capi.SyncAllAsync()).Success, "Frontier cAPI must block when disabled.");
            Assert(!(await bgs.RefreshAsync()).Success, "EliteBGS must block when disabled.");
            Assert(!(await ardent.SearchCommodityAsync("Platinum")).Success, "Ardent must block when disabled.");
            Assert(!(await edastro.GetNearestDssaCarriersAsync()).Success, "EDAstro DSSA must block when disabled.");
            Assert(!(await discord.SendWebhookAsync("Test", "Body")).Success, "Discord webhook must block when disabled.");
            sw.Stop();
            Assert(sw.ElapsedMilliseconds < 500, $"Disabled opt-in calls took too long ({sw.ElapsedMilliseconds} ms), suggesting unexpected network I/O.");

            // Double-Dispose idempotency check across all services
            using var piper = new PiperTtsService();
            using var whisper = new WhisperSttService();
            using var radio = new CockpitRadioService(cfgSvc);
            IDisposable[] disposables = [discord, edastro, ardent, bgs, capi, commSync, spansh, watcher, piper, whisper, radio];
            foreach (var d in disposables)
            {
                d.Dispose();
                d.Dispose();
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task TestMockedExternalHttpIntegrationsAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_mockhttp_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        int spanshPollCount = 0;
        int transientGetAttempts = 0;
        int post503Attempts = 0;

        HttpClientHeaderDefaults.RetryTimeProvider = new InstantTimeProvider();
        HttpClientHeaderDefaults.TestHttpHandlerFactory = () => new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri?.ToString() ?? "";

            // 0. Transient 503 retry verification: GET retries automatically, POST never duplicates
            if (url.Contains("transient-get.test", StringComparison.OrdinalIgnoreCase))
            {
                transientGetAttempts++;
                return transientGetAttempts == 1
                    ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("recovered") };
            }
            if (url.Contains("non-idempotent-post.test", StringComparison.OrdinalIgnoreCase))
            {
                post503Attempts++;
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            // 1. Spansh galaxy route POST -> job id, then poll queued -> ok with float fuel_used
            if (url.Contains("spansh.co.uk/api/generic/route", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"job":"job-test-123"}""", Encoding.UTF8, "application/json")
                };
            }
            if (url.Contains("spansh.co.uk/api/results/job-test-123", StringComparison.OrdinalIgnoreCase))
            {
                spanshPollCount++;
                string body = spanshPollCount == 1
                    ? """{"status":"queued"}"""
                    : """{"status":"ok","result":{"jumps":[{"name":"Sol","distance":0,"fuel_used":0},{"name":"Colonia","distance":22000.5,"neutron_star":true,"fuel_used":4.82}]}}""";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            }

            // 2. EDSM discovery + traffic + deaths + remote comment
            if (url.Contains("edsm.net/api-v1/system", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"name":"Sol","information":{"faction":"Mother Gaia"}}""", Encoding.UTF8, "application/json") };
            if (url.Contains("edsm.net/api-system-v1/bodies", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"bodies":[{"subType":"Earth-like world","terraformingState":""}]}""", Encoding.UTF8, "application/json") };
            if (url.Contains("edsm.net/api-system-v1/factions", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"factions":[{"name":"Mother Gaia","influence":0.72,"state":"Boom"}]}""", Encoding.UTF8, "application/json") };
            if (url.Contains("edsm.net/api-system-v1/traffic", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"traffic":{"day":120,"week":840}}""", Encoding.UTF8, "application/json") };
            if (url.Contains("edsm.net/api-system-v1/deaths", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"deaths":{"day":4,"week":19}}""", Encoding.UTF8, "application/json") };
            if (url.Contains("edsm.net/api-logs-v1/get-comment", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"comment":"Home base"}""", Encoding.UTF8, "application/json") };

            // 3. Ardent Insight 404 on stripped name -> 200 on raw fallback
            if (url.Contains("ardent-insight.com", StringComparison.OrdinalIgnoreCase))
            {
                if (url.Contains("lowtemperaturediamonds", StringComparison.OrdinalIgnoreCase))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""[{"systemName":"Sol","stationName":"Galileo","distance":12.4,"sellPrice":510000,"demand":800,"maxLandingPadSize":"L"}]""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        try
        {
            var cfgSvc = CreateIsolatedConfig(tempDir);
            cfgSvc.Current.EnableSpanshSystemData = true;
            cfgSvc.Current.EnableEdsmSync = true;
            cfgSvc.Current.EdsmCommanderName = "TestCmdr";
            cfgSvc.Current.EdsmApiKey = "fake-key";
            cfgSvc.Current.EnableArdentMarketApi = true;

            var bindings = new BindingsService(cfgSvc);
            using var inputSim = new InputSimulatorService(bindings, cfgSvc);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfgSvc, inputSim, hub);
            using var spansh = new SpanshSystemDataService(cfgSvc, watcher, new InstantTimeProvider());
            using var commSync = new CommunitySyncService(cfgSvc, watcher, hub);
            using var ardent = new ArdentMarketService(cfgSvc, watcher);

            // Spansh galaxy route with float fuel_used (4.82) must succeed without FormatException
            var (sOk, waypoints, sMsg) = await spansh.PlotSpanshRouteAsync("galaxy", "Sol", "Colonia", 65);
            Assert(sOk && waypoints.Count == 2 && waypoints[1].Details.Contains("4.8", StringComparison.Ordinal),
                $"Expected Spansh float fuel_used route success, got ok={sOk}, count={waypoints.Count}, msg='{sMsg}'.");

            // EDSM discovery + intel with RemoteComment
            var disc = await commSync.FetchEdsmDiscoveryAndFactionsAsync("Sol");
            Assert(disc is { IsKnownInEdsm: true, KnownBodiesCount: 1 } && disc.Factions.Count == 1,
                "Expected mocked EDSM discovery intel with 1 body and 1 faction.");
            var intel = await commSync.FetchEdsmSystemIntelAsync("Sol");
            Assert(intel is { TrafficDay: 120, DeathsDay: 4, RemoteComment: "Home base" },
                $"Expected mocked EDSM intel with RemoteComment, got {intel}.");

            // Ardent 404 fallback -> 200 success
            var (aOk, offers, aMsg) = await ardent.SearchCommodityAsync("Low Temperature Diamonds", "sell", "Sol");
            Assert(aOk && offers.Count == 1 && offers[0].Price == 510000,
                $"Expected Ardent 404 fallback to return 1 offer at 510,000 CR, got ok={aOk}, count={offers.Count}, msg='{aMsg}'.");

            // TransientHttpRetryHandler: GET recovers from 503 automatically; POST never duplicates
            using var retryClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(5));
            using var getResp = await retryClient.GetAsync("https://transient-get.test/ping");
            Assert(getResp.StatusCode == HttpStatusCode.OK && transientGetAttempts == 2,
                $"Expected GET to recover from transient 503 on attempt 2, got {getResp.StatusCode} ({transientGetAttempts} attempts).");
            using var postResp = await retryClient.PostAsync("https://non-idempotent-post.test/upload", new StringContent("{}"));
            Assert(postResp.StatusCode == HttpStatusCode.ServiceUnavailable && post503Attempts == 1,
                $"Expected POST not to retry on 503 (1 attempt), got {post503Attempts} attempts.");
        }
        finally
        {
            HttpClientHeaderDefaults.TestHttpHandlerFactory = null;
            HttpClientHeaderDefaults.RetryTimeProvider = TimeProvider.System;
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
            watcher.ApplyCapiEnrichment(s =>
            {
                s.CurrentSystem = "Hyades Sector DR-V c2-23";
                s.StarPos = [10, 20, 30];
            });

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

    private static void TestExternalDataUnificationAndToggleResilience()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_unify_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var cfg = new ConfigService(Path.Combine(tempDir, "config.json"));
            cfg.Current.JournalFolderPath = tempDir;
            cfg.Current.CaptureUnhandledEvents = false;
            var bindings = new BindingsService(cfg);
            var inputSim = new InputSimulatorService(bindings, cfg);
            var hub = new GameEventHub();

            // Write synthetic Journal with 1 local Earth-like body scan in system 123456
            string journalPath = Path.Combine(tempDir, "Journal.2026-11-22T230000.01.log");
            File.WriteAllLines(journalPath, new[]
            {
                """{"timestamp":"2026-11-22T23:00:01Z","event":"Location","StarSystem":"TestUnifySys","SystemAddress":123456}""",
                """{"timestamp":"2026-11-22T23:00:05Z","event":"Scan","StarSystem":"TestUnifySys","SystemAddress":123456,"BodyName":"TestUnifySys 1","BodyID":1,"PlanetClass":"Earth-like body","WasDiscovered":false,"WasMapped":false,"DistanceFromArrivalLS":420.0}"""
            });

            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub);
            watcher.RefreshStateForTest();

            Assert(watcher.State.ExplorationBodies.Count == 1, $"Expected 1 local body, got {watcher.State.ExplorationBodies.Count}");
            Assert(watcher.State.ExplorationBodies[0].DataSource == "Local", "Local scan must start with DataSource='Local'");
            Assert(watcher.State.SystemScannedBodies == 1, "SystemScannedBodies should be 1");

            // Merge Spansh snapshot containing the same body (BodyID 1) + 1 unscanned body (BodyID 2)
            var spanshSnap = new SpanshSystemSnapshot
            {
                Id64 = 123456,
                Name = "TestUnifySys",
                BodyCount = 2,
                StationCount = 0,
                FetchedAtUtc = DateTimeOffset.UtcNow,
                Bodies = new List<SpanshBodySummary>
                {
                    new("TestUnifySys 1", "Earth-like world", 425.0, false, BodyId: 1, SurfaceGravity: 9.81, SurfaceTemperature: 288),
                    new("TestUnifySys 2", "High metal content world", 850.0, true, BodyId: 2, SurfaceGravity: 19.61, SurfaceTemperature: 310)
                }
            };
            watcher.SyncSpanshSystemBodies(spanshSnap);

            Assert(watcher.State.ExplorationBodies.Count == 2, $"Expected 2 unified bodies (no duplicates), got {watcher.State.ExplorationBodies.Count}");
            Assert(watcher.State.SystemScannedBodies == 1, $"Spansh-only bodies must NOT inflate SystemScannedBodies (got {watcher.State.SystemScannedBodies})");
            var body1 = watcher.State.ExplorationBodies.First(b => b.BodyName == "TestUnifySys 1");
            var body2 = watcher.State.ExplorationBodies.First(b => b.BodyName == "TestUnifySys 2");
            Assert(body1.DataSource == "Local+Spansh", $"Expected Local+Spansh on merged body, got {body1.DataSource}");
            Assert(body1.PlanetClass == "Earth-like body" && body1.WasDiscovered == false, "Local Journal fields must take precedence over Spansh");
            Assert(body1.SurfaceGravity is > 9.0, "Missing local fields (gravity) should be enriched from Spansh");
            Assert(body2.DataSource == "Spansh" && body2.IsSpanshOnly, "Unscanned Spansh body must be tagged Spansh");

            // Disable Spansh (SyncSpanshSystemBodies(null)): Spansh-only body purged, Local body preserved!
            watcher.SyncSpanshSystemBodies(null);
            Assert(watcher.State.ExplorationBodies.Count == 1, $"Expected 1 body after Spansh disable, got {watcher.State.ExplorationBodies.Count}");
            Assert(watcher.State.ExplorationBodies[0].DataSource == "Local", "Local body must revert to DataSource='Local' when Spansh disabled");

            // Community Goals merge: cAPI authoritative + Inara non-authoritative preserves PlayerContribution
            watcher.MergeCommunityGoals(new[]
            {
                new CommunityGoalItem { Id = 777, Title = "Protect Trade", StarSystem = "Sol", CurrentTotal = 50000, PlayerContribution = 1200 }
            }, isAuthoritative: true);
            watcher.MergeCommunityGoals(new[]
            {
                new CommunityGoalItem { Id = 777, Title = "Protect Trade", StarSystem = "Sol", StationName = "Galileo", CurrentTotal = 49000, PlayerContribution = 0 },
                new CommunityGoalItem { Id = 888, Title = "Extra Inara CG", StarSystem = "Lave", CurrentTotal = 10000, PlayerContribution = 0 }
            }, isAuthoritative: false);

            Assert(watcher.State.CommunityGoals.Count == 2, $"Expected 2 merged CGs, got {watcher.State.CommunityGoals.Count}");
            var cg777 = watcher.State.CommunityGoals.First(g => g.Id == 777);
            Assert(cg777.PlayerContribution == 1200, $"Inara must never overwrite cAPI PlayerContribution (got {cg777.PlayerContribution})");
            Assert(cg777.StationName == "Galileo", "Inara should fill missing StationName metadata");

            // EDSM bodies fallback when Spansh is off: adds missing body 3 without duplicating body 1
            watcher.SyncEdsmSystemBodies("TestUnifySys", "123456", new[]
            {
                new SpanshBodySummary("TestUnifySys 1", "Earth-like world", 420.0, false, BodyId: 1),
                new SpanshBodySummary("TestUnifySys 3", "Water world", 1200.0, false, BodyId: 3)
            });
            Assert(watcher.State.ExplorationBodies.Count == 2, $"Expected 2 bodies (Local + EDSM fallback), got {watcher.State.ExplorationBodies.Count}");
            Assert(watcher.State.ExplorationBodies.Any(b => b.BodyName == "TestUnifySys 3" && b.DataSource == "EDSM"), "EDSM fallback body must be tagged EDSM");

            // Watched BGS faction marker & Inara profile merge + centralized toggle-off purge
            watcher.ApplyCapiEnrichment(st =>
            {
                st.SystemFactions = new List<SystemFactionItem> { new() { Name = "The Dark Wheel", InfluencePercent = 25.0, DataSource = "EDSM" } };
                st.WatchedBgsFactions = new List<EliteBgsFactionWatchItem> { new() { FactionName = "The Dark Wheel", SystemName = "TestUnifySys" } };
                st.InaraProfile = new InaraCommanderProfile { CommanderName = "TestCMDR", SquadronName = "TestWing", SquadronRank = "Leader", PreferredAllegiance = "Independent" };
                st.EdsmDiscoveryIntel = new EdsmSystemDiscoveryIntel { SystemName = "TestUnifySys", IsKnownInEdsm = true };
            });
            Assert(watcher.State.SystemFactions[0].IsWatched && watcher.State.SystemFactions[0].DisplayName.StartsWith("★"), "Watched faction must show ★ marker");
            Assert(watcher.State.CommanderProfile.Any(p => p.Category == "Inara" && p.Value.Contains("TestWing")), "Inara profile must merge into CommanderProfile");

            // Turning OFF EDSM, EliteBGS, and Inara purges their exclusive data while keeping Local body intact
            cfg.Current.EnableEdsmSync = false;
            cfg.Current.EnableEliteBgsWatchlist = false;
            cfg.Current.EnableInaraSync = false;
            cfg.Save();
            Assert(watcher.State.EdsmDiscoveryIntel is null, "EDSM intel must be purged when EDSM disabled");
            Assert(watcher.State.WatchedBgsFactions.Count == 0, "Watched BGS factions must be purged when EliteBGS disabled");
            Assert(watcher.State.InaraProfile is null && !watcher.State.CommanderProfile.Any(p => p.Category == "Inara"), "Inara rows must be purged when Inara disabled");
            Assert(watcher.State.ExplorationBodies.Count == 1 && watcher.State.ExplorationBodies[0].DataSource == "Local", "Only Local body must remain after disabling EDSM & Spansh");

            // 5. UnifiedDataMerger precedence tests: Journal > EliteBGS > EDSM, Journal > Spansh, Backpack+Locker, Carrier Cargo+Market
            var mergeState = new ShipState
            {
                CurrentSystem = "Sol",
                StationName = "Abraham Lincoln",
                AssignedLandingStationType = "Orbis Starport",
                Economy = "High Tech",
                RawFlags = (uint)EliteStatusFlags.Docked,
                SystemFactions = new List<SystemFactionItem>
                {
                    new() { Name = "Mother Gaia", InfluencePercent = 61.5, FactionState = "Boom", Government = "Democracy", MyReputation = 92, DataSource = "Local" },
                    new() { Name = "Sol Workers' Party", InfluencePercent = 20.0, FactionState = "None", DataSource = "EDSM" }
                }
            };
            var bgsWatch = new List<EliteBgsFactionWatchItem>
            {
                new() { FactionName = "Mother Gaia", SystemName = "Sol", InfluencePercent = 55.0, State = "Expansion", ActiveStates = "Boom, CivilLiberty", PendingStates = "Expansion" },
                new() { FactionName = "Sol Workers' Party", SystemName = "Sol", InfluencePercent = 24.5, State = "Election", ActiveStates = "Election" },
                new() { FactionName = "Remote Faction", SystemName = "Achenar", InfluencePercent = 40.0, State = "War" }
            };
            var unifiedFacs = UnifiedDataMerger.BuildUnifiedFactions(mergeState, bgsWatch, includeRemoteWatchlist: true);
            Assert(unifiedFacs.Count == 3, $"Expected 3 unified factions, got {unifiedFacs.Count}");
            var mg = unifiedFacs.First(f => f.Name == "Mother Gaia");
            Assert(Math.Abs(mg.InfluencePercent - 61.5) < 0.01 && mg.FactionState == "Boom", "Journal must take priority over EliteBGS for live influence/state");
            Assert(mg.ActiveStates.Contains("CivilLiberty") && mg.IsWatched && mg.DataSource == "Journal + EliteBGS", "EliteBGS must enrich active/pending states onto Journal row");
            var swp = unifiedFacs.First(f => f.Name == "Sol Workers' Party");
            Assert(Math.Abs(swp.InfluencePercent - 24.5) < 0.01 && swp.FactionState == "Election", "EliteBGS must take priority over EDSM fallback");

            var mergeSpanshSnap = new SpanshSystemSnapshot
            {
                Name = "Sol",
                Stations = new List<SpanshStationSummary>
                {
                    new("Abraham Lincoln", "Coriolis", "Earth", 500, "Mother Gaia"),
                    new("M.Gorbachev", "Orbis Starport", "Earth", 510, "Mother Gaia")
                }
            };
            var unifiedSts = UnifiedDataMerger.BuildUnifiedStations(mergeState, mergeSpanshSnap);
            Assert(unifiedSts.Count == 2, $"Expected 2 unified stations, got {unifiedSts.Count}");
            Assert(unifiedSts[0].Name == "Abraham Lincoln" && unifiedSts[0].IsDocked && unifiedSts[0].Type == "Orbis Starport" && unifiedSts[0].DataSource == "Journal + Spansh",
                "Docked Journal station must merge with Spansh and take priority for live Type/Docked");

            var onFoot = UnifiedDataMerger.BuildUnifiedOnFootInventory(
                new List<BackpackItem> { new() { Name = "graphene", DisplayName = "Graphene", Type = "Asset", Count = 3 } },
                new List<BackpackItem> { new() { Name = "graphene", DisplayName = "Graphene", Type = "Asset", Count = 12 } });
            Assert(onFoot.Count == 1 && onFoot[0].BackpackCount == 3 && onFoot[0].ShipLockerCount == 12 && onFoot[0].TotalCount == 15,
                "Backpack and ShipLocker must merge matching Odyssey items");

            var carrierInv = UnifiedDataMerger.BuildUnifiedCarrierInventory(
                new List<CarrierCargoItem> { new() { Commodity = "Tritium", Quantity = 1500, OriginSystem = "Sol" } },
                new List<CarrierMarketOrderItem> { new() { Commodity = "Tritium", OrderType = "Sell", Quantity = 500, Price = 75000 } });
            Assert(carrierInv.Count == 1 && carrierInv[0].StockQuantity == 1500 && carrierInv[0].OrderPrice == 75000 && carrierInv[0].DataSource == "Cargo + Market (cAPI)",
                "Carrier cargo and market orders must merge by commodity");

            var (routeRemoteFields, routeRemoteSources) = UnifiedDataMerger.MergeRouteSystemRemoteFields(
                new RouteSystemSpanshSummary("Sol", 40, 12, "Abraham Lincoln, M.Gorbachev", "Federation", "Democracy", "High Tech", "High", 22780000000, "Jerome Archer (Stronghold)"),
                new RouteSystemEdsmSummary("Sol", true, "Federation", "Democracy", "Service", "Medium", 1000, "Mother Gaia", 35, 10, "Galileo", "Earth (Earth-like world)"));
            Assert(routeRemoteSources.SequenceEqual(new[] { "Spansh", "EDSM" }), "Route remote merge must track Spansh + EDSM provenance");
            Assert(routeRemoteFields.Any(f => f.Label == "Economía" && f.Value == "High Tech"), "Spansh economy must take priority over EDSM");
            Assert(routeRemoteFields.Any(f => f.Label == "Descubrimiento EDSM" && f.Value.Contains("Conocido")), "EDSM discovery status must be included");
            Assert(routeRemoteFields.Any(f => f.Label == "Cuerpos destacados" && f.Value.Contains("Earth")), "EDSM notable bodies must complement Spansh");

            // 6. CarrierJournal.Apply must ignore SquadronCarrier and preserve cAPI CarrierState on CarrierLocation ID match/backfill
            var carrierTestState = new ShipState
            {
                Carrier = new CarrierState { Id = 0, Name = "HMS Vanguard", Callsign = "X1Y-2Z3", Fuel = 820, Balance = 1200000000, Capacity = 25000 }
            };
            using (var sqDoc = JsonDocument.Parse("""{"timestamp":"2026-11-28T16:00:00Z","event":"CarrierLocation","CarrierType":"SquadronCarrier","CarrierID":999999999,"StarSystem":"Colonia"}"""))
            {
                CarrierJournal.Apply(carrierTestState, "CarrierLocation", sqDoc.RootElement);
                Assert(carrierTestState.Carrier?.Name == "HMS Vanguard" && carrierTestState.Carrier?.Fuel == 820,
                    "SquadronCarrier CarrierLocation must never overwrite personal Fleet Carrier data");
            }
            using (var fcDoc = JsonDocument.Parse("""{"timestamp":"2026-11-28T16:01:00Z","event":"CarrierLocation","CarrierType":"FleetCarrier","CarrierID":3705123456,"StarSystem":"Sol"}"""))
            {
                CarrierJournal.Apply(carrierTestState, "CarrierLocation", fcDoc.RootElement);
                Assert(carrierTestState.Carrier?.Id == 3705123456 && carrierTestState.Carrier?.Name == "HMS Vanguard" && carrierTestState.Carrier?.Fuel == 820 && carrierTestState.Carrier?.System == "Sol",
                    "FleetCarrier CarrierLocation must backfill CarrierID and StarSystem without wiping cAPI fields");
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static async Task TestGalpediaServiceAsync()
    {
        // 1. Subject name extraction
        Assert(GalpediaService.ExtractSubjectName("Leonard Nimoy Station") == "Leonard Nimoy", "Expected 'Leonard Nimoy'.");
        Assert(GalpediaService.ExtractSubjectName("Bohdan Paczynski Research Outpost") == "Bohdan Paczynski", "Expected compound suffix strip.");
        Assert(GalpediaService.ExtractSubjectName("Galileo's Rest") == "Galileo", "Expected possessive strip.");
        Assert(GalpediaService.ExtractSubjectName("X1Y-2Z3") == "", "Fleet Carrier callsign should return empty.");
        Assert(GalpediaService.ExtractSubjectName("Jameson Memorial") == "Jameson Memorial", "Curated lore title should stay intact.");

        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_galpedia_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string tmpCache = Path.Combine(tempDir, "galpedia_cache.json");
        int httpCalls = 0;
        using var handler = new DelegateHttpMessageHandler((req, _) =>
        {
            httpCalls++;
            string payload = """
            {
              "type": "standard",
              "title": "Leonard Nimoy",
              "description": "Actor y director estadounidense (1931-2015)",
              "extract": "Leonard Simon Nimoy fue un actor y director estadounidense, mundialmente famoso por interpretar a Spock en Star Trek.",
              "content_urls": { "desktop": { "page": "https://es.wikipedia.org/wiki/Leonard_Nimoy" } }
            }
            """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        });
        using var http = new HttpClient(handler);
        using var svc = new GalpediaService(http, tmpCache);
        try
        {
            // 2. Curated Elite Dangerous lore (zero HTTP calls)
            var lore = await svc.LookupStationAsync("Jameson Memorial", "es-ES");
            Assert(lore.Found && lore.Source == "Elite Lore" && lore.Summary.Contains("Shinrarta Dezhra", StringComparison.OrdinalIgnoreCase),
                "Curated lore lookup failed for Jameson Memorial.");
            Assert(httpCalls == 0, "Curated lore should not hit HTTP.");

            // 3. Wikipedia REST API lookup + disk cache hit on second call
            var wiki1 = await svc.LookupStationAsync("Leonard Nimoy Station", "es-ES");
            Assert(wiki1.Found && wiki1.Title == "Leonard Nimoy" && wiki1.Source == "Wikipedia (es)" && wiki1.ArticleUrl.Contains("es.wikipedia.org"),
                "Wikipedia lookup failed for Leonard Nimoy Station.");
            Assert(httpCalls == 1, $"Expected 1 HTTP call, got {httpCalls}.");

            var wiki2 = await svc.LookupStationAsync("Leonard Nimoy Station", "es-ES");
            Assert(wiki2.Found && wiki2.Title == "Leonard Nimoy" && httpCalls == 1, "Second lookup must hit in-memory cache with 0 extra HTTP calls.");
            Assert(File.Exists(tmpCache), "Galpedia disk cache file was not persisted.");

            // 4. COVAS AI new local query handlers (Loadout, Target, ServicesHealth, Radio, Bookmarks, Galpedia)
            var testCfg = new ConfigService(Path.Combine(Path.GetDirectoryName(tmpCache)!, $"cfg_galpedia_{Guid.NewGuid():N}.json"));
            testCfg.Current.JournalFolderPath = Path.GetDirectoryName(tmpCache)!;
            testCfg.Current.CaptureUnhandledEvents = false;
            testCfg.Current.EnableGalpedia = true;
            testCfg.Current.SystemNotes["Sol"] = "Capital de la Federación";
            using var appSvcs = new TestAiQueryFixture(testCfg, svc);
            appSvcs.State.CurrentSystem = "Sol";
            appSvcs.State.CurrentSystemNote = "Capital de la Federación";
            appSvcs.State.CurrentTarget = new TargetShipState { PilotName = "CMDR Pirate", Ship = "Fer-de-Lance", PilotRank = "Elite", LegalStatus = "Wanted", Bounty = 250000, ShieldHealth = 80, HullHealth = 65 };
            appSvcs.State.ShipModules.Add(new ShipModuleItem { Slot = "FrameShiftDrive", DisplayName = "5A FSD (SCO)", HealthPercent = 72, Priority = 1, Engineering = "Increased Range G5" });
            Assert(appSvcs.Ai.QueryCurrentTargetReport().Contains("CMDR Pirate") && appSvcs.Ai.QueryCurrentTargetReport().Contains("250"), "TARGET query failed.");
            Assert(appSvcs.Ai.QueryShipLoadoutModules("damaged").Contains("5A FSD"), "LOADOUT damaged query failed.");
            Assert(appSvcs.Ai.QueryServicesHealthReport().Contains("Galpedia"), "SERVICES_HEALTH query failed.");
            Assert(appSvcs.Ai.QueryRadioStatusReport().Contains("Radio"), "RADIO query failed.");
            Assert(appSvcs.Ai.QueryBookmarksAndNotesReport().Contains("Capital de la Federación"), "BOOKMARKS query failed.");
            string galpRes = await appSvcs.Ai.QueryGalpediaAsync("Jameson Memorial");
            Assert(galpRes.Contains("Shinrarta Dezhra", StringComparison.OrdinalIgnoreCase), "COVAS GALPEDIA query failed.");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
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
            using var countingHttp = new HttpClient(new FakeHttpMessageHandler(_ =>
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
            using var searchHttp = new HttpClient(new FakeHttpMessageHandler(req =>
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
                HttpClientHeaderDefaults.TestHttpHandlerFactory = () => new FakeHttpMessageHandler(req =>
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

            await TestBlock4IntegrationsHardeningAsync();
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task TestBlock4IntegrationsHardeningAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_b4_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var prevFactory = HttpClientHeaderDefaults.TestHttpHandlerFactory;

        try
        {
            // 1. FrontierCapiService: SellOrganicData BioData Value + Bonus sum
            string orgLine = """{"event":"SellOrganicData","BioData":[{"Value":1000000,"Bonus":4000000}]}""";
            var (orgLines, orgSummary) = FrontierCapiService.SummarizeJournalLines(orgLine, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
            string expectedFiveMillion = (5_000_000L).ToString("N0");
            Assert(orgLines == 1 && orgSummary.Contains(expectedFiveMillion, StringComparison.Ordinal),
                $"SellOrganicData must sum BioData Value + Bonus (5,000,000), got '{orgSummary}'.");

            // 2. EDDN schemas & sanitization: fssdiscoveryscan SystemName + no Progress; dockinggranted omits SystemAddress
            var msgFss = new Dictionary<string, object?> { ["event"] = "FSSDiscoveryScan" };
            CommunitySyncService.AugmentEddnJournalMessage(msgFss, "https://eddn.edcd.io/schemas/fssdiscoveryscan/1",
                new ShipState { CurrentSystem = "Sol", StarPos = [0, 0, 0] });
            Assert(msgFss.TryGetValue("SystemName", out var fssSys) && string.Equals(fssSys?.ToString(), "Sol", StringComparison.Ordinal) &&
                   !msgFss.ContainsKey("StarSystem"),
                "fssdiscoveryscan/1 must set SystemName (not StarSystem) when system is valid.");

            using (var progDoc = JsonDocument.Parse("""{"event":"FSSDiscoveryScan","Progress":0.75,"BodyCount":10}"""))
            {
                var cleanedFss = CommunitySyncHelpers.SanitizeElementToDictionary(progDoc.RootElement);
                Assert(!cleanedFss.ContainsKey("Progress") && cleanedFss.ContainsKey("BodyCount"),
                    "SanitizeElementToDictionary must strip personal/progress field 'Progress' from EDDN payloads.");
            }

            var msgDock = new Dictionary<string, object?> { ["event"] = "DockingGranted" };
            CommunitySyncService.AugmentEddnJournalMessage(msgDock, "https://eddn.edcd.io/schemas/dockinggranted/1",
                new ShipState { CurrentSystem = "Sol", SystemAddress = "10477373803", StarPos = [0, 0, 0] });
            Assert(!msgDock.ContainsKey("SystemAddress"),
                "dockinggranted/1 must not inject disallowed SystemAddress.");

            // 3. EDSM & Inara & Ardent HTTP tests
            var cfgPath = Path.Combine(tempDir, "cfg_b4.json");
            var cfg = new ConfigService(cfgPath);
            cfg.Current.JournalFolderPath = tempDir;
            cfg.Current.CaptureUnhandledEvents = false;
            var bindings = new BindingsService(cfg);
            var inputSim = new InputSimulatorService(bindings, cfg);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub);

            int edsmHttpHits = 0;
            int edsmCommentMsgNum = 203;
            int ardentHttpHits = 0;
            string inaraPostedBody = "";
            HttpClientHeaderDefaults.TestHttpHandlerFactory = () => new FakeHttpMessageHandler(req =>
            {
                string u = req.RequestUri!.AbsoluteUri;
                if (u.Contains("edsm.net", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref edsmHttpHits);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($"{{\"msgnum\":{edsmCommentMsgNum}}}", Encoding.UTF8, "application/json")
                    };
                }
                if (u.Contains("inara.cz", StringComparison.OrdinalIgnoreCase))
                {
                    inaraPostedBody = req.Content is not null ? req.Content.ReadAsStringAsync().GetAwaiter().GetResult() : "";
                    if (inaraPostedBody.Contains("getCommanderProfile", StringComparison.Ordinal))
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("""{"header":{"eventStatus":200},"events":[{"eventStatus":200,"eventData":{"commanderName":"OtherCmdr","userID":999,"inaraURL":"https://inara.cz/elite/cmdr/999/"}}]}""", Encoding.UTF8, "application/json")
                        };
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"header":{"eventStatus":200},"events":[{"eventStatus":200},{"eventStatus":200}]}""", Encoding.UTF8, "application/json")
                    };
                }
                if (u.Contains("ardent-insight.com", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref ardentHttpHits);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            cfg.Current.EdsmCommanderName = "AlonsoLP";
            cfg.Current.EdsmApiKey = "secret-edsm-key";
            cfg.Current.InaraCommanderName = "AlonsoLP";
            cfg.Current.InaraApiKey = "secret-inara-key";
            cfg.Current.EnableEdsmSync = false;
            using (var edsmHttp = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(5)))
            {
                var edsm = new EdsmSyncClient(edsmHttp, cfg, watcher, () => false, () => CancellationToken.None, (_, _) => { });
                var noOptCoords = await edsm.FetchSystemCoordinatesAsync("Sol");
                Assert(noOptCoords is null && Volatile.Read(ref edsmHttpHits) == 0,
                    "EdsmSyncClient.FetchSystemCoordinatesAsync must return null with 0 HTTP calls when EnableEdsmSync is false.");

                cfg.Current.EnableEdsmSync = true;
                bool commentFail = await edsm.SetSystemCommentAsync("Sol", "Test Note");
                Assert(!commentFail, "EdsmSyncClient.SetSystemCommentAsync must return false when msgnum != 100.");
                edsmCommentMsgNum = 100;
                bool commentOk = await edsm.SetSystemCommentAsync("Sol", "Test Note");
                Assert(commentOk, "EdsmSyncClient.SetSystemCommentAsync must return true when msgnum == 100.");
            }

            cfg.Current.EnableInaraSync = true;
            var ownProfile = new InaraCommanderProfile
            {
                CommanderName = "AlonsoLP",
                SquadronName = "Own Squad",
                InaraUrl = "https://inara.cz/elite/cmdr/1/"
            };
            watcher.ApplyCapiEnrichment(s =>
            {
                s.CommanderName = "AlonsoLP";
                s.CurrentSystem = "Sol";
                s.StarPos = [0, 0, 0];
                s.InaraProfile = ownProfile;
            });
            using (var inaraHttp = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(5)))
            {
                var inara = new InaraSyncClient(inaraHttp, cfg, watcher, () => false, () => CancellationToken.None, (_, _) => { });
                var (profOk, thirdPartyProf, _) = await inara.FetchCommanderProfileAsync("OtherCmdr");
                Assert(profOk && thirdPartyProf?.CommanderName == "OtherCmdr" && watcher.State.InaraProfile?.CommanderName == "AlonsoLP",
                    "FetchCommanderProfileAsync for a third-party commander must NOT overwrite active commander's InaraProfile.");

                using var engDoc = JsonDocument.Parse("""{"event":"EngineerProgress","Engineer":"Felicity Farseer","Rank":5,"Progress":"Unlocked"}""");
                using var cjDoc = JsonDocument.Parse("""{"event":"CarrierJump","StarSystem":"Colonia","StarPos":[-9530.5,-910.28125,19808.125]}""");
                inara.EnqueueEvents(new GameJournalEvent("EngineerProgress", DateTimeOffset.UtcNow, engDoc.RootElement.Clone()), watcher.State);
                inara.EnqueueEvents(new GameJournalEvent("CarrierJump", DateTimeOffset.UtcNow, cjDoc.RootElement.Clone()), watcher.State);
                string? flushStatus = await inara.FlushQueueAsync(cfg.Current, watcher.State, true, CancellationToken.None);
                Assert(!string.IsNullOrWhiteSpace(flushStatus) &&
                       inaraPostedBody.Contains("setCommanderRankEngineer", StringComparison.Ordinal) &&
                       inaraPostedBody.Contains("addCommanderTravelCarrierJump", StringComparison.Ordinal),
                    $"Inara flush must serialize flat live EngineerProgress and CarrierJump events, got body '{inaraPostedBody}'.");
            }

            // 4. SpanshSystemDataService: has_neutron + CSV arrival/fuel/quoted fields
            using (var neutronDoc = JsonDocument.Parse("""{"result":[{"system":"Jackson's Lighthouse","jumps":1,"distance":45.2,"has_neutron":true}]}"""))
            {
                var wp = SpanshSystemDataService.ParseSpanshRouteResult("neutron", neutronDoc.RootElement);
                Assert(wp.Count == 1 && wp[0].IsNeutron,
                    "ParseSpanshRouteResult must treat 'has_neutron: true' as a neutron boost waypoint.");
            }
            string csvPath = Path.Combine(tempDir, "spansh_b4.csv");
            await File.WriteAllTextAsync(csvPath,
                "\"System Name\",\"Distance To Arrival\",\"Fuel Used\",\"Fuel Left\",\"Neutron\"\n" +
                "\"\"\"Alpha\"\" Station\",1250.5,8.2,32.0,Yes\n");
            var csvWaypoints = SpanshSystemDataService.ParseSpanshCsvRoute(csvPath);
            Assert(csvWaypoints.Count == 1 &&
                   csvWaypoints[0].SystemName == "\"Alpha\" Station" &&
                   csvWaypoints[0].DistanceDisplay.EndsWith("LS", StringComparison.Ordinal) &&
                   csvWaypoints[0].IsNeutron,
                "ParseSpanshCsvRoute must parse RFC-4180 quotes, LS Distance To Arrival, fuel columns, and Neutron flag.");

            // 5. ArdentMarketService: traversal token block after whitespace stripping
            Assert(!ArdentMarketService.IsSafePathToken(". .") && !ArdentMarketService.IsSafePathToken("foo/bar"),
                "ArdentMarketService.IsSafePathToken must block '. .' and slashes.");
            cfg.Current.EnableArdentMarketApi = true;
            using (var ardent = new ArdentMarketService(cfg, watcher))
            {
                var (travOk, _, _) = await ardent.SearchCommodityAsync(". .", "sell", "Sol");
                Assert(!travOk && Volatile.Read(ref ardentHttpHits) == 0,
                    "ArdentMarketService must reject '. .' locally with 0 HTTP calls.");
            }

            // 6. UpdateCheckService: long pre-release numbers & /releases/download/ rejection
            Assert(UpdateCheckService.IsNewerVersion("1.0.0-beta.2026010101", "1.0.0-beta.2026120501"),
                "UpdateCheckService must compare large numeric pre-release identifiers using 64-bit integers.");
            Assert(UpdateCheckService.SanitizeReleaseUrl("https://github.com/AlonsoLP/HUDnopy/releases/download/v1.0.0/app.exe") == "https://github.com/AlonsoLP/HUDnopy/releases/latest" &&
                   UpdateCheckService.SanitizeReleaseUrl("https://github.com/AlonsoLP/HUDnopy/releases/tag/v1.0.0#evil") == "https://github.com/AlonsoLP/HUDnopy/releases/latest",
                "UpdateCheckService.SanitizeReleaseUrl must reject /releases/download/ assets and URI fragments.");

            // 7. GalnetService: double-encoded tags + spaced </script > / </style >
            Assert(GalnetService.CleanPlainText("&lt;script&gt;alert(1)&lt;/script&gt;GalNet &amp; Co") == "GalNet & Co" &&
                   GalnetService.CleanHtml("<script>bad()</script ><style>css</style ><p>Clean Text</p>&lt;img src=x onerror=alert(1)&gt;") == "Clean Text",
                "GalnetService must strip spaced closing script/style tags and double-encoded HTML tags.");

            // 8. GalpediaService: Dispose mid-lookup must clear IsLoading
            var slowHandler = new CancellingSlowHttpHandler();
            using var slowHttp = new HttpClient(slowHandler);
            string galCache = Path.Combine(tempDir, "galpedia_b4.json");
            using var gal = new GalpediaService(slowHttp, galCache, () => true);
            var lookupTask = gal.LookupStationAsync("Kepler Orbital", "en-GB");
            await slowHandler.EnteredSend.WaitAsync(TimeSpan.FromSeconds(5));
            gal.Dispose();
            try { await lookupTask; } catch { }
            Assert(!gal.IsLoading, "GalpediaService.IsLoading must be false after mid-flight Dispose().");

            // 9. EliteBgsWatchlistService: conflict dedup key ignores non-conflict state churn
            var bgsItemA = new EliteBgsFactionWatchItem { FactionName = "Dark Wheel", SystemName = "Shinrarta", State = "War", ActiveStates = "Boom, War" };
            var bgsItemB = new EliteBgsFactionWatchItem { FactionName = "Dark Wheel", SystemName = "Shinrarta", State = "War", ActiveStates = "Expansion, War" };
            Assert(EliteBgsWatchlistService.BuildConflictKey(bgsItemA) == EliteBgsWatchlistService.BuildConflictKey(bgsItemB),
                "EliteBgsWatchlistService.BuildConflictKey must ignore non-conflict state churn while conflict persists.");
        }
        finally
        {
            HttpClientHeaderDefaults.TestHttpHandlerFactory = prevFactory;
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class CancellingSlowHttpHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task EnteredSend => _entered.Task;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private static async Task TestV080SpanshCacheFactionsDumpAndCovasTokenOptimizationAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_v080_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var prevFactory = HttpClientHeaderDefaults.TestHttpHandlerFactory;

        int dumpSolCalls = 0;
        int dumpAchenarCalls = 0;
        int searchRouteSysCalls = 0;
        int searchNearestCalls = 0;
        int factionsDownloadCalls = 0;
        int factions304Calls = 0;
        bool simulateCrossHostRedirect = false;
        bool forceEliteBgs503 = true;

        static byte[] BuildGzipJsonBytes(string json)
        {
            using var ms = new MemoryStream();
            using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            using (var sw = new StreamWriter(gz, new UTF8Encoding(false)))
                sw.Write(json);
            return ms.ToArray();
        }

        string factionsPayload = """
        [
          {
            "name": "Sirius Corporation",
            "allegiance": "Independent",
            "government": "Corporate",
            "systems": [
              { "name": "Sirius", "id64": 22661111, "influence": 0.625, "state": "Boom", "is_controlling_faction": true },
              { "name": "Procyon", "id64": 22662222, "influence": 0.312, "state": "Expansion", "is_controlling_faction": false }
            ]
          },
          {
            "name": "The Dark Wheel",
            "allegiance": "Independent",
            "government": "Democracy",
            "systems": [
              { "name": "Shinrarta Dezhra", "id64": 3932277478106, "influence": 21.5, "state": "None", "is_controlling_faction": false }
            ]
          }
        ]
        """;
        byte[] factionsGzBytes = BuildGzipJsonBytes(factionsPayload);

        HttpClientHeaderDefaults.TestHttpHandlerFactory = () => new DelegateHttpMessageHandler((req, _) =>
        {
            string url = req.RequestUri?.ToString() ?? "";
            if (url.EndsWith("/api/dump/10477373803", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref dumpSolCalls);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"system":{"id64":10477373803,"name":"Sol","bodyCount":2,"allegiance":"Federation","government":"Democracy","primaryEconomy":"High Tech","security":"High","population":22780919531,"bodies":[{"bodyId":0,"name":"Sol","type":"Star"}],"stations":[{"name":"Galileo","type":"Orbis Starport","distanceToArrival":488.0,"controllingFaction":"Mother Gaia"}]}}""", Encoding.UTF8, "application/json")
                });
            }
            if (url.EndsWith("/api/dump/999999", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref dumpAchenarCalls);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"system":{"id64":999999,"name":"Achenar","bodyCount":1,"allegiance":"Empire","bodies":[{"bodyId":0,"name":"Achenar","type":"Star"}],"stations":[]}}""", Encoding.UTF8, "application/json")
                });
            }
            if (url.EndsWith("/api/systems/search", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref searchRouteSysCalls);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            if (url.EndsWith("/api/stations/search", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref searchNearestCalls);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"results":[{"system_name":"Sol","name":"Abraham Lincoln","distance":0.0,"distance_to_arrival":488.0,"has_large_pad":true,"type":"Orbis Starport"}]}""", Encoding.UTF8, "application/json")
                });
            }
            if (url.StartsWith("https://downloads.spansh.co.uk/factions.json.gz", StringComparison.OrdinalIgnoreCase))
            {
                if (simulateCrossHostRedirect)
                {
                    var redir = new HttpResponseMessage(HttpStatusCode.Found);
                    redir.Headers.Location = new Uri("https://evil.example/factions.json.gz");
                    return Task.FromResult(redir);
                }
                if (req.Headers.IfNoneMatch.Any(t => t.Tag == "\"v080-factions-etag\""))
                {
                    Interlocked.Increment(ref factions304Calls);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
                }
                Interlocked.Increment(ref factionsDownloadCalls);
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(factionsGzBytes)
                };
                resp.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v080-factions-etag\"");
                return Task.FromResult(resp);
            }
            if (url.StartsWith("https://elitebgs.app/", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(forceEliteBgs503 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        try
        {
            var cfg = CreateIsolatedConfig(tempDir);
            cfg.Current.EnableSpanshSystemData = true;
            cfg.Current.EnableSpanshFactionsDump = false;
            cfg.Current.EnableEliteBgsWatchlist = false;
            cfg.Current.EnableAiCopilot = true;

            var bindings = new BindingsService(cfg);
            using var inputSim = new InputSimulatorService(bindings, cfg);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub);

            // 1. Block 1: Spansh Multi-System GZip LRU Cache + Search Cache
            string spanshCacheDir = Path.Combine(tempDir, "spansh_cache");
            using var spansh = new SpanshSystemDataService(cfg, watcher, TimeProvider.System, spanshCacheDir);

            async Task WaitForSystemReadyAsync(ulong expectedId64, Action trigger)
            {
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void Handler(SpanshSystemDataState st)
                {
                    if (st.Status == SpanshSystemDataStatus.Ready && st.Snapshot?.Id64 == expectedId64)
                        tcs.TrySetResult();
                }
                spansh.StateChanged += Handler;
                try
                {
                    trigger();
                    await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
                finally
                {
                    spansh.StateChanged -= Handler;
                }
            }

            await WaitForSystemReadyAsync(10477373803, () => watcher.ApplyCapiEnrichment(s => { s.CurrentSystem = "Sol"; s.SystemAddress = "10477373803"; }));
            await WaitForSystemReadyAsync(999999, () => watcher.ApplyCapiEnrichment(s => { s.CurrentSystem = "Achenar"; s.SystemAddress = "999999"; }));
            await WaitForSystemReadyAsync(10477373803, () => watcher.ApplyCapiEnrichment(s => { s.CurrentSystem = "Sol"; s.SystemAddress = "10477373803"; }));

            Assert(Volatile.Read(ref dumpSolCalls) == 1 && Volatile.Read(ref dumpAchenarCalls) == 1,
                $"Multi-system cache A->B->A must hit L1/L2 cache with 1 HTTP call per system (Sol={dumpSolCalls}, Achenar={dumpAchenarCalls}).");

            var cacheStats = spansh.GetCacheStats();
            Assert(cacheStats.SystemCount == 2 && cacheStats.TotalBytes > 0 &&
                   File.Exists(Path.Combine(spanshCacheDir, "systems", "10477373803.json.gz")) &&
                   File.Exists(Path.Combine(spanshCacheDir, "systems", "999999.json.gz")),
                $"Expected 2 GZip-cached system files on disk, got count={cacheStats.SystemCount}, bytes={cacheStats.TotalBytes}.");

            var routeSummary = await spansh.LookupRouteSystemSpanshAsync("Achenar");
            Assert(routeSummary is { SystemName: "Achenar", Allegiance: "Empire" } && Volatile.Read(ref searchRouteSysCalls) == 0,
                "LookupRouteSystemSpanshAsync must reuse cached multi-system snapshot with 0 HTTP calls.");

            var (nOk1, nRes1, _) = await spansh.SearchNearestServicesAsync("material_trader", "Sol", null);
            var (nOk2, nRes2, _) = await spansh.SearchNearestServicesAsync("material_trader", "Sol", null);
            Assert(nOk1 && nOk2 && nRes1.Count == 1 && nRes2.Count == 1 && Volatile.Read(ref searchNearestCalls) == 1,
                $"Shared POST search cache must deduplicate repeated calls (hits={searchNearestCalls}).");
            var (nOk3, _, _) = await spansh.SearchNearestServicesAsync("material_trader", "Sol", null, forceRefresh: true);
            Assert(nOk3 && Volatile.Read(ref searchNearestCalls) == 2,
                "forceRefresh: true must bypass POST search cache.");

            spansh.ClearCache();
            var clearedStats = spansh.GetCacheStats();
            Assert(clearedStats.SystemCount == 0 && clearedStats.SearchCacheCount == 0,
                "ClearCache() must delete all cached files and reset stats.");

            // 2. Block 2: Opt-In SpanshFactionsDumpService + ETag/304 + Redirect Guard + EliteBGS Fallback
            string dumpDir = Path.Combine(tempDir, "factions_dump");
            using (var disabledDump = new SpanshFactionsDumpService(cfg, TimeProvider.System, dumpDir))
            {
                var (dOk, dStatus, _) = await disabledDump.DownloadOrUpdateAsync(force: true);
                Assert(!dOk && !dStatus.Enabled && Volatile.Read(ref factionsDownloadCalls) == 0 &&
                       disabledDump.SearchFactions("Sirius").Count == 0,
                    "SpanshFactionsDumpService must make 0 HTTP calls and return empty results when disabled.");
                disabledDump.Dispose();
            }

            cfg.Current.EnableSpanshFactionsDump = true;
            using var dumpSvc = new SpanshFactionsDumpService(cfg, TimeProvider.System, dumpDir);

            simulateCrossHostRedirect = true;
            var (redirOk, _, redirMsg) = await dumpSvc.DownloadOrUpdateAsync(force: true);
            Assert(!redirOk && redirMsg.Contains("redirect", StringComparison.OrdinalIgnoreCase),
                $"Cross-host redirect must be rejected, got ok={redirOk}, msg='{redirMsg}'.");
            simulateCrossHostRedirect = false;

            var (dlOk, dlStatus, _) = await dumpSvc.DownloadOrUpdateAsync(force: true);
            Assert(dlOk && dlStatus.HasIndex && dlStatus.FactionCount == 2 && dlStatus.PresenceCount == 3 && Volatile.Read(ref factionsDownloadCalls) == 1,
                $"Expected 2 factions / 3 presences indexed, got ok={dlOk}, count={dlStatus.FactionCount}, pres={dlStatus.PresenceCount}.");

            var (etagOk, _, _) = await dumpSvc.DownloadOrUpdateAsync(force: false);
            Assert(etagOk && Volatile.Read(ref factions304Calls) == 1 && Volatile.Read(ref factionsDownloadCalls) == 1,
                $"Expected conditional ETag 304 Not Modified without re-download (304={factions304Calls}, dl={factionsDownloadCalls}).");

            using (var lazyDump = new SpanshFactionsDumpService(cfg, TimeProvider.System, dumpDir))
            {
                var hits = lazyDump.SearchFactions("Sirius");
                Assert(hits.Count == 1 && hits[0].Name == "Sirius Corporation" && hits[0].SystemCount == 2 && hits[0].ControlledCount == 1,
                    $"Lazy-loaded index search mismatch: count={hits.Count}.");
                var exact = lazyDump.FindFaction("Sirius Corporation");
                Assert(exact is not null && Math.Abs(exact.Systems[0].InfluencePercent - 62.5) < 0.01 && exact.Systems[0].IsControlling,
                    "Faction influence 0.625 must normalize to 62.5% and sort controlling system first.");
            }

            cfg.Current.EnableEliteBgsWatchlist = true;
            cfg.Current.EliteBgsWatchedFactions = "Sirius Corporation";
            using var bgs = new EliteBgsWatchlistService(cfg, watcher, dumpSvc);
            var (bgsOk, bgsItems, bgsMsg) = await bgs.RefreshAsync();
            Assert(bgsOk && bgsItems.Count == 2 && bgsItems.All(static i => i.DataSource == "Spansh Dump") && bgsMsg.Contains("Spansh", StringComparison.OrdinalIgnoreCase),
                $"EliteBGS 503 must fall back to Spansh dump items, got ok={bgsOk}, count={bgsItems.Count}, msg='{bgsMsg}'.");

            // 3. Block 3: COVAS Prompt Pruning + Zero-LLM Lead-in Expansion + Compound Rejection + Savings Metrics
            var stub = new StubAiProviderClient { OnText = (_, _, _, _, _) => (true, "LLM fallback reply") };
            using var galnet = new GalnetService();
            using var galStatus = new GalaxyStatusService();
            using var comm = new CommunitySyncService(cfg, watcher, hub);
            using var alerts = new AlertService(cfg, watcher, hub);
            using var piper = new PiperTtsService();
            using var speech = new AlertSpeechService(alerts, cfg, piper);
            var qe = new AiQueryExecutor(cfg, watcher, spansh, comm, galStatus, stub, bgs, null, null, null, null, alerts, () => null, () => null, () => null, _ => { }, () => dumpSvc);
            var propMgr = new AiConfigProposalManager(cfg, watcher, speech, bgs, null, () => null, () => { });
            var pb = new AiPromptBuilder(bindings, galnet, galStatus, qe, propMgr, () => null);

            cfg.Current.EnableEdsmSync = false;
            cfg.Current.EnableInaraSync = false;
            cfg.Current.EnableArdentMarketApi = false;
            cfg.Current.EnableDiscord = false;
            cfg.Current.EnableSpanshSystemData = false;
            string prunedPrompt = pb.BuildSystemPrompt(cfg.Current, watcher.State, "hola", allowActions: false);
            Assert(!prunedPrompt.Contains("[[QUERY:EDSM_TRAFFIC", StringComparison.Ordinal) &&
                   !prunedPrompt.Contains("[[QUERY:SPANSH_TRADE", StringComparison.Ordinal) &&
                   !prunedPrompt.Contains("[[QUERY:INARA", StringComparison.Ordinal) &&
                   !prunedPrompt.Contains("[[PROPOSE_CONFIG|", StringComparison.Ordinal) &&
                   prunedPrompt.Contains("[[QUERY:FACTION|", StringComparison.Ordinal) &&
                   prunedPrompt.Contains("[[QUERY:TARGET|", StringComparison.Ordinal) &&
                   prunedPrompt.Contains("[[QUERY:SYNTHESIS|", StringComparison.Ordinal),
                "Pruned system prompt must omit disabled integrations and [[PROPOSE_CONFIG]] when allowActions=false while keeping FACTION and core local queries.");

            cfg.Current.EnableSpanshSystemData = true;
            using var ai = new AiCopilotService(
                cfg, watcher, bindings, inputSim, spansh, comm, galnet, galStatus, speech, hub,
                eliteBgsWatchlist: bgs, ardentMarket: null, edastroCanonn: null, discord: null,
                frontierCapi: null, alertService: alerts, providerClient: stub)
            {
                SpanshFactionsDump = dumpSvc
            };

            watcher.ApplyCapiEnrichment(s =>
            {
                s.FuelMain = 16;
                s.FuelMax = 32;
                s.ActiveMissions = new List<MissionItem>
                {
                    new() { Name = "Data Delivery", NameIsFallback = false, Expiry = DateTimeOffset.UtcNow.AddHours(3) }
                };
            });

            var (z1, r1) = await ai.AskAsync("dime cuánto combustible tengo", speakOverride: false, streamToUi: false);
            var (z2, r2) = await ai.AskAsync("tell me what time it is", speakOverride: false, streamToUi: false);
            var (z3, r3) = await ai.AskAsync("misiones", speakOverride: false, streamToUi: false);
            var (z4, r4) = await ai.AskAsync("faccion Sirius Corporation", speakOverride: false, streamToUi: false);
            Assert(z1 && r1.Contains("50", StringComparison.Ordinal) &&
                   z2 && r2.Contains(":", StringComparison.Ordinal) &&
                   z3 && r3.Contains("Data Delivery", StringComparison.Ordinal) &&
                   z4 && r4.Contains("Sirius Corporation", StringComparison.Ordinal) &&
                   stub.TextCalls.Count == 0 && ai.ZeroTokenResponses == 4 && ai.LlmTurns == 0,
                $"Zero-LLM instant queries must answer with 0 LLM calls (calls={stub.TextCalls.Count}, zero={ai.ZeroTokenResponses}, llm={ai.LlmTurns}).");

            var (cOk, cReply) = await ai.AskAsync("cuánto combustible tengo y adónde debo saltar", speakOverride: false, streamToUi: false);
            Assert(cOk && cReply == "LLM fallback reply" && stub.TextCalls.Count == 1 && ai.LlmTurns == 1,
                $"Compound query must bypass instant zero-LLM matcher and invoke LLM (calls={stub.TextCalls.Count}, llm={ai.LlmTurns}).");

            dumpSvc.ClearIndex();
            Assert(!dumpSvc.GetStatus().HasIndex, "ClearIndex() must remove factions dump files and reset HasIndex.");
        }
        finally
        {
            HttpClientHeaderDefaults.TestHttpHandlerFactory = prevFactory;
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class FakeScreenshotConverter : IScreenshotImageConverter
    {
        public int ConvertCalls { get; private set; }
        public ScreenshotMetadata? LastMetadata { get; private set; }

        public bool ConvertBmp(string sourceBmpPath, string targetPath, string format, int jpegQuality, ScreenshotMetadata metadata, out string errorMessage)
        {
            ConvertCalls++;
            LastMetadata = metadata;
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            File.WriteAllBytes(targetPath, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
            errorMessage = "";
            return true;
        }
    }

    private static async Task TestV080ImmersionLogbookProfilesMacrosAndScreenshotsAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_v080_b2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string journalDir = Path.Combine(tempDir, "Journals");
            string srcShotsDir = Path.Combine(tempDir, "ScreenshotsSrc");
            string outShotsDir = Path.Combine(tempDir, "ScreenshotsOut");
            string logbookDir = Path.Combine(tempDir, "Logbook");
            Directory.CreateDirectory(journalDir);
            Directory.CreateDirectory(srcShotsDir);
            Directory.CreateDirectory(outShotsDir);

            string journalFile = Path.Combine(journalDir, "Journal.2026-12-06T120000.01.log");
            await File.WriteAllLinesAsync(journalFile, new[]
            {
                """{"timestamp":"2026-12-06T12:00:00Z","event":"LoadGame","Commander":"AlonsoTest","Ship":"Mandalay","ShipName":"Starfall"}""",
                """{"timestamp":"2026-12-06T12:02:00Z","event":"FSDJump","StarSystem":"Colonia","JumpDist":48.5}""",
                """{"timestamp":"2026-12-06T12:04:00Z","event":"Scan","BodyName":"Colonia AB 1","PlanetClass":"Earthlike body","WasDiscovered":false}""",
                """{"timestamp":"2026-12-06T12:06:00Z","event":"Disembark","Body":"Colonia AB 1","FirstFootfall":true}""",
                """{"timestamp":"2026-12-06T12:08:00Z","event":"ScanOrganic","ScanType":"Analyse","Species_Localised":"Stratum Tectonicas"}""",
                """{"timestamp":"2026-12-06T12:10:00Z","event":"Bounty","TotalReward":125000}""",
                """{"timestamp":"2026-12-06T12:12:00Z","event":"Promotion","Explore":7}"""
            });

            var cfg = CreateIsolatedConfig(tempDir);
            cfg.Current.JournalFolderPath = journalDir;
            cfg.Current.BindingsFolderPath = Path.Combine(tempDir, "Bindings");
            cfg.Current.InterfaceLanguage = "en-GB";
            cfg.Current.EnableAiCopilot = false;
            cfg.Current.SystemNotes["Colonia"] = "Rich ringed orbital base";

            var bindings = new BindingsService(cfg);
            using var inputSim = new InputSimulatorService(bindings, cfg);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub, autoStart: false);

            // 1. ScreenshotManagerService: opt-in no-op, path traversal guard, conversion, verified-only delete
            var fakeConverter = new FakeScreenshotConverter();
            using var shots = new ScreenshotManagerService(cfg, watcher, hub, fakeConverter);

            string bmpPath = Path.Combine(srcShotsDir, "Screenshot_0001.bmp");
            await File.WriteAllBytesAsync(bmpPath, new byte[2048]);
            await File.WriteAllBytesAsync(Path.Combine(tempDir, "secret.bmp"), new byte[1024]);

            using (var doc = JsonDocument.Parse("""{"Filename":"\\ED_Pictures\\Screenshot_0001.bmp","System":"Colonia","Body":"Colonia AB 1","Latitude":12.34,"Longitude":-56.78}"""))
            {
                var disabledRes = await shots.ProcessScreenshotEventAsync(doc.RootElement, DateTimeOffset.UtcNow);
                Assert(!disabledRes.Processed && fakeConverter.ConvertCalls == 0, "ScreenshotManager must remain a strict no-op when disabled.");

                cfg.Current.EnableScreenshotManager = true;
                cfg.Current.ScreenshotSourceFolder = srcShotsDir;
                cfg.Current.ScreenshotOutputFolder = outShotsDir;
                cfg.Current.ScreenshotFormat = "png";
                cfg.Current.ScreenshotSubfolderBySystem = true;
                cfg.Current.ScreenshotDeleteOriginalBmp = false;

                var okRes1 = await shots.ProcessScreenshotEventAsync(doc.RootElement, new DateTimeOffset(2026, 12, 6, 12, 15, 0, TimeSpan.Zero));
                Assert(okRes1.Processed && okRes1.Item is not null && File.Exists(okRes1.Item.OutputPath),
                    $"Expected BMP conversion to succeed: {okRes1.Message}");
                Assert(File.Exists(bmpPath) && !okRes1.Item!.DeletedOriginal,
                    "Original BMP must not be deleted when ScreenshotDeleteOriginalBmp is false.");
                Assert(okRes1.Item!.OutputFileName.Contains("Colonia", StringComparison.Ordinal) &&
                       okRes1.Item!.OutputFileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase),
                    $"Expected template-renamed PNG output, got '{okRes1.Item!.OutputFileName}'.");

                cfg.Current.ScreenshotDeleteOriginalBmp = true;
                var okRes2 = await shots.ProcessScreenshotEventAsync(doc.RootElement, new DateTimeOffset(2026, 12, 6, 12, 15, 0, TimeSpan.Zero));
                Assert(okRes2.Processed && okRes2.Item is not null && !File.Exists(bmpPath) && okRes2.Item.DeletedOriginal,
                    "Verified conversion with ScreenshotDeleteOriginalBmp=true must delete source BMP and avoid name collision.");
                Assert(!string.Equals(okRes1.Item.OutputPath, okRes2.Item!.OutputPath, StringComparison.OrdinalIgnoreCase),
                    "Duplicate timestamp/system screenshot must receive unique _2 suffix.");
            }

            using (var travDoc = JsonDocument.Parse("""{"Filename":"..\\secret.bmp"}"""))
            {
                var travRes = await shots.ProcessScreenshotEventAsync(travDoc.RootElement, DateTimeOffset.UtcNow);
                Assert(!travRes.Processed && File.Exists(Path.Combine(tempDir, "secret.bmp")),
                    "ScreenshotManager must reject path traversal filenames.");
            }

            // 2. CommanderLogbookService: milestone extraction + 0-token Markdown & Inara BBCode + persistence
            var logbook = new CommanderLogbookService(cfg, watcher, aiCopilot: null, screenshotManager: shots, storageDirectoryOverride: logbookDir);
            var (lbOk, lbEntry, lbMsg) = await logbook.GenerateEntryAsync("session", useAiNarrative: false);
            Assert(lbOk && lbEntry is not null, $"0-token logbook generation failed: {lbMsg}");
            Assert(lbEntry!.Markdown.Contains("Colonia AB 1", StringComparison.Ordinal) &&
                   lbEntry.Markdown.Contains("Stratum Tectonicas", StringComparison.Ordinal) &&
                   lbEntry.Markdown.Contains("Rich ringed orbital base", StringComparison.Ordinal) &&
                   lbEntry.InaraBbCode.Contains("[b]", StringComparison.Ordinal) &&
                   lbEntry.InaraBbCode.Contains("[list]", StringComparison.Ordinal),
                "Logbook Markdown and Inara BBCode must include verified Journal discoveries, exobiology, and system notes.");

            var (aiDisabledOk, _, _) = await logbook.GenerateEntryAsync("session", useAiNarrative: true);
            Assert(!aiDisabledOk, "AI logbook narration must be blocked cleanly when AI Copilot is disabled.");

            var reloadedLogbook = new CommanderLogbookService(cfg, watcher, aiCopilot: null, screenshotManager: null, storageDirectoryOverride: logbookDir);
            Assert(reloadedLogbook.GetEntries().Count == 1, "Logbook entries must persist atomically to disk.");
            Assert(reloadedLogbook.DeleteEntry(lbEntry.Id) && reloadedLogbook.GetEntries().Count == 0,
                "DeleteEntry must remove persisted entry cleanly.");

            // 3. ShipCovasProfileResolver + AiPromptBuilder + AlertSpeechService Piper fallback
            cfg.Current.EnableShipCovasProfiles = true;
            cfg.Current.PiperVoiceId = "en_GB-alba-medium";
            cfg.Current.ShipRoleCovasProfiles["combat"] = new ShipCovasProfile
            {
                Personality = "tactical",
                Verbosity = "brief",
                VoiceDspMode = "covas",
                PiperVoiceId = "en_GB-northern_english_male-medium"
            };
            cfg.Current.ShipSpecificCovasProfiles["Starfall"] = new ShipCovasProfile
            {
                Personality = "scientist",
                Verbosity = "detailed",
                VoiceDspMode = "eva",
                PiperVoiceId = "missing_nonexistent_voice"
            };

            watcher.ApplyCapiEnrichment(s =>
            {
                s.ShipType = "ferdelance";
                s.ShipName = "Valkyrie";
                s.ShipModules = new List<ShipModuleItem>
                {
                    new() { Slot = "MediumHardpoint1", Item = "hpt_multicannon_gimbal_medium" },
                    new() { Slot = "MediumHardpoint2", Item = "hpt_multicannon_gimbal_medium" },
                    new() { Slot = "HugeHardpoint1", Item = "hpt_beamlaser_gimbal_huge" },
                    new() { Slot = "Slot01_Size4", Item = "int_hullreinforcement_size4_class2" },
                    new() { Slot = "Slot02_Size4", Item = "int_shieldcellbank_size4_class2" }
                };
            });
            var combatProfile = ShipCovasProfileResolver.ResolveActiveProfile(cfg.Current, watcher.State);
            Assert(combatProfile.RoleKey == "combat" && combatProfile.Personality == "tactical" && combatProfile.Verbosity == "brief",
                $"Expected combat/tactical/brief profile, got {combatProfile.RoleKey}/{combatProfile.Personality}/{combatProfile.Verbosity}.");

            watcher.ApplyCapiEnrichment(s =>
            {
                s.ShipType = "mandalay";
                s.ShipName = "Starfall";
                s.ShipModules = new List<ShipModuleItem>
                {
                    new() { Slot = "Slot01_Size5", Item = "int_fuelscoop_size5_class5" },
                    new() { Slot = "Slot02_Size1", Item = "int_detailedsurfacescanner_tiny" }
                };
            });
            var specificProfile = ShipCovasProfileResolver.ResolveActiveProfile(cfg.Current, watcher.State);
            Assert(specificProfile.RoleKey == "exploration" && specificProfile.Source == "ship:Starfall" && specificProfile.Personality == "scientist",
                $"Expected per-ship override for Starfall, got {specificProfile.Source}/{specificProfile.Personality}.");

            using var piper = new PiperTtsService();
            using var alerts = new AlertService(cfg, watcher, hub);
            using var speech = new AlertSpeechService(alerts, cfg, piper);
            speech.EffectivePiperVoiceProvider = () => ShipCovasProfileResolver.ResolveActiveProfile(cfg.Current, watcher.State).PiperVoiceId;
            Assert(speech.ResolveEffectivePiperVoiceId() == "en_GB-alba-medium",
                "AlertSpeechService must fall back to configured PiperVoiceId when profile voice is not installed locally.");

            // 4. Timed Macros: *N repeat expansion, DELAY:5000, Takeoff preset, cancellation when idle
            var expanded = InputSimulatorService.ExpandSteps(new[] { "LandingGearToggle", "DELAY:2000", "IncreaseEnginesPower*4" });
            Assert(expanded.Count == 6 && expanded.Count(x => x == "IncreaseEnginesPower") == 4,
                $"Expected *4 expansion to yield 6 steps total, got {expanded.Count}.");

            var validMacro = InputSimulatorService.ValidateAndNormalizeMacroSteps("LandingGearToggle, DELAY:5000, IncreaseEnginesPower*4");
            var tooSlowMacro = InputSimulatorService.ValidateAndNormalizeMacroSteps("LandingGearToggle, DELAY:9000");
            var badRepeatMacro = InputSimulatorService.ValidateAndNormalizeMacroSteps("IncreaseEnginesPower*9");
            Assert(validMacro.Valid && !tooSlowMacro.Valid && !badRepeatMacro.Valid,
                "ValidateAndNormalizeMacroSteps must allow DELAY:5000 and reject >5000 ms delays or >6 repeats.");
            Assert(VoiceMacroDefinition.CreateDefaults().Any(m => m.Steps.Contains("Macro:TakeoffSequence", StringComparison.OrdinalIgnoreCase)),
                "Default voice macros must include Macro:TakeoffSequence.");
            Assert(!inputSim.IsMacroRunning && !inputSim.CancelActiveMacro(),
                "Idle InputSimulatorService should report IsMacroRunning=false.");

            // 5. AiCopilotService: 0-token approach briefing + deduplication & ReceiveText authority comms DSP
            cfg.Current.EnableAiCopilot = true;
            cfg.Current.AiApproachBriefing = true;
            cfg.Current.AiTacticalRadioChatter = true;
            cfg.Current.AiChatterUseCommsDsp = true;
            using var spansh = new SpanshSystemDataService(cfg, watcher);
            using var comm = new CommunitySyncService(cfg, watcher, hub);
            using var galnet = new GalnetService();
            using var galStatus = new GalaxyStatusService();
            using var ai = new AiCopilotService(cfg, watcher, bindings, inputSim, spansh, comm, galnet, galStatus, speech, hub, alertService: alerts);

            var messages = new List<(string Role, string Body)>();
            ai.CopilotMessageAdded += (r, b) => messages.Add((r, b));

            using (var appDoc = JsonDocument.Parse("""{"event":"ApproachSettlement","Name_Localised":"Farseer Inc"}"""))
            {
                var ev1 = new GameJournalEvent("ApproachSettlement", DateTimeOffset.UtcNow, appDoc.RootElement, IsHistorical: false);
                hub.Publish(ev1);
                hub.Publish(ev1); // Duplicate within 3 min window must deduplicate
            }
            using (var rxDoc = JsonDocument.Parse("""{"event":"ReceiveText","Channel":"npc","From_Localised":"System Authority Vessel","Message":"$Police_Scan;","Message_Localised":"Scan detected, hold position."}"""))
            {
                hub.Publish(new GameJournalEvent("ReceiveText", DateTimeOffset.UtcNow, rxDoc.RootElement, IsHistorical: false));
            }

            Assert(messages.Count == 2 &&
                   messages[0].Body.Contains("Farseer Inc", StringComparison.Ordinal) &&
                   messages[1].Body.Contains("System Authority Vessel", StringComparison.Ordinal) &&
                   ai.ZeroTokenResponses == 2,
                $"Expected 1 deduplicated approach briefing + 1 authority radio message (got {messages.Count}, zeroToken={ai.ZeroTokenResponses}).");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task TestV080MobilePushHudXmlObsOverlayAndVrOverlayAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_v080_b5_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var prevFactory = HttpClientHeaderDefaults.TestHttpHandlerFactory;

        int ntfyCalls = 0;
        int tgCalls = 0;
        string lastNtfyAuth = "";

        HttpClientHeaderDefaults.TestHttpHandlerFactory = () => new DelegateHttpMessageHandler((req, _) =>
        {
            string url = req.RequestUri?.ToString() ?? "";
            if (url.StartsWith("https://ntfy.sh/hudnopy-test", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref ntfyCalls);
                lastNtfyAuth = req.Headers.Authorization?.ToString() ?? "";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }
            if (url.StartsWith("https://api.telegram.org/", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref tgCalls);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        try
        {
            // 1. DPAPI secret round-trip, config clamps, and Telegram log redaction
            string cfgPath = Path.Combine(tempDir, "hudnopy.config.json");
            var cfg = new ConfigService(cfgPath);
            cfg.Current.PushNtfyToken = "tk_ntfy_super_secret_123456";
            cfg.Current.PushTelegramBotToken = "123456789:ABCDEFghij_1234567890abcd";
            cfg.Current.OverlayFontScalePercent = 999;
            cfg.Current.PushCarrierTritiumThreshold = 5;
            cfg.Save();

            string savedJson = await File.ReadAllTextAsync(cfgPath);
            Assert(savedJson.Contains("dpapi:", StringComparison.Ordinal) &&
                   !savedJson.Contains("tk_ntfy_super_secret_123456", StringComparison.Ordinal) &&
                   !savedJson.Contains("ABCDEFghij_1234567890abcd", StringComparison.Ordinal),
                "PushNtfyToken and PushTelegramBotToken must be DPAPI-encrypted on disk.");

            var reloadedCfg = new ConfigService(cfgPath);
            Assert(reloadedCfg.Current.PushNtfyToken == "tk_ntfy_super_secret_123456" &&
                   reloadedCfg.Current.PushTelegramBotToken == "123456789:ABCDEFghij_1234567890abcd" &&
                   reloadedCfg.Current.OverlayFontScalePercent == 200 &&
                   reloadedCfg.Current.PushCarrierTritiumThreshold == 50,
                "ConfigService must round-trip decrypted push tokens and clamp OverlayFontScalePercent (80..200) and PushCarrierTritiumThreshold (50..1000).");

            string sanitized = AppDiagnosticsLogger.SanitizeText("POST https://api.telegram.org/bot123456789:ABCDEFghij_1234567890abcd/sendMessage");
            Assert(sanitized.Contains("bot[REDACTED]", StringComparison.Ordinal) &&
                   !sanitized.Contains("ABCDEFghij_1234567890abcd", StringComparison.Ordinal),
                $"Expected Telegram bot token redaction in logger, got: {sanitized}");

            // 2. MobilePushNotificationService: URL guard, opt-in 0 HTTP, ntfy+Telegram dispatch, low-tritium hysteresis
            Assert(!MobilePushNotificationService.TryValidateNtfyUrl("http://ntfy.sh/insecure", out _, out _) &&
                   MobilePushNotificationService.TryValidateNtfyUrl("https://ntfy.sh/hudnopy-test", out _, out _),
                "TryValidateNtfyUrl must reject non-HTTPS URLs and accept HTTPS topic URLs.");

            cfg.Current.JournalFolderPath = Path.Combine(tempDir, "Journals");
            cfg.Current.BindingsFolderPath = Path.Combine(tempDir, "Bindings");
            Directory.CreateDirectory(cfg.Current.JournalFolderPath);
            Directory.CreateDirectory(cfg.Current.BindingsFolderPath);
            cfg.Current.EnableAiCopilot = false;
            cfg.Current.EnableMobilePush = false;
            cfg.Current.PushNtfyUrl = "https://ntfy.sh/hudnopy-test";
            cfg.Current.PushTelegramChatId = "987654321";
            cfg.Current.PushCarrierTritiumThreshold = 200;
            cfg.Current.PushOnCarrierLowTritium = true;

            var bindings = new BindingsService(cfg);
            using var inputSim = new InputSimulatorService(bindings, cfg);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub, autoStart: false);
            using var alerts = new AlertService(cfg, watcher, hub);
            using var piper = new PiperTtsService();
            using var speech = new AlertSpeechService(alerts, cfg, piper);
            using var spansh = new SpanshSystemDataService(cfg, watcher);
            using var commSync = new CommunitySyncService(cfg, watcher, hub);
            using var galnet = new GalnetService();
            using var galaxy = new GalaxyStatusService();
            using var ai = new AiCopilotService(cfg, watcher, bindings, inputSim, spansh, commSync, galnet, galaxy, speech, hub);
            using var push = new MobilePushNotificationService(cfg, watcher, hub, bgsWatchlist: null, aiCopilot: ai, discord: null);

            var (disabledOk, _) = await push.TestPushAsync();
            Assert(!disabledOk && Volatile.Read(ref ntfyCalls) == 0 && Volatile.Read(ref tgCalls) == 0,
                "Disabled MobilePushNotificationService must make 0 HTTP calls.");

            cfg.Current.EnableMobilePush = true;
            var (testOk, testMsg) = await push.TestPushAsync();
            Assert(testOk && Volatile.Read(ref ntfyCalls) == 1 && Volatile.Read(ref tgCalls) == 1 &&
                   lastNtfyAuth == "Bearer tk_ntfy_super_secret_123456",
                $"Expected enabled TestPushAsync to hit both ntfy (Bearer) and Telegram (ok={testOk}, msg='{testMsg}').");

            async Task WaitForNtfyCountAsync(int expectedCount)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (Volatile.Read(ref ntfyCalls) < expectedCount && sw.ElapsedMilliseconds < 2000)
                    await Task.Delay(20);
            }

            // Trigger low tritium -> fires once (ntfyCalls -> 2)
            watcher.ApplyCapiEnrichment(s => s.Carrier = new CarrierState { Name = "HMS Test", Callsign = "TST-01", System = "Sol", Fuel = 150 });
            await WaitForNtfyCountAsync(2);
            // Still low -> must NOT re-fire
            watcher.ApplyCapiEnrichment(s => s.Carrier = new CarrierState { Name = "HMS Test", Callsign = "TST-01", System = "Sol", Fuel = 140 });
            await Task.Delay(60);
            Assert(Volatile.Read(ref ntfyCalls) == 2, $"Low-tritium hysteresis must prevent repeat alert while fuel stays low (calls={ntfyCalls}).");
            // Refuel past threshold + 50t hysteresis band (250) -> rearms
            watcher.ApplyCapiEnrichment(s => s.Carrier = new CarrierState { Name = "HMS Test", Callsign = "TST-01", System = "Sol", Fuel = 260 });
            await Task.Delay(40);
            // Drop again -> fires once more (ntfyCalls -> 3)
            watcher.ApplyCapiEnrichment(s => s.Carrier = new CarrierState { Name = "HMS Test", Callsign = "TST-01", System = "Sol", Fuel = 120 });
            await WaitForNtfyCountAsync(3);
            Assert(Volatile.Read(ref ntfyCalls) == 3, $"Refueling past threshold+50t must re-arm low-tritium push (calls={ntfyCalls}).");

            // 3. GameHudThemeImportService: calibrated matrix write, .hudnopy.bak creation, sibling preservation, restore
            string gameXmlPath = Path.Combine(tempDir, "GraphicsConfigurationOverride.xml");
            const string originalXml = """
<?xml version="1.0" encoding="utf-8"?>
<GraphicsConfig>
  <FOV>62.5</FOV>
</GraphicsConfig>
""";
            await File.WriteAllTextAsync(gameXmlPath, originalXml, new UTF8Encoding(false));

            bool applyOk = GameHudThemeImportService.TryApplyThemeToGameXml("#00E5FF", out string applyMsg, out _, gameXmlPath);
            string appliedXml = await File.ReadAllTextAsync(gameXmlPath);
            Assert(applyOk && GameHudThemeImportService.HasBackup(gameXmlPath) &&
                   appliedXml.Contains("<GUIColour>", StringComparison.Ordinal) &&
                   appliedXml.Contains("<FOV>62.5</FOV>", StringComparison.Ordinal),
                $"TryApplyThemeToGameXml failed or dropped existing XML nodes: {applyMsg}");

            bool restoreOk = GameHudThemeImportService.TryRestoreGameXmlBackup(out string restoreMsg, gameXmlPath);
            string restoredXml = await File.ReadAllTextAsync(gameXmlPath);
            Assert(restoreOk && restoredXml == originalXml,
                $"TryRestoreGameXmlBackup must restore exact original XML (ok={restoreOk}, msg='{restoreMsg}').");

            // 4. WebServerService: OBS Browser Source Overlay opt-in 404 + loopback read-only 200 + strict command gate
            int port;
            using (var tcp = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
            {
                tcp.Start();
                port = ((System.Net.IPEndPoint)tcp.LocalEndpoint).Port;
            }
            cfg.Current.WebAccessMode = "local";
            cfg.Current.WebServerPort = port;
            cfg.Current.EnableObsOverlay = false;
            watcher.ApplyCapiEnrichment(s =>
            {
                s.ShipName = "Starfall";
                s.CurrentSystem = "Colonia";
            });

            using var webServer = new WebServerService(cfg, watcher, bindings, inputSim, alerts, spansh, ai, galaxy, galnet);
            await webServer.StartAsync();
            Assert(webServer.IsRunning, "Expected Kestrel test server to start for Suite #53.");
            string baseUrl = $"https://127.0.0.1:{port}";
            using var tlsHandler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            };
            using var http = new HttpClient(tlsHandler) { Timeout = TimeSpan.FromSeconds(5) };

            using (var resDisabledPage = await http.GetAsync($"{baseUrl}/obs-overlay"))
            using (var resDisabledJs = await http.GetAsync($"{baseUrl}/obs-overlay.js"))
            using (var resDisabledApi = await http.GetAsync($"{baseUrl}/api/obs-state"))
            {
                Assert(resDisabledPage.StatusCode == HttpStatusCode.NotFound &&
                       resDisabledJs.StatusCode == HttpStatusCode.NotFound &&
                       resDisabledApi.StatusCode == HttpStatusCode.NotFound,
                    "Disabled OBS overlay endpoints must return 404 NotFound.");
            }

            await webServer.StopAsync();
            cfg.Current.WebAccessMode = "code";
            cfg.Current.EnableObsOverlay = true;
            await webServer.StartAsync();

            using (var obsHtml = await http.GetAsync($"{baseUrl}/obs-overlay?layout=compact"))
            using (var obsJs = await http.GetAsync($"{baseUrl}/obs-overlay.js"))
            using (var obsState = await http.GetAsync($"{baseUrl}/api/obs-state"))
            {
                string obsJson = await obsState.Content.ReadAsStringAsync();
                Assert(obsHtml.StatusCode == HttpStatusCode.OK &&
                       obsHtml.Headers.Contains("Content-Security-Policy") &&
                       obsJs.StatusCode == HttpStatusCode.OK &&
                       obsState.StatusCode == HttpStatusCode.OK &&
                       obsJson.Contains("\"currentSystem\":\"Colonia\"", StringComparison.Ordinal) &&
                       obsJson.Contains("\"shipName\":\"Starfall\"", StringComparison.Ordinal) &&
                       !obsJson.Contains("tk_ntfy_super_secret_123456", StringComparison.Ordinal) &&
                       !obsJson.Contains("ABCDEFghij_1234567890abcd", StringComparison.Ordinal),
                    $"Enabled loopback OBS overlay must serve 200 OK with CSP and telemetry without secrets: {obsJson}");
            }

            using var cmdReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/command/LandingGearToggle");
            cmdReq.Headers.Add("Origin", baseUrl);
            using var cmdRes = await http.SendAsync(cmdReq);
            Assert(cmdRes.StatusCode == HttpStatusCode.Unauthorized || cmdRes.StatusCode == HttpStatusCode.Forbidden,
                $"Unauthenticated command endpoint must remain blocked even when OBS overlay is enabled (got {cmdRes.StatusCode}).");
        }
        finally
        {
            HttpClientHeaderDefaults.TestHttpHandlerFactory = prevFactory;
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task TestV080NavigationOrreryAnomaliesShoppingBoxelAndStarMapAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_v080_b1_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var prevFactory = HttpClientHeaderDefaults.TestHttpHandlerFactory;

        int traderSearchCalls = 0;
        var seenTraderFilters = new List<string>();

        HttpClientHeaderDefaults.TestHttpHandlerFactory = () => new DelegateHttpMessageHandler(async (req, ct) =>
        {
            string url = req.RequestUri?.ToString() ?? "";
            if (url.StartsWith("https://spansh.co.uk/api/stations/search", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref traderSearchCalls);
                string reqBody = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : "";
                seenTraderFilters.Add(reqBody);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"results":[{"system_name":"LFT 926","name":"Meredith City","distance":14.2,"distance_to_arrival":412,"has_large_pad":true,"type":"Orbis Starport","system_x":12.5,"system_y":4.0,"system_z":-18.5}]}""", Encoding.UTF8, "application/json")
                };
            }
            if (url.StartsWith("https://spansh.co.uk/api/systems/search", StringComparison.OrdinalIgnoreCase))
            {
                string reqBody = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : "";
                if (reqBody.Contains("Dryau Ausms KG-Y e3391", StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"results":[{"id64":111,"name":"Dryau Ausms KG-Y e3391"}]}""", Encoding.UTF8, "application/json")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"results":[]}""", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        try
        {
            string journalDir = Path.Combine(tempDir, "Journals");
            string bindingsDir = Path.Combine(tempDir, "Bindings");
            Directory.CreateDirectory(journalDir);
            Directory.CreateDirectory(bindingsDir);

            await File.WriteAllLinesAsync(Path.Combine(journalDir, "Journal.2026-12-06T120000.01.log"), new[]
            {
                """{"timestamp":"2026-12-06T12:00:00Z","event":"LoadGame","Commander":"ExplorerOne","Ship":"Anaconda","ShipName":"Voyager"}""",
                """{"timestamp":"2026-12-06T12:01:00Z","event":"FSDJump","StarSystem":"Dryau Ausms KG-Y e3390","StarPos":[-1200,140,8400],"StarClass":"F","SystemAllegiance":"Empire","Population":5000000,"SystemFaction":{"Name":"Imperial Co","FactionState":"None"}}"""
            });

            var cfg = CreateIsolatedConfig(tempDir);
            cfg.Current.JournalFolderPath = journalDir;
            cfg.Current.BindingsFolderPath = bindingsDir;
            cfg.Current.InterfaceLanguage = "en-GB";
            cfg.Current.EnableSpanshSystemData = false;
            cfg.Current.EnableAnomalyPredictor = true;
            cfg.Current.AnomalyHighGravityThresholdG = 3.0;
            cfg.Current.EnableAiCopilot = false;

            // 1. ExplorationAnomalyEngine: shepherd moon inside ring, extreme G, helium-rich boxel >=29%, HGE G5
            var ringedParent = new ExplorationBodyItem
            {
                BodyId = 4,
                SystemName = "Dryau Ausms KG-Y e3390",
                BodyName = "Dryau Ausms KG-Y e3390 A 1",
                PlanetClass = "Sudarsky class III gas giant",
                AtmosphereComposition = new List<ExplorationMaterialItem>
                {
                    new() { Name = "Hydrogen", Percent = 69.5 },
                    new() { Name = "Helium", Percent = 30.5 }
                },
                ReserveLevel = "PristineResources",
                Rings = new List<ExplorationRingItem>
                {
                    new() { Name = "A 1 A Ring", RingClass = "eRingClass_Metalic", InnerRadiusMeters = 80_000_000, OuterRadiusMeters = 180_000_000 }
                }
            };
            var shepherdMoon = new ExplorationBodyItem
            {
                BodyId = 5,
                DirectParentBodyId = 4,
                ParentPlanetBodyId = 4,
                SystemName = "Dryau Ausms KG-Y e3390",
                BodyName = "Dryau Ausms KG-Y e3390 A 1 a",
                PlanetClass = "High metal content body",
                Landable = true,
                SurfaceGravity = 3.45 * 9.80665,
                SemiMajorAxisMeters = 120_000_000,
                Eccentricity = 0.88,
                TerraformState = "Terraformable",
                GeologicalSignalCount = 4,
                WasDiscovered = false
            };

            var parentHits = ExplorationAnomalyEngine.EvaluateBodyAnomalies(ringedParent, [ringedParent, shepherdMoon], cfg.Current, "en-GB");
            var moonHits = ExplorationAnomalyEngine.EvaluateBodyAnomalies(shepherdMoon, [ringedParent, shepherdMoon], cfg.Current, "en-GB");
            Assert(parentHits.Any(static h => h.IsHeliumRichBoxel && h.Code == "helium-rich-boxel"),
                "Gas giant with >= 29% Helium must trigger helium-rich-boxel hit.");
            Assert(moonHits.Any(static h => h.Code == "shepherd-moon" && h.IsCritical) &&
                   moonHits.Any(static h => h.Code == "extreme-gravity" && h.IsCritical) &&
                   moonHits.Any(static h => h.Code == "high-eccentricity"),
                "Moon inside parent ring with 3.45G and ecc 0.88 must detect shepherd-moon, extreme-gravity, and high-eccentricity.");

            var hgeImp = ExplorationAnomalyEngine.EvaluateHgeCandidate("Empire", "None", 5_000_000, "en-GB");
            var hgeZeroPop = ExplorationAnomalyEngine.EvaluateHgeCandidate("Empire", "None", 0, "en-GB");
            Assert(hgeImp is not null && hgeImp.MaterialName.Contains("Imperial Shielding", StringComparison.Ordinal) && hgeZeroPop is null,
                "EvaluateHgeCandidate must detect Imperial Shielding on populated Empire systems and skip zero-population systems.");

            // Live AlertService trigger verification for exploration-anomaly & hge-candidate
            var bindings = new BindingsService(cfg);
            using var inputSim = new InputSimulatorService(bindings, cfg);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub, autoStart: false);
            using var alerts = new AlertService(cfg, watcher, hub);
            cfg.Current.AlertPreferences["exploration-anomaly"].VisualEnabled = true;
            cfg.Current.AlertPreferences["hge-candidate"].VisualEnabled = true;

            using (var jDoc = JsonDocument.Parse("""{"timestamp":"2026-12-06T12:05:00Z","event":"FSDJump","StarSystem":"Achenar","StarPos":[67.5,-119.4,24.8],"StarClass":"B","SystemAllegiance":"Empire","Population":9000000,"SystemFaction":{"Name":"Achenar Empire","FactionState":"None"}}"""))
            {
                hub.Publish(new GameJournalEvent("FSDJump", DateTimeOffset.UtcNow, jDoc.RootElement.Clone(), IsHistorical: false));
            }
            Assert(alerts.Alerts.Any(static a => a.AlertId == "hge-candidate"),
                "Live FSDJump to populated Empire system must trigger hge-candidate alert.");

            // 2. SystemMapLayoutBuilder enriched metadata (IsTerraformable, HasGeoSignals, IsPristineRing, Orbital)
            var layout = SystemMapLayoutBuilder.Build([ringedParent, shepherdMoon], "Dryau Ausms KG-Y e3390");
            var moonNode = layout.Nodes.FirstOrDefault(static n => n.Body.BodyName.EndsWith("a", StringComparison.Ordinal));
            var parentNode = layout.Nodes.FirstOrDefault(static n => n.Body.BodyName.EndsWith("A 1", StringComparison.Ordinal));
            Assert(moonNode is { IsTerraformable: true, HasGeoSignals: true, IsFirstDiscoveryCandidate: true } &&
                   moonNode.SemiMajorAxisMeters is > 0 &&
                   parentNode is { IsPristineRing: true },
                "SystemMapLayoutBuilder must populate IsTerraformable, HasGeoSignals, IsPristineRing, IsFirstDiscoveryCandidate, and SemiMajorAxisMeters.");

            // 3. BoxelSurveyService: procedural decoding + local visited check + opt-in Spansh
            Assert(BoxelSurveyService.TryParseProceduralSystem("Dryau Ausms KG-Y e3390", out var boxel) &&
                   boxel is { MassCode: 'e', CubeSizeLy: 160, BoxelId: 3390 } &&
                   !BoxelSurveyService.TryParseProceduralSystem("Sol", out _),
                "BoxelSurveyService must decode procedural mass code 'e' (160 AL) and reject Sol.");

            var visitedInBoxel = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Dryau Ausms KG-Y e3390" };
            var (candidates, nextBoxel) = BoxelSurveyService.BuildCandidates(boxel!, visitedInBoxel, count: 6);
            Assert(candidates.Count == 6 && nextBoxel == "Dryau Ausms KG-Y e3390-1",
                $"Expected 6 boxel candidates and next candidate Dryau Ausms KG-Y e3390-1, got '{nextBoxel}'.");

            // Check specific Boxel e3390 format produces e3390-0/1 vs e1..eN clean check
            Assert(BoxelSurveyService.TryParseProceduralSystem("Blaa Hypue AB-C d1-4", out var subBoxel) &&
                   subBoxel is { BoxelPrefix: "Blaa Hypue AB-C d1-", CurrentIndex: 4, CubeSizeLy: 80 },
                "BoxelSurveyService must preserve sub-boxel id and index on d1-4 format.");

            // 4. RouteWaypoint X/Y/Z in ApplyNavRouteJson + Spansh X/Y/Z
            var navEngine = new TelemetryStateEngine(cfg);
            using (var navDoc = JsonDocument.Parse("""{"Route":[{"StarSystem":"Sol","StarClass":"G","StarPos":[0,0,0]},{"StarSystem":"Alpha Centauri","StarClass":"K","StarPos":[3.03,0.09,3.15]}]}"""))
            {
                Assert(navEngine.ApplyNavRouteJson(navDoc.RootElement), "NavRoute JSON should apply cleanly.");
            }
            Assert(navEngine.RawState.NavRoute.Count == 2 &&
                   navEngine.RawState.NavRoute[1].X is > 3.0 &&
                   navEngine.RawState.NavRoute[1].IsFuelStar,
                "NavRoute waypoints must retain X/Y/Z StarPos coordinates and KGBFOAM status.");

            // 5. EngineeringShoppingPlannerService: opt-in isolation -> enabled large-pad trader + offline engineer TSP
            using var spansh = new SpanshSystemDataService(cfg, watcher);
            watcher.ApplyCapiEnrichment(s =>
            {
                s.CurrentSystem = "Sol";
                s.ShipType = "Anaconda";
                s.StarPos = [0.0, 0.0, 0.0];
            });

            cfg.Current.EnableSpanshSystemData = false;
            var offlinePlan = await EngineeringShoppingPlannerService.PlanShoppingTripAsync(
                ["fsd_range_g5", "odyssey_suit_g5"], watcher.State, spansh);
            Assert(offlinePlan.Success && Volatile.Read(ref traderSearchCalls) == 0 &&
                   !string.IsNullOrWhiteSpace(offlinePlan.OdysseyWarning) &&
                   offlinePlan.LargePadFiltered &&
                   offlinePlan.Stops.Any(static s => s.SystemName == "Deciat"),
                "Disabled Spansh must perform 0 HTTP calls while still routing Engineers offline and warning on Odyssey materials.");

            cfg.Current.EnableSpanshSystemData = true;
            var fullPlan = await EngineeringShoppingPlannerService.PlanShoppingTripAsync(
                ["fsd_range_g5"], watcher.State, spansh);
            Assert(fullPlan.Success && Volatile.Read(ref traderSearchCalls) == 3 &&
                   seenTraderFilters.Any(static b => b.Contains("Extraction", StringComparison.Ordinal) && b.Contains("has_large_pad", StringComparison.Ordinal)),
                $"Expected 3 economy-typed + large-pad Spansh trader queries for Anaconda (calls={traderSearchCalls}).");

            // 6. Kestrel endpoints /api/wishlist/shopping-trip & /api/exploration/boxel
            int port;
            using (var tcp = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
            {
                tcp.Start();
                port = ((System.Net.IPEndPoint)tcp.LocalEndpoint).Port;
            }
            cfg.Current.WebAccessMode = "local";
            cfg.Current.WebServerPort = port;
            cfg.Current.EngineeringWishlistBlueprints = ["fsd_range_g5"];

            using var piper = new PiperTtsService();
            using var speech = new AlertSpeechService(alerts, cfg, piper);
            using var commSync = new CommunitySyncService(cfg, watcher, hub);
            using var galnet = new GalnetService();
            using var galaxy = new GalaxyStatusService();
            using var ai = new AiCopilotService(cfg, watcher, bindings, inputSim, spansh, commSync, galnet, galaxy, speech, hub);
            using var webServer = new WebServerService(cfg, watcher, bindings, inputSim, alerts, spansh, ai, galaxy, galnet);
            await webServer.StartAsync();

            string baseUrl = $"https://127.0.0.1:{port}";
            using var tlsHandler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            };
            using var http = new HttpClient(tlsHandler) { Timeout = TimeSpan.FromSeconds(5) };

            using (var tripReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/wishlist/shopping-trip"))
            {
                tripReq.Headers.Add("Origin", baseUrl);
                tripReq.Content = new StringContent("""{"loadRoute":true}""", Encoding.UTF8, "application/json");
                using var tripRes = await http.SendAsync(tripReq);
                string tripJson = await tripRes.Content.ReadAsStringAsync();
                Assert(tripRes.StatusCode == HttpStatusCode.OK &&
                       tripJson.Contains("\"success\":true", StringComparison.Ordinal) &&
                       tripJson.Contains("Deciat", StringComparison.Ordinal),
                    $"POST /api/wishlist/shopping-trip failed: {tripJson}");
            }

            watcher.ApplyCapiEnrichment(s => s.CurrentSystem = "Blaa Hypue AB-C d1-4");
            using (var boxelRes = await http.GetAsync($"{baseUrl}/api/exploration/boxel"))
            {
                string boxelJson = await boxelRes.Content.ReadAsStringAsync();
                Assert(boxelRes.StatusCode == HttpStatusCode.OK &&
                       boxelJson.Contains("\"massCode\":\"D\"", StringComparison.Ordinal) &&
                       boxelJson.Contains("\"cubeSizeLy\":80", StringComparison.Ordinal),
                    $"GET /api/exploration/boxel failed: {boxelJson}");
            }
        }
        finally
        {
            HttpClientHeaderDefaults.TestHttpHandlerFactory = prevFactory;
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task TestV080ExobiologyGuideGuardianSitesAndRavenColonialAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_v080_cat2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        int ravenCalls = 0;
        int ravenFullProjectGets = 0;
        string currentStamp = "\"stamp-1\"";
        string? seenRccKey = null;
        var contribUploadedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var prevFactory = HttpClientHeaderDefaults.TestHttpHandlerFactory;
        HttpClientHeaderDefaults.TestHttpHandlerFactory = () => new DelegateHttpMessageHandler((request, ct) =>
        {
            static HttpResponseMessage MakeJson(HttpStatusCode code, string json) =>
                new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

            string url = request.RequestUri?.ToString() ?? "";
            if (url.Contains("ravencolonial.com", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref ravenCalls);
                if (request.Headers.TryGetValues("rcc-key", out var vals))
                    seenRccKey = vals.FirstOrDefault();

                if (url.EndsWith("/last", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(MakeJson(HttpStatusCode.OK, currentStamp));

                if (url.Contains("/contribute/", StringComparison.OrdinalIgnoreCase))
                {
                    contribUploadedTcs.TrySetResult(url);
                    return Task.FromResult(MakeJson(HttpStatusCode.OK, """{"ok":true}"""));
                }

                if (request.Method == HttpMethod.Get && url.Contains("/api/project/test-build-1", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref ravenFullProjectGets);
                    return Task.FromResult(MakeJson(HttpStatusCode.OK, """
                    {
                      "buildName": "Artemis Outpost",
                      "marketId": 4200012345,
                      "progress": 0.45,
                      "complete": false,
                      "commodities": {
                        "steel": { "required": 200, "provided": 80 },
                        "titanium": 40
                      }
                    }
                    """));
                }

                return Task.FromResult(MakeJson(HttpStatusCode.OK, """{"ok":true}"""));
            }

            return Task.FromResult(MakeJson(HttpStatusCode.NotFound, "{}"));
        });

        try
        {
            // 1. ExobiologyVisualGuideCatalog: 15 genera + full en-GB key coverage + Stratum Tectonicas match
            Assert(ExobiologyVisualGuideCatalog.All.Count == 15,
                $"Expected 15 exobiology visual guide entries, got {ExobiologyVisualGuideCatalog.All.Count}.");
            var stratum = ExobiologyVisualGuideCatalog.Resolve("Stratum Tectonicas");
            Assert(stratum is { GenusKey: "Stratum", MinDistanceMeters: 500 } &&
                   !string.IsNullOrWhiteSpace(stratum.SvgPathData),
                "ExobiologyVisualGuideCatalog.Resolve('Stratum Tectonicas') must return Stratum with 500m and SVG path.");

            var flightText = HUDnopy.Localization.FlightTranslations.ForLanguage("en-GB");
            foreach (var entry in ExobiologyVisualGuideCatalog.All)
            {
                Assert(!string.IsNullOrWhiteSpace(entry.SvgPathData) &&
                       flightText.TryGetValue(entry.TerrainKey, out string? terrain) && !string.IsNullOrWhiteSpace(terrain) &&
                       flightText.TryGetValue(entry.SearchTipKey, out string? tip) && !string.IsNullOrWhiteSpace(tip),
                    $"Missing FlightTranslations entry or SVG path for genus {entry.GenusKey}.");
            }

            // 2. SurfaceSiteTacticalCatalog: 8 layouts & Guardian recommendations
            Assert(SurfaceSiteTacticalCatalog.All.Count == 8,
                $"Expected 8 surface tactical site profiles, got {SurfaceSiteTacticalCatalog.All.Count}.");
            Assert(SurfaceSiteTacticalCatalog.RecommendSiteId(new ShipState { StationName = "Guardian Structure" }) == "struct-module" &&
                   SurfaceSiteTacticalCatalog.RecommendSiteId(new ShipState { StationName = "Ancient Ruins" }) == "ruins-alpha",
                "SurfaceSiteTacticalCatalog.RecommendSiteId must map Guardian Structure -> struct-module and Ancient Ruins -> ruins-alpha.");

            // 3. ConfigService DPAPI round-trip & AppDiagnosticsLogger rcc-key redaction
            var cfg = CreateIsolatedConfig(tempDir);
            cfg.Current.InterfaceLanguage = "en-GB";
            cfg.Current.EnableAiCopilot = false;
            cfg.Current.RavenColonialApiKey = "rcc_secret_key_12345";
            cfg.Save();

            string persistedJson = await File.ReadAllTextAsync(Path.Combine(tempDir, "config.json"));
            Assert(persistedJson.Contains("dpapi:", StringComparison.Ordinal) &&
                   !persistedJson.Contains("rcc_secret_key_12345", StringComparison.Ordinal),
                "RavenColonialApiKey must be DPAPI-encrypted in saved config.");

            var cfgReloaded = CreateIsolatedConfig(tempDir);
            Assert(cfgReloaded.Current.RavenColonialApiKey == "rcc_secret_key_12345",
                "Reloaded ConfigService must decrypt RavenColonialApiKey cleanly.");

            string sanitized = AppDiagnosticsLogger.SanitizeText("POST /api/project/abc?rcc-key=my_secret_123456");
            Assert(!sanitized.Contains("my_secret_123456", StringComparison.Ordinal),
                $"AppDiagnosticsLogger.SanitizeText must redact rcc-key secrets: {sanitized}");

            // 4. AlertService exobio-radius-reentry with +15 m hysteresis
            string journalDir = Path.Combine(tempDir, "Journals");
            string bindingsDir = Path.Combine(tempDir, "Bindings");
            Directory.CreateDirectory(journalDir);
            Directory.CreateDirectory(bindingsDir);
            cfg.Current.JournalFolderPath = journalDir;
            cfg.Current.BindingsFolderPath = bindingsDir;
            cfg.Current.AlertPreferences["exobio-sample-ready"].VisualEnabled = true;
            cfg.Current.AlertPreferences["exobio-radius-reentry"].VisualEnabled = true;

            var bindings = new BindingsService(cfg);
            using var inputSim = new InputSimulatorService(bindings, cfg);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub, autoStart: false);
            using var alerts = new AlertService(cfg, watcher, hub);

            watcher.ApplyCapiEnrichment(s =>
            {
                s.IsGameDetected = true;
                s.HasStatusTelemetry = true;
                s.ExobiologyTracker = new ExobiologyTrackerState
                {
                    Species = "Stratum Tectonicas",
                    Genus = "Stratum",
                    SamplesCollected = 1,
                    RequiredDistanceMeters = 500,
                    CurrentDistanceMeters = 520
                };
            });
            Assert(alerts.Alerts.Any(static a => a.AlertId == "exobio-sample-ready"),
                "Clearing 500 m + 15 m hysteresis must trigger exobio-sample-ready.");

            watcher.ApplyCapiEnrichment(s =>
            {
                s.IsGameDetected = true;
                s.HasStatusTelemetry = true;
                s.ExobiologyTracker = new ExobiologyTrackerState
                {
                    Species = "Stratum Tectonicas",
                    Genus = "Stratum",
                    SamplesCollected = 1,
                    RequiredDistanceMeters = 500,
                    CurrentDistanceMeters = 480
                };
            });
            Assert(alerts.Alerts.Any(static a => a.AlertId == "exobio-radius-reentry"),
                "Dropping back inside 500 m after clearing hysteresis must trigger exobio-radius-reentry.");

            // 5. Net colonisation deficit (Ship + Fleet Carrier) & Market sync
            watcher.ApplyCapiEnrichment(s =>
            {
                s.CargoInventory = new List<CargoItem>
                {
                    new() { Name = "steel", DisplayName = "Steel", Count = 15 }
                };
                s.CarrierCargo = new List<CarrierCargoItem>
                {
                    new() { Commodity = "steel", Quantity = 25 }
                };
                s.Market = new MarketSnapshot
                {
                    Timestamp = DateTimeOffset.UtcNow,
                    StationName = "Jameson Memorial",
                    StarSystem = "Shinrarta Dezhra",
                    Items = new List<MarketCommodityItem>
                    {
                        new() { Name = "steel", DisplayName = "Steel", BuyPrice = 4200, Stock = 9999 }
                    }
                };
            });
            watcher.ApplyExternalColonisationSnapshot(new ColonisationSnapshot
            {
                Timestamp = DateTimeOffset.UtcNow,
                MarketId = 123456,
                DataSource = "Local",
                Resources = new List<ColonisationResourceItem>
                {
                    new() { Name = "steel", DisplayName = "Steel", RequiredAmount = 100, ProvidedAmount = 20 }
                }
            });

            var colSteel = watcher.State.Colonisation.Resources.First(static r => r.Name == "steel");
            var mktSteel = watcher.State.Market.Items.First(static m => m.Name == "steel");
            Assert(colSteel.ShipCargoAmount == 15 &&
                   colSteel.CarrierCargoAmount == 25 &&
                   colSteel.NetToBuyAmount == 40 &&
                   mktSteel.ColonisationNeeded == 40,
                $"Expected Ship=15, FC=25, Net=40, MarketNeeded=40; got Ship={colSteel.ShipCargoAmount}, FC={colSteel.CarrierCargoAmount}, Net={colSteel.NetToBuyAmount}, Mkt={mktSteel.ColonisationNeeded}.");

            // 6. Opt-in RavenColonialService: 0 calls when disabled, /last skip, & live upload
            using var raven = new HUDnopy.Services.Integrations.RavenColonialService(cfg, watcher, hub);
            cfg.Current.EnableRavenColonial = false;
            var disabledSync = await raven.SyncProjectAsync(force: true);
            Assert(!disabledSync.Success && Volatile.Read(ref ravenCalls) == 0,
                "Disabled RavenColonialService must perform 0 HTTP calls.");

            cfg.Current.EnableRavenColonial = true;
            cfg.Current.RavenColonialBuildId = "test-build-1";
            cfg.Current.RavenColonialApiKey = "rcc_secret_key_12345";
            cfg.Current.RavenColonialAutoContribute = true;

            var firstSync = await raven.SyncProjectAsync(force: false);
            Assert(firstSync.Success &&
                   seenRccKey == "rcc_secret_key_12345" &&
                   Volatile.Read(ref ravenFullProjectGets) == 1 &&
                   watcher.State.Colonisation.RavenBuildId == "test-build-1" &&
                   watcher.State.Colonisation.Resources.Any(static r => r.Name == "steel" && r.RequiredAmount == 200 && r.ProvidedAmount == 80),
                $"First Raven sync must send rcc-key, fetch project, and update Colonisation state (msg={firstSync.Message}).");

            var secondSync = await raven.SyncProjectAsync(force: false);
            Assert(secondSync.Success && Volatile.Read(ref ravenFullProjectGets) == 1,
                "Second non-forced Raven sync with unchanged /last stamp must skip full project GET.");

            watcher.ApplyCapiEnrichment(s => s.CommanderName = "ExplorerOne");
            using (var contribDoc = JsonDocument.Parse("""{"timestamp":"2026-12-06T12:15:00Z","event":"ColonisationContribution","MarketID":4200012345,"Contributions":[{"Name":"Steel","Amount":32}]}"""))
            {
                hub.Publish(new GameJournalEvent("ColonisationContribution", DateTimeOffset.UtcNow, contribDoc.RootElement.Clone(), IsHistorical: false));
            }
            string contribUrl = await contribUploadedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert(contribUrl.Contains("/api/project/test-build-1/contribute/explorerone", StringComparison.OrdinalIgnoreCase),
                $"Unexpected contribution upload URL: {contribUrl}");

            // 7. Kestrel /api/surface/tactical-sites & /api/colonisation/raven-sync
            int port;
            using (var tcp = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
            {
                tcp.Start();
                port = ((System.Net.IPEndPoint)tcp.LocalEndpoint).Port;
            }
            cfg.Current.WebAccessMode = "local";
            cfg.Current.WebServerPort = port;

            using var piper = new PiperTtsService();
            using var speech = new AlertSpeechService(alerts, cfg, piper);
            using var spansh = new SpanshSystemDataService(cfg, watcher);
            using var commSync = new CommunitySyncService(cfg, watcher, hub);
            using var galnet = new GalnetService();
            using var galaxy = new GalaxyStatusService();
            using var ai = new AiCopilotService(cfg, watcher, bindings, inputSim, spansh, commSync, galnet, galaxy, speech, hub);
            using var webServer = new WebServerService(cfg, watcher, bindings, inputSim, alerts, spansh, ai, galaxy, galnet);
            webServer.RavenColonial = raven;
            await webServer.StartAsync();

            string baseUrl = $"https://127.0.0.1:{port}";
            using var tlsHandler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            };
            using var http = new HttpClient(tlsHandler) { Timeout = TimeSpan.FromSeconds(5) };

            using (var sitesRes = await http.GetAsync($"{baseUrl}/api/surface/tactical-sites"))
            {
                string sitesJson = await sitesRes.Content.ReadAsStringAsync();
                Assert(sitesRes.StatusCode == HttpStatusCode.OK &&
                       sitesJson.Contains("struct-module", StringComparison.Ordinal) &&
                       sitesJson.Contains("ruins-alpha", StringComparison.Ordinal),
                    $"GET /api/surface/tactical-sites failed: {sitesJson}");
            }

            using (var syncReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/colonisation/raven-sync"))
            {
                syncReq.Headers.Add("Origin", baseUrl);
                syncReq.Content = new StringContent("""{"force":true}""", Encoding.UTF8, "application/json");
                using var syncRes = await http.SendAsync(syncReq);
                string syncJson = await syncRes.Content.ReadAsStringAsync();
                Assert(syncRes.StatusCode == HttpStatusCode.OK &&
                       syncJson.Contains("\"success\":true", StringComparison.Ordinal),
                    $"POST /api/colonisation/raven-sync failed: {syncJson}");
            }
        }
        finally
        {
            HttpClientHeaderDefaults.TestHttpHandlerFactory = prevFactory;
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task TestV080PipAdvisorMiningThresholdsEncountersAndLedgerAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_v080_cat3_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            string journalDir = Path.Combine(tempDir, "Journals");
            string bindingsDir = Path.Combine(tempDir, "Bindings");
            Directory.CreateDirectory(journalDir);
            Directory.CreateDirectory(bindingsDir);

            var cfg = CreateIsolatedConfig(tempDir);
            cfg.Current.JournalFolderPath = journalDir;
            cfg.Current.BindingsFolderPath = bindingsDir;
            cfg.Current.InterfaceLanguage = "en-GB";
            cfg.Current.EnableAiCopilot = false;
            cfg.Current.AlertPreferences["pip-advisor"].VisualEnabled = true;
            cfg.Current.AlertPreferences["mining-prospect"].VisualEnabled = true;
            cfg.Current.AlertPreferences["target-massacre"].VisualEnabled = true;
            cfg.Current.AlertPreferences["target-known-pilot"].VisualEnabled = true;

            // 1. PipAdvisorEngine: all 4 rules + AlertService pip-advisor firing
            var fleeState = new ShipState
            {
                IsGameDetected = true,
                HasStatusTelemetry = true,
                RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.IsInDanger),
                HullHealth = 42.0,
                PipsSys = 2.0,
                PipsEng = 1.0,
                PipsWep = 3.0
            };
            var tankState = new ShipState
            {
                IsGameDetected = true,
                HasStatusTelemetry = true,
                RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.ShieldsUp | EliteStatusFlags.IsInDanger),
                HullHealth = 100.0,
                PipsSys = 1.5,
                PipsEng = 2.5,
                PipsWep = 2.0
            };
            var heatState = new ShipState
            {
                IsGameDetected = true,
                HasStatusTelemetry = true,
                RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.ShieldsUp | EliteStatusFlags.OverHeating),
                HullHealth = 100.0,
                PipsSys = 1.0,
                PipsEng = 1.0,
                PipsWep = 4.0
            };
            var wepState = new ShipState
            {
                IsGameDetected = true,
                HasStatusTelemetry = true,
                RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.ShieldsUp | EliteStatusFlags.HardpointsDeployed),
                HullHealth = 100.0,
                PipsSys = 3.0,
                PipsEng = 3.0,
                PipsWep = 0.0
            };

            Assert(PipAdvisorEngine.Evaluate(fleeState, false) is { AdviceCode: "shields-down-flee", RecommendedPreset: "escape", Urgency: 3 } &&
                   PipAdvisorEngine.Evaluate(tankState, false) is { AdviceCode: "under-fire-low-sys", RecommendedPreset: "tank", Urgency: 2 } &&
                   PipAdvisorEngine.Evaluate(heatState, false) is { AdviceCode: "overheat-high-wep", RecommendedPreset: "balanced", Urgency: 2 } &&
                   PipAdvisorEngine.Evaluate(wepState, false) is { AdviceCode: "hardpoints-no-wep", RecommendedPreset: "combat", Urgency: 1 },
                "PipAdvisorEngine must accurately evaluate all 4 tactical rules.");

            var bindings = new BindingsService(cfg);
            using var inputSim = new InputSimulatorService(bindings, cfg);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub, autoStart: false);
            string encountersPath = Path.Combine(tempDir, "tactical-encounters.json");
            using var encounters = new TacticalEncounterService(hub, watcher, encountersPath);
            using var ledger = new SessionLedgerService(hub, Path.Combine(tempDir, "session-ledger.json"));
            using var alerts = new AlertService(cfg, watcher, hub) { TacticalEncounters = encounters };

            watcher.ApplyCapiEnrichment(s =>
            {
                s.IsGameDetected = true;
                s.HasStatusTelemetry = true;
                s.RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.ShieldsUp | EliteStatusFlags.IsInDanger);
                s.HullHealth = 95.0;
                s.PipsSys = 1.0;
                s.PipsEng = 2.0;
                s.PipsWep = 3.0;
            });
            Assert(alerts.Alerts.Any(static a => a.AlertId == "pip-advisor"),
                "Low SYS under danger must emit pip-advisor alert.");

            // 2. MiningProspectorEvaluator: per-mineral thresholds, core filter, depleted & alerts
            cfg.Current.MiningTargetMinerals = "Platinum:25, Osmium:15";
            cfg.Current.MiningMinPercent = 25;
            cfg.Current.MiningTargetCores = "Alexandrite";

            using (var osmiumDoc = JsonDocument.Parse("""{"Remaining":100,"Materials":[{"Name":"Osmium","Proportion":18.5},{"Name":"Platinum","Proportion":20.0}]}"""))
            {
                var ev = MiningProspectorEvaluator.Evaluate(osmiumDoc.RootElement, cfg.Current);
                Assert(ev.IsJackpot && ev.VerdictCode == "JACKPOT" &&
                       ev.MaterialMatches.Count == 1 && ev.MaterialMatches[0].DisplayName == "Osmium",
                    "Osmium at 18.5% >= 15 must hit while Platinum at 20% < 25 must skip.");
            }
            using (var coreMatchDoc = JsonDocument.Parse("""{"Remaining":100,"MotherlodeMaterial":"Alexandrite","Materials":[]}"""))
            using (var coreSkipDoc = JsonDocument.Parse("""{"Remaining":100,"MotherlodeMaterial":"Bromellite","Materials":[]}"""))
            using (var depletedDoc = JsonDocument.Parse("""{"Remaining":0.0,"Materials":[{"Name":"Platinum","Proportion":50.0}]}"""))
            {
                Assert(MiningProspectorEvaluator.Evaluate(coreMatchDoc.RootElement, cfg.Current) is { IsJackpot: true, VerdictCode: "CORE", MatchedCore: "Alexandrite" } &&
                       !MiningProspectorEvaluator.Evaluate(coreSkipDoc.RootElement, cfg.Current).IsJackpot &&
                       MiningProspectorEvaluator.Evaluate(depletedDoc.RootElement, cfg.Current) is { IsDepleted: true, VerdictCode: "DEPLETED" },
                    "Core allowlist and depleted asteroid check must evaluate accurately.");
            }

            using (var prospDoc = JsonDocument.Parse("""{"timestamp":"2026-12-06T12:00:00Z","event":"ProspectedAsteroid","Remaining":100,"Materials":[{"Name":"Osmium","Proportion":21.0}]}"""))
            {
                hub.Publish(new GameJournalEvent("ProspectedAsteroid", DateTimeOffset.UtcNow, prospDoc.RootElement.Clone(), IsHistorical: false));
            }
            Assert(alerts.Alerts.Any(static a => a.AlertId == "mining-prospect"),
                "Per-mineral prospector hit must trigger mining-prospect alert.");

            // 3. TacticalEncounterService: dedup per lock, interdictor, massacre cross-match, watchlist reload & CWE-1236 CSV
            watcher.ApplyCapiEnrichment(s =>
            {
                s.CurrentSystem = "Deciat";
                s.MassacreStacks = new List<MassacreStackItem>
                {
                    new() { IssuingFaction = "FedCorp", TargetFaction = "Deciat Pirates", MissionCount = 2, RequiredKills = 12, TotalReward = 5_000_000 }
                };
            });

            using (var interDoc = JsonDocument.Parse("""{"timestamp":"2026-12-06T12:01:00Z","event":"Interdicted","Interdictor":"=CMD|GankerOne","IsPlayer":true}"""))
            {
                hub.Publish(new GameJournalEvent("Interdicted", DateTimeOffset.UtcNow, interDoc.RootElement.Clone(), IsHistorical: false));
            }
            for (int stage = 1; stage <= 3; stage++)
            {
                using var tgtDoc = JsonDocument.Parse(
                    $$"""{"timestamp":"2026-12-06T12:01:05Z","event":"ShipTargeted","TargetLocked":true,"ScanStage":{{stage}},"Ship":"FerDeLance","PilotName":"=CMD|GankerOne","Faction":"Deciat Pirates","LegalStatus":"Wanted","Bounty":350000}""");
                hub.Publish(new GameJournalEvent("ShipTargeted", DateTimeOffset.UtcNow, tgtDoc.RootElement.Clone(), IsHistorical: false));
            }

            var rec = encounters.Lookup("=CMD|GankerOne");
            Assert(rec is { TimesSeen: 1, InterdictionsByPilot: 1, IsCommander: true },
                $"Expected 1 encounter (ScanStage 1->3 deduped) and 1 interdiction, got Seen={rec?.TimesSeen}, Int={rec?.InterdictionsByPilot}.");
            Assert(alerts.Alerts.Any(static a => a.AlertId == "target-known-pilot") &&
                   alerts.Alerts.Any(static a => a.AlertId == "target-massacre"),
                "Targeting interdictor belonging to active massacre faction must trigger both target-known-pilot and target-massacre alerts.");

            Assert(encounters.SetWatchlistTag("=CMD|GankerOne", "Ganker", "=2+2 test note"),
                "Watchlist tagging must succeed.");
            string encCsv = encounters.ExportCsv();
            Assert(encCsv.Contains("\"'=CMD|GankerOne\"", StringComparison.Ordinal) &&
                   encCsv.Contains("\"'=2+2 test note\"", StringComparison.Ordinal),
                $"TacticalEncounterService CSV export must neutralize CWE-1236 formulas: {encCsv}");

            using (var reloadedEnc = new TacticalEncounterService(hub, watcher, encountersPath))
            {
                var r2 = reloadedEnc.Lookup("=CMD|GankerOne");
                Assert(r2 is { WatchlistTag: "Ganker", WatchlistNotes: "=2+2 test note" },
                    "Reloaded TacticalEncounterService must preserve watchlist annotations from disk.");
            }

            // 4. SessionLedgerService: 7-activity split, refined-to-sold mining vs trade split, rare mats, archive & delta
            DateTimeOffset t0 = DateTimeOffset.UtcNow.AddMinutes(-20);
            using (var docBounty = JsonDocument.Parse("""{"TotalReward":1500000}"""))
            using (var docExo = JsonDocument.Parse("""{"TotalEarnings":4000000}"""))
            using (var docRefined = JsonDocument.Parse("""{"Type":"platinum"}"""))
            using (var docSell = JsonDocument.Parse("""{"Type":"platinum","Count":2,"TotalSale":1000000}"""))
            using (var docMat = JsonDocument.Parse("""{"Category":"Manufactured","Name":"imperialshielding","Name_Localised":"Imperial Shielding","Count":3}"""))
            using (var docCol = JsonDocument.Parse("""{"MarketID":123,"Contributions":[{"Name":"Steel","Amount":20}]}"""))
            {
                ledger.RecordEvent("Bounty", docBounty.RootElement, t0);
                ledger.RecordEvent("SellOrganicData", docExo.RootElement, t0.AddMinutes(5));
                ledger.RecordEvent("MiningRefined", docRefined.RootElement, t0.AddMinutes(8));
                ledger.RecordEvent("MarketSell", docSell.RootElement, t0.AddMinutes(10)); // 1 refined -> 500k mining, 1 unrefined -> 500k trade
                ledger.RecordEvent("MaterialCollected", docMat.RootElement, t0.AddMinutes(12));
                ledger.RecordEvent("ColonisationContribution", docCol.RootElement, t0.AddMinutes(14));
            }

            var snap1 = ledger.GetSnapshot();
            long combatNet = snap1.Activities.First(static a => a.ActivityKey == "combat").NetCredits;
            long exoNet = snap1.Activities.First(static a => a.ActivityKey == "exobiology").NetCredits;
            long miningNet = snap1.Activities.First(static a => a.ActivityKey == "mining").NetCredits;
            long tradeNet = snap1.Activities.First(static a => a.ActivityKey == "trade").NetCredits;
            Assert(combatNet == 1_500_000 && exoNet == 4_000_000 && miningNet == 500_000 && tradeNet == 500_000 &&
                   snap1.RareMaterialsCollected == 3 &&
                   snap1.Activities.First(static a => a.ActivityKey == "colonisation").EventCount == 1,
                $"Ledger attribution mismatch: combat={combatNet}, exo={exoNet}, mining={miningNet}, trade={tradeNet}, rare={snap1.RareMaterialsCollected}.");

            Assert(ledger.ArchiveAndResetSession(), "ArchiveAndResetSession must archive non-empty session.");
            using (var docMission = JsonDocument.Parse("""{"Reward":2500000}"""))
            {
                ledger.RecordEvent("MissionCompleted", docMission.RootElement, DateTimeOffset.UtcNow);
            }
            var snap2 = ledger.GetSnapshot();
            Assert(snap2.RecentSessions.Count == 1 &&
                   snap2.HistoricalAvgCreditsPerHour > 0 &&
                   snap2.DeltaVsAveragePercent.HasValue &&
                   ledger.ExportCsv().Contains("Mission", StringComparison.OrdinalIgnoreCase) &&
                   ledger.ExportMarkdown().Contains("# HUDnopy Session Profitability Ledger", StringComparison.Ordinal),
                "Archived session history, delta %, CSV and Markdown export must populate cleanly.");

            // 5. Kestrel loopback endpoints
            int port;
            using (var tcp = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
            {
                tcp.Start();
                port = ((System.Net.IPEndPoint)tcp.LocalEndpoint).Port;
            }
            cfg.Current.WebAccessMode = "local";
            cfg.Current.WebServerPort = port;

            using var piper = new PiperTtsService();
            using var speech = new AlertSpeechService(alerts, cfg, piper);
            using var spansh = new SpanshSystemDataService(cfg, watcher);
            using var commSync = new CommunitySyncService(cfg, watcher, hub);
            using var galnet = new GalnetService();
            using var galaxy = new GalaxyStatusService();
            using var ai = new AiCopilotService(cfg, watcher, bindings, inputSim, spansh, commSync, galnet, galaxy, speech, hub);
            using var webServer = new WebServerService(cfg, watcher, bindings, inputSim, alerts, spansh, ai, galaxy, galnet);
            webServer.TacticalEncounters = encounters;
            webServer.SessionLedger = ledger;
            await webServer.StartAsync();

            string baseUrl = $"https://127.0.0.1:{port}";
            using var tlsHandler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            };
            using var http = new HttpClient(tlsHandler) { Timeout = TimeSpan.FromSeconds(5) };

            using (var pipReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/pips/preset"))
            {
                pipReq.Headers.Add("Origin", baseUrl);
                pipReq.Content = new StringContent("""{"preset":"tank"}""", Encoding.UTF8, "application/json");
                using var pipRes = await http.SendAsync(pipReq);
                string pipJson = await pipRes.Content.ReadAsStringAsync();
                Assert(pipRes.StatusCode == HttpStatusCode.OK && pipJson.Contains("\"preset\":\"tank\"", StringComparison.Ordinal),
                    $"POST /api/pips/preset failed: {pipJson}");
            }

            using (var mfReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/mining/filter"))
            {
                mfReq.Headers.Add("Origin", baseUrl);
                mfReq.Content = new StringContent("""{"targets":"Platinum:25, Osmium:15","minPercent":25,"cores":"Alexandrite"}""", Encoding.UTF8, "application/json");
                using var mfRes = await http.SendAsync(mfReq);
                string mfJson = await mfRes.Content.ReadAsStringAsync();
                Assert(mfRes.StatusCode == HttpStatusCode.OK && mfJson.Contains("Alexandrite", StringComparison.Ordinal),
                    $"POST /api/mining/filter with cores failed: {mfJson}");
            }

            using (var encRes = await http.GetAsync($"{baseUrl}/api/tactical/encounters"))
            {
                string encJson = await encRes.Content.ReadAsStringAsync();
                Assert(encRes.StatusCode == HttpStatusCode.OK && encJson.Contains("GankerOne", StringComparison.Ordinal),
                    $"GET /api/tactical/encounters failed: {encJson}");
            }

            using (var wlReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/tactical/watchlist"))
            {
                wlReq.Headers.Add("Origin", baseUrl);
                wlReq.Content = new StringContent("""{"pilotName":"CMDR TestTarget","tag":"Ally","notes":"Squadron lead"}""", Encoding.UTF8, "application/json");
                using var wlRes = await http.SendAsync(wlReq);
                string wlJson = await wlRes.Content.ReadAsStringAsync();
                Assert(wlRes.StatusCode == HttpStatusCode.OK && wlJson.Contains("\"success\":true", StringComparison.Ordinal),
                    $"POST /api/tactical/watchlist failed: {wlJson}");
            }

            using (var legRes = await http.GetAsync($"{baseUrl}/api/session/ledger"))
            {
                string legJson = await legRes.Content.ReadAsStringAsync();
                Assert(legRes.StatusCode == HttpStatusCode.OK && legJson.Contains("\"success\":true", StringComparison.Ordinal),
                    $"GET /api/session/ledger failed: {legJson}");
            }

            using (var archReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/session/ledger/archive"))
            {
                archReq.Headers.Add("Origin", baseUrl);
                archReq.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                using var archRes = await http.SendAsync(archReq);
                string archJson = await archRes.Content.ReadAsStringAsync();
                Assert(archRes.StatusCode == HttpStatusCode.OK && archJson.Contains("\"archived\":true", StringComparison.Ordinal),
                    $"POST /api/session/ledger/archive failed: {archJson}");
            }

            using (var csvRes = await http.GetAsync($"{baseUrl}/api/session/ledger/export?format=csv"))
            {
                string csvText = await csvRes.Content.ReadAsStringAsync();
                Assert(csvRes.StatusCode == HttpStatusCode.OK && csvText.Contains("CreditsPerHour", StringComparison.Ordinal),
                    $"GET /api/session/ledger/export failed: {csvText}");
            }

            // 6. Refinements: non-scoopable + low-fuel StartJump cue, mining/exploration AutoContext tabs
            var lowFuelState = new ShipState { HasFuelTelemetry = true, FuelMax = 32.0, FuelMain = 6.0 };
            var highFuelState = new ShipState { HasFuelTelemetry = true, FuelMax = 32.0, FuelMain = 26.0 };
            using (var jTts = JsonDocument.Parse("""{"StarSystem":"Synuefe A-1","StarClass":"TTS"}"""))
            using (var jScoop = JsonDocument.Parse("""{"StarSystem":"Sol","StarClass":"G"}"""))
            {
                var evTts = new GameJournalEvent("StartJump", DateTimeOffset.UtcNow, jTts.RootElement.Clone(), IsHistorical: false);
                var evScoop = new GameJournalEvent("StartJump", DateTimeOffset.UtcNow, jScoop.RootElement.Clone(), IsHistorical: false);
                string? cueLow = AiCopilotService.BuildDynamicEventCue(evTts, lowFuelState);
                string? cueHigh = AiCopilotService.BuildDynamicEventCue(evTts, highFuelState);
                string? cueScoop = AiCopilotService.BuildDynamicEventCue(evScoop, lowFuelState);
                Assert(!string.IsNullOrWhiteSpace(cueLow) && cueLow.Contains("TTS", StringComparison.Ordinal) &&
                       cueHigh is null && cueScoop is null,
                    $"Non-scoopable low-fuel cue mismatch: low='{cueLow}', high='{cueHigh}', scoop='{cueScoop}'.");
            }

            var deckTabs = new List<ResolvedDeckTab>
            {
                new("tab_combat", "Combat", "⚔", "combat", false, new List<ResolvedDeckButton>()),
                new("tab_mining", "Mining", "⛏", "mining", false, new List<ResolvedDeckButton>()),
                new("tab_exp", "Explore", "🔭", "exploration", false, new List<ResolvedDeckButton>())
            };
            var miningShip = new ShipState { RawFlags = (uint)(EliteStatusFlags.HardpointsDeployed | EliteStatusFlags.HudInAnalysisMode) };
            var scExpShip = new ShipState { RawFlags = (uint)(EliteStatusFlags.Supercruise | EliteStatusFlags.HudInAnalysisMode) };
            Assert(DeckLayoutService.ResolveAutoContextTabId(deckTabs, miningShip) == "tab_mining" &&
                   DeckLayoutService.ResolveAutoContextTabId(deckTabs.Where(static t => t.AutoContext != "mining").ToArray(), miningShip) == "tab_combat" &&
                   DeckLayoutService.ResolveAutoContextTabId(deckTabs, scExpShip) == "tab_exp",
                "DeckLayoutService.ResolveAutoContextTabId must resolve mining, combat fallback, and exploration contexts.");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task TestV080ProfileBundleFlightRecorderAndDeclarativePluginsAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_v080_cat6_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        int externalUploadCalls = 0;
        var webhookHitTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prevFactory = HttpClientHeaderDefaults.TestHttpHandlerFactory;
        HttpClientHeaderDefaults.TestHttpHandlerFactory = () => new DelegateHttpMessageHandler((request, ct) =>
        {
            string url = request.RequestUri?.ToString() ?? "";
            if (url.Contains("hooks.example.org", StringComparison.OrdinalIgnoreCase))
            {
                webhookHitTcs.TrySetResult(url);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json")
                });
            }

            Interlocked.Increment(ref externalUploadCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"msgnum":100}""", Encoding.UTF8, "application/json")
            });
        });

        try
        {
            // 1. ProfileBundleService: strip secrets on export, preserve destination secrets on import, reject Zip Slip
            string srcAppDir = Path.Combine(tempDir, "SrcApp");
            string dstAppDir = Path.Combine(tempDir, "DstApp");
            Directory.CreateDirectory(Path.Combine(srcAppDir, "Plugins"));
            Directory.CreateDirectory(dstAppDir);

            var srcCfg = CreateIsolatedConfig(srcAppDir);
            srcCfg.Current.ThemeAccentHex = "#11AAFF";
            srcCfg.Current.EdsmApiKey = "SRC_SECRET_EDSM";
            srcCfg.Current.RavenColonialApiKey = "SRC_SECRET_RAVEN";
            await File.WriteAllTextAsync(Path.Combine(srcAppDir, "commander-logbook.json"), """[{"Title":"Voyage"}]""");
            string bundleZip = Path.Combine(tempDir, "profile.zip");

            var expRes = ProfileBundleService.ExportBundleZip(bundleZip, srcCfg, srcAppDir);
            Assert(expRes.Success && File.Exists(bundleZip), $"Bundle export failed: {expRes.Message}");

            using (var zipCheck = ZipFile.OpenRead(bundleZip))
            {
                var cfgEntry = zipCheck.GetEntry("config.portable.json");
                Assert(cfgEntry is not null, "Bundle must contain config.portable.json.");
                using var sr = new StreamReader(cfgEntry!.Open(), Encoding.UTF8);
                string portableText = await sr.ReadToEndAsync();
                Assert(!portableText.Contains("SRC_SECRET_EDSM", StringComparison.Ordinal) &&
                       !portableText.Contains("SRC_SECRET_RAVEN", StringComparison.Ordinal) &&
                       !portableText.Contains("dpapi:", StringComparison.Ordinal) &&
                       portableText.Contains("#11AAFF", StringComparison.Ordinal),
                    "Exported portable bundle must strip all secrets and DPAPI ciphers while retaining theme/settings.");
            }

            var dstCfg = CreateIsolatedConfig(dstAppDir);
            dstCfg.Current.EdsmApiKey = "DST_LOCAL_SECRET";
            dstCfg.Current.ThemeAccentHex = "#FF7100";
            dstCfg.Save();

            var impRes = ProfileBundleService.ImportBundleZip(bundleZip, dstCfg, dstAppDir);
            Assert(impRes.Success &&
                   dstCfg.Current.ThemeAccentHex == "#11AAFF" &&
                   dstCfg.Current.EdsmApiKey == "DST_LOCAL_SECRET" &&
                   File.Exists(Path.Combine(dstAppDir, "commander-logbook.json")),
                $"Imported bundle must apply portable settings + companions and preserve destination secrets: {impRes.Message}");

            // Reject Zip-Slip malicious archive
            string evilZip = Path.Combine(tempDir, "evil.zip");
            using (var ez = ZipFile.Open(evilZip, ZipArchiveMode.Create))
            {
                var badEntry = ez.CreateEntry("../../outside.txt");
                using var bw = new StreamWriter(badEntry.Open());
                await bw.WriteAsync("pwn");
            }
            var evilRes = ProfileBundleService.ImportBundleZip(evilZip, dstCfg, dstAppDir);
            Assert(!evilRes.Success && evilRes.Message.Contains("unsafe", StringComparison.OrdinalIgnoreCase),
                $"ProfileBundleService must reject Zip-Slip path traversal: {evilRes.Message}");

            // 2. DeclarativePluginService: opt-in isolation, rule alerts, voice macros, widgets & SSRF guard
            string journalDir = Path.Combine(tempDir, "Journals");
            string bindingsDir = Path.Combine(tempDir, "Bindings");
            string pluginsDir = Path.Combine(tempDir, "Plugins");
            string recDir = Path.Combine(tempDir, "Recordings");
            Directory.CreateDirectory(journalDir);
            Directory.CreateDirectory(bindingsDir);

            dstCfg.Current.JournalFolderPath = journalDir;
            dstCfg.Current.BindingsFolderPath = bindingsDir;
            dstCfg.Current.InterfaceLanguage = "en-GB";
            dstCfg.Current.EnableAiCopilot = false;
            dstCfg.Current.EnableEddnUpload = true;
            dstCfg.Current.AlertPreferences["plugin-alert"].VisualEnabled = true;

            var bindings = new BindingsService(dstCfg);
            using var inputSim = new InputSimulatorService(bindings, dstCfg);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(dstCfg, inputSim, hub, autoStart: false);
            using var alerts = new AlertService(dstCfg, watcher, hub);
            using var commSync = new CommunitySyncService(dstCfg, watcher, hub);
            using var plugins = new DeclarativePluginService(dstCfg, watcher, hub, pluginsDir);
            plugins.PluginAlertRaised += (title, body) => alerts.NotifyPluginAlert(title, body);

            Assert(DeclarativePluginService.IsSafeExternalWebhookUrl("https://hooks.example.org/hook") &&
                   !DeclarativePluginService.IsSafeExternalWebhookUrl("http://hooks.example.org/hook") &&
                   !DeclarativePluginService.IsSafeExternalWebhookUrl("https://127.0.0.1/hook") &&
                   !DeclarativePluginService.IsSafeExternalWebhookUrl("https://localhost/hook") &&
                   !DeclarativePluginService.IsSafeExternalWebhookUrl("https://192.168.1.5/hook"),
                "SSRF webhook validator must enforce HTTPS and reject loopback/private hosts.");

            string samplePath = plugins.CreateSamplePlugin();
            Assert(File.Exists(samplePath) &&
                   plugins.GetPluginSummaries().Any(static p => p.Id == "fuel-emergency-helper" && !p.Enabled) &&
                   plugins.GetEnabledVoiceMacros().Count == 0 &&
                   plugins.GetRenderedWidgets(watcher.State).Count == 0,
                "Newly created sample plugin must start disabled by default with zero active macros/widgets.");

            // Add custom webhook rule plugin & enable it (AllowPluginWebhooks=true)
            await File.WriteAllTextAsync(Path.Combine(pluginsDir, "custom-hook.plugin.json"), """
            {
              "id": "custom-hook",
              "name": "Custom Hook",
              "version": "1.0.0",
              "eventRules": [
                {
                  "eventType": "Shutdown",
                  "alertTitle": "HookTitle",
                  "alertMessage": "Clean exit at {CurrentSystem}",
                  "webhookUrl": "https://hooks.example.org/hook"
                }
              ],
              "voiceCommands": [
                { "triggerPhrase": "custom ping", "steps": "ResetPowerDistribution", "spokenConfirmation": "Pinged" }
              ],
              "widgets": [
                { "title": "WidgetOne", "template": "Sys={CurrentSystem}" }
              ]
            }
            """);
            plugins.ReloadPlugins();
            Assert(plugins.SetPluginEnabled("custom-hook", true), "Must enable valid plugin.");
            Assert(plugins.GetEnabledVoiceMacros().Count == 1 && plugins.GetRenderedWidgets(watcher.State).Count == 1,
                "Enabled plugin must expose voice macro and rendered widget.");

            dstCfg.Current.AllowPluginWebhooks = true;
            watcher.ApplyCapiEnrichment(s => s.CurrentSystem = "Shinrarta Dezhra");
            using (var sdDoc = JsonDocument.Parse("""{"timestamp":"2026-12-06T12:20:00Z","event":"Shutdown"}"""))
            {
                hub.Publish(new GameJournalEvent("Shutdown", DateTimeOffset.UtcNow, sdDoc.RootElement.Clone(), IsHistorical: false));
            }
            string hitUrl = await webhookHitTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert(hitUrl.Contains("hooks.example.org", StringComparison.Ordinal) &&
                   alerts.Alerts.Any(static a => a.AlertId == "plugin-alert"),
                "Enabled plugin rule must raise plugin-alert and invoke allowed HTTPS webhook on live event.");

            // 3. FlightRecorderService: record Journal frames -> compressed .hudrec.gz -> replay at 5x with 0 EDDN calls!
            using var recorder = new FlightRecorderService(watcher, hub, recDir);
            string recFile = Path.Combine(recDir, "test-flight.hudrec.gz");
            var recStart = recorder.StartRecording(recFile);
            Assert(recStart.Success, $"StartRecording failed: {recStart.Message}");

            // Write an FSDJump recorded frame while keeping external upload count reset before replay
            using (var jumpDoc = JsonDocument.Parse("""{"timestamp":"2026-12-06T12:25:00Z","event":"FSDJump","StarSystem":"Beagle Point","StarPos":[-1111, -134, 65269],"StarClass":"K"}"""))
            {
                hub.Publish(new GameJournalEvent("FSDJump", DateTimeOffset.UtcNow, jumpDoc.RootElement.Clone(), IsHistorical: false));
            }
            var recStop = recorder.StopRecording();
            Assert(recStop.Success && recStop.FramesRecorded == 1 && File.Exists(recFile),
                $"Expected 1 recorded frame, got success={recStop.Success}, frames={recStop.FramesRecorded}.");

            Interlocked.Exchange(ref externalUploadCalls, 0);
            watcher.ApplyCapiEnrichment(s => s.CurrentSystem = "Sol");
            dstCfg.Current.AlertPreferences["jump-arrival"].VisualEnabled = true;

            var repStart = await recorder.StartReplayAsync(recFile, speedMultiplier: 5.0);
            Assert(repStart.Success, $"StartReplayAsync failed: {repStart.Message}");

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && (watcher.State.CurrentSystem != "Beagle Point" || recorder.GetStatus().IsReplaying))
                await Task.Delay(25);

            Assert(watcher.State.CurrentSystem == "Beagle Point" &&
                   !watcher.IsReplayMode &&
                   Volatile.Read(ref externalUploadCalls) == 0,
                $"Offline replay must update ShipState to Beagle Point, exit IsReplayMode, and make 0 external uploads (calls={externalUploadCalls}).");

            // 4. Kestrel /api/recorder/* & /api/plugins* endpoints
            int port;
            using (var tcp = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
            {
                tcp.Start();
                port = ((System.Net.IPEndPoint)tcp.LocalEndpoint).Port;
            }
            dstCfg.Current.WebAccessMode = "local";
            dstCfg.Current.WebServerPort = port;

            using var piper = new PiperTtsService();
            using var speech = new AlertSpeechService(alerts, dstCfg, piper);
            using var spansh = new SpanshSystemDataService(dstCfg, watcher);
            using var galnet = new GalnetService();
            using var galaxy = new GalaxyStatusService();
            using var ai = new AiCopilotService(dstCfg, watcher, bindings, inputSim, spansh, commSync, galnet, galaxy, speech, hub) { DeclarativePlugins = plugins };
            using var webServer = new WebServerService(dstCfg, watcher, bindings, inputSim, alerts, spansh, ai, galaxy, galnet);
            webServer.FlightRecorder = recorder;
            webServer.DeclarativePlugins = plugins;
            await webServer.StartAsync();

            string baseUrl = $"https://127.0.0.1:{port}";
            using var tlsHandler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            };
            using var http = new HttpClient(tlsHandler) { Timeout = TimeSpan.FromSeconds(5) };

            using (var recRes = await http.GetAsync($"{baseUrl}/api/recorder/status"))
            {
                string rj = await recRes.Content.ReadAsStringAsync();
                Assert(recRes.StatusCode == HttpStatusCode.OK && rj.Contains("\"success\":true", StringComparison.Ordinal),
                    $"GET /api/recorder/status failed: {rj}");
            }

            using (var plgRes = await http.GetAsync($"{baseUrl}/api/plugins"))
            {
                string pj = await plgRes.Content.ReadAsStringAsync();
                Assert(plgRes.StatusCode == HttpStatusCode.OK && pj.Contains("custom-hook", StringComparison.Ordinal),
                    $"GET /api/plugins failed: {pj}");
            }

            using (var togReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/plugins/toggle"))
            {
                togReq.Headers.Add("Origin", baseUrl);
                togReq.Content = new StringContent("""{"id":"fuel-emergency-helper","enabled":true}""", Encoding.UTF8, "application/json");
                using var togRes = await http.SendAsync(togReq);
                string tj = await togRes.Content.ReadAsStringAsync();
                Assert(togRes.StatusCode == HttpStatusCode.OK && tj.Contains("\"success\":true", StringComparison.Ordinal),
                    $"POST /api/plugins/toggle failed: {tj}");
            }
        }
        finally
        {
            HttpClientHeaderDefaults.TestHttpHandlerFactory = prevFactory;
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task TestV080HapticsStreamDeckHardwareApiAndUdpLedBridgeAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_v080_cat7_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            // 1. HapticTelemetryService: valid PCM16 WAV header + non-zero sub-bass waveform for all 5 effects
            foreach (var kind in Enum.GetValues<HapticEffectKind>())
            {
                byte[] wav = HapticTelemetryService.SynthesizeEffectWav(kind, 0.8);
                Assert(wav.Length > 44 &&
                       wav[0] == 'R' && wav[1] == 'I' && wav[2] == 'F' && wav[3] == 'F' &&
                       wav[8] == 'W' && wav[9] == 'A' && wav[10] == 'V' && wav[11] == 'E',
                    $"Haptic WAV {kind} must have valid RIFF/WAVE header (len={wav.Length}).");

                short peak = 0;
                for (int i = 44; i + 1 < wav.Length; i += 2)
                {
                    short sample = BitConverter.ToInt16(wav, i);
                    short abs = sample == short.MinValue ? short.MaxValue : Math.Abs(sample);
                    if (abs > peak) peak = abs;
                }
                Assert(peak > 1000, $"Haptic WAV {kind} must contain audible sub-bass energy (peak={peak}).");
            }

            // 2. HardwareTelemetrySnapshotBuilder: 6 LED states + SVG icons
            var dangerLed = HardwareTelemetrySnapshotBuilder.ResolveLedState(
                new ShipState { RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.OverHeating) }, "#FF7100");
            var shieldsLed = HardwareTelemetrySnapshotBuilder.ResolveLedState(
                new ShipState { RawFlags = (uint)EliteStatusFlags.InMainShip, HasShieldTelemetry = true }, "#FF7100");
            var landLed = HardwareTelemetrySnapshotBuilder.ResolveLedState(
                new ShipState { RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.ShieldsUp | EliteStatusFlags.LandingGearDown), HasShieldTelemetry = true }, "#FF7100");
            var scLed = HardwareTelemetrySnapshotBuilder.ResolveLedState(
                new ShipState { RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.ShieldsUp | EliteStatusFlags.Supercruise), HasShieldTelemetry = true }, "#FF7100");
            var wepLed = HardwareTelemetrySnapshotBuilder.ResolveLedState(
                new ShipState { RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.ShieldsUp | EliteStatusFlags.HardpointsDeployed), HasShieldTelemetry = true }, "#FF7100");
            var normLed = HardwareTelemetrySnapshotBuilder.ResolveLedState(
                new ShipState { RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.ShieldsUp), HasShieldTelemetry = true }, "#11AAFF");

            Assert(dangerLed is { Hex: "#FF1A1A", Pattern: "blink_fast" } &&
                   shieldsLed is { Hex: "#FF0055", Pattern: "pulse" } &&
                   landLed is { Hex: "#FFB300", Pattern: "solid" } &&
                   scLed is { Hex: "#2299FF", Pattern: "sweep" } &&
                   wepLed is { Hex: "#FF5500", Pattern: "solid" } &&
                   normLed is { Hex: "#11AAFF", Pattern: "solid" },
                "HardwareTelemetrySnapshotBuilder.ResolveLedState must prioritize all 6 LED telemetry states.");

            var cfg = CreateIsolatedConfig(tempDir);
            cfg.Current.JournalFolderPath = tempDir;
            cfg.Current.BindingsFolderPath = tempDir;
            cfg.Current.InterfaceLanguage = "en-GB";
            cfg.Current.EnableAiCopilot = false;
            cfg.Current.EnableHaptics = false;
            cfg.Current.EnableHardwareApi = false;
            cfg.Current.EnableHardwareUdp = false;

            var snap = HardwareTelemetrySnapshotBuilder.Build(
                new ShipState { CurrentSystem = "Shinrarta Dezhra", PipsSys = 2, PipsEng = 3, PipsWep = 1, AssignedLandingPad = 14 },
                cfg.Current);
            foreach (string iconKey in new[] { "pips", "fuel", "hull", "gear", "hardpoints", "shields", "heat", "pad", "led" })
            {
                string svg = HardwareTelemetrySnapshotBuilder.BuildSvgIcon(iconKey, snap);
                Assert(svg.Contains("<svg", StringComparison.Ordinal) && svg.Contains("</svg>", StringComparison.Ordinal),
                    $"BuildSvgIcon('{iconKey}') must emit valid SVG markup.");
            }

            // 3. HardwareTelemetryBridgeService: host allowlist & live loopback UDP packet delivery
            Assert(HardwareTelemetryBridgeService.IsAllowedLocalOrLanHost("127.0.0.1", out _) &&
                   HardwareTelemetryBridgeService.IsAllowedLocalOrLanHost("localhost", out _) &&
                   HardwareTelemetryBridgeService.IsAllowedLocalOrLanHost("192.168.1.50", out _) &&
                   HardwareTelemetryBridgeService.IsAllowedLocalOrLanHost("10.0.0.5", out _) &&
                   !HardwareTelemetryBridgeService.IsAllowedLocalOrLanHost("8.8.8.8", out _) &&
                   !HardwareTelemetryBridgeService.IsAllowedLocalOrLanHost("evil.example", out _),
                "HardwareTelemetryBridgeService must restrict UDP hosts strictly to loopback or RFC1918 LAN.");

            var bindings = new BindingsService(cfg);
            using var inputSim = new InputSimulatorService(bindings, cfg);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub, autoStart: false);
            using var haptics = new HapticTelemetryService(cfg, watcher, hub);
            using var bridge = new HardwareTelemetryBridgeService(cfg, watcher);
            using var alerts = new AlertService(cfg, watcher, hub);

            using var udpReceiver = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
            int udpPort = ((System.Net.IPEndPoint)udpReceiver.Client.LocalEndPoint!).Port;
            cfg.Current.HardwareUdpHost = "127.0.0.1";
            cfg.Current.HardwareUdpPort = udpPort;

            watcher.ApplyCapiEnrichment(s => s.CurrentSystem = "Sol");
            Assert(bridge.PacketsSent == 0, "Disabled UDP bridge must emit 0 packets.");

            cfg.Current.EnableHardwareUdp = true;
            var recvTask = udpReceiver.ReceiveAsync();
            watcher.ApplyCapiEnrichment(s => s.CurrentSystem = "Achenar");
            var udpResult = await recvTask.WaitAsync(TimeSpan.FromSeconds(5));
            string udpPayload = Encoding.UTF8.GetString(udpResult.Buffer);
            Assert(udpPayload.Contains("Achenar", StringComparison.Ordinal) &&
                   udpPayload.Contains("ledColorHex", StringComparison.Ordinal),
                $"Received UDP LED packet missing expected payload: {udpPayload}");

            // 4. Kestrel /api/hardware/state, /api/hardware/icon/{key}.svg, WS /ws/hardware (opt-in + Origin check)
            int port;
            using (var tcp = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
            {
                tcp.Start();
                port = ((System.Net.IPEndPoint)tcp.LocalEndpoint).Port;
            }
            cfg.Current.WebAccessMode = "local";
            cfg.Current.WebServerPort = port;

            using var piper = new PiperTtsService();
            using var speech = new AlertSpeechService(alerts, cfg, piper);
            using var spansh = new SpanshSystemDataService(cfg, watcher);
            using var commSync = new CommunitySyncService(cfg, watcher, hub);
            using var galnet = new GalnetService();
            using var galaxy = new GalaxyStatusService();
            using var ai = new AiCopilotService(cfg, watcher, bindings, inputSim, spansh, commSync, galnet, galaxy, speech, hub);
            using var webServer = new WebServerService(cfg, watcher, bindings, inputSim, alerts, spansh, ai, galaxy, galnet);
            await webServer.StartAsync();

            string baseUrl = $"https://127.0.0.1:{port}";
            using var tlsHandler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            };
            using var http = new HttpClient(tlsHandler) { Timeout = TimeSpan.FromSeconds(5) };

            using (var disabledRes = await http.GetAsync($"{baseUrl}/api/hardware/state"))
            {
                Assert(disabledRes.StatusCode == HttpStatusCode.NotFound,
                    $"Disabled Hardware API must return 404, got {disabledRes.StatusCode}.");
            }

            cfg.Current.EnableHardwareApi = true;
            using (var stateRes = await http.GetAsync($"{baseUrl}/api/hardware/state"))
            {
                string stateJson = await stateRes.Content.ReadAsStringAsync();
                Assert(stateRes.StatusCode == HttpStatusCode.OK &&
                       stateJson.Contains("Achenar", StringComparison.Ordinal) &&
                       stateJson.Contains("ledColorHex", StringComparison.Ordinal),
                    $"GET /api/hardware/state failed: {stateJson}");
            }

            using (var svgRes = await http.GetAsync($"{baseUrl}/api/hardware/icon/pips.svg"))
            {
                string svgBody = await svgRes.Content.ReadAsStringAsync();
                Assert(svgRes.StatusCode == HttpStatusCode.OK &&
                       svgRes.Content.Headers.ContentType?.MediaType == "image/svg+xml" &&
                       svgBody.Contains("PIPS", StringComparison.Ordinal),
                    $"GET /api/hardware/icon/pips.svg failed: {svgBody}");
            }

            using (var hwWs = new System.Net.WebSockets.ClientWebSocket())
            {
                hwWs.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
                await hwWs.ConnectAsync(new Uri($"wss://127.0.0.1:{port}/ws/hardware"), CancellationToken.None);
                var buf = new byte[4096];
                var msg = await hwWs.ReceiveAsync(buf, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
                string wsJson = Encoding.UTF8.GetString(buf, 0, msg.Count);
                Assert(wsJson.Contains("Achenar", StringComparison.Ordinal) && wsJson.Contains("ledPattern", StringComparison.Ordinal),
                    $"WS /ws/hardware initial frame invalid: {wsJson}");
                await hwWs.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
            }

            bool rejectedForeignOrigin = false;
            using (var evilWs = new System.Net.WebSockets.ClientWebSocket())
            {
                evilWs.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
                evilWs.Options.SetRequestHeader("Origin", "https://evil.example");
                try
                {
                    await evilWs.ConnectAsync(new Uri($"wss://127.0.0.1:{port}/ws/hardware"), CancellationToken.None);
                }
                catch (System.Net.WebSockets.WebSocketException)
                {
                    rejectedForeignOrigin = true;
                }
            }
            Assert(rejectedForeignOrigin, "WS /ws/hardware must reject foreign Origin headers with 403.");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task TestV080PowerplayTacticalWingSyncE2eeAndBgsPostTickAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_cat8_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var prevFactory = HttpClientHeaderDefaults.TestHttpHandlerFactory;

        try
        {
            // 1. Powerplay 2.0 Tactical: rank progression, Thursday 07:00 UTC weekly cycle, and Journal tactics
            var (r1, next1, toNext1, pct1) = PowerplayTacticalService.ComputeRankProgression(0, 0);
            Assert(r1 == 0 && next1 == 2000 && toNext1 == 2000 && pct1 == 0,
                $"Unexpected unpledged rank metrics: {r1}/{next1}/{toNext1}/{pct1}");

            var (r3, next3, toNext3, pct3) = PowerplayTacticalService.ComputeRankProgression(3, 6000);
            Assert(r3 == 3 && next3 == 9000 && toNext3 == 3000 && Math.Abs(pct3 - 25.0) < 0.1,
                $"Unexpected Rank 3 progression metrics: r={r3}, next={next3}, toNext={toNext3}, pct={pct3}");

            var (r105, next105, toNext105, _) = PowerplayTacticalService.ComputeRankProgression(105, 815_000);
            Assert(r105 == 105 && next105 == 823_000 && toNext105 == 8_000,
                $"Unexpected Rank 105 progression metrics: r={r105}, next={next105}, toNext={toNext105}");

            var beforeThuReset = new DateTimeOffset(2026, 12, 10, 6, 59, 0, TimeSpan.Zero); // Thursday 06:59 UTC
            var (cStart1, cEnd1) = PowerplayTacticalService.GetWeeklyCycleBoundsUtc(beforeThuReset);
            Assert(cStart1 == new DateTimeOffset(2026, 12, 3, 7, 0, 0, TimeSpan.Zero) &&
                   cEnd1 == new DateTimeOffset(2026, 12, 10, 7, 0, 0, TimeSpan.Zero),
                $"Cycle before Thursday 07:00 UTC mismatch: {cStart1}..{cEnd1}");

            var afterThuReset = new DateTimeOffset(2026, 12, 10, 7, 5, 0, TimeSpan.Zero);
            var (cStart2, _) = PowerplayTacticalService.GetWeeklyCycleBoundsUtc(afterThuReset);
            Assert(cStart2 == new DateTimeOffset(2026, 12, 10, 7, 0, 0, TimeSpan.Zero),
                $"Cycle after Thursday 07:00 UTC mismatch: {cStart2}");

            var hub = new GameEventHub();
            using var ppService = new PowerplayTacticalService(hub);
            static JsonElement ParseJson(string json)
            {
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.Clone();
            }

            DateTimeOffset cycleNow = cStart2.AddHours(2);
            DateTimeOffset currentCycleNow = DateTimeOffset.UtcNow;
            var (activeStart, _) = PowerplayTacticalService.GetWeeklyCycleBoundsUtc(currentCycleNow);
            DateTimeOffset inActiveCycle = activeStart.AddMinutes(30);

            hub.Publish(new GameJournalEvent("Powerplay", inActiveCycle, ParseJson(
                """{"Power":"Aisling Duval","Rank":2,"Merits":3500,"TimePledged":86400}"""), IsHistorical: false));
            hub.Publish(new GameJournalEvent("FSDJump", inActiveCycle.AddMinutes(1), ParseJson(
                """{"StarSystem":"Cubeo","ControllingPower":"Aisling Duval","PowerplayState":"Fortified","PowerplayStateControlProgress":0.72,"PowerplayStateReinforcement":410,"PowerplayStateUndermining":80,"SystemEconomy_Localised":"Extraction"}"""), IsHistorical: false));
            hub.Publish(new GameJournalEvent("PowerplayMerits", inActiveCycle.AddMinutes(2), ParseJson(
                """{"Power":"Aisling Duval","MeritsGained":1200,"TotalMerits":4700}"""), IsHistorical: false));

            var ppSnap = ppService.Current;
            Assert(ppSnap.PledgedPower == "Aisling Duval" &&
                   ppSnap.Rank == 2 &&
                   ppSnap.TotalMerits == 4700 &&
                   ppSnap.SessionMerits == 1200 &&
                   ppSnap.MeritsPerHour > 0 &&
                   ppSnap.WeeklyCycleMerits == 1200 &&
                   ppSnap.CurrentSystem.TacticalRole == "reinforce" &&
                   ppSnap.CurrentSystem.ControlProgressPercent == 72.0 &&
                   ppSnap.SuggestedActivities.Any(static a => a.Activity.Contains("Mined", StringComparison.OrdinalIgnoreCase)),
                $"Powerplay fortify/reinforce tactical snapshot invalid: {ppSnap}");

            hub.Publish(new GameJournalEvent("FSDJump", inActiveCycle.AddMinutes(5), ParseJson(
                """{"StarSystem":"Kamadhenu","ControllingPower":"Arissa Lavigny-Duval","PowerplayState":"Stronghold","PowerplayStateControlProgress":0.85}"""), IsHistorical: false));
            Assert(ppService.Current.CurrentSystem.TacticalRole == "undermine" &&
                   ppService.Current.SuggestedActivities.Any(static a => a.Activity.Contains("Holoscreen", StringComparison.OrdinalIgnoreCase)),
                "Rival ControllingPower must classify as 'undermine'.");

            hub.Publish(new GameJournalEvent("FSDJump", inActiveCycle.AddMinutes(6), ParseJson(
                """{"StarSystem":"Synuefe XR-H","ControllingPower":"","PowerplayState":"Unoccupied"}"""), IsHistorical: false));
            Assert(ppService.Current.CurrentSystem.TacticalRole == "acquire",
                "Unoccupied system must classify as 'acquire'.");
            Assert(ppService.BuildCopilotContextSummary().Contains("Aisling Duval", StringComparison.Ordinal),
                "COVAS Powerplay context summary missing pledged power.");

            // 2. WingSyncCrypto E2EE AES-256-GCM & URL policy
            string psk = WingSyncService.GenerateSecretKey();
            Assert(psk.Length >= 24, "Generated room PSK too short.");
            byte[] cipherFrame = WingSyncCrypto.EncryptEnvelope(psk, "alpha-wing", """{"commander":"CMDR One"}""", DateTimeOffset.UtcNow);
            Assert(WingSyncCrypto.TryDecryptEnvelope(psk, "alpha-wing", cipherFrame, out string decJson, out string nonce1, out _),
                "Valid E2EE envelope must decrypt cleanly.");
            Assert(decJson.Contains("CMDR One", StringComparison.Ordinal) && !string.IsNullOrEmpty(nonce1),
                "Decrypted WingSync JSON mismatch.");
            Assert(!WingSyncCrypto.TryDecryptEnvelope("WrongSecretKey123456", "alpha-wing", cipherFrame, out _, out _, out _),
                "Wrong PSK must fail AES-GCM authentication.");

            byte[] tampered = (byte[])cipherFrame.Clone();
            tampered[^5] ^= 0x5A;
            Assert(!WingSyncCrypto.TryDecryptEnvelope(psk, "alpha-wing", tampered, out _, out _, out _),
                "Tampered ciphertext/tag must fail AES-GCM verification.");

            byte[] staleFrame = WingSyncCrypto.EncryptEnvelope(psk, "alpha-wing", """{"commander":"CMDR Stale"}""", DateTimeOffset.UtcNow.AddMinutes(-5));
            Assert(!WingSyncCrypto.TryDecryptEnvelope(psk, "alpha-wing", staleFrame, out _, out _, out _),
                "Stale timestamp envelope must be rejected.");

            Assert(WingSyncService.IsAllowedWingEndpointUrl("ws://127.0.0.1:8080/ws/wing", out bool priv1, out _) && priv1, "Loopback ws:// should be allowed.");
            Assert(WingSyncService.IsAllowedWingEndpointUrl("ws://192.168.10.20:8080/ws/wing", out bool priv2, out _) && priv2, "RFC1918 LAN ws:// should be allowed.");
            Assert(WingSyncService.IsAllowedWingEndpointUrl("ws://100.80.12.34:8080/ws/wing", out bool priv3, out _) && priv3, "Tailscale/CGNAT ws:// should be allowed.");
            Assert(WingSyncService.IsAllowedWingEndpointUrl("wss://relay.wing.example/ws/wing", out _, out _), "Public wss:// should be allowed.");
            Assert(!WingSyncService.IsAllowedWingEndpointUrl("ws://8.8.8.8:8080/ws/wing", out _, out _), "Public unencrypted ws:// must be rejected.");
            Assert(!WingSyncService.IsAllowedWingEndpointUrl("ws://relay.wing.example/ws/wing", out _, out _), "Domain unencrypted ws:// must be rejected.");
            Assert(!WingSyncService.IsAllowedWingEndpointUrl("wss://user:pass@relay.wing.example/ws/wing", out _, out _), "Userinfo URLs must be rejected.");

            // Logger redaction & DPAPI encryption round-trip for WingSyncSecretKey
            string sanitizedLog = AppDiagnosticsLogger.SanitizeText($"WingSyncSecretKey={psk} \"WingSyncSecretKey\":\"{psk}\"");
            Assert(!sanitizedLog.Contains(psk, StringComparison.Ordinal) && sanitizedLog.Contains("[REMOVED]", StringComparison.Ordinal),
                $"WingSyncSecretKey leaked through AppDiagnosticsLogger.SanitizeText: {sanitizedLog}");

            string hostCfgPath = Path.Combine(tempDir, "host-config.json");
            var hostCfg = new ConfigService(hostCfgPath);
            hostCfg.Current.WingSyncSecretKey = psk;
            hostCfg.Save();
            string rawDiskCfg = File.ReadAllText(hostCfgPath);
            Assert(!rawDiskCfg.Contains(psk, StringComparison.Ordinal) && rawDiskCfg.Contains("dpapi:", StringComparison.Ordinal),
                "WingSyncSecretKey must be stored DPAPI-encrypted on disk.");
            var reloadedHostCfg = new ConfigService(hostCfgPath);
            Assert(reloadedHostCfg.Current.WingSyncSecretKey == psk, "Reloaded DPAPI WingSyncSecretKey mismatch.");

            // 3. Real Host (/ws/wing) <-> Client WingSync E2EE + pinned SHA-256 cert + REST APIs
            int port;
            using (var tcp = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
            {
                tcp.Start();
                port = ((System.Net.IPEndPoint)tcp.LocalEndpoint).Port;
            }

            var hostBindings = new BindingsService(hostCfg);
            using var hostInputSim = new InputSimulatorService(hostBindings, hostCfg);
            var hostHub = new GameEventHub();
            using var hostWatcher = new EliteFileWatcherService(hostCfg, hostInputSim, hostHub, autoStart: false);
            using var hostAlerts = new AlertService(hostCfg, hostWatcher, hostHub);
            using var hostPiper = new PiperTtsService();
            using var hostSpeech = new AlertSpeechService(hostAlerts, hostCfg, hostPiper);
            using var hostSpansh = new SpanshSystemDataService(hostCfg, hostWatcher);
            using var hostComm = new CommunitySyncService(hostCfg, hostWatcher, hostHub);
            using var hostGalnet = new GalnetService();
            using var hostGalaxy = new GalaxyStatusService();
            using var hostBgs = new EliteBgsWatchlistService(hostCfg, hostWatcher, galaxyStatus: hostGalaxy, historyFilePath: Path.Combine(tempDir, "host-bgs.json"));
            using var hostAi = new AiCopilotService(hostCfg, hostWatcher, hostBindings, hostInputSim, hostSpansh, hostComm, hostGalnet, hostGalaxy, hostSpeech, hostHub, hostBgs)
            {
                PowerplayTactical = ppService
            };
            using var hostWing = new WingSyncService(hostCfg, hostWatcher, hostHub);
            Assert(!hostWing.Current.Enabled && !hostWing.Current.IsConnected && hostWing.Current.PeerCount == 0,
                "Disabled WingSync must remain idle with 0 connections.");

            hostWatcher.ApplyCapiEnrichment(s =>
            {
                s.CommanderName = "CMDR Host";
                s.ShipName = "Valkyrie";
                s.CurrentSystem = "Sol";
                s.BodyName = "Sol A 1";
            });

            hostCfg.Current.WebAccessMode = "local";
            hostCfg.Current.WebServerPort = port;
            hostCfg.Current.EnableWingSync = true;
            hostCfg.Current.WingSyncMode = "host";
            hostCfg.Current.WingSyncRoomId = "sqn-alpha";
            hostCfg.Current.WingSyncSecretKey = psk;
            hostWing.ConfigureFromConfig();

            using var webServer = new WebServerService(hostCfg, hostWatcher, hostBindings, hostInputSim, hostAlerts, hostSpansh, hostAi, hostGalaxy, hostGalnet, hostBgs)
            {
                PowerplayTactical = ppService,
                WingSync = hostWing
            };
            await webServer.StartAsync();
            Assert(!string.IsNullOrWhiteSpace(hostWing.Current.LocalCertFingerprint),
                "Host certificate SHA-256 fingerprint should populate after Kestrel starts.");

            string clientCfgPath = Path.Combine(tempDir, "client-config.json");
            var clientCfg = new ConfigService(clientCfgPath);
            var clientBindings = new BindingsService(clientCfg);
            using var clientInputSim = new InputSimulatorService(clientBindings, clientCfg);
            var clientHub = new GameEventHub();
            using var clientWatcher = new EliteFileWatcherService(clientCfg, clientInputSim, clientHub, autoStart: false);
            clientWatcher.ApplyCapiEnrichment(s =>
            {
                s.CommanderName = "CMDR Wingmate";
                s.ShipName = "Falcon";
                s.CurrentSystem = "Cubeo";
                s.BodyName = "Cubeo 3 a";
                s.RawFlags |= (uint)EliteStatusFlags.HasLatLong;
                s.Latitude = 12.34;
                s.Longitude = -56.78;
                s.HullHealth = 88.5;
                s.HasHullTelemetry = true;
            });

            var peerArrivedTcs = new TaskCompletionSource<WingSyncSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            hostWing.SnapshotUpdated += s =>
            {
                if (s.Members.Any(static m => m.Commander == "CMDR Wingmate" && m.LastExobio?.Species == "Stratum Tectonicas"))
                    peerArrivedTcs.TrySetResult(s);
            };

            using var clientWing = new WingSyncService(clientCfg, clientWatcher, clientHub);
            clientCfg.Current.EnableWingSync = true;
            clientCfg.Current.WingSyncMode = "client";
            clientCfg.Current.WingSyncRoomId = "sqn-alpha";
            clientCfg.Current.WingSyncSecretKey = psk;
            clientCfg.Current.WingSyncRelayUrl = $"wss://127.0.0.1:{port}/ws/wing";
            clientCfg.Current.WingSyncCertFingerprint = hostWing.Current.LocalCertFingerprint;
            clientWing.ConfigureFromConfig();

            clientHub.Publish(new GameJournalEvent("ScanOrganic", DateTimeOffset.UtcNow, ParseJson(
                """{"Species_Localised":"Stratum Tectonicas","BodyName":"Cubeo 3 a"}"""), IsHistorical: false));

            var syncedHostSnap = await peerArrivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(8));
            var remotePeer = syncedHostSnap.Members.FirstOrDefault(static m => m.Commander == "CMDR Wingmate");
            Assert(remotePeer is not null &&
                   remotePeer.StarSystem == "Cubeo" &&
                   remotePeer.HullPercent == 88.5 &&
                   remotePeer.LastExobio?.Species == "Stratum Tectonicas",
                $"Host did not receive E2EE telemetry + exobio sighting from Wing client: {remotePeer}");

            using (var tlsHandler = new HttpClientHandler { ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator })
            using (var http = new HttpClient(tlsHandler) { Timeout = TimeSpan.FromSeconds(5) })
            {
                string ppApi = await http.GetStringAsync($"https://127.0.0.1:{port}/api/powerplay/tactical");
                string bgsApi = await http.GetStringAsync($"https://127.0.0.1:{port}/api/bgs/watchlist");
                string wingApi = await http.GetStringAsync($"https://127.0.0.1:{port}/api/wing/status");
                Assert(ppApi.Contains("Aisling Duval", StringComparison.Ordinal), $"/api/powerplay/tactical mismatch: {ppApi}");
                Assert(bgsApi.Contains("recentChanges", StringComparison.Ordinal), $"/api/bgs/watchlist mismatch: {bgsApi}");
                Assert(wingApi.Contains("CMDR Wingmate", StringComparison.Ordinal), $"/api/wing/status mismatch: {wingApi}");
            }

            // 4. BGS Watchlist Post-Tick Evolution: baseline persistence, delta/state/conflict detection, AlertService, and tick auto-refresh
            int bgsPhase = 0;
            int tickPhase = 0;
            HttpClientHeaderDefaults.TestHttpHandlerFactory = () => new DelegateHttpMessageHandler((req, _) =>
            {
                string url = req.RequestUri?.ToString() ?? "";
                if (url.Contains("tick.edcd.io", StringComparison.OrdinalIgnoreCase))
                {
                    string tickIso = tickPhase == 0 ? "\"2026-12-06T12:00:00Z\"" : "\"2026-12-06T16:30:00Z\"";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(tickIso, Encoding.UTF8, "application/json")
                    });
                }
                if (url.Contains("edsm.net", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"message":"OK","type":"success","lastUpdate":"now"}""", Encoding.UTF8, "application/json")
                    });
                }
                if (url.Contains("elitebgs.app", StringComparison.OrdinalIgnoreCase))
                {
                    string bgsJson = bgsPhase == 0
                        ? """{"docs":[{"name":"Hutton Orbital Truckers","faction_presence":[{"system_name":"Alpha Centauri","influence":0.450,"state":"None","active_states":[],"pending_states":[]}]}]}"""
                        : """{"docs":[{"name":"Hutton Orbital Truckers","faction_presence":[{"system_name":"Alpha Centauri","influence":0.475,"state":"Boom","active_states":[{"state":"Boom"},{"state":"War"}],"pending_states":[]}]}]}""";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(bgsJson, Encoding.UTF8, "application/json")
                    });
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            string bgsHistoryPath = Path.Combine(tempDir, "bgs-history.json");
            var bgsCfg = new ConfigService(Path.Combine(tempDir, "bgs-config.json"));
            bgsCfg.Current.EnableEliteBgsWatchlist = true;
            bgsCfg.Current.EliteBgsWatchedFactions = "Hutton Orbital Truckers";
            bgsCfg.Current.EliteBgsInfluenceAlertThreshold = 1.5;

            var bgsBindings = new BindingsService(bgsCfg);
            using var bgsInput = new InputSimulatorService(bgsBindings, bgsCfg);
            var bgsHub = new GameEventHub();
            using var bgsWatcher = new EliteFileWatcherService(bgsCfg, bgsInput, bgsHub, autoStart: false);
            using var bgsAlerts = new AlertService(bgsCfg, bgsWatcher, bgsHub);
            using var bgsGalaxy = new GalaxyStatusService();
            await bgsGalaxy.RefreshAsync();

            using (var bgs1 = new EliteBgsWatchlistService(bgsCfg, bgsWatcher, galaxyStatus: bgsGalaxy, historyFilePath: bgsHistoryPath))
            {
                var (ok1, items1, _) = await bgs1.RefreshAsync();
                Assert(ok1 && items1.Count == 1 && items1[0].InfluencePercent == 45.0, "Initial BGS baseline fetch failed.");
                Assert(File.Exists(bgsHistoryPath), "BGS baseline history file must persist on disk.");
            }

            bgsPhase = 1;
            var changeEvents = new List<BgsWatchChangeEvent>();
            var changeAlertTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var bgs2 = new EliteBgsWatchlistService(bgsCfg, bgsWatcher, galaxyStatus: bgsGalaxy, historyFilePath: bgsHistoryPath))
            {
                bgs2.ChangeDetected += ch =>
                {
                    changeEvents.Add(ch);
                    bgsAlerts.NotifyBgsWatchlistChange(ch);
                    changeAlertTcs.TrySetResult(true);
                };

                // Simulate galaxy BGS tick advancing -> automatic tick-triggered refresh!
                tickPhase = 1;
                await bgsGalaxy.RefreshAsync();
                await changeAlertTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(50);

                var postItems = bgsWatcher.State.WatchedBgsFactions;
                Assert(postItems.Count == 1 &&
                       postItems[0].PreviousInfluencePercent == 45.0 &&
                       postItems[0].InfluenceDeltaDisplay == "+2.5%" &&
                       postItems[0].StateTransitionDisplay == "None → Boom",
                    $"Post-tick BGS delta/transition mismatch: prev={postItems.FirstOrDefault()?.PreviousInfluencePercent}, delta={postItems.FirstOrDefault()?.InfluenceDeltaDisplay}, state={postItems.FirstOrDefault()?.StateTransitionDisplay}");
                Assert(changeEvents.Count >= 1 && bgs2.RecentChanges.Count >= 1 &&
                       bgsAlerts.Alerts.Any(static a => a.AlertId == "bgs-watchlist-change"),
                    "BGS post-tick change must fire ChangeDetected and emit a bgs-watchlist-change AlertService notification.");
            }
        }
        finally
        {
            HttpClientHeaderDefaults.TestHttpHandlerFactory = prevFactory;
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
