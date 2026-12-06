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
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;
using HUDnopy.Services;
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
}
