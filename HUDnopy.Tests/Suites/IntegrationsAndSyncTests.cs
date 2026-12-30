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
        using var tempScope = new TempTestDir("optin");
        string tempDir = tempScope.Path;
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
            using var watcher = new EliteFileWatcherService(cfgSvc, inputSim, hub, autoStart: false);
            watcher.ApplyCapiEnrichment(static s =>
            {
                s.CommanderName = "TestCmdr";
                s.CurrentSystem = "Sol";
            });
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
    }

    private static async Task TestMockedExternalHttpIntegrationsAsync()
    {
        using var tempScope = new TempTestDir("mockhttp");
        string tempDir = tempScope.Path;
        int spanshPollCount = 0;
        int transientGetAttempts = 0;
        int post503Attempts = 0;
        int edsmPositionCalls = 0;
        int inaraCalls = 0;

        using var httpScope = new MockHttpScope(req =>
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
            if (url.Contains("edsm.net/api-logs-v1/get-position", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref edsmPositionCalls);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"msgnum":100,"msg":"OK","system":"Sol"}""", Encoding.UTF8, "application/json") };
            }
            if (url.Contains("inara.cz/inapi/v1", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref inaraCalls);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"header":{"eventStatus":200},"events":[{"eventStatus":200,"eventData":{"commanderName":"TestCmdr"}}]}""", Encoding.UTF8, "application/json")
                };
            }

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
            using var watcher = new EliteFileWatcherService(cfgSvc, inputSim, hub, autoStart: false);
            watcher.ApplyCapiEnrichment(static s =>
            {
                s.CommanderName = "TestCmdr";
                s.CurrentSystem = "Sol";
            });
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

            // Isolated per-integration manual sync (EDSM / Inara never cross-fire or report EDDN)
            cfgSvc.Current.EnableEddnUpload = true;
            cfgSvc.Current.EnableInaraSync = true;
            cfgSvc.Current.InaraApiKey = "";
            var (edsmSyncOk, edsmSyncMsg) = await commSync.SyncEdsmAsync();
            Assert(edsmSyncOk &&
                   edsmSyncMsg.Contains("EDSM OK (Sol)", StringComparison.Ordinal) &&
                   !edsmSyncMsg.Contains("EDDN", StringComparison.OrdinalIgnoreCase) &&
                   !edsmSyncMsg.Contains("Inara", StringComparison.OrdinalIgnoreCase),
                $"SyncEdsmAsync must verify only EDSM cleanly, got ok={edsmSyncOk}, msg='{edsmSyncMsg}'.");
            int edsmCallsAfterFirst = Volatile.Read(ref edsmPositionCalls);
            var (edsmSpamOk, edsmSpamMsg) = await commSync.SyncEdsmAsync();
            Assert(!edsmSpamOk && edsmSpamMsg.Contains("wait", StringComparison.Ordinal) &&
                   Volatile.Read(ref edsmPositionCalls) == edsmCallsAfterFirst,
                $"Second immediate SyncEdsmAsync must enforce cooldown with 0 extra HTTP calls, got ok={edsmSpamOk}, msg='{edsmSpamMsg}'.");

            var (inaraFailOk, inaraFailMsg) = await commSync.SyncInaraAsync();
            Assert(!inaraFailOk &&
                   inaraFailMsg.Contains("Inara", StringComparison.Ordinal) &&
                   !inaraFailMsg.Contains("EDDN", StringComparison.OrdinalIgnoreCase) &&
                   !inaraFailMsg.Contains("EDSM", StringComparison.OrdinalIgnoreCase),
                $"SyncInaraAsync without API key must report Inara-only error (never EDDN), got ok={inaraFailOk}, msg='{inaraFailMsg}'.");

            cfgSvc.Current.InaraApiKey = "fake-inara-key";
            var (inaraSyncOk, inaraSyncMsg) = await commSync.SyncInaraAsync();
            Assert(inaraSyncOk && Volatile.Read(ref inaraCalls) == 1,
                $"First SyncInaraAsync with valid key must flush once, got ok={inaraSyncOk}, calls={inaraCalls}, msg='{inaraSyncMsg}'.");
            var (inaraSpamOk, inaraSpamMsg) = await commSync.SyncInaraAsync();
            Assert(!inaraSpamOk && inaraSpamMsg.Contains("wait", StringComparison.Ordinal) &&
                   Volatile.Read(ref inaraCalls) == 1,
                $"Second immediate SyncInaraAsync must enforce cooldown with 0 extra HTTP calls, got ok={inaraSpamOk}, calls={inaraCalls}, msg='{inaraSpamMsg}'.");

            var (profOk1, _, _) = await commSync.FetchInaraCommanderProfileAsync("TestCmdr");
            var (profOk2, _, profMsg2) = await commSync.FetchInaraCommanderProfileAsync("TestCmdr");
            Assert(profOk1 && !profOk2 && profMsg2.Contains("wait", StringComparison.Ordinal) &&
                   Volatile.Read(ref inaraCalls) == 2,
                $"Second immediate FetchInaraCommanderProfileAsync must enforce cooldown (calls={inaraCalls}, msg='{profMsg2}').");

            var (cgOk1, _, _) = await commSync.FetchInaraCommunityGoalsAsync();
            var (cgOk2, _, cgMsg2) = await commSync.FetchInaraCommunityGoalsAsync();
            Assert(cgOk1 && !cgOk2 && cgMsg2.Contains("wait", StringComparison.Ordinal) &&
                   Volatile.Read(ref inaraCalls) == 3,
                $"Second immediate FetchInaraCommunityGoalsAsync must enforce cooldown (calls={inaraCalls}, msg='{cgMsg2}').");
            cfgSvc.Current.InaraApiKey = "";

            cfgSvc.Current.EnableEdsmSync = false;
            var (edsmDisabledOk, edsmDisabledMsg) = await commSync.SyncEdsmAsync();
            Assert(!edsmDisabledOk && edsmDisabledMsg.Contains("EDSM", StringComparison.Ordinal),
                $"SyncEdsmAsync when disabled must report EDSM disabled, got ok={edsmDisabledOk}, msg='{edsmDisabledMsg}'.");
            cfgSvc.Current.EnableEdsmSync = true;
            cfgSvc.Current.EnableEddnUpload = false;
            cfgSvc.Current.EnableInaraSync = false;

            // Ardent 404 fallback -> 200 success
            var (aOk, offers, aMsg) = await ardent.SearchCommodityAsync("Low Temperature Diamonds", "sell", "Sol");
            Assert(aOk && offers.Count == 1 && offers[0].Price == 510000,
                $"Expected Ardent 404 fallback to return 1 offer at 510,000 CR, got ok={aOk}, count={offers.Count}, msg='{aMsg}'.");

            // TransientHttpRetryHandler: GET recovers from 503 automatically; POST never duplicates
            using var retryClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(5));
            using var getResp = await retryClient.GetAsync("https://transient-get.test/ping");
            Assert(getResp.StatusCode == HttpStatusCode.OK && transientGetAttempts == 2,
                $"Expected GET to recover from transient 503 on attempt 2, got {getResp.StatusCode} ({transientGetAttempts} attempts).");
            using var emptyPostBody = new StringContent("{}");
            using var postResp = await retryClient.PostAsync("https://non-idempotent-post.test/upload", emptyPostBody);
            Assert(postResp.StatusCode == HttpStatusCode.ServiceUnavailable && post503Attempts == 1,
                $"Expected POST not to retry on 503 (1 attempt), got {post503Attempts} attempts.");
        }

        // B3: Per-host HTTP circuit breaker state machine, isolation, loopback bypass, Half-Open probe & eviction
        {
            var cbClock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
            var cbHits = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var cbModes = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            TaskCompletionSource<HttpResponseMessage>? holdProbe = null;
            TaskCompletionSource<bool>? probeEntered = null;

            using var cbScope = new MockHttpScope(async (req, ct) =>
            {
                string host = req.RequestUri!.Host;
                int hit = cbHits.AddOrUpdate(host, 1, static (_, c) => c + 1);
                string mode = cbModes.TryGetValue(host, out string? m) ? m : "ok";

                if (mode == "transient-once")
                    return new HttpResponseMessage(hit == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
                if (mode == "404")
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                if (mode == "401")
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                if (mode == "400")
                    return new HttpResponseMessage(HttpStatusCode.BadRequest);
                if (mode == "500")
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                if (mode == "408")
                    return new HttpResponseMessage(HttpStatusCode.RequestTimeout);
                if (mode == "429")
                    return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                if (mode == "429-ra-600")
                {
                    var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(600));
                    return r;
                }
                if (mode == "429-ra-120")
                {
                    var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
                    return r;
                }
                if (mode == "throw")
                    throw new HttpRequestException("Upstream socket reset");
                if (mode == "hold-probe")
                {
                    probeEntered?.TrySetResult(true);
                    using var reg = ct.Register(() => holdProbe?.TrySetCanceled(ct));
                    return await holdProbe!.Task.ConfigureAwait(false);
                }
                return new HttpResponseMessage(HttpStatusCode.OK);
            });
            HttpClientHeaderDefaults.CircuitBreakerTimeProvider = cbClock;

            using var cbClientA = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(5));
            using var cbClientB = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(5));
            using var cbBypass = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(5), enableCircuitBreaker: false);

            // 1. Transient GET recovery (503 -> 200) must NOT trip breaker
            cbModes["cb-transient.test"] = "transient-once";
            using (var r = await cbClientA.GetAsync("https://cb-transient.test/ok"))
                Assert(r.StatusCode == HttpStatusCode.OK, "B3: Transient GET should recover to 200.");
            Assert(HttpClientHeaderDefaults.DefaultCircuitBreaker.GetState("cb-transient.test") == CircuitBreakerState.Closed,
                "B3: Recovered transient GET must keep circuit Closed.");

            // 2. 4xx (400/401/404) do NOT trip breaker and reset prior consecutive failures
            cbModes["cb-4xx.test"] = "500";
            using (await cbClientA.PostAsync("https://cb-4xx.test/op", new StringContent("{}"))) { }
            using (await cbClientA.PostAsync("https://cb-4xx.test/op", new StringContent("{}"))) { }
            cbModes["cb-4xx.test"] = "404";
            using (var r404 = await cbClientA.GetAsync("https://cb-4xx.test/item"))
                Assert(r404.StatusCode == HttpStatusCode.NotFound, "B3: Expected 404.");
            cbModes["cb-4xx.test"] = "401";
            using (await cbClientA.GetAsync("https://cb-4xx.test/auth")) { }
            cbModes["cb-4xx.test"] = "400";
            using (await cbClientA.GetAsync("https://cb-4xx.test/bad")) { }
            cbModes["cb-4xx.test"] = "500";
            using (await cbClientA.PostAsync("https://cb-4xx.test/op", new StringContent("{}"))) { }
            using (await cbClientA.PostAsync("https://cb-4xx.test/op", new StringContent("{}"))) { }
            Assert(HttpClientHeaderDefaults.DefaultCircuitBreaker.GetState("cb-4xx.test") == CircuitBreakerState.Closed,
                "B3: 4xx responses must not trip circuit and must reset consecutive failure count.");

            // 3. 3 consecutive failures (500, 408, 429) trip breaker; 4th throws HttpCircuitOpenException with 0 inner hits
            cbModes["cb-a.test"] = "500";
            using (await cbClientA.PostAsync("https://cb-a.test/1", new StringContent("{}"))) { }
            cbModes["cb-a.test"] = "408";
            using (await cbClientA.PostAsync("https://cb-a.test/2", new StringContent("{}"))) { }
            cbModes["cb-a.test"] = "429";
            using (await cbClientA.PostAsync("https://cb-a.test/3", new StringContent("{}"))) { }
            Assert(HttpClientHeaderDefaults.DefaultCircuitBreaker.GetState("cb-a.test") == CircuitBreakerState.Open,
                "B3: 3 consecutive 500/408/429 failures must open circuit.");
            int hitsBeforeOpen = cbHits["cb-a.test"];

            bool threwOpen = false;
            try { await cbClientA.GetAsync("https://cb-a.test/4"); }
            catch (HttpCircuitOpenException ex)
            {
                threwOpen = ex.StatusCode == HttpStatusCode.ServiceUnavailable &&
                            ex.Message.Contains("HTTP 503", StringComparison.Ordinal) &&
                            ex.Host.Equals("cb-a.test", StringComparison.OrdinalIgnoreCase);
            }
            Assert(threwOpen && cbHits["cb-a.test"] == hitsBeforeOpen,
                "B3: Open circuit must throw HttpCircuitOpenException (HTTP 503) with 0 inner hits.");

            // 4. Shared across separate HttpClient instances for the same host
            bool threwOnClientB = false;
            try { await cbClientB.GetAsync("https://cb-a.test/from-b"); }
            catch (HttpCircuitOpenException) { threwOnClientB = true; }
            Assert(threwOnClientB && cbHits["cb-a.test"] == hitsBeforeOpen,
                "B3: Open circuit must be shared across separate HttpClient instances.");

            // 5. Per-host isolation: cb-b.test remains healthy
            using (var rOther = await cbClientA.GetAsync("https://cb-b.test/ok"))
                Assert(rOther.StatusCode == HttpStatusCode.OK, "B3: Open circuit for cb-a.test must not affect cb-b.test.");

            // 6. enableCircuitBreaker: false bypasses open circuit
            cbModes["cb-a.test"] = "ok";
            using (var rBypass = await cbBypass.GetAsync("https://cb-a.test/bypass"))
                Assert(rBypass.StatusCode == HttpStatusCode.OK, "B3: enableCircuitBreaker:false must bypass open circuit.");

            // 7. Loopback bypass (localhost and 127.0.0.1 never trip)
            cbModes["localhost"] = "500";
            cbModes["127.0.0.1"] = "500";
            for (int i = 0; i < 5; i++)
            {
                using (await cbClientA.PostAsync("http://localhost:11434/api/chat", new StringContent("{}"))) { }
                using (await cbClientA.PostAsync("http://127.0.0.1:1234/health", new StringContent("{}"))) { }
            }
            Assert(HttpClientHeaderDefaults.DefaultCircuitBreaker.GetState("localhost") == CircuitBreakerState.Closed &&
                   HttpClientHeaderDefaults.DefaultCircuitBreaker.GetState("127.0.0.1") == CircuitBreakerState.Closed,
                "B3: Loopback hosts must bypass circuit breaker completely.");

            // 8. HttpRequestException counts toward opening the circuit
            cbModes["cb-ex.test"] = "throw";
            for (int i = 0; i < 3; i++)
            {
                try { await cbClientA.PostAsync("https://cb-ex.test/err", new StringContent("{}")); }
                catch (HttpRequestException) { }
            }
            Assert(HttpClientHeaderDefaults.DefaultCircuitBreaker.GetState("cb-ex.test") == CircuitBreakerState.Open,
                "B3: 3 consecutive HttpRequestExceptions must open circuit.");

            // 9. Half-Open single-probe concurrency + successful recovery closes circuit
            cbClock.Advance(TimeSpan.FromSeconds(45));
            holdProbe = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            probeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            cbModes["cb-a.test"] = "hold-probe";
            Task<HttpResponseMessage> probeTask = cbClientA.GetAsync("https://cb-a.test/probe");
            await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert(HttpClientHeaderDefaults.DefaultCircuitBreaker.GetState("cb-a.test") == CircuitBreakerState.HalfOpen,
                "B3: First request after cooldown must enter HalfOpen probe.");

            bool secondRejected = false;
            try { await cbClientB.GetAsync("https://cb-a.test/concurrent"); }
            catch (HttpCircuitOpenException) { secondRejected = true; }
            Assert(secondRejected, "B3: Concurrent request during active HalfOpen probe must fail fast.");

            holdProbe.SetResult(new HttpResponseMessage(HttpStatusCode.OK));
            using (var probeResp = await probeTask)
                Assert(probeResp.StatusCode == HttpStatusCode.OK, "B3: HalfOpen probe should return 200.");
            Assert(HttpClientHeaderDefaults.DefaultCircuitBreaker.GetState("cb-a.test") == CircuitBreakerState.Closed,
                "B3: Successful HalfOpen probe must close circuit.");

            // 10. Caller cancellation during Half-Open probe releases ProbeInFlight immediately
            cbModes["cb-cancel.test"] = "500";
            for (int i = 0; i < 3; i++)
                using (await cbClientA.PostAsync("https://cb-cancel.test/fail", new StringContent("{}"))) { }
            cbClock.Advance(TimeSpan.FromSeconds(45));
            holdProbe = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            probeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            cbModes["cb-cancel.test"] = "hold-probe";
            using (var callerCts = new CancellationTokenSource())
            {
                Task<HttpResponseMessage> canceledProbe = cbClientA.GetAsync("https://cb-cancel.test/p1", callerCts.Token);
                await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                callerCts.Cancel();
                bool wasCanceled = false;
                try { await canceledProbe; }
                catch (OperationCanceledException) { wasCanceled = true; }
                Assert(wasCanceled, "B3: Caller cancellation should throw OperationCanceledException.");
            }
            Assert(HttpClientHeaderDefaults.DefaultCircuitBreaker.GetState("cb-cancel.test") == CircuitBreakerState.HalfOpen,
                "B3: Caller-canceled probe must remain HalfOpen (not reopen).");
            cbModes["cb-cancel.test"] = "ok";
            using (var retryProbe = await cbClientA.GetAsync("https://cb-cancel.test/p2"))
                Assert(retryProbe.StatusCode == HttpStatusCode.OK, "B3: Next probe after cancellation must succeed immediately.");
            Assert(HttpClientHeaderDefaults.DefaultCircuitBreaker.GetState("cb-cancel.test") == CircuitBreakerState.Closed,
                "B3: Recovery probe after cancellation must close circuit.");

            // 11. Exponential backoff (45s -> 90s -> 180s cap) + Retry-After honoring (clamped to MaxCooldown)
            cbModes["cb-backoff.test"] = "500";
            for (int i = 0; i < 3; i++)
                using (await cbClientA.PostAsync("https://cb-backoff.test/f", new StringContent("{}"))) { }
            Assert(HttpClientHeaderDefaults.DefaultCircuitBreaker.TryGetOpenRemaining("cb-backoff.test") == TimeSpan.FromSeconds(45),
                "B3: First open cooldown must be 45s.");

            cbClock.Advance(TimeSpan.FromSeconds(45));
            using (await cbClientA.PostAsync("https://cb-backoff.test/f2", new StringContent("{}"))) { }
            Assert(HttpClientHeaderDefaults.DefaultCircuitBreaker.TryGetOpenRemaining("cb-backoff.test") == TimeSpan.FromSeconds(90),
                "B3: Second open cooldown after failed probe must double to 90s.");

            cbClock.Advance(TimeSpan.FromSeconds(90));
            using (await cbClientA.PostAsync("https://cb-backoff.test/f3", new StringContent("{}"))) { }
            Assert(HttpClientHeaderDefaults.DefaultCircuitBreaker.TryGetOpenRemaining("cb-backoff.test") == TimeSpan.FromSeconds(180),
                "B3: Third open cooldown must reach 180s cap.");

            cbClock.Advance(TimeSpan.FromSeconds(180));
            using (await cbClientA.PostAsync("https://cb-backoff.test/f4", new StringContent("{}"))) { }
            Assert(HttpClientHeaderDefaults.DefaultCircuitBreaker.TryGetOpenRemaining("cb-backoff.test") == TimeSpan.FromSeconds(180),
                "B3: Fourth open cooldown must stay capped at 180s.");

            cbModes["cb-ra.test"] = "429-ra-120";
            for (int i = 0; i < 3; i++)
                using (await cbClientA.PostAsync("https://cb-ra.test/r", new StringContent("{}"))) { }
            Assert(HttpClientHeaderDefaults.DefaultCircuitBreaker.TryGetOpenRemaining("cb-ra.test") == TimeSpan.FromSeconds(120),
                "B3: Retry-After 120s must override shorter 45s base cooldown.");

            cbModes["cb-ra-cap.test"] = "429-ra-600";
            for (int i = 0; i < 3; i++)
                using (await cbClientA.PostAsync("https://cb-ra-cap.test/r", new StringContent("{}"))) { }
            Assert(HttpClientHeaderDefaults.DefaultCircuitBreaker.TryGetOpenRemaining("cb-ra-cap.test") == TimeSpan.FromSeconds(180),
                "B3: Retry-After 600s must be clamped to MaxCooldown (180s).");

            // 12. Bounded host table eviction (> MaxTrackedHosts)
            for (int i = 0; i < HostCircuitBreakerRegistry.MaxTrackedHosts + 20; i++)
            {
                string h = $"evict-{i}.test";
                cbModes[h] = "500";
                using (await cbClientA.PostAsync($"https://{h}/x", new StringContent("{}"))) { }
                cbClock.Advance(TimeSpan.FromMilliseconds(1));
            }
            Assert(HttpClientHeaderDefaults.DefaultCircuitBreaker.TrackedHostCount <= HostCircuitBreakerRegistry.MaxTrackedHosts,
                $"B3: TrackedHostCount must stay bounded <= {HostCircuitBreakerRegistry.MaxTrackedHosts} (got {HttpClientHeaderDefaults.DefaultCircuitBreaker.TrackedHostCount}).");

            // 13. Self-audit guards: IPv4-mapped IPv6 loopback bypass + stale non-probe responses don't escalate backoff or close an open circuit
            Assert(!HostCircuitBreakerRegistry.TryGetTrackedHost(new Uri("http://[::ffff:127.0.0.1]:11434/health"), out _),
                "B3: IPv4-mapped IPv6 loopback must bypass circuit breaker.");
            var staleReg = new HostCircuitBreakerRegistry(failureThreshold: 2, baseCooldown: TimeSpan.FromSeconds(45), timeProviderAccessor: () => cbClock);
            staleReg.RecordFailure("stale.test", isProbe: false, retryAfter: null);
            staleReg.RecordFailure("stale.test", isProbe: false, retryAfter: null);
            Assert(staleReg.TryGetOpenRemaining("stale.test") == TimeSpan.FromSeconds(45), "B3: Expected initial 45s cooldown.");
            staleReg.RecordFailure("stale.test", isProbe: false, retryAfter: null);
            Assert(staleReg.TryGetOpenRemaining("stale.test") == TimeSpan.FromSeconds(45),
                "B3: Stale non-probe failure while Open must NOT escalate backoff to 90s.");
            staleReg.RecordSuccess("stale.test", isProbe: false);
            Assert(staleReg.GetState("stale.test") == CircuitBreakerState.Open,
                "B3: Stale non-probe success while Open must NOT prematurely close the circuit.");

            // 14. Request timeout trips circuit breaker & hung Half-Open probe re-opens with doubled 90s cooldown
            cbModes["cb-timeout.test"] = "hold-probe";
            using (var timeoutClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromMilliseconds(50)))
            {
                for (int i = 0; i < 3; i++)
                {
                    holdProbe = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                    probeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    bool timedOut = false;
                    try { await timeoutClient.PostAsync("https://cb-timeout.test/hang", new StringContent("{}")); }
                    catch (TaskCanceledException ex) when (ex.InnerException is TimeoutException) { timedOut = true; }
                    Assert(timedOut, $"B3: Request #{i + 1} to hung host must throw TaskCanceledException(TimeoutException).");
                }
                Assert(HttpClientHeaderDefaults.DefaultCircuitBreaker.GetState("cb-timeout.test") == CircuitBreakerState.Open &&
                       HttpClientHeaderDefaults.DefaultCircuitBreaker.TryGetOpenRemaining("cb-timeout.test") == TimeSpan.FromSeconds(45),
                    "B3: 3 consecutive request timeouts must open circuit for 45s.");

                cbClock.Advance(TimeSpan.FromSeconds(45));
                holdProbe = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                probeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                bool probeTimedOut = false;
                try { await timeoutClient.PostAsync("https://cb-timeout.test/hang-probe", new StringContent("{}")); }
                catch (TaskCanceledException ex) when (ex.InnerException is TimeoutException) { probeTimedOut = true; }
                Assert(probeTimedOut &&
                       HttpClientHeaderDefaults.DefaultCircuitBreaker.GetState("cb-timeout.test") == CircuitBreakerState.Open &&
                       HttpClientHeaderDefaults.DefaultCircuitBreaker.TryGetOpenRemaining("cb-timeout.test") == TimeSpan.FromSeconds(90),
                    "B3: Timed-out Half-Open probe must re-open circuit with doubled 90s cooldown.");
            }

            // 15. Half-Open GET probe executes exactly 1 upstream attempt (no TransientHttpRetryHandler amplification)
            cbModes["cb-probe-once.test"] = "500";
            for (int i = 0; i < 3; i++)
                using (await cbClientA.PostAsync("https://cb-probe-once.test/trip", new StringContent("{}"))) { }
            cbClock.Advance(TimeSpan.FromSeconds(45));
            int hitsBeforeProbe = cbHits["cb-probe-once.test"];
            using (var probeGet = await cbClientA.GetAsync("https://cb-probe-once.test/single-probe"))
                Assert(probeGet.StatusCode == HttpStatusCode.InternalServerError, "B3: Expected 500 from failed Half-Open GET probe.");
            Assert(cbHits["cb-probe-once.test"] == hitsBeforeProbe + 1 &&
                   HttpClientHeaderDefaults.DefaultCircuitBreaker.GetState("cb-probe-once.test") == CircuitBreakerState.Open,
                $"B3: Half-Open GET probe must send exactly 1 upstream attempt without retrying (expected {hitsBeforeProbe + 1}, got {cbHits["cb-probe-once.test"]}).");
        }

        // Block 6: CommunitySync clients must sanitize exception messages before returning/reporting them
        using (var secretErrScope = new MockHttpScope(_ => throw new HttpRequestException("Connection failed api_key=SUPERSECRET999")))
        {
            var cfgSec = CreateIsolatedConfig(tempDir, "cfg-b6-sec.json");
            cfgSec.Current.EnableEdsmSync = true;
            var bindingsSec = new BindingsService(cfgSec);
            using var inputSimSec = new InputSimulatorService(bindingsSec, cfgSec);
            var hubSec = new GameEventHub();
            using var watcherSec = new EliteFileWatcherService(cfgSec, inputSimSec, hubSec, autoStart: false);
            using var commSec = new CommunitySyncService(cfgSec, watcherSec, hubSec);
            string errSummary = await commSec.QueryEdsmSystemSummaryAsync("Sol");
            Assert(!errSummary.Contains("SUPERSECRET999", StringComparison.Ordinal) &&
                   errSummary.Contains("[REMOVED]", StringComparison.Ordinal),
                $"Block 6: EDSM error summary must redact secrets from exception messages (got '{errSummary}').");
        }
    }

    private static async Task TestEddnSanitizationAndDeduplicationAsync()
    {
        var capturedPayloads = new ConcurrentQueue<string>();
        using var eddnSignal = new SemaphoreSlim(0);

        using var httpScope = new MockHttpScope(req =>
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

        using var tempScope = new TempTestDir("eddn");
        string tempDir = tempScope.Path;

        {
            var cfgSvc = CreateIsolatedConfig(tempDir);
            cfgSvc.Current.EnableEddnUpload = true;
            cfgSvc.Current.EnableEdsmSync = false;
            cfgSvc.Current.EnableInaraSync = false;

            var bindings = new BindingsService(cfgSvc);
            using var inputSim = new InputSimulatorService(bindings, cfgSvc);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfgSvc, inputSim, hub, autoStart: false);
            watcher.ApplyCapiEnrichment(static s =>
            {
                s.CommanderName = "TestCmdr";
                s.CurrentSystem = "Sol";
            });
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

            // Write a distinct market price right after: if deduplication failed, the duplicate would arrive ahead of this payload
            string updatedMarketJson = marketJson.Replace("280000", "281000", StringComparison.Ordinal);
            File.WriteAllText(marketPath, updatedMarketJson);
            File.SetLastWriteTimeUtc(marketPath, DateTime.UtcNow.AddSeconds(6));
            watcher.RefreshStateForTest();
            Assert(await eddnSignal.WaitAsync(TimeSpan.FromSeconds(3)), "Expected updated EDDN Market snapshot POST after distinct price change.");
            Assert(capturedPayloads.TryDequeue(out string? nextMarketPayload) &&
                   nextMarketPayload.Contains("281000", StringComparison.Ordinal) &&
                   capturedPayloads.IsEmpty,
                "EDDN SHA-256 deduplication failed: duplicate identical Market snapshot was sent ahead of changed snapshot.");
        }
    }

    private static void TestExternalDataUnificationAndToggleResilience()
    {
        using var tempScope = new TempTestDir("unify");
        string tempDir = tempScope.Path;
        {
            var cfg = CreateIsolatedConfig(tempDir);
            var bindings = new BindingsService(cfg);
            using var inputSim = new InputSimulatorService(bindings, cfg);
            var hub = new GameEventHub();

            // Write synthetic Journal with 1 local Earth-like body scan in system 123456
            string journalPath = tempScope.Combine("Journal.2026-11-22T230000.01.log");
            File.WriteAllLines(journalPath, new[]
            {
                """{"timestamp":"2026-11-22T23:00:01Z","event":"Location","StarSystem":"TestUnifySys","SystemAddress":123456}""",
                """{"timestamp":"2026-11-22T23:00:05Z","event":"Scan","StarSystem":"TestUnifySys","SystemAddress":123456,"BodyName":"TestUnifySys 1","BodyID":1,"PlanetClass":"Earth-like body","WasDiscovered":false,"WasMapped":false,"DistanceFromArrivalLS":420.0}"""
            });

            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub, autoStart: false);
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
                new RouteSystemEdsmSummary("Sol", true, "Federation", "Democracy", "Service", "Medium", 1000, "Mother Gaia", 35, 10, "Galileo", "Earth (Earth-like world)"),
                language: "es-ES");
            Assert(routeRemoteSources.SequenceEqual(new[] { "Spansh", "EDSM" }), "Route remote merge must track Spansh + EDSM provenance");
            Assert(routeRemoteFields.Any(f => f.Label == "Economía" && f.Value == "High Tech"), "Spansh economy must take priority over EDSM");
            Assert(routeRemoteFields.Any(f => f.Label == "Descubrimiento EDSM" && f.Value.Contains("Conocido")), "EDSM discovery status must be included");
            Assert(routeRemoteFields.Any(f => f.Label == "Cuerpos destacados" && f.Value.Contains("Earth")), "EDSM notable bodies must complement Spansh");
            var (routeRemoteFieldsEn, _) = UnifiedDataMerger.MergeRouteSystemRemoteFields(
                new RouteSystemSpanshSummary("Sol", 40, 12, "Abraham Lincoln", "Federation", "Democracy", "High Tech", "High", 22780000000, ""),
                new RouteSystemEdsmSummary("Sol", true, "Federation", "Democracy", "Service", "Medium", 1000, "Mother Gaia", 35, 10, "Galileo", "Earth"),
                language: "en-GB");
            Assert(routeRemoteFieldsEn.Any(f => f.Label == "Economy" && f.Value == "High Tech") &&
                   routeRemoteFieldsEn.Any(f => f.Label == "EDSM Discovery") &&
                   routeRemoteFieldsEn.Any(f => f.Label == "Notable bodies"),
                "Route remote merge must localize field labels to en-GB.");

            // 6. CarrierJournal.Apply must ignore SquadronCarrier and preserve cAPI CarrierState on CarrierLocation ID match/backfill
            var carrierTestState = new ShipState
            {
                Carrier = new CarrierState { Id = 0, Name = "HMS Vanguard", Callsign = "X1Y-2Z3", Fuel = 820, Balance = 1200000000, Capacity = 25000 }
            };
            CarrierJournal.Reset();
            try
            {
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
                CarrierJournal.Reset();
            }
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

        using var tempScope = new TempTestDir("galpedia");
        string tmpCache = tempScope.Combine("galpedia_cache.json");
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

        using var tempScope = new TempTestDir("blocke");
        string tempDir = tempScope.Path;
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

            // 4. EdastroCanonnService: skip missing/non-finite DSSA coords + NaN SortByDistance resilience + edsmPOI.csv parsing
            string dssaJson = """[{"callsign":"NO-COORDS","name":"Missing","system":"S1"},{"callsign":"NAN-01","name":"Bad","system":"S2","x":"NaN","y":1,"z":2},{"callsign":"OK-01","name":"Good","system":"Sol","x":3,"y":4,"z":0}]""";
            var parsedDssa = EdastroCanonnService.ParseDssaJson(dssaJson);
            Assert(parsedDssa.Count == 1 && parsedDssa[0].Callsign == "OK-01",
                $"ParseDssaJson must skip carriers lacking finite 3D coords, got {parsedDssa.Count}.");
            var sortedNaN = EdastroCanonnService.SortByDistance(
                new[] { new DssaCarrierItem("BAD", "B", "S", "R", "Op", 0, double.NaN, 0, 0), parsedDssa[0] }, 0, 0, 0, 10);
            Assert(sortedNaN.Count == 1 && sortedNaN[0].Callsign == "OK-01" && sortedNaN[0].DistanceLy == 5.0,
                "SortByDistance must filter non-finite carrier coordinates cleanly.");

            string samplePoiCsv = string.Join("\n",
                "POI Type,ID,Name,X,Y,Z,Reference System,Notes",
                "nebula,POI1,\"Orion Nebula\",0,0,1000,PMD2009 48,\"Regular POI\"",
                "DSSAcarrier,DSSA1,\"DSSA Sleeper Service [TFF-34Z] #01.01.001 (Galactic Centre)\",3,4,0,Oorb Broae DF-A e6,\"Repair, UC\"",
                "DSSAundeploy,DSSA7,\"NECFC Muninn [H2X-6XV] #04.02.001 (Odin's Hold)\",-10,0,0,Scaulou SZ-M d8-911,\"Refuel, Repair\"",
                "DSSAtmp,DSSA9,\"Temp Carrier [TMP-01A] (Perseus Arm)\",100,0,0,Pha Flaae ZA-L d9-10,\"Temporary\"",
                "DSSAunknown,DSSA99,\"Unknown [UNK-00A] (The Void)\",0,0,0,Unknown Sys,\"Skip\"",
                "DSSAcarrier,DSSA100,\"Bad Coords [BAD-01A] (The Abyss)\",NaN,0,0,Cho Thua NL-C b40-0,\"Skip\"");
            var csvParsed = EdastroCanonnService.ParseDssaPoiCsv(samplePoiCsv);
            Assert(csvParsed.Count == 3 &&
                   csvParsed[0].Callsign == "TFF-34Z" &&
                   csvParsed[0].Name == "DSSA Sleeper Service" &&
                   csvParsed[0].Region == "Galactic Centre" &&
                   csvParsed[0].Status == "Operational" &&
                   csvParsed[0].SystemName == "Oorb Broae DF-A e6" &&
                   csvParsed[1].Status == "Undeployed" &&
                   csvParsed[2].Status == "Temporary",
                $"ParseDssaPoiCsv parsed unexpected carriers: count={csvParsed.Count}.");

            var dssaCfg = CreateIsolatedConfig(tempDir, "cfg_dssa_csv.json");
            dssaCfg.Current.EnableEdastroDssa = true;
            var dssaBindings = new BindingsService(dssaCfg);
            using var dssaInput = new InputSimulatorService(dssaBindings, dssaCfg);
            var dssaHub = new GameEventHub();
            using var dssaWatcher = new EliteFileWatcherService(dssaCfg, dssaInput, dssaHub, autoStart: false);
            string? requestedUri = null;
            using (var dssaHttp = new MockHttpScope(req =>
            {
                requestedUri = req.RequestUri?.AbsoluteUri;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(samplePoiCsv, Encoding.UTF8, "text/csv")
                };
            }))
            using (var dssaSvc = new EdastroCanonnService(dssaCfg, dssaWatcher, dssaHub))
            {
                var (dssaOk, carriers, dssaMsg) = await dssaSvc.GetNearestDssaCarriersAsync([0, 0, 0], limit: 5);
                Assert(dssaOk &&
                       string.Equals(requestedUri, "https://edastro.com/mapcharts/files/edsmPOI.csv", StringComparison.Ordinal) &&
                       carriers.Count == 3 &&
                       carriers[0].Callsign == "TFF-34Z" &&
                       carriers[0].DistanceLy == 5.0 &&
                       dssaMsg.StartsWith("DSSA:", StringComparison.Ordinal),
                    $"Expected edsmPOI.csv DSSA lookup success, got ok={dssaOk}, uri={requestedUri}, msg={dssaMsg}.");
            }

            // 5. ArdentMarketService: path traversal guard + malformed JSON does not overwrite offers + non-finite distance guard
            Assert(!ArdentMarketService.TryParseOffers("Platinum", "sell", "NOT JSON", out _),
                "Malformed Ardent response must return false from TryParseOffers.");
            var ardentGood = ArdentMarketService.ParseOffers("Platinum", "sell", """[{"systemName":"Lave","stationName":"Lave Station","distance":"NaN","sellPrice":250000,"demand":100}]""");
            Assert(ardentGood.Count == 1 && double.IsFinite(ardentGood[0].DistanceLy) && ardentGood[0].DistanceLy == 0,
                "ArdentMarketService must normalize non-finite distance to 0.");

            var cfg = CreateIsolatedConfig(tempDir, "cfg_blocke.json");
            var bindings = new BindingsService(cfg);
            using var inputSim = new InputSimulatorService(bindings, cfg);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub, autoStart: false);

            {
                int bgsMode = 0;
                int bgsHits = 0;
                int bgsConflictEvents = 0;
                int ardentHits = 0;
                using var httpScope = new MockHttpScope(req =>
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
                using (var bgs = new EliteBgsWatchlistService(cfg, watcher, historyFilePath: Path.Combine(tempDir, "bgs-retry.json")))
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
    }

    private static async Task TestBlock4IntegrationsHardeningAsync()
    {
        using var tempScope = new TempTestDir("b4");
        string tempDir = tempScope.Path;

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
            var cfg = CreateIsolatedConfig(tempDir, "cfg_b4.json");
            var bindings = new BindingsService(cfg);
            using var inputSim = new InputSimulatorService(bindings, cfg);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub, autoStart: false);

            int edsmHttpHits = 0;
            int edsmCommentMsgNum = 203;
            int ardentHttpHits = 0;
            string inaraPostedBody = "";
            using var httpScope = new MockHttpScope(req =>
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
                var edsm = new EdsmSyncClient(edsmHttp, cfg, watcher, () => false, () => CancellationToken.None, _ => { });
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
                var inara = new InaraSyncClient(inaraHttp, cfg, watcher, () => false, () => CancellationToken.None);
                var (profOk, thirdPartyProf, _) = await inara.FetchCommanderProfileAsync("OtherCmdr");
                Assert(profOk && thirdPartyProf?.CommanderName == "OtherCmdr" && watcher.State.InaraProfile?.CommanderName == "AlonsoLP",
                    "FetchCommanderProfileAsync for a third-party commander must NOT overwrite active commander's InaraProfile.");

                using var engDoc = JsonDocument.Parse("""{"event":"EngineerProgress","Engineer":"Felicity Farseer","Rank":5,"Progress":"Unlocked"}""");
                using var cjDoc = JsonDocument.Parse("""{"event":"CarrierJump","StarSystem":"Colonia","StarPos":[-9530.5,-910.28125,19808.125]}""");
                inara.EnqueueEvents(new GameJournalEvent("EngineerProgress", DateTimeOffset.UtcNow, engDoc.RootElement.Clone()), watcher.State);
                inara.EnqueueEvents(new GameJournalEvent("CarrierJump", DateTimeOffset.UtcNow, cjDoc.RootElement.Clone()), watcher.State);
                string? flushStatus = await inara.FlushQueueAsync(cfg.Current, watcher.State, CancellationToken.None);
                Assert(!string.IsNullOrWhiteSpace(flushStatus) &&
                       inaraPostedBody.Contains("setCommanderRankEngineer", StringComparison.Ordinal) &&
                       inaraPostedBody.Contains("addCommanderTravelCarrierJump", StringComparison.Ordinal),
                    $"Inara flush must serialize flat live EngineerProgress and CarrierJump events, got body '{inaraPostedBody}'.");

                inaraPostedBody = "";
                using var locDoc = JsonDocument.Parse("""{"event":"Location","StarSystem":"Sol","StarPos":[0.0,0.0,0.0],"StationName":"Abraham Lincoln","MarketID":128666762}""");
                inara.EnqueueEvents(new GameJournalEvent("Location", DateTimeOffset.UtcNow, locDoc.RootElement.Clone()), watcher.State);
                string? locFlushStatus = await inara.FlushQueueAsync(cfg.Current, watcher.State, CancellationToken.None, allowDuringDispose: true);
                Assert(!string.IsNullOrWhiteSpace(locFlushStatus) &&
                       inaraPostedBody.Contains("\"eventName\":\"setCommanderTravelLocation\"", StringComparison.Ordinal) &&
                       inaraPostedBody.Contains("\"stationName\":\"Abraham Lincoln\"", StringComparison.Ordinal) &&
                       inaraPostedBody.Contains("\"marketID\":128666762", StringComparison.Ordinal) &&
                       !inaraPostedBody.Contains("addCommanderTravelLocation", StringComparison.Ordinal),
                    $"Inara Location event must serialize 'setCommanderTravelLocation' (not invalid 'addCommanderTravelLocation'), got body '{inaraPostedBody}'.");

                inaraPostedBody = "";
                var inaraSeed = new InaraSyncClient(inaraHttp, cfg, watcher, () => false, () => CancellationToken.None);
                inaraSeed.EnsureManualSyncSeed(watcher.State);
                string? seedFlushStatus = await inaraSeed.FlushQueueAsync(cfg.Current, watcher.State, CancellationToken.None);
                Assert(!string.IsNullOrWhiteSpace(seedFlushStatus) &&
                       inaraPostedBody.Contains("\"eventName\":\"setCommanderTravelLocation\"", StringComparison.Ordinal) &&
                       !inaraPostedBody.Contains("addCommanderTravelLocation", StringComparison.Ordinal),
                    $"Inara EnsureManualSyncSeed must serialize 'setCommanderTravelLocation', got body '{inaraPostedBody}'.");
            }

            // 4. SpanshSystemDataService: has_neutron + CSV arrival/fuel/quoted fields
            using (var neutronDoc = JsonDocument.Parse("""{"result":[{"system":"Jackson's Lighthouse","jumps":1,"distance":45.2,"has_neutron":true}]}"""))
            {
                var wp = SpanshSystemDataService.ParseSpanshRouteResult(neutronDoc.RootElement);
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
            try { await lookupTask; }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            Assert(!gal.IsLoading, "GalpediaService.IsLoading must be false after mid-flight Dispose().");

            // 9. EliteBgsWatchlistService: conflict dedup key + token-based state shift detection ("War" after "CivilWar")
            var bgsItemA = new EliteBgsFactionWatchItem { FactionName = "Dark Wheel", SystemName = "Shinrarta", State = "War", ActiveStates = "Boom, War" };
            var bgsItemB = new EliteBgsFactionWatchItem { FactionName = "Dark Wheel", SystemName = "Shinrarta", State = "War", ActiveStates = "Expansion, War" };
            Assert(EliteBgsWatchlistService.BuildConflictKey(bgsItemA) == EliteBgsWatchlistService.BuildConflictKey(bgsItemB),
                "EliteBgsWatchlistService.BuildConflictKey must ignore non-conflict state churn while conflict persists.");
            Assert(EliteBgsWatchlistService.HasNewNotableState("CivilWar", "", "CivilWar, War", ""),
                "EliteBgsWatchlistService.HasNewNotableState must detect 'War' after 'CivilWar' using token parsing.");

            // 10. MobilePush SSRF + Telegram token sanitization; Discord filename ext preserve + IsReplay 0-HTTP guard
            Assert(!MobilePushNotificationService.TryValidateNtfyUrl("https://127.0.0.1/topic", out _, out _) &&
                   !MobilePushNotificationService.TryValidateNtfyUrl("https://10.0.0.1/topic", out _, out _) &&
                   !MobilePushNotificationService.TryValidateNtfyUrl("https://foo.local/topic", out _, out _) &&
                   !MobilePushNotificationService.TryValidateNtfyUrl("https://ntfy.sh/%20", out _, out _) &&
                   MobilePushNotificationService.TryValidateNtfyUrl("https://ntfy.sh/hudnopy_test", out _, out _),
                "TryValidateNtfyUrl must reject loopback/RFC1918/local/whitespace topics and accept valid public ntfy URLs.");

            string sanitizedTg = AppDiagnosticsLogger.SanitizeText("POST https://api.telegram.org/bot123456:ABC-def_7890123456789012/sendMessage");
            Assert(!sanitizedTg.Contains("ABC-def_7890123456789012", StringComparison.Ordinal),
                $"SanitizeText must redact Telegram bot tokens containing '-'/'_': {sanitizedTg}");

            string longPng = new string('a', 90) + ".png";
            string safeLongPng = DiscordIntegrationService.SanitizeAttachmentFileName(longPng);
            Assert(safeLongPng.Length <= 64 && safeLongPng.EndsWith(".png", StringComparison.Ordinal),
                $"SanitizeAttachmentFileName must preserve '.png' suffix within 64 chars: {safeLongPng}");

            // 11. IsReplay: true must execute 0 HTTP requests across Discord, MobilePush, EdastroCanonn & RavenColonial
            int replayHttpHits = 0;
            using (var replayScope = new MockHttpScope(_ =>
            {
                Interlocked.Increment(ref replayHttpHits);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }))
            {
                var rCfg = CreateIsolatedConfig(tempDir, "cfg_replay_b4.json");
                rCfg.Current.EnableDiscord = true;
                rCfg.Current.DiscordWebhookUrl = "https://discord.com/api/webhooks/123456789012345678/AbCdEfGhIjKlMnOpQrStUvWxYz012345";
                rCfg.Current.DiscordWebhookOnCarrierJump = true;
                rCfg.Current.EnableMobilePush = true;
                rCfg.Current.PushNtfyUrl = "https://ntfy.sh/hudnopy_replay_test";
                rCfg.Current.PushOnCarrierJump = true;
                rCfg.Current.EnableEdastroDssa = true;
                rCfg.Current.EnableCanonnUpload = true;
                rCfg.Current.EnableRavenColonial = true;
                rCfg.Current.RavenColonialBuildId = "test-build-1";
                rCfg.Current.RavenColonialAutoContribute = true;

                var rBind = new BindingsService(rCfg);
                using var rInput = new InputSimulatorService(rBind, rCfg);
                var rHub = new GameEventHub();
                using var rWatcher = new EliteFileWatcherService(rCfg, rInput, rHub, autoStart: false);
                using var rBgs = new EliteBgsWatchlistService(rCfg, rWatcher);
                using var rDiscord = new DiscordIntegrationService(rCfg, rWatcher, rHub, rBgs);
                using var rPush = new MobilePushNotificationService(rCfg, rWatcher, rHub, rBgs, null, rDiscord);
                using var rCanonn = new EdastroCanonnService(rCfg, rWatcher, rHub);
                using var rRaven = new RavenColonialService(rCfg, rWatcher, rHub);

                using var dDoc = JsonDocument.Parse("""{"event":"CarrierJump","StarSystem":"Sol","StationName":"Abraham Lincoln"}""");
                using var fssSigDoc = JsonDocument.Parse("""{"event":"FSSBodySignals","BodyName":"Sol 3","StarSystem":"Sol","Signals":[{"Type":"$SAA_SignalType_Biological;","Count":1}]}""");
                using var rcDoc = JsonDocument.Parse("""{"event":"ColonisationContribution","MarketID":123,"Contributions":[{"Name":"Steel","Amount":5}]}""");

                rHub.Publish(new GameJournalEvent("CarrierJump", DateTimeOffset.UtcNow, dDoc.RootElement.Clone(), IsHistorical: false, IsReplay: true));
                rHub.Publish(new GameJournalEvent("FSSBodySignals", DateTimeOffset.UtcNow, fssSigDoc.RootElement.Clone(), IsHistorical: false, IsReplay: true));
                rHub.Publish(new GameJournalEvent("ColonisationContribution", DateTimeOffset.UtcNow, rcDoc.RootElement.Clone(), IsHistorical: false, IsReplay: true));
                await Task.Delay(50);
                Assert(Volatile.Read(ref replayHttpHits) == 0,
                    $"Replay journal events must produce 0 outbound HTTP calls (got {replayHttpHits}).");
            }

            // 12. RavenColonialService: CMDR prefix strip & failed project GET must not freeze /last stamp
            {
                int projectGetCalls = 0;
                bool failProjectGet = true;
                var contribUrlTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var ravenScope = new MockHttpScope(req =>
                {
                    string u = req.RequestUri!.AbsoluteUri;
                    if (u.Contains("/last", StringComparison.Ordinal))
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("\"stamp-1\"", Encoding.UTF8, "application/json") };
                    if (u.Contains("/contribute/", StringComparison.Ordinal))
                    {
                        contribUrlTcs.TrySetResult(u);
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
                    }
                    if (u.Contains("/api/project/", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref projectGetCalls);
                        if (Volatile.Read(ref failProjectGet))
                            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("""{"buildName":"Alpha Port","resources":[{"name":"steel","requiredAmount":10,"providedAmount":2}]}""", Encoding.UTF8, "application/json")
                        };
                    }
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                });

                var rcCfg = CreateIsolatedConfig(tempDir, "cfg_raven_b4.json");
                rcCfg.Current.EnableRavenColonial = true;
                rcCfg.Current.RavenColonialBuildId = "test-build-2";
                rcCfg.Current.RavenColonialAutoContribute = true;
                var rcBind = new BindingsService(rcCfg);
                using var rcInput = new InputSimulatorService(rcBind, rcCfg);
                var rcHub = new GameEventHub();
                using var rcWatcher = new EliteFileWatcherService(rcCfg, rcInput, rcHub, autoStart: false);
                rcWatcher.ApplyCapiEnrichment(s => s.CommanderName = "CMDR ExplorerTwo");
                using var rcSvc = new RavenColonialService(rcCfg, rcWatcher, rcHub);

                var sync1 = await rcSvc.SyncProjectAsync(force: false);
                Volatile.Write(ref failProjectGet, false);
                var sync2 = await rcSvc.SyncProjectAsync(force: false);
                Assert(!sync1.Success && sync2.Success && Volatile.Read(ref projectGetCalls) == 2,
                    $"Failed Raven project GET must not freeze /last stamp (calls={projectGetCalls}, sync2={sync2.Success}).");

                using var contribDoc2 = JsonDocument.Parse("""{"event":"ColonisationContribution","Contributions":[{"Name":"Steel","Amount":4}]}""");
                rcHub.Publish(new GameJournalEvent("ColonisationContribution", DateTimeOffset.UtcNow, contribDoc2.RootElement.Clone(), IsHistorical: false));
                string lastContribUrl = await contribUrlTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert(lastContribUrl.EndsWith("/contribute/explorertwo", StringComparison.OrdinalIgnoreCase),
                    $"Raven contribution must strip 'CMDR ' prefix cleanly, got '{lastContribUrl}'.");
            }

            // 13. SpanshFactionsDumpService (ClearIndex & decompressed cap), SpanshSystemDataService.ClearCache(), ArdentMarketService updateShipState/copy
            {
                string dumpDir = Path.Combine(tempDir, "spansh_dump_b4");
                Directory.CreateDirectory(dumpDir);
                string dumpIndex = Path.Combine(dumpDir, "factions-index.json.gz");
                await using (var fs = new FileStream(dumpIndex, FileMode.Create, FileAccess.Write))
                await using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
                {
                    byte[] sample = Encoding.UTF8.GetBytes("""[{"name":"Pilot Federation","allegiance":"Independent","government":"Democracy","presences":[]}]""");
                    await gz.WriteAsync(sample);
                }

                var dCfg = CreateIsolatedConfig(tempDir, "cfg_dump_b4.json");
                dCfg.Current.EnableSpanshFactionsDump = true;
                using var dumpSvc = new SpanshFactionsDumpService(dCfg, TimeProvider.System, dumpDir);
                Assert(dumpSvc.SearchFactions("Pilot", 5).Count == 1, "SpanshFactionsDumpService should index small cached gzip file.");
                dumpSvc.ClearIndex();
                Assert(dumpSvc.SearchFactions("Pilot", 5).Count == 0 && !File.Exists(dumpIndex),
                    "ClearIndex must purge in-memory index and remove cached index file.");

                // Overwrite local index with >64 KiB gzipped whitespace payload under test cap override to verify decompressed size cap fast
                dumpSvc.MaxLocalIndexDecompressedBytesOverride = 64 * 1024;
                await using (var fs = new FileStream(dumpIndex, FileMode.Create, FileAccess.Write))
                await using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
                {
                    byte[] spaces = new byte[1024];
                    Array.Fill(spaces, (byte)' ');
                    spaces[0] = (byte)'[';
                    await gz.WriteAsync(spaces);
                    spaces[0] = (byte)' ';
                    for (int m = 0; m < 80; m++)
                        await gz.WriteAsync(spaces);
                }
                Assert(dumpSvc.SearchFactions("Pilot", 5).Count == 0,
                    "SpanshFactionsDumpService must reject local index files exceeding the decompressed size cap.");
            }

            {
                int spanshDumpHits = 0;
                int ardentGoldHits = 0;
                using var spScope = new MockHttpScope(req =>
                {
                    string u = req.RequestUri!.AbsoluteUri;
                    if (u.Contains("/api/dump/", StringComparison.OrdinalIgnoreCase))
                    {
                        Interlocked.Increment(ref spanshDumpHits);
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("""{"system":{"name":"Sol","id64":10477373803,"bodies":[]}}""", Encoding.UTF8, "application/json")
                        };
                    }
                    if (u.Contains("ardent-insight.com", StringComparison.OrdinalIgnoreCase))
                    {
                        Interlocked.Increment(ref ardentGoldHits);
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("""[{"systemName":"Sol","stationName":"Abraham Lincoln","sellPrice":50000,"demand":500}]""", Encoding.UTF8, "application/json")
                        };
                    }
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                });

                var sCfg = CreateIsolatedConfig(tempDir, "cfg_sp_cache_b4.json");
                sCfg.Current.EnableSpanshSystemData = true;
                sCfg.Current.EnableArdentMarketApi = true;
                var sBind = new BindingsService(sCfg);
                using var sInput = new InputSimulatorService(sBind, sCfg);
                var sHub = new GameEventHub();
                using var sWatcher = new EliteFileWatcherService(sCfg, sInput, sHub, autoStart: false);

                using var spSvc = new SpanshSystemDataService(sCfg, sWatcher, cacheDirectory: Path.Combine(tempDir, "spansh-clear-test"));
                var spTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                spSvc.StateChanged += st => { if (st.Snapshot is not null) spTcs.TrySetResult(); };
                sWatcher.ApplyCapiEnrichment(s => { s.CurrentSystem = "Sol"; s.SystemAddress = "10477373803"; });
                await spTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert(spSvc.State.Snapshot is not null && Volatile.Read(ref spanshDumpHits) == 1,
                    "SpanshSystemDataService must populate snapshot on first lookup.");

                spSvc.ClearCache();
                Assert(spSvc.State.Snapshot is null, "SpanshSystemDataService.ClearCache must clear active snapshot.");

                using var ardSvc = new ArdentMarketService(sCfg, sWatcher);
                var (okA1, offersA1, _) = await ardSvc.SearchCommodityAsync("Gold", "sell", "Sol", updateShipState: false);
                Assert(okA1 && offersA1.Count == 1 && sWatcher.State.ArdentMarketOffers.Count == 0,
                    "ArdentMarketService with updateShipState: false must NOT mutate ShipState.");
                offersA1.Clear();
                var (okA2, offersA2, _) = await ardSvc.SearchCommodityAsync("Gold", "sell", "Sol", updateShipState: false);
                Assert(okA2 && offersA2.Count == 1 && Volatile.Read(ref ardentGoldHits) == 1,
                    "ArdentMarketService cache must return defensive List copies.");
            }

            // 14. FrontierCapiService: Station B stale MarketId isolation + /profile commander mismatch abort
            {
                int fleetCarrierCalls = 0;
                using var capiScope = new MockHttpScope(req =>
                {
                    string u = req.RequestUri!.AbsoluteUri;
                    if (u.EndsWith("/profile", StringComparison.OrdinalIgnoreCase))
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("""{"commander":{"name":"CmdrBeta"}}""", Encoding.UTF8, "application/json")
                        };
                    }
                    if (u.EndsWith("/fleetcarrier", StringComparison.OrdinalIgnoreCase))
                        Interlocked.Increment(ref fleetCarrierCalls);
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                });

                var cCfg = CreateIsolatedConfig(tempDir, "cfg_capi_b4.json");
                cCfg.Current.EnableFrontierCapi = true;
                var cBind = new BindingsService(cCfg);
                using var cInput = new InputSimulatorService(cBind, cCfg);
                var cHub = new GameEventHub();
                using var cWatcher = new EliteFileWatcherService(cCfg, cInput, cHub, autoStart: false);
                cWatcher.ApplyCapiEnrichment(s =>
                {
                    s.IsGameDetected = true;
                    s.CommanderName = "CmdrAlpha";
                    s.RawFlags = (uint)EliteStatusFlags.Docked;
                    s.CurrentSystem = "Sol";
                    s.StationName = "Station B";
                    s.Market = new MarketSnapshot { StationName = "Station A", MarketId = 111 };
                });

                using var capi = new FrontierCapiService(cCfg, cWatcher, cHub);
                using (var mktBDoc = JsonDocument.Parse("""{"name":"Station B","id":222,"commodities":[{"name":"steel","buyPrice":100,"sellPrice":90,"stock":10}]}"""))
                    capi.ApplyMarketJson(mktBDoc.RootElement);
                Assert(cWatcher.State.Market.StationName == "Station B" && cWatcher.State.Market.MarketId == 222,
                    "ApplyMarketJson at Station B must NOT be blocked by previous Station A MarketId.");

                using (var staleBDoc = JsonDocument.Parse("""{"name":"Station B","id":999,"commodities":[{"name":"gold","buyPrice":100,"sellPrice":90,"stock":10}]}"""))
                    capi.ApplyMarketJson(staleBDoc.RootElement);
                Assert(cWatcher.State.Market.MarketId == 222 && cWatcher.State.Market.Items.Count == 1 && cWatcher.State.Market.Items[0].Name == "steel",
                    "ApplyMarketJson must reject mismatched MarketId for the same station.");

                capi.SetTokensForTest("test-access-token");
                var capiRes = await capi.SyncAllAsync(bypassCooldown: true);
                Assert(!capiRes.Success && capiRes.Summary.Contains("mismatch", StringComparison.OrdinalIgnoreCase) && Volatile.Read(ref fleetCarrierCalls) == 0,
                    $"FrontierCapi /profile commander mismatch must abort before /fleetcarrier (msg={capiRes.Summary}).");
            }

            // 15. GalpediaService: IsFleetCarrierName + 302 Wikipedia REST summary redirect follow
            Assert(GalpediaService.IsFleetCarrierName("My Carrier (ABC-123)") && !GalpediaService.IsFleetCarrierName("Jameson Memorial"),
                "GalpediaService.IsFleetCarrierName must detect trailing carrier callsigns in parentheses.");
            {
                using var redirHttp = new HttpClient(new FakeHttpMessageHandler(req =>
                {
                    string u = req.RequestUri!.AbsoluteUri;
                    if (u.EndsWith("/page/summary/Redirect_Origin", StringComparison.Ordinal))
                    {
                        var r = new HttpResponseMessage(HttpStatusCode.Redirect);
                        r.Headers.Location = new Uri("https://en.wikipedia.org/api/rest_v1/page/summary/Redirected_Target");
                        return r;
                    }
                    if (u.EndsWith("/page/summary/Redirected_Target", StringComparison.Ordinal))
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("""{"type":"standard","title":"Redirected Target","description":"Astronomer","extract":"Observed summary."}""", Encoding.UTF8, "application/json")
                        };
                    }
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }));
                using var galRedir = new GalpediaService(redirHttp, Path.Combine(tempDir, "gal_redir_b4.json"), () => true);
                var redirEntry = await galRedir.LookupStationAsync("Redirect Origin", "en-GB");
                Assert(redirEntry.Found && redirEntry.Title == "Redirected Target",
                    $"GalpediaService must follow same-host 302 Wikipedia summary redirects (found={redirEntry.Found}, title='{redirEntry.Title}').");
            }

            // 16. CommunitySyncHelpers.ExtendCooldownUntil, EDDN cross-system / FCMaterials guards, Inara SRV skip & overflow fingerprint clear, EDSM total failure non-wipe
            {
                long cdTicks = 1000;
                CommunitySyncHelpers.ExtendCooldownUntil(ref cdTicks, 500);
                Assert(cdTicks == 1000, "ExtendCooldownUntil must never shorten an existing longer cooldown.");
                CommunitySyncHelpers.ExtendCooldownUntil(ref cdTicks, 2000);
                Assert(cdTicks == 2000, "ExtendCooldownUntil must advance cooldown to a larger candidate.");

                var foreignMsg = new Dictionary<string, object?> { ["event"] = "FSDJump", ["StarSystem"] = "Colonia" };
                CommunitySyncService.AugmentEddnJournalMessage(foreignMsg, "https://eddn.edcd.io/schemas/journal/1",
                    new ShipState { CurrentSystem = "Sol", StarPos = [0, 0, 0], SystemAddress = "10477373803" });
                Assert(!foreignMsg.ContainsKey("StarPos") && !foreignMsg.ContainsKey("SystemAddress"),
                    "AugmentJournalMessage must NOT inject Sol StarPos/SystemAddress onto foreign Colonia journal event.");

                int eddnFcHits = 0;
                using (var eddnHttp = new HttpClient(new FakeHttpMessageHandler(_ =>
                {
                    Interlocked.Increment(ref eddnFcHits);
                    return new HttpResponseMessage(HttpStatusCode.OK);
                })))
                {
                    var eddn = new EddnSyncClient(eddnHttp, () => false, _ => { });
                    using var badFcDoc = JsonDocument.Parse("""{"Items":[],"MarketID":123,"CarrierID":"ABC-123"}""");
                    await eddn.SendSnapshotAsync("FCMaterials", badFcDoc.RootElement, new ShipState(), CancellationToken.None);
                    Assert(eddnFcHits == 0, "EDDNs FCMaterials snapshot missing CarrierName must not upload.");
                }

                using var syncFailScope = new MockHttpScope(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
                var csCfg = CreateIsolatedConfig(tempDir, "cfg_cs_b4.json");
                csCfg.Current.EnableEdsmSync = true;
                csCfg.Current.EnableInaraSync = true;
                csCfg.Current.InaraCommanderName = "AlonsoLP";
                csCfg.Current.InaraApiKey = "test-key";
                var csBind = new BindingsService(csCfg);
                using var csInput = new InputSimulatorService(csBind, csCfg);
                var csHub = new GameEventHub();
                using var csWatcher = new EliteFileWatcherService(csCfg, csInput, csHub, autoStart: false);
                csWatcher.ApplyCapiEnrichment(s => { s.CommanderName = "AlonsoLP"; s.CurrentSystem = "Sol"; });

                using (var edsmHttp2 = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(5)))
                {
                    var edsm2 = new EdsmSyncClient(edsmHttp2, csCfg, csWatcher, () => false, () => CancellationToken.None, _ => { });
                    int intelFired = 0;
                    edsm2.SystemIntelUpdated += _ => Interlocked.Increment(ref intelFired);
                    var failedIntel = await edsm2.FetchSystemIntelAsync("Sol");
                    Assert(failedIntel is null && intelFired == 0,
                        "EdsmSyncClient.FetchSystemIntelAsync must return null without publishing all-zero intel when all endpoints fail.");
                }

                string inaraBody2 = "";
                using var inaraSrvScope = new MockHttpScope(req =>
                {
                    inaraBody2 = req.Content is not null ? req.Content.ReadAsStringAsync().GetAwaiter().GetResult() : "";
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"header":{"eventStatus":200},"events":[{"eventStatus":200}]}""", Encoding.UTF8, "application/json")
                    };
                });
                using (var inaraHttp2 = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(5)))
                {
                    var inara2 = new InaraSyncClient(inaraHttp2, csCfg, csWatcher, () => false, () => CancellationToken.None);
                    using var srvCargoDoc = JsonDocument.Parse("""{"event":"Cargo","Vessel":"SRV","Inventory":[{"Name":"gold","Count":2}]}""");
                    inara2.EnqueueEvents(new GameJournalEvent("Cargo", DateTimeOffset.UtcNow, srvCargoDoc.RootElement.Clone()), csWatcher.State);
                    Assert(await inara2.FlushQueueAsync(csCfg.Current, csWatcher.State, CancellationToken.None) is null,
                        "InaraSyncClient must skip Cargo events with Vessel != 'Ship'.");

                    using var matsDoc = JsonDocument.Parse("""{"event":"Materials","Raw":[{"Name":"iron","Count":10}]}""");
                    inara2.EnqueueEvents(new GameJournalEvent("Materials", DateTimeOffset.UtcNow, matsDoc.RootElement.Clone()), csWatcher.State);
                    // Overflow queue (>250 events) so the staged Materials entry is evicted
                    for (int k = 0; k < 260; k++)
                    {
                        using var diedDoc = JsonDocument.Parse("""{"event":"Died"}""");
                        inara2.EnqueueEvents(new GameJournalEvent("Died", DateTimeOffset.UtcNow.AddSeconds(k), diedDoc.RootElement.Clone()), csWatcher.State);
                    }
                    // Re-enqueuing identical Materials after overflow eviction must succeed because staged fingerprint was cleared
                    inara2.EnqueueEvents(new GameJournalEvent("Materials", DateTimeOffset.UtcNow.AddMinutes(5), matsDoc.RootElement.Clone()), csWatcher.State);
                    string? overflowFlush = await inara2.FlushQueueAsync(csCfg.Current, csWatcher.State, CancellationToken.None);
                    Assert(overflowFlush is not null && inaraBody2.Contains("setCommanderInventoryMaterials", StringComparison.Ordinal),
                        "Inara queue overflow eviction must clear evicted staged fingerprint so re-enqueued Materials upload cleanly.");
                }
            }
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
        using var tempScope = new TempTestDir("v080_test");
        string tempDir = tempScope.Path;

        int dumpSolCalls = 0;
        int dumpAchenarCalls = 0;
        int searchRouteSysCalls = 0;
        int searchNearestCalls = 0;
        int factionsDownloadCalls = 0;
        int factions304Calls = 0;
        bool simulateCrossHostRedirect = false;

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

        using var httpScope = new MockHttpScope((req, _) =>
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
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }, instantRetries: true);

        {
            var cfg = CreateIsolatedConfig(tempDir);
            cfg.Current.EnableSpanshSystemData = true;
            cfg.Current.EnableSpanshFactionsDump = false;
            cfg.Current.EnableEliteBgsWatchlist = false;
            cfg.Current.EnableAiCopilot = true;

            var bindings = new BindingsService(cfg);
            using var inputSim = new InputSimulatorService(bindings, cfg);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub, autoStart: false);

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
                   File.Exists(Path.Combine(spanshCacheDir, HUDnopy.Storage.Caches.SpanshSqliteCacheStore.DatabaseFileName)) &&
                   !File.Exists(Path.Combine(spanshCacheDir, "systems", "10477373803.json.gz")) &&
                   !File.Exists(Path.Combine(spanshCacheDir, "systems", "999999.json.gz")),
                $"Expected 2 SQLite-cached system entries in spansh-cache.db with zero scattered .json.gz files, got count={cacheStats.SystemCount}, bytes={cacheStats.TotalBytes}.");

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
            using var bgs = new EliteBgsWatchlistService(cfg, watcher, dumpSvc, historyFilePath: Path.Combine(tempDir, "bgs-v080-test.json"));
            var (bgsOk, bgsItems, bgsMsg) = await bgs.RefreshAsync();
            Assert(bgsOk && bgsItems.Count == 2 && bgsItems.All(static i => i.DataSource == "Spansh Dump") && bgsMsg.Contains("Spansh", StringComparison.OrdinalIgnoreCase),
                $"EliteBGS 503 must fall back to Spansh dump items, got ok={bgsOk}, count={bgsItems.Count}, msg='{bgsMsg}'.");

            // 3. Block 3: COVAS Prompt Pruning + Zero-LLM Lead-in Expansion + Compound Rejection + Savings Metrics
            var stub = new StubAiProviderClient { OnText = (_, _, _, _, _) => (true, "LLM fallback reply") };
            using var galnet = new GalnetService();
            using var galStatus = new GalaxyStatusService(autoStart: false);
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

            await using (var factionsWebScope = await TestWebServerScope.StartAsync(
                cfg,
                accessMode: "local",
                attachWithStack: (_, srv) => srv.SpanshFactionsDump = dumpSvc))
            {
                string factionsJson = await factionsWebScope.Http.GetStringAsync($"{factionsWebScope.BaseUrl}/api/spansh/factions?q=Sirius");
                Assert(factionsJson.Contains("\"systemCount\":2", StringComparison.Ordinal) &&
                       factionsJson.Contains("\"controlledCount\":1", StringComparison.Ordinal) &&
                       factionsJson.Contains("\"topSystemsDisplay\":", StringComparison.Ordinal),
                    $"GET /api/spansh/factions must project systemCount, controlledCount, and topSystemsDisplay: {factionsJson}");
            }

            dumpSvc.ClearIndex();
            Assert(!dumpSvc.GetStatus().HasIndex, "ClearIndex() must remove factions dump files and reset HasIndex.");
        }
    }

    private static async Task TestV080ExobiologyGuideGuardianSitesAndRavenColonialAsync()
    {
        using var tempScope = new TempTestDir("v080_cat2");
        string tempDir = tempScope.Path;

        int ravenCalls = 0;
        int ravenFullProjectGets = 0;
        string currentStamp = "\"stamp-1\"";
        string? seenRccKey = null;
        var contribUploadedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var httpScope = new MockHttpScope((request, ct) =>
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
        }, instantRetries: true);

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
            using var lease = await SharedRestWebHost.LeaseAsync(s => s.RavenColonial = raven);

            using (var sitesRes = await lease.Http.GetAsync($"{lease.BaseUrl}/api/surface/tactical-sites"))
            {
                string sitesJson = await sitesRes.Content.ReadAsStringAsync();
                Assert(sitesRes.StatusCode == HttpStatusCode.OK &&
                       sitesJson.Contains("struct-module", StringComparison.Ordinal) &&
                       sitesJson.Contains("ruins-alpha", StringComparison.Ordinal),
                    $"GET /api/surface/tactical-sites failed: {sitesJson}");
            }

            using (var syncReq = new HttpRequestMessage(HttpMethod.Post, $"{lease.BaseUrl}/api/colonisation/raven-sync"))
            {
                syncReq.Headers.Add("Origin", lease.BaseUrl);
                syncReq.Content = new StringContent("""{"force":true}""", Encoding.UTF8, "application/json");
                using var syncRes = await lease.Http.SendAsync(syncReq);
                string syncJson = await syncRes.Content.ReadAsStringAsync();
                Assert(syncRes.StatusCode == HttpStatusCode.OK &&
                       syncJson.Contains("\"success\":true", StringComparison.Ordinal),
                    $"POST /api/colonisation/raven-sync failed: {syncJson}");
            }

            int ravenGetsBeforeCooldownCheck = Volatile.Read(ref ravenFullProjectGets);
            var throttledRaven = await raven.SyncProjectAsync(force: true);
            Assert(!throttledRaven.Success &&
                   throttledRaven.Message.Contains("wait", StringComparison.OrdinalIgnoreCase) &&
                   Volatile.Read(ref ravenFullProjectGets) == ravenGetsBeforeCooldownCheck,
                $"Second immediate forced Raven sync must enforce cooldown without extra HTTP GETs (msg={throttledRaven.Message}).");

            await RunBlock6AuditRegressionsAsync();
        }
    }

    private static async Task RunBlock6AuditRegressionsAsync()
    {
        // B6.1 SSRF IP blocklist verification
        Assert(HttpClientHeaderDefaults.IsForbiddenIpAddress(IPAddress.Loopback) &&
               HttpClientHeaderDefaults.IsForbiddenIpAddress(IPAddress.Parse("10.0.0.1")) &&
               HttpClientHeaderDefaults.IsForbiddenIpAddress(IPAddress.Parse("172.16.5.4")) &&
               HttpClientHeaderDefaults.IsForbiddenIpAddress(IPAddress.Parse("192.168.1.50")) &&
               HttpClientHeaderDefaults.IsForbiddenIpAddress(IPAddress.Parse("169.254.169.254")) &&
               HttpClientHeaderDefaults.IsForbiddenIpAddress(IPAddress.Parse("100.64.0.1")) &&
               HttpClientHeaderDefaults.IsForbiddenIpAddress(IPAddress.IPv6Loopback) &&
               HttpClientHeaderDefaults.IsForbiddenIpAddress(IPAddress.Parse("fc00::1")) &&
               HttpClientHeaderDefaults.IsForbiddenIpAddress(IPAddress.Parse("::ffff:127.0.0.1")) &&
               !HttpClientHeaderDefaults.IsForbiddenIpAddress(IPAddress.Parse("1.1.1.1")) &&
               !HttpClientHeaderDefaults.IsForbiddenIpAddress(IPAddress.Parse("2606:4700:4700::1111")),
            "HttpClientHeaderDefaults.IsForbiddenIpAddress must block private/loopback/CGNAT/ULA/mapped IPs while allowing public IPs.");

        using var scope = new TempTestDir("b6_audit");
        var cfg = CreateIsolatedConfig(scope.Path);
        cfg.Current.EnableAiCopilot = false;
        var bind = new BindingsService(cfg);
        using var input = new InputSimulatorService(bind, cfg);
        var hub = new GameEventHub();
        using var watcher = new EliteFileWatcherService(cfg, input, hub, autoStart: false);
        watcher.ApplyCapiEnrichment(s =>
        {
            s.CommanderName = "SecretPilot";
            s.CurrentSystem = "SecretSystem";
            s.BodyName = "SecretBody 1";
            s.StationName = "SecretStation";
            s.ShipType = "Mandalay";
            s.ShipName = "SecretShip";
            s.RawFlags |= (uint)EliteStatusFlags.Docked;
        });

        // B6.2 MobilePush Streamer Privacy redaction & Discord BuildPresenceText redaction
        cfg.Current.EnableMobilePush = true;
        cfg.Current.PushNtfyUrl = "https://ntfy.example.com/hudnopy_b6_test";
        cfg.Current.StreamerPrivacyEnabled = true;
        cfg.Current.StreamerPrivacyScope = "global";
        cfg.Current.StreamerPrivacyHideLocation = true;
        cfg.Current.StreamerPrivacyHideCarrier = true;
        cfg.Current.StreamerPrivacyHideTargetsAndCmdr = true;

        string pushSentBody = "";
        using (new MockHttpScope(req =>
        {
            pushSentBody = req.Content is not null ? req.Content.ReadAsStringAsync().GetAwaiter().GetResult() : "";
            return new HttpResponseMessage(HttpStatusCode.OK);
        }))
        {
            using var pushSvc = new MobilePushNotificationService(cfg, watcher, hub);
            var (pushOk, _) = await pushSvc.TestPushAsync();
            Assert(pushOk &&
                   pushSentBody.Contains(StreamerPrivacyService.RedactedTag, StringComparison.Ordinal) &&
                   !pushSentBody.Contains("SecretPilot", StringComparison.OrdinalIgnoreCase) &&
                   !pushSentBody.Contains("SecretSystem", StringComparison.OrdinalIgnoreCase),
                $"MobilePush TestPushAsync must redact CMDR/system under global Streamer Privacy (body='{pushSentBody}').");
        }

        var (rpcDetails, rpcState) = DiscordIntegrationService.BuildPresenceText(
            watcher.State, hideLocation: true, hideTargetsAndCmdr: true);
        Assert(!rpcDetails.Contains("Secret", StringComparison.OrdinalIgnoreCase) &&
               !rpcState.Contains("SecretShip", StringComparison.OrdinalIgnoreCase) &&
               rpcState == "Ship: Mandalay",
            $"Discord BuildPresenceText privacy mismatch: details='{rpcDetails}', state='{rpcState}'.");

        // B6.3 SpanshFactionsDumpService corrupt [null] index & cache safety
        string factionsDir = Path.Combine(scope.Path, "spansh-factions");
        Directory.CreateDirectory(factionsDir);
        await File.WriteAllTextAsync(Path.Combine(factionsDir, "factions-meta.json"),
            """{"ETag":"e1","LastModified":null,"DownloadedAtUtc":"2026-12-10T00:00:00Z","FactionCount":1,"PresenceCount":1,"IndexSizeBytes":128}""");
        using (var fs = File.Create(Path.Combine(factionsDir, "factions-index.json.gz")))
        using (var gz = new GZipStream(fs, CompressionMode.Compress))
        await using (var sw = new StreamWriter(gz, Encoding.UTF8))
        {
            await sw.WriteAsync("""[null,{"Name":"ValidFaction","Allegiance":"Independent","Government":"Democracy","Systems":[null,{"SystemName":"Sol","Id64":10477373803,"InfluencePercent":45.5,"State":"None","IsControlling":true}]}]""");
        }
        cfg.Current.EnableSpanshFactionsDump = true;
        using (var fDump = new SpanshFactionsDumpService(cfg, cacheDirectory: factionsDir))
        {
            var foundFac = fDump.FindFaction("ValidFaction");
            Assert(foundFac is not null && foundFac.Systems.Count == 1 && foundFac.Systems[0].SystemName == "Sol",
                "SpanshFactionsDumpService must survive [null] entries in factions-index.json.gz.");
        }

        // B6.4 CommunitySync / EDSM / EDDN regressions
        int replayHttpCalls = 0;
        using (new MockHttpScope(req =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("api-v1/system", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"name":"EmptySys","information":{"allegiance":"Independent","population":null}}""", Encoding.UTF8, "application/json")
                };
            }
            if (url.Contains("traffic", StringComparison.OrdinalIgnoreCase) ||
                url.Contains("deaths", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"traffic":{"day":5,"week":12},"deaths":{"day":0,"week":1}}""", Encoding.UTF8, "application/json")
                };
            }
            if (url.Contains("get-comment", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{}""", Encoding.UTF8, "application/json")
                };
            }
            Interlocked.Increment(ref replayHttpCalls);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"msgnum":100}""", Encoding.UTF8, "application/json")
            };
        }))
        {
            cfg.Current.EnableEdsmSync = true;
            cfg.Current.EnableInaraSync = true;
            cfg.Current.InaraCommanderName = "SecretPilot";
            cfg.Current.InaraApiKey = "inara-test";

            using var edsmHttp = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(5));
            var edsmClient = new EdsmSyncClient(edsmHttp, cfg, watcher, () => false, () => CancellationToken.None, _ => { });
            string nullPopSummary = await edsmClient.QuerySystemSummaryAsync("EmptySys");
            Assert(nullPopSummary.Contains("Allegiance: Independent", StringComparison.Ordinal) &&
                   !nullPopSummary.Contains("error", StringComparison.OrdinalIgnoreCase),
                $"EdsmSyncClient.QuerySystemSummaryAsync must handle population:null cleanly (got '{nullPopSummary}').");

            int secondIntelSub = 0;
            edsmClient.SystemIntelUpdated += _ => throw new InvalidOperationException("IntelSubBoom");
            edsmClient.SystemIntelUpdated += _ => Interlocked.Increment(ref secondIntelSub);
            var intelRes = await edsmClient.FetchSystemIntelAsync("EmptySys");
            Assert(intelRes is not null && secondIntelSub == 1,
                "EdsmSyncClient.SystemIntelUpdated must isolate failing subscribers without returning null.");

            // EDDN StarPos [null, null, null] must fail validation with 0 uploads
            var eddnClient = new EddnSyncClient(edsmHttp, () => false, _ => { });
            int beforeEddnNullPos = Volatile.Read(ref replayHttpCalls);
            using (var badPosDoc = JsonDocument.Parse("""{"event":"FSDJump","StarSystem":"Sol","StarPos":[null,null,null]}"""))
            {
                await eddnClient.SendJournalEventAsync(
                    new GameJournalEvent("FSDJump", DateTimeOffset.UtcNow, badPosDoc.RootElement.Clone()),
                    "https://eddn.edcd.io/schemas/journal/1",
                    new ShipState { CurrentSystem = "Sol" },
                    CancellationToken.None);
            }
            Assert(Volatile.Read(ref replayHttpCalls) == beforeEddnNullPos,
                "EddnSyncClient must reject [null,null,null] StarPos with 0 uploads.");

            // CommunitySync manual syncs must be blocked during Flight Recorder replay
            using var commSync = new CommunitySyncService(cfg, watcher, hub);
            watcher.SetReplayMode(true);
            watcher.InjectReplayFrame("Journal", """{"timestamp":"2026-12-10T10:00:00Z","event":"FSDJump","StarSystem":"ReplaySys"}""");
            int beforeReplaySync = Volatile.Read(ref replayHttpCalls);
            var (syncEdsmOk, _) = await commSync.SyncEdsmAsync();
            var (syncInaraOk, _) = await commSync.SyncInaraAsync();
            Assert(!syncEdsmOk && !syncInaraOk && Volatile.Read(ref replayHttpCalls) == beforeReplaySync,
                "CommunitySyncService must block manual syncs while IsReplayMode is active.");
            watcher.SetReplayMode(false);
        }

        // B6.5 FrontierCapiService non-object JSON guards & EliteBgsWatchlistService [null] / non-object guards
        cfg.Current.EnableFrontierCapi = true;
        using (new MockHttpScope(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") }))
        using (var capi = new FrontierCapiService(cfg, watcher, hub))
        {
            capi.SetTokensForTest("test-access-token");
            var (capiOk, _) = await capi.SyncAllAsync(includeDockedEndpoints: true, bypassCooldown: true);
            Assert(!capiOk, "FrontierCapi SyncAllAsync must survive non-object JSON arrays without throwing.");
            using var arrDoc = JsonDocument.Parse("[]");
            capi.ApplyMarketJson(arrDoc.RootElement);
        }

        using (var arrDoc = JsonDocument.Parse("[]"))
        {
            Assert(EliteBgsWatchlistService.ParseFactionResponse(arrDoc.RootElement).Count == 0,
                "EliteBgsWatchlistService.ParseFactionResponse must reject non-object JSON cleanly.");
        }
        string bgsHistoryPath = Path.Combine(scope.Path, "bgs-watchlist-history.json");
        await File.WriteAllTextAsync(bgsHistoryPath,
            """[null,{"FactionName":"TestFac","SystemName":"Sol","Influence":50.0,"ActiveStates":"","PendingStates":""}]""");
        using (var bgsSvc = new EliteBgsWatchlistService(cfg, watcher, historyFilePath: bgsHistoryPath))
        {
            Assert(bgsSvc is not null, "EliteBgsWatchlistService must survive [null] entries in persisted baselines.");
        }

        // B6.6 ArdentMarketService minDemand after >25 top low-demand offers
        cfg.Current.EnableArdentMarketApi = true;
        var offersJsonBuilder = new StringBuilder("[");
        for (int i = 0; i < 26; i++)
        {
            offersJsonBuilder.Append($$"""{"systemName":"Sys{{i}}","stationName":"Low{{i}}","distance":10,"sellPrice":300000,"demand":100,"maxLandingPadSize":"L"},""");
        }
        offersJsonBuilder.Append("""{"systemName":"HighSys","stationName":"HighHub1","distance":20,"sellPrice":250000,"demand":5000,"maxLandingPadSize":"L"},""");
        offersJsonBuilder.Append("""{"systemName":"HighSys","stationName":"HighHub2","distance":25,"sellPrice":240000,"demand":4000,"maxLandingPadSize":"L"}]""");
        string ardentLotsJson = offersJsonBuilder.ToString();

        using (new MockHttpScope(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(ardentLotsJson, Encoding.UTF8, "application/json")
        }))
        using (var ardentHigh = new ArdentMarketService(cfg, watcher))
        {
            var (ardHighOk, ardHighList, _) = await ardentHigh.SearchCommodityAsync("platinum", "sell", "Sol", minDemand: 2000, updateShipState: false);
            Assert(ardHighOk && ardHighList.Count == 2 && ardHighList[0].StationName == "HighHub1",
                $"ArdentMarketService must filter minDemand before slicing top 25 (count={ardHighList.Count}).");
        }

        // B6.7 GalpediaService & GalnetService event subscriber isolation
        using (var galHttp = new HttpClient(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))))
        using (var galp = new GalpediaService(galHttp, Path.Combine(scope.Path, "galp_b6.json"), () => false))
        {
            int galpSubs = 0;
            galp.EntryUpdated += () => throw new InvalidOperationException("GalpBoom");
            galp.EntryUpdated += () => galpSubs++;
            await galp.LookupStationAsync("Jameson Memorial", "en-GB");
            Assert(galpSubs == 1, "GalpediaService.EntryUpdated must isolate failing subscribers.");
        }

        using (var galnet = new GalnetService())
        {
            int galnetSubs = 0;
            galnet.ArticlesUpdated += () => throw new InvalidOperationException("GalnetBoom");
            galnet.ArticlesUpdated += () => galnetSubs++;
            galnet.SetArticlesForTest([new GalnetArticle("g1", "2026-12-10", "Headline", "Body")]);
            Assert(galnetSubs == 1, "GalnetService.ArticlesUpdated must isolate failing subscribers.");
        }

        // B6-P2.1 EddnSyncClient: FSSAllBodiesFound uses SystemName (not StarSystem) and requires SystemAddress
        var fssMsg = new Dictionary<string, object?>();
        EddnSyncClient.AugmentJournalMessage(
            fssMsg,
            "https://eddn.edcd.io/schemas/fssallbodiesfound/1",
            new ShipState { CurrentSystem = "Colonia", SystemAddress = "3238296097059", StarPos = [-9530.5, -910.28, 19808.12] });
        Assert(fssMsg.ContainsKey("SystemName") &&
               !fssMsg.ContainsKey("StarSystem") &&
               fssMsg.TryGetValue("SystemAddress", out object? fssAddr) && fssAddr is long,
            "EddnSyncClient FSSAllBodiesFound must inject SystemName (not StarSystem) and SystemAddress.");
        int noAddrHits = 0;
        using (new MockHttpScope(_ => { Interlocked.Increment(ref noAddrHits); return new HttpResponseMessage(HttpStatusCode.OK); }))
        using (var eddnAddrHttp = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(5)))
        {
            var eddnAddrClient = new EddnSyncClient(eddnAddrHttp, () => false, _ => { });
            using var noAddrDoc = JsonDocument.Parse("""{"event":"FSDJump","StarSystem":"Sol","StarPos":[0,0,0]}""");
            await eddnAddrClient.SendJournalEventAsync(
                new GameJournalEvent("FSDJump", DateTimeOffset.UtcNow, noAddrDoc.RootElement.Clone()),
                "https://eddn.edcd.io/schemas/journal/1",
                new ShipState { CurrentSystem = "Sol", SystemAddress = "" },
                CancellationToken.None);
            Assert(noAddrHits == 0, "EddnSyncClient must drop non-DockingGranted events missing SystemAddress.");
        }
        using (var longAddrDoc = JsonDocument.Parse("""{"SystemAddress":9007199254740993}"""))
        {
            var sanitizedLong = CommunitySyncHelpers.SanitizeElementToDictionary(longAddrDoc.RootElement);
            Assert(sanitizedLong.TryGetValue("SystemAddress", out object? rawLongAddr) &&
                   rawLongAddr is long exactAddr &&
                   exactAddr == 9007199254740993L,
                "CommunitySyncHelpers.SanitizeElementToDictionary must preserve 64-bit SystemAddress as exact boxed long.");
        }

        // B6-P2.2 CommunitySyncService: global Streamer Privacy pauses live syncs
        cfg.Current.EnableEdsmSync = true;
        cfg.Current.EnableInaraSync = true;
        cfg.Current.EdsmApiKey = "edsm-key";
        cfg.Current.InaraApiKey = "inara-key";
        cfg.Current.StreamerPrivacyEnabled = true;
        cfg.Current.StreamerPrivacyScope = "global";
        cfg.Current.StreamerPrivacyHideLocation = true;
        using (var commPriv = new CommunitySyncService(cfg, watcher, hub))
        {
            var (edsmPrivOk, edsmPrivMsg) = await commPriv.SyncEdsmAsync();
            var (inaraPrivOk, inaraPrivMsg) = await commPriv.SyncInaraAsync();
            Assert(!edsmPrivOk && edsmPrivMsg.Contains("Privacy", StringComparison.OrdinalIgnoreCase) &&
                   !inaraPrivOk && inaraPrivMsg.Contains("Privacy", StringComparison.OrdinalIgnoreCase),
                $"CommunitySyncService must pause syncs under global Streamer Privacy (edsm='{edsmPrivMsg}', inara='{inaraPrivMsg}').");
        }

        // B6-P2.3 EdsmSyncClient: EnqueueEvent must NOT overwrite cross-system metadata on systemMismatch
        using (var edsmMmHttp = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(5)))
        {
            var edsmMm = new EdsmSyncClient(edsmMmHttp, cfg, watcher, () => false, () => CancellationToken.None, _ => { });
            using var mmDoc = JsonDocument.Parse("""{"event":"Scan","StarSystem":"OldSystem","SystemAddress":12345}""");
            string capturedEdsmBody = "";
            using (new MockHttpScope(req =>
            {
                capturedEdsmBody = req.Content is not null ? req.Content.ReadAsStringAsync().GetAwaiter().GetResult() : "";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"msgnum":100}""", Encoding.UTF8, "application/json")
                };
            }))
            {
                edsmMm.EnqueueEvent(
                    new GameJournalEvent("Scan", DateTimeOffset.UtcNow, mmDoc.RootElement.Clone()),
                    new ShipState { CurrentSystem = "NewSystem", SystemAddress = "99999", StarPos = [1, 2, 3], StationName = "WrongStation", RawFlags = (uint)EliteStatusFlags.Docked });
                await edsmMm.FlushQueueAsync(cfg.Current, new ShipState { CommanderName = "Tester", CurrentSystem = "NewSystem" }, CancellationToken.None);
            }
            string decodedEdsmBody = Uri.UnescapeDataString(capturedEdsmBody);
            Assert(!decodedEdsmBody.Contains("NewSystem", StringComparison.Ordinal) &&
                   !decodedEdsmBody.Contains("WrongStation", StringComparison.Ordinal),
                $"EdsmSyncClient.EnqueueEvent must not inject mismatched system metadata (body='{decodedEdsmBody}').");
        }

        // B6-P2.4 InaraSyncClient: EnsureManualSyncSeed skips 0 CR when game not detected; BuildDeepLink(null); sentinel rejection
        Assert(InaraSyncClient.BuildDeepLink(null, "Sol").Contains("search=Sol", StringComparison.Ordinal),
            "InaraSyncClient.BuildDeepLink(null, ...) must not throw.");
        using (var inaraP2Http = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(5)))
        {
            var inaraP2 = new InaraSyncClient(inaraP2Http, cfg, watcher, () => false, () => CancellationToken.None);
            var (badCmdrOk, _, _) = await inaraP2.FetchCommanderProfileAsync("CMDR DESCONOCIDO");
            Assert(!badCmdrOk, "InaraSyncClient.FetchCommanderProfileAsync must reject sentinel commander names.");

            string capturedInaraSeed = "";
            using (new MockHttpScope(req =>
            {
                capturedInaraSeed = req.Content is not null ? req.Content.ReadAsStringAsync().GetAwaiter().GetResult() : "";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"header":{"eventStatus":200},"events":[]}""", Encoding.UTF8, "application/json")
                };
            }))
            {
                var offState = new ShipState { CommanderName = "Tester", CurrentSystem = "Sol", Credits = 0, IsGameDetected = false };
                inaraP2.EnsureManualSyncSeed(offState);
                await inaraP2.FlushQueueAsync(cfg.Current, offState, CancellationToken.None);
            }
            Assert(!capturedInaraSeed.Contains("setCommanderCredits", StringComparison.Ordinal),
                $"Inara EnsureManualSyncSeed must not overwrite balance with 0 CR when game is not detected (body='{capturedInaraSeed}').");
        }

        // B6-P2.5 SpanshSystemDataService: jobId validation & ParseCarrierSearchResults skips leading nulls before Take(5)
        Assert(!SpanshSystemDataService.IsSafeSpanshJobId("..") &&
               !SpanshSystemDataService.IsSafeSpanshJobId("abc/def") &&
               SpanshSystemDataService.IsSafeSpanshJobId("ABCD-1234_xy"),
            "SpanshSystemDataService.IsSafeSpanshJobId must reject path traversal tokens.");
        using (var carriersDoc = JsonDocument.Parse(
            """{"results":[{"name":"X1Y-2Z3","system_name":"Sol","distance":1.5,"services":[null,null,null,null,null,{"name":"Repair"},{"name":"Refuel"}]}]}"""))
        {
            var carriers = SpanshSystemDataService.ParseCarrierSearchResults(carriersDoc.RootElement);
            Assert(carriers.Count == 1 && carriers[0].ServicesSummary.Contains("Repair", StringComparison.Ordinal),
                $"Spansh ParseCarrierSearchResults must filter nulls before Take(5) (got '{carriers.FirstOrDefault()?.ServicesSummary}').");
        }

        // B6-P2.6 SpanshFactionsDumpService: DownloadOrUpdateAsync returns IsDownloading == false
        cfg.Current.EnableSpanshFactionsDump = true;
        using (new MockHttpScope(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)))
        using (var fDumpP2 = new SpanshFactionsDumpService(cfg, cacheDirectory: Path.Combine(scope.Path, "spansh-factions-p2")))
        {
            var (dlOk, dlStatus, _) = await fDumpP2.DownloadOrUpdateAsync(force: true);
            Assert(!dlOk && !dlStatus.IsDownloading,
                "SpanshFactionsDumpService.DownloadOrUpdateAsync must return IsDownloading == false after completion/failure.");
        }

        // B6-P2.7 EdastroCanonnService: BOM headerless DSSA CSV preserves first row
        var bomDssa = EdastroCanonnService.ParseDssaPoiCsv("\uFEFFDSSAcarrier,Q1A-2B3,Alpha [Q1A-2B3] (Inner Orion Spur),10,20,30,Sol\n");
        Assert(bomDssa.Count == 1 && bomDssa[0].Callsign == "Q1A-2B3",
            $"EdastroCanonnService.ParseDssaPoiCsv must strip leading UTF-8 BOM (count={bomDssa.Count}).");

        // B6-P2.8 Discord & MobilePush: hideCarrier masks Fleet Carrier callsign & surrogate-safe clamping
        var (carrierDetails, _) = DiscordIntegrationService.BuildPresenceText(
            new ShipState
            {
                CurrentSystem = "Sol",
                StationName = "H9M-T4Z",
                RawFlags = (uint)EliteStatusFlags.Docked,
                Carrier = new CarrierState { Callsign = "H9M-T4Z", Name = "My Carrier" }
            },
            hideLocation: false,
            hideTargetsAndCmdr: false,
            hideCarrier: true);
        Assert(carrierDetails == "Docked at Station",
            $"Discord BuildPresenceText must mask carrier callsign when hideCarrier is true (got '{carrierDetails}').");
        string clampedEmoji = DiscordIntegrationService.ClampText("abc😀", 4);
        Assert(clampedEmoji.Length == 3 && !char.IsHighSurrogate(clampedEmoji[^1]),
            $"Discord ClampText must not split UTF-16 surrogate pairs (len={clampedEmoji.Length}).");

        // B6-P2.9 GalpediaService: TrimSummary has no off-by-one and does not split surrogates
        var trimMethod = typeof(GalpediaService).GetMethod("TrimSummary", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert(trimMethod is not null, "GalpediaService.TrimSummary must exist.");
        string trimmedDot = (string)trimMethod!.Invoke(null, ["1234567890. End", 10])!;
        string trimmedEmoji = (string)trimMethod.Invoke(null, ["123456789😀x", 10])!;
        Assert(trimmedDot.Length <= 11 && !trimmedDot.EndsWith("90.", StringComparison.Ordinal) &&
               !char.IsHighSurrogate(trimmedEmoji[^2]),
            $"Galpedia TrimSummary off-by-one/surrogate guard failed (dot='{trimmedDot}', emoji='{trimmedEmoji}').");

        // B6-R2.1..B6-R2.7 Block 6 second-pass re-audit regression contracts & behavioral tests
        // 1. Inara per-event HTTP 500 backoff escalates once per batch without resetting _consecutiveFailures
        bool prevInaraEnabled = cfg.Current.EnableInaraSync;
        string prevInaraKey = cfg.Current.InaraApiKey;
        try
        {
            cfg.Current.EnableInaraSync = true;
            cfg.Current.InaraApiKey = "test-inara-key";
            var failsField = typeof(InaraSyncClient).GetField("_consecutiveFailures", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var stLive = new ShipState { CommanderName = "Tester", CurrentSystem = "Sol", Credits = 123456, IsGameDetected = true };
            string? flushMsg;
            int failsAfterBatch;
            using (new MockHttpScope(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"header":{"eventStatus":200},"events":[{"eventStatus":500,"eventStatusText":"err"},{"eventStatus":500,"eventStatusText":"err"}]}""", Encoding.UTF8, "application/json")
            }))
            using (var inaraBackoffHttp = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(5)))
            {
                var inaraBackoff = new InaraSyncClient(inaraBackoffHttp, cfg, watcher, () => false, () => CancellationToken.None);
                inaraBackoff.EnsureManualSyncSeed(stLive);
                flushMsg = await inaraBackoff.FlushQueueAsync(cfg.Current, stLive, CancellationToken.None);
                failsAfterBatch = (int)failsField.GetValue(inaraBackoff)!;
            }
            Assert(failsAfterBatch == 1, $"Inara per-event 500 batch must increment _consecutiveFailures exactly once per HTTP response (got {failsAfterBatch}, flushMsg='{flushMsg}').");
        }
        finally
        {
            cfg.Current.EnableInaraSync = prevInaraEnabled;
            cfg.Current.InaraApiKey = prevInaraKey;
        }

        // 2. FrontierCapiService.AuthorizeAsync rejects immediately when EnableFrontierCapi is false
        cfg.Current.EnableFrontierCapi = false;
        using (var capiDisabled = new FrontierCapiService(cfg, watcher, new GameEventHub()))
        {
            var (authOk, _) = await capiDisabled.AuthorizeAsync();
            Assert(!authOk, "FrontierCapiService.AuthorizeAsync must reject when EnableFrontierCapi is false.");
        }

        // 3. CommunitySyncService blocks background auto-fetches under global Streamer Privacy & SetEdsmSystemCommentAsync in Replay Mode
        string b6CommSvcCs = ReadRepoTextCached("HUDnopy.Core", "Services", "CommunitySync", "CommunitySyncService.cs");
        Assert(b6CommSvcCs.Contains("cfg.EnableEdsmSync && !ShouldPauseEddnOrEdsm(privacy)", StringComparison.Ordinal) &&
               (b6CommSvcCs.Contains("cfg.EnableInaraSync &&\n                !ShouldPauseInara(privacy)", StringComparison.Ordinal) ||
                b6CommSvcCs.Contains("cfg.EnableInaraSync &&\r\n                !ShouldPauseInara(privacy)", StringComparison.Ordinal)),
            "CommunitySyncService must guard background EDSM/Inara auto-fetches with Streamer Privacy checks.");
        Assert(b6CommSvcCs.Contains("if (Volatile.Read(ref _disposed) != 0 || _fileWatcher.IsReplayMode)\n            return Task.FromResult(false);", StringComparison.Ordinal) ||
               b6CommSvcCs.Contains("if (Volatile.Read(ref _disposed) != 0 || _fileWatcher.IsReplayMode)\r\n            return Task.FromResult(false);", StringComparison.Ordinal),
            "CommunitySyncService.SetEdsmSystemCommentAsync must block calls during Replay Mode.");

        // 4. EliteBgsWatchlistService Replay Mode isolation & monotonic cooldowns
        string b6EbgsCs = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "EliteBgsWatchlistService.cs");
        string b6CapiCs = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "FrontierCapiService.cs");
        string b6PushCs = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "MobilePushNotificationService.cs");
        string b6RavenCs = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "RavenColonialService.cs");
        Assert(b6EbgsCs.Contains("_fileWatcher.IsReplayMode", StringComparison.Ordinal) &&
               !b6CapiCs.Contains("Interlocked.Exchange(ref _maintenanceUntilTicks", StringComparison.Ordinal) &&
               !b6PushCs.Contains("Interlocked.Exchange(ref _ntfyCooldownUntilTicks", StringComparison.Ordinal) &&
               !b6PushCs.Contains("Interlocked.Exchange(ref _telegramCooldownUntilTicks", StringComparison.Ordinal) &&
               !b6RavenCs.Contains("Interlocked.Exchange(ref _cooldownUntilTicks", StringComparison.Ordinal),
            "Block 6 services must isolate EliteBGS from Replay Mode and use monotonic ExtendCooldownUntil.");

        // 5. Spansh Drake-Class carrier exclusion, polling opt-in guard, BoundedTimeoutStream thread-safety & Read(Span<byte>)
        string b6SpanshCs = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "SpanshSystemDataService.cs");
        string b6SpanshRoutesCs = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "SpanshSystemDataService.Routes.cs");
        string b6FactionsCs = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "SpanshFactionsDumpService.cs");
        Assert(b6SpanshCs.Contains("IsFleetCarrierStationType(", StringComparison.Ordinal) &&
               b6SpanshRoutesCs.Contains("IsFleetCarrierStationType(st.Type)", StringComparison.Ordinal) &&
               b6SpanshRoutesCs.Contains("IsFleetCarrierStationType(stType)", StringComparison.Ordinal) &&
               b6SpanshRoutesCs.Contains("if (!_configService.Current.EnableSpanshSystemData)", StringComparison.Ordinal) &&
               b6SpanshCs.Contains("if (_state.Status == SpanshSystemDataStatus.Loading)", StringComparison.Ordinal) &&
               !b6FactionsCs.Contains("_reusableCts.TryReset()", StringComparison.Ordinal) &&
               b6FactionsCs.Contains("public override int Read(Span<byte> buffer)", StringComparison.Ordinal),
            "Spansh services must exclude Drake-Class carriers, re-check opt-in in polling, exit Loading on Replay, and avoid TryReset() in BoundedTimeoutStream.");

        // 6. Block 6 Pass-3 hardening contracts (Replay guards, monotonic Discord cooldown, SquadronCarrier filter)
        int b6EbgsProcessIdx = b6EbgsCs.IndexOf("ProcessBaselinesAndDeltas(", StringComparison.Ordinal);
        int b6EbgsReplayIdx = b6EbgsCs.IndexOf("var ordered = OrderWatchItems(results, latestWatchlist);", StringComparison.Ordinal);
        Assert(b6EbgsReplayIdx > 0 && b6EbgsProcessIdx > b6EbgsReplayIdx &&
               b6EbgsCs.IndexOf("if (_fileWatcher.IsReplayMode)", b6EbgsReplayIdx, StringComparison.Ordinal) is int ebgsCheckIdx &&
               ebgsCheckIdx > b6EbgsReplayIdx && ebgsCheckIdx < b6EbgsProcessIdx &&
               b6EbgsCs.Contains("EnableEliteBgsWatchlist && !_fileWatcher.IsReplayMode", StringComparison.Ordinal),
            "EliteBgsWatchlistService must check IsReplayMode before ProcessBaselinesAndDeltas and in finally.");

        string b6EdsmCs = ReadRepoTextCached("HUDnopy.Core", "Services", "CommunitySync", "EdsmSyncClient.cs");
        string b6DiscordCs = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "DiscordIntegrationService.cs");
        string b6EdastroCs = ReadRepoTextCached("HUDnopy.Core", "Services", "Integrations", "EdastroCanonnService.cs");
        Assert(b6CapiCs.Contains("Frontier cAPI /journal paused during Replay Mode.", StringComparison.Ordinal) &&
               b6CapiCs.Contains("Frontier cAPI /journal cancelled.", StringComparison.Ordinal) &&
               b6EdsmCs.Contains("!_configService.Current.EnableEdsmSync || _fileWatcher.IsReplayMode", StringComparison.Ordinal) &&
               b6DiscordCs.Contains("CommunitySyncHelpers.ExtendCooldownUntil(ref _webhookCooldownUntilTicks", StringComparison.Ordinal) &&
               !b6DiscordCs.Contains("Interlocked.Exchange(ref _webhookCooldownUntilTicks", StringComparison.Ordinal) &&
               b6EdastroCs.Contains("SquadronCarrier", StringComparison.Ordinal),
            "Block 6 Pass-3 guards missing in FrontierCapiService, EdsmSyncClient, DiscordIntegrationService, or EdastroCanonnService.");

        // 7. Block 6 Pass-4 regressions (Canonn Streamer Privacy pause, cAPI token file bound, invariant SystemAddress parsing)
        int b6CanonnHits = 0;
        using (var b6CanonnHttp = new MockHttpScope(_ =>
        {
            Interlocked.Increment(ref b6CanonnHits);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }))
        {
            var b6CanonnHub = new GameEventHub();
            cfg.Current.EnableCanonnUpload = true;
            cfg.Current.StreamerPrivacyEnabled = true;
            cfg.Current.StreamerPrivacyScope = "global";
            cfg.Current.StreamerPrivacyHideLocation = true;
            watcher.ApplyCapiEnrichment(s =>
            {
                s.CommanderName = "TestCmdr";
                s.CurrentSystem = "PrivateCanonnSys";
                s.SystemAddress = "123456789";
                s.StarPos = [10, 20, 30];
            });
            using var b6CanonnSvc = new EdastroCanonnService(cfg, watcher, b6CanonnHub);
            using var b6BioDoc = JsonDocument.Parse("""{"event":"ScanOrganic","ScanType":"Analyse","Species":"Stratum Tectonicas"}""");
            b6CanonnHub.Publish(new GameJournalEvent("ScanOrganic", DateTimeOffset.UtcNow, b6BioDoc.RootElement.Clone(), IsHistorical: false));
            await Task.Delay(120);
            Assert(Volatile.Read(ref b6CanonnHits) == 0,
                $"EdastroCanonnService must pause live uploads when global Streamer Privacy HideLocation is active (hits={b6CanonnHits}).");
            cfg.Current.EnableCanonnUpload = false;
            cfg.Current.StreamerPrivacyEnabled = false;
        }

        string b6EddnCs = ReadRepoTextCached("HUDnopy.Core", "Services", "CommunitySync", "EddnSyncClient.cs");
        Assert(b6CapiCs.Contains("fi.Length > 256 * 1024", StringComparison.Ordinal) &&
               !b6EddnCs.Contains("long.TryParse(state.SystemAddress, out ", StringComparison.Ordinal) &&
               !b6EdsmCs.Contains("long.TryParse(state.SystemAddress, out ", StringComparison.Ordinal),
            "Block 6 Pass-4 guards missing in FrontierCapiService, EddnSyncClient, or EdsmSyncClient.");

        // 8. Block 6 (v1.2.0) audit regressions
        // 8a. Inara setCommanderRankEngineer emits one object event per engineer (never an array in eventData)
        string b6InaraEngBody = "";
        using (var b6InaraHttp = new MockHttpScope(req =>
        {
            b6InaraEngBody = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"header":{"eventStatus":200},"events":[{"eventStatus":200},{"eventStatus":200}]}""", Encoding.UTF8, "application/json")
            };
        }))
        {
            cfg.Current.EnableInaraSync = true;
            cfg.Current.InaraApiKey = "test-inara-key";
            cfg.Current.InaraCommanderName = "Block6Cmdr";
            cfg.Current.StreamerPrivacyEnabled = false;
            watcher.ApplyCapiEnrichment(s =>
            {
                s.CommanderName = "Block6Cmdr";
                s.CurrentSystem = "Sol";
                s.StarPos = [0, 0, 0];
            });
            using var b6InaraClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(5));
            var b6Inara = new InaraSyncClient(b6InaraClient, cfg, watcher, () => false, () => CancellationToken.None);
            using var engArrDoc = JsonDocument.Parse("""{"event":"EngineerProgress","Engineers":[{"Engineer":"Felicity Farseer","Rank":5,"Progress":"Unlocked"},{"Engineer":"Elvira Martuuk","Rank":3,"Progress":"Unlocked"}]}""");
            b6Inara.EnqueueEvents(new GameJournalEvent("EngineerProgress", DateTimeOffset.UtcNow, engArrDoc.RootElement.Clone()), watcher.State);
            await b6Inara.FlushQueueAsync(cfg.Current, watcher.State, CancellationToken.None);
            using var parsedInara = JsonDocument.Parse(b6InaraEngBody);
            var evs = parsedInara.RootElement.GetProperty("events");
            Assert(evs.GetArrayLength() == 2 &&
                   evs[0].GetProperty("eventName").GetString() == "setCommanderRankEngineer" &&
                   evs[0].GetProperty("eventData").ValueKind == JsonValueKind.Object &&
                   evs[1].GetProperty("eventData").ValueKind == JsonValueKind.Object,
                $"Inara setCommanderRankEngineer must emit one object event per engineer, got '{b6InaraEngBody}'.");
            cfg.Current.EnableInaraSync = false;
            cfg.Current.InaraApiKey = "";
        }

        // 8b. EDSM QuerySystemSummaryAsync hideLocation omits distance from current system & FetchSystemIntelAsync skips get-comment under Streamer Privacy
        int b6EdsmCommentCalls = 0;
        int b6EdsmAnyCalls = 0;
        int b6InaraAnyCalls = 0;
        using (var b6PrivHttp = new MockHttpScope(req =>
        {
            string url = req.RequestUri?.AbsoluteUri ?? "";
            if (url.Contains("edsm.net", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref b6EdsmAnyCalls);
                if (url.Contains("get-comment", StringComparison.OrdinalIgnoreCase))
                    Interlocked.Increment(ref b6EdsmCommentCalls);
                if (url.Contains("/api-v1/system", StringComparison.OrdinalIgnoreCase))
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"name":"Sol","coords":{"x":0,"y":0,"z":0}}""", Encoding.UTF8, "application/json")
                    };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"traffic":{"day":5,"week":20},"deaths":{"day":1,"week":2}}""", Encoding.UTF8, "application/json")
                };
            }
            if (url.Contains("inara.cz", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref b6InaraAnyCalls);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }))
        {
            cfg.Current.EnableEdsmSync = true;
            cfg.Current.EdsmApiKey = "test-edsm-key";
            cfg.Current.EdsmCommanderName = "SecretCmdr";
            cfg.Current.EnableInaraSync = true;
            cfg.Current.StreamerPrivacyEnabled = true;
            cfg.Current.StreamerPrivacyScope = "global";
            cfg.Current.StreamerPrivacyHideLocation = true;
            cfg.Current.StreamerPrivacyHideTargetsAndCmdr = true;
            watcher.ApplyCapiEnrichment(s =>
            {
                s.CommanderName = "SecretCmdr";
                s.CurrentSystem = "SecretOriginSys";
                s.StarPos = [100, 200, 300];
            });
            var b6PrivHub = new GameEventHub();
            using var b6Comm = new CommunitySyncService(cfg, watcher, b6PrivHub);
            string maskedSummary = await b6Comm.QueryEdsmSystemSummaryAsync("Sol", hideLocation: true);
            Assert(!maskedSummary.Contains("SecretOriginSys", StringComparison.OrdinalIgnoreCase) &&
                   !maskedSummary.Contains("Distance from", StringComparison.OrdinalIgnoreCase) &&
                   !maskedSummary.Contains("Distancia desde", StringComparison.OrdinalIgnoreCase),
                $"QueryEdsmSystemSummaryAsync(hideLocation: true) must omit origin system and distance, got '{maskedSummary}'.");
            _ = await b6Comm.FetchEdsmSystemIntelAsync("Sol");
            Assert(Volatile.Read(ref b6EdsmCommentCalls) == 0,
                "EDSM FetchSystemIntelAsync must skip authenticated get-comment under Streamer Privacy.");
            int preSelfEdsm = Volatile.Read(ref b6EdsmAnyCalls);
            Assert(await b6Comm.FetchEdsmDiscoveryAndFactionsAsync("SecretOriginSys") is null &&
                   Volatile.Read(ref b6EdsmAnyCalls) == preSelfEdsm,
                "CommunitySyncService.FetchEdsmDiscoveryAndFactionsAsync must pause for current system under Streamer Privacy.");
            var (selfInaraOk, _, _) = await b6Comm.FetchInaraCommanderProfileAsync();
            Assert(!selfInaraOk && Volatile.Read(ref b6InaraAnyCalls) == 0,
                "CommunitySyncService.FetchInaraCommanderProfileAsync must pause for own profile under Streamer Privacy.");
            cfg.Current.EnableEdsmSync = false;
            cfg.Current.EdsmApiKey = "";
            cfg.Current.EnableInaraSync = false;
            cfg.Current.StreamerPrivacyEnabled = false;
        }

        // 8c. SpanshSystemDataService.HasPlanetaryRing excludes asteroid belts
        using (var beltJson = JsonDocument.Parse("""[{"name":"Star A Belt","type":"Metallic"}]"""))
        using (var ringJson = JsonDocument.Parse("""[{"name":"Planet A Ring","type":"Icy"}]"""))
        {
            Assert(!SpanshSystemDataService.HasPlanetaryRing([beltJson.RootElement[0]]),
                "HasPlanetaryRing must return false for asteroid belts.");
            Assert(SpanshSystemDataService.HasPlanetaryRing([ringJson.RootElement[0]]),
                "HasPlanetaryRing must return true for planetary rings.");
        }

        // 8d. EliteBgsWatchlistService & EdastroCanonnService purge stale ShipState on toggle-off
        {
            cfg.Current.EnableEliteBgsWatchlist = true;
            cfg.Current.EnableEdastroDssa = true;
            cfg.Current.StreamerPrivacyEnabled = false;
            watcher.ApplyCapiEnrichment(s =>
            {
                s.WatchedBgsFactions = [new EliteBgsFactionWatchItem { FactionName = "Test Fac", SystemName = "Sol", InfluencePercent = 50.0, State = "Boom" }];
                s.NearestDssaCarriers = [new DssaCarrierItem("Q1A-2B3", "Alpha", "Sol", "Inner Orion Spur", "Operational", 0, 0, 0, 0)];
            });
            var purgeHub = new GameEventHub();
            using var b6BgsPurge = new EliteBgsWatchlistService(cfg, watcher, autoStart: false);
            using var b6DssaPurge = new EdastroCanonnService(cfg, watcher, purgeHub);
            cfg.Current.EnableEliteBgsWatchlist = false;
            cfg.Current.EnableEdastroDssa = false;
            cfg.Save();
            Assert(watcher.State.WatchedBgsFactions.Count == 0 && watcher.State.NearestDssaCarriers.Count == 0,
                "Disabling EliteBGS/DSSA must immediately clear stale ShipState entries.");
        }

        // 8e. MobilePushNotificationService resets low-tritium hysteresis on Carrier.Id change and masks blank system with 'Unknown'
        var b6PushBodies = new List<string>();
        using (var b6PushHttp = new MockHttpScope(req =>
        {
            b6PushBodies.Add(req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "");
            return new HttpResponseMessage(HttpStatusCode.OK);
        }))
        {
            cfg.Current.EnableMobilePush = true;
            cfg.Current.PushOnCarrierLowTritium = true;
            cfg.Current.PushCarrierTritiumThreshold = 200;
            cfg.Current.PushNtfyUrl = "https://ntfy.sh/hudnopy_b6_test";
            cfg.Current.StreamerPrivacyEnabled = false;
            var pushHub = new GameEventHub();
            using var b6PushSvc = new MobilePushNotificationService(cfg, watcher, pushHub);
            watcher.ApplyCapiEnrichment(s => s.Carrier = new CarrierState { Id = 1001, Name = "Carrier One", Callsign = "AAA-111", System = "", Fuel = 100 });
            await Task.Delay(80);
            watcher.ApplyCapiEnrichment(s => s.Carrier = new CarrierState { Id = 2002, Name = "Carrier Two", Callsign = "BBB-222", System = "Colonia", Fuel = 100 });
            await Task.Delay(80);
            Assert(b6PushBodies.Count == 2 && b6PushBodies[0].Contains("in Unknown:", StringComparison.Ordinal),
                $"MobilePush must fire again when Carrier.Id changes and format blank system as 'Unknown' (count={b6PushBodies.Count}, first='{b6PushBodies.FirstOrDefault()}').");
            cfg.Current.EnableMobilePush = false;
            cfg.Current.PushNtfyUrl = "";
        }

        // 8f. EdastroCanonnService allows retry after transient HTTP 500
        int b6CanonnAttempts = 0;
        using (var b6CanonnRetryHttp = new MockHttpScope(_ =>
        {
            int attempt = Interlocked.Increment(ref b6CanonnAttempts);
            return new HttpResponseMessage(attempt == 1 ? HttpStatusCode.InternalServerError : HttpStatusCode.OK);
        }))
        {
            var retryHub = new GameEventHub();
            cfg.Current.EnableCanonnUpload = true;
            cfg.Current.StreamerPrivacyEnabled = false;
            watcher.ApplyCapiEnrichment(s =>
            {
                s.CommanderName = "RetryCmdr";
                s.CurrentSystem = "Sol";
                s.SystemAddress = "10477373803";
                s.StarPos = [0, 0, 0];
            });
            using var b6RetrySvc = new EdastroCanonnService(cfg, watcher, retryHub);
            using var retryDoc = JsonDocument.Parse("""{"timestamp":"2026-12-27T12:00:00Z","event":"ScanOrganic","ScanType":"Analyse","Species":"Stratum Tectonicas"}""");
            var retryEvt = new GameJournalEvent("ScanOrganic", DateTimeOffset.Parse("2026-12-27T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture), retryDoc.RootElement.Clone(), IsHistorical: false);
            retryHub.Publish(retryEvt);
            await Task.Delay(120);
            retryHub.Publish(retryEvt);
            await Task.Delay(120);
            Assert(Volatile.Read(ref b6CanonnAttempts) == 2 && b6RetrySvc.CanonnUploadedCount == 1,
                $"EdastroCanonnService must release dedup key after HTTP 500 and succeed on retry (attempts={b6CanonnAttempts}, uploaded={b6RetrySvc.CanonnUploadedCount}).");
            cfg.Current.EnableCanonnUpload = false;
        }

        // 8g. SpanshFactionsDumpService.BoundedTimeoutStream leaveOpen preserves inner stream
        using (var innerMs = new MemoryStream([1, 2, 3, 4]))
        {
            using (var bounded = new SpanshFactionsDumpService.BoundedTimeoutStream(innerMs, 64, TimeSpan.Zero, CancellationToken.None, leaveOpen: true))
            {
                Span<byte> buf = stackalloc byte[2];
                Assert(bounded.Read(buf) == 2, "BoundedTimeoutStream must read initial bytes.");
            }
            Assert(innerMs.CanRead && innerMs.ReadByte() == 3,
                "BoundedTimeoutStream(leaveOpen: true) must leave inner stream open after disposal.");
        }
    }
}
