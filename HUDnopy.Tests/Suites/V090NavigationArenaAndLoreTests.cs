// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Tests/Suites/V090NavigationArenaAndLoreTests.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: v0.9.0 regression suites #77-#79: jump sandbox, quick-flip, pad guard, discovery cards, cadet tutor, CQC tracker, codex tracker, and lore radar.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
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
    private static async Task TestV090BlockEJumpSandboxQuickFlipAndPadGuardAsync()
    {
        using var tempScope = new TempTestDir("v090_be");
        string tempDir = tempScope.Path;
        var cfg = CreateIsolatedConfig(tempDir);
        cfg.Current.EnableAiCopilot = true;
        cfg.Current.AiActiveProvider = "gemini";
        cfg.Current.AiGeminiApiKey = "stub-key";
        cfg.Current.AiSpeakReplies = false;

        var stubAi = new StubAiProviderClient();
        await using var webScope = await TestWebServerScope.StartAsync(
            cfg,
            accessMode: "local",
            providerClient: stubAi);

        webScope.Stack.Watcher.ApplyCapiEnrichment(s =>
        {
            s.ShipType = "Anaconda";
            s.ShipTypeInternal = "anaconda";
            s.CargoCapacity = 128;
            s.CargoUsed = 28;
            s.UnladenMassTons = 450.0;
            s.MaxJumpRangeLy = 60.0;
            s.FuelMain = 32.0;
            s.FuelMax = 32.0;
            s.FuelReservoir = 1.0;
            s.FsdMaxFuelPerJumpTons = 8.0;
            s.FsdBoosterRangeBonusLy = 10.5;
            s.NavRoute =
            [
                new RouteWaypoint { Index = 0, StarSystem = "Sol", IsCurrentSystem = true, StepDistanceLy = 0 },
                new RouteWaypoint { Index = 1, StarSystem = "Alpha Centauri", IsCurrentSystem = false, StepDistanceLy = 52.0 }
            ];
            s.Market = new MarketSnapshot
            {
                StationName = "Jameson Memorial",
                Items =
                [
                    new MarketCommodityItem { Name = "tritium", DisplayName = "Tritium", BuyPrice = 30000, MeanPrice = 52000, Stock = 500 },
                    new MarketCommodityItem { Name = "water", DisplayName = "Water", BuyPrice = 490, MeanPrice = 500, Stock = 1000 }
                ]
            };
            s.DestinationSystem = "Procyon";
            s.DestinationName = "Davy Dock Outpost";
            s.AssignedLandingStation = "Davy Dock Outpost";
            s.AssignedLandingStationType = "Outpost";
            s.ActiveMissions =
            [
                new MissionItem { Name = "Cargo Delivery", DestinationSystem = "Luyten's Star", DestinationStation = "Ashby City Outpost" }
            ];
        });

        ShipState state = webScope.Stack.Watcher.State;

        // 1. E.1 Jump Range Sandbox
        var tel = ShipAutonomyService.BuildJumpSandboxTelemetry(state);
        var simLight = ShipAutonomyService.SimulateJumpSandbox(tel, simulatedCargoTons: 0, simulatedFuelTons: 16.0, boostMode: "none");
        var simHeavy = ShipAutonomyService.SimulateJumpSandbox(tel, simulatedCargoTons: 128, simulatedFuelTons: 32.0, boostMode: "none");
        var simBoosted = ShipAutonomyService.SimulateJumpSandbox(tel, simulatedCargoTons: 128, simulatedFuelTons: 32.0, boostMode: "fsd100");
        Assert(tel.CargoCapacityTons == 128 &&
               simLight.SingleJumpLy > simHeavy.SingleJumpLy &&
               simBoosted.SingleJumpLy > 80.0 &&
               simBoosted.ReachesNextRouteJump,
            $"Jump Sandbox mismatch: light={simLight.SingleJumpLy}, heavy={simHeavy.SingleJumpLy}, boosted={simBoosted.SingleJumpLy}");

        // 2. E.2 Station Quick-Flip Bargains + JSON *Display fields + Streamer Privacy redaction
        var qf = StationQuickFlipEvaluator.Evaluate(state, "en-GB");
        string qfJson = JsonSerializer.Serialize(qf, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert(qf.HasMarket && qf.FreeCargoTons == 100 && qf.BargainCount == 1 &&
               qf.Items[0].DisplayName == "Tritium" &&
               qf.Items[0].EstimatedLoadProfitCredits == 2_200_000 &&
               qf.Items[0].RecommendedMinDemand == 400 &&
               qfJson.Contains("\"buyPriceDisplay\":", StringComparison.Ordinal) &&
               qfJson.Contains("\"meanPriceDisplay\":", StringComparison.Ordinal) &&
               qfJson.Contains("\"discountDisplay\":", StringComparison.Ordinal) &&
               qfJson.Contains("\"profitDisplay\":", StringComparison.Ordinal),
            $"StationQuickFlip mismatch: {qf.Summary} (profit={qf.BestPotentialProfitCredits})");

        var qfPrivacy = StationQuickFlipEvaluator.Evaluate(state, "en-GB", hideSensitiveLocation: true);
        Assert(qfPrivacy.StationName == StreamerPrivacyService.RedactedTag &&
               !qfPrivacy.Summary.Contains("Jameson Memorial", StringComparison.Ordinal),
            $"StationQuickFlip privacy redaction failed: station='{qfPrivacy.StationName}', summary='{qfPrivacy.Summary}'");

        webScope.Stack.Config.Current.StreamerPrivacyEnabled = true;
        webScope.Stack.Config.Current.StreamerPrivacyScope = "global";
        webScope.Stack.Config.Current.StreamerPrivacyHideLocation = true;
        try
        {
            var webPrivacySvc = new StreamerPrivacyService(webScope.Stack.Config);
            var maskedState = webPrivacySvc.CreateSanitizedSnapshot(state, "web");
            Assert(maskedState.Market.StationName == StreamerPrivacyService.RedactedTag,
                $"StreamerPrivacyService.CreateSanitizedSnapshot must redact Market.StationName, got '{maskedState.Market.StationName}'.");
        }
        finally
        {
            webScope.Stack.Config.Current.StreamerPrivacyEnabled = false;
        }

        // 3. E.3 Pad Size Guard (including SCO catalog checks, CraterOutpost=L, Imperial Cutter=L, bounded stackalloc, Spansh Outpost station lookup, and privacy redaction)
        Assert(ShipPadSizeCatalog.ResolveShipPadSize("mandalay") == "M" &&
               ShipPadSizeCatalog.ResolveShipPadSize("cobramkv") == "S" &&
               ShipPadSizeCatalog.ResolveShipPadSize("Cobra-Mk.V") == "S" &&
               ShipPadSizeCatalog.ResolveShipPadSize("panthermkii") == "L" &&
               ShipPadSizeCatalog.ResolveShipPadSize("anaconda") == "L" &&
               ShipPadSizeCatalog.ResolveShipPadSize("Imperial Cutter") == "L" &&
               ShipPadSizeCatalog.ResolveShipPadSize(new string('x', 512)) == "?" &&
               ShipPadSizeCatalog.InferStationMaxPadSize("CraterOutpost") == "L" &&
               ShipPadSizeCatalog.InferStationMaxPadSize("Outpost") == "M",
            "ShipPadSizeCatalog SCO/pad/cutter/length mapping mismatch.");

        var padSnap = PadSizeGuardEvaluator.Evaluate(state, "en-GB");
        Assert(padSnap.ShipPadSize == "L" && padSnap.HasConflicts && padSnap.ConflictCount == 2,
            $"PadSizeGuard expected 2 conflicts for L ship at Outposts, got {padSnap.ConflictCount}: {padSnap.Summary}");

        // Mission station without literal "outpost" in name must still be flagged via SpanshSystemSnapshot station type
        var spanshWithHutton = new SpanshSystemSnapshot
        {
            Name = "Alpha Centauri",
            Stations =
            [
                new SpanshStationSummary("Hutton Orbital", "Outpost", "Eden", 6_784_404, "Alpha Centauri For The Mug")
            ]
        };
        var huttonState = state.Snapshot();
        huttonState.DestinationName = "";
        huttonState.AssignedLandingStation = "";
        huttonState.AssignedLandingStationType = "";
        huttonState.ActiveMissions =
        [
            new MissionItem { Name = "Special Delivery", DestinationSystem = "Alpha Centauri", DestinationStation = "Hutton Orbital" }
        ];
        var padSpansh = PadSizeGuardEvaluator.Evaluate(huttonState, "en-GB", spanshWithHutton, hideSensitiveLocation: true);
        Assert(padSpansh.HasConflicts && padSpansh.ConflictCount == 1 &&
               padSpansh.Conflicts[0].TargetStation == StreamerPrivacyService.RedactedTag &&
               padSpansh.Conflicts[0].TargetSystem == StreamerPrivacyService.RedactedTag &&
               !padSpansh.Summary.Contains("Hutton Orbital", StringComparison.Ordinal),
            $"PadSizeGuard must flag Spansh-resolved Outpost 'Hutton Orbital' and honor privacy redaction, got count={padSpansh.ConflictCount}, summary='{padSpansh.Summary}'.");

        // 4. Zero-LLM COVAS queries
        var (okSb, repSb) = await webScope.Stack.Ai.AskAsync("jump sandbox", speakOverride: false);
        var (okQf, repQf) = await webScope.Stack.Ai.AskAsync("quick flip", speakOverride: false);
        var (okPad, repPad) = await webScope.Stack.Ai.AskAsync("pad size", speakOverride: false);
        Assert(okSb && repSb.Contains("Jump Sandbox:", StringComparison.Ordinal) &&
               okQf && repQf.Contains("2,200,000 CR", StringComparison.Ordinal) &&
               okPad && repPad.Contains("incompatible", StringComparison.OrdinalIgnoreCase) &&
               stubAi.TextCalls.Count == 0,
            $"Zero-LLM Block E queries failed (llmCalls={stubAi.TextCalls.Count}): sb='{repSb}', qf='{repQf}', pad='{repPad}'");
    }

    private static async Task TestV090BlockFDiscoveryCardsCadetTutorAndCqcAsync()
    {
        using var tempScope = new TempTestDir("v090_bf");
        string tempDir = tempScope.Path;
        string journalDir = Path.Combine(tempDir, "journals");
        string shotsDir = Path.Combine(tempDir, "shots");
        string shotsOutDir = Path.Combine(tempDir, "shots-out");
        string cmdrAlphaDir = Path.Combine(tempDir, "cmdr-alpha");
        string cmdrBetaDir = Path.Combine(tempDir, "cmdr-beta");
        Directory.CreateDirectory(journalDir);
        Directory.CreateDirectory(shotsDir);
        Directory.CreateDirectory(shotsOutDir);
        Directory.CreateDirectory(cmdrAlphaDir);
        Directory.CreateDirectory(cmdrBetaDir);

        // Synthetic 320x240 PNG source screenshot
        string srcShotPath = Path.Combine(shotsDir, "Screenshot_0001.png");
        {
            byte[] pixels = new byte[320 * 240 * 4];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = 28;
                pixels[i + 1] = 48;
                pixels[i + 2] = 74;
                pixels[i + 3] = 255;
            }
            var bmp = System.Windows.Media.Imaging.BitmapSource.Create(
                320, 240, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, 320 * 4);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using var fs = File.Create(srcShotPath);
            enc.Save(fs);
        }

        // Archived CQC ZIP log for CMDR F800222
        string archiveDir = Path.Combine(journalDir, "Archive");
        Directory.CreateDirectory(archiveDir);
        using (var zip = System.IO.Compression.ZipFile.Open(Path.Combine(archiveDir, "HUDnopy-Journals-2025-03.zip"), System.IO.Compression.ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("Journal.2025-03-11T140000.01.log");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.WriteLine("""{"timestamp":"2025-03-11T14:00:00Z","event":"Fileheader","part":1,"language":"English/UK"}""");
            writer.WriteLine("""{"timestamp":"2025-03-11T14:00:01Z","event":"Commander","FID":"F800222","Name":"Valkyrie"}""");
            writer.WriteLine("""{"timestamp":"2025-03-11T14:15:00Z","event":"Rank","CQC":5}""");
            writer.WriteLine("""{"timestamp":"2025-03-11T14:15:01Z","event":"Progress","CQC":42}""");
            writer.WriteLine("""{"timestamp":"2025-03-11T14:15:02Z","event":"Statistics","CQC":{"CQC_Credits_Earned":1250000,"CQC_Time_Played":3660,"CQC_KD":2.15,"CQC_Kills":140,"CQC_WL":1.80}}""");
        }

        var cfg = CreateIsolatedConfig(tempDir);
        cfg.Current.JournalFolderPath = journalDir;
        cfg.Current.ScreenshotSourceFolder = shotsDir;
        cfg.Current.ScreenshotOutputFolder = shotsOutDir;
        cfg.Current.EnableAiCopilot = true;
        cfg.Current.AiActiveProvider = "gemini";
        cfg.Current.AiGeminiApiKey = "stub-key";
        cfg.Current.AiSpeakReplies = false;
        cfg.Current.EnableCadetTutorMode = true;

        var stubAi = new StubAiProviderClient();
        ScreenshotManagerService? shotsSvc = null;
        CadetTutorService? cadetSvc = null;
        CqcTrackerService? cqcSvc = null;
        CadetMilestoneTip? lastTip = null;

        await using var webScope = await TestWebServerScope.StartAsync(
            cfg,
            accessMode: "local",
            providerClient: stubAi,
            attachWithStack: (stack, srv) =>
            {
                shotsSvc = new ScreenshotManagerService(
                    stack.Config, stack.Watcher, stack.Hub,
                    new HUDnopy.UI.WpfScreenshotImageConverter(), null, new HUDnopy.UI.WpfDiscoveryCardRenderer());
                cadetSvc = new CadetTutorService(stack.Config, stack.Watcher, stack.Hub, cmdrAlphaDir);
                cqcSvc = new CqcTrackerService(cmdrAlphaDir, stack.Watcher, stack.Hub, () => "en-GB");
                cadetSvc.TipTriggered += tip => lastTip = tip;
                stack.Ai.CadetTutor = cadetSvc;
                stack.Ai.CqcTracker = cqcSvc;
                srv.ScreenshotManager = shotsSvc;
                srv.CadetTutor = cadetSvc;
                srv.CqcTracker = cqcSvc;
            });

        try
        {
            Assert(shotsSvc is not null && cadetSvc is not null && cqcSvc is not null, "Block F services failed to initialize.");

            webScope.Stack.Watcher.ApplyCapiEnrichment(s =>
            {
                s.CommanderFid = "F800222";
                s.CommanderName = "Valkyrie";
                s.ShipName = "Starborn";
                s.ShipType = "Mandalay";
                s.CurrentSystem = "Colonia";
                s.BodyName = "Colonia 2 a";
                s.Gravity = 1.42;
                s.StarPos = [-9530.5, -910.28, 19808.12];
            });

            // 1. F.1 Discovery Card PNG generation via WPF compositor + GET /api/screenshots/discovery-card/latest
            using (var postCard = new HttpRequestMessage(HttpMethod.Post, $"{webScope.BaseUrl}/api/screenshots/discovery-card"))
            {
                postCard.Headers.Add("Origin", webScope.BaseUrl);
                postCard.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                using var res = await webScope.Http.SendAsync(postCard);
                Assert(res.StatusCode == HttpStatusCode.OK && File.Exists(shotsSvc!.LastDiscoveryCardPath),
                    $"POST /api/screenshots/discovery-card failed: {res.StatusCode}");
            }

            using (var pngResp = await webScope.Http.GetAsync($"{webScope.BaseUrl}/api/screenshots/discovery-card/latest"))
            {
                byte[] bytes = await pngResp.Content.ReadAsByteArrayAsync();
                Assert(pngResp.StatusCode == HttpStatusCode.OK &&
                       pngResp.Content.Headers.ContentType?.MediaType == "image/png" &&
                       bytes.Length > 1000 &&
                       bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47,
                    $"GET /api/screenshots/discovery-card/latest invalid PNG response ({pngResp.StatusCode}, len={bytes.Length}).");
            }

            // 2. F.2 Cadet Tutor Mode (Zero-LLM once per milestone + CMDR isolation + reset)
            PublishTestJournalEvent(webScope.Stack.Hub, "FuelScoop", DateTimeOffset.UtcNow, """{"Scooped":2.4,"Total":16.0}""");
            Assert(lastTip is not null && lastTip.MilestoneId == "first-fuel-scoop" &&
                   cadetSvc!.GetSnapshot("en-GB").CompletedCount == 1,
                $"CadetTutor first milestone trigger failed: count={cadetSvc!.GetSnapshot().CompletedCount}");

            // Repeat FuelScoop must not duplicate
            lastTip = null;
            PublishTestJournalEvent(webScope.Stack.Hub, "FuelScoop", DateTimeOffset.UtcNow.AddSeconds(5), """{"Scooped":1.2,"Total":17.2}""");
            Assert(lastTip is null && cadetSvc.GetSnapshot().CompletedCount == 1, "CadetTutor must fire only once per milestone.");

            cadetSvc.SwitchCommanderDirectory(cmdrBetaDir, isInitialAdoption: false);
            Assert(cadetSvc.GetSnapshot().CompletedCount == 0, "CadetTutor must isolate milestones per commander.");
            cadetSvc.SwitchCommanderDirectory(cmdrAlphaDir, isInitialAdoption: false);
            Assert(cadetSvc.GetSnapshot().CompletedCount == 1, "CadetTutor must retain Alpha commander milestones.");

            // Null JSON lists + non-object/non-numeric journal events + throwing subscriber + FR/DE/RU/PT localization completeness
            string corruptCadetDir = Path.Combine(tempDir, "cadet-corrupt");
            Directory.CreateDirectory(corruptCadetDir);
            File.WriteAllText(Path.Combine(corruptCadetDir, CadetTutorService.FileName), """{"CompletedIds":null,"RecentTips":null}""");
            var isolatedHub = new GameEventHub();
            using (var corruptCadetSvc = new CadetTutorService(webScope.Stack.Config, webScope.Stack.Watcher, isolatedHub, corruptCadetDir))
            {
                Assert(corruptCadetSvc.GetSnapshot().CompletedCount == 0, "CadetTutor must tolerate null JSON arrays cleanly.");
                PublishTestJournalEvent(isolatedHub, "ShieldState", DateTimeOffset.UtcNow, "null");
                PublishTestJournalEvent(isolatedHub, "ApproachBody", DateTimeOffset.UtcNow, """{"SurfaceGravity":"bad"}""");

                Action<CadetMilestoneTip> throwingTipSub = _ => throw new InvalidOperationException("Boom");
                corruptCadetSvc.TipTriggered += throwingTipSub;
                try
                {
                    PublishTestJournalEvent(isolatedHub, "HeatWarning", DateTimeOffset.UtcNow, "{}");
                    Assert(corruptCadetSvc.GetSnapshot().CompletedCount == 1,
                        "CadetTutor must complete milestone even when a TipTriggered subscriber throws.");
                }
                finally
                {
                    corruptCadetSvc.TipTriggered -= throwingTipSub;
                }

                string enHeatTitle = corruptCadetSvc.GetSnapshot("en-GB").RecentTips.First(t => t.MilestoneId == "first-overheat").Title;
                foreach (string lang in new[] { "fr-FR", "de-DE", "ru-RU", "pt-BR" })
                {
                    string localizedTitle = corruptCadetSvc.GetSnapshot(lang).RecentTips.First(t => t.MilestoneId == "first-overheat").Title;
                    Assert(!string.Equals(localizedTitle, enHeatTitle, StringComparison.Ordinal),
                        $"CadetTutor milestone 'first-overheat' must be localized in '{lang}' instead of falling back to English ('{localizedTitle}').");
                }
                corruptCadetSvc.ResetMilestones();
            }

            // 3. F.3 CQC Tracker (historical ZIP audit + live CQC kills/streak + manual match REST)
            var cqcAudit = await cqcSvc!.AuditHistoricalCqcAsync(journalDir, "F800222");
            Assert(cqcAudit.RankLevel == 5 && cqcAudit.RankName == "Champion" &&
                   cqcAudit.RankProgressPercent == 42 &&
                   cqcAudit.TotalKills == 140 && cqcAudit.CreditsEarned == 1250000 &&
                   Math.Abs(cqcAudit.KdRatio - 2.15) < 0.01,
                $"CQC historical ZIP audit mismatch: {cqcAudit.Summary}");

            // Promotion followed by Progress=0 must reset rank progress instead of leaving pre-promotion % stuck
            string cqcPromoDir = Path.Combine(tempDir, "cqc-promo-journals");
            Directory.CreateDirectory(cqcPromoDir);
            File.WriteAllLines(Path.Combine(cqcPromoDir, "Journal.2026-12-10T100000.01.log"),
            [
                """{"timestamp":"2026-12-10T10:00:00Z","event":"Fileheader","part":1,"language":"English/UK"}""",
                """{"timestamp":"2026-12-10T10:00:01Z","event":"Commander","FID":"F800222","Name":"Valkyrie"}""",
                """{"timestamp":"2026-12-10T10:05:00Z","event":"Progress","CQC":95}""",
                """{"timestamp":"2026-12-10T10:10:00Z","event":"Promotion","CQC":6}""",
                """{"timestamp":"2026-12-10T10:10:01Z","event":"Progress","CQC":0}"""
            ]);
            using (var cqcPromoSvc = new CqcTrackerService(Path.Combine(tempDir, "cqc-promo-store"), webScope.Stack.Watcher, webScope.Stack.Hub, () => "en-GB"))
            {
                var promoSnap = await cqcPromoSvc.AuditHistoricalCqcAsync(cqcPromoDir, "F800222");
                Assert(promoSnap.RankLevel == 6 && promoSnap.RankProgressPercent == 0,
                    $"CQC audit must accept 0% progress after Promotion, got rank={promoSnap.RankLevel}, progress={promoSnap.RankProgressPercent}%.");
            }

            PublishTestJournalEvent(webScope.Stack.Hub, "LoadGame", DateTimeOffset.UtcNow, """{"GameMode":"CQC"}""");
            PublishTestJournalEvent(webScope.Stack.Hub, "PVPKill", DateTimeOffset.UtcNow.AddSeconds(2), """{"Victim":"Rival1"}""");
            PublishTestJournalEvent(webScope.Stack.Hub, "PVPKill", DateTimeOffset.UtcNow.AddSeconds(4), """{"Victim":"Rival2"}""");
            var cqcLive = cqcSvc.GetSnapshot("en-GB");
            Assert(cqcLive.InCqcSessionNow && cqcLive.SessionKills == 2 &&
                   cqcLive.CurrentKillStreak == 2 && cqcLive.BestKillStreak == 2 && cqcLive.TotalKills == 142,
                $"Live CQC session streak mismatch: {cqcLive.Summary}");

            using (var postMatch = new HttpRequestMessage(HttpMethod.Post, $"{webScope.BaseUrl}/api/cqc/match"))
            {
                postMatch.Headers.Add("Origin", webScope.BaseUrl);
                postMatch.Content = new StringContent("""{"mode":"Deathmatch","map":"Elevate","kills":7,"deaths":1,"won":true}""", Encoding.UTF8, "application/json");
                using var res = await webScope.Http.SendAsync(postMatch);
                Assert(res.StatusCode == HttpStatusCode.OK && cqcSvc.GetSnapshot().RecentMatches.Count == 1,
                    $"POST /api/cqc/match failed ({res.StatusCode}).");
            }

            // 4. Zero-LLM COVAS queries
            var (okCadet, repCadet) = await webScope.Stack.Ai.AskAsync("cadet mode", speakOverride: false);
            var (okCqc, repCqc) = await webScope.Stack.Ai.AskAsync("cqc", speakOverride: false);
            Assert(okCadet && repCadet.Contains("1/16", StringComparison.Ordinal) &&
                   okCqc && repCqc.Contains("Champion", StringComparison.Ordinal) &&
                   stubAi.TextCalls.Count == 0,
                $"Zero-LLM Block F queries failed (llmCalls={stubAi.TextCalls.Count}): cadet='{repCadet}', cqc='{repCqc}'");
        }
        finally
        {
            shotsSvc?.Dispose();
            cadetSvc?.Dispose();
            cqcSvc?.Dispose();
        }
    }

    private static async Task TestV090BlockGCodexTrackerAndLoreRadarAsync()
    {
        Assert(GalacticCodexCatalog.All42Regions.Length == 42,
            $"GalacticCodexCatalog must list all 42 regions (got {GalacticCodexCatalog.All42Regions.Length}).");

        using var tempScope = new TempTestDir("v090_block_g");
        string tempDir = tempScope.Path;
        string journalDir = Path.Combine(tempDir, "Journals");
        string archiveDir = Path.Combine(journalDir, "Archive");
        string cmdrAlphaDir = Path.Combine(tempDir, "cmdr-alpha");
        string cmdrBetaDir = Path.Combine(tempDir, "cmdr-beta");
        Directory.CreateDirectory(archiveDir);
        Directory.CreateDirectory(cmdrAlphaDir);
        Directory.CreateDirectory(cmdrBetaDir);

        using (var zipAlpha = ZipFile.Open(Path.Combine(archiveDir, "HUDnopy-Journals-2025-04.zip"), ZipArchiveMode.Create))
        {
            var e = zipAlpha.CreateEntry("Journal.2025-04-10T100000.01.log");
            using var w = new StreamWriter(e.Open(), Encoding.UTF8);
            w.WriteLine("""{"timestamp":"2025-04-10T10:00:00Z","event":"Fileheader","part":1,"language":"English/UK"}""");
            w.WriteLine("""{"timestamp":"2025-04-10T10:00:01Z","event":"Commander","FID":"F900111","Name":"Astrid"}""");
            w.WriteLine("""{"timestamp":"2025-04-10T10:10:00Z","event":"CodexEntry","Region":"Odin's Hold","Category":"Cloud","Name":"Proto-Lagrange Cloud","System":"Odin Alpha"}""");
            w.WriteLine("""{"timestamp":"2025-04-10T10:20:00Z","event":"CodexEntry","Region_Localised":"Odin's Hold","Category_Localised":"Biology","Name_Localised":"Stratum Tectonicas","System":"Odin Beta"}""");
        }

        // Unrelated CMDR archive entry that must be filtered out
        using (var zipOther = ZipFile.Open(Path.Combine(archiveDir, "HUDnopy-Journals-2025-05.zip"), ZipArchiveMode.Create))
        {
            var e = zipOther.CreateEntry("Journal.2025-05-01T090000.01.log");
            using var w = new StreamWriter(e.Open(), Encoding.UTF8);
            w.WriteLine("""{"timestamp":"2025-05-01T09:00:00Z","event":"Fileheader","part":1,"language":"English/UK"}""");
            w.WriteLine("""{"timestamp":"2025-05-01T09:00:01Z","event":"Commander","FID":"F999999","Name":"OtherCmdr"}""");
            w.WriteLine("""{"timestamp":"2025-05-01T09:05:00Z","event":"CodexEntry","Region":"Beagle Point","Category":"Biology","Name":"Other Biology","System":"Beagle"}""");
        }

        var cfg = CreateIsolatedConfig(tempDir);
        cfg.Current.JournalFolderPath = journalDir;
        cfg.Current.EnableAiCopilot = true;
        cfg.Current.AiActiveProvider = "gemini";
        cfg.Current.AiGeminiApiKey = "stub-key";
        cfg.Current.AiSpeakReplies = false;

        var stubAi = new StubAiProviderClient();
        CodexTrackerService? codexSvc = null;
        LoreRadarService? loreSvc = null;
        var nearbyHits = new List<LoreLandmarkRow>();

        await using var webScope = await TestWebServerScope.StartAsync(
            cfg,
            accessMode: "local",
            providerClient: stubAi,
            attachWithStack: (stack, srv) =>
            {
                codexSvc = new CodexTrackerService(cmdrAlphaDir, stack.Watcher, stack.Hub, () => "en-GB");
                loreSvc = new LoreRadarService(cmdrAlphaDir, stack.Watcher, stack.Hub, () => "en-GB");
                loreSvc.NearbyLoreDetected += hit => nearbyHits.Add(hit);
                stack.Ai.CodexTracker = codexSvc;
                stack.Ai.LoreRadar = loreSvc;
                srv.CodexTracker = codexSvc;
                srv.LoreRadar = loreSvc;
            });

        try
        {
            Assert(codexSvc is not null && loreSvc is not null, "Block G services failed to initialize.");

            webScope.Stack.Watcher.ApplyCapiEnrichment(s =>
            {
                s.CommanderFid = "F900111";
                s.CommanderName = "Astrid";
                s.CurrentSystem = "Sol";
                s.StarPos = [0.0, 0.0, 0.0];
            });

            // 1. G.1 Codex ZIP historical scan via REST + 42 regions progress
            using (var postScan = new HttpRequestMessage(HttpMethod.Post, $"{webScope.BaseUrl}/api/exploration/codex-scan"))
            {
                postScan.Headers.Add("Origin", webScope.BaseUrl);
                postScan.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                using var res = await webScope.Http.SendAsync(postScan);
                var codexAfterZip = codexSvc!.GetSnapshot(false, "en-GB");
                Assert(res.StatusCode == HttpStatusCode.OK &&
                       codexAfterZip.TotalDiscoveredEntries == 2 &&
                       codexAfterZip.RegionsVisitedCount == 1 &&
                       codexAfterZip.Regions.Count == 42 &&
                       codexAfterZip.HistoricalFilesScanned == 1,
                    $"Codex ZIP scan failed ({res.StatusCode}, total={codexAfterZip.TotalDiscoveredEntries}, files={codexAfterZip.HistoricalFilesScanned}).");
            }

            // Official Frontier Codex region ID mapping + all 15 exobiology genera + Achlys distinct system
            Assert(GalacticCodexCatalog.NormalizeRegionName("$Codex_RegionName_1;") == "Galactic Centre" &&
                   GalacticCodexCatalog.NormalizeRegionName("$Codex_RegionName_18;") == "Inner Orion Spur" &&
                   GalacticCodexCatalog.NormalizeRegionName("$Codex_RegionName_25;") == "Hieronymus Delta" &&
                   GalacticCodexCatalog.NormalizeRegionName("$Codex_RegionName_42;") == "The Void",
                "GalacticCodexCatalog $Codex_RegionName_N; mapping mismatch.");

            var bioKeywords = GalacticCodexCatalog.CoreChecklist.First(static b => b.Key == "bio").Keywords;
            Assert(ExobiologyVisualGuideCatalog.All.All(g => bioKeywords.Any(k => g.GenusKey.Contains(k, StringComparison.OrdinalIgnoreCase))),
                "GalacticCodexCatalog CoreChecklist['bio'] must cover all 15 Odyssey exobiology genera.");

            var achlys = LoreRadarCatalog.Sites.First(static s => s.Id == "gen-achilles");
            var epimetheus = LoreRadarCatalog.Sites.First(static s => s.Id == "gen-epimetheus");
            Assert(achlys.SystemName == "HIP 114458" && epimetheus.SystemName == "HR 2351" &&
                   !string.Equals(achlys.SystemName, epimetheus.SystemName, StringComparison.OrdinalIgnoreCase),
                $"LoreRadarCatalog Achlys/Epimetheus mismatch: achlys={achlys.SystemName}, epimetheus={epimetheus.SystemName}");

            // Live CodexEntry ingestion in Inner Orion Spur ($Codex_RegionName_18;) + StarPos region inference
            PublishTestJournalEvent(
                webScope.Stack.Hub,
                "CodexEntry",
                DateTimeOffset.UtcNow,
                """{"Region":"$Codex_RegionName_18;","Category":"Geological","Name":"Silicate Magma","System":"Sol"}""");
            var codexLive = codexSvc!.GetSnapshot(false, "en-GB");
            Assert(codexLive.CurrentRegion == "Inner Orion Spur" &&
                   codexLive.TotalDiscoveredEntries == 3 &&
                   codexLive.RegionsVisitedCount == 2,
                $"Codex live update mismatch: {codexLive.Summary}");

            // 2. G.2 Nearby Lore Radar (<50 LY proximity detection + manual REST toggle + auto-visit on Location)
            webScope.Stack.Watcher.ApplyCapiEnrichment(s =>
            {
                s.CurrentSystem = "Sol";
                s.StarPos = [-10.0, -20.0, -45.0]; // ~7.5 LY from Lycaon (-13.19, -22.28, -51.41)
            });
            PublishTestJournalEvent(
                webScope.Stack.Hub,
                "FSDJump",
                DateTimeOffset.UtcNow,
                """{"StarSystem":"Near Lycaon","StarPos":[-10.0,-20.0,-45.0]}""");

            var loreNear = loreSvc!.GetSnapshot(false, "en-GB");
            Assert(nearbyHits.Any(h => h.Id == "gen-lycaon") &&
                   loreNear.NearbyUnvisitedCount >= 1 &&
                   !string.IsNullOrWhiteSpace(loreNear.AlertBanner),
                $"Lore Radar <50 LY alert failed (hits={nearbyHits.Count}, banner='{loreNear.AlertBanner}').");

            // Manual toggle via REST POST /api/exploration/lore-visited
            using (var postVis = new HttpRequestMessage(HttpMethod.Post, $"{webScope.BaseUrl}/api/exploration/lore-visited"))
            {
                postVis.Headers.Add("Origin", webScope.BaseUrl);
                postVis.Content = new StringContent("""{"id":"gen-lycaon","visited":true}""", Encoding.UTF8, "application/json");
                using var res = await webScope.Http.SendAsync(postVis);
                Assert(res.StatusCode == HttpStatusCode.OK && loreSvc.GetSnapshot().TotalVisitedCount == 1,
                    $"POST /api/exploration/lore-visited true failed: {res.StatusCode}");
            }

            // Un-mark, then test Location arrival auto-marking Alaunus (gen-lycaon)
            loreSvc.MarkVisited("gen-lycaon", visited: false);
            Assert(loreSvc.GetSnapshot().TotalVisitedCount == 0, "Failed resetting visited state for gen-lycaon.");
            PublishTestJournalEvent(
                webScope.Stack.Hub,
                "Location",
                DateTimeOffset.UtcNow.AddSeconds(5),
                """{"StarSystem":"Alaunus","StarPos":[-13.19,-22.28,-51.41]}""");
            Assert(loreSvc.GetSnapshot().TotalVisitedCount == 1,
                "Arrival at Alaunus did not auto-mark gen-lycaon visited.");

            // Streamer privacy redaction check
            var loreRedacted = loreSvc.GetSnapshot(hideSensitiveLocation: true, "en-GB");
            Assert(loreRedacted.NearestLandmarks.All(r => r.SystemName == StreamerPrivacyService.RedactedTag),
                "Streamer privacy failed to redact Lore Radar system names.");

            // CMDR FID isolation check
            codexSvc.SwitchCommanderDirectory(cmdrBetaDir, isInitialAdoption: false);
            loreSvc.SwitchCommanderDirectory(cmdrBetaDir, isInitialAdoption: false);
            Assert(codexSvc.GetSnapshot().TotalDiscoveredEntries == 0 && loreSvc.GetSnapshot().TotalVisitedCount == 0,
                "Block G failed CMDR FID isolation.");
            codexSvc.SwitchCommanderDirectory(cmdrAlphaDir, isInitialAdoption: false);
            loreSvc.SwitchCommanderDirectory(cmdrAlphaDir, isInitialAdoption: false);
            Assert(codexSvc.GetSnapshot().TotalDiscoveredEntries == 3 && loreSvc.GetSnapshot().TotalVisitedCount == 1,
                "Block G failed restoring Alpha commander state.");

            // 3. Zero-LLM COVAS queries
            var (okCodex, repCodex) = await webScope.Stack.Ai.AskAsync("codex", speakOverride: false);
            var (okLore, repLore) = await webScope.Stack.Ai.AskAsync("lore radar", speakOverride: false);
            Assert(okCodex && repCodex.Contains("42", StringComparison.Ordinal) &&
                   okLore && !string.IsNullOrWhiteSpace(repLore) &&
                   stubAi.TextCalls.Count == 0,
                $"Zero-LLM Block G queries failed (llmCalls={stubAi.TextCalls.Count}): codex='{repCodex}', lore='{repLore}'");
        }
        finally
        {
            codexSvc?.Dispose();
            loreSvc?.Dispose();
        }
    }
}
