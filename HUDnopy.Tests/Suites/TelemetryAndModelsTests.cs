// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Tests/Suites/TelemetryAndModelsTests.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Regression tests for Journal/Status telemetry, full-session replay,
//              ConfigService persistence, deterministic fuzzing, property invariants, and Block A.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using HUDnopy.Localization;
using HUDnopy.Models;
using HUDnopy.Services;
using HUDnopy.Services.Integrations;

namespace HUDnopy.Tests;

internal static partial class Program
{
    private static void TestTelemetryWatcherSynthetic()
    {
        using var tempScope = new TempTestDir("telemetry");
        string tempDir = tempScope.Path;
        {
            File.WriteAllText(Path.Combine(tempDir, "Status.json"),
                """{"timestamp":"2026-11-21T12:00:05Z","Flags":16777224,"Flags2":0,"Pips":[4,8,0],"Fuel":{"FuelMain":24.5,"FuelReservoir":0.4},"Cargo":12.0,"LegalState":"Clean"}""");
            File.WriteAllText(Path.Combine(tempDir, "Cargo.json"),
                """{"timestamp":"2026-11-21T12:00:05Z","Vessel":"Ship","Count":12,"Inventory":[{"Name":"gold","Name_Localised":"Gold","Count":12,"Stolen":0}]}""");
            File.WriteAllText(Path.Combine(tempDir, "Shipyard.json"),
                """{"timestamp":"2026-11-21T12:00:05Z","StationName":"Jameson Memorial","StarSystem":"Shinrarta Dezhra","PriceList":[{"ShipType":"anaconda","ShipType_Localised":"Anaconda","ShipPrice":146969450},{"ShipType":"asp","ShipType_Localised":"Asp Explorer","ShipPrice":6661153}]}""");

            string journalPath = Path.Combine(tempDir, "Journal.2026-11-21T120000.01.log");
            File.WriteAllLines(journalPath,
            [
                """{"timestamp":"2026-11-21T12:00:00Z","event":"LoadGame","Commander":"Test","Ship":"Anaconda","FuelLevel":24.5,"FuelCapacity":32.0,"Credits":10000000}""",
                """{"timestamp":"2026-11-21T12:00:01Z","event":"Location","StarSystem":"Shinrarta Dezhra","StarPos":[55.71875,17.59375,27.15625],"Docked":false}""",
                """{"timestamp":"2026-11-21T12:00:02Z","event":"DockingGranted","LandingPad":14,"StationName":"Jameson Memorial","StationType":"Orbis"}"""
            ]);

            var cfgSvc = CreateIsolatedConfig(tempDir);
            var bindings = new BindingsService(cfgSvc);
            using var inputSim = new InputSimulatorService(bindings, cfgSvc);
            var eventHub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfgSvc, inputSim, eventHub, autoStart: false);
            watcher.RefreshStateForTest();

            var st = watcher.State;
            Assert(st.CommanderName == "CMDR Test", $"Expected CMDR Test, got '{st.CommanderName}'.");
            Assert(st.CurrentSystem == "Shinrarta Dezhra", $"Expected Shinrarta Dezhra, got '{st.CurrentSystem}'.");
            Assert(st.AssignedLandingPad == 14, $"Expected AssignedLandingPad=14, got {st.AssignedLandingPad}.");
            Assert(st.CargoInventory.Any(c => c.Name.Equals("Gold", StringComparison.OrdinalIgnoreCase) && c.Count == 12),
                "Expected 12t Gold in CargoInventory.");
            Assert(st.Shipyard.Items.Count == 2, $"Expected 2 ships in Shipyard.Items, got {st.Shipyard.Items.Count}.");
            Assert(st.Shipyard.StationName == "Jameson Memorial", $"Expected Shipyard.StationName='Jameson Memorial', got '{st.Shipyard.StationName}'.");

            // Jumping to another system must clear stale AssignedLandingPad
            File.AppendAllText(journalPath,
                """{"timestamp":"2026-11-21T12:05:00Z","event":"FSDJump","StarSystem":"Sol","StarPos":[0,0,0],"JumpDist":64.2}""" + Environment.NewLine);
            watcher.RefreshStateForTest();
            Assert(watcher.State.CurrentSystem == "Sol", $"Expected Sol after FSDJump, got '{watcher.State.CurrentSystem}'.");
            Assert(watcher.State.AssignedLandingPad is null or 0, $"Expected AssignedLandingPad cleared after FSDJump, got '{watcher.State.AssignedLandingPad}'.");
        }
    }

    private static void TestFullSessionJournalReplay()
    {
        using var tempScope = new TempTestDir("replay");
        string tempDir = tempScope.Path;
        {
            string journalPath = Path.Combine(tempDir, "Journal.2026-11-22T010000.01.log");
            File.WriteAllLines(journalPath,
            [
                """{"timestamp":"2026-11-22T01:00:00Z","event":"LoadGame","Commander":"ReplayCmdr","Ship":"Mandalay","ShipName":"Starlight","ShipIdent":"STR-01","FuelLevel":32.0,"FuelCapacity":32.0,"Credits":50000000}""",
                """{"timestamp":"2026-11-22T01:00:05Z","event":"Location","StarSystem":"Sol","StarPos":[0,0,0],"Docked":true,"StationName":"Galileo"}""",
                """{"timestamp":"2026-11-22T01:01:00Z","event":"Undocked","StationName":"Galileo"}""",
                """{"timestamp":"2026-11-22T01:02:00Z","event":"FSDJump","StarSystem":"Alpha Centauri","StarPos":[3.03,-0.09,3.15],"JumpDist":4.37}""",
                """{"timestamp":"2026-11-22T01:03:00Z","event":"Scan","BodyName":"Alpha Centauri 3","PlanetClass":"Earthlike body","DistanceFromArrivalLS":520.0,"WasDiscovered":false,"WasMapped":false}""",
                """{"timestamp":"2026-11-22T01:04:00Z","event":"SAASignalsFound","BodyName":"Alpha Centauri 3","Signals":[{"Type":"$SAA_SignalType_Biological;","Count":3}]}""",
                """{"timestamp":"2026-11-22T01:05:00Z","event":"ScanOrganic","ScanType":"Log","Species":"$Codex_Ent_Stratum_07_Name;","Species_Localised":"Stratum Tectonicas","Body":3}""",
                """{"timestamp":"2026-11-22T01:06:00Z","event":"ScanOrganic","ScanType":"Sample","Species":"$Codex_Ent_Stratum_07_Name;","Species_Localised":"Stratum Tectonicas","Body":3}""",
                """{"timestamp":"2026-11-22T01:07:00Z","event":"ScanOrganic","ScanType":"Analyse","Species":"$Codex_Ent_Stratum_07_Name;","Species_Localised":"Stratum Tectonicas","Body":3}""",
                """{"timestamp":"2026-11-22T01:08:00Z","event":"MiningRefined","Type":"$platinum_name;","Type_Localised":"Platinum"}""",
                """{"timestamp":"2026-11-22T01:09:00Z","event":"Bounty","Target":"python","TotalReward":350000,"VictimFaction":"Pirate Gang"}""",
                """{"timestamp":"2026-11-22T01:10:00Z","event":"DockingGranted","LandingPad":27,"StationName":"Hutton Orbital","StationType":"Outpost"}"""
            ]);

            var cfgSvc = CreateIsolatedConfig(tempDir);
            cfgSvc.Current.EnableEdsmSync = false;
            var bindings = new BindingsService(cfgSvc);
            using var inputSim = new InputSimulatorService(bindings, cfgSvc);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfgSvc, inputSim, hub, autoStart: false);
            watcher.RefreshStateForTest();

            var st = watcher.State;
            Assert(st.CommanderName == "CMDR ReplayCmdr", $"Expected CMDR ReplayCmdr, got '{st.CommanderName}'.");
            Assert(st.CurrentSystem == "Alpha Centauri", $"Expected Alpha Centauri, got '{st.CurrentSystem}'.");
            Assert(st.ExplorationBodies.Any(b => b.BodyName == "Alpha Centauri 3"), "Expected Earthlike body recorded in ExplorationBodies.");
            Assert(st.MiningSession.TotalRefinedTons == 1, $"Expected 1t refined Platinum, got {st.MiningSession.TotalRefinedTons}.");
            Assert(st.CombatSession.TotalKills == 1 && st.CombatSession.PendingCredits == 350000,
                $"Expected 1 kill / 350k CR bounty, got {st.CombatSession.TotalKills} / {st.CombatSession.PendingCredits}.");
            Assert(st.AssignedLandingPad == 27, $"Expected LandingPad 27, got {st.AssignedLandingPad}.");
            Assert(st.RecentEvents.Count >= 4, $"Expected >= 4 recent flight-log events, got {st.RecentEvents.Count}.");
        }
    }

    private static void TestConfigRoundTripAndResilience()
    {
        var original = new AppConfig
        {
            InterfaceLanguage = "es-ES",
            WebServerPort = 8443,
            EnableFrontierCapi = true,
            EnableEdsmSync = true,
            EnableDiscord = true,
            MiningMinPercent = 35,
            MiningTargetMinerals = "Platinum, Osmium",
            EngineeringWishlistBlueprints = ["fsd_range_g5", "thrusters_dirty_g5"]
        };

        string json = JsonSerializer.Serialize(original, AppConfigJsonContext.Default.AppConfig);
        var restored = JsonSerializer.Deserialize(json, AppConfigJsonContext.Default.AppConfig);
        Assert(restored is not null, "AppConfig deserialized to null.");
        Assert(restored!.InterfaceLanguage == "es-ES" && restored.WebServerPort == 8443, "Core config fields lost on round-trip.");
        Assert(restored.EnableFrontierCapi && restored.EnableEdsmSync && restored.EnableDiscord, "Integration opt-in flags lost on round-trip.");
        Assert(restored.MiningMinPercent == 35 && restored.EngineeringWishlistBlueprints.Count == 2, "Operational config fields lost on round-trip.");

        // C# 14 field-backed property clamping must keep out-of-range settings safe
        var clamped = new AppConfig { WebServerPort = 80, DesktopFontScalePercent = 500, AlertSoundVolumePercent = -20, MiningMinPercent = 0 };
        Assert(clamped.WebServerPort == 1024 && clamped.DesktopFontScalePercent == 200 && clamped.AlertSoundVolumePercent == 0 && clamped.MiningMinPercent == 1,
            "AppConfig field-backed clamping failed.");
        var minScale = new AppConfig { DesktopFontScalePercent = 30 };
        var midLowScale = new AppConfig { DesktopFontScalePercent = 55 };
        Assert(minScale.DesktopFontScalePercent == 50 && midLowScale.DesktopFontScalePercent == 55,
            "AppConfig.DesktopFontScalePercent must align with the 50..200% UI zoom range.");

        // Unknown/legacy JSON fields must not break deserialization
        string legacyJson = """{"InterfaceLanguage":"fr-FR","LegacyRemovedField":true,"ObsoleteCounter":999}""";
        var fromLegacy = JsonSerializer.Deserialize(legacyJson, AppConfigJsonContext.Default.AppConfig);
        Assert(fromLegacy is { InterfaceLanguage: "fr-FR", EnableEddnUpload: false },
            "AppConfig must ignore unknown legacy fields and keep opt-in defaults false.");
    }

    private static void TestDeterministicFuzzingAndCorruptionResilience()
    {
        using var tempScope = new TempTestDir("fuzz");
        string tempDir = tempScope.Path;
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

            var cfgSvc = CreateIsolatedConfig(tempDir);
            var bindings = new BindingsService(cfgSvc);
            using var inputSim = new InputSimulatorService(bindings, cfgSvc);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfgSvc, inputSim, hub, autoStart: false);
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

        // 3. Production 3D Galactic coordinate distance invariants via EdastroCanonnService.SortByDistance:
        //    non-negativity, symmetry, ordering monotonicity, and triangle inequality
        for (int i = 0; i < 100; i++)
        {
            double ax = rng.NextDouble() * 40000 - 20000, ay = rng.NextDouble() * 4000 - 2000, az = rng.NextDouble() * 65000 - 10000;
            double bx = rng.NextDouble() * 40000 - 20000, by = rng.NextDouble() * 4000 - 2000, bz = rng.NextDouble() * 65000 - 10000;
            double cx = rng.NextDouble() * 40000 - 20000, cy = rng.NextDouble() * 4000 - 2000, cz = rng.NextDouble() * 65000 - 10000;
            var carrierA = new DssaCarrierItem("A-1", "Carrier A", "SysA", "Region", "Operational", 0, ax, ay, az);
            var carrierB = new DssaCarrierItem("B-2", "Carrier B", "SysB", "Region", "Operational", 0, bx, by, bz);
            var carrierC = new DssaCarrierItem("C-3", "Carrier C", "SysC", "Region", "Operational", 0, cx, cy, cz);
            var fromA = EdastroCanonnService.SortByDistance([carrierA, carrierB, carrierC], ax, ay, az, limit: 3);
            var fromB = EdastroCanonnService.SortByDistance([carrierA], bx, by, bz, limit: 1);
            var fromBtoC = EdastroCanonnService.SortByDistance([carrierC], bx, by, bz, limit: 1);
            double dab = fromA.First(c => c.Callsign == "B-2").DistanceLy;
            double dac = fromA.First(c => c.Callsign == "C-3").DistanceLy;
            double dba = fromB[0].DistanceLy;
            double dbc = fromBtoC[0].DistanceLy;
            Assert(fromA[0].Callsign == "A-1" && fromA[0].DistanceLy == 0 && dab >= 0 && Math.Abs(dab - dba) < 1e-9,
                "Production 3D SortByDistance self-zero/symmetry violated.");
            Assert(dac <= dab + dbc + 1e-6, $"Triangle inequality violated on SortByDistance: {dac} > {dab} + {dbc}.");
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

    private static void TestBlockATelemetryAndModelHardening()
    {
        using var tempScope = new TempTestDir("blocka");
        string tempDir = tempScope.Path;
        string cfgPath = tempScope.Combine("config.json");
        {
            var cfg = new ConfigService(cfgPath);
            cfg.Current.JournalFolderPath = tempDir;
            cfg.Current.CaptureUnhandledEvents = false;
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
            using var inputSim = new InputSimulatorService(bindings, reloadedCfg);
            using var watcher = new EliteFileWatcherService(reloadedCfg, inputSim, hub, autoStart: false);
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

            // 6. Phase 3C TelemetryStateEngine pure in-memory replay (zero disk files, zero FileSystemWatcher, zero timers)
            var fixedTime = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
            var callbackOrder = new List<string>();
            ShipState? lastSyncedSnapshot = null;
            var engine = new TelemetryStateEngine(
                reloadedCfg,
                new TelemetryEngineCallbacks
                {
                    SyncPublishedSnapshot = snap =>
                    {
                        lastSyncedSnapshot = snap;
                        callbackOrder.Add("snapshot");
                    },
                    PublishJournalEvent = ev => callbackOrder.Add($"event:{ev.EventType}")
                },
                new FixedUtcTimeProvider(fixedTime));

            engine.ApplyJournalLine("""{"timestamp":"2026-12-03T12:00:01Z","event":"LoadGame","Commander":"PureMem","Ship":"Krait_MkII","ShipID":42,"Credits":123456,"FuelCapacity":32.0}""", flushBatch: true);
            engine.ApplyJournalLine("""{"timestamp":"2026-12-03T12:00:02Z","event":"Loadout","Ship":"Krait_MkII","ShipID":42,"Modules":[{"Slot":"Armour","Item":"krait_mkii_armour_grade1","On":true,"Priority":0,"Health":1.0},{"Slot":"MediumHardpoint1","Item":"hpt_beamlaser_gimbal_medium","On":true,"Priority":1,"Health":1.0}]}""", flushBatch: true);
            engine.ApplyJournalLine("""{"timestamp":"2026-12-03T12:00:03Z","event":"FSDJump","StarSystem":"Shinrarta Dezhra","SystemAddress":3932277478106,"StarPos":[55.71875,17.59375,27.15625],"JumpDist":14.5}""", flushBatch: true);
            engine.ApplyJournalLine("""{"timestamp":"2026-12-03T12:00:04Z","event":"Scan","BodyName":"Shinrarta Dezhra A 1","BodyID":2,"PlanetClass":"Water world","SurfaceGravity":9.80665}""", flushBatch: true);
            using (var modDoc = JsonDocument.Parse("""{"Modules":[{"Slot":"MediumHardpoint1","Item":"hpt_beamlaser_gimbal_medium","Power":1.42,"Priority":2}]}"""))
                engine.ApplyModulesInfoJson(modDoc.RootElement);
            uint latLongFlags = (uint)(EliteStatusFlags.HasLatLong | EliteStatusFlags.InMainShip);
            using (var stDoc1 = JsonDocument.Parse($"{{\"Flags\":{latLongFlags},\"Flags2\":0,\"Latitude\":10.0,\"Longitude\":20.0,\"PlanetRadius\":1000000.0,\"Heading\":90.0}}"))
                engine.ApplyStatusJson(stDoc1.RootElement);
            engine.ApplyJournalLine("""{"timestamp":"2026-12-03T12:00:05Z","event":"ScanOrganic","ScanType":"Log","Species":"Stratum Tectonicas","Genus":"Stratum","Body":2}""", flushBatch: true);
            using (var stDoc2 = JsonDocument.Parse($"{{\"Flags\":{latLongFlags},\"Flags2\":0,\"Latitude\":10.02,\"Longitude\":20.02,\"PlanetRadius\":1000000.0,\"Heading\":180.0}}"))
                engine.ApplyStatusJson(stDoc2.RootElement);
            engine.SyncSessionStatsToState();

            var engSnap = engine.CreateSnapshot();
            Assert(lastSyncedSnapshot is not null && lastSyncedSnapshot.CurrentSystem == "Shinrarta Dezhra",
                "TelemetryStateEngine must publish in-memory snapshot.");
            Assert(callbackOrder.IndexOf("snapshot") < callbackOrder.IndexOf("event:LoadGame") &&
                   callbackOrder.IndexOf("event:LoadGame") < callbackOrder.LastIndexOf("snapshot") &&
                   callbackOrder.LastIndexOf("snapshot") < callbackOrder.IndexOf("event:ScanOrganic"),
                "TelemetryStateEngine must invoke SyncPublishedSnapshot before PublishJournalEvent on every line.");
            Assert(engSnap.ShipModules.Any(m => m.Slot == "Armour") &&
                   engSnap.ShipModules.First(m => m.Slot == "MediumHardpoint1").Priority == 3,
                "TelemetryStateEngine must merge ModulesInfo power/priority while preserving Armour.");
            Assert(engSnap.ExobiologyTracker is { SamplesCollected: 1 } trk && trk.CurrentDistanceMeters > 0,
                "TelemetryStateEngine must project Exobiology distance in-memory from ScanOrganic + Status.");
            Assert(engSnap.SessionStats?.StartedAtUtc == new DateTimeOffset(2026, 12, 3, 12, 0, 1, TimeSpan.Zero),
                "TelemetryStateEngine LoadGame must seed SessionStats StartedAtUtc from event timestamp.");
            engine.ResetSessionStats();
            Assert(engine.CreateSnapshot().SessionStats?.StartedAtUtc == fixedTime,
                "TelemetryStateEngine ResetSessionStats must use injected TimeProvider.");

            // 7. Block 1 Audit Regression Invariants:
            // 7a. NavRoute fuel-star analysis must advance past route[0] on jump and keep IsCurrentSystem synced
            using (var navDoc = JsonDocument.Parse("""
                {"Route":[
                  {"StarSystem":"Shinrarta Dezhra","StarClass":"K","StarPos":[0,0,0]},
                  {"StarSystem":"FuelHop1","StarClass":"M","StarPos":[10,0,0]},
                  {"StarSystem":"NoScoop","StarClass":"T","StarPos":[20,0,0]},
                  {"StarSystem":"EndSystem","StarClass":"L","StarPos":[30,0,0]}
                ]}
                """))
                engine.ApplyNavRouteJson(navDoc.RootElement);
            Assert(engine.CreateSnapshot().JumpsToNextFuelStar == 1 && !engine.CreateSnapshot().RouteHasNoFuelStar,
                "Initial NavRoute must see next fuel star 1 jump ahead.");
            engine.ApplyJournalLine("""{"timestamp":"2026-12-03T12:01:00Z","event":"FSDJump","StarSystem":"FuelHop1","SystemAddress":999,"StarPos":[10,0,0],"JumpDist":10.0}""", flushBatch: true);
            var afterJumpSnap = engine.CreateSnapshot();
            Assert(afterJumpSnap.RouteHasNoFuelStar && afterJumpSnap.JumpsToNextFuelStar is null &&
                   !afterJumpSnap.NavRoute[0].IsCurrentSystem && afterJumpSnap.NavRoute[1].IsCurrentSystem,
                "NavRoute fuel-star analysis must advance past origin system after FSDJump.");

            // 7b. Continuation journal part parsing + mid-session .01 + .02 startup replay
            Assert(EliteFileWatcherService.TryParseJournalContinuationPart(@"C:\Logs\Journal.2026-04-12T180000.99.log", out var p99, out int n99) &&
                   EliteFileWatcherService.TryParseJournalContinuationPart(@"C:\Logs\Journal.2026-04-12T180000.100.log", out var p100, out int n100) &&
                   p99 == p100 && n99 == 99 && n100 == 100,
                "Continuation journal parser must extract numeric parts cleanly beyond .99.log.");
            string contDir = Path.Combine(tempDir, "cont_replay");
            Directory.CreateDirectory(contDir);
            File.WriteAllText(Path.Combine(contDir, "Journal.2026-12-04T100000.01.log"),
                "{\"timestamp\":\"2026-12-04T10:00:01Z\",\"event\":\"LoadGame\",\"Commander\":\"ContCmdr\",\"Ship\":\"Krait_MkII\",\"ShipID\":77}\n",
                Encoding.UTF8);
            var part2Path = Path.Combine(contDir, "Journal.2026-12-04T100000.02.log");
            File.WriteAllText(part2Path,
                "{\"timestamp\":\"2026-12-04T10:05:00Z\",\"event\":\"FSDJump\",\"StarSystem\":\"Colonia\",\"SystemAddress\":3238296097059,\"JumpDist\":22.0}\n",
                Encoding.UTF8);
            File.SetLastWriteTimeUtc(part2Path, DateTime.UtcNow.AddSeconds(5));
            var contCfg = new ConfigService(Path.Combine(tempDir, "cont_config.json"));
            contCfg.Current.JournalFolderPath = contDir;
            contCfg.Current.CaptureUnhandledEvents = false;
            using (var contInput = new InputSimulatorService(new BindingsService(contCfg), contCfg))
            using (var contWatcher = new EliteFileWatcherService(contCfg, contInput, new GameEventHub(), autoStart: false))
            {
                contWatcher.RefreshStateForTest();
                Assert(contWatcher.State.IsGameDetected &&
                       contWatcher.State.CommanderName == "CMDR ContCmdr" &&
                       contWatcher.State.CurrentSystem == "Colonia",
                    $"Mid-session continuation startup on .02.log must replay .01.log first (Cmdr='{contWatcher.State.CommanderName}', Sys='{contWatcher.State.CurrentSystem}').");
            }

            // 7c. Exact process name match
            Assert(EliteFileWatcherService.IsEliteProcessName("EliteDangerous64") &&
                   !EliteFileWatcherService.IsEliteProcessName("EliteDangerousMarketConnector"),
                "IsEliteProcessName must match exact game binaries and reject third-party tools.");

            // 7d. Raw Elements material category, SuitName_Localised + SwitchSuitLoadout, and ShipyardSwap ShipType
            engine.ApplyJournalLine("""{"timestamp":"2026-12-03T12:02:00Z","event":"Materials","Raw":[{"Name":"carbon","Count":10}],"Manufactured":[],"Encoded":[]}""", flushBatch: true);
            engine.ApplyJournalLine("""{"timestamp":"2026-12-03T12:02:05Z","event":"MaterialTrade","TraderType":"raw","Paid":{"Material":"carbon","Category":"$MICRORESOURCE_CATEGORY_Elements;","Quantity":3},"Received":{"Material":"iron","Category":"$MICRORESOURCE_CATEGORY_Elements;","Quantity":9}}""", flushBatch: true);
            engine.ApplyJournalLine("""{"timestamp":"2026-12-03T12:02:10Z","event":"SwitchSuitLoadout","SuitName":"ExplorationSuit_Class3","SuitName_Localised":"Artemis","LoadoutName":"Exo Runner"}""", flushBatch: true);
            engine.ApplyJournalLine("""{"timestamp":"2026-12-03T12:02:15Z","event":"ShipyardSwap","ShipType":"mandalay","ShipType_Localised":"Mandalay","ShipID":88}""", flushBatch: true);
            var b7Snap = engine.CreateSnapshot();
            Assert((b7Snap.MaterialsInventory.FirstOrDefault(m => m.Name == "carbon")?.Count ?? -1) == 7 &&
                   (b7Snap.MaterialsInventory.FirstOrDefault(m => m.Name == "iron")?.Count ?? -1) == 9,
                "Raw MaterialTrade with $MICRORESOURCE_CATEGORY_Elements; must update inventory.");
            Assert(b7Snap.ActiveSuit == "Artemis" && b7Snap.ActiveSuitLoadout == "Exo Runner",
                $"SwitchSuitLoadout must read SuitName_Localised (got '{b7Snap.ActiveSuit}').");
            Assert(b7Snap.ShipType == "Mandalay" && b7Snap.ShipId == 88,
                $"ShipyardSwap must update ShipType (got '{b7Snap.ShipType}').");

            // 7e. Exploration AxialTilt radians -> degrees, Water giant not Class G star, and DSS Ring ignored
            var earthBody = new ExplorationBodyItem
            {
                PlanetClass = "Earth-like world",
                AxialTilt = 0.409092, // Earth ~23.44 deg
                OrbitalInclination = 0.25,
                SurfacePressure = 101325
            };
            var translatedEarth = ExplorationTranslations.Present(earthBody, "en-GB");
            Assert(earthBody.OrbitalDetailsDisplay.Contains("23,4°", StringComparison.Ordinal) &&
                   translatedEarth.Orbital.Contains("23.4°", StringComparison.Ordinal) &&
                   translatedEarth.Orbital.Contains("Pa", StringComparison.Ordinal),
                $"AxialTilt must convert radians to degrees ('{earthBody.OrbitalDetailsDisplay}' / '{translatedEarth.Orbital}').");
            engine.ApplyJournalLine("""{"timestamp":"2026-12-03T12:03:00Z","event":"SAAScanComplete","BodyName":"FuelHop1 A Ring","BodyID":91,"ProbesUsed":1}""", flushBatch: true);
            Assert(!engine.CreateSnapshot().ExplorationBodies.Any(b => b.BodyName.EndsWith("Ring", StringComparison.OrdinalIgnoreCase)),
                "DSS ring scan must not be added as a celestial body.");
            engine.SyncSpanshSystemBodies(new SpanshSystemSnapshot
            {
                Id64 = 999,
                Name = "FuelHop1",
                FetchedAtUtc = DateTimeOffset.UtcNow,
                Bodies = [new SpanshBodySummary("FuelHop1 3", "Water giant with life", 1200, false, BodyId: 55)]
            });
            var waterGiant = engine.CreateSnapshot().ExplorationBodies.FirstOrDefault(b => b.BodyId == 55);
            Assert(waterGiant is not null && waterGiant.StarType == "" && waterGiant.PlanetClass.Contains("Water giant", StringComparison.OrdinalIgnoreCase),
                $"Water giant must not be misclassified as Class G star (StarType='{waterGiant?.StarType}').");

            // 7f. Partial exploration data sale, Missions snapshot preservation, MassacreStacks split, TargetShip WantedEnemy
            engine.ApplyJournalLine("""{"timestamp":"2026-12-03T12:03:10Z","event":"Scan","BodyName":"FuelHop1 1","BodyID":10,"PlanetClass":"Water world","MassEM":1.0,"WasDiscovered":false,"WasMapped":false,"DistanceFromArrivalLS":50.0}""", flushBatch: true);
            long beforePartialSale = engine.CreateSnapshot().UnsoldCartographyCredits;
            engine.ApplyJournalLine("""{"timestamp":"2026-12-03T12:03:15Z","event":"SellExplorationData","Systems":["OtherUnrelatedSystem"],"Discovered":[],"BaseValue":1000,"Bonus":0,"TotalEarnings":1000}""", flushBatch: true);
            Assert(beforePartialSale > 0 && engine.CreateSnapshot().UnsoldCartographyCredits == beforePartialSale,
                "Partial SellExplorationData for another system must preserve unsold FuelHop1 credits.");

            engine.ApplyJournalLine("""{"timestamp":"2026-12-03T12:03:20Z","event":"MissionAccepted","MissionID":501,"Name":"Massacre Pirates A","Faction":"Gold Guild","TargetFaction":"Red Raiders","KillCount":12,"Reward":1000000}""", flushBatch: true);
            engine.ApplyJournalLine("""{"timestamp":"2026-12-03T12:03:21Z","event":"MissionAccepted","MissionID":502,"Name":"Massacre Pirates B","Faction":"Gold Guild","TargetFaction":"Blue Syndicate","KillCount":8,"Reward":800000}""", flushBatch: true);
            engine.ApplyJournalLine("""{"timestamp":"2026-12-03T12:03:22Z","event":"Missions","Active":[{"MissionID":501,"Name":"Massacre Pirates A","PassengerMission":false,"Expires":3600},{"MissionID":502,"Name":"Massacre Pirates B","PassengerMission":false,"Expires":3600}]}""", flushBatch: true);
            var missionSnap = engine.CreateSnapshot();
            Assert(missionSnap.ActiveMissions.Count == 2 &&
                   missionSnap.ActiveMissions.First(m => m.Id == "501").KillCount == 12 &&
                   missionSnap.MassacreStacks.Count == 2,
                $"Missions snapshot must preserve MissionAccepted fields and group MassacreStacks by TargetFaction (stacks={missionSnap.MassacreStacks.Count}).");

            // 7g. Models contracts: LastLoadoutJson + IsInteresting JsonIgnore, Null SystemName, ModuleDisplayCatalog, TargetShip, FormattedBind, Frozen MaterialGrades
            var serializedShip = JsonSerializer.Serialize(new ShipState { LastLoadoutJson = "{\"secret\":true}" });
            var serializedBody = JsonSerializer.Serialize(earthBody);
            Assert(!serializedShip.Contains("LastLoadoutJson", StringComparison.Ordinal) &&
                   !serializedBody.Contains("IsInteresting", StringComparison.Ordinal),
                "ShipState.LastLoadoutJson and ExplorationBodyItem.IsInteresting must be omitted from JSON serialization.");
            var safeFactions = UnifiedDataMerger.BuildUnifiedFactions(
                new ShipState { CurrentSystem = "Sol" },
                [new EliteBgsFactionWatchItem { FactionName = "Pilot Group", SystemName = null! }],
                includeRemoteWatchlist: true);
            Assert(safeFactions.Count == 1 && safeFactions[0].SystemName == "—",
                "BuildUnifiedFactions must handle null SystemName safely.");
            Assert(ModuleDisplayCatalog.Format("int_guardianpowerplant_size5", "en-GB").Contains("Guardian Hybrid Power Plant", StringComparison.Ordinal) &&
                   ModuleDisplayCatalog.Format("hpt_advancedtorppylon_fixed_medium", "de-DE") == "Klasse 2 Torpedopylon (Fest)" &&
                   new TargetShipState { LegalStatus = "WantedEnemy" }.IsWanted &&
                   new GameBinding { PrimaryDevice = "Keyboard", PrimaryKey = "", SecondaryDevice = "Joystick", SecondaryKey = "Joy_1" }.FormattedBind == "Joystick: Joy_1" &&
                   MaterialMetadataCatalog.TryGetGrade("elements", "selenium", out int selGrade) && selGrade == 4,
                "Model catalog, soft-hyphen, WantedEnemy, FormattedBind, and frozen MaterialMetadataCatalog invariants must hold.");

            // 7h. Block 1 regressions: Repair Items+Canopy, SRV cargo protection, NewShipID swap, Allegiance fallback,
            //     Missions Expires clamp, CarrierStats all-inactive Crew + updateCache, NavRoute guard, CSV CWE-1236, HeaderTelemetry(onlyEnabled)
            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:00:00Z","event":"CockpitBreached"}""", flushBatch: true);
            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:00:01Z","event":"HullDamage","Health":0.55}""", flushBatch: true);
            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:00:02Z","event":"Loadout","Ship":"Krait_MkII","ShipID":88,"Modules":[{"Slot":"FrameShiftDrive","Item":"int_hyperdrive_size5_class5","On":true,"Priority":0,"Health":0.40}]}""", flushBatch: true);
            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:00:05Z","event":"Repair","Items":["LifeSupport","Hull","int_hyperdrive_size5_class5"]}""", flushBatch: true);
            var repSnap = engine.CreateSnapshot();
            Assert(!repSnap.CockpitBreached &&
                   Math.Abs(repSnap.HullHealth - 100.0) < 0.01 &&
                   repSnap.FsdHealthPercent == 100 &&
                   repSnap.ShipModules.First(m => m.Slot == "FrameShiftDrive").HealthPercent == 100,
                $"Repair with LifeSupport+Items must fix canopy, hull, and FSD (breach={repSnap.CockpitBreached}, hull={repSnap.HullHealth}, fsd={repSnap.FsdHealthPercent}).");

            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:01:00Z","event":"MarketBuy","Type":"gold","Count":10,"BuyPrice":50000,"TotalCost":500000}""", flushBatch: true);
            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:01:05Z","event":"LaunchSRV"}""", flushBatch: true);
            using (var srvStatusDoc = JsonDocument.Parse("""{"timestamp":"2026-12-07T10:01:10Z","event":"Status","Flags":67108864,"Flags2":0,"Cargo":0}"""))
                engine.ApplyStatusJson(srvStatusDoc.RootElement);
            using (var srvCargoDoc = JsonDocument.Parse("""{"timestamp":"2026-12-07T10:01:11Z","event":"Cargo","Vessel":"SRV","Inventory":[]}"""))
                engine.ApplyCargoJson(srvCargoDoc.RootElement);
            Assert(engine.CreateSnapshot().CargoValueAtRiskCredits == 500000,
                $"SRV telemetry with empty SRV hold must NOT wipe ship CargoValueAtRiskCredits (got {engine.CreateSnapshot().CargoValueAtRiskCredits}).");
            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:01:20Z","event":"DockSRV"}""", flushBatch: true);
            using (var shipCargoEmptyDoc = JsonDocument.Parse("""{"timestamp":"2026-12-07T10:01:25Z","event":"Cargo","Vessel":"Ship","Inventory":[]}"""))
                engine.ApplyCargoJson(shipCargoEmptyDoc.RootElement);
            Assert(engine.CreateSnapshot().CargoValueAtRiskCredits == 0, "Empty ship Cargo.json after DockSRV must clear CargoValueAtRiskCredits.");

            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:02:00Z","event":"ShipyardSwap","ShipType":"asp","ShipType_Localised":"Asp Explorer","NewShipID":999,"ShipID":88}""", flushBatch: true);
            var swapSnap = engine.CreateSnapshot();
            Assert(swapSnap.ShipId == 999 && !swapSnap.HasLoadoutTelemetry && swapSnap.ShipModules.Count == 0 && swapSnap.FsdHealthPercent is null,
                $"ShipyardSwap must prefer NewShipID and clear stale loadout/modules (id={swapSnap.ShipId}, mods={swapSnap.ShipModules.Count}).");

            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:03:00Z","event":"Location","StarSystem":"UnclaimedTest","SystemAddress":777111,"SystemAllegiance":""}""", flushBatch: true);
            Assert(engine.CreateSnapshot().AllegianceIsFallback, "Empty SystemAllegiance must activate AllegianceIsFallback.");
            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:03:10Z","event":"Location","StarSystem":"Sol","SystemAddress":10477373803,"SystemAllegiance":"Federation"}""", flushBatch: true);
            Assert(!engine.CreateSnapshot().AllegianceIsFallback && engine.CreateSnapshot().Allegiance == "Federation",
                "Populated SystemAllegiance must clear AllegianceIsFallback.");
            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:03:20Z","event":"Docked","StationName":"Galileo","StationType":"Coriolis","StationEconomy_Localised":"High Tech"}""", flushBatch: true);
            var dockedStations = UnifiedDataMerger.BuildUnifiedStations(engine.CreateSnapshot(), null);
            Assert(dockedStations.Count == 1 && dockedStations[0].Type == "Coriolis" && dockedStations[0].Economy == "High Tech",
                $"DockedStationType/Economy must survive into UnifiedDataMerger (type='{dockedStations.FirstOrDefault()?.Type}', eco='{dockedStations.FirstOrDefault()?.Economy}').");
            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:03:30Z","event":"Undocked","StationName":"Galileo"}""", flushBatch: true);
            Assert(string.IsNullOrEmpty(engine.CreateSnapshot().DockedStationType) && string.IsNullOrEmpty(engine.CreateSnapshot().DockedStationEconomy),
                "Undocked must clear DockedStationType and DockedStationEconomy.");

            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:04:00Z","event":"Missions","Active":[{"MissionID":601,"Name":"Extreme Clamp Test","Expires":9223372036854775807}]}""", flushBatch: true);
            Assert(engine.CreateSnapshot().ActiveMissions.Any(m => m.Id == "601" && m.Expiry.HasValue),
                "Missions with extreme Expires value must clamp safely without throwing.");

            var carrierTestState = new ShipState();
            CarrierJournal.Reset();
            try
            {
                using (var activeCrewDoc = JsonDocument.Parse("""{"event":"CarrierStats","CarrierID":3700001,"Callsign":"TST-001","Name":"ActiveCrew","Crew":[{"CrewRole":"Outfitting","Activated":true,"Enabled":true}]}"""))
                    CarrierJournal.Apply(carrierTestState, "CarrierStats", activeCrewDoc.RootElement);
                Assert(carrierTestState.Carrier?.CrewServices.Count == 1, "Initial CarrierStats must populate 1 active crew service.");
                using (var emptyCrewDoc = JsonDocument.Parse("""{"event":"CarrierStats","CarrierID":3700001,"Callsign":"TST-001","Name":"ActiveCrew","Crew":[]}"""))
                    CarrierJournal.Apply(carrierTestState, "CarrierStats", emptyCrewDoc.RootElement);
                Assert(carrierTestState.Carrier?.CrewServices.Count == 0 &&
                       carrierTestState.Carrier?.WeeklyUpkeep == CarrierCrewCatalog.CoreBaseWeeklyUpkeep,
                    "All-inactive Crew array in CarrierStats must clear stale CrewServices and reset upkeep.");
                using (var isolatedReplayDoc = JsonDocument.Parse("""{"event":"CarrierStats","CarrierID":3709999,"Callsign":"RPL-999","Name":"ReplayIsolated","Crew":[]}"""))
                    CarrierJournal.Apply(new ShipState(), "CarrierStats", isolatedReplayDoc.RootElement, updateCache: false);
                Assert(CarrierJournal.GetMostRecent()?.Id != 3709999,
                    "CarrierJournal.Apply(..., updateCache: false) must not pollute static carrier cache.");
            }
            finally
            {
                CarrierJournal.Reset();
            }

            using (var badRouteDoc = JsonDocument.Parse("""{"Route":["malformed",{"StarSystem":"Sol","StarPos":[0,0,0]},{"StarSystem":"Lave"}]}"""))
                Assert(engine.ApplyNavRouteJson(badRouteDoc.RootElement) &&
                       engine.CreateSnapshot().NavRoute.Count == 2,
                    "ApplyNavRouteJson must skip malformed non-object items and handle missing StarPos.");

            Assert(JournalEventHelpers.EscapeCsvCell("  =CMD()") == "\"'  =CMD()\"",
                "EscapeCsvCell must neutralize leading whitespace formula prefixes (CWE-1236).");

            var hdrCfg = new AppConfig
            {
                HeaderModules = ["system", "fuel", "hullShield"]
            };
            var fullHdr = HeaderTelemetry.Present(swapSnap, hdrCfg, "en-GB").Where(m => m.Enabled).Select(m => m.Id).ToArray();
            var fastHdr = HeaderTelemetry.Present(swapSnap, hdrCfg, "en-GB", onlyEnabled: true).Select(m => m.Id).ToArray();
            Assert(fullHdr.SequenceEqual(fastHdr) && fastHdr.Length == 3 && !fastHdr.Contains("credits") && !fastHdr.Contains("radio"),
                "HeaderTelemetry.Present(..., onlyEnabled: true) must match enabled modules cleanly.");

            // Block 2 Audit regressions (CMDR switch leak, history restore clobber, cross-system ApproachBody, FSS signals, numeric CarrierID, EDSM shipyard purge, replay CarrierJumpRequest, non-object JSON, display formatting)
            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:10:00Z","event":"LoadGame","Commander":"CmdrOne","FID":"F10001","Ship":"Anaconda","Credits":5000000}""", flushBatch: true);
            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:10:05Z","event":"Materials","Raw":[{"Name":"iron","Count":12}]}""", flushBatch: true);
            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:10:10Z","event":"MissionAccepted","MissionID":9001,"Name":"Courier Job","Faction":"Pilot Fed"}""", flushBatch: true);
            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:10:15Z","event":"LoadGame","Commander":"CmdrTwo","FID":"F20002","Ship":"SideWinder","Credits":1000}""", flushBatch: true);
            var cmdr2Snap = engine.CreateSnapshot();
            Assert(cmdr2Snap.CommanderFid == "F20002" &&
                   cmdr2Snap.ActiveMissions.Count == 0 &&
                   cmdr2Snap.MaterialsInventory.Count == 0 &&
                   cmdr2Snap.NavRoute.Count == 0,
                $"Same-session LoadGame CMDR switch must clear missions, materials, and route (missions={cmdr2Snap.ActiveMissions.Count}, mats={cmdr2Snap.MaterialsInventory.Count}, route={cmdr2Snap.NavRoute.Count}).");

            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:11:00Z","event":"Location","StarSystem":"LiveSystemA","SystemAddress":90001}""", flushBatch: true);
            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:11:05Z","event":"Scan","SystemName":"LiveSystemA","SystemAddress":90001,"BodyName":"LiveSystemA 1","BodyID":1,"SurfaceGravity":19.6133}""", flushBatch: true);
            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:11:10Z","event":"FSSBodySignals","SystemAddress":90001,"BodyName":"LiveSystemA 1","BodyID":1,"Signals":[{"Type":"$SAA_SignalType_Biological;","Count":3}]}""", flushBatch: true);
            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:11:12Z","event":"FSSBodySignals","SystemAddress":90001,"BodyName":"LiveSystemA 1","BodyID":1}""", flushBatch: true);
            var sigBody = engine.CreateSnapshot().ExplorationBodies.FirstOrDefault(b => b.BodyName == "LiveSystemA 1");
            Assert(sigBody?.BiologicalSignalCount == 3,
                "FSSBodySignals without a valid Signals array must preserve existing BiologicalSignalCount.");

            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:11:20Z","event":"Location","StarSystem":"LiveSystemB","SystemAddress":90002}""", flushBatch: true);
            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:11:25Z","event":"ApproachBody","StarSystem":"LiveSystemB","Body":"LiveSystemA 1"}""", flushBatch: true);
            Assert(engine.CreateSnapshot().ApproachBodyGravityG is null,
                "ApproachBody must not match gravity from a body in a previously visited system.");

            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:11:30Z","event":"ApproachBody","StarSystem":"LiveSystemB","Body":"LiveSystemB 2"}""", flushBatch: true);
            using (var histLocDoc = JsonDocument.Parse("""{"timestamp":"2026-12-06T09:00:00Z","event":"Location","StarSystem":"OldHistorySys","SystemAddress":11111}"""))
            {
                engine.TryMarkExplorationHistoryRequested("90002");
                engine.CompleteExplorationHistoryRestore("90002", new List<(string, JsonElement)> { ("Location", histLocDoc.RootElement.Clone()) });
            }
            var afterRestore = engine.CreateSnapshot();
            Assert(afterRestore.SystemAddress == "90002" && afterRestore.ApproachBodyName == "LiveSystemB 2",
                $"CompleteExplorationHistoryRestore must preserve live SystemAddress and ApproachBodyName (addr='{afterRestore.SystemAddress}', body='{afterRestore.ApproachBodyName}').");

            using (var fcMatsDoc = JsonDocument.Parse("""{"CarrierID":3701234,"Items":[]}"""))
            {
                engine.ApplyCarrierMaterialsJson(fcMatsDoc.RootElement);
                Assert(engine.CreateSnapshot().CarrierMaterialsStation == "3701234",
                    "ApplyCarrierMaterialsJson must fall back to numeric CarrierID.");
            }

            engine.ApplyJournalLine("""{"timestamp":"2026-12-07T10:11:35Z","event":"Docked","StarSystem":"LiveSystemB","StationName":"Orbital","StationType":"Coriolis"}""", flushBatch: true);
            bool appliedEdsmShipyard = engine.TryApplyEdsmShipyardFallback("LiveSystemB", "Orbital", new ShipyardSnapshot
            {
                Timestamp = DateTimeOffset.UtcNow,
                StationName = "Orbital",
                StarSystem = "LiveSystemB",
                DataSource = "EDSM",
                Items = [new ShipyardItem { ShipType = "cobra3", DisplayName = "Cobra MkIII", ShipPrice = 349718 }]
            });
            Assert(appliedEdsmShipyard && engine.CreateSnapshot().Shipyard.Available,
                "TryApplyEdsmShipyardFallback must populate EDSM Shipyard while docked.");
            engine.PurgeDisabledExternalData(new AppConfig { EnableEdsmSync = false });
            Assert(!engine.CreateSnapshot().Shipyard.Available,
                "PurgeDisabledExternalData must clear EDSM Shipyard when EnableEdsmSync is disabled.");

            var replayCarrierState = new ShipState();
            CarrierJournal.Reset();
            using (var replayStats = JsonDocument.Parse("""{"timestamp":"2023-01-01T10:00:00Z","event":"CarrierStats","CarrierID":3708888,"Callsign":"RPL-01","Name":"ReplayFC"}"""))
            using (var replayJump = JsonDocument.Parse("""{"timestamp":"2023-01-01T10:01:00Z","event":"CarrierJumpRequest","CarrierID":3708888,"SystemName":"Colonia","Body":"Colonia 1","DepartureTime":"2023-01-01T10:16:00Z"}"""))
            {
                CarrierJournal.Apply(replayCarrierState, "CarrierStats", replayStats.RootElement, updateCache: false);
                CarrierJournal.Apply(replayCarrierState, "CarrierJumpRequest", replayJump.RootElement, updateCache: false);
                Assert(replayCarrierState.Carrier?.Destination == "Colonia" && replayCarrierState.Carrier.DepartureTime.HasValue,
                    "CarrierJournal.Apply during replay must evaluate DepartureTime relative to event timestamp.");
            }
            CarrierJournal.Reset();

            using (var arrayDoc = JsonDocument.Parse("[1,2,3]"))
            {
                Assert(TelemetryStateEngine.ReadJsonString(arrayDoc.RootElement, "x", "ok") == "ok" &&
                       TelemetryStateEngine.ReadJsonIdentifier(arrayDoc.RootElement, "id") == "" &&
                       !engine.ApplyNavRouteJson(arrayDoc.RootElement),
                    "Non-object JsonElement inputs must safely return fallback values without throwing.");
            }

            var boardEntry = new MissionBoardEntry("Faction", "Target", "Mission", "Credits", "", 1000, 12.6, false, false, false, false, "");
            Assert(boardEntry.DistanceDisplay.Contains("12", StringComparison.Ordinal) &&
                   boardEntry.DistanceDisplay.EndsWith("6 Ly", StringComparison.Ordinal),
                $"MissionBoardEntry.DistanceDisplay must format with :0.0 instead of :0.1 (got '{boardEntry.DistanceDisplay}').");

            var nanHeaderState = new ShipState
            {
                CommanderName = "CMDR Test",
                HasStatusTelemetry = true,
                HasFuelCapacity = true,
                FuelMain = double.NaN,
                FuelMax = 32
            };
            var hdrFallback = HeaderTelemetry.Present(nanHeaderState, new AppConfig { HeaderModules = ["fuel"] }, "zz-INVALID", onlyEnabled: true);
            Assert(hdrFallback.Count == 1 && hdrFallback[0].Value == "---",
                "HeaderTelemetry.Present must fall back safely on invalid culture and non-finite FuelMain.");

            var nanSplit = new BuckyballJumpSplit(1, DateTimeOffset.UtcNow, "Sol", "G", 10, double.NaN);
            var longSplit = new BuckyballJumpSplit(2, DateTimeOffset.UtcNow, "Colonia", "G", 10, 25 * 3600 + 62.3);
            Assert(nanSplit.ElapsedDisplay == "00:00:00.0" && longSplit.ElapsedDisplay == "25:01:02.3",
                $"BuckyballJumpSplit.ElapsedDisplay must guard NaN and format >=24h totals (got '{longSplit.ElapsedDisplay}').");

            // Block 2 Audit v1.2.0 regressions: BOM-free AtomicWriteUtf8File & >512-byte Proton cmdline matching
            string bomTestPath = Path.Combine(Path.GetTempPath(), $"hudnopy-nobom-{Guid.NewGuid():N}.json");
            try
            {
                JournalEventHelpers.AtomicWriteUtf8File(bomTestPath, "{\"ok\":true}");
                byte[] writtenBytes = File.ReadAllBytes(bomTestPath);
                bool hasUtf8Bom = writtenBytes.Length >= 3 && writtenBytes[0] == 0xEF && writtenBytes[1] == 0xBB && writtenBytes[2] == 0xBF;
                Assert(!hasUtf8Bom && writtenBytes.Length > 0 && writtenBytes[0] == (byte)'{',
                    "JournalEventHelpers.AtomicWriteUtf8File must emit UTF-8 without a BOM.");
            }
            finally
            {
                try { if (File.Exists(bomTestPath)) File.Delete(bomTestPath); } catch { }
            }

            string longProtonPrefix = new('a', 700);
            byte[] longProtonCmdline = Encoding.UTF8.GetBytes($"/usr/bin/proton\0{longProtonPrefix}\0Z:\\steamapps\\common\\Elite Dangerous\\Products\\elite-dangerous-odyssey-64\\EliteDangerous64.exe\0/autorun");
            Assert(SystemHealthMonitorService.ContainsEliteCmdlineBytes(longProtonCmdline),
                "ContainsEliteCmdlineBytes must match EliteDangerous64.exe past byte 512 for long Proton command lines.");

            // Block 2 Second-Pass Re-Audit regressions
            var renameCarrierState = new ShipState();
            CarrierJournal.Reset();
            using (var buyDoc = JsonDocument.Parse("""{"event":"CarrierBuy","CarrierID":3707777,"Callsign":"RNM-01","Name":"OldName"}"""))
            using (var renDoc = JsonDocument.Parse("""{"event":"CarrierNameChange","CarrierID":3707777,"Name":"NewName"}"""))
            {
                Assert(CarrierJournal.Apply(renameCarrierState, "CarrierBuy", buyDoc.RootElement, updateCache: false) &&
                       CarrierJournal.Apply(renameCarrierState, "CarrierNameChange", renDoc.RootElement, updateCache: false) &&
                       renameCarrierState.Carrier?.Name == "NewName",
                    "CarrierJournal.Apply must handle real Journal event name 'CarrierNameChange'.");
            }
            renameCarrierState.Carrier!.DockingAccess = null!;
            renameCarrierState.Carrier.JumpRange = double.NaN;
            var carrierDisplay = CarrierTranslations.Present(renameCarrierState.Carrier, "en-GB");
            Assert(carrierDisplay.HasCarrier && carrierDisplay.Rows.Any(r => r.Value == "—"),
                "CarrierTranslations.Present must tolerate null DockingAccess and NaN JumpRange.");
            CarrierJournal.Reset();

            using (var nonStrMusic = JsonDocument.Parse("""{"event":"Music","MusicTrack":42}"""))
            using (var nonStrJump = JsonDocument.Parse("""{"event":"StartJump","JumpType":42}"""))
            using (var nonObjArr = JsonDocument.Parse("[1,2,3]"))
            {
                Assert(!TelemetryStateEngine.IsJournalEventHandled("Music", nonStrMusic.RootElement) &&
                       !TelemetryStateEngine.IsJournalEventHandled("StartJump", nonStrJump.RootElement) &&
                       !TelemetryStateEngine.IsJournalEventHandled("Repair", nonObjArr.RootElement) &&
                       TelemetryStateEngine.IsJournalEventHandled("CarrierNameChange", nonObjArr.RootElement) &&
                       TelemetryStateEngine.IsJournalEventHandled("AsteroidCracked", nonObjArr.RootElement),
                    "IsJournalEventHandled must guard JSON value kinds and recognize CarrierNameChange / AsteroidCracked.");

                engine.ApplyJournalLine("[1,2,3]", flushBatch: true);
                engine.ApplyStatusJson(nonObjArr.RootElement);
                Assert(!engine.ApplyCargoJson(nonObjArr.RootElement), "ApplyCargoJson must ignore non-object root.");
                engine.ApplyMarketJson(nonObjArr.RootElement);
                engine.ApplyOutfittingJson(nonObjArr.RootElement);
                engine.ApplyShipyardJson(nonObjArr.RootElement);
                Assert(!engine.ApplyModulesInfoJson(nonObjArr.RootElement), "ApplyModulesInfoJson must ignore non-object root.");
                engine.ApplyBackpackJson(nonObjArr.RootElement);
                engine.ApplyShipLockerJson(nonObjArr.RootElement);
                engine.ApplyCarrierMaterialsJson(nonObjArr.RootElement);
            }

            var nanPipsState = new ShipState
            {
                CurrentSystem = "Sol",
                HasStatusTelemetry = true,
                PipsSys = double.NaN,
                PipsEng = double.PositiveInfinity,
                PipsWep = 2.0,
                Gravity = double.NaN,
                Oxygen = double.NaN
            };
            var pipsHdr = HeaderTelemetry.Present(nanPipsState, new AppConfig { HeaderModules = ["pips"] }, "en-GB", onlyEnabled: true);
            Assert(pipsHdr.Count == 1 &&
                   !pipsHdr[0].Value.Contains("NaN", StringComparison.OrdinalIgnoreCase) &&
                   !(pipsHdr[0].ModeTag ?? "").Contains("NaN", StringComparison.OrdinalIgnoreCase) &&
                   nanPipsState.GravityDisplay == "---" &&
                   nanPipsState.OxygenDisplay == "---",
                $"HeaderTelemetry/ShipState must sanitize non-finite pips/gravity/oxygen (got '{pipsHdr.FirstOrDefault()?.Value}').");

            var loreRow = new LoreLandmarkRow("gen-lycaon", "Generation Ship", "Lycaon", "Alaunus", "Orbit", 12.3, false, true, "Test");
            Assert(loreRow.DistanceDisplay == "12.3 LY",
                $"LoreLandmarkRow.DistanceDisplay must use 'LY' consistently (got '{loreRow.DistanceDisplay}').");

            var nullTarget = new TargetShipState { LegalStatus = null! };
            var nullBgs = new EliteBgsFactionWatchItem { State = null!, ActiveStates = null!, PendingStates = null! };
            Assert(!nullTarget.IsWanted && !nullBgs.HasConflict,
                "TargetShipState.IsWanted and EliteBgsFactionWatchItem.HasConflict must be null-safe.");

            var nanStations = UnifiedDataMerger.BuildUnifiedStations(
                new ShipState { CurrentSystem = "Sol" },
                new SpanshSystemSnapshot
                {
                    Name = "Sol",
                    Stations =
                    [
                        null!,
                        new SpanshStationSummary("FarNaN", "Coriolis", "Sol 1", double.NaN, "Fed"),
                        new SpanshStationSummary("Near", "Orbis", "Sol 2", 42.0, "Fed")
                    ]
                });
            Assert(nanStations.Count == 2 && nanStations[0].Name == "Near" && nanStations[1].ArrivalDistance == "—",
                "BuildUnifiedStations must skip null items and sort NaN distances last.");

            Assert(RareGoodsCatalog.TryGetDisplayName("lavianbrandy", null, out string rareKey, out string rareName) &&
                   rareKey == "lavianbrandy" && rareName == "Lavian Brandy",
                "RareGoodsCatalog FrozenDictionary lookup must resolve canonical rare goods.");

            // Block 2 pass-3 regressions
            {
                using var b2Scope = new TempTestDir("b2-engine-regs");
                var b2Cfg = CreateIsolatedConfig(b2Scope.Path);
                var b2Engine = new TelemetryStateEngine(b2Cfg);
                var storedShipsTs = new DateTimeOffset(2026, 12, 20, 18, 0, 0, TimeSpan.Zero);
                b2Engine.ApplyJournalLine("""{"timestamp":"2026-12-20T18:00:00Z","event":"Location","StarSystem":"Shinrarta Dezhra","StationName":"Jameson Memorial","SystemAddress":3932277478106}""");
                b2Engine.ApplyJournalLine("""{"timestamp":"2026-12-20T18:00:05Z","event":"Loadout","Ship":"anaconda","ShipID":10,"HullHealth":0.42,"Modules":[{"Slot":"FrameShiftDrive","Item":"int_hyperdrive_size6_class5","On":true,"Priority":0,"Health":0.55}]}""");
                b2Engine.ApplyJournalLine("""{"timestamp":"2026-12-20T18:00:10Z","event":"StoredShips","StationName":"Jameson Memorial","StarSystem":"Shinrarta Dezhra","ShipsHere":[{"ShipID":1,"ShipType":"cobramkiii","Name":"Runner","Value":500000}],"ShipsRemote":[{"ShipID":2,"ShipType":"asp","Name":"Explorer","StarSystem":"Sol","Value":9000000},{"ShipID":3,"ShipType":"krait_mkii","Name":"TransitShip","InTransit":true,"Value":40000000}]}""");
                var b2Snap = b2Engine.CreateSnapshot();
                Assert(b2Snap.StoredShips.Count == 3 &&
                       b2Snap.LastStoredShipsJournalUtc.HasValue &&
                       b2Snap.LastStoredShipsJournalUtc.Value >= storedShipsTs &&
                       b2Snap.StoredShips.Any(static s => s.ShipName == "Runner" && s.StarSystem == "Shinrarta Dezhra" && s.StationName == "Jameson Memorial") &&
                       b2Snap.StoredShips.Any(static s => s.ShipName == "TransitShip" && s.StarSystem == "In Transit"),
                    "StoredShips Journal event must populate ShipsHere/ShipsRemote and LastStoredShipsJournalUtc.");

                b2Engine.ApplyJournalLine("""{"timestamp":"2026-12-20T18:00:12Z","event":"CockpitBreached"}""");
                b2Engine.ApplyJournalLine("""{"timestamp":"2026-12-20T18:00:15Z","event":"Repair","Item":"All","Cost":1200}""");
                var repairedSnap = b2Engine.CreateSnapshot();
                Assert(repairedSnap.HullHealth == 100 &&
                       repairedSnap.FsdHealthPercent == 100 &&
                       !repairedSnap.CockpitBreached &&
                       repairedSnap.ShipModules.All(static m => m.HealthPercent == 100),
                    "Repair event with Item='All' must restore hull, FSD, canopy, and installed module health to 100%.");

                // ShipyardSwap must clear stale LastLoadoutJson, ShipRebuyCost, CargoCapacity, and FuelMax
                b2Engine.ApplyJournalLine("""{"timestamp":"2026-12-20T18:00:17Z","event":"Loadout","Ship":"anaconda","ShipID":99,"Rebuy":5000000,"CargoCapacity":128,"FuelCapacity":{"Main":32.0},"Modules":[]}""");
                b2Engine.ApplyJournalLine("""{"timestamp":"2026-12-20T18:00:18Z","event":"ShipyardSwap","ShipType":"cobramkiii","ShipID":1}""");
                var swapClearSnap = b2Engine.CreateSnapshot();
                Assert(string.IsNullOrEmpty(swapClearSnap.LastLoadoutJson) &&
                       swapClearSnap.ShipRebuyCost == 0 &&
                       swapClearSnap.CargoCapacity == 0 &&
                       swapClearSnap.FuelMax == 0 &&
                       !swapClearSnap.HasFuelCapacity,
                    "ShipyardSwap must clear stale LastLoadoutJson, ShipRebuyCost, CargoCapacity, and FuelMax.");

                // AddLocalizedJournalEntry must format Summary in the configured InterfaceLanguage (not hardcoded es-ES)
                b2Cfg.Current.InterfaceLanguage = "en-GB";
                b2Engine.ApplyJournalLine("""{"timestamp":"2026-12-20T18:00:19Z","event":"ShieldState","ShieldsUp":false}""", flushBatch: true);
                var latestLogEntry = b2Engine.CreateSnapshot().RecentEvents[0];
                Assert(latestLogEntry.EventType == "ShieldState" &&
                       !latestLogEntry.Summary.Contains("Escudos", StringComparison.OrdinalIgnoreCase),
                    $"RecentEvents[0].Summary must honor configured InterfaceLanguage (en-GB), got '{latestLogEntry.Summary}'.");

                // Historical CarrierStats must record LastCarrierJournalUtc monotonically; replay must not
                var histEngine = new TelemetryStateEngine(b2Cfg);
                histEngine.ApplyJournalLine("""{"timestamp":"2026-12-20T19:00:00Z","event":"CarrierStats","CarrierID":12345,"Callsign":"TST-01","Name":"TEST","Finance":{"CarrierBalance":100000000,"ReserveBalance":25000000,"AvailableBalance":75000000,"ReservePercent":25.0}}""", isHistorical: true);
                Assert(histEngine.CreateSnapshot().LastCarrierJournalUtc == new DateTimeOffset(2026, 12, 20, 19, 0, 0, TimeSpan.Zero),
                    "Historical CarrierStats must initialize LastCarrierJournalUtc from event timestamp.");
                histEngine.ApplyJournalLine("""{"timestamp":"2026-12-20T19:05:00Z","event":"CarrierBankTransfer","CarrierID":12345,"CarrierBalance":120000000}""", isHistorical: false, isReplay: false);
                var carrierAfterTransfer = histEngine.CreateSnapshot().Carrier;
                Assert(carrierAfterTransfer is not null &&
                       carrierAfterTransfer.Balance == 120_000_000 &&
                       carrierAfterTransfer.Available == 95_000_000 &&
                       carrierAfterTransfer.ReservePercent == Math.Round(100.0 * 25_000_000 / 120_000_000, 1),
                    "CarrierBankTransfer must recalculate Available and ReservePercent when omitted.");
                histEngine.ApplyJournalLine("""{"timestamp":"2026-12-20T20:00:00Z","event":"CarrierFinance","CarrierID":12345,"CarrierBalance":999}""", isHistorical: false, isReplay: true);
                Assert(histEngine.CreateSnapshot().LastCarrierJournalUtc == new DateTimeOffset(2026, 12, 20, 19, 5, 0, TimeSpan.Zero),
                    "Replay CarrierFinance must not advance LastCarrierJournalUtc.");

                // SquadronCarrier must not be recorded as a permanent body station
                b2Engine.ApplyJournalLine("""{"timestamp":"2026-12-20T18:01:00Z","event":"Scan","StarSystem":"Shinrarta Dezhra","SystemAddress":3932277478106,"BodyID":1,"BodyName":"Shinrarta Dezhra A 1","PlanetClass":"High metal content body"}""");
                b2Engine.ApplyJournalLine("""{"timestamp":"2026-12-20T18:01:05Z","event":"Docked","StarSystem":"Shinrarta Dezhra","SystemAddress":3932277478106,"Body":"Shinrarta Dezhra A 1","BodyID":1,"StationName":"SQC-99","StationType":"SquadronCarrier"}""");
                b2Engine.FlushPendingJournalBatch();
                Assert(b2Engine.CreateSnapshot().ExplorationBodies.All(static b => !b.Stations.Contains("SQC-99")),
                    "SquadronCarrier must be excluded from permanent celestial body stations.");

                // Central IsReplayMode guards on EliteFileWatcherService enrichment entry points
                using var rDir = new TempTestDir("b2-replay-guards");
                var rCfg = CreateIsolatedConfig(rDir.Path);
                rCfg.Current.JournalFolderPath = rDir.Path;
                var rHub = new GameEventHub();
                using var rInput = new InputSimulatorService(new BindingsService(rCfg), rCfg);
                using (var rWatcher = new EliteFileWatcherService(rCfg, rInput, rHub, autoStart: false))
                {
                    rWatcher.ApplyCapiEnrichment(s => { s.CurrentSystem = "BaseSys"; s.SystemAddress = "100"; });
                    rWatcher.SetReplayMode(true);
                    rWatcher.ApplyCapiEnrichment(s => s.CurrentSystem = "MutatedSys");
                    rWatcher.ApplyExternalColonisationSnapshot(new ColonisationSnapshot { ProjectName = "BlockedProj" });
                    rWatcher.MergeCommunityGoals([new CommunityGoalItem { Id = 77, Title = "BlockedCG" }], isAuthoritative: true);
                    rWatcher.SyncEdsmSystemBodies("BaseSys", "100", [new SpanshBodySummary("BaseSys 1", "Planet", 10, true, BodyId: 1)]);
                    rWatcher.SyncSpanshSystemBodies(new SpanshSystemSnapshot { Name = "BaseSys", Id64 = 100, Bodies = [new SpanshBodySummary("BaseSys 2", "Planet", 20, true, BodyId: 2)] });
                    rWatcher.SetReplayMode(false);
                    var rSnap = rWatcher.State;
                    Assert(rSnap.CurrentSystem == "BaseSys" &&
                           rSnap.Colonisation.ProjectName != "BlockedProj" &&
                           rSnap.CommunityGoals.All(static g => g.Id != 77) &&
                           rSnap.ExplorationBodies.Count == 0,
                        "EliteFileWatcherService external enrichment entry points must ignore mutations while IsReplayMode is active.");
                }

                // Idle multi-CMDR carrier restore must respect ActiveCommanderFid and not loop or import another CMDR's carrier
                using var mcDir = new TempTestDir("b2-multicmdr-carrier");
                File.WriteAllText(Path.Combine(mcDir.Path, "Journal.2026-12-20T100000.01.log"),
                    """
                    {"timestamp":"2026-12-20T10:00:00Z","event":"Fileheader","part":1,"language":"English/UK","Odyssey":true,"gameversion":"4.1.0","build":"r1"}
                    {"timestamp":"2026-12-20T10:00:01Z","event":"Commander","FID":"F1111111","Name":"Alpha"}
                    {"timestamp":"2026-12-20T10:00:02Z","event":"CarrierStats","CarrierID":999,"Callsign":"ALP-01","Name":"ALPHA CARRIER"}
                    """);
                var mcCfg = CreateIsolatedConfig(mcDir.Path);
                mcCfg.Current.JournalFolderPath = mcDir.Path;
                mcCfg.Current.ActiveCommanderFid = "F2222222";
                CarrierJournal.Reset();
                using var mcInput = new InputSimulatorService(new BindingsService(mcCfg), mcCfg);
                using (var mcWatcher = new EliteFileWatcherService(mcCfg, mcInput, new GameEventHub(), autoStart: false))
                {
                    mcWatcher.RefreshState(forcePublish: true);
                    Assert(mcWatcher.State.Carrier is null,
                        "Idle carrier history restore must not import another commander's carrier when ActiveCommanderFid is set.");
                }

                // Global Streamer Privacy guard in EDSM shipyard fallback
                string watcherSnapSrc = File.ReadAllText(Path.Combine(FindRepoRoot(), "HUDnopy.Core", "Services", "Telemetry", "EliteFileWatcherService.Snapshots.cs"));
                Assert(watcherSnapSrc.Contains("IsEdsmShipyardLookupPausedByPrivacy()", StringComparison.Ordinal) &&
                       watcherSnapSrc.Contains("StreamerPrivacyService.NormalizeScope", StringComparison.Ordinal),
                    "TryEnsureEdsmShipyardFallback must gate EDSM HTTP requests behind global Streamer Privacy.");

                // Non-finite Display formatters across Block 2 models
                var nanBody = new ExplorationBodyItem
                {
                    AgeMillionsOfYears = double.NaN,
                    RotationPeriodSeconds = double.PositiveInfinity,
                    OrbitalPeriodSeconds = double.NaN,
                    DistanceFromArrivalLs = double.NegativeInfinity,
                    SemiMajorAxisMeters = double.NaN,
                    Materials = [new ExplorationMaterialItem { Name = "Iron", Percent = double.NaN }],
                    AtmosphereComposition = [new ExplorationMaterialItem { Name = "Nitrogen", Percent = double.PositiveInfinity }]
                };
                Assert(nanBody.OrbitalDetailsDisplay == "—" &&
                       nanBody.MaterialsDisplay == "Iron" &&
                       nanBody.AtmosphereCompositionDisplay == "Nitrogen",
                    "ExplorationBodyItem display formatters must ignore non-finite values.");

                var nanCol = new ColonisationSnapshot { ConstructionProgress = double.NaN };
                var nanMod = new ShipModuleItem { HealthPercent = double.NaN, PowerDrawMw = double.PositiveInfinity };
                var nanFac = new SystemFactionItem { InfluencePercent = double.NaN, MyReputation = double.NegativeInfinity };
                var nanAst = new ProspectedAsteroidState { Materials = [new ProspectedMaterialItem { Name = "Platinum", Proportion = double.NaN }] };
                var nanWing = new WingMemberTelemetry("CMDR", "Ship", "Sol", "", double.NaN, double.PositiveInfinity, 50, false, false, false, "",
                    new WingExobioSighting("Stratum", "Sol 1", double.NaN, 1.0, DateTimeOffset.UtcNow), DateTimeOffset.UtcNow, true);
                var nanMission = new MissionBoardEntry("F", "", "T", "CR", "", 100, double.NaN, false, false, false, false, "");
                Assert(nanCol.ProgressDisplay == "---" &&
                       nanMod.HealthDisplay == "—" && nanMod.PowerDisplay == "—" &&
                       nanFac.InfluenceDisplay == "—" && nanFac.ReputationDisplay == "—" &&
                       nanAst.SummaryDisplay == "Platinum" &&
                       nanWing.VitalsDisplay == "S:—% H:—% F:50%" &&
                       nanWing.LastExobio!.CoordinatesDisplay == "—" &&
                       nanMission.DistanceDisplay == "—",
                    "Block 2 model Display formatters must sanitize NaN/Infinity values.");

                var b2NanSplit = new BuckyballJumpSplit(1, DateTimeOffset.UtcNow, "Sol", "G", double.NaN, 12.0);
                var b2NanPb = new DockingPersonalBest("Cobra", "Coriolis", "Station", "Sol", double.PositiveInfinity, DateTimeOffset.UtcNow);
                var b2NanTax = new BulkSalesTaxItem("gold", "Gold", 10, 20, double.NaN, 50000, 45000, "warn", 40);
                var b2NanFlip = new StationQuickFlipItem("gold", "Gold", 40000, 50000, 100, 10000, double.NegativeInfinity, 100000, 10, 40);
                var b2NanUnlock = new UnlockRoadmapRow("id", "eng", "Name", "Bubble", "0%", double.NaN, false, false, "", "", "");
                var b2NanCodex = new CodexRegionProgressRow("Inner Orion Spur", 3, 10, double.NaN, "", true);
                var b2NanTimeline = new CombatTimelineEntry(DateTimeOffset.UtcNow, "Hull", "Hit", null, double.PositiveInfinity);
                var b2NanReport = new CombatPostMortemReport(DateTimeOffset.UtcNow, "Died", "Sol", "Ship", "Cobra", "NPC", double.NaN, [], 0, 0, 0, 0, 0, []);
                Assert(b2NanSplit.SplitDisplay == "—" &&
                       b2NanPb.BestTimeDisplay == "—" &&
                       b2NanTax.DemandPercentDisplay == "—" &&
                       b2NanFlip.DiscountDisplay == "—" &&
                       b2NanUnlock.CompletionDisplay == "—" &&
                       b2NanCodex.ProgressDisplay == "3 (—)" &&
                       b2NanTimeline.ValueDisplay == "—" &&
                       b2NanReport.ShieldSurvivalDisplay == "—",
                    "string.Create Display formatters in Block 2 models must sanitize NaN/Infinity values.");
            }
        }
    }

    private sealed class FixedUtcTimeProvider(DateTimeOffset fixedUtc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => fixedUtc;
    }
}
