// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Tests/Suites/V090TacticalAndSurvivalTests.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: v0.9.0 regression suites #73-#76: synthesis, notoriety, SLF crew, PWA/Red Shift/Layout editor, post-mortem, unlock roadmap, at-risk capital, AFK guardian, paint guard.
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
    private static async Task TestV090BlockASynthesisNotorietyAndSlfCrewAsync()
    {
        using var tempScope = new TempTestDir("v090_ba");
        string tempDir = tempScope.Path;
        string journalDir = Path.Combine(tempDir, "Journals");
        string archiveDir = Path.Combine(journalDir, "Archive");
        string cmdrAlphaDir = Path.Combine(tempDir, "cmdr-alpha");
        string cmdrBetaDir = Path.Combine(tempDir, "cmdr-beta");
        Directory.CreateDirectory(journalDir);
        Directory.CreateDirectory(archiveDir);
        Directory.CreateDirectory(cmdrAlphaDir);
        Directory.CreateDirectory(cmdrBetaDir);

        // Archived monthly ZIP with historical CrewHire + NpcCrewPaidWage
        string zipPath = Path.Combine(archiveDir, "HUDnopy-Journals-2025-02.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("Journal.2025-02-10T120000.01.log");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.WriteLine("""{"timestamp":"2025-02-10T12:00:00Z","event":"Fileheader","part":1,"language":"English/UK"}""");
            writer.WriteLine("""{"timestamp":"2025-02-10T12:00:01Z","event":"Commander","FID":"F900111","Name":"Deckard"}""");
            writer.WriteLine("""{"timestamp":"2025-02-10T12:00:10Z","event":"CrewHire","Name":"Kira Vance","CrewID":8801,"Faction":"Pilots Fed","Cost":150000,"CombatRank":4}""");
            writer.WriteLine("""{"timestamp":"2025-02-10T12:30:00Z","event":"NpcCrewPaidWage","NpcCrewName":"Kira Vance","NpcCrewId":8801,"Amount":450000}""");
        }

        // Recent loose journal with materials, Fighter Hangar loadout, StarPos far from Sol, and inactive/no-active SLF wage
        string recentLog = Path.Combine(journalDir, "Journal.2026-12-14T180000.01.log");
        File.WriteAllLines(recentLog, new[]
        {
            """{"timestamp":"2026-12-14T18:00:00Z","event":"Fileheader","part":1,"language":"English/UK"}""",
            """{"timestamp":"2026-12-14T18:00:01Z","event":"Commander","FID":"F900111","Name":"Deckard"}""",
            """{"timestamp":"2026-12-14T18:00:02Z","event":"Location","StarSystem":"Beagle Rim","StarPos":[0.0,0.0,15000.0]}""",
            """{"timestamp":"2026-12-14T18:00:05Z","event":"Materials","Raw":[{"Name":"vanadium","Name_Localised":"Vanadium","Count":4},{"Name":"germanium","Name_Localised":"Germanium","Count":3},{"Name":"carbon","Name_Localised":"Carbon","Count":10},{"Name":"arsenic","Name_Localised":"Arsenic","Count":5},{"Name":"niobium","Name_Localised":"Niobium","Count":5},{"Name":"yttrium","Name_Localised":"Yttrium","Count":5},{"Name":"polonium","Name_Localised":"Polonium","Count":5},{"Name":"iron","Name_Localised":"Iron","Count":6},{"Name":"nickel","Name_Localised":"Nickel","Count":4},{"Name":"zinc","Name_Localised":"Zinc","Count":4},{"Name":"chromium","Name_Localised":"Chromium","Count":2}],"Manufactured":[],"Encoded":[]}""",
            """{"timestamp":"2026-12-14T18:00:08Z","event":"Loadout","Ship":"KraitMkII","ShipID":9,"Modules":[{"Slot":"Slot02_Size5","Item":"int_fighterbay_size5_class1","On":true,"Priority":1,"Health":1.0}]}""",
            """{"timestamp":"2026-12-14T18:05:00Z","event":"NpcCrewPaidWage","NpcCrewName":"Kira Vance","NpcCrewId":8801,"Amount":550000}""",
            """{"timestamp":"2026-12-14T18:06:00Z","event":"NpcCrewRank","NpcCrewName":"Kira Vance","NpcCrewId":8801,"RankCombat":8}"""
        });

        var cfg = CreateIsolatedConfig(tempDir);
        cfg.Current.JournalFolderPath = journalDir;
        cfg.Current.EnableAiCopilot = true;
        cfg.Current.AiActiveProvider = "gemini";
        cfg.Current.AiGeminiApiKey = "stub-key";
        cfg.Current.AiSpeakReplies = false;

        var stubAi = new StubAiProviderClient();
        NotorietyTrackerService? notorietySvc = null;
        SlfCrewTrackerService? slfCrewSvc = null;
        string? capturedUndockWarning = null;

        await using var webScope = await TestWebServerScope.StartAsync(
            cfg,
            accessMode: "local",
            providerClient: stubAi,
            attachWithStack: (stack, srv) =>
            {
                notorietySvc = new NotorietyTrackerService(cmdrAlphaDir, stack.Watcher, stack.Hub, () => "en-GB");
                slfCrewSvc = new SlfCrewTrackerService(cmdrAlphaDir, stack.Watcher, stack.Hub, () => "en-GB");
                slfCrewSvc.UndockWithoutPilotDetected += msg => capturedUndockWarning = msg;
                stack.Ai.NotorietyTracker = notorietySvc;
                stack.Ai.SlfCrewTracker = slfCrewSvc;
                srv.NotorietyTracker = notorietySvc;
                srv.SlfCrewTracker = slfCrewSvc;
            });

        try
        {
            webScope.Stack.Watcher.RefreshStateForTest();
            var rawState = webScope.Stack.Watcher.State;

            // 1. SynthesisAdvisorService exact charges, limiting reagent & sparse-rim FSD warning
            var synSnap = SynthesisAdvisorService.Evaluate(rawState, "en-GB");
            var fsdPremRow = synSnap.Recipes.First(r => r.Id == "fsd-premium");
            Assert(synSnap.FsdBasicCharges == 3 &&
                   synSnap.FsdStandardCharges == 0 &&
                   synSnap.FsdPremiumCharges == 1 &&
                   synSnap.AfmuCharges == 1 &&
                   synSnap.LowJumponiumEdgeWarning &&
                   fsdPremRow.LimitingMaterial == "Niobium",
                $"SynthesisAdvisorService mismatch: {synSnap.Summary} (limiting={fsdPremRow.LimitingMaterial})");

            // 2. NotorietyTrackerService active-game timer & CommitCrime/Statistics + REST + CMDR isolation
            Assert(notorietySvc is not null, "NotorietyTrackerService should be initialized.");
            using (var crimeDoc = JsonDocument.Parse("""{"timestamp":"2026-12-14T18:10:00Z","event":"CommitCrime","CrimeType":"murder"}"""))
                webScope.Stack.Hub.Publish(new GameJournalEvent("CommitCrime", DateTimeOffset.UtcNow, crimeDoc.RootElement.Clone(), IsHistorical: false));
            var pausedSnap = notorietySvc!.AdvanceActiveGameSeconds(3600, isGameActive: false);
            Assert(pausedSnap.NotorietyLevel == 1 && pausedSnap.RemainingCurrentPointSeconds >= 7199.0 && !pausedSnap.CanUseInterstellarFactors,
                "Notoriety must NOT decay while game is closed.");

            var decayedSnap = notorietySvc.AdvanceActiveGameSeconds(7205, isGameActive: true);
            Assert(decayedSnap.NotorietyLevel == 0 && decayedSnap.CanUseInterstellarFactors,
                $"Notoriety must decay to 0 after >2h active play (lvl={decayedSnap.NotorietyLevel}).");

            using (var postNot = new HttpRequestMessage(HttpMethod.Post, $"{webScope.BaseUrl}/api/notoriety/adjust"))
            {
                postNot.Headers.Add("Origin", webScope.BaseUrl);
                postNot.Content = new StringContent("""{"action":"inc"}""", Encoding.UTF8, "application/json");
                using var res = await webScope.Http.SendAsync(postNot);
                Assert(res.StatusCode == HttpStatusCode.OK && notorietySvc.GetSnapshot().NotorietyLevel == 1,
                    $"POST /api/notoriety/adjust failed ({res.StatusCode}).");
            }
            notorietySvc.SwitchCommanderDirectory(cmdrBetaDir, isInitialAdoption: false);
            Assert(notorietySvc.GetSnapshot().NotorietyLevel == 0, "Notoriety must isolate cleanly on CMDR switch.");

            // 3. SlfCrewTrackerService historical audit (ZIP + loose .log + no double-count + Undocked without active pilot warning)
            Assert(slfCrewSvc is not null, "SlfCrewTrackerService should be initialized.");
            var auditSnap = await slfCrewSvc!.AuditHistoricalJournalsAsync(journalDir, "F900111");
            var repeatSnap = await slfCrewSvc.AuditHistoricalJournalsAsync(journalDir, "F900111");
            Assert(auditSnap.TotalHistoricalWagesAllCrew == 1000000 &&
                   repeatSnap.TotalHistoricalWagesAllCrew == 1000000 &&
                   auditSnap.CrewMembers.Count == 1 &&
                   auditSnap.CrewMembers[0].RankName == "Elite" &&
                   auditSnap.HasFighterHangarInstalled &&
                   !auditSnap.HasActivePilot,
                $"SlfCrew historical ZIP audit mismatch: wages={auditSnap.TotalHistoricalWagesAllCrew}, repeat={repeatSnap.TotalHistoricalWagesAllCrew}, rank={auditSnap.CrewMembers.FirstOrDefault()?.RankName}");

            using (var undockDoc = JsonDocument.Parse("""{"timestamp":"2026-12-14T18:15:00Z","event":"Undocked","StationName":"Station Alpha"}"""))
                webScope.Stack.Hub.Publish(new GameJournalEvent("Undocked", DateTimeOffset.UtcNow, undockDoc.RootElement.Clone(), IsHistorical: false));
            var afterUndock = slfCrewSvc.GetSnapshot("en-GB");
            Assert(afterUndock.UndockWithoutPilotWarning && !string.IsNullOrWhiteSpace(capturedUndockWarning),
                "Undocking with Fighter Hangar and no active NPC pilot must trigger warning.");

            // Assign pilot Active -> warning clears on CrewAssign Active
            using (var assignDoc = JsonDocument.Parse("""{"timestamp":"2026-12-14T18:16:00Z","event":"CrewAssign","Name":"Kira Vance","CrewID":8801,"Role":"Active"}"""))
                webScope.Stack.Hub.Publish(new GameJournalEvent("CrewAssign", DateTimeOffset.UtcNow, assignDoc.RootElement.Clone(), IsHistorical: false));
            var afterAssign = slfCrewSvc.GetSnapshot("en-GB");
            Assert(afterAssign.HasActivePilot && !afterAssign.UndockWithoutPilotWarning,
                "CrewAssign Active must clear undock pilot warning.");

            // Verify maxFiles keeps newest journals when archives exceed maxFiles cap
            string recencyDir = Path.Combine(tempDir, "RecencyCap");
            Directory.CreateDirectory(recencyDir);
            File.WriteAllLines(Path.Combine(recencyDir, "Journal.2024-01-01T100000.01.log"),
            [
                """{"timestamp":"2024-01-01T10:00:00Z","event":"Fileheader","part":1,"language":"English/UK"}""",
                """{"timestamp":"2024-01-01T10:00:01Z","event":"Commander","FID":"F900111","Name":"Deckard"}""",
                """{"timestamp":"2024-01-01T10:05:00Z","event":"CrewHire","Name":"Ancient Crew","CrewID":7701,"Faction":"Test","Cost":50000,"CombatRank":1}"""
            ]);
            File.WriteAllLines(Path.Combine(recencyDir, "Journal.2025-06-01T100000.01.log"),
            [
                """{"timestamp":"2025-06-01T10:00:00Z","event":"Fileheader","part":1,"language":"English/UK"}""",
                """{"timestamp":"2025-06-01T10:00:01Z","event":"Commander","FID":"F900111","Name":"Deckard"}"""
            ]);
            File.WriteAllLines(Path.Combine(recencyDir, "Journal.2026-12-10T100000.01.log"),
            [
                """{"timestamp":"2026-12-10T10:00:00Z","event":"Fileheader","part":1,"language":"English/UK"}""",
                """{"timestamp":"2026-12-10T10:00:01Z","event":"Commander","FID":"F900111","Name":"Deckard"}""",
                """{"timestamp":"2026-12-10T10:05:00Z","event":"CrewHire","Name":"Newest Crew","CrewID":7702,"Faction":"Test","Cost":50000,"CombatRank":2}"""
            ]);
            using (var recencyCrewSvc = new SlfCrewTrackerService(Path.Combine(tempDir, "recency-crew"), webScope.Stack.Watcher, webScope.Stack.Hub, () => "en-GB"))
            {
                var cappedSnap = await recencyCrewSvc.AuditHistoricalJournalsAsync(recencyDir, "F900111", maxFiles: 2);
                Assert(cappedSnap.CrewMembers.Any(c => c.Name == "Newest Crew") &&
                       !cappedSnap.CrewMembers.Any(c => c.Name == "Ancient Crew"),
                    "SlfCrewTrackerService.AuditHistoricalJournalsAsync must scan newest maxFiles logs before oldest.");
            }

            // 4. Zero-LLM COVAS queries
            var (okSyn, repSyn) = await webScope.Stack.Ai.AskAsync("jumponium", speakOverride: false);
            var (okNot, repNot) = await webScope.Stack.Ai.AskAsync("notoriety", speakOverride: false);
            var (okCrew, repCrew) = await webScope.Stack.Ai.AskAsync("slf crew", speakOverride: false);
            Assert(okSyn && repSyn.Contains("FSD +3/+0/+1", StringComparison.Ordinal) &&
                   okNot && repNot.Contains("Interstellar Factors", StringComparison.Ordinal) &&
                   okCrew && repCrew.Contains("Kira Vance", StringComparison.Ordinal) &&
                   stubAi.TextCalls.Count == 0,
                $"Zero-LLM Block A intents failed (calls={stubAi.TextCalls.Count}): syn='{repSyn}', not='{repNot}', crew='{repCrew}'");
        }
        finally
        {
            notorietySvc?.Dispose();
            slfCrewSvc?.Dispose();
        }
    }

    private static async Task TestV090BlockBPwaNightModeAndLayoutEditorAsync()
    {
        using var tempScope = new TempTestDir("v090_bb");
        string tempDir = tempScope.Path;
        var cfg = CreateIsolatedConfig(tempDir);
        cfg.Current.NightModeSetting = NightModeEvaluator.ModeAuto;
        cfg.Current.NightModeStartHour = 22;
        cfg.Current.NightModeEndHour = 6;
        cfg.Current.DashboardLayoutPreset = "combat";
        cfg.Current.DashboardCardOrder = ["vitals", "alerts", "commander", "location"];
        cfg.Current.DashboardHiddenCards = ["session"];
        cfg.Current.DashboardWideCards = ["vitals", "alerts"];
        cfg.Save();

        var reloadedCfg = new ConfigService(Path.Combine(tempDir, "config.json"));
        Assert(reloadedCfg.Current.DashboardLayoutPreset == "combat" &&
               reloadedCfg.Current.DashboardCardOrder.SequenceEqual(["vitals", "alerts", "commander", "location"]) &&
               reloadedCfg.Current.DashboardHiddenCards.SequenceEqual(["session"]) &&
               reloadedCfg.Current.DashboardWideCards is not null &&
               reloadedCfg.Current.DashboardWideCards.SequenceEqual(["vitals", "alerts"]),
            "AppConfig must persist Desktop Dashboard layout order, hidden cards, wide cards, and preset.");

        cfg.Current.DashboardWideCards = [];
        cfg.Save();
        var emptyWideReloaded = new ConfigService(Path.Combine(tempDir, "config.json"));
        Assert(emptyWideReloaded.Current.DashboardWideCards is { Count: 0 },
            "AppConfig must distinguish explicit empty DashboardWideCards ([]) from unset default (null).");
        cfg.Current.DashboardWideCards = ["vitals", "alerts"];
        cfg.Save();

        // 1. NightModeEvaluator overnight and daytime schedule + manual modes
        Assert(NightModeEvaluator.IsActive(cfg.Current, new DateTimeOffset(2026, 12, 14, 23, 30, 0, TimeSpan.Zero)) &&
               NightModeEvaluator.IsActive(cfg.Current, new DateTimeOffset(2026, 12, 14, 3, 15, 0, TimeSpan.Zero)) &&
               !NightModeEvaluator.IsActive(cfg.Current, new DateTimeOffset(2026, 12, 14, 14, 0, 0, TimeSpan.Zero)),
            "Overnight NightMode auto window (22..6) evaluation mismatch.");

        cfg.Current.NightModeStartHour = 8;
        cfg.Current.NightModeEndHour = 17;
        Assert(NightModeEvaluator.IsActive(cfg.Current, new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero)) &&
               !NightModeEvaluator.IsActive(cfg.Current, new DateTimeOffset(2026, 12, 14, 20, 0, 0, TimeSpan.Zero)),
            "Daytime NightMode auto window (8..17) evaluation mismatch.");

        cfg.Current.NightModeSetting = NightModeEvaluator.ModeOff;
        cfg.Current.ColorAccessibilityMode = ColorAccessibilityCatalog.ModeDeuteranopia;
        var evalAccessOff = NightModeEvaluator.Evaluate(cfg.Current);
        Assert(!evalAccessOff.IsActiveNow &&
               evalAccessOff.AccentHex == "#38BDF8" &&
               evalAccessOff.BackgroundHex == "#070A10",
            $"NightModeEvaluator.Evaluate must honor ColorAccessibilityMode when NightMode is OFF (got accent={evalAccessOff.AccentHex}, bg={evalAccessOff.BackgroundHex}).");

        // ConfigService must normalize null v0.9.0 collections, preserve OrdinalIgnoreCase on Ship*CovasProfiles, and unlock _themeApplyLock around ApplyPalette
        string rawNullCfgDir = Path.Combine(tempDir, "NullNormalizeCfg");
        Directory.CreateDirectory(rawNullCfgDir);
        string rawNullCfgPath = Path.Combine(rawNullCfgDir, "config.json");
        File.WriteAllText(rawNullCfgPath, """
        {
          "DashboardCardOrder": null,
          "DashboardHiddenCards": null,
          "CommsQuickReplies": null,
          "ShipRoleCovasProfiles": { "COMBAT": { "Personality": "tactical" } },
          "ShipSpecificCovasProfiles": { "Viper Actual": { "Personality": "covas" } },
          "NightModeSetting": "invalid-mode"
        }
        """);
        var normCfgSvc = new ConfigService(rawNullCfgPath);
        Assert(normCfgSvc.Current.DashboardCardOrder is not null &&
               normCfgSvc.Current.DashboardHiddenCards is not null &&
               normCfgSvc.Current.CommsQuickReplies is not null &&
               normCfgSvc.Current.ShipRoleCovasProfiles.ContainsKey("combat") &&
               normCfgSvc.Current.ShipSpecificCovasProfiles.ContainsKey("viper actual") &&
               normCfgSvc.Current.NightModeSetting == NightModeEvaluator.ModeOff,
            "ConfigService.NormalizeAndValidate must normalize v0.9.0 nulls and preserve OrdinalIgnoreCase on COVAS dictionaries.");
        cfg.Current.ColorAccessibilityMode = ColorAccessibilityCatalog.ModeStandard;

        // 2. Serve PWA PNG icons, manifest.json PNG entries, layout-editor.js ES module & POST /api/ui/night-mode
        await using var webScope = await TestWebServerScope.StartAsync(cfg, accessMode: "local");
        foreach (string pngRoute in new[] { "/icon-192.png", "/icon-512.png", "/apple-touch-icon.png" })
        {
            using var resp = await webScope.Http.GetAsync($"{webScope.BaseUrl}{pngRoute}");
            byte[] bytes = await resp.Content.ReadAsByteArrayAsync();
            Assert(resp.StatusCode == HttpStatusCode.OK &&
                   resp.Content.Headers.ContentType?.MediaType == "image/png" &&
                   bytes.Length > 100 &&
                   bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47,
                $"PWA icon route {pngRoute} did not return valid PNG bytes ({resp.StatusCode}, len={bytes.Length}).");
        }

        string manifestJson = await webScope.Http.GetStringAsync($"{webScope.BaseUrl}/manifest.json");
        Assert(manifestJson.Contains("/icon-192.png", StringComparison.Ordinal) &&
               manifestJson.Contains("/icon-512.png", StringComparison.Ordinal) &&
               manifestJson.Contains("\"purpose\": \"any\"", StringComparison.Ordinal),
            $"Manifest missing PNG icons: {manifestJson}");

        string layoutJs = await webScope.Http.GetStringAsync($"{webScope.BaseUrl}/js/layout-editor.js");
        string detailJs = await webScope.Http.GetStringAsync($"{webScope.BaseUrl}/js/detail-popup.js");
        string indexHtml = await webScope.Http.GetStringAsync($"{webScope.BaseUrl}/");
        Assert(layoutJs.Contains("applyWebLayoutPreset", StringComparison.Ordinal) &&
               layoutJs.Contains("initWebLayoutEditor", StringComparison.Ordinal) &&
               layoutJs.Contains("copyDesktopLayoutToWeb", StringComparison.Ordinal) &&
               layoutJs.Contains("resetWebLayout", StringComparison.Ordinal) &&
               layoutJs.Contains("refreshWebLayoutLocalization", StringComparison.Ordinal) &&
               layoutJs.Contains("stopPropagation", StringComparison.Ordinal) &&
               detailJs.Contains("layout-edit-mode", StringComparison.Ordinal) &&
               indexHtml.Contains("data-dash-card=\"commander\"", StringComparison.Ordinal) &&
               !indexHtml.Contains("class=\"dashboard-summary\"", StringComparison.Ordinal),
            "Web MFD layout editor hardening contracts failed.");

        string apiStateJson = await webScope.Http.GetStringAsync($"{webScope.BaseUrl}/api/state");
        Assert(apiStateJson.Contains("\"desktopDashboardLayout\"", StringComparison.Ordinal) &&
               apiStateJson.Contains("\"combat\"", StringComparison.Ordinal),
            "/api/state must expose desktopDashboardLayout for 1-click PC-to-Web layout copy.");

        using (var postNight = new HttpRequestMessage(HttpMethod.Post, $"{webScope.BaseUrl}/api/ui/night-mode"))
        {
            postNight.Headers.Add("Origin", webScope.BaseUrl);
            postNight.Content = new StringContent("""{"toggle":true}""", Encoding.UTF8, "application/json");
            using var res = await webScope.Http.SendAsync(postNight);
            string body = await res.Content.ReadAsStringAsync();
            Assert(res.StatusCode == HttpStatusCode.OK && body.Contains("\"isActiveNow\":true", StringComparison.Ordinal),
                $"POST /api/ui/night-mode toggle failed: {res.StatusCode} {body}");
        }

        var paletteAfter = webScope.Stack.Config.ResolveActiveColorPalette();
        Assert(paletteAfter.Mode == "night-red-shift" && paletteAfter.AccentHex == NightModeEvaluator.RedShiftAccentHex,
            $"ResolveActiveColorPalette must return night-red-shift when NightMode is ON, got {paletteAfter.Mode}.");
    }

    private static async Task TestV090BlockCPostMortemBuckyballAndUnlockRoadmapAsync()
    {
        using var tempScope = new TempTestDir("v090_bc");
        string tempDir = tempScope.Path;
        string cmdrAlphaDir = Path.Combine(tempDir, "cmdr-alpha");
        string cmdrBetaDir = Path.Combine(tempDir, "cmdr-beta");
        Directory.CreateDirectory(cmdrAlphaDir);
        Directory.CreateDirectory(cmdrBetaDir);

        var cfg = CreateIsolatedConfig(tempDir);
        cfg.Current.EnableAiCopilot = true;
        cfg.Current.AiActiveProvider = "gemini";
        cfg.Current.AiGeminiApiKey = "stub-key";
        cfg.Current.AiSpeakReplies = false;

        var stubAi = new StubAiProviderClient();
        CombatPostMortemService? pmSvc = null;
        BuckyballTimerService? buckySvc = null;

        await using var webScope = await TestWebServerScope.StartAsync(
            cfg,
            accessMode: "local",
            providerClient: stubAi,
            attachWithStack: (stack, srv) =>
            {
                pmSvc = new CombatPostMortemService(cmdrAlphaDir, stack.Watcher, stack.Hub, () => "en-GB");
                buckySvc = new BuckyballTimerService(cmdrAlphaDir, stack.Watcher, stack.Hub, () => "en-GB");
                stack.Ai.CombatPostMortem = pmSvc;
                stack.Ai.BuckyballTimer = buckySvc;
                srv.CombatPostMortem = pmSvc;
                srv.BuckyballTimer = buckySvc;
                srv.StreamerPrivacy = new StreamerPrivacyService(stack.Config);
            });

        try
        {
            Assert(pmSvc is not null && buckySvc is not null, "Block C services failed to attach.");

            // Seed realistic ship, pre-death unsold credits, EngineerProgress, Cargo, Materials, and Locker
            webScope.Stack.Watcher.ApplyCapiEnrichment(s =>
            {
                s.CurrentSystem = "Deciat";
                s.ShipName = "Viper Actual";
                s.ShipType = "KraitMkII";
                s.HullHealth = 0.85;
                s.ShipRebuyCost = 2_500_000;
                s.UnsoldCartographyCredits = 4_000_000;
                s.UnsoldExobiologyCredits = 1_500_000;
                s.CombatSession.PendingCredits = 500_000;
                s.ShipModules =
                [
                    new ShipModuleItem { Slot = "PowerPlant", DisplayName = "Power Plant", HealthPercent = 78 },
                    new ShipModuleItem { Slot = "FrameShiftDrive", DisplayName = "Frame Shift Drive", HealthPercent = 62 }
                ];
                s.Engineers =
                [
                    new EngineerProgressItem { Name = "Felicity Farseer", Progress = "Unlocked", Rank = 5, RankProgress = 100 },
                    new EngineerProgressItem { Name = "Elvira Martuuk", Progress = "Invited" }
                ];
                s.CargoInventory =
                [
                    new CargoItem { Name = "soontillrelics", DisplayName = "Soontill Relics", Count = 3 }
                ];
                s.MaterialsInventory =
                [
                    new MaterialItem { Name = "guardian_moduleblueprint", DisplayName = "Guardian Module Blueprint", Category = "Encoded", Count = 1 },
                    new MaterialItem { Name = "guardian_powercell", DisplayName = "Guardian Power Cell", Category = "Manufactured", Count = 21 },
                    new MaterialItem { Name = "guardian_techcomponent", DisplayName = "Guardian Tech Component", Category = "Manufactured", Count = 21 },
                    new MaterialItem { Name = "focuscrystals", DisplayName = "Focus Crystals", Category = "Manufactured", Count = 24 }
                ];
                s.ShipLockerInventory =
                [
                    new BackpackItem { Name = "geneticrepairmeds", DisplayName = "Genetic Repair Meds", Type = "Data", Count = 5 }
                ];
            });

            // 1. CombatPostMortemService: UnderAttack -> ShieldState(false) -> HullDamage -> Died -> Resurrect
            DateTimeOffset t0 = new(2026, 12, 14, 19, 0, 0, TimeSpan.Zero);
            PublishTestJournalEvent(webScope.Stack.Hub, "UnderAttack", t0, """{"Target":"You"}""");
            PublishTestJournalEvent(webScope.Stack.Hub, "ShieldState", t0.AddSeconds(12.5), """{"ShieldsUp":false}""");
            PublishTestJournalEvent(webScope.Stack.Hub, "HullDamage", t0.AddSeconds(20), """{"Health":0.42}""");
            PublishTestJournalEvent(webScope.Stack.Hub, "Died", t0.AddSeconds(31), """{"KillerName":"CMDR Jameson","KillerShip":"FerDeLance"}""");

            var diedSnap = pmSvc!.GetSnapshot(hideSensitiveLocation: false, language: "en-GB");
            Assert(diedSnap.HasReport && diedSnap.LatestReport is not null &&
                   diedSnap.LatestReport.Outcome == "Ship Destroyed" &&
                   diedSnap.LatestReport.PrimaryAttacker == "CMDR Jameson (FerDeLance)" &&
                   Math.Abs((diedSnap.LatestReport.ShieldSurvivalSeconds ?? 0) - 12.5) < 0.05 &&
                   diedSnap.LatestReport.EstimatedLossCredits == 8_500_000 &&
                   diedSnap.LatestReport.FailedModulesOrder.Count == 2,
                $"PostMortem report mismatch: {diedSnap.Summary}");

            // Simulate Resurrect refining exact rebuy cost
            PublishTestJournalEvent(webScope.Stack.Hub, "Resurrect", t0.AddSeconds(35), """{"Cost":3000000,"Option":"rebuy"}""");
            var resSnap = pmSvc.GetSnapshot(hideSensitiveLocation: false, language: "en-GB");
            Assert(resSnap.LatestReport?.RebuyCostCredits == 3_000_000 &&
                   resSnap.LatestReport?.EstimatedLossCredits == 9_000_000,
                $"Resurrect cost update failed: {resSnap.LatestReport?.EstimatedLossCredits}");

            // Persistence + Streamer Privacy redaction + CMDR switch isolation
            using (var pmReloaded = new CombatPostMortemService(cmdrAlphaDir, webScope.Stack.Watcher, webScope.Stack.Hub))
                Assert(pmReloaded.GetSnapshot().HasReport, "PostMortem failed to reload from disk.");

            var pmRedacted = pmSvc.GetSnapshot(hideSensitiveLocation: true, language: "en-GB");
            Assert(pmRedacted.LatestReport?.SystemName == StreamerPrivacyService.RedactedTag &&
                   pmRedacted.LatestReport?.ShipName == StreamerPrivacyService.RedactedTag,
                "PostMortem must redact location and ship name under Streamer Privacy.");

            var pmTargetRedacted = pmSvc.GetSnapshot(hideSensitiveLocation: false, language: "en-GB", hideTargetsAndCmdr: true);
            Assert(pmTargetRedacted.LatestReport?.SystemName == "Deciat" &&
                   pmTargetRedacted.LatestReport?.ShipName == StreamerPrivacyService.RedactedTag &&
                   pmTargetRedacted.LatestReport?.PrimaryAttacker == StreamerPrivacyService.RedactedTag,
                $"PostMortem hideTargetsAndCmdr must redact PrimaryAttacker & ShipName while keeping SystemName, got sys='{pmTargetRedacted.LatestReport?.SystemName}', attacker='{pmTargetRedacted.LatestReport?.PrimaryAttacker}'.");

            pmSvc.SwitchCommanderDirectory(cmdrBetaDir, isInitialAdoption: false);
            Assert(!pmSvc.GetSnapshot().HasReport, "PostMortem must isolate per commander directory.");
            pmSvc.SwitchCommanderDirectory(cmdrAlphaDir, isInitialAdoption: false);
            Assert(pmSvc.GetSnapshot().HasReport, "PostMortem must restore Alpha commander history.");

            // 2. BuckyballTimerService: Undocked -> FSDJump splits -> DockingGranted -> Docked PB + CWE-1236 CSV
            PublishTestJournalEvent(webScope.Stack.Hub, "Undocked", t0, """{"StationName":"Garay Terminal"}""");
            PublishTestJournalEvent(webScope.Stack.Hub, "FSDJump", t0.AddSeconds(24.0), """{"StarSystem":"Sol","StarClass":"G"}""");
            PublishTestJournalEvent(webScope.Stack.Hub, "FSDJump", t0.AddSeconds(49.5), """{"StarSystem":"Barnard's Star","StarClass":"M"}""");
            PublishTestJournalEvent(webScope.Stack.Hub, "DockingGranted", t0.AddSeconds(55.0), """{"StationName":"=CMD('calc')","StationType":"Coriolis"}""");
            PublishTestJournalEvent(webScope.Stack.Hub, "Docked", t0.AddSeconds(73.2), """{"StationName":"=CMD('calc')","StationType":"Coriolis","StarSystem":"+EvilSystem"}""");

            var bSnap1 = buckySvc!.GetSnapshot(hideSensitiveLocation: false, language: "en-GB");
            Assert(!bSnap1.IsRunActive && bSnap1.CurrentSplits.Count == 2 &&
                   bSnap1.LastDockingWasNewPb && Math.Abs((bSnap1.LastDockingSeconds ?? 0) - 18.2) < 0.05 &&
                   bSnap1.PersonalBests.Count == 1 &&
                   Math.Abs(bSnap1.PersonalBests[0].BestDockingSeconds - 18.2) < 0.05,
                $"Buckyball Run 1 mismatch: {bSnap1.Summary}");

            string csv = buckySvc.ExportSplitsCsv(hideSensitiveLocation: false);
            Assert(csv.Contains("'=CMD", StringComparison.Ordinal) &&
                   csv.Contains("'+EvilSystem", StringComparison.Ordinal) &&
                   !csv.Contains(",=CMD", StringComparison.Ordinal) &&
                   !csv.Contains(",+EvilSystem", StringComparison.Ordinal),
                "Buckyball CSV must neutralize formula-leading characters (CWE-1236).");

            // Slower second dock must preserve 18.2s PB; faster third dock must beat it (14.5s)
            PublishTestJournalEvent(webScope.Stack.Hub, "DockingGranted", t0.AddMinutes(5), """{"StationName":"Abraham Lincoln","StationType":"Coriolis"}""");
            PublishTestJournalEvent(webScope.Stack.Hub, "Docked", t0.AddMinutes(5).AddSeconds(25.0), """{"StationName":"Abraham Lincoln","StationType":"Coriolis","StarSystem":"Sol"}""");
            Assert(Math.Abs(buckySvc.GetSnapshot().PersonalBests[0].BestDockingSeconds - 18.2) < 0.05 && !buckySvc.GetSnapshot().LastDockingWasNewPb,
                "Slower dock must not overwrite existing PB.");

            PublishTestJournalEvent(webScope.Stack.Hub, "DockingGranted", t0.AddMinutes(7), """{"StationName":"Abraham Lincoln","StationType":"Coriolis"}""");
            PublishTestJournalEvent(webScope.Stack.Hub, "Docked", t0.AddMinutes(7).AddSeconds(14.5), """{"StationName":"Abraham Lincoln","StationType":"Coriolis","StarSystem":"Sol"}""");
            Assert(Math.Abs(buckySvc.GetSnapshot().PersonalBests[0].BestDockingSeconds - 14.5) < 0.05 && buckySvc.GetSnapshot().LastDockingWasNewPb,
                "Faster dock must update PB.");

            string csvGet = await webScope.Http.GetStringAsync($"{webScope.BaseUrl}/api/buckyball/export-csv");
            Assert(csvGet.Contains("Abraham Lincoln", StringComparison.Ordinal) && csvGet.Contains("14.5", StringComparison.Ordinal),
                $"GET /api/buckyball/export-csv unexpected body: {csvGet}");

            // REST start/reset & post-mortem clear (also verify Buckyball REST respects Streamer Privacy)
            webScope.Stack.Config.Current.StreamerPrivacyEnabled = true;
            webScope.Stack.Config.Current.StreamerPrivacyScope = "global";
            webScope.Stack.Config.Current.StreamerPrivacyHideLocation = true;
            try
            {
                using var postStart = new HttpRequestMessage(HttpMethod.Post, $"{webScope.BaseUrl}/api/buckyball/control");
                postStart.Headers.Add("Origin", webScope.BaseUrl);
                postStart.Content = new StringContent("""{"action":"start"}""", Encoding.UTF8, "application/json");
                using var res = await webScope.Http.SendAsync(postStart);
                string body = await res.Content.ReadAsStringAsync();
                Assert(res.StatusCode == HttpStatusCode.OK && buckySvc.GetSnapshot().IsRunActive &&
                       !body.Contains("Abraham Lincoln", StringComparison.Ordinal) &&
                       body.Contains(StreamerPrivacyService.RedactedTag, StringComparison.Ordinal),
                    $"POST /api/buckyball/control start must activate run and redact location under Streamer Privacy: {body}");
            }
            finally
            {
                webScope.Stack.Config.Current.StreamerPrivacyEnabled = false;
            }

            // 3. UnlockRoadmapService evaluation across Engineers + Tech Broker + Locker & JSON completionDisplay
            var road = UnlockRoadmapService.Evaluate(webScope.Stack.Watcher.State, "en-GB");
            string roadJson = JsonSerializer.Serialize(road, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            var martuukRow = road.Rows.First(static r => r.Id == "eng-martuuk");
            var fsdBoosterRow = road.Rows.First(static r => r.Id == "tb-fsd-booster");
            var navarroRow = road.Rows.First(static r => r.Id == "eng-navarro");
            Assert(road.TotalTracked == 23 &&
                   road.UnlockedCount >= 1 &&
                   martuukRow.ReadyNow &&
                   navarroRow.ReadyNow &&
                   roadJson.Contains("\"completionDisplay\":\"100%\"", StringComparison.Ordinal) &&
                   fsdBoosterRow.MissingDisplay.Contains("HN Shock Mount", StringComparison.Ordinal),
                $"UnlockRoadmapService mismatch: unlocked={road.UnlockedCount}, ready={road.ReadyToUnlockCount}, fsd={fsdBoosterRow.MissingDisplay}");

            // Guard against 2x double-counting & verify real Journal keys (unknownfragment, shielddensityreports, etc.)
            var antiDupState = webScope.Stack.Watcher.State.Snapshot();
            antiDupState.CargoInventory =
            [
                new CargoItem { Name = "soontillrelics", DisplayName = "Soontill Relics", Count = 1 },
                new CargoItem { Name = "reinforcedmountingplate", DisplayName = "Reinforced Mounting Plate", Count = 8 }
            ];
            antiDupState.MaterialsInventory =
            [
                new MaterialItem { Name = "unknownfragment", DisplayName = "Sensor Fragments", Category = "Manufactured", Count = 25 },
                new MaterialItem { Name = "shielddensityreports", DisplayName = "Untypical Shield Scans", Category = "Encoded", Count = 18 }
            ];
            var antiDupRoad = UnlockRoadmapService.Evaluate(antiDupState, "en-GB");
            var martuukSingle = antiDupRoad.Rows.First(static r => r.Id == "eng-martuuk");
            var palinRow = antiDupRoad.Rows.First(static r => r.Id == "eng-palin");
            var enzymeRow = antiDupRoad.Rows.First(static r => r.Id == "tb-enzyme-rack");
            var modReinfRow = antiDupRoad.Rows.First(static r => r.Id == "tb-module-reinf");
            Assert(!martuukSingle.ReadyNow && Math.Abs(martuukSingle.CompletionPercent - 33.0) < 0.1 &&
                   martuukSingle.MissingDisplay.Contains("2", StringComparison.Ordinal) &&
                   palinRow.ReadyNow &&
                   enzymeRow.MissingDisplay.Contains("Tungsten", StringComparison.Ordinal) &&
                   !enzymeRow.MissingDisplay.Contains("Untypical", StringComparison.Ordinal) &&
                   !modReinfRow.MissingDisplay.Contains("Mounting Plate", StringComparison.Ordinal),
                $"UnlockRoadmapService key/double-count check failed: martuuk={martuukSingle.CompletionPercent}% missing='{martuukSingle.MissingDisplay}', palin={palinRow.ReadyNow}, modReinf='{modReinfRow.MissingDisplay}'");

            // 4. Zero-LLM COVAS queries
            var (okPm, repPm) = await webScope.Stack.Ai.AskAsync("post mortem", speakOverride: false);
            var (okBuck, repBuck) = await webScope.Stack.Ai.AskAsync("buckyball", speakOverride: false);
            var (okRoad, repRoad) = await webScope.Stack.Ai.AskAsync("unlock roadmap", speakOverride: false);
            Assert(okPm && repPm.Contains("CMDR Jameson", StringComparison.Ordinal) &&
                   okBuck && repBuck.Contains("RUNNING", StringComparison.Ordinal) &&
                   okRoad && repRoad.Contains("Elvira Martuuk", StringComparison.Ordinal) &&
                   stubAi.TextCalls.Count == 0,
                $"Zero-LLM Block C queries failed (llmCalls={stubAi.TextCalls.Count}): pm='{repPm}', buck='{repBuck}', road='{repRoad}'");

            using (var postClearPm = new HttpRequestMessage(HttpMethod.Post, $"{webScope.BaseUrl}/api/combat/post-mortem/clear"))
            {
                postClearPm.Headers.Add("Origin", webScope.BaseUrl);
                postClearPm.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                using var res = await webScope.Http.SendAsync(postClearPm);
                Assert(res.StatusCode == HttpStatusCode.OK && !pmSvc.GetSnapshot().HasReport, "POST /api/combat/post-mortem/clear failed.");
            }

            // Verify BuckyballTimerService halts active run + docking timer on Died & keeps monotonic JumpIndex past 200
            buckySvc.StartManualRun(t0.AddMinutes(10));
            PublishTestJournalEvent(webScope.Stack.Hub, "DockingGranted", t0.AddMinutes(10).AddSeconds(5), """{"StationName":"Shinrarta Station","StationType":"Orbis"}""");
            PublishTestJournalEvent(webScope.Stack.Hub, "Died", t0.AddMinutes(10).AddSeconds(12), """{"KillerName":"CMDR Pirate"}""");
            var bAfterDied = buckySvc.GetSnapshot(hideSensitiveLocation: false, language: "en-GB");
            Assert(!bAfterDied.IsRunActive && !bAfterDied.IsDockingTimerActive,
                "BuckyballTimerService must stop active run and docking timer on Died.");

            buckySvc.StartManualRun(t0.AddMinutes(12));
            for (int j = 1; j <= BuckyballTimerService.MaxSplitsPerRun + 2; j++)
            {
                PublishTestJournalEvent(webScope.Stack.Hub, "FSDJump", t0.AddMinutes(12).AddSeconds(j * 10),
                    $$$"""{"StarSystem":"Sys-{{{j}}}","StarClass":"G"}""");
            }
            var bOverflow = buckySvc.GetSnapshot(hideSensitiveLocation: false, language: "en-GB");
            Assert(bOverflow.CurrentSplits.Count == BuckyballTimerService.MaxSplitsPerRun &&
                   bOverflow.CurrentSplits[^1].JumpIndex == BuckyballTimerService.MaxSplitsPerRun + 2,
                $"Buckyball JumpIndex must stay monotonic past {BuckyballTimerService.MaxSplitsPerRun}, got {bOverflow.CurrentSplits.LastOrDefault()?.JumpIndex}.");
        }
        finally
        {
            pmSvc?.Dispose();
            buckySvc?.Dispose();
        }
    }

    private static void PublishTestJournalEvent(GameEventHub hub, string eventType, DateTimeOffset ts, string rawJson)
    {
        using var doc = JsonDocument.Parse(rawJson);
        hub.Publish(new GameJournalEvent(eventType, ts, doc.RootElement.Clone(), IsHistorical: false));
    }

    private static async Task TestV090BlockDAtRiskAfkGuardianAndPaintGuardAsync()
    {
        using var tempScope = new TempTestDir("v090_bd");
        string tempDir = tempScope.Path;
        var cfg = CreateIsolatedConfig(tempDir);
        cfg.Current.EnableAiCopilot = true;
        cfg.Current.AiActiveProvider = "gemini";
        cfg.Current.AiGeminiApiKey = "stub-key";
        cfg.Current.AiSpeakReplies = false;

        var stubAi = new StubAiProviderClient();
        RebuyAuditService? rebuySvc = null;
        AfkGuardianService? afkSvc = null;
        ShipIntegrityService? integritySvc = null;
        string? capturedAfkPulse = null;
        string? capturedPaintWarning = null;

        await using var webScope = await TestWebServerScope.StartAsync(
            cfg,
            accessMode: "local",
            providerClient: stubAi,
            attachWithStack: (stack, srv) =>
            {
                rebuySvc = new RebuyAuditService(stack.Config, stack.Watcher, stack.Hub);
                afkSvc = new AfkGuardianService(stack.Watcher, stack.Hub, () => "en-GB");
                integritySvc = new ShipIntegrityService(stack.Watcher, stack.Hub, Path.Combine(tempDir, "ship-integrity.json"));
                afkSvc.AlarmPulseRaised += msg => capturedAfkPulse = msg;
                integritySvc.PaintRepairedWarningRaised += msg => capturedPaintWarning = msg;
                stack.Ai.RebuyAudit = rebuySvc;
                stack.Ai.AfkGuardian = afkSvc;
                stack.Ai.ShipIntegrity = integritySvc;
                srv.AfkGuardian = afkSvc;
                srv.ShipIntegrity = integritySvc;
            });

        try
        {
            Assert(rebuySvc is not null && afkSvc is not null && integritySvc is not null, "Block D services failed to initialize.");

            // 1. RebuyAudit At-Risk Capital + High-G warning
            webScope.Stack.Watcher.ApplyCapiEnrichment(s =>
            {
                s.ShipId = 42;
                s.ShipName = "Deep Explorer";
                s.ShipType = "KraitPhantom";
                s.Credits = 50_000_000;
                s.ShipRebuyCost = 2_000_000;
                s.CargoValueAtRiskCredits = 1_000_000;
                s.UnsoldCartographyCredits = 25_000_000;
                s.UnsoldExobiologyCredits = 40_000_000;
                s.CombatSession.PendingCredits = 500_000;
                s.ApproachBodyGravityG = 2.4;
                s.RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.ShieldsUp);
                s.HasStatusTelemetry = true;
                s.HasFuelTelemetry = true;
                s.HasFuelCapacity = true;
                s.FuelMax = 32.0;
                s.FuelMain = 28.0;
                s.ShipModules =
                [
                    new ShipModuleItem { Slot = "MediumHardpoint1", DisplayName = "Multi-Cannon Turret", AmmoInClip = 5, AmmoInHopper = 20 }
                ];
            });

            var rb = rebuySvc!.Reevaluate(allowAlert: false);
            Assert(rb.TotalAtRiskCredits == 68_500_000 &&
                   rb.HighGravityRiskWarning &&
                   rb.AtRiskSummary.Contains("68,500,000 CR", StringComparison.Ordinal) &&
                   rb.AtRiskSummary.Contains("2.4G", StringComparison.Ordinal),
                $"Rebuy At-Risk summary mismatch: {rb.AtRiskSummary}");

            // 2. AfkGuardian Mode: arm, trigger on ammo exhaustion & ShieldState(false), acknowledge, and REST control
            var armed = afkSvc!.SetEnabled(true);
            Assert(armed.Enabled && !armed.AlarmActive, "AFK Guardian should arm cleanly when vitals are nominal.");

            // Turret ammo drops from 25 -> 0
            webScope.Stack.Watcher.ApplyCapiEnrichment(s =>
            {
                s.ShipModules =
                [
                    new ShipModuleItem { Slot = "MediumHardpoint1", DisplayName = "Multi-Cannon Turret", AmmoInClip = 0, AmmoInHopper = 0 }
                ];
            });
            var ammoAlarm = afkSvc.GetSnapshot("en-GB");
            Assert(ammoAlarm.AlarmActive &&
                   ammoAlarm.TriggeredReasons.Any(r => r.Contains("ammo", StringComparison.OrdinalIgnoreCase)) &&
                   !string.IsNullOrWhiteSpace(capturedAfkPulse),
                $"AFK Guardian must trigger on turret ammo depletion (active={ammoAlarm.AlarmActive}, reason={ammoAlarm.ActiveReason}).");

            using (var postAck = new HttpRequestMessage(HttpMethod.Post, $"{webScope.BaseUrl}/api/afk-guardian/control"))
            {
                postAck.Headers.Add("Origin", webScope.BaseUrl);
                postAck.Content = new StringContent("""{"acknowledge":true}""", Encoding.UTF8, "application/json");
                using var res = await webScope.Http.SendAsync(postAck);
                Assert(res.StatusCode == HttpStatusCode.OK && !afkSvc.GetSnapshot().AlarmActive, "POST /api/afk-guardian/control acknowledge failed.");
            }

            PublishTestJournalEvent(webScope.Stack.Hub, "FighterDestroyed", DateTimeOffset.UtcNow, """{"ID":1}""");
            Assert(afkSvc.GetSnapshot().AlarmActive, "AFK Guardian must trigger on FighterDestroyed.");
            afkSvc.AcknowledgeAlarm();

            // Low-fuel latch: triggers once below threshold, stays quiet after Acknowledge until refuel hysteresis recovers
            webScope.Stack.Watcher.ApplyCapiEnrichment(s => s.FuelMain = 2.0); // (2 + 0) / 32 = 6.25% <= 15%
            Assert(afkSvc.GetSnapshot().AlarmActive &&
                   afkSvc.GetSnapshot().ActiveReason.Contains("Fuel critical", StringComparison.OrdinalIgnoreCase),
                "AFK Guardian must trigger when fuel drops below threshold.");
            afkSvc.AcknowledgeAlarm();
            webScope.Stack.Watcher.ApplyCapiEnrichment(s => s.FuelMain = 1.9);
            Assert(!afkSvc.GetSnapshot().AlarmActive,
                "Acknowledged low-fuel alarm must remain latched silent while still low.");
            webScope.Stack.Watcher.ApplyCapiEnrichment(s => s.FuelMain = 10.0); // recovers > 17%
            webScope.Stack.Watcher.ApplyCapiEnrichment(s => s.FuelMain = 2.0);  // drops again -> re-arms
            Assert(afkSvc.GetSnapshot().AlarmActive,
                "AFK Guardian low-fuel latch must re-arm after refueling above hysteresis threshold.");

            // 3. 0% Paintjob Trophy Guard: toggle via REST, docked warning + accidental Paint repair detection
            using (var postPaint = new HttpRequestMessage(HttpMethod.Post, $"{webScope.BaseUrl}/api/ship/integrity/paint-guard"))
            {
                postPaint.Headers.Add("Origin", webScope.BaseUrl);
                postPaint.Content = new StringContent("""{"enabled":true}""", Encoding.UTF8, "application/json");
                using var res = await webScope.Http.SendAsync(postPaint);
                Assert(res.StatusCode == HttpStatusCode.OK && integritySvc!.Current.ProtectZeroPaintjob, "POST /api/ship/integrity/paint-guard failed.");
            }

            webScope.Stack.Watcher.ApplyCapiEnrichment(s => s.RawFlags |= (uint)EliteStatusFlags.Docked);
            Assert(integritySvc!.Current.PaintGuardDockedWarningActive &&
                   integritySvc.Current.PaintGuardMessage.Contains("Repair Paint", StringComparison.Ordinal),
                $"Expected docked paint guard warning, got: '{integritySvc.Current.PaintGuardMessage}'");

            PublishTestJournalEvent(webScope.Stack.Hub, "Repair", DateTimeOffset.UtcNow, """{"Item":"Paint","Cost":500}""");
            Assert(!string.IsNullOrWhiteSpace(capturedPaintWarning), "Paint repair event must raise PaintRepairedWarningRaised when guard is active.");

            // 4. Zero-LLM COVAS queries
            var (okRisk, repRisk) = await webScope.Stack.Ai.AskAsync("at risk", speakOverride: false);
            var (okAfk, repAfk) = await webScope.Stack.Ai.AskAsync("afk guardian", speakOverride: false);
            var (okPaint, repPaint) = await webScope.Stack.Ai.AskAsync("paintjob", speakOverride: false);
            Assert(okRisk && repRisk.Contains("68,500,000 CR", StringComparison.Ordinal) &&
                   okAfk && repAfk.Contains("ALARM", StringComparison.OrdinalIgnoreCase) &&
                   okPaint && repPaint.Contains("Paint Trophy Guard", StringComparison.Ordinal) &&
                   stubAi.TextCalls.Count == 0,
                $"Zero-LLM Block D queries failed (llmCalls={stubAi.TextCalls.Count}): risk='{repRisk}', afk='{repAfk}', paint='{repPaint}'");

            // 5. Block 7 regression checks (UnlockRoadmap, PadSizeGuard, Notoriety, AFK, CombatPostMortem, CQC, SLF)
            await VerifyBlock7TacticalRegressionsAsync(tempDir, webScope.Stack.Config, webScope.Stack.InputSim);
        }
        finally
        {
            rebuySvc?.Dispose();
            afkSvc?.Dispose();
            integritySvc?.Dispose();
        }
    }

    private static async Task VerifyBlock7TacticalRegressionsAsync(
        string tempDir,
        ConfigService cfg,
        InputSimulatorService inputSim)
    {
        // UnlockRoadmapService: Tod 'The Blaster' McQuinn, Lei Cheung, shielddensityreports & >128-char compact input
        var urState = new ShipState
        {
            Engineers =
            [
                new EngineerProgressItem { Name = "Tod 'The Blaster' McQuinn", Progress = "Unlocked", Rank = 5 },
                new EngineerProgressItem { Name = "Lei Cheung", Progress = "Invited", Rank = 0 }
            ],
            MaterialsInventory =
            [
                new MaterialItem { Name = "shielddensityreports", DisplayName = "Untypical Shield Scans", Category = "Encoded", Count = 10 },
                new MaterialItem { Name = new string('x', 200), DisplayName = new string('y', 200), Category = "Encoded", Count = 1 }
            ]
        };
        var urSnap = UnlockRoadmapService.Evaluate(urState, "en-GB");
        Assert(urSnap.Rows.Any(r => r.TargetName.Contains("McQuinn", StringComparison.OrdinalIgnoreCase) && r.IsUnlocked) &&
               urSnap.Rows.Any(r => r.TargetName.Contains("Lei Cheung", StringComparison.OrdinalIgnoreCase)),
            "UnlockRoadmapService must match Tod 'The Blaster' McQuinn and Lei Cheung safely with >128-char material names.");

        // PadSizeGuardEvaluator: destination does not inherit AssignedLandingStationType & cross-system Spansh ignored
        Assert(EngineeringShoppingPlannerService.IsLargeShip("empire_trader"),
            "EngineeringShoppingPlannerService.IsLargeShip must classify empire_trader (Imperial Clipper) as Large.");
        var padState = new ShipState
        {
            ShipTypeInternal = "anaconda",
            CurrentSystem = "Sol",
            AssignedLandingStation = "Abraham Lincoln",
            AssignedLandingStationType = "Orbis",
            DestinationSystem = "Alpha Centauri",
            DestinationName = "Hutton Orbital"
        };
        var wrongSysSpansh = new SpanshSystemSnapshot
        {
            Name = "Other System",
            Stations = [new SpanshStationSummary("Hutton Orbital", "Outpost", "", 100, "")],
            FetchedAtUtc = DateTimeOffset.UtcNow
        };
        var padSnap = PadSizeGuardEvaluator.Evaluate(padState, "en-GB", wrongSysSpansh);
        Assert(!padSnap.HasConflicts || padSnap.Conflicts.All(c => !c.StationType.Contains("Outpost", StringComparison.OrdinalIgnoreCase)),
            "PadSizeGuardEvaluator must ignore Spansh stations from a different system.");

        // NotorietyTrackerService: sub-500ms active-game ticks accumulate cleanly
        string notDir = Path.Combine(tempDir, "b7-notoriety");
        Directory.CreateDirectory(notDir);
        var nHub = new GameEventHub();
        using (var nWatcher = new EliteFileWatcherService(cfg, inputSim, nHub, autoStart: false))
        using (var nSvc = new NotorietyTrackerService(notDir, nWatcher, nHub, () => "en-GB"))
        {
            PublishTestJournalEvent(nHub, "CommitCrime", DateTimeOffset.UtcNow, """{"CrimeType":"murder"}""");
            for (int i = 0; i < 10; i++)
                nSvc.AdvanceActiveGameSeconds(0.2, isGameActive: true);
            var nSnap = nSvc.GetSnapshot("en-GB", isGameActiveOverride: true);
            Assert(nSnap.RemainingCurrentPointSeconds <= 7198.5,
                $"NotorietyTrackerService must accumulate sub-500ms active-game ticks (rem={nSnap.RemainingCurrentPointSeconds}).");
        }

        // AfkGuardianService: ignores SLF HullDamage(Fighter:true)
        var aHub = new GameEventHub();
        using (var aWatcher = new EliteFileWatcherService(cfg, inputSim, aHub, autoStart: false))
        using (var aSvc = new AfkGuardianService(aWatcher, aHub, () => "en-GB"))
        {
            aSvc.SetEnabled(true);
            PublishTestJournalEvent(aHub, "HullDamage", DateTimeOffset.UtcNow, """{"Health":0.2,"PlayerPilot":false,"Fighter":true}""");
            Assert(!aSvc.GetSnapshot("en-GB").AlarmActive,
                "AfkGuardianService must ignore SLF fighter HullDamage events.");
        }

        // CombatPostMortemService: [null] JSON safe, 0-100 HullHealth fallback, timelineTarget redacted in Summary
        string pmDir = Path.Combine(tempDir, "b7-postmortem");
        Directory.CreateDirectory(pmDir);
        File.WriteAllText(Path.Combine(pmDir, CombatPostMortemService.FileName), "[null]");
        var pmHub = new GameEventHub();
        using (var pmWatcher = new EliteFileWatcherService(cfg, inputSim, pmHub, autoStart: false))
        using (var pmSvc = new CombatPostMortemService(pmDir, pmWatcher, pmHub, () => "en-GB"))
        {
            pmWatcher.ApplyCapiEnrichment(s => { s.HasHullTelemetry = true; s.HullHealth = 42.0; s.RawFlags |= (uint)EliteStatusFlags.IsInDanger; });
            PublishTestJournalEvent(pmHub, "UnderAttack", DateTimeOffset.UtcNow, """{"Target":"CMDR SecretHostile"}""");
            PublishTestJournalEvent(pmHub, "Died", DateTimeOffset.UtcNow.AddSeconds(1), """{"KillerName":"CMDR SecretHostile","KillerShip":"ferdelance","KillerRank":"Elite"}""");
            var pmSnap = pmSvc.GetSnapshot(hideSensitiveLocation: true, language: "en-GB", hideTargetsAndCmdr: true);
            Assert(pmSnap.HasReport &&
                   pmSnap.LatestReport is not null &&
                   pmSnap.LatestReport.Timeline.All(t => !t.Summary.Contains("SecretHostile", StringComparison.OrdinalIgnoreCase)),
                "CombatPostMortemService must redact target names inside timeline Summary.");
        }

        // CqcTrackerService & SlfCrewTrackerService: [null] JSON safe + split .02.log FID inheritance + non-duplication on re-audit
        string cqcDir = Path.Combine(tempDir, "b7-cqc");
        Directory.CreateDirectory(cqcDir);
        File.WriteAllText(Path.Combine(cqcDir, CqcTrackerService.FileName), "[null]");
        var cqHub = new GameEventHub();
        using (var cqWatcher = new EliteFileWatcherService(cfg, inputSim, cqHub, autoStart: false))
        using (var cqSvc = new CqcTrackerService(cqcDir, cqWatcher, cqHub, () => "en-GB"))
        {
            Assert(cqSvc.GetSnapshot("en-GB") is not null, "CqcTrackerService must tolerate [null] JSON cleanly.");
        }

        string slfDir = Path.Combine(tempDir, "b7-slf");
        string slfLogDir = Path.Combine(tempDir, "b7-slf-logs");
        Directory.CreateDirectory(slfDir);
        Directory.CreateDirectory(slfLogDir);
        File.WriteAllText(Path.Combine(slfDir, SlfCrewTrackerService.FileName), "[null]");
        File.WriteAllLines(Path.Combine(slfLogDir, "Journal.2026-12-10T100000.01.log"),
        [
            """{"timestamp":"2026-12-10T10:00:00Z","event":"Fileheader","part":1,"language":"English/UK"}""",
            """{"timestamp":"2026-12-10T10:00:01Z","event":"Commander","FID":"F777000","Name":"SplitCmdr"}""",
            """{"timestamp":"2026-12-10T10:01:00Z","event":"CrewHire","Name":"Dana Vance","CrewID":555,"Faction":"Test","Cost":150000,"CombatRank":3}""",
            """{"timestamp":"2026-12-10T10:02:00Z","event":"CrewAssign","Name":"Dana Vance","CrewID":555,"Role":"Active"}"""
        ]);
        File.WriteAllLines(Path.Combine(slfLogDir, "Journal.2026-12-10T100000.02.log"),
        [
            """{"timestamp":"2026-12-10T10:10:00Z","event":"Fileheader","part":2,"language":"English/UK"}""",
            """{"timestamp":"2026-12-10T10:11:00Z","event":"LaunchFighter","Loadout":"three","PlayerControlled":false,"ID":10}"""
        ]);
        var sHub = new GameEventHub();
        using (var sWatcher = new EliteFileWatcherService(cfg, inputSim, sHub, autoStart: false))
        using (var sSvc = new SlfCrewTrackerService(slfDir, sWatcher, sHub, () => "en-GB"))
        {
            var first = await sSvc.AuditHistoricalJournalsAsync(slfLogDir, "F777000", maxFiles: 10);
            var second = await sSvc.AuditHistoricalJournalsAsync(slfLogDir, "F777000", maxFiles: 10);
            int launches1 = first.CrewMembers.Sum(static c => c.FighterLaunches);
            int launches2 = second.CrewMembers.Sum(static c => c.FighterLaunches);
            Assert(launches1 == 1 && launches2 == 1,
                $"SlfCrewTrackerService must inherit .02.log FID and avoid duplicate launch counts on re-audit (1st={launches1}, 2nd={launches2}).");
        }

        // --- Block 7 Pass-2 re-audit regressions ---

        // CombatPostMortemService: ignores SLF/NPC HullDamage and skips <3 char ship token redaction
        string pm2Dir = Path.Combine(tempDir, "b7p2-postmortem");
        Directory.CreateDirectory(pm2Dir);
        var pm2Hub = new GameEventHub();
        using (var pm2Watcher = new EliteFileWatcherService(cfg, inputSim, pm2Hub, autoStart: false))
        using (var pm2Svc = new CombatPostMortemService(pm2Dir, pm2Watcher, pm2Hub, () => "en-GB"))
        {
            PublishTestJournalEvent(pm2Hub, "HullDamage", DateTimeOffset.UtcNow, """{"Health":0.15,"PlayerPilot":false,"Fighter":true}""");
            PublishTestJournalEvent(pm2Hub, "HullDamage", DateTimeOffset.UtcNow.AddSeconds(1), """{"Health":0.10,"PlayerPilot":false,"Fighter":false}""");
            var slfSnap = pm2Svc.GetSnapshot(language: "en-GB");
            Assert(!slfSnap.HasActiveIncident && slfSnap.RecentEventsCount == 0,
                "CombatPostMortemService must ignore Fighter=true and PlayerPilot=false HullDamage events.");

            pm2Watcher.ApplyCapiEnrichment(s => { s.CurrentSystem = "Deciat"; s.ShipName = "In"; s.HasHullTelemetry = true; s.HullHealth = 50.0; });
            PublishTestJournalEvent(pm2Hub, "UnderAttack", DateTimeOffset.UtcNow.AddSeconds(2), """{"Target":"HostileShip"}""");
            PublishTestJournalEvent(pm2Hub, "HullDamage", DateTimeOffset.UtcNow.AddSeconds(3), """{"Health":0.50,"PlayerPilot":true,"Fighter":false}""");
            PublishTestJournalEvent(pm2Hub, "Died", DateTimeOffset.UtcNow.AddSeconds(4), """{"KillerName":"HostileShip","KillerShip":"anaconda"}""");
            var shortTokenSnap = pm2Svc.GetSnapshot(hideSensitiveLocation: true, language: "en-GB", hideTargetsAndCmdr: true);
            Assert(shortTokenSnap.LatestReport is not null &&
                   shortTokenSnap.LatestReport.Timeline.Any(t => t.Summary.Contains("integrity", StringComparison.OrdinalIgnoreCase)),
                "CombatPostMortemService.ReplaceSensitiveToken must ignore tokens shorter than 3 characters.");
        }

        // CqcTrackerService: live CQC session fields reset on CMDR switch even when destination file exists
        string cqcADir = Path.Combine(tempDir, "b7p2-cqc-a");
        string cqcBDir = Path.Combine(tempDir, "b7p2-cqc-b");
        Directory.CreateDirectory(cqcADir);
        Directory.CreateDirectory(cqcBDir);
        File.WriteAllText(Path.Combine(cqcBDir, CqcTrackerService.FileName), """{"RankLevel":1,"RankProgressPercent":10,"TotalKills":5,"CreditsEarned":1000,"TimePlayedSeconds":60,"KdRatio":1.0,"WinLossRatio":1.0,"BestKillStreak":2,"AuditFilesScanned":1,"RecentMatches":[]}""");
        var cq2Hub = new GameEventHub();
        using (var cq2Watcher = new EliteFileWatcherService(cfg, inputSim, cq2Hub, autoStart: false))
        using (var cq2Svc = new CqcTrackerService(cqcADir, cq2Watcher, cq2Hub, () => "en-GB"))
        {
            PublishTestJournalEvent(cq2Hub, "LoadGame", DateTimeOffset.UtcNow, """{"GameMode":"CQC"}""");
            PublishTestJournalEvent(cq2Hub, "PVPKill", DateTimeOffset.UtcNow.AddSeconds(1), """{"Victim":"Opponent","CombatRank":2}""");
            var beforeSwitch = cq2Svc.GetSnapshot("en-GB");
            Assert(beforeSwitch.InCqcSessionNow && beforeSwitch.SessionKills == 1 && beforeSwitch.CurrentKillStreak == 1,
                "CqcTrackerService must track active live CQC session before CMDR switch.");

            cq2Svc.SwitchCommanderDirectory(cqcBDir, isInitialAdoption: false);
            var afterSwitch = cq2Svc.GetSnapshot("en-GB");
            Assert(!afterSwitch.InCqcSessionNow && afterSwitch.SessionKills == 0 && afterSwitch.SessionDeaths == 0 && afterSwitch.CurrentKillStreak == 0,
                "CqcTrackerService must reset live CQC session state when switching to a commander with an existing file.");
        }

        // CommsHubService: obs-only scope redacts chat body text when maskBody/maskTargetsAndCmdr is requested
        var commsCfg = CreateIsolatedConfig(tempDir, "b7p2-comms-cfg.json");
        commsCfg.Current.StreamerPrivacyEnabled = true;
        commsCfg.Current.StreamerPrivacyScope = "obs-only";
        commsCfg.Current.StreamerPrivacyHideLocation = true;
        commsCfg.Current.StreamerPrivacyHideTargetsAndCmdr = true;
        var commsState = new ShipState { CurrentSystem = "Shinrarta Dezhra" };
        var stubAiComms = new StubAiProviderClient();
        using (var commsStack = new TestCoreStack(commsCfg, autoStartWatcher: false, providerClient: stubAiComms))
        using (var commsSvc = new CommsHubService(commsCfg, commsStack.Hub, commsStack.Ai, commsStack.InputSim, getState: () => commsState))
        {
            PublishTestJournalEvent(commsStack.Hub, "ReceiveText", DateTimeOffset.UtcNow, """{"From":"CMDR Wingmate","Message":"Meet me in Shinrarta Dezhra now","Channel":"player"}""");
            var commsSnap = commsSvc.GetSnapshot(maskTargetsAndCmdr: true, rawState: commsState, maskBody: true);
            Assert(commsSnap.Messages.Count == 1 &&
                   !commsSnap.Messages[0].OriginalText.Contains("Shinrarta Dezhra", StringComparison.OrdinalIgnoreCase) &&
                   commsSnap.Messages[0].OriginalText.Contains(StreamerPrivacyService.RedactedTag, StringComparison.Ordinal),
                "CommsHubService.GetSnapshot must redact message bodies under obs-only scope when masking is requested.");
        }

        // SmugglingAndRareGoodsService: MarketBuy lot merge promotes to long before clamping to int.MaxValue
        var smHub = new GameEventHub();
        string rarePath = Path.Combine(tempDir, "b7p2-rare-goods.json");
        using (var smWatcher = new EliteFileWatcherService(cfg, inputSim, smHub, autoStart: false))
        using (var smSvc = new SmugglingAndRareGoodsService(smWatcher, smHub, cfg, rarePath))
        {
            PublishTestJournalEvent(smHub, "Location", DateTimeOffset.UtcNow, """{"StarSystem":"Lave","StarPos":[75.75,48.75,70.75]}""");
            PublishTestJournalEvent(smHub, "MarketBuy", DateTimeOffset.UtcNow.AddSeconds(1), $$"""{"Type":"lavianbrandy","Count":{{int.MaxValue - 5}},"BuyPrice":3500}""");
            PublishTestJournalEvent(smHub, "MarketBuy", DateTimeOffset.UtcNow.AddSeconds(2), """{"Type":"lavianbrandy","Count":100,"BuyPrice":3500}""");
            var rareSnap = smSvc.GetRareGoodsSnapshot(hideLocation: false);
            Assert(rareSnap.ActiveLots == 1 && rareSnap.Lots[0].Quantity == int.MaxValue,
                $"SmugglingAndRareGoodsService must saturate merged rare lot quantity at int.MaxValue (got {rareSnap.Lots.FirstOrDefault()?.Quantity}).");
        }

        // CarrierOperationsAnalyticsService: hideCarrier defense-in-depth, negative Price clamp, HideCarrier alert redaction
        var coCfg = CreateIsolatedConfig(tempDir, "b7p2-carrier-cfg.json");
        coCfg.Current.StreamerPrivacyEnabled = true;
        coCfg.Current.StreamerPrivacyScope = "global";
        coCfg.Current.StreamerPrivacyHideCarrier = true;
        coCfg.Current.StreamerPrivacyRedactAlertsAndTts = true;
        coCfg.Current.CarrierLowStockThresholdTons = 50;
        var coHub = new GameEventHub();
        var coAlerts = new List<string>();
        using (var coWatcher = new EliteFileWatcherService(coCfg, inputSim, coHub, autoStart: false))
        using (var coSvc = new CarrierOperationsAnalyticsService(coCfg, coWatcher, coHub))
        {
            coSvc.CarrierAlertRaised += (_, msg, _) => coAlerts.Add(msg);
            PublishTestJournalEvent(coHub, "CarrierTradeOrder", DateTimeOffset.UtcNow, """{"CarrierType":"FleetCarrier","Commodity":"Tritium","SaleOrder":10,"Price":-5000}""");
            var rawMkt = coSvc.GetMarketMonitor(hideLocation: false, hideCredits: false);
            Assert(rawMkt.HasOrders && rawMkt.Orders[0].CarrierPrice == 0,
                $"CarrierOperationsAnalyticsService must clamp negative order price to 0 (got {rawMkt.Orders.FirstOrDefault()?.CarrierPrice}).");
            Assert(!coSvc.GetMarketMonitor(hideLocation: false, hideCredits: false, hideCarrier: true).HasOrders,
                "CarrierOperationsAnalyticsService.GetMarketMonitor must return Empty when hideCarrier=true.");
            Assert(coAlerts.Any(a => !a.Contains("Tritium", StringComparison.OrdinalIgnoreCase) && !a.Contains("10 t", StringComparison.OrdinalIgnoreCase)),
                $"CarrierOperationsAnalyticsService must redact low-stock order alerts under HideCarrier (alerts={string.Join(" | ", coAlerts)}).");
        }

        // AfkGuardianService: SetEnabled(true) during Replay Mode does not raise immediate alarms
        var a2Hub = new GameEventHub();
        using (var a2Watcher = new EliteFileWatcherService(cfg, inputSim, a2Hub, autoStart: false))
        using (var a2Svc = new AfkGuardianService(a2Watcher, a2Hub, () => "en-GB"))
        {
            a2Watcher.ApplyCapiEnrichment(s =>
            {
                s.RawFlags |= (uint)(EliteStatusFlags.InMainShip);
                s.HasStatusTelemetry = true;
                s.HasFuelTelemetry = true;
                s.HasFuelCapacity = true;
                s.FuelMax = 32.0;
                s.FuelMain = 0.05;
                s.FuelReservoir = 0.01;
            });
            a2Watcher.SetReplayMode(true);
            a2Svc.SetEnabled(true);
            Assert(!a2Svc.GetSnapshot("en-GB").AlarmActive,
                "AfkGuardianService.SetEnabled(true) must not raise immediate alarms during Replay Mode.");
            a2Watcher.SetReplayMode(false);
        }

        // --- Block 7 Audit Regressions ---
        // 1. Multi-CMDR corrupt-file isolation: switching to a CMDR whose JSON file is corrupt must clear memory without overwriting disk
        string fcADir = Path.Combine(tempDir, "b7-fc-a");
        string fcBDir = Path.Combine(tempDir, "b7-fc-b");
        Directory.CreateDirectory(fcADir);
        Directory.CreateDirectory(fcBDir);
        string corruptChecklistPath = Path.Combine(fcBDir, "flight-checklist.json");
        File.WriteAllText(corruptChecklistPath, "{not-valid-json!!!");
        var fcHub = new GameEventHub();
        using (var fcWatcher = new EliteFileWatcherService(cfg, inputSim, fcHub, autoStart: false))
        using (var fcSvc = new FlightChecklistService(fcWatcher, fcHub, fcADir))
        {
            fcSvc.AddCustomItem("Bring Coffee Mug");
            var (matchedCustom, customLabel, _, _) = fcSvc.CheckByKeyword("bring coffee mug");
            Assert(matchedCustom && customLabel == "Bring Coffee Mug",
                $"FlightChecklistService.CheckByKeyword must match custom checklist items (matched={matchedCustom}, label='{customLabel}').");
            Assert(fcSvc.Current.Items.Any(i => i.Label == "Bring Coffee Mug" && i.IsComplete),
                "Matched custom checklist item must be marked complete.");

            fcSvc.SwitchCommanderDirectory(fcBDir, isInitialAdoption: false);
            Assert(!fcSvc.Current.Items.Any(i => i.Label == "Bring Coffee Mug"),
                "FlightChecklistService must clear CMDR A custom items when switching to CMDR B with a corrupt JSON file.");
            Assert(File.ReadAllText(corruptChecklistPath) == "{not-valid-json!!!",
                "FlightChecklistService must not overwrite a corrupt checklist JSON file.");
        }

        // 2. AfkGuardianService ship swap while armed must not false-trigger weapon ammo depletion
        var a3Hub = new GameEventHub();
        using (var a3Watcher = new EliteFileWatcherService(cfg, inputSim, a3Hub, autoStart: false))
        using (var a3Svc = new AfkGuardianService(a3Watcher, a3Hub, () => "en-GB"))
        {
            a3Watcher.ApplyCapiEnrichment(s =>
            {
                s.ShipId = 101;
                s.ShipTypeInternal = "cutter";
                s.RawFlags |= (uint)EliteStatusFlags.InMainShip;
                s.HasStatusTelemetry = true;
                s.HasFuelTelemetry = true;
                s.HasFuelCapacity = true;
                s.FuelMax = 64.0;
                s.FuelMain = 64.0;
                s.ShipModules =
                [
                    new ShipModuleItem { Slot = "MediumHardpoint1", Item = "hpt_pulselaser_turret_medium", DisplayName = "Pulse Turret", AmmoInClip = 20, AmmoInHopper = 100 }
                ];
            });
            a3Svc.SetEnabled(true);
            a3Watcher.ApplyCapiEnrichment(s =>
            {
                s.ShipId = 202;
                s.ShipTypeInternal = "cobra_mk_iii";
                s.ShipModules =
                [
                    new ShipModuleItem { Slot = "MediumHardpoint1", Item = "hpt_railgun_fixed_medium", DisplayName = "Rail Gun", AmmoInClip = 0, AmmoInHopper = 0 }
                ];
            });
            Assert(!a3Svc.GetSnapshot("en-GB").AlarmActive,
                "AfkGuardianService must not false-trigger ammo depletion when swapping ships.");
        }

        // 3. PassengerAdvisorService.Evaluate(..., hideSensitiveLocation: true) redacts destination system & station
        var paxPrivacyState = new ShipState
        {
            PassengerManifest =
            [
                new PassengerItem { Count = 2, DestinationSystem = "Sol", DestinationStation = "Abraham Lincoln", Vip = true }
            ]
        };
        var paxRedacted = PassengerAdvisorService.Evaluate(paxPrivacyState, hideSensitiveLocation: true);
        Assert(paxRedacted.GroupedStops.Count == 1 &&
               paxRedacted.GroupedStops[0].DestinationSystem == StreamerPrivacyService.RedactedTag &&
               paxRedacted.GroupedStops[0].DestinationStation == StreamerPrivacyService.RedactedTag,
            "PassengerAdvisorService.Evaluate with hideSensitiveLocation=true must redact destination system and station.");

        // 4. CarrierOperationsAnalyticsService.RefreshArbitrageAsync pauses under global Streamer Privacy
        var coPrivCfg = CreateIsolatedConfig(tempDir, "b7-carrier-priv.json");
        coPrivCfg.Current.EnableArdentMarketApi = true;
        coPrivCfg.Current.StreamerPrivacyEnabled = true;
        coPrivCfg.Current.StreamerPrivacyScope = "global";
        coPrivCfg.Current.StreamerPrivacyHideLocation = true;
        int arbCalls = 0;
        var coPrivHub = new GameEventHub();
        using (var httpScope = new MockHttpScope((_, _) =>
        {
            Interlocked.Increment(ref arbCalls);
            return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StringContent("[]")
            });
        }))
        using (var coPrivWatcher = new EliteFileWatcherService(coPrivCfg, inputSim, coPrivHub, autoStart: false))
        using (var coPrivArdent = new ArdentMarketService(coPrivCfg, coPrivWatcher))
        using (var coPrivSvc = new CarrierOperationsAnalyticsService(coPrivCfg, coPrivWatcher, coPrivHub, coPrivArdent))
        {
            PublishTestJournalEvent(coPrivHub, "CarrierTradeOrder", DateTimeOffset.UtcNow, """{"CarrierType":"FleetCarrier","Commodity":"Tritium","PurchaseOrder":50,"Price":50000}""");
            var (arbOk, arbMsg) = coPrivSvc.RefreshArbitrageAsync().GetAwaiter().GetResult();
            Assert(!arbOk && arbCalls == 0 && arbMsg.Contains("Privacy", StringComparison.OrdinalIgnoreCase),
                $"CarrierOperationsAnalyticsService.RefreshArbitrageAsync must skip HTTP under global Streamer Privacy (ok={arbOk}, calls={arbCalls}, msg='{arbMsg}').");
        }

        // 5. CanopyBreachProtocolService fires BreachActivated from Status.json and redacts under Streamer Privacy
        var cbCfg = CreateIsolatedConfig(tempDir, "b7-canopy-priv.json");
        cbCfg.Current.StreamerPrivacyEnabled = true;
        cbCfg.Current.StreamerPrivacyScope = "global";
        cbCfg.Current.StreamerPrivacyHideLocation = true;
        cbCfg.Current.StreamerPrivacyRedactAlertsAndTts = true;
        var cbHub = new GameEventHub();
        var cbActivated = new List<CanopyBreachSnapshot>();
        using (var cbWatcher = new EliteFileWatcherService(cbCfg, inputSim, cbHub, autoStart: false))
        using (var cbSpansh = new SpanshSystemDataService(cbCfg, cbWatcher))
        {
            var cbAutonomy = new ShipAutonomyService(cbWatcher);
            using var cbSvc = new CanopyBreachProtocolService(cbCfg, cbWatcher, cbHub, cbSpansh, cbAutonomy);
            cbSvc.BreachActivated += snap => cbActivated.Add(snap);
            cbWatcher.ApplyCapiEnrichment(s =>
            {
                s.HasStatusTelemetry = true;
                s.RawFlags |= (uint)EliteStatusFlags.InMainShip;
                s.CockpitBreached = true;
            });
            Assert(cbActivated.Count == 1 && cbActivated[0].Active,
                $"CanopyBreachProtocolService must raise BreachActivated when breach is first detected via Status.json (count={cbActivated.Count}).");
            Assert(!cbActivated[0].GuidanceText.Contains("Sol", StringComparison.Ordinal),
                "CanopyBreachProtocolService must redact BreachActivated guidance under Streamer Privacy HideLocation.");
        }

        // 6. WingSyncService.ResetForCommanderSwitch clears local exobio sighting
        var wsCfg = CreateIsolatedConfig(tempDir, "b7-wing.json");
        var wsHub = new GameEventHub();
        using (var wsWatcher = new EliteFileWatcherService(wsCfg, inputSim, wsHub, autoStart: false))
        using (var wsSvc = new WingSyncService(wsCfg, wsWatcher, wsHub))
        {
            PublishTestJournalEvent(wsHub, "ScanOrganic", DateTimeOffset.UtcNow, """{"Species":"Stratum Tectonicas","BodyName":"A 1"}""");
            wsSvc.ResetForCommanderSwitch();
            Assert(wsSvc.Current.Members.All(m => m.LastExobio is null),
                "WingSyncService.ResetForCommanderSwitch must clear cached local exobiology sightings.");
        }

        // 7. AiQueryExecutor.BuildSynthesisReadinessReport requires Carbon for FSD Basic (matching SynthesisAdvisorService)
        var noCarbonMats = new List<MaterialItem>
        {
            new() { Name = "vanadium", DisplayName = "Vanadium", Count = 10 },
            new() { Name = "germanium", DisplayName = "Germanium", Count = 10 }
        };
        string noCarbonReport = AiCopilotService.BuildSynthesisReadinessReport(noCarbonMats);
        Assert(noCarbonReport.Contains("Básica ×0", StringComparison.Ordinal),
            $"FSD Basic synthesis must require Carbon (got: {noCarbonReport}).");
    }
}
