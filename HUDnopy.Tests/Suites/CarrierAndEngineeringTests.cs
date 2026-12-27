// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Tests/Suites/CarrierAndEngineeringTests.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Regression suites for Fleet Carrier analytics, navigation orrery, glide helper, route feeder, and engineering.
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
    private static async Task TestV080NavigationOrreryAnomaliesShoppingBoxelAndStarMapAsync()
    {
        using var tempScope = new TempTestDir("v080_b1");
        string tempDir = tempScope.Path;

        int traderSearchCalls = 0;
        var seenTraderFilters = new List<string>();

        using var httpScope = new MockHttpScope(async (req, ct) =>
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
            var hgeUnrest = ExplorationAnomalyEngine.EvaluateHgeCandidate("Federation", "CivilUnrest", 1_000_000, "en-GB");
            var hgeZeroPop = ExplorationAnomalyEngine.EvaluateHgeCandidate("Empire", "None", 0, "en-GB");
            Assert(hgeImp is not null && hgeImp.MaterialName.Contains("Imperial Shielding", StringComparison.Ordinal) &&
                   hgeUnrest is not null && hgeUnrest.MaterialName.Contains("Improvised Components", StringComparison.Ordinal) &&
                   hgeZeroPop is null,
                "EvaluateHgeCandidate must detect Imperial Shielding, CivilUnrest Improvised Components, and skip zero-population systems.");

            // Grazing moon check must remain active even when shepherd-moon warning is disabled
            cfg.Current.AnomalyEnableShepherdMoons = false;
            var grazingMoon = new ExplorationBodyItem
            {
                BodyId = 6,
                BodyName = "Dryau Grazing",
                PlanetClass = "Rocky body",
                DirectParentBodyId = 4,
                ParentPlanetBodyId = 4,
                SemiMajorAxisMeters = 190_000_000,
                SurfaceGravity = 9.8,
                Landable = true
            };
            var grazingHits = ExplorationAnomalyEngine.EvaluateBodyAnomalies(grazingMoon, [ringedParent, grazingMoon], cfg.Current, "en-GB");
            cfg.Current.AnomalyEnableShepherdMoons = true;
            Assert(grazingHits.Any(static h => h.Code == "ring-grazing"),
                "Grazing moon must still evaluate when AnomalyEnableShepherdMoons is disabled.");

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
                   boxel is { MassCode: 'e', CubeSizeLy: 160, BoxelId: 0, CurrentIndex: 3390, BoxelPrefix: "Dryau Ausms KG-Y e" } &&
                   !BoxelSurveyService.TryParseProceduralSystem("Sol", out _),
                "BoxelSurveyService must decode hyphenless procedural mass code 'e' (160 AL, BoxelId=0, CurrentIndex=3390) and reject Sol.");

            var visitedInBoxel = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Dryau Ausms KG-Y e3390" };
            var (candidates, nextBoxel) = BoxelSurveyService.BuildCandidates(boxel!, visitedInBoxel, count: 6);
            Assert(candidates.Count == 6 && nextBoxel == "Dryau Ausms KG-Y e3391",
                $"Expected 6 boxel candidates and next candidate Dryau Ausms KG-Y e3391, got '{nextBoxel}'.");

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

            cfg.Current.EnableSpanshSystemData = false;
            var sharedEngPlan = await EngineeringShoppingPlannerService.PlanShoppingTripAsync(
                ["fsd_range_g5", "fsd_mass_manager"], watcher.State, spansh);
            var farseerStop = sharedEngPlan.Stops.FirstOrDefault(static s => s.SystemName == "Deciat");
            Assert(farseerStop is not null &&
                   farseerStop.Details.Contains("Increased Range", StringComparison.Ordinal) &&
                   farseerStop.Details.Contains("Mass Manager", StringComparison.Ordinal),
                $"Shared engineer must preserve multiple blueprints (got '{farseerStop?.Details}').");

            // 6. Kestrel endpoints /api/wishlist/shopping-trip & /api/exploration/boxel
            cfg.Current.EngineeringWishlistBlueprints = ["fsd_range_g5"];
            await using var webScope = await TestWebServerScope.StartAsync(cfg);
            webScope.Stack.Watcher.ApplyCapiEnrichment(s =>
            {
                s.CurrentSystem = "Sol";
                s.ShipType = "Anaconda";
                s.StarPos = [0.0, 0.0, 0.0];
            });

            using (var tripReq = new HttpRequestMessage(HttpMethod.Post, $"{webScope.BaseUrl}/api/wishlist/shopping-trip"))
            {
                tripReq.Headers.Add("Origin", webScope.BaseUrl);
                tripReq.Content = new StringContent("""{"loadRoute":true}""", Encoding.UTF8, "application/json");
                using var tripRes = await webScope.Http.SendAsync(tripReq);
                string tripJson = await tripRes.Content.ReadAsStringAsync();
                Assert(tripRes.StatusCode == HttpStatusCode.OK &&
                       tripJson.Contains("\"success\":true", StringComparison.Ordinal) &&
                       tripJson.Contains("Deciat", StringComparison.Ordinal),
                    $"POST /api/wishlist/shopping-trip failed: {tripJson}");
            }

            webScope.Stack.Watcher.ApplyCapiEnrichment(s => s.CurrentSystem = "Blaa Hypue AB-C d1-4");
            using (var boxelRes = await webScope.Http.GetAsync($"{webScope.BaseUrl}/api/exploration/boxel"))
            {
                string boxelJson = await boxelRes.Content.ReadAsStringAsync();
                Assert(boxelRes.StatusCode == HttpStatusCode.OK &&
                       boxelJson.Contains("\"massCode\":\"D\"", StringComparison.Ordinal) &&
                       boxelJson.Contains("\"cubeSizeLy\":80", StringComparison.Ordinal),
                    $"GET /api/exploration/boxel failed: {boxelJson}");
            }
        }
    }

    private static async Task TestV080OutfittingComparatorAutonomyAndRebuyAuditAsync()
    {
        using var tempScope = new TempTestDir("cat9");
        string tempDir = tempScope.Path;
        {
            // 1. OutfittingBuildComparatorService: EDSY & Coriolis URL decode + missing target hit + safe stock upgrade
            const string sampleLoadoutJson = """
                {
                  "event":"Loadout",
                  "Ship":"Krait_MkII",
                  "ShipName":"Target Hunter",
                  "Modules":[
                    {"Slot":"FrameShiftDrive","Item":"int_hyperdrive_size5_class5"},
                    {"Slot":"MainEngines","Item":"int_engine_size6_class5"},
                    {"Slot":"LifeSupport","Item":"int_lifesupport_size4_class5"}
                  ]
                }
                """;
            string? edsyUrl = ShipLoadoutExportService.BuildEdsyUrl(sampleLoadoutJson);
            string? coriolisUrl = ShipLoadoutExportService.BuildCoriolisUrl(sampleLoadoutJson);
            Assert(!string.IsNullOrWhiteSpace(edsyUrl) && !string.IsNullOrWhiteSpace(coriolisUrl),
                "Failed to build sample EDSY/Coriolis URLs.");

            Assert(OutfittingBuildComparatorService.TryImportTargetBuild(edsyUrl, out string edsyName, out string edsyShip, out var edsyMods, out string edsyErr),
                $"EDSY URL decode failed: {edsyErr}");
            Assert(edsyName == "Target Hunter" && edsyShip == "Krait_MkII" && edsyMods.Count == 3,
                $"Decoded EDSY build mismatch: {edsyName} / {edsyShip} / {edsyMods.Count}");

            Assert(OutfittingBuildComparatorService.TryImportTargetBuild(coriolisUrl, out _, out _, out var corMods, out string corErr),
                $"Coriolis URL decode failed: {corErr}");
            Assert(corMods.Count == 3, "Coriolis decoded module count mismatch.");

            string cfgPath = Path.Combine(tempDir, "config.json");
            var cfg = new ConfigService(cfgPath);
            cfg.Current.RebuySafetyMultiplier = 3;
            var bindings = new BindingsService(cfg);
            using var inputSim = new InputSimulatorService(bindings, cfg);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub, autoStart: false);
            using var alerts = new AlertService(cfg, watcher, hub);
            using var comparator = new OutfittingBuildComparatorService(cfg, watcher);

            int matchAlertCount = 0;
            comparator.MatchesFound += snap =>
            {
                matchAlertCount++;
                alerts.NotifyOutfittingMatch(snap);
            };

            Assert(comparator.ImportTargetBuild(edsyUrl, null, out string importMsg), $"ImportTargetBuild failed: {importMsg}");
            Assert(OutfittingBuildComparatorService.TryImportTargetBuild(edsyUrl + "&tag=b5test", out _, out _, out var trimmedMods, out _) &&
                   trimmedMods.Count > 0,
                "EDSY URL extraction must trim trailing & query parameters cleanly.");

            // Ship currently has 5D FSD (unengineered), engineered 6C Thrusters (must NOT trigger stock upgrade), and D-rated Life Support (excluded from stock upgrade)
            watcher.ApplyCapiEnrichment(s =>
            {
                s.ShipModules =
                [
                    new ShipModuleItem { Slot = "FrameShiftDrive", Item = "int_hyperdrive_size5_class2", DisplayName = "5D FSD", On = true, PowerDrawMw = 0.6 },
                    new ShipModuleItem { Slot = "MainEngines", Item = "int_engine_size6_class3", DisplayName = "6C Thrusters", On = true, Engineering = "G5 Dirty Drives", PowerDrawMw = 6.2 },
                    new ShipModuleItem { Slot = "LifeSupport", Item = "int_lifesupport_size4_class2", DisplayName = "4D Life Support", On = true, PowerDrawMw = 0.3 }
                ];
                s.Outfitting = new OutfittingSnapshot
                {
                    Timestamp = DateTimeOffset.UtcNow,
                    MarketId = 3228867072,
                    StationName = "Jameson Memorial",
                    StarSystem = "Shinrarta Dezhra",
                    Items =
                    [
                        new OutfittingItem { Id = "101", Name = "int_hyperdrive_size5_class5", DisplayName = "5A FSD", BuyPrice = 5_103_930 },
                        new OutfittingItem { Id = "102", Name = "int_engine_size6_class5", DisplayName = "6A Thrusters", BuyPrice = 16_179_530 },
                        new OutfittingItem { Id = "103", Name = "int_lifesupport_size4_class5", DisplayName = "4A Life Support", BuyPrice = 51_420 }
                    ]
                };
            });

            var compSnap = comparator.Current;
            Assert(compSnap.StationMatches.Any(static m => m.MatchKind == "target" && m.ItemInternal == "int_hyperdrive_size5_class5"),
                "Station selling missing 5A FSD from target build must produce a 'target' match.");
            Assert(compSnap.StationMatches.Any(static m => m.MatchKind == "upgrade" && m.ItemInternal == "int_hyperdrive_size5_class5"),
                "Unengineered 5D FSD must detect 5A stock upgrade.");
            Assert(!compSnap.StationMatches.Any(static m => m.MatchKind == "upgrade" && m.ItemInternal.Contains("engine", StringComparison.OrdinalIgnoreCase)),
                "Engineered 6C Thrusters must NOT be flagged for stock downgrade/upgrade.");
            Assert(!compSnap.StationMatches.Any(static m => m.MatchKind == "upgrade" && m.ItemInternal.Contains("lifesupport", StringComparison.OrdinalIgnoreCase)),
                "D-rated Life Support must NOT trigger stock upgrade spam.");
            Assert(matchAlertCount == 1 && alerts.Alerts.Any(static a => a.AlertId == "outfitting-match"),
                $"Expected deduplicated outfitting-match alert once, got {matchAlertCount}.");

            // 2. ShipAutonomyService: loaded jump range monotonic decrease with cargo + jump simulation + EWMA burn
            double rangeEmpty = ShipAutonomyService.CalculateLoadedJumpRange(420, 50.0, 32.0, 0.5, 5.0, 0, 10.5);
            double rangeFullCargo = ShipAutonomyService.CalculateLoadedJumpRange(420, 50.0, 32.0, 0.5, 5.0, 192, 10.5);
            Assert(rangeEmpty > rangeFullCargo && rangeFullCargo > 25.0,
                $"Loaded cargo range must decrease monotonically: empty={rangeEmpty}, full={rangeFullCargo}");

            var (jumpsLeft, totalLy, _) = ShipAutonomyService.CalculateRemainingJumpsAndRange(420, 50.0, 16.0, 0.5, 5.0, 64, 10.5);
            Assert(jumpsLeft == 3 && totalLy > 100.0,
                $"Expected 3 full jumps on 16t with 5t/jump FSD, got jumps={jumpsLeft}, totalLy={totalLy}");

            using var autonomy = new ShipAutonomyService(watcher);
            var t0 = DateTimeOffset.UtcNow;
            watcher.ApplyCapiEnrichment(s =>
            {
                s.HasFuelTelemetry = true;
                s.FuelMain = 30.0;
                s.FuelReservoir = 0.8;
                s.FuelMax = 32.0;
                s.UnladenMassTons = 420.0;
                s.MaxJumpRangeLy = 50.0;
                s.FsdMaxFuelPerJumpTons = 5.0;
                s.FsdBoosterRangeBonusLy = 10.5;
                s.CargoUsed = 64;
                s.RawFlags = (uint)EliteStatusFlags.Supercruise;
            });
            var fuelState1 = watcher.State.Snapshot();
            autonomy.UpdateFromState(fuelState1, t0);
            // Burn 0.015t over 15 seconds = 3.6 t/h (with an intermediate 150ms burst that must not starve the anchor)
            var burstState = fuelState1.Snapshot();
            burstState.FuelMain = 29.999;
            autonomy.UpdateFromState(burstState, t0.AddMilliseconds(150));
            var fuelState2 = fuelState1.Snapshot();
            fuelState2.FuelMain = 29.985;
            var measuredSnap = autonomy.UpdateFromState(fuelState2, t0.AddSeconds(15));
            Assert(measuredSnap.IsMeasuredBurnRate &&
                   Math.Abs(measuredSnap.BurnRateTonsPerHour - 3.6) < 0.25 &&
                   measuredSnap.RemainingMinutes > 400 &&
                   measuredSnap.ThermalState == "Nominal",
                $"EWMA burn measurement mismatch: isMeasured={measuredSnap.IsMeasuredBurnRate}, tph={measuredSnap.BurnRateTonsPerHour}, mins={measuredSnap.RemainingMinutes}");

            // Scooping reset must prevent negative spike corruption
            var fuelState3 = fuelState2.Snapshot();
            fuelState3.RawFlags |= (uint)EliteStatusFlags.ScoopingFuel;
            fuelState3.FuelMain = 31.5;
            var scoopSnap = autonomy.UpdateFromState(fuelState3, t0.AddSeconds(18));
            Assert(scoopSnap.IsScooping && !scoopSnap.IsMeasuredBurnRate && scoopSnap.ThermalState == "Fuel Scooping",
                "Scooping state must pause EWMA measurement cleanly.");

            // 3. RebuyAuditService: safe/warning/critical classification & unrounded boundary + replay isolation
            var safeAudit = RebuyAuditService.Evaluate(15_000_000, 4_000_000, 3, 500_000);
            var warnAudit = RebuyAuditService.Evaluate(8_000_000, 4_000_000, 3, 1_200_000);
            var boundaryWarn = RebuyAuditService.Evaluate(1_999_000, 1_000_000, 2, 0);
            var critAudit = RebuyAuditService.Evaluate(3_500_000, 4_000_000, 3, 1_200_000);
            Assert(safeAudit.RiskLevel == "safe" && warnAudit.RiskLevel == "warning" &&
                   boundaryWarn.RiskLevel == "warning" && critAudit.RiskLevel == "critical",
                $"Rebuy risk levels mismatch: {safeAudit.RiskLevel}/{warnAudit.RiskLevel}/{boundaryWarn.RiskLevel}/{critAudit.RiskLevel}");

            using var rebuyAudit = new RebuyAuditService(cfg, watcher, hub);
            int rebuyRiskCount = 0;
            rebuyAudit.RiskDetected += snap =>
            {
                rebuyRiskCount++;
                alerts.NotifyRebuyRisk(snap);
            };

            watcher.ApplyCapiEnrichment(s =>
            {
                s.Credits = 6_000_000;
                s.ShipRebuyCost = 4_000_000; // 1.5x < 3x -> warning
                s.CargoValueAtRiskCredits = 1_500_000;
            });

            hub.Publish(new GameJournalEvent("MarketBuy", DateTimeOffset.UtcNow, ParseJson(
                """{"Type":"gold","Count":30,"BuyPrice":50000,"TotalCost":1500000}"""), IsHistorical: false, IsReplay: true));
            Assert(rebuyRiskCount == 0, "Replay journal event must not fire RebuyAudit RiskDetected alert.");

            hub.Publish(new GameJournalEvent("MarketBuy", DateTimeOffset.UtcNow, ParseJson(
                """{"Type":"gold","Count":30,"BuyPrice":50000,"TotalCost":1500000}"""), IsHistorical: false));
            Assert(rebuyRiskCount == 1 && rebuyAudit.Current.RiskLevel == "warning" &&
                   alerts.Alerts.Any(static a => a.AlertId == "rebuy-risk"),
                "MarketBuy below safety multiplier must emit rebuy-risk alert.");

            // 4. Kestrel REST endpoints: /api/ship/autonomy, /api/ship/rebuy, /api/outfitting/compare, POST /api/outfitting/target
            using var lease = await SharedRestWebHost.LeaseAsync(s =>
            {
                s.OutfittingComparator = comparator;
                s.ShipAutonomy = autonomy;
                s.RebuyAudit = rebuyAudit;
            });

            string autJson = await lease.Http.GetStringAsync($"{lease.BaseUrl}/api/ship/autonomy");
            string rebJson = await lease.Http.GetStringAsync($"{lease.BaseUrl}/api/ship/rebuy");
            string cmpJson = await lease.Http.GetStringAsync($"{lease.BaseUrl}/api/outfitting/compare");
            Assert(autJson.Contains("maxJumpsRemaining", StringComparison.Ordinal) &&
                   rebJson.Contains("coverageRatio", StringComparison.Ordinal) &&
                   cmpJson.Contains("Jameson Memorial", StringComparison.Ordinal),
                $"Category 9 REST GET mismatch: aut={autJson}, reb={rebJson}, cmp={cmpJson}");

            using var postReq = new HttpRequestMessage(HttpMethod.Post, $"{lease.BaseUrl}/api/outfitting/target")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { clear = true }), Encoding.UTF8, "application/json")
            };
            postReq.Headers.Add("Origin", lease.BaseUrl);
            using var postRes = await lease.Http.SendAsync(postReq);
            Assert(postRes.StatusCode == HttpStatusCode.OK && comparator.Current.TargetModuleCount == 0,
                $"POST /api/outfitting/target clear failed: {postRes.StatusCode}");
        }
    }

    private static async Task TestV080PlanetaryGlideVoiceBearingAndRouteFeederAsync()
    {
        using var tempScope = new TempTestDir("cat14");
        string tempDir = tempScope.Path;
        string cfgPath = tempScope.Combine("config.json");
        string feederPath = tempScope.Combine("route-feeder.json");

        {
            var cfg = new ConfigService(cfgPath);
            cfg.Current.JournalFolderPath = tempDir;
            cfg.Current.EnableAiCopilot = true;
            cfg.Current.AiActiveProvider = "gemini";
            cfg.Current.AiGeminiApiKey = "stub-key";
            cfg.Current.AiSpeakReplies = false;
            cfg.Current.EnableSurfaceVoiceGuidance = true;
            cfg.Current.EnableGlideHelperAudio = true;
            cfg.Current.RouteFeederAutoCopy = true;
            cfg.Current.RouteFeederVoiceAnnounce = true;

            var hub = new GameEventHub();
            var bindings = new BindingsService(cfg);
            using var inputSim = new InputSimulatorService(bindings, cfg);
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub, autoStart: false);

            // 1. PlanetaryNavigationAssistService: synchronized target, voice callouts, EMA glide & GPWS sink rate
            DateTimeOffset clock = DateTimeOffset.UtcNow;
            using var nav = new PlanetaryNavigationAssistService(cfg, watcher, () => clock);

            var spoken = new List<string>();
            var tones = new List<(double Freq, int Ms)>();
            nav.VoiceGuidanceRequested += spoken.Add;
            nav.GlideToneRequested += (f, ms) => tones.Add((f, ms));

            var (setOk, _) = nav.SetTarget(10.0, 20.0, "Brain Trees");
            Assert(setOk && nav.Current.HasTarget && nav.Current.TargetLabel == "Brain Trees",
                "PlanetaryNavigationAssistService.SetTarget failed.");

            // Sample 1: Orbital supercruise approach at 150 km altitude
            watcher.ApplyCapiEnrichment(s =>
            {
                s.BodyName = "Koli Discii C 6 a";
                s.PlanetRadius = 1_500_000;
                s.Latitude = 9.0;
                s.Longitude = 20.0;
                s.Heading = 45.0; // Deliberately >18 deg off bearing (~0 deg) -> voice turn callout
                s.Altitude = 150_000;
                s.RawFlags = (uint)EliteStatusFlags.HasLatLong | (uint)EliteStatusFlags.Supercruise;
                s.RawFlags2 = 0;
            });
            Assert(nav.Current.HasSurfaceTelemetry && nav.Current.BearingDegrees is < 2 or > 358 && spoken.Count >= 1,
                $"Expected north bearing (~0°) & initial voice guidance callout, got brg={nav.Current.BearingDegrees}, spoken={spoken.Count}.");

            // Sample 2 (+2s): steep drop (-2,400 m vertical over ~200 m horiz) -> TOO STEEP & 1180 Hz tone
            clock = clock.AddSeconds(2);
            watcher.ApplyCapiEnrichment(s =>
            {
                s.Altitude = 145_200; // -2400 m/s
                s.Latitude = 9.008;   // ~209 m north (~104 m/s horiz) -> atan2(2400, 104) > 85 deg
            });
            Assert(nav.Current.GlideStatus == "steep" && tones.Any(t => Math.Abs(t.Freq - 1180) < 1),
                $"Expected steep glide warning and 1180 Hz tone, got status='{nav.Current.GlideStatus}', FPA={nav.Current.FlightPathAngleDeg}.");

            // Sample 3 (+3s): normal optimal glide slope (~35-40 deg) and glide active
            clock = clock.AddSeconds(3);
            watcher.ApplyCapiEnrichment(s =>
            {
                s.Altitude = 20_000;
                s.RawFlags = (uint)EliteStatusFlags.HasLatLong;
                s.RawFlags2 = (uint)EliteStatusFlags2.GlideMode;
            });
            Assert(nav.Current.GlideStatus == "glide-active" && tones.Any(t => Math.Abs(t.Freq - 880) < 1),
                $"Expected glide-active & 880 Hz entry tone, got '{nav.Current.GlideStatus}'.");

            // Sample 4: Pure classification verification for optimal / shallow / sink-rate
            var opt = PlanetaryNavigationAssistService.ClassifyGlideStatus(true, false, false, 80_000, -1200, 36.0, 35.0);
            var shl = PlanetaryNavigationAssistService.ClassifyGlideStatus(true, false, false, 80_000, -200, 10.0, 25.0);
            var snk = PlanetaryNavigationAssistService.ClassifyGlideStatus(false, false, false, 900, -65, 25.0, null);
            Assert(opt.Status == "optimal" && shl.Status == "shallow" && snk.Status == "sink-rate",
                $"Glide classification mismatch: opt={opt.Status}, shl={shl.Status}, snk={snk.Status}");

            // 2. RouteFeederService: CSV aggregation, plain list, persistence, FSDJump auto-advance + copy
            string r2rCsv = """
                "System Name","Body Name","Body Subtype","Distance To Arrival","Estimated Scan Value"
                "Dahan","Dahan 1","Earth-like world","1200","2500000"
                "Dahan","Dahan 2","High metal content world","1800","700000"
                "Asellus Primus","Asellus 3","Water world","950","1400000"
                "Eranin","Eranin 4","Ammonia world","420","1600000"
                """;
            using var feeder = new RouteFeederService(cfg, watcher, hub, feederPath);
            var copied = new List<string>();
            var rfVoice = new List<string>();
            feeder.ClipboardCopyRequested += copied.Add;
            feeder.VoiceAnnouncementRequested += rfVoice.Add;

            var imported = feeder.ImportRouteText(r2rCsv, "Road to Riches Test");
            Assert(imported.Success && feeder.Current.TotalCount == 3 &&
                   feeder.Current.Items[0].TargetBodies.Contains("1 Earth-like world", StringComparison.Ordinal) &&
                   feeder.Current.Items[0].TargetBodies.Contains("2 High metal content world", StringComparison.Ordinal) &&
                   copied.LastOrDefault() == "Dahan",
                $"RouteFeeder CSV parse/aggregation mismatch: count={feeder.Current.TotalCount}, b='{feeder.Current.Items.FirstOrDefault()?.TargetBodies}'.");

            // Live FSDJump into Dahan must advance to Asellus Primus and auto-copy + announce
            hub.Publish(new GameJournalEvent("FSDJump", DateTimeOffset.UtcNow, ParseJson("""{"StarSystem":"Dahan"}"""), IsHistorical: false));
            Assert(feeder.Current.CompletedCount == 1 &&
                   feeder.Current.NextSystemName == "Asellus Primus" &&
                   copied.LastOrDefault() == "Asellus Primus" &&
                   rfVoice.Any(v => v.Contains("Asellus Primus", StringComparison.Ordinal)),
                $"FSDJump auto-advance failed: next='{feeder.Current.NextSystemName}', copied='{copied.LastOrDefault()}'.");

            // Persistence across restart
            using (var feederReloaded = new RouteFeederService(cfg, watcher, hub, feederPath))
            {
                Assert(feederReloaded.Current.TotalCount == 3 &&
                       feederReloaded.Current.CompletedCount == 1 &&
                       feederReloaded.Current.NextSystemName == "Asellus Primus",
                    "RouteFeeder progress did not persist cleanly across restart.");
            }

            // Manual prev/next & plain-text numbered route parsing
            var steppedPrev = feeder.StepPrevious();
            Assert(steppedPrev.CompletedCount == 0 && steppedPrev.NextSystemName == "Dahan", "StepPrevious failed.");
            var plainList = RouteFeederService.ParseRouteText("1. Sol\n- Alpha Centauri -> Proxima\n2) Barnard's Star");
            Assert(plainList.Count == 3 && plainList[0].SystemName == "Sol" && plainList[1].SystemName == "Alpha Centauri" && plainList[2].SystemName == "Barnard's Star",
                "Plain-text route list parser mismatch.");

            var euroUsCsv = RouteFeederService.ParseRouteText("\"System Name\",\"Distance\"\n\"Dahan\",\"1,234.56\"\n\"Eranin\",\"12,34\"");
            Assert(euroUsCsv.Count == 2 &&
                   Math.Abs(euroUsCsv[0].DistanceLy - 1234.56) < 0.01 &&
                   Math.Abs(euroUsCsv[1].DistanceLy - 12.34) < 0.01,
                "RouteFeeder CSV must parse both thousands+dot and European comma distance strings accurately.");

            // Sub-150ms sample burst + 360->0 deg bearing wrap check on PlanetaryNavigationAssistService
            nav.SetTarget(10.0, 0.0, "North Pole");
            clock = clock.AddSeconds(10);
            watcher.ApplyCapiEnrichment(s => { s.Latitude = 0.0; s.Longitude = +0.001; s.Heading = 0; s.Altitude = 1000; });
            clock = clock.AddMilliseconds(50);
            watcher.ApplyCapiEnrichment(s => { s.Latitude = 0.01; s.Longitude = +0.001; });
            clock = clock.AddSeconds(1);
            watcher.ApplyCapiEnrichment(s => { s.Latitude = 0.02; s.Longitude = +0.001; });
            Assert(nav.Current.VerticalSpeedMps != 0 || nav.Current.HorizontalSpeedMps > 0,
                "Sub-150ms surface telemetry burst must not starve subsequent velocity estimation.");
            Assert(nav.Current.SummaryText.Contains("BRG 0°", StringComparison.Ordinal) &&
                   !nav.Current.SummaryText.Contains("BRG 360°", StringComparison.Ordinal),
                $"Bearing wrap near 360 deg must display BRG 0° instead of 360° (got '{nav.Current.SummaryText}').");

            // Planetary arrival (<= 150 m) & RouteFeederService.StepNext() verification
            clock = clock.AddSeconds(1);
            watcher.ApplyCapiEnrichment(s => { s.Latitude = 10.0; s.Longitude = 0.0; s.Altitude = 50; });
            Assert(nav.Current.DistanceMeters <= 150.0,
                $"Arrival at exact target coordinates must compute <= 150 m distance (got {nav.Current.DistanceMeters}).");

            feeder.ImportRouteText("Sol\nDahan\nEranin", "StepTest");
            var steppedNext = feeder.StepNext();
            Assert(feeder.Current.NextSystemName == "Dahan" && steppedNext.CompletedCount == 1 && steppedNext.NextSystemName == "Dahan",
                "RouteFeederService.StepNext() must advance active waypoint cursor.");

            // 3. Zero-LLM COVAS commands for PlanetaryNav & RouteFeeder + Kestrel REST endpoints
            using var galpedia = new GalpediaService(null, Path.Combine(tempDir, "galpedia.json"));
            var stubAi = new StubAiProviderClient();
            using var fx = new TestAiQueryFixture(cfg, galpedia, stubAi);
            fx.Ai.PlanetaryNav = nav;
            fx.Ai.RouteFeeder = feeder;

            var (okNavCmd, repNavCmd) = await fx.Ai.AskAsync("navigate to -12.5, 44.25", speakOverride: false);
            var (okJumpCmd, repJumpCmd) = await fx.Ai.AskAsync("siguiente salto", speakOverride: false);
            Assert(okNavCmd && Math.Abs((nav.Current.TargetLatitude ?? 0) - (-12.5)) < 0.001 &&
                   okJumpCmd && repJumpCmd.Contains("Dahan", StringComparison.Ordinal) &&
                   stubAi.TextCalls.Count == 0,
                $"Zero-LLM Cat 14 COVAS commands failed: nav='{repNavCmd}', jump='{repJumpCmd}', llm={stubAi.TextCalls.Count}");

            using (var lease = await SharedRestWebHost.LeaseAsync(s =>
            {
                s.PlanetaryNav = nav;
                s.RouteFeeder = feeder;
            }))
            {
                using var postTarget = new HttpRequestMessage(HttpMethod.Post, $"{lease.BaseUrl}/api/surface/target")
                {
                    Content = new StringContent("""{"latitude":33.12,"longitude":-55.44,"label":"Web Target"}""", Encoding.UTF8, "application/json")
                };
                postTarget.Headers.Add("Origin", lease.BaseUrl);
                using var targetRes = await lease.Http.SendAsync(postTarget);
                Assert(targetRes.StatusCode == HttpStatusCode.OK && Math.Abs((nav.Current.TargetLatitude ?? 0) - 33.12) < 0.001,
                    $"POST /api/surface/target failed: {targetRes.StatusCode}");

                using var postImport = new HttpRequestMessage(HttpMethod.Post, $"{lease.BaseUrl}/api/route-feeder/import")
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { text = "Colonia\nSagittarius A*", sourceName = "Web List" }), Encoding.UTF8, "application/json")
                };
                postImport.Headers.Add("Origin", lease.BaseUrl);
                using var importRes = await lease.Http.SendAsync(postImport);
                string rfState = await lease.Http.GetStringAsync($"{lease.BaseUrl}/api/route-feeder/state");
                Assert(importRes.StatusCode == HttpStatusCode.OK && rfState.Contains("Colonia", StringComparison.Ordinal) && rfState.Contains("Sagittarius A*", StringComparison.Ordinal),
                    $"Category 14 RouteFeeder REST mismatch: {rfState}");
            }

            nav.Dispose();
            nav.Dispose();
            feeder.Dispose();
            feeder.Dispose();
        }
    }

    private static async Task TestV080CarrierUpkeepForecasterAndMarketArbitrageAsync()
    {
        using var tempScope = new TempTestDir("cat15");
        string tempDir = tempScope.Path;
        string cfgPath = tempScope.Combine("config.json");

        {
            var cfg = new ConfigService(cfgPath);
            cfg.Current.JournalFolderPath = tempDir;
            cfg.Current.EnableAiCopilot = true;
            cfg.Current.AiActiveProvider = "gemini";
            cfg.Current.AiGeminiApiKey = "stub-key";
            cfg.Current.AiSpeakReplies = false;
            cfg.Current.EnableArdentMarketApi = false; // Strict opt-in verification first
            cfg.Current.CarrierUpkeepWarningWeeks = 4;
            cfg.Current.CarrierLowStockThresholdTons = 50;

            int ardentHttpCalls = 0;
            using var httpScope = new MockHttpScope((_, _) =>
            {
                Interlocked.Increment(ref ardentHttpCalls);
                string json = """
                    [{"stationName":"Ray Gateway","systemName":"Diaguandri","sellPrice":290000,"buyPrice":45000,"demand":500,"supply":500,"distanceToArrival":400,"distance":18.5,"maxLandingPadSize":"L"}]
                    """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            });

            var hub = new GameEventHub();
            var bindings = new BindingsService(cfg);
            using var inputSim = new InputSimulatorService(bindings, cfg);
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub, autoStart: false);
            using var ardent = new ArdentMarketService(cfg, watcher);
            using var carrierSvc = new CarrierOperationsAnalyticsService(cfg, watcher, hub, ardent);

            var alerts = new List<(string Title, string Msg, bool Crit)>();
            carrierSvc.CarrierAlertRaised += (t, m, c) => alerts.Add((t, m, c));

            // 1. Journal CarrierStats.Crew + Low Runway warning + CarrierCrewServices pause transition
            // Core (5M) + Refuel (1.5M) + Repair (1.5M) + Shipyard (6.5M) = 14.5M/wk. Balance 29M -> 2.0 weeks (< 4w threshold!)
            string statsJson = """
                {
                  "timestamp":"2026-12-06T20:00:00Z",
                  "event":"CarrierStats",
                  "CarrierID":3700001234,
                  "Callsign":"H0Z-T9X",
                  "Name":"Nostromo",
                  "FuelLevel":800,
                  "SpaceUsage":{"TotalCapacity":25000,"FreeSpace":10000,"Cargo":12000},
                  "Finance":{"CarrierBalance":29000000,"ReserveBalance":5000000,"AvailableBalance":24000000},
                  "Crew":[
                    {"CrewRole":"Refuel","Activated":true,"Enabled":true},
                    {"CrewRole":"Repair","Activated":true,"Enabled":true},
                    {"CrewRole":"Shipyard","Activated":true,"Enabled":true}
                  ]
                }
                """;
            watcher.InjectReplayFrame("Journal", statsJson);

            var up = carrierSvc.UpkeepForecast;
            Assert(up.HasCarrier &&
                   up.TotalWeeklyUpkeep == 14_500_000 &&
                   up.Services.Count == 3 &&
                   up.PotentialWeeklySavingsIfSuspended == 6_200_000 &&
                   Math.Abs(up.RunwayWeeks - 2.0) < 0.05 &&
                   up.IsLowRunwayWarning &&
                   up.TritiumPerMaxJumpTons > 67 &&
                   alerts.Any(a => a.Title.Contains("Low Runway", StringComparison.Ordinal)),
                $"Upkeep forecast mismatch: total={up.TotalWeeklyUpkeep}, savings={up.PotentialWeeklySavingsIfSuspended}, runway={up.RunwayWeeks}, trit={up.TritiumPerMaxJumpTons}");

            // Suspend Shipyard via CarrierCrewServices -> saves 4.7M/wk -> total drops to 9.8M/wk
            string pauseShipyardJson = """
                {"timestamp":"2026-12-06T20:05:00Z","event":"CarrierCrewServices","CarrierID":3700001234,"CrewRole":"Shipyard","Operation":"Pause"}
                """;
            watcher.InjectReplayFrame("Journal", pauseShipyardJson);
            Assert(carrierSvc.UpkeepForecast.TotalWeeklyUpkeep == 9_800_000,
                $"Expected weekly upkeep 9,800,000 after pausing Shipyard, got {carrierSvc.UpkeepForecast.TotalWeeklyUpkeep}.");

            // 2. Opt-In Ardent isolation check + local Market spread + Buy Order Filled / Low Stock transitions
            var arbDisabled = await carrierSvc.RefreshArbitrageAsync();
            Assert(!arbDisabled.Success && ardentHttpCalls == 0,
                $"RefreshArbitrageAsync must not perform network calls when Ardent is disabled (calls={ardentHttpCalls}).");

            // Place Buy order for Tritium (500t @ 65,000 CR) and Sell order for Platinum (40t @ 240,000 CR -> low stock <= 50)
            hub.Publish(new GameJournalEvent("CarrierTradeOrder", DateTimeOffset.UtcNow, ParseJson("""
                {"CarrierID":3700001234,"Commodity":"tritium","Commodity_Localised":"Tritium","PurchaseOrder":500,"Price":65000}
                """), IsHistorical: false));
            hub.Publish(new GameJournalEvent("CarrierTradeOrder", DateTimeOffset.UtcNow, ParseJson("""
                {"CarrierID":3700001234,"Commodity":"platinum","Commodity_Localised":"Platinum","SaleOrder":40,"Price":240000}
                """), IsHistorical: false));

            watcher.ApplyCapiEnrichment(s =>
            {
                s.Market = new MarketSnapshot
                {
                    StationName = "Jameson Memorial",
                    Items =
                    [
                        new MarketCommodityItem { Name = "tritium", DisplayName = "Tritium", BuyPrice = 49000, Stock = 1200 },
                        new MarketCommodityItem { Name = "platinum", DisplayName = "Platinum", SellPrice = 275000, Demand = 900 }
                    ]
                };
            });

            var mkt = carrierSvc.MarketMonitor;
            var buyRow = mkt.Orders.First(o => o.Commodity == "Tritium" && o.OrderType == "Buy");
            var sellRow = mkt.Orders.First(o => o.Commodity == "Platinum" && o.OrderType == "Sell");
            Assert(buyRow.UnitSpreadCredits == 16_000 &&
                   sellRow.UnitSpreadCredits == 35_000 &&
                   sellRow.AlertState == "low-stock" &&
                   alerts.Any(a => a.Title.Contains("Low Stock", StringComparison.Ordinal)),
                $"Local market spread or low-stock alert mismatch: buySpread={buyRow.UnitSpreadCredits}, sellSpread={sellRow.UnitSpreadCredits}, state={sellRow.AlertState}");

            // Simulate cAPI refresh where Platinum stock remains 40t and Tritium buy order disappears (100% filled!)
            watcher.ApplyCapiEnrichment(s =>
            {
                s.CarrierMarketOrders =
                [
                    new CarrierMarketOrderItem { Commodity = "Platinum", OrderType = "Sell", Quantity = 40, Price = 240000 }
                ];
            });
            var filledBuy = carrierSvc.MarketMonitor.Orders.First(o => o.Commodity == "Tritium" && o.OrderType == "Buy");
            Assert(filledBuy.AlertState == "filled" &&
                   filledBuy.FilledQuantity == 500 &&
                   alerts.Any(a => a.Title.Contains("Order Filled", StringComparison.Ordinal)),
                $"Expected 100% filled Tritium order alert, got state={filledBuy.AlertState}, filled={filledBuy.FilledQuantity}");

            // 3. Zero-LLM COVAS query + REST routes /api/carrier/analytics and /api/carrier/arbitrage
            using var galpedia = new GalpediaService(null, Path.Combine(tempDir, "galpedia.json"));
            var stubAi = new StubAiProviderClient();
            using var fx = new TestAiQueryFixture(cfg, galpedia, stubAi);
            fx.Ai.CarrierAnalytics = carrierSvc;
            var (okCovas, repCovas) = await fx.Ai.AskAsync("carrier upkeep", speakOverride: false);
            Assert(okCovas && repCovas.Contains("9,800,000", StringComparison.Ordinal) && stubAi.TextCalls.Count == 0,
                $"Zero-LLM carrier upkeep command failed: '{repCovas}' (llm={stubAi.TextCalls.Count}).");

            cfg.Current.EnableArdentMarketApi = true;
            using (var lease = await SharedRestWebHost.LeaseAsync(s => s.CarrierAnalytics = carrierSvc))
            {
                string getAnalytics = await lease.Http.GetStringAsync($"{lease.BaseUrl}/api/carrier/analytics");
                Assert(getAnalytics.Contains("9800000", StringComparison.Ordinal) &&
                       getAnalytics.Contains("Tritium", StringComparison.Ordinal),
                    $"GET /api/carrier/analytics mismatch: {getAnalytics}");

                using var postArb = new HttpRequestMessage(HttpMethod.Post, $"{lease.BaseUrl}/api/carrier/arbitrage")
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
                postArb.Headers.Add("Origin", lease.BaseUrl);
                using var arbRes = await lease.Http.SendAsync(postArb);
                string arbBody = await arbRes.Content.ReadAsStringAsync();
                Assert(arbRes.StatusCode == HttpStatusCode.OK && arbBody.Contains("Ray Gateway", StringComparison.Ordinal),
                    $"POST /api/carrier/arbitrage mismatch: {arbRes.StatusCode} {arbBody}");
            }

            // Empty cAPI market snapshot after positive orders must mark final order filled, and ResetForCommanderSwitch must clear
            alerts.Clear();
            watcher.ApplyCapiEnrichment(s => s.CarrierMarketOrders = []);
            var filledSell = carrierSvc.MarketMonitor.Orders.First(o => o.Commodity == "Platinum" && o.OrderType == "Sell");
            Assert(filledSell.AlertState == "filled" && alerts.Any(a => a.Title.Contains("Order Filled", StringComparison.Ordinal)),
                "Empty cAPI order list after active orders must transition remaining positive order to filled.");
            carrierSvc.ResetForCommanderSwitch();
            Assert(!carrierSvc.UpkeepForecast.HasCarrier && !carrierSvc.MarketMonitor.HasOrders,
                "ResetForCommanderSwitch must clear tracked carrier orders and upkeep snapshots.");

            carrierSvc.Dispose();
            carrierSvc.Dispose();
        }
    }

}
