// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Tests/Suites/TacticalAndSurvivalTests.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Regression suites for tactical combat, smuggling, rare goods, AX, rescue, canopy, Powerplay, and Wing.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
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
            await using var webScope = await TestWebServerScope.StartAsync(cfg, attach: s =>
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

            // 3. Real Host (/ws/wing) <-> Client WingSync E2EE + pinned SHA-256 cert + REST APIs + duplicate-nonce replay defense
            WingSyncService? hostWing = null;
            try
            {
                hostCfg.Current.EnableWingSync = true;
                hostCfg.Current.WingSyncMode = "host";
                hostCfg.Current.WingSyncRoomId = "sqn-alpha";
                hostCfg.Current.WingSyncSecretKey = psk;

                await using var hostScope = await TestWebServerScope.StartAsync(
                    hostCfg,
                    accessMode: "local",
                    attachWithStack: (st, s) =>
                    {
                        hostWing?.Dispose();
                        hostWing = new WingSyncService(hostCfg, st.Watcher, st.Hub);

                        st.Watcher.ApplyCapiEnrichment(w =>
                        {
                            w.CommanderName = "CMDR Host";
                            w.ShipName = "Valkyrie";
                            w.CurrentSystem = "Sol";
                            w.BodyName = "Sol A 1";
                        });
                        hostWing.ConfigureFromConfig();

                        s.PowerplayTactical = ppService;
                        s.WingSync = hostWing;
                    });
                Assert(!string.IsNullOrWhiteSpace(hostWing!.Current.LocalCertFingerprint),
                    "Host certificate SHA-256 fingerprint should populate after Kestrel starts.");

                // Duplicate-nonce replay rejection on WingSyncService
                byte[] validReplayEnvelope = WingSyncCrypto.EncryptEnvelope(psk, "sqn-alpha", """{"commander":"CMDR Replay","starSystem":"Sol"}""", DateTimeOffset.UtcNow);
                Assert(hostWing.TryAcceptVerifiedPeerEnvelopeForTest(validReplayEnvelope, psk, "sqn-alpha"),
                    "First valid WingSync envelope submission must succeed.");
                Assert(!hostWing.TryAcceptVerifiedPeerEnvelopeForTest(validReplayEnvelope, psk, "sqn-alpha"),
                    "Second submission with duplicate nonce must be rejected as replay.");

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
                clientCfg.Current.WingSyncRelayUrl = $"wss://127.0.0.1:{hostScope.Port}/ws/wing";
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

                string ppApi = await hostScope.Http.GetStringAsync($"{hostScope.BaseUrl}/api/powerplay/tactical");
                string wingApi = await hostScope.Http.GetStringAsync($"{hostScope.BaseUrl}/api/wing/status");
                Assert(ppApi.Contains("Aisling Duval", StringComparison.Ordinal), $"/api/powerplay/tactical mismatch: {ppApi}");
                Assert(wingApi.Contains("CMDR Wingmate", StringComparison.Ordinal), $"/api/wing/status mismatch: {wingApi}");
            }
            finally
            {
                hostWing?.Dispose();
            }

            // 4. BGS Watchlist Post-Tick Evolution: baseline persistence, delta/state/conflict detection, AlertService, and tick auto-refresh
            int bgsPhase = 0;
            int tickPhase = 0;
            using var httpScope = new MockHttpScope((req, _) =>
            {
                string url = req.RequestUri?.ToString() ?? "";
                if (url.Contains("tick.edcd.io", StringComparison.OrdinalIgnoreCase))
                {
                    string tickIso = Volatile.Read(ref tickPhase) == 0 ? "\"2026-12-06T12:00:00Z\"" : "\"2026-12-06T16:30:00Z\"";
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
                    string bgsJson = Volatile.Read(ref bgsPhase) == 0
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
            using var bgsGalaxy = new GalaxyStatusService(autoStart: false);
            await bgsGalaxy.RefreshAsync();

            using (var bgs1 = new EliteBgsWatchlistService(bgsCfg, bgsWatcher, galaxyStatus: bgsGalaxy, historyFilePath: bgsHistoryPath))
            {
                var (ok1, items1, _) = await bgs1.RefreshAsync();
                Assert(ok1 && items1.Count == 1 && items1[0].InfluencePercent == 45.0, "Initial BGS baseline fetch failed.");
                Assert(File.Exists(bgsHistoryPath), "BGS baseline history file must persist on disk.");
            }

            Volatile.Write(ref bgsPhase, 1);
            var changeEvents = new List<BgsWatchChangeEvent>();
            object changeSync = new();
            var changeAlertTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var bgs2 = new EliteBgsWatchlistService(bgsCfg, bgsWatcher, galaxyStatus: bgsGalaxy, historyFilePath: bgsHistoryPath))
            {
                bgs2.ChangeDetected += ch =>
                {
                    lock (changeSync)
                        changeEvents.Add(ch);
                    bgsAlerts.NotifyBgsWatchlistChange(ch);
                    changeAlertTcs.TrySetResult(true);
                };

                // Simulate galaxy BGS tick advancing -> automatic tick-triggered refresh!
                Volatile.Write(ref tickPhase, 1);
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
                int changeCount;
                lock (changeSync)
                    changeCount = changeEvents.Count;
                Assert(changeCount >= 1 && bgs2.RecentChanges.Count >= 1 &&
                       bgsAlerts.Alerts.Any(static a => a.AlertId == "bgs-watchlist-change"),
                    "BGS post-tick change must fire ChangeDetected and emit a bgs-watchlist-change AlertService notification.");
            }
        }
    }

    private static async Task TestV080EmergencyRescueCanopyBreachBartenderAndGczAsync()
    {
        using var tempScope = new TempTestDir("v080_c11");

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
                s.HasFuelTelemetry = true;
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

            // Re-activate live breach then verify Docked transitions Active: true -> false
            hub.Publish(new GameJournalEvent("CockpitBreached", DateTimeOffset.UtcNow, ParseJson("""{"event":"CockpitBreached"}"""), IsHistorical: false));
            Assert(canopy.Current.Active, "Live CockpitBreached must re-activate Canopy Breach protocol before Docked check.");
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

                using var winReq = new HttpRequestMessage(HttpMethod.Post, $"{lease.BaseUrl}/api/gcz/outcome")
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

                using var postResetAx = new HttpRequestMessage(HttpMethod.Post, $"{lease.BaseUrl}/api/tactical/ax/action")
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
            var isolatedHub = new GameEventHub();
            using var isolatedWatcher = new EliteFileWatcherService(isolatedCfg, inputSim, isolatedHub, autoStart: false);
            using var isolatedRare = new SmugglingAndRareGoodsService(isolatedWatcher, isolatedHub, isolatedCfg, isolatedScope.Combine("rare.json"));
            using (var buy1Doc = JsonDocument.Parse("""{"Type":"lavianbrandy","Type_Localised":"Lavian Brandy","Count":2,"BuyPrice":3500}"""))
                isolatedHub.Publish(new GameJournalEvent("MarketBuy", DateTimeOffset.UtcNow, buy1Doc.RootElement.Clone(), IsHistorical: false));
            using (var buy2Doc = JsonDocument.Parse("""{"Type":"lavianbrandy","Type_Localised":"Lavian Brandy","Count":3,"BuyPrice":3600}"""))
                isolatedHub.Publish(new GameJournalEvent("MarketBuy", DateTimeOffset.UtcNow, buy2Doc.RootElement.Clone(), IsHistorical: false));
            using (var jumpSolDoc = JsonDocument.Parse("""{"StarSystem":"Sol","StarPos":[0.0,0.0,0.0]}"""))
                isolatedHub.Publish(new GameJournalEvent("FSDJump", DateTimeOffset.UtcNow, jumpSolDoc.RootElement.Clone(), IsHistorical: false));
            using (var jumpColDoc = JsonDocument.Parse("""{"StarSystem":"Colonia","StarPos":[20000.0,0.0,0.0]}"""))
                isolatedHub.Publish(new GameJournalEvent("FSDJump", DateTimeOffset.UtcNow, jumpColDoc.RootElement.Clone(), IsHistorical: false));
            Assert(isolatedRare.CurrentRareGoodsSnapshot.ActiveLots == 2 &&
                   isolatedRare.CurrentRareGoodsSnapshot.MaxDistanceLy == 0,
                $"Rare goods bought without coordinates in Unknown system must not merge or compute distance from (0,0,0) (lots={isolatedRare.CurrentRareGoodsSnapshot.ActiveLots}, maxDist={isolatedRare.CurrentRareGoodsSnapshot.MaxDistanceLy}).");

            // 6. Block 7 regression checks (EmergencyRescue, CanopyBreach, AntiXeno, WingSync)
            VerifyBlock7SurvivalRegressions(isolatedScope.Path, isolatedCfg, inputSim);

            axSvc.Dispose();
            axSvc.Dispose();
            smuggleSvc.Dispose();
            smuggleSvc.Dispose();
        }
    }

    private static void VerifyBlock7SurvivalRegressions(string tempDir, ConfigService cfg, InputSimulatorService inputSim)
    {
        // EmergencyRescueService: !HasFuelTelemetry must NOT trigger Code Red
        var noFuelSnap = EmergencyRescueService.BuildSnapshot(new ShipState { HasFuelTelemetry = false, FuelMain = 0, FuelMax = 32, FuelReservoir = 0 });
        Assert(!noFuelSnap.IsCodeRed && !noFuelSnap.IsDistress,
            "EmergencyRescueService must not trigger Code Red when HasFuelTelemetry is false.");

        // CanopyBreachProtocolService: 5s grace window ignores stale !state.CockpitBreached right after CockpitBreached event
        var cHub = new GameEventHub();
        using var cWatcher = new EliteFileWatcherService(cfg, inputSim, cHub, autoStart: false);
        using var cSpansh = new SpanshSystemDataService(cfg, cWatcher);
        using var cAuto = new ShipAutonomyService(cWatcher);
        using (var cSvc = new CanopyBreachProtocolService(cfg, cWatcher, cHub, cSpansh, cAuto))
        {
            cWatcher.ApplyCapiEnrichment(s => s.CockpitBreached = false);
            cHub.Publish(new GameJournalEvent("CockpitBreached", DateTimeOffset.UtcNow, ParseJson("""{"event":"CockpitBreached"}"""), IsHistorical: false));
            cWatcher.ApplyCapiEnrichment(s => s.CockpitBreached = false);
            Assert(cSvc.GetSnapshot(hideLocation: true).Active,
                "CanopyBreachProtocolService must preserve active breach during the 5s grace window against stale Status.json.");
        }

        // AntiXenoTacticalService: ignores player chat & caustic-removed messages, brief OverHeating does not clear caustic
        var axHub = new GameEventHub();
        using var axWatcher = new EliteFileWatcherService(cfg, inputSim, axHub, autoStart: false);
        using (var axSvc = new AntiXenoTacticalService(axWatcher, axHub, cfg))
        {
            axHub.Publish(new GameJournalEvent("ReceiveText", DateTimeOffset.UtcNow, ParseJson("""{"Channel":"local","From":"CMDR Troll","Message":"Caustic substance detected"}"""), IsHistorical: false));
            Assert(!axSvc.CurrentSnapshot.CausticActive, "AntiXenoTacticalService must ignore local player chat.");

            axHub.Publish(new GameJournalEvent("ReceiveText", DateTimeOffset.UtcNow, ParseJson("""{"Channel":"npc","From":"$COVAS","Message":"Caustic substance detected"}"""), IsHistorical: false));
            Assert(axSvc.CurrentSnapshot.CausticActive, "AntiXenoTacticalService must activate caustic on valid NPC cue.");

            axWatcher.ApplyCapiEnrichment(s => s.RawFlags |= (uint)EliteStatusFlags.OverHeating);
            Assert(axSvc.CurrentSnapshot.CausticActive, "AntiXenoTacticalService must not clear caustic on a single instant OverHeating flag.");

            axHub.Publish(new GameJournalEvent("ReceiveText", DateTimeOffset.UtcNow, ParseJson("""{"Channel":"npc","From":"$COVAS","Message":"Caustic substance removed"}"""), IsHistorical: false));
            Assert(!axSvc.CurrentSnapshot.CausticActive, "AntiXenoTacticalService must clear caustic on 'Caustic substance removed'.");
        }

        // WingSyncService: Base64 whitespace replay bypass rejected, malformed CertFingerprint rejected, privacy redaction
        string wingKey = WingSyncService.GenerateSecretKey();
        var wHub = new GameEventHub();
        using var wWatcher = new EliteFileWatcherService(cfg, inputSim, wHub, autoStart: false);
        using (var wSvc = new WingSyncService(cfg, wWatcher, wHub))
        {
            lock (ConfigService.StateSyncRoot)
            {
                cfg.Current.EnableWingSync = true;
                cfg.Current.WingSyncMode = "host";
                cfg.Current.WingSyncRoomId = "ROOM7";
                cfg.Current.WingSyncSecretKey = wingKey;
            }
            wSvc.ConfigureFromConfig();
            byte[] env = WingSyncCrypto.EncryptEnvelope(wingKey, "ROOM7", """{"commander":"CMDR Wing1","shipName":"Krait","starSystem":"Merope","hullPct":100,"shieldPct":100,"shieldsUp":true}""");
            Assert(wSvc.TryAcceptVerifiedPeerEnvelopeForTest(env, wingKey, "ROOM7"),
                "WingSyncService should accept first valid encrypted envelope.");

            string tamperedJson = Encoding.UTF8.GetString(env).Replace("\"n\":\"", "\"n\":\" ", StringComparison.Ordinal);
            byte[] tamperedEnv = Encoding.UTF8.GetBytes(tamperedJson);
            Assert(!wSvc.TryAcceptVerifiedPeerEnvelopeForTest(tamperedEnv, wingKey, "ROOM7"),
                "WingSyncService must reject Base64-whitespace-mutated replay envelope.");

            var maskedWing = wSvc.GetSnapshot(hideLocation: true, hideTargetsAndCmdr: true);
            Assert(maskedWing.RoomId == StreamerPrivacyService.RedactedTag &&
                   maskedWing.Members.All(m => m.Commander == StreamerPrivacyService.RedactedTag && m.StarSystem == StreamerPrivacyService.RedactedTag),
                "WingSyncService.GetSnapshot must redact room and peer commander/system when privacy is enabled.");
        }

        // B7-P2.1 ShipAutonomyService stock FSD fallback, OutfittingBuildComparator size limit & StarSystem change, RebuyAudit CoverageMultiplier redaction
        using (var saWatcher = new EliteFileWatcherService(cfg, inputSim, new GameEventHub(), autoStart: false))
        {
            saWatcher.ApplyCapiEnrichment(s =>
            {
                s.RawFlags = (uint)EliteStatusFlags.InMainShip;
                s.UnladenMassTons = 400;
                s.MaxJumpRangeLy = 40;
                s.FuelMain = 32;
                s.FuelMax = 32;
                s.FsdMaxFuelPerJumpTons = 0;
                s.ShipModules = [new ShipModuleItem { Slot = "FrameShiftDrive", Item = "int_hyperdrive_size6_class5" }];
            });
            using var saSvc = new ShipAutonomyService(saWatcher);
            var saSnap = saSvc.UpdateFromState(saWatcher.State, DateTimeOffset.UtcNow);
            Assert(saSnap.MaxJumpsRemaining == 4,
                $"ShipAutonomyService must estimate 8.0t/jump for stock 6A FSD (32t / 8t = 4 jumps, got {saSnap.MaxJumpsRemaining}).");
        }
        Assert(!OutfittingBuildComparatorService.TryImportTargetBuild(new string('A', 260_000), out _, out _, out _, out _),
            "OutfittingBuildComparatorService.TryImportTargetBuild must reject oversized raw input.");
        using (var obWatcher = new EliteFileWatcherService(cfg, inputSim, new GameEventHub(), autoStart: false))
        using (var obSvc = new OutfittingBuildComparatorService(cfg, obWatcher))
        {
            obWatcher.ApplyCapiEnrichment(s => s.Outfitting = new OutfittingSnapshot { MarketId = 1, StationName = "Carrier", StarSystem = "Sol" });
            obWatcher.ApplyCapiEnrichment(s => s.Outfitting = new OutfittingSnapshot { MarketId = 1, StationName = "Carrier", StarSystem = "Achenar" });
            Assert(obSvc.Current.StarSystem == "Achenar",
                $"OutfittingBuildComparatorService must refresh when StarSystem changes (got '{obSvc.Current.StarSystem}').");
        }
        using (var rbWatcher = new EliteFileWatcherService(cfg, inputSim, new GameEventHub(), autoStart: false))
        using (var rbSvc = new RebuyAuditService(cfg, rbWatcher, new GameEventHub()))
        {
            rbWatcher.ApplyCapiEnrichment(s => { s.Credits = 50_000_000; s.ShipRebuyCost = 10_000_000; });
            var maskedRb = rbSvc.GetSnapshot(hideCredits: true);
            Assert(maskedRb.CoverageRatio == 0 && maskedRb.Credits == 0 && maskedRb.RebuyCost == 0,
                "RebuyAuditService.GetSnapshot(hideCredits: true) must zero CoverageRatio.");
        }

        // B7-P2.2 StoredModulesOptimizer unknown "---" != "Here"; PadSizeGuard "---" DestinationSystem fallback
        var smSnap = StoredModulesOptimizerService.Analyze(new ShipState
        {
            CurrentSystem = "---",
            StoredModules = [new StoredModuleItem { Name = "int_hyperdrive_size5_class5", DisplayName = "5A FSD", StarSystem = "---", StationName = "Remote Dock" }]
        });
        Assert(smSnap.FilteredRows.Count == 1 && smSnap.FilteredRows[0].TransferDisplay == "Remote",
            $"StoredModulesOptimizerService must not mark unknown '---' system as Here (got '{smSnap.FilteredRows.FirstOrDefault()?.TransferDisplay}').");
        var pgSnap = PadSizeGuardEvaluator.Evaluate(
            new ShipState { ShipType = "Anaconda", CurrentSystem = "Sol", DestinationSystem = "---", DestinationName = "Tiny Hub" },
            "en-GB",
            new SpanshSystemSnapshot { Name = "Sol", Stations = [new SpanshStationSummary("Tiny Hub", "Outpost", "", 100, "")] });
        Assert(pgSnap.HasConflicts,
            "PadSizeGuardEvaluator must fall back to CurrentSystem when DestinationSystem is '---'.");

        // B7-P2.3 AsteroidRespawnService must not overwrite existing corrupt file on initial adoption
        string arDir = Path.Combine(tempDir, "ar-corrupt");
        Directory.CreateDirectory(arDir);
        string arFile = Path.Combine(arDir, AsteroidRespawnService.FileName);
        File.WriteAllText(arFile, "{corrupt");
        using (var arSvc = new AsteroidRespawnService(Path.Combine(tempDir, "ar-src"), () => new ShipState { CurrentSystem = "Sol" }))
        {
            arSvc.MarkRingMined("laser", "Sol A 1", "Platinum");
            arSvc.SwitchCommanderDirectory(arDir, isInitialAdoption: true);
        }
        Assert(File.ReadAllText(arFile) == "{corrupt",
            "AsteroidRespawnService.SwitchCommanderDirectory must not overwrite an existing corrupt file.");

        // B7-P2.4 Streamer Privacy on SmugglingAndRareGoodsService.BuildRareGoodsSummary & AntiXenoTacticalService.BuildVoiceSummary
        lock (ConfigService.StateSyncRoot)
        {
            cfg.Current.StreamerPrivacyEnabled = true;
            cfg.Current.StreamerPrivacyScope = "global";
            cfg.Current.StreamerPrivacyHideLocation = true;
            cfg.Current.StreamerPrivacyHideCredits = true;
            cfg.Current.StreamerPrivacyRedactAlertsAndTts = true;
        }
        var rgHub = new GameEventHub();
        using (var rgWatcher = new EliteFileWatcherService(cfg, inputSim, rgHub, autoStart: false))
        using (var rgSvc = new SmugglingAndRareGoodsService(rgWatcher, rgHub, cfg, Path.Combine(tempDir, "rare-p2.json")))
        {
            rgWatcher.ApplyCapiEnrichment(s => { s.CurrentSystem = "SecretRareSys"; s.StarPos = [1, 2, 3]; });
            rgHub.Publish(new GameJournalEvent("MarketBuy", DateTimeOffset.UtcNow, ParseJson("""{"Type":"lavianbrandy","Count":5,"BuyPrice":1000}"""), IsHistorical: false));
            string rgSummary = rgSvc.BuildRareGoodsSummary();
            Assert(!rgSummary.Contains("SecretRareSys", StringComparison.OrdinalIgnoreCase) &&
                   rgSummary.Contains(StreamerPrivacyService.RedactedTag, StringComparison.Ordinal),
                $"BuildRareGoodsSummary must redact origin system under privacy (got '{rgSummary}').");
        }
        var axpHub = new GameEventHub();
        using (var axpWatcher = new EliteFileWatcherService(cfg, inputSim, axpHub, autoStart: false))
        using (var axpSvc = new AntiXenoTacticalService(axpWatcher, axpHub, cfg))
        {
            axpHub.Publish(new GameJournalEvent("FactionKillBond", DateTimeOffset.UtcNow, ParseJson("""{"VictimFaction":"Thargoid","AwardingFaction":"$Faction_AX","Reward":8000000}"""), IsHistorical: false));
            string axSummary = axpSvc.BuildVoiceSummary();
            Assert(!axSummary.Contains("8,000,000", StringComparison.Ordinal),
                $"AntiXenoTacticalService.BuildVoiceSummary must omit credit totals under privacy (got '{axSummary}').");
        }
        lock (ConfigService.StateSyncRoot)
        {
            cfg.Current.StreamerPrivacyEnabled = false;
            cfg.Current.StreamerPrivacyHideLocation = false;
            cfg.Current.StreamerPrivacyHideCredits = false;
            cfg.Current.StreamerPrivacyRedactAlertsAndTts = false;
        }

        // v1.1.0: Nearby Rare Goods Catalog integrity, 3D proximity sorting, filters, and COVAS summary
        {
            var entries = RareGoodsFinderCatalog.Entries;
            Assert(entries.Length == 95, $"Expected 95 curated RareGoodsFinderCatalog entries, got {entries.Length}.");
            Assert(entries.Select(static e => e.CommodityName).Distinct(StringComparer.OrdinalIgnoreCase).Count() == entries.Length,
                "RareGoodsFinderCatalog entries must have unique commodity names.");
            Assert(entries.All(static e =>
                !string.IsNullOrWhiteSpace(e.SystemName) &&
                !string.IsNullOrWhiteSpace(e.StationName) &&
                e.PadSize is "L" or "M" &&
                e.DistanceToArrivalLs > 0 &&
                e.TypicalAllocationTons > 0 &&
                double.IsFinite(e.X) && double.IsFinite(e.Y) && double.IsFinite(e.Z)),
                "Every RareGoodsFinderCatalog entry must have valid strings, pad L/M, positive LS/alloc, and finite 3D coords.");

            // Proximity from Lave should place Lavian Brandy first at 0.0 LY.
            var fromLave = RareGoodsFinderCatalog.FindNearby([75.75, 48.75, 70.75], maxDistanceLy: 50, requireLargePad: true, maxArrivalLs: 5000);
            Assert(fromLave.Count > 0 &&
                   fromLave[0].CommodityName == "Lavian Brandy" &&
                   fromLave[0].DistanceLy == 0.0,
                $"Expected Lavian Brandy first at 0.0 LY from Lave (got '{fromLave.FirstOrDefault()?.CommodityName}' at {fromLave.FirstOrDefault()?.DistanceLy}).");

            // maxArrivalLs filter excludes Hutton Orbital (6,395,198 LS) while maxArrivalLs=0 includes it.
            var huttonShort = RareGoodsFinderCatalog.FindNearby([0, 0, 0], maxDistanceLy: 20, maxArrivalLs: 5000, query: "Hutton");
            var huttonAll = RareGoodsFinderCatalog.FindNearby([0, 0, 0], maxDistanceLy: 20, maxArrivalLs: 0, query: "Hutton");
            Assert(huttonShort.Count == 0 && huttonAll.Any(static i => i.CommodityName == "The Hutton Mug"),
                "maxArrivalLs filter must exclude Hutton Orbital when <= 5000 LS and include it when 0 (unlimited).");

            // excludePermit toggles Shinrarta Dezhra (Waters of Shintara).
            var shintaraExcluded = RareGoodsFinderCatalog.FindNearby([55.71875, 17.59375, 27.15625], maxDistanceLy: 10, excludePermit: true, query: "Shintara");
            var shintaraIncluded = RareGoodsFinderCatalog.FindNearby([55.71875, 17.59375, 27.15625], maxDistanceLy: 10, excludePermit: false, query: "Shintara");
            Assert(shintaraExcluded.Count == 0 && shintaraIncluded.Count == 1 && shintaraIncluded[0].PermitRequired,
                "excludePermit must hide permit-locked systems by default and show them when disabled.");

            // excludeIllegal toggles restricted items (Onionhead).
            var illegalExcluded = RareGoodsFinderCatalog.FindNearby([12.46875, -66.71875, -22.90625], maxDistanceLy: 10, excludeIllegal: true, query: "Onionhead");
            var illegalIncluded = RareGoodsFinderCatalog.FindNearby([12.46875, -66.71875, -22.90625], maxDistanceLy: 10, excludeIllegal: false, query: "Onionhead");
            Assert(illegalExcluded.Count == 0 && illegalIncluded.Any(static i => i.CommodityName == "Onionhead" && i.RestrictedOrIllegal),
                "excludeIllegal must hide restricted commodities when enabled.");

            // requireLargePad excludes M-only stations (Crom / Hutton / Karetii).
            var mediumOnlyCheck = RareGoodsFinderCatalog.FindNearby([-125.59375, 44.03125, 78.40625], maxDistanceLy: 5, requireLargePad: true, query: "Karetii");
            Assert(mediumOnlyCheck.Count == 0, "requireLargePad must exclude M-only outpost Karetii Couture.");

            // BuildNearbySummary falls back cleanly to Sol when starPos is null.
            string solSummary = RareGoodsFinderCatalog.BuildNearbySummary(null, null);
            Assert(solSummary.Contains("from Sol", StringComparison.Ordinal) && solSummary.Contains("Indi Bourbon", StringComparison.Ordinal),
                $"BuildNearbySummary Sol fallback unexpected: '{solSummary}'.");

            // Cross-catalog parity: every Finder commodity resolves cleanly through HUDnopy.Models.RareGoodsCatalog for live tracking.
            var unresolved = entries
                .Where(static e => !RareGoodsCatalog.TryGetDisplayName(e.CommodityName, null, out _, out _))
                .Select(static e => e.CommodityName)
                .ToList();
            Assert(unresolved.Count == 0,
                $"Every RareGoodsFinderCatalog entry must exist in RareGoodsCatalog for tracking (missing: {string.Join(", ", unresolved)}).");
        }

        // B7-P2.5 Non-object JSON resilience & SessionLedger BackpackChange Count overflow clamp
        var arrElem = ParseJson("[]");
        var slHub = new GameEventHub();
        using (var slSvc = new SessionLedgerService(slHub, Path.Combine(tempDir, "ledger-p2.json")))
        {
            slSvc.RecordEvent("Bounty", arrElem, DateTimeOffset.UtcNow);
            slSvc.RecordEvent("BackpackChange", ParseJson("""{"Added":[{"Type":"Data","Name":"test_data","Count":999999999999}]}"""), DateTimeOffset.UtcNow);
            Assert(slSvc.GetSnapshot().RareMaterialsCollected == int.MaxValue,
                "SessionLedgerService must clamp BackpackChange Count > int.MaxValue without overflow.");
        }
        Assert(MiningProspectorEvaluator.Evaluate(arrElem, cfg.Current).VerdictCode == "SKIP",
            "MiningProspectorEvaluator.Evaluate must safely skip non-object JSON.");
        var nonObjHub = new GameEventHub();
        using (var nonObjWatcher = new EliteFileWatcherService(cfg, inputSim, nonObjHub, autoStart: false))
        using (var nonObjSpansh = new SpanshSystemDataService(cfg, nonObjWatcher))
        using (var nonObjAuto = new ShipAutonomyService(nonObjWatcher))
        using (var nonObjAfk = new AfkGuardianService(nonObjWatcher, nonObjHub))
        using (var nonObjCanopy = new CanopyBreachProtocolService(cfg, nonObjWatcher, nonObjHub, nonObjSpansh, nonObjAuto))
        using (var nonObjPm = new CombatPostMortemService(Path.Combine(tempDir, "pm-p2"), nonObjWatcher, nonObjHub))
        using (var nonObjCqc = new CqcTrackerService(Path.Combine(tempDir, "cqc-p2"), nonObjWatcher, nonObjHub))
        using (var nonObjNot = new NotorietyTrackerService(Path.Combine(tempDir, "not-p2"), nonObjWatcher, nonObjHub))
        using (var nonObjSlf = new SlfCrewTrackerService(Path.Combine(tempDir, "slf-p2"), nonObjWatcher, nonObjHub))
        using (var nonObjTe = new TacticalEncounterService(nonObjHub, nonObjWatcher, Path.Combine(tempDir, "te-p2.json")))
        using (var nonObjCar = new CarrierOperationsAnalyticsService(cfg, nonObjWatcher, nonObjHub))
        {
            nonObjAfk.SetEnabled(true);
            nonObjHub.Publish(new GameJournalEvent("ShieldState", DateTimeOffset.UtcNow, arrElem, IsHistorical: false));
            nonObjHub.Publish(new GameJournalEvent("HullDamage", DateTimeOffset.UtcNow, arrElem, IsHistorical: false));
            nonObjHub.Publish(new GameJournalEvent("Synthesis", DateTimeOffset.UtcNow, arrElem, IsHistorical: false));
            nonObjHub.Publish(new GameJournalEvent("Resurrect", DateTimeOffset.UtcNow, arrElem, IsHistorical: false));
            nonObjHub.Publish(new GameJournalEvent("Statistics", DateTimeOffset.UtcNow, arrElem, IsHistorical: false));
            nonObjHub.Publish(new GameJournalEvent("LaunchFighter", DateTimeOffset.UtcNow, arrElem, IsHistorical: false));
            nonObjHub.Publish(new GameJournalEvent("ShipTargeted", DateTimeOffset.UtcNow, arrElem, IsHistorical: false));
            nonObjHub.Publish(new GameJournalEvent("CarrierTradeOrder", DateTimeOffset.UtcNow, arrElem, IsHistorical: false));
        }

        // B7-P2.6 NotorietyTrackerService replay gap does not decay notoriety on exit
        var nrHub = new GameEventHub();
        using (var nrWatcher = new EliteFileWatcherService(cfg, inputSim, nrHub, autoStart: false))
        using (var nrSvc = new NotorietyTrackerService(Path.Combine(tempDir, "not-replay"), nrWatcher, nrHub))
        {
            nrSvc.SetNotoriety(2);
            nrWatcher.ApplyCapiEnrichment(s => s.IsGameDetected = true);
            nrWatcher.SetReplayMode(true);
            nrWatcher.ApplyCapiEnrichment(s => s.IsGameDetected = true);
            nrWatcher.SetReplayMode(false);
            Assert(nrSvc.GetSnapshot().RemainingCurrentPointSeconds >= NotorietyTrackerService.SecondsPerPoint - 2.0,
                "NotorietyTrackerService must reset active tick anchor during replay mode.");
        }

        // B7-P2.7 CombatPostMortem short-token word boundary ("Sol" vs "Solar") & Powerplay uninhabited economy reset
        var pmHub = new GameEventHub();
        using (var pmWatcher = new EliteFileWatcherService(cfg, inputSim, pmHub, autoStart: false))
        using (var pmSvc = new CombatPostMortemService(Path.Combine(tempDir, "pm-redact"), pmWatcher, pmHub))
        {
            pmWatcher.ApplyCapiEnrichment(s => { s.CurrentSystem = "Sol"; s.ShipName = "SolRunner"; });
            pmHub.Publish(new GameJournalEvent("UnderAttack", DateTimeOffset.UtcNow, ParseJson("""{"Target":"Solar Pirate"}"""), IsHistorical: false));
            pmHub.Publish(new GameJournalEvent("ShieldState", DateTimeOffset.UtcNow, ParseJson("""{"ShieldsUp":false}"""), IsHistorical: false));
            var pmRedacted = pmSvc.GetSnapshot(hideSensitiveLocation: true, hideTargetsAndCmdr: false, hideCredits: true);
            Assert(pmRedacted.LatestReport is not null &&
                   pmRedacted.LatestReport.PrimaryAttacker.Contains("Solar Pirate", StringComparison.Ordinal),
                $"CombatPostMortem redaction must use word boundaries for short system names (got '{pmRedacted.LatestReport?.PrimaryAttacker}').");
        }
        var ppHub = new GameEventHub();
        using (var ppSvc = new PowerplayTacticalService(ppHub))
        {
            ppHub.Publish(new GameJournalEvent("PowerplayJoin", DateTimeOffset.UtcNow, ParseJson("""{"Power":"Aisling Duval"}"""), IsHistorical: false));
            ppHub.Publish(new GameJournalEvent("FSDJump", DateTimeOffset.UtcNow, ParseJson("""{"StarSystem":"RichSys","ControllingPower":"Aisling Duval","SystemEconomy_Localised":"Extraction"}"""), IsHistorical: false));
            Assert(ppSvc.Current.SuggestedActivities[0].Priority == "High", "Expected High mining priority in Extraction system.");
            ppHub.Publish(new GameJournalEvent("FSDJump", DateTimeOffset.UtcNow, ParseJson("""{"StarSystem":"EmptySys","ControllingPower":"Aisling Duval"}"""), IsHistorical: false));
            Assert(ppSvc.Current.SuggestedActivities[0].Priority == "Medium",
                $"PowerplayTacticalService must clear previous economy on jump to uninhabited system (got '{ppSvc.Current.SuggestedActivities[0].Priority}').");
        }

        // B7-P2.8 WingSyncService peer cap (32), RoomId redaction under hideTargetsAndCmdr, UTF-16 surrogate safety
        var wpHub = new GameEventHub();
        using (var wpWatcher = new EliteFileWatcherService(cfg, inputSim, wpHub, autoStart: false))
        using (var wpSvc = new WingSyncService(cfg, wpWatcher, wpHub))
        {
            string capKey = WingSyncService.GenerateSecretKey();
            lock (ConfigService.StateSyncRoot)
            {
                cfg.Current.EnableWingSync = true;
                cfg.Current.WingSyncMode = "host";
                cfg.Current.WingSyncRoomId = "CAPROOM";
                cfg.Current.WingSyncSecretKey = capKey;
            }
            wpSvc.ConfigureFromConfig();
            int acceptedPeers = 0;
            for (int i = 0; i < 40; i++)
            {
                byte[] pEnv = WingSyncCrypto.EncryptEnvelope(capKey, "CAPROOM", $$$"""{"commander":"CMDR Peer{{{i}}}","shipName":"Krait","starSystem":"Sol","hullPct":100,"shieldPct":100}""");
                if (wpSvc.TryAcceptVerifiedPeerEnvelopeForTest(pEnv, capKey, "CAPROOM"))
                    acceptedPeers++;
            }
            Assert(acceptedPeers == 32 && wpSvc.Current.PeerCount == 32,
                $"WingSyncService must cap tracked peers at 32 (accepted={acceptedPeers}, count={wpSvc.Current.PeerCount}).");
            var roomMasked = wpSvc.GetSnapshot(hideLocation: false, hideTargetsAndCmdr: true);
            Assert(roomMasked.RoomId == StreamerPrivacyService.RedactedTag,
                "WingSyncService.GetSnapshot must redact RoomId when hideTargetsAndCmdr is true.");
        }
        var teTrimMethod = typeof(TacticalEncounterService).GetMethod("TrimBounded", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        string teTrimmed = (string)teTrimMethod!.Invoke(null, ["abc😀", 4])!;
        Assert(teTrimmed.Length == 3 && !char.IsHighSurrogate(teTrimmed[^1]),
            $"TacticalEncounterService.TrimBounded must not split UTF-16 surrogate pairs (got len={teTrimmed.Length}).");
    }
}
