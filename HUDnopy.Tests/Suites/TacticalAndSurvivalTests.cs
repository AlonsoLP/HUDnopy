// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Tests/Suites/TacticalAndSurvivalTests.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Regression suites for tactical combat, smuggling, rare goods, AX, rescue, canopy, Powerplay, and Wing.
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
    private static async Task TestV080PipAdvisorMiningThresholdsEncountersAndLedgerAsync()
    {
        using var tempScope = new TempTestDir("v080_cat3");
        string tempDir = tempScope.Path;

        {
            string journalDir = tempScope.Combine("Journals");
            string bindingsDir = tempScope.Combine("Bindings");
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
                HasHullTelemetry = true,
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

            var uninitializedHullFleeState = new ShipState
            {
                IsGameDetected = true,
                HasStatusTelemetry = true,
                HasHullTelemetry = false,
                RawFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.IsInDanger),
                HullHealth = 0.0,
                PipsEng = 0.0
            };
            Assert(PipAdvisorEngine.Evaluate(uninitializedHullFleeState, false) is null,
                "PipAdvisorEngine must not trigger shields-down-flee when HasHullTelemetry is false.");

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
            using (var locCoreDoc = JsonDocument.Parse("""{"Remaining":100,"MotherlodeMaterial":"alexandrite","MotherlodeMaterial_Localised":"Александрит","Materials":[]}"""))
            {
                var locCoreEval = MiningProspectorEvaluator.Evaluate(locCoreDoc.RootElement, cfg.Current);
                Assert(locCoreEval.IsJackpot && locCoreEval.VerdictCode == "CORE" && locCoreEval.MatchedCore == "Александрит",
                    $"MiningProspectorEvaluator must match raw MotherlodeMaterial against English config tokens even when localised (got {locCoreEval.VerdictCode}/{locCoreEval.MatchedCore}).");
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
            using var webScope = await TestWebServerScope.StartAsync(cfg, attach: s =>
            {
                s.TacticalEncounters = encounters;
                s.SessionLedger = ledger;
            });

            using (var pipReq = new HttpRequestMessage(HttpMethod.Post, $"{webScope.BaseUrl}/api/pips/preset"))
            {
                pipReq.Headers.Add("Origin", webScope.BaseUrl);
                pipReq.Content = new StringContent("""{"preset":"tank"}""", Encoding.UTF8, "application/json");
                using var pipRes = await webScope.Http.SendAsync(pipReq);
                string pipJson = await pipRes.Content.ReadAsStringAsync();
                Assert(pipRes.StatusCode == HttpStatusCode.OK && pipJson.Contains("\"preset\":\"tank\"", StringComparison.Ordinal),
                    $"POST /api/pips/preset failed: {pipJson}");
            }

            using (var mfReq = new HttpRequestMessage(HttpMethod.Post, $"{webScope.BaseUrl}/api/mining/filter"))
            {
                mfReq.Headers.Add("Origin", webScope.BaseUrl);
                mfReq.Content = new StringContent("""{"targets":"Platinum:25, Osmium:15","minPercent":25,"cores":"Alexandrite"}""", Encoding.UTF8, "application/json");
                using var mfRes = await webScope.Http.SendAsync(mfReq);
                string mfJson = await mfRes.Content.ReadAsStringAsync();
                Assert(mfRes.StatusCode == HttpStatusCode.OK && mfJson.Contains("Alexandrite", StringComparison.Ordinal),
                    $"POST /api/mining/filter with cores failed: {mfJson}");
            }

            // 6. Block 5 ledger hardening: >int.MaxValue GetLong payouts & Died clearing refined tons
            using (var docWhaleBounty = JsonDocument.Parse("""{"TotalReward":3000000000}"""))
            using (var docPainiteRef = JsonDocument.Parse("""{"Type":"painite"}"""))
            using (var docDied = JsonDocument.Parse("""{"KillerName":"Pirate"}"""))
            using (var docPainiteSell = JsonDocument.Parse("""{"Type":"painite","Count":1,"TotalSale":250000}"""))
            {
                ledger.RecordEvent("Bounty", docWhaleBounty.RootElement, DateTimeOffset.UtcNow);
                var bigSnap = ledger.GetSnapshot();
                Assert(bigSnap.TotalNetCredits >= 3_000_000_000L,
                    $"SessionLedger must read >int.MaxValue payouts with GetLong (got {bigSnap.TotalNetCredits}).");

                long miningBeforeDeath = bigSnap.Activities.First(static a => a.ActivityKey == "mining").NetCredits;
                long tradeBeforeDeath = bigSnap.Activities.First(static a => a.ActivityKey == "trade").NetCredits;
                ledger.RecordEvent("MiningRefined", docPainiteRef.RootElement, DateTimeOffset.UtcNow);
                ledger.RecordEvent("Died", docDied.RootElement, DateTimeOffset.UtcNow);
                ledger.RecordEvent("MarketSell", docPainiteSell.RootElement, DateTimeOffset.UtcNow);
                var postDeathSnap = ledger.GetSnapshot();
                Assert(postDeathSnap.Activities.First(static a => a.ActivityKey == "mining").NetCredits == miningBeforeDeath &&
                       postDeathSnap.Activities.First(static a => a.ActivityKey == "trade").NetCredits == tradeBeforeDeath + 250_000,
                    "Died must clear refined commodity inventory so subsequent MarketSell counts as trade.");
            }

            using (var encRes = await webScope.Http.GetAsync($"{webScope.BaseUrl}/api/tactical/encounters"))
            {
                string encJson = await encRes.Content.ReadAsStringAsync();
                Assert(encRes.StatusCode == HttpStatusCode.OK && encJson.Contains("GankerOne", StringComparison.Ordinal),
                    $"GET /api/tactical/encounters failed: {encJson}");
            }

            using (var wlReq = new HttpRequestMessage(HttpMethod.Post, $"{webScope.BaseUrl}/api/tactical/watchlist"))
            {
                wlReq.Headers.Add("Origin", webScope.BaseUrl);
                wlReq.Content = new StringContent("""{"pilotName":"CMDR TestTarget","tag":"Ally","notes":"Squadron lead"}""", Encoding.UTF8, "application/json");
                using var wlRes = await webScope.Http.SendAsync(wlReq);
                string wlJson = await wlRes.Content.ReadAsStringAsync();
                Assert(wlRes.StatusCode == HttpStatusCode.OK && wlJson.Contains("\"success\":true", StringComparison.Ordinal),
                    $"POST /api/tactical/watchlist failed: {wlJson}");
            }

            using (var legRes = await webScope.Http.GetAsync($"{webScope.BaseUrl}/api/session/ledger"))
            {
                string legJson = await legRes.Content.ReadAsStringAsync();
                Assert(legRes.StatusCode == HttpStatusCode.OK && legJson.Contains("\"success\":true", StringComparison.Ordinal),
                    $"GET /api/session/ledger failed: {legJson}");
            }

            using (var archReq = new HttpRequestMessage(HttpMethod.Post, $"{webScope.BaseUrl}/api/session/ledger/archive"))
            {
                archReq.Headers.Add("Origin", webScope.BaseUrl);
                archReq.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                using var archRes = await webScope.Http.SendAsync(archReq);
                string archJson = await archRes.Content.ReadAsStringAsync();
                Assert(archRes.StatusCode == HttpStatusCode.OK && archJson.Contains("\"archived\":true", StringComparison.Ordinal),
                    $"POST /api/session/ledger/archive failed: {archJson}");
            }

            using (var csvRes = await webScope.Http.GetAsync($"{webScope.BaseUrl}/api/session/ledger/export?format=csv"))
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
    }

    private static async Task TestV080PowerplayTacticalWingSyncE2eeAndBgsPostTickAsync()
    {
        using var tempScope = new TempTestDir("cat8");
        string tempDir = tempScope.Path;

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

            // Outer JSON ts tampering must fail AES-GCM AAD verification
            using (var envDoc = JsonDocument.Parse(cipherFrame))
            {
                var root = envDoc.RootElement;
                byte[] tsTampered = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    v = root.GetProperty("v").GetInt32(),
                    room = root.GetProperty("room").GetString(),
                    ts = root.GetProperty("ts").GetInt64() + 1,
                    nonce = root.GetProperty("nonce").GetString(),
                    ct = root.GetProperty("ct").GetString(),
                    tag = root.GetProperty("tag").GetString()
                });
                Assert(!WingSyncCrypto.TryDecryptEnvelope(psk, "alpha-wing", tsTampered, out _, out _, out _),
                    "Tampered outer envelope timestamp must fail AES-GCM AAD authentication.");
            }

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
            int port = ReserveLoopbackPort();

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

            using (var http = CreateLoopbackHttpClient(TimeSpan.FromSeconds(5)))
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
            using var httpScope = new MockHttpScope((req, _) =>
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
                for (int i = 0; i < 20 && (!bgsAlerts.Alerts.Any(static a => a.AlertId == "bgs-watchlist-change") || bgs2.RecentChanges.Count == 0); i++)
                    await Task.Delay(10);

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
    }

    private static async Task TestV080EmergencyRescueCanopyBreachBartenderAndGczAsync()
    {
        using var tempScope = new TempTestDir("v080_c11");
        string tempDir = tempScope.Path;

        int spanshRepairCalls = 0;
        using var httpScope = new MockHttpScope(async (req, ct) =>
        {
            string url = req.RequestUri?.ToString() ?? "";
            if (url.StartsWith("https://spansh.co.uk/api/stations/search", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref spanshRepairCalls);
                _ = await req.Content!.ReadAsStringAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"results":[{"name":"Jameson Memorial","system_name":"Shinrarta Dezhra","distance":9.4,"has_large_pad":true,"type":"Orbis Starport","system_x":55.7,"system_y":17.5,"system_z":27.1}]}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        {
            string cfgPath = tempScope.Combine("config.json");
            var cfg = new ConfigService(cfgPath);
            cfg.Current.EnableSpanshSystemData = false;
            cfg.Save();

            var hub = new GameEventHub();
            var bindings = new BindingsService(cfg);
            using var inputSim = new InputSimulatorService(bindings, cfg);
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub, autoStart: false);
            using var alerts = new AlertService(cfg, watcher, hub);
            using var spansh = new SpanshSystemDataService(cfg, watcher);
            using var autonomy = new ShipAutonomyService(watcher);
            using var canopy = new CanopyBreachProtocolService(cfg, watcher, hub, spansh, autonomy);

            // 1. Life Support grade durations (A..E) & O2 synthesis calculation
            static string GradeFor(string item)
            {
                var st = new ShipState();
                st.ShipModules.Add(new ShipModuleItem { Slot = "LifeSupport", Item = item });
                var (grade, secs) = CanopyBreachProtocolService.ResolveLifeSupportSpec(st);
                return $"{grade}:{secs}";
            }
            Assert(GradeFor("int_lifesupport_size4_class5") == "A:1500" &&
                   GradeFor("int_lifesupport_size4_class4") == "B:900" &&
                   GradeFor("int_lifesupport_size4_class3") == "C:600" &&
                   GradeFor("int_lifesupport_size4_class2") == "D:450" &&
                   GradeFor("int_lifesupport_size4_class1") == "E:300",
                "Life Support A..E durations must match official timers (25/15/10/7.5/5 min).");

            watcher.ApplyCapiEnrichment(s =>
            {
                s.CommanderName = "CMDR Shepard";
                s.CurrentSystem = "Sol";
                s.BodyName = "Earth";
                s.IsOdyssey = true;
                s.FuelMain = 0.0;
                s.FuelMax = 32.0;
                s.FuelReservoir = 0.01;
                s.HasHullTelemetry = true;
                s.HullHealth = 14.0;
                s.ShipType = "Anaconda";
                s.ShipModules.Add(new ShipModuleItem { Slot = "LifeSupport", Item = "int_lifesupport_size5_class5" });
                s.MaterialsInventory.Add(new MaterialItem { Name = "iron", DisplayName = "Iron", Category = "Raw", Count = 5 });
                s.MaterialsInventory.Add(new MaterialItem { Name = "nickel", DisplayName = "Nickel", Category = "Raw", Count = 4 });
            });

            var (synthCharges, ironCnt, nickelCnt) = CanopyBreachProtocolService.CountOxygenSynthesisCharges(watcher.State);
            Assert(synthCharges == 2 && ironCnt == 5 && nickelCnt == 4,
                $"Expected 2 O2 synthesis charges for 5 Iron + 4 Nickel (got {synthCharges}).");

            // 2. Emergency Rescue snapshot + Code Red warning
            var rescue = EmergencyRescueService.BuildSnapshot(watcher.State, canopy.Current);
            Assert(rescue.IsDistress && rescue.IsCodeRed &&
                   rescue.FuelRatsText.Contains("CODE RED", StringComparison.Ordinal) &&
                   rescue.FuelRatsText.Contains("CMDR Shepard", StringComparison.Ordinal) &&
                   rescue.FuelRatsText.Contains("Sol", StringComparison.Ordinal) &&
                   rescue.HullSealsText.Contains("14", StringComparison.Ordinal),
                $"EmergencyRescueSnapshot formatting failed: FR='{rescue.FuelRatsText}', HS='{rescue.HullSealsText}'.");

            // 3. Canopy Breach Protocol activation, alert emission, zero HTTP when Spansh disabled, synthesis reset, mocked Spansh Repair lookup
            canopy.BreachActivated += alerts.NotifyCanopyBreachProtocol;
            static JsonElement ParseJson(string json)
            {
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.Clone();
            }

            var t0 = DateTimeOffset.UtcNow;
            watcher.ApplyCapiEnrichment(s => s.CockpitBreached = true);
            hub.Publish(new GameJournalEvent("CockpitBreached", t0.AddSeconds(-120), ParseJson("""{"event":"CockpitBreached"}"""), IsHistorical: false));
            for (int i = 0; i < 20 && !canopy.Current.Active; i++)
                await Task.Delay(10);

            Assert(canopy.Current.Active && canopy.Current.LifeSupportGrade == "A" &&
                   canopy.Current.SynthesisChargesAvailable == 2 &&
                   spanshRepairCalls == 0 &&
                   alerts.Alerts.Any(static a => a.AlertId == "cockpit-breach"),
                "CockpitBreached must activate protocol, emit critical alert, and make 0 Spansh HTTP calls when disabled.");

            // Synthesis Life Support must reset remaining time back toward 25:00
            hub.Publish(new GameJournalEvent("Synthesis", DateTimeOffset.UtcNow, ParseJson("""{"Name":"Life Support","Materials":[]}"""), IsHistorical: false));
            Assert(canopy.Current.RemainingSeconds >= 1495,
                $"Life Support synthesis must restore timer to ~1500s (got {canopy.Current.RemainingSeconds}).");

            // Enable Spansh & test mocked Repair station lookup
            cfg.Current.EnableSpanshSystemData = true;
            await canopy.RefreshNearestRepairStationAsync();
            Assert(spanshRepairCalls == 1 &&
                   canopy.Current.NearestRepairSystem == "Shinrarta Dezhra" &&
                   canopy.Current.NearestRepairStation == "Jameson Memorial" &&
                   canopy.Current.GuidanceText.Contains("9.4 Ly", StringComparison.Ordinal),
                $"Spansh repair lookup / distance formatting mismatch: guidance='{canopy.Current.GuidanceText}'.");

            hub.Publish(new GameJournalEvent("SelfDestruct", DateTimeOffset.UtcNow, ParseJson("""{"event":"SelfDestruct"}"""), IsHistorical: false));
            Assert(!canopy.Current.Active, "SelfDestruct must deactivate Canopy Breach protocol.");

            hub.Publish(new GameJournalEvent("CockpitBreached", DateTimeOffset.UtcNow, ParseJson("""{"event":"CockpitBreached"}"""), IsHistorical: false, IsReplay: true));
            Assert(!canopy.Current.Active && spanshRepairCalls == 1,
                "Replay CockpitBreached event must not activate breach protocol or trigger Spansh lookups.");

            hub.Publish(new GameJournalEvent("Docked", DateTimeOffset.UtcNow, ParseJson("""{"StationName":"Jameson Memorial"}"""), IsHistorical: false));
            Assert(!canopy.Current.Active, "Docked must deactivate Canopy Breach protocol.");

            // 4. Odyssey Bartender Safe Sell vs Engineer Unlocks vs Wishlist
            var junkInfo = OdysseyMaterialCatalog.Classify("Genetic Sample", "Genetic Sample");
            var unlockInfo = OdysseyMaterialCatalog.Classify("Opinion Polls", "Opinion Polls");
            var catMediaInfo = OdysseyMaterialCatalog.Classify("Cat Media", "Cat Media");
            var powerRegInfo = OdysseyMaterialCatalog.Classify("Power Regulator", "Power Regulator");
            var wishSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Power Regulator" };
            var wishHitInfo = OdysseyMaterialCatalog.Classify("Power Regulator", "Power Regulator", wishSet);

            Assert(junkInfo.Category == OdysseyMaterialCatalog.CategorySafeSell &&
                   unlockInfo.Category == OdysseyMaterialCatalog.CategoryUnlock &&
                   catMediaInfo.Category == OdysseyMaterialCatalog.CategoryUnlock &&
                   powerRegInfo.Category == OdysseyMaterialCatalog.CategoryEngineering &&
                   wishHitInfo.Category == OdysseyMaterialCatalog.CategoryWishlist,
                "OdysseyMaterialCatalog misclassified Bartender Safe Sell / Engineer Unlock / Wishlist items.");

            var onFootRows = UnifiedDataMerger.BuildUnifiedOnFootInventory(
                [new BackpackItem { Name = "Genetic Sample", DisplayName = "Genetic Sample", Type = "Goods", Count = 3 }],
                [
                    new BackpackItem { Name = "Opinion Polls", DisplayName = "Opinion Polls", Type = "Data", Count = 5 },
                    new BackpackItem { Name = "Power Regulator", DisplayName = "Power Regulator", Type = "Asset", Count = 2 }
                ],
                OdysseyMaterialCatalog.CategorySafeSell,
                wishSet);
            Assert(onFootRows.Count == 1 && onFootRows[0].DisplayName == "Genetic Sample",
                "UnifiedDataMerger safe-sell filter must isolate verified Bartender junk.");

            // 5. Ground Conflict Zone (GCZ) tracker + Relog reminder + Kestrel REST endpoints
            using var gcz = new GroundConflictZoneService(watcher, hub);
            watcher.ApplyCapiEnrichment(s => s.RawFlags2 |= (uint)EliteStatusFlags2.OnFoot);
            var gczStart = DateTimeOffset.UtcNow.AddMinutes(-2);
            hub.Publish(new GameJournalEvent("DropshipDeploy", gczStart, ParseJson("""{"StarSystem":"Sol","Body":"Mars High Outpost"}"""), IsHistorical: false));
            hub.Publish(new GameJournalEvent("FactionKillBond", gczStart.AddSeconds(15), ParseJson("""{"Reward":75000}"""), IsHistorical: false));
            hub.Publish(new GameJournalEvent("FactionKillBond", gczStart.AddSeconds(30), ParseJson("""{"Reward":85000}"""), IsHistorical: false));
            Assert(gcz.Current.Active && gcz.Current.RoundKills == 2 && gcz.Current.RoundBondCredits == 160000,
                $"Expected 2 kills / 160,000 CR in active GCZ round (got {gcz.Current}).");

            gcz.EvaluateRelogReminder(gczStart.AddSeconds(130));
            Assert(gcz.Current.RelogReminderActive, "Idle >= 90s in GCZ round must activate Dropship/Relog reminder.");

            using (var lease = await SharedRestWebHost.LeaseAsync(s =>
            {
                s.CanopyBreach = canopy;
                s.GroundCz = gcz;
            }))
            {
                string emJson = await lease.Http.GetStringAsync($"{lease.BaseUrl}/api/emergency/status");
                string gczJson = await lease.Http.GetStringAsync($"{lease.BaseUrl}/api/gcz/status");
                Assert(emJson.Contains("FuelRatsText", StringComparison.OrdinalIgnoreCase) &&
                       gczJson.Contains("160000", StringComparison.Ordinal),
                    $"Category 11 REST GET mismatch: em={emJson}, gcz={gczJson}");

                var winReq = new HttpRequestMessage(HttpMethod.Post, $"{lease.BaseUrl}/api/gcz/outcome")
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { outcome = "win" }), Encoding.UTF8, "application/json")
                };
                winReq.Headers.Add("Origin", lease.BaseUrl);
                using var winRes = await lease.Http.SendAsync(winReq);
                Assert(winRes.StatusCode == HttpStatusCode.OK && gcz.Current.Wins == 1 && !gcz.Current.Active,
                    $"POST /api/gcz/outcome win failed: {winRes.StatusCode}");
            }
        }
    }

    private static async Task TestV080AntiXenoSmugglingAndRareGoodsAsync()
    {
        using var tempScope = new TempTestDir("cat16");
        string tempDir = tempScope.Path;
        string cfgPath = tempScope.Combine("config.json");

        {
            var cfg = new ConfigService(cfgPath);
            cfg.Current.JournalFolderPath = tempDir;
            cfg.Current.EnableAiCopilot = true;
            cfg.Current.AiActiveProvider = "gemini";
            cfg.Current.AiGeminiApiKey = "stub-key";
            cfg.Current.AiSpeakReplies = false;
            cfg.Current.EnableAxTacticalAlerts = true;
            cfg.Current.EnableSmugglingProtocolAlerts = true;
            cfg.Current.RareGoodsOptimalDistanceLy = 160;

            var hub = new GameEventHub();
            var bindings = new BindingsService(cfg);
            using var inputSim = new InputSimulatorService(bindings, cfg);
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub, autoStart: false);

            using var axSvc = new AntiXenoTacticalService(watcher, hub, cfg);
            using var smuggleSvc = new SmugglingAndRareGoodsService(watcher, hub, cfg);

            var axAlerts = new List<(string Title, string Msg, bool Crit)>();
            axSvc.PriorityVoiceAlertRequested += (t, m, c) => axAlerts.Add((t, m, c));

            var smAlerts = new List<(string Title, string Msg, bool Crit)>();
            smuggleSvc.TacticalAlertRequested += (t, m, c) => smAlerts.Add((t, m, c));

            void EmitLiveJournal(string json)
            {
                watcher.InjectReplayFrame("Journal", json);
                using var doc = JsonDocument.Parse(json);
                string evName = doc.RootElement.GetProperty("event").GetString() ?? "";
                hub.Publish(new GameJournalEvent(evName, DateTimeOffset.UtcNow, doc.RootElement.Clone(), IsHistorical: false));
            }

            // 1. Anti-Xeno (AX) Tactical: caustic + shutdown surge + per-variant bonds
            EmitLiveJournal(
                """{"timestamp":"2026-12-06T22:00:00Z","event":"ReceiveText","From":"Ship","Message":"$AX_CausticDamage;","Message_Localised":"Caustic substance detected on hull"}""");
            Assert(axSvc.CurrentSnapshot.CausticActive &&
                   axAlerts.Any(a => a.Crit && a.Title.Contains("Caustic", StringComparison.OrdinalIgnoreCase)),
                "Expected CausticActive and critical priority alert.");

            EmitLiveJournal(
                """{"timestamp":"2026-12-06T22:00:02Z","event":"Music","MusicTrack":"Thargoid_EMP"}""");
            Assert(axSvc.CurrentSnapshot.ShutdownFieldWarning &&
                   axAlerts.Any(a => a.Crit && a.Title.Contains("Shutdown", StringComparison.OrdinalIgnoreCase)),
                "Expected ShutdownFieldWarning and critical EMP alert.");

            long[] axPayouts = [80_000, 8_000_000, 24_000_000, 40_000_000, 60_000_000];
            foreach (long reward in axPayouts)
            {
                EmitLiveJournal(
                    $"{{\"timestamp\":\"2026-12-06T22:01:00Z\",\"event\":\"FactionKillBond\",\"Reward\":{reward},\"AwardingFaction\":\"PilotsFederation\",\"VictimFaction\":\"$faction_Thargoid;\"}}");
            }

            var axSnap = axSvc.CurrentSnapshot;
            Assert(axSnap.TotalKills == 5 &&
                   axSnap.Scouts == 1 &&
                   axSnap.Cyclops == 1 &&
                   axSnap.Basilisk == 1 &&
                   axSnap.Medusa == 1 &&
                   axSnap.Hydra == 1 &&
                   axSnap.TotalAxBonds == 132_080_000,
                $"AX bond classification mismatch: kills={axSnap.TotalKills}, bonds={axSnap.TotalAxBonds}");

            axSvc.ClearCaustic();
            Assert(!axSvc.CurrentSnapshot.CausticActive && !axSvc.CurrentSnapshot.ShutdownFieldWarning,
                "ClearCaustic() should clear both caustic and shutdown warnings.");

            int axAlertsBeforeReplay = axAlerts.Count;
            using (var repAxCaustic = JsonDocument.Parse("""{"timestamp":"2026-12-06T22:01:30Z","event":"ReceiveText","From":"Ship","Message":"$AX_CausticDamage;"}"""))
            using (var repAxKill = JsonDocument.Parse("""{"timestamp":"2026-12-06T22:01:31Z","event":"FactionKillBond","Reward":80000,"AwardingFaction":"PilotsFederation","VictimFaction":"$faction_Thargoid;"}"""))
            {
                hub.Publish(new GameJournalEvent("ReceiveText", DateTimeOffset.UtcNow, repAxCaustic.RootElement.Clone(), IsHistorical: false, IsReplay: true));
                hub.Publish(new GameJournalEvent("FactionKillBond", DateTimeOffset.UtcNow, repAxKill.RootElement.Clone(), IsHistorical: false, IsReplay: true));
            }
            Assert(!axSvc.CurrentSnapshot.CausticActive &&
                   axSvc.CurrentSnapshot.TotalKills == 5 &&
                   axAlerts.Count == axAlertsBeforeReplay,
                "Replay AX events must not increment live AX kills or raise live caustic alerts.");

            // 2. Preventive Smuggling & Illicit Cargo Protocol
            watcher.InjectReplayFrame("Cargo",
                """{"timestamp":"2026-12-06T22:02:00Z","event":"Cargo","Vessel":"Ship","Count":4,"Inventory":[{"Name":"onionhead","Name_Localised":"Onionhead","Count":4,"Stolen":4}]}""");
            EmitLiveJournal(
                """{"timestamp":"2026-12-06T22:02:01Z","event":"Loadout","Modules":[{"Slot":"TinyHardpoint1","Item":"hpt_heatsinklauncher_tiny","On":true,"Priority":1,"Health":1.0,"AmmoInClip":1,"AmmoInHopper":2}]}""");
            EmitLiveJournal(
                """{"timestamp":"2026-12-06T22:02:02Z","event":"FSDTarget","Name":"Sol","StarClass":"G","SystemSecurity_Localised":"High"}""");
            EmitLiveJournal(
                """{"timestamp":"2026-12-06T22:02:03Z","event":"SupercruiseExit","StarSystem":"Sol","Body":"Abraham Lincoln","BodyType":"Station"}""");

            var smSnap = smuggleSvc.CurrentSmugglingSnapshot;
            Assert(smSnap.HasIllicitCargo &&
                   smSnap.StolenTons == 4 &&
                   smSnap.HeatsinkAmmoRemaining == 3 &&
                   smSnap.RiskLevel == "HIGH" &&
                   smAlerts.Any(a => a.Crit && a.Msg.Contains("Silent Running", StringComparison.Ordinal)),
                $"Smuggling HIGH risk / heatsink mismatch: risk={smSnap.RiskLevel}, stolen={smSnap.StolenTons}, hs={smSnap.HeatsinkAmmoRemaining}");

            // 3. Rare Goods Route Planner (~160 Ly) + Persistence + One-Shot Optimal Alert
            EmitLiveJournal(
                """{"timestamp":"2026-12-06T22:03:00Z","event":"Location","StarSystem":"Lave","StarPos":[0.0,0.0,0.0]}""");
            EmitLiveJournal(
                """{"timestamp":"2026-12-06T22:03:05Z","event":"MarketBuy","Type":"lavianbrandy","Type_Localised":"Lavian Brandy","Count":12,"BuyPrice":3500,"TotalCost":42000}""");

            Assert(smuggleSvc.CurrentRareGoodsSnapshot.ActiveLots == 1 &&
                   smuggleSvc.CurrentRareGoodsSnapshot.TotalTons == 12 &&
                   File.Exists(Path.Combine(tempDir, "rare-goods.json")),
                "Rare goods purchase should persist 1 active lot (12t Lavian Brandy).");

            using (var reloadedRareSvc = new SmugglingAndRareGoodsService(watcher, hub, cfg))
            {
                Assert(reloadedRareSvc.CurrentRareGoodsSnapshot.ActiveLots == 1 &&
                       reloadedRareSvc.CurrentRareGoodsSnapshot.Lots[0].CommodityName == "Lavian Brandy",
                    "Persisted rare goods did not reload cleanly on second service instance.");
            }

            smAlerts.Clear();
            EmitLiveJournal(
                """{"timestamp":"2026-12-06T22:04:00Z","event":"FSDJump","StarSystem":"Witchhaul","StarPos":[165.0,0.0,0.0]}""");
            Assert(smuggleSvc.CurrentSmugglingSnapshot.RiskLevel == "CAUTION",
                $"Jumping without security telemetry should clear stale Sol High destination security (got {smuggleSvc.CurrentSmugglingSnapshot.RiskLevel}).");
            var rgOptimal = smuggleSvc.CurrentRareGoodsSnapshot;
            int rareAlertCountAfterFirstJump = smAlerts.Count(a => a.Title.Contains("Rare Goods", StringComparison.Ordinal));
            Assert(rgOptimal.OptimalReadyCount == 1 &&
                   Math.Abs(rgOptimal.MaxDistanceLy - 165.0) < 0.2 &&
                   rgOptimal.Lots[0].IsOptimalReady &&
                   rareAlertCountAfterFirstJump == 1,
                $"Expected 165.0 Ly optimal ready + 1 alert, got dist={rgOptimal.MaxDistanceLy}, alerts={rareAlertCountAfterFirstJump}");

            // Second jump beyond 160 Ly must NOT duplicate the one-shot optimal range alert
            EmitLiveJournal(
                """{"timestamp":"2026-12-06T22:05:00Z","event":"FSDJump","StarSystem":"Fujin","StarPos":[170.0,0.0,0.0],"SystemSecurity_Localised":"High"}""");
            Assert(smAlerts.Count(a => a.Title.Contains("Rare Goods", StringComparison.Ordinal)) == 1,
                "Rare goods optimal distance alert should fire only once per lot.");

            // 4. Zero-LLM COVAS queries & Kestrel REST endpoints + clean Dispose
            using var galpedia = new GalpediaService(null, Path.Combine(tempDir, "galpedia.json"));
            var stubAi = new StubAiProviderClient();
            using var fx = new TestAiQueryFixture(cfg, galpedia, stubAi);
            fx.Ai.AntiXenoTactical = axSvc;
            fx.Ai.SmugglingAndRareGoods = smuggleSvc;

            var (okAx, repAx) = await fx.Ai.AskAsync("ax status", speakOverride: false);
            var (okSm, repSm) = await fx.Ai.AskAsync("smuggling check", speakOverride: false);
            var (okRg, repRg) = await fx.Ai.AskAsync("rare goods", speakOverride: false);
            Assert(okAx && repAx.Contains("132,080,000", StringComparison.Ordinal) &&
                   okSm && repSm.Contains("HIGH", StringComparison.Ordinal) &&
                   okRg && repRg.Contains("Lavian Brandy", StringComparison.Ordinal) &&
                   stubAi.TextCalls.Count == 0,
                $"Zero-LLM COVAS queries failed or invoked LLM (calls={stubAi.TextCalls.Count}).");

            using (var lease = await SharedRestWebHost.LeaseAsync(s =>
            {
                s.AntiXenoTactical = axSvc;
                s.SmugglingAndRareGoods = smuggleSvc;
            }))
            {
                string axJson = await lease.Http.GetStringAsync($"{lease.BaseUrl}/api/tactical/ax");
                string tradeJson = await lease.Http.GetStringAsync($"{lease.BaseUrl}/api/trade/smuggling-rares");
                Assert(axJson.Contains("132080000", StringComparison.Ordinal) &&
                       tradeJson.Contains("Lavian Brandy", StringComparison.Ordinal),
                    "Web tactical/trade GET endpoints did not serialize expected snapshots.");

                var postResetAx = new HttpRequestMessage(HttpMethod.Post, $"{lease.BaseUrl}/api/tactical/ax/action")
                {
                    Content = new StringContent("{\"action\":\"reset\"}", Encoding.UTF8, "application/json")
                };
                postResetAx.Headers.Add("Origin", lease.BaseUrl);
                using var resetRes = await lease.Http.SendAsync(postResetAx);
                Assert(resetRes.StatusCode == HttpStatusCode.OK && axSvc.CurrentSnapshot.TotalKills == 0,
                    "POST /api/tactical/ax/action reset did not clear AX kills.");
            }

            EmitLiveJournal(
                """{"timestamp":"2026-12-06T22:06:00Z","event":"MarketSell","Type":"lavianbrandy","Count":12,"SellPrice":18500,"TotalSale":222000}""");
            Assert(smuggleSvc.CurrentRareGoodsSnapshot.ActiveLots == 0,
                "MarketSell of all 12t Lavian Brandy should remove the tracked lot.");

            // 5. Block 5 regressions: MarketBuy without coordinates (HasOriginCoords=false) & Unknown non-merge
            using var isolatedScope = new TempTestDir("b5_smuggle_iso");
            var isolatedCfg = new ConfigService(isolatedScope.Combine("cfg.json"));
            using var isolatedWatcher = new EliteFileWatcherService(isolatedCfg, inputSim, new GameEventHub(), autoStart: false);
            var isolatedHub = new GameEventHub();
            using var isolatedRare = new SmugglingAndRareGoodsService(isolatedWatcher, isolatedHub, isolatedCfg, isolatedScope.Combine("rare.json"));
            isolatedHub.Publish(new GameJournalEvent("MarketBuy", DateTimeOffset.UtcNow,
                JsonDocument.Parse("""{"Type":"lavianbrandy","Type_Localised":"Lavian Brandy","Count":2,"BuyPrice":3500}""").RootElement.Clone(),
                IsHistorical: false));
            isolatedHub.Publish(new GameJournalEvent("MarketBuy", DateTimeOffset.UtcNow,
                JsonDocument.Parse("""{"Type":"lavianbrandy","Type_Localised":"Lavian Brandy","Count":3,"BuyPrice":3600}""").RootElement.Clone(),
                IsHistorical: false));
            isolatedHub.Publish(new GameJournalEvent("FSDJump", DateTimeOffset.UtcNow,
                JsonDocument.Parse("""{"StarSystem":"Sol","StarPos":[0.0,0.0,0.0]}""").RootElement.Clone(),
                IsHistorical: false));
            isolatedHub.Publish(new GameJournalEvent("FSDJump", DateTimeOffset.UtcNow,
                JsonDocument.Parse("""{"StarSystem":"Colonia","StarPos":[20000.0,0.0,0.0]}""").RootElement.Clone(),
                IsHistorical: false));
            Assert(isolatedRare.CurrentRareGoodsSnapshot.ActiveLots == 2 &&
                   isolatedRare.CurrentRareGoodsSnapshot.MaxDistanceLy == 0,
                $"Rare goods bought without coordinates in Unknown system must not merge or compute distance from (0,0,0) (lots={isolatedRare.CurrentRareGoodsSnapshot.ActiveLots}, maxDist={isolatedRare.CurrentRareGoodsSnapshot.MaxDistanceLy}).");

            axSvc.Dispose();
            axSvc.Dispose();
            smuggleSvc.Dispose();
            smuggleSvc.Dispose();
        }
    }

}
