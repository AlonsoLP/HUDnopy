// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Tests/Suites/ImmersionAndUtilitiesTests.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Regression suites for Multi-CMDR FID, field notes, GalNet voice, soundboard, checklists, .binds vault, haptics, and vision.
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
    private static async Task TestV080ImmersionLogbookProfilesMacrosAndScreenshotsAsync()
    {
        using var tempScope = new TempTestDir("v080_b2");
        string tempDir = tempScope.Path;
        using var httpScope = new MockHttpScope(_ => new HttpResponseMessage(HttpStatusCode.NotFound), instantRetries: false);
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

            // Verify ScreenshotManager does NOT inject bogus (0,0) when HasLatLong is false
            watcher.ApplyCapiEnrichment(s => { s.RawFlags = 0; s.Latitude = 0; s.Longitude = 0; s.CurrentSystem = "Colonia"; });
            await File.WriteAllBytesAsync(bmpPath, new byte[2048]);
            using (var noCoordShotDoc = JsonDocument.Parse("""{"Filename":"Screenshot_0001.bmp","System":"Colonia"}"""))
            {
                var noCoordRes = await shots.ProcessScreenshotEventAsync(noCoordShotDoc.RootElement, new DateTimeOffset(2026, 12, 6, 12, 16, 0, TimeSpan.Zero));
                Assert(noCoordRes.Processed && noCoordRes.Item is not null && !noCoordRes.Item.Latitude.HasValue && !noCoordRes.Item.Longitude.HasValue,
                    "ScreenshotManager must omit coordinates when HasLatLong is false rather than stamping (0,0).");
            }

            using (var travDoc = JsonDocument.Parse("""{"Filename":"..\\secret.bmp"}"""))
            {
                var travRes = await shots.ProcessScreenshotEventAsync(travDoc.RootElement, DateTimeOffset.UtcNow);
                Assert(!travRes.Processed &&
                       !travRes.Message.Contains("not ready or missing", StringComparison.OrdinalIgnoreCase) &&
                       File.Exists(Path.Combine(tempDir, "secret.bmp")),
                    $"ScreenshotManager must reject path traversal filenames immediately (got '{travRes.Message}').");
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

            // Multi-CMDR FID filtering before maxFiles cap in CommanderLogbookService ("session" takes 1 file)
            string olderCmdrALog = Path.Combine(journalDir, "Journal.2026-12-01T000000.01.log");
            string newerCmdrBLog = Path.Combine(journalDir, "Journal.2026-12-07T000000.01.log");
            await File.WriteAllTextAsync(olderCmdrALog,
                """{"timestamp":"2026-12-01T00:00:00Z","event":"LoadGame","Commander":"CmdrOne","FID":"F9990001"}""" + "\n" +
                """{"timestamp":"2026-12-01T00:01:00Z","event":"FSDJump","StarSystem":"LogbookAlphaSys","JumpDist":15.0}""" + "\n" +
                """{"timestamp":"2026-12-01T00:02:00Z","event":"Scan","BodyName":"LogbookAlphaSys 1","PlanetClass":"Earthlike body","WasDiscovered":false}""" + "\n");
            await File.WriteAllTextAsync(newerCmdrBLog,
                """{"timestamp":"2026-12-07T00:00:00Z","event":"LoadGame","Commander":"CmdrTwo","FID":"F9990002"}""" + "\n" +
                """{"timestamp":"2026-12-07T00:01:00Z","event":"FSDJump","StarSystem":"LogbookBetaSys","JumpDist":20.0}""" + "\n" +
                """{"timestamp":"2026-12-07T00:02:00Z","event":"Scan","BodyName":"LogbookBetaSys 1","PlanetClass":"Earthlike body","WasDiscovered":false}""" + "\n");
            File.SetLastWriteTimeUtc(olderCmdrALog, DateTime.UtcNow.AddMinutes(-5));
            File.SetLastWriteTimeUtc(newerCmdrBLog, DateTime.UtcNow);
            watcher.ApplyCapiEnrichment(s => s.CommanderFid = "F9990001");
            var (fidLbOk, fidLbEntry, _) = await logbook.GenerateEntryAsync("session", useAiNarrative: false);
            Assert(fidLbOk && fidLbEntry is not null &&
                   fidLbEntry.Markdown.Contains("LogbookAlphaSys 1", StringComparison.Ordinal) &&
                   !fidLbEntry.Markdown.Contains("LogbookBetaSys", StringComparison.Ordinal),
                "CommanderLogbookService must filter files by active FID before applying session maxFiles cap.");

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

            Assert(ShipCovasProfileResolver.DetectRole(new ShipState { ShipType = "Fer-de-Lance" }) == "combat" &&
                   ShipCovasProfileResolver.DetectRole(new ShipState { ShipType = "Type-9 Heavy" }) == "trade" &&
                   ShipCovasProfileResolver.DetectRole(new ShipState
                   {
                       ShipType = "Krait Phantom",
                       ShipModules = new List<ShipModuleItem> { new() { Item = "int_fuelscoop_size5_class5" } }
                   }) == "exploration" &&
                   ShipCovasProfileResolver.DetectRole(new ShipState { ShipType = "Python Mk II" }) == "combat",
                "ShipCovasProfileResolver.DetectRole must normalize hyphens and spaces across ship names.");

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
            cfg.Current.AiSpeakReplies = false; // Keep TTS muted in unit tests to avoid Windows SAPI blocking
            cfg.Current.AiApproachBriefing = true;
            cfg.Current.AiTacticalRadioChatter = true;
            cfg.Current.AiChatterUseCommsDsp = true;
            using var spansh = new SpanshSystemDataService(cfg, watcher);
            using var comm = new CommunitySyncService(cfg, watcher, hub);
            using var galnet = new GalnetService();
            using var galStatus = new GalaxyStatusService(autoStart: false);
            using var ai = new AiCopilotService(cfg, watcher, bindings, inputSim, spansh, comm, galnet, galStatus, speech, hub, alertService: alerts);

            var messages = new List<(string Role, string Body)>();
            ai.CopilotMessageAdded += (r, b) => messages.Add((r, b));

            using (var appDoc = JsonDocument.Parse("""{"event":"ApproachSettlement","Name_Localised":"Farseer Inc"}"""))
            {
                var ev1 = new GameJournalEvent("ApproachSettlement", DateTimeOffset.UtcNow, appDoc.RootElement.Clone(), IsHistorical: false);
                hub.Publish(ev1);
                hub.Publish(ev1); // Duplicate within 3 min window must deduplicate
            }
            using (var rxDoc = JsonDocument.Parse("""{"event":"ReceiveText","Channel":"npc","From_Localised":"System Authority Vessel","Message":"$Police_Scan;","Message_Localised":"Scan detected, hold position."}"""))
            {
                hub.Publish(new GameJournalEvent("ReceiveText", DateTimeOffset.UtcNow, rxDoc.RootElement.Clone(), IsHistorical: false));
            }

            Assert(messages.Count == 2 &&
                   messages[0].Body.Contains("Farseer Inc", StringComparison.Ordinal) &&
                   messages[1].Body.Contains("System Authority Vessel", StringComparison.Ordinal) &&
                   ai.ZeroTokenResponses == 2,
                $"Expected 1 deduplicated approach briefing + 1 authority radio message (got {messages.Count}, zeroToken={ai.ZeroTokenResponses}).");
        }
    }

    private static async Task TestV080MobilePushHudXmlObsOverlayAndVrOverlayAsync()
    {
        using var tempScope = new TempTestDir("v080_b5");
        string tempDir = tempScope.Path;

        int ntfyCalls = 0;
        int tgCalls = 0;
        string lastNtfyAuth = "";

        using var httpScope = new MockHttpScope((req, _) =>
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
        }, instantRetries: false);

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
            using var galaxy = new GalaxyStatusService(autoStart: false);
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

            var (throttledOk, throttledMsg) = await push.TestPushAsync();
            Assert(!throttledOk && throttledMsg.Contains("wait", StringComparison.OrdinalIgnoreCase) &&
                   Volatile.Read(ref ntfyCalls) == 1 && Volatile.Read(ref tgCalls) == 1,
                $"Second immediate TestPushAsync must enforce cooldown with 0 extra HTTP calls (ok={throttledOk}, msg='{throttledMsg}').");

            async Task WaitForNtfyCountAsync(int expectedCount)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (Volatile.Read(ref ntfyCalls) < expectedCount && sw.ElapsedMilliseconds < 2000)
                    await Task.Delay(10);
            }

            // Trigger low tritium -> fires once (ntfyCalls -> 2)
            watcher.ApplyCapiEnrichment(s => s.Carrier = new CarrierState { Name = "HMS Test", Callsign = "TST-01", System = "Sol", Fuel = 150 });
            await WaitForNtfyCountAsync(2);
            // Still low -> must NOT re-fire
            watcher.ApplyCapiEnrichment(s => s.Carrier = new CarrierState { Name = "HMS Test", Callsign = "TST-01", System = "Sol", Fuel = 140 });
            await Task.Delay(25);
            Assert(Volatile.Read(ref ntfyCalls) == 2, $"Low-tritium hysteresis must prevent repeat alert while fuel stays low (calls={ntfyCalls}).");
            // Refuel past threshold + 50t hysteresis band (250) -> rearms
            watcher.ApplyCapiEnrichment(s => s.Carrier = new CarrierState { Name = "HMS Test", Callsign = "TST-01", System = "Sol", Fuel = 260 });
            await Task.Delay(15);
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
            using (var sharedLease = await SharedRestWebHost.LeaseAsync())
            {
                using var resDisabledPage = await sharedLease.Http.GetAsync($"{sharedLease.BaseUrl}/obs-overlay");
                using var resDisabledJs = await sharedLease.Http.GetAsync($"{sharedLease.BaseUrl}/obs-overlay.js");
                using var resDisabledApi = await sharedLease.Http.GetAsync($"{sharedLease.BaseUrl}/api/obs-state");
                Assert(resDisabledPage.StatusCode == HttpStatusCode.NotFound &&
                       resDisabledJs.StatusCode == HttpStatusCode.NotFound &&
                       resDisabledApi.StatusCode == HttpStatusCode.NotFound,
                    "Disabled OBS overlay endpoints must return 404 NotFound.");
            }

            cfg.Current.EnableObsOverlay = true;
            await using var obsScope = await TestWebServerScope.StartAsync(cfg, accessMode: "code");
            obsScope.Stack.Watcher.ApplyCapiEnrichment(s =>
            {
                s.ShipName = "Starfall";
                s.CurrentSystem = "Colonia";
            });
            string baseUrl = obsScope.BaseUrl;
            var http = obsScope.Http;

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
    }

    private static async Task TestV080ProfileBundleFlightRecorderAndDeclarativePluginsAsync()
    {
        using var tempScope = new TempTestDir("v080_cat6");
        string tempDir = tempScope.Path;

        int externalUploadCalls = 0;
        var webhookHitTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var httpScope = new MockHttpScope((request, ct) =>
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
            Directory.CreateDirectory(Path.Combine(srcAppDir, "Logbook"));
            await File.WriteAllTextAsync(Path.Combine(srcAppDir, "Logbook", "logbook-entries.json"), """[{"Id":"1","Title":"Beagle"}]""");
            string bundleZip = Path.Combine(tempDir, "profile.zip");

            var expRes = ProfileBundleService.ExportBundleZip(bundleZip, srcCfg, srcAppDir);
            Assert(expRes.Success && File.Exists(bundleZip), $"Bundle export failed: {expRes.Message}");

            using (var zipCheck = ZipFile.OpenRead(bundleZip))
            {
                var cfgEntry = zipCheck.GetEntry("config.portable.json");
                Assert(cfgEntry is not null, "Bundle must contain config.portable.json.");
                Assert(zipCheck.GetEntry("Logbook/logbook-entries.json") is not null,
                    "Bundle must include Logbook/logbook-entries.json when present.");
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
                   File.Exists(Path.Combine(dstAppDir, "commander-logbook.json")) &&
                   File.Exists(Path.Combine(dstAppDir, "Logbook", "logbook-entries.json")),
                $"Imported bundle must apply portable settings + companions + logbook and preserve destination secrets: {impRes.Message}");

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
                   !DeclarativePluginService.IsSafeExternalWebhookUrl("https://[::ffff:127.0.0.1]/hook") &&
                   !DeclarativePluginService.IsSafeExternalWebhookUrl("https://100.64.1.1/hook") &&
                   !DeclarativePluginService.IsSafeExternalWebhookUrl("https://user:pass@hooks.example.org/hook") &&
                   !DeclarativePluginService.IsSafeExternalWebhookUrl("https://localhost/hook") &&
                   !DeclarativePluginService.IsSafeExternalWebhookUrl("https://localhost./hook") &&
                   !DeclarativePluginService.IsSafeExternalWebhookUrl("https://sub.localhost/hook") &&
                   !DeclarativePluginService.IsSafeExternalWebhookUrl("https://api.internal/hook") &&
                   !DeclarativePluginService.IsSafeExternalWebhookUrl("https://[64:ff9b::1]/hook") &&
                   !DeclarativePluginService.IsSafeExternalWebhookUrl("https://192.168.1.5/hook"),
                "SSRF webhook validator must enforce HTTPS, reject userinfo, and reject loopback/CGNAT/NAT64/internal/IPv4-mapped/private hosts.");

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

            int pluginCallsBeforeReplay = externalUploadCalls;
            int pluginAlertsBeforeReplay = alerts.Alerts.Count(static a => a.AlertId == "plugin-alert");
            using (var sdReplayDoc = JsonDocument.Parse("""{"timestamp":"2026-12-06T12:20:05Z","event":"Shutdown"}"""))
            {
                hub.Publish(new GameJournalEvent("Shutdown", DateTimeOffset.UtcNow, sdReplayDoc.RootElement.Clone(), IsHistorical: false, IsReplay: true));
            }
            Assert(Volatile.Read(ref externalUploadCalls) == pluginCallsBeforeReplay &&
                   alerts.Alerts.Count(static a => a.AlertId == "plugin-alert") == pluginAlertsBeforeReplay,
                "DeclarativePluginService must ignore IsReplay events (no alerts or webhooks).");

            // Non-object JSON data + null rule/widget entries + null AlertMessage webhook + throwing subscriber must not crash rule evaluation
            await File.WriteAllTextAsync(Path.Combine(pluginsDir, "field-check.plugin.json"), """
            {
              "id": "field-check",
              "name": "Field Check",
              "eventRules": [
                null,
                { "eventType": "Shutdown", "fieldName": "Reason", "fieldEquals": "Normal", "alertTitle": "FieldHit", "alertMessage": "Hit {CurrentSystem}" },
                { "eventType": "Shutdown", "alertMessage": null, "webhookUrl": "https://hooks.example.org/null-msg" }
              ],
              "voiceCommands": [ null ],
              "widgets": [ null, { "title": "SafeWidget", "template": "OK {CurrentSystem}" } ]
            }
            """);
            plugins.ReloadPlugins();
            plugins.SetPluginEnabled("field-check", true);
            using (var arrDoc = JsonDocument.Parse("[1, 2, 3]"))
            {
                hub.Publish(new GameJournalEvent("Shutdown", DateTimeOffset.UtcNow, arrDoc.RootElement.Clone(), IsHistorical: false));
            }

            int isolatedSubscriberHits = 0;
            Action<string, string> throwingHandler = (_, _) => throw new InvalidOperationException("Simulated plugin alert UI error");
            Action<string, string> healthyHandler = (_, _) => isolatedSubscriberHits++;
            plugins.PluginAlertRaised += throwingHandler;
            plugins.PluginAlertRaised += healthyHandler;
            using (var hitDoc = JsonDocument.Parse("""{"Reason":"Normal"}"""))
            {
                hub.Publish(new GameJournalEvent("Shutdown", DateTimeOffset.UtcNow, hitDoc.RootElement.Clone(), IsHistorical: false));
            }
            plugins.PluginAlertRaised -= throwingHandler;
            plugins.PluginAlertRaised -= healthyHandler;
            Assert(isolatedSubscriberHits >= 1, "DeclarativePluginService must isolate subscriber exceptions during PluginAlertRaised.");

            // 3. FlightRecorderService: record Journal frames -> compressed .hudrec.gz -> replay at 5x with 0 EDDN calls!
            using var recorder = new FlightRecorderService(watcher, hub, recDir);
            string recFile = Path.Combine(recDir, "test-flight.hudrec.gz");
            var recStart = recorder.StartRecording(recFile);
            Assert(recStart.Success, $"StartRecording failed: {recStart.Message}");

            // Write an FSDJump recorded frame with EDDN paused so the pre-replay live frame cannot race with the replay assertion below
            dstCfg.Current.EnableEddnUpload = false;
            using (var jumpDoc = JsonDocument.Parse("""{"timestamp":"2026-12-06T12:25:00Z","event":"FSDJump","StarSystem":"Beagle Point","StarPos":[-1111, -134, 65269],"StarClass":"K"}"""))
            {
                hub.Publish(new GameJournalEvent("FSDJump", DateTimeOffset.UtcNow, jumpDoc.RootElement.Clone(), IsHistorical: false));
            }
            var recStop = recorder.StopRecording();
            Assert(recStop.Success && recStop.FramesRecorded == 1 && File.Exists(recFile),
                $"Expected 1 recorded frame, got success={recStop.Success}, frames={recStop.FramesRecorded}.");

            Interlocked.Exchange(ref externalUploadCalls, 0);
            dstCfg.Current.EnableEddnUpload = true;
            watcher.ApplyCapiEnrichment(s => s.CurrentSystem = "Sol");
            dstCfg.Current.AlertPreferences["jump-arrival"].VisualEnabled = true;

            var repStart = await recorder.StartReplayAsync(recFile, speedMultiplier: 5.0);
            Assert(repStart.Success, $"StartReplayAsync failed: {repStart.Message}");

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && (watcher.State.CurrentSystem != "Beagle Point" || recorder.GetStatus().IsReplaying))
                await Task.Delay(10);

            Assert(watcher.State.CurrentSystem == "Beagle Point" &&
                   !watcher.IsReplayMode &&
                   Volatile.Read(ref externalUploadCalls) == 0,
                $"Offline replay must update ShipState to Beagle Point, exit IsReplayMode, and make 0 external uploads (calls={externalUploadCalls}).");

            // 3b. Block 1 FlightRecorder hardening: idle PauseReplay guard, IsReplay tag, and BoundedReadStream zip-bomb guard
            recorder.PauseReplay();
            Assert(!recorder.GetStatus().IsPaused, "PauseReplay when idle must be ignored.");

            GameJournalEvent? capturedReplayEvent = null;
            void OnReplayCaptured(GameJournalEvent ev) => capturedReplayEvent = ev;
            hub.JournalEventReceived += OnReplayCaptured;
            try
            {
                watcher.SetReplayMode(true);
                watcher.InjectReplayFrame("Journal", """{"timestamp":"2026-12-07T10:10:00Z","event":"FSDJump","StarSystem":"Colonia","StarPos":[-9530,-910,19808],"StarClass":"G"}""");
                Assert(capturedReplayEvent is { IsReplay: true, IsHistorical: false } &&
                       Volatile.Read(ref externalUploadCalls) == 0,
                    "InjectReplayFrame in replay mode must emit GameJournalEvent with IsReplay=true and 0 external uploads.");
            }
            finally
            {
                watcher.SetReplayMode(false);
                hub.JournalEventReceived -= OnReplayCaptured;
            }

            recorder.MaxReplayDecompressedBytesOverride = 64 * 1024;
            string bombRec = Path.Combine(recDir, "single-line-bomb.hudrec.gz");
            using (var fsBomb = new FileStream(bombRec, FileMode.Create, FileAccess.Write))
            using (var gzBomb = new System.IO.Compression.GZipStream(fsBomb, System.IO.Compression.CompressionLevel.Fastest))
            {
                byte[] chunk = new byte[1024];
                Array.Fill(chunk, (byte)' ');
                for (int c = 0; c < 80; c++)
                    gzBomb.Write(chunk, 0, chunk.Length);
            }
            var bombRes = await recorder.StartReplayAsync(bombRec);
            Assert(!bombRes.Success, "StartReplayAsync must reject oversized single-line decompressed streams without allocating full line.");

            // 3c. Block 2 FlightRecorder & InjectReplayFrame: batched Journal flush during replay + non-object JSON guard + superseding replay preserves IsReplayMode
            watcher.SetReplayMode(true);
            try
            {
                watcher.InjectReplayFrame("Journal", """{"timestamp":"2026-12-07T10:20:00Z","event":"Materials","Raw":[{"Name":"nickel","Count":7}]}""");
                watcher.InjectReplayFrame("Status", "[1,2,3]");
                watcher.InjectReplayFrame("Cargo", "null");
                Assert(watcher.State.MaterialsInventory.Any(m => m.Name.Equals("nickel", StringComparison.OrdinalIgnoreCase) && m.Count == 7),
                    "InjectReplayFrame in replay mode must flush pending Journal batches into ShipState.");
            }
            finally
            {
                watcher.SetReplayMode(false);
            }

            string slowRec1 = Path.Combine(recDir, "supersede-1.hudrec.gz");
            string slowRec2 = Path.Combine(recDir, "supersede-2.hudrec.gz");
            void WriteSlowRecording(string path, string systemName)
            {
                using var fsRec = new FileStream(path, FileMode.Create, FileAccess.Write);
                using var gzRec = new System.IO.Compression.GZipStream(fsRec, System.IO.Compression.CompressionLevel.Fastest);
                using var sw = new StreamWriter(gzRec, Encoding.UTF8);
                for (int k = 0; k < 4; k++)
                {
                    string rawLine = $"{{\"timestamp\":\"2026-12-07T10:30:0{k}Z\",\"event\":\"FSDJump\",\"StarSystem\":\"{systemName}\",\"StarPos\":[0,0,0],\"StarClass\":\"G\"}}";
                    string jsonFrame = JsonSerializer.Serialize(new RecordedTelemetryFrame { DtMs = k == 0 ? 0 : 120, Kind = "Journal", Raw = rawLine });
                    sw.WriteLine(jsonFrame);
                }
            }
            WriteSlowRecording(slowRec1, "OldReplaySystem");
            WriteSlowRecording(slowRec2, "NewReplaySystem");

            var s1 = await recorder.StartReplayAsync(slowRec1, speedMultiplier: 1.0);
            Assert(s1.Success && watcher.IsReplayMode, "First replay must enable IsReplayMode.");
            var s2 = await recorder.StartReplayAsync(slowRec2, speedMultiplier: 1.0);
            Assert(s2.Success && watcher.IsReplayMode, "Superseding an active replay must preserve IsReplayMode for the second replay.");
            await Task.Delay(80);
            Assert(watcher.IsReplayMode && recorder.GetStatus().ActiveFileName == "supersede-2.hudrec.gz",
                "Cancelled first replay must not clear IsReplayMode while second replay owns the session.");
            recorder.StopReplay();
            Assert(!watcher.IsReplayMode, "StopReplay must exit IsReplayMode cleanly.");

            // 4. Kestrel /api/recorder/* & /api/plugins* endpoints
            using var lease = await SharedRestWebHost.LeaseAsync(s =>
            {
                s.FlightRecorder = recorder;
                s.DeclarativePlugins = plugins;
            });

            using (var recRes = await lease.Http.GetAsync($"{lease.BaseUrl}/api/recorder/status"))
            {
                string rj = await recRes.Content.ReadAsStringAsync();
                Assert(recRes.StatusCode == HttpStatusCode.OK && rj.Contains("\"success\":true", StringComparison.Ordinal),
                    $"GET /api/recorder/status failed: {rj}");
            }

            using (var plgRes = await lease.Http.GetAsync($"{lease.BaseUrl}/api/plugins"))
            {
                string pj = await plgRes.Content.ReadAsStringAsync();
                Assert(plgRes.StatusCode == HttpStatusCode.OK && pj.Contains("custom-hook", StringComparison.Ordinal),
                    $"GET /api/plugins failed: {pj}");
            }

            using (var togReq = new HttpRequestMessage(HttpMethod.Post, $"{lease.BaseUrl}/api/plugins/toggle"))
            {
                togReq.Headers.Add("Origin", lease.BaseUrl);
                togReq.Content = new StringContent("""{"id":"fuel-emergency-helper","enabled":true}""", Encoding.UTF8, "application/json");
                using var togRes = await lease.Http.SendAsync(togReq);
                string tj = await togRes.Content.ReadAsStringAsync();
                Assert(togRes.StatusCode == HttpStatusCode.OK && tj.Contains("\"success\":true", StringComparison.Ordinal),
                    $"POST /api/plugins/toggle failed: {tj}");
            }
        }
    }

    private static async Task TestV080HapticsStreamDeckHardwareApiAndUdpLedBridgeAsync()
    {
        using var tempScope = new TempTestDir("v080_cat7");
        string tempDir = tempScope.Path;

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
            var emittedHaptics = new List<(HapticEffectKind Kind, double Gain)>();
            haptics.PulseEmittedForTest = (kind, gain) => emittedHaptics.Add((kind, gain));
            using var bridge = new HardwareTelemetryBridgeService(cfg, watcher);

            // Opt-in Haptics runtime guard & disabled cooldown regression check + live event routing
            cfg.Current.EnableHaptics = false;
            using (var touchOffDoc = JsonDocument.Parse("""{"event":"Touchdown","Latitude":0.0,"Longitude":0.0}"""))
                hub.Publish(new GameJournalEvent("Touchdown", DateTimeOffset.UtcNow, touchOffDoc.RootElement.Clone(), IsHistorical: false));
            using (var fireOffDoc = JsonDocument.Parse("""{"event":"UnderAttack","Target":"Player"}"""))
                hub.Publish(new GameJournalEvent("UnderAttack", DateTimeOffset.UtcNow, fireOffDoc.RootElement.Clone(), IsHistorical: false));
            Assert(emittedHaptics.Count == 0, "Disabled HapticTelemetryService must emit 0 haptic pulses.");

            cfg.Current.EnableHaptics = true;
            cfg.Current.HapticGainPercent = 80;
            using (var jumpDoc = JsonDocument.Parse("""{"event":"StartJump","JumpType":"Hyperspace","StarSystem":"Sol","StarClass":"G"}"""))
                hub.Publish(new GameJournalEvent("StartJump", DateTimeOffset.UtcNow, jumpDoc.RootElement.Clone(), IsHistorical: false));
            using (var fireOnDoc = JsonDocument.Parse("""{"event":"UnderAttack","Target":"Player"}"""))
                hub.Publish(new GameJournalEvent("UnderAttack", DateTimeOffset.UtcNow, fireOnDoc.RootElement.Clone(), IsHistorical: false));
            Assert(emittedHaptics.Any(p => p.Kind == HapticEffectKind.FsdJump && Math.Abs(p.Gain - 0.8) < 0.01) &&
                   emittedHaptics.Any(p => p.Kind == HapticEffectKind.Impact),
                $"Enabled HapticTelemetryService must route StartJump/UnderAttack without phantom cooldown loss (count={emittedHaptics.Count}).");
            haptics.Dispose();
            haptics.Dispose();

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

            if (System.Net.Sockets.Socket.OSSupportsIPv6)
            {
                using var udpV6Receiver = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.IPv6Loopback, 0));
                int udpV6Port = ((System.Net.IPEndPoint)udpV6Receiver.Client.LocalEndPoint!).Port;
                cfg.Current.HardwareUdpHost = "::1";
                cfg.Current.HardwareUdpPort = udpV6Port;
                var recvV6Task = udpV6Receiver.ReceiveAsync();
                watcher.ApplyCapiEnrichment(s => s.CurrentSystem = "Colonia");
                Assert(bridge.SendTestPacket(), "Expected IPv6 ::1 HardwareTelemetryBridgeService.SendTestPacket() to succeed.");
                var udpV6Result = await recvV6Task.WaitAsync(TimeSpan.FromSeconds(5));
                string udpV6Payload = Encoding.UTF8.GetString(udpV6Result.Buffer);
                Assert(udpV6Payload.Contains("Colonia", StringComparison.Ordinal),
                    $"IPv6 ::1 UDP LED packet missing expected payload: {udpV6Payload}");
            }

            // 4. Kestrel /api/hardware/state, /api/hardware/icon/{key}.svg, WS /ws/hardware (opt-in + Origin check)
            await using var webScope = await TestWebServerScope.StartAsync(cfg);
            webScope.Stack.Watcher.ApplyCapiEnrichment(s => s.CurrentSystem = "Achenar");

            using (var disabledRes = await webScope.Http.GetAsync($"{webScope.BaseUrl}/api/hardware/state"))
            {
                Assert(disabledRes.StatusCode == HttpStatusCode.NotFound,
                    $"Disabled Hardware API must return 404, got {disabledRes.StatusCode}.");
            }

            cfg.Current.EnableHardwareApi = true;
            using (var stateRes = await webScope.Http.GetAsync($"{webScope.BaseUrl}/api/hardware/state"))
            {
                string stateJson = await stateRes.Content.ReadAsStringAsync();
                Assert(stateRes.StatusCode == HttpStatusCode.OK &&
                       stateJson.Contains("Achenar", StringComparison.Ordinal) &&
                       stateJson.Contains("ledColorHex", StringComparison.Ordinal),
                    $"GET /api/hardware/state failed: {stateJson}");
            }

            using (var svgRes = await webScope.Http.GetAsync($"{webScope.BaseUrl}/api/hardware/icon/pips.svg"))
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
                await hwWs.ConnectAsync(new Uri($"wss://127.0.0.1:{webScope.Port}/ws/hardware"), CancellationToken.None);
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
                    await evilWs.ConnectAsync(new Uri($"wss://127.0.0.1:{webScope.Port}/ws/hardware"), CancellationToken.None);
                }
                catch (System.Net.WebSockets.WebSocketException)
                {
                    rejectedForeignOrigin = true;
                }
            }
            Assert(rejectedForeignOrigin, "WS /ws/hardware must reject foreign Origin headers with 403.");
        }
    }

    private static async Task TestV080AccessibilityHeadTrackingAndSpecializedVisionAsync()
    {
        using var tempScope = new TempTestDir("v080_c10");
        string tempDir = tempScope.Path;
        {
            // 1. Calibrated colorblind & high-contrast palettes + ConfigService normalization
            foreach (string mode in ColorAccessibilityCatalog.ValidModes)
            {
                var pal = ColorAccessibilityCatalog.Resolve(mode, "#FF7100", "#FFB300");
                Assert(pal.Mode == mode &&
                       pal.AccentHex.StartsWith("#", StringComparison.Ordinal) && pal.AccentHex.Length == 7 &&
                       pal.SecondaryHex.StartsWith("#", StringComparison.Ordinal) && pal.SecondaryHex.Length == 7 &&
                       pal.OkHex.StartsWith("#", StringComparison.Ordinal) && pal.DangerHex.StartsWith("#", StringComparison.Ordinal) &&
                       !string.Equals(pal.OkHex, pal.DangerHex, StringComparison.OrdinalIgnoreCase) &&
                       pal.HighContrastBorders == (mode == ColorAccessibilityCatalog.ModeHighContrast),
                    $"Invalid accessibility palette for mode '{mode}': {pal}");
            }
            Assert(ColorAccessibilityCatalog.NormalizeMode("unknown-mode") == ColorAccessibilityCatalog.ModeStandard,
                "Invalid accessibility mode must normalize back to standard.");

            string cfgPath = Path.Combine(tempDir, "config.json");
            var cfg = new ConfigService(cfgPath);
            cfg.Current.EnableAiCopilot = true;
            cfg.Current.AiActiveProvider = "gemini";
            cfg.Current.AiGeminiApiKey = "stub-key";
            cfg.Current.ColorAccessibilityMode = "deuteranopia";
            cfg.Current.EnableHeadTrackingUdp = false;
            cfg.Current.OverlayDimOnGuiFocus = true;
            cfg.Current.HeadTrackingDimOpacityPercent = 22;
            cfg.Current.HeadTrackingYawThresholdDeg = 22;
            cfg.Current.HeadTrackingPitchThresholdDeg = 18;
            cfg.Current.HeadTrackingCollapseContextWhenDimmed = true;
            cfg.Current.EngineeringWishlistBlueprints = ["thrusters_dirty_g5"]; // requires Pharmaceutical Isolators
            cfg.Save();

            var activePalette = cfg.ResolveActiveColorPalette();
            Assert(activePalette.Mode == ColorAccessibilityCatalog.ModeDeuteranopia &&
                   activePalette.OkHex == "#56B4E9" && activePalette.DangerHex == "#D55E00",
                $"ConfigService must resolve Deuteranopia Okabe-Ito palette tokens (got Ok={activePalette.OkHex}, Danger={activePalette.DangerHex}).");

            // 2. HeadTrackingService: opt-in zero socket default, OpenTrack 48-byte parser, hysteresis, live loopback UDP & GuiFocus
            var hub = new GameEventHub();
            var bindings = new BindingsService(cfg);
            using var inputSim = new InputSimulatorService(bindings, cfg);
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub, autoStart: false);
            using var ht = new HeadTrackingService(cfg, watcher);

            Assert(ht.ActiveBoundPort == 0 && !ht.CurrentState.Enabled && Math.Abs(ht.CurrentState.TargetOpacityFactor - 1.0) < 0.001,
                "Opt-in HeadTrackingService must bind zero UDP sockets when EnableHeadTrackingUdp is false.");

            // GuiFocus fallback without UDP socket
            watcher.ApplyCapiEnrichment(s => s.GuiFocus = 1);
            Assert(ht.CurrentState.GuiPanelOpen && Math.Abs(ht.CurrentState.TargetOpacityFactor - 0.22) < 0.001 &&
                   ht.CurrentState.CollapseSecondaryContext,
                "GuiFocus != 0 must auto-dim overlay even when OpenTrack UDP is disabled.");
            watcher.ApplyCapiEnrichment(s => s.GuiFocus = 0);
            Assert(!ht.CurrentState.GuiPanelOpen && Math.Abs(ht.CurrentState.TargetOpacityFactor - 1.0) < 0.001,
                "Returning GuiFocus to 0 must restore full overlay opacity.");

            // 48-byte OpenTrack IEEE 754 packet parsing & validation
            byte[] packet = new byte[48];
            static void WriteDoubles(byte[] buf, double x, double y, double z, double yaw, double pitch, double roll)
            {
                System.Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(0, 8), x);
                System.Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(8, 8), y);
                System.Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(16, 8), z);
                System.Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(24, 8), yaw);
                System.Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(32, 8), pitch);
                System.Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(buf.AsSpan(40, 8), roll);
            }
            WriteDoubles(packet, 1.0, 2.0, 3.0, 30.0, -5.0, 2.5);
            Assert(HeadTrackingService.TryParseOpenTrackPacket(packet, out var parsedPose) &&
                   Math.Abs(parsedPose.Yaw - 30.0) < 0.001 && Math.Abs(parsedPose.Pitch - (-5.0)) < 0.001,
                "OpenTrack 48-byte IEEE 754 packet must parse accurately.");
            Assert(!HeadTrackingService.TryParseOpenTrackPacket(packet.AsSpan(0, 24), out _),
                "Truncated OpenTrack packet must be rejected.");

            byte[] nanPacket = new byte[48];
            WriteDoubles(nanPacket, 0, 0, 0, double.NaN, 0, 0);
            Assert(!HeadTrackingService.TryParseOpenTrackPacket(nanPacket, out _),
                "NaN OpenTrack packet must be rejected.");

            // Find free loopback UDP port & enable UDP listener
            int udpPort;
            using (var probeUdp = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
                udpPort = ((IPEndPoint)probeUdp.Client.LocalEndPoint!).Port;

            cfg.Current.EnableHeadTrackingUdp = true;
            cfg.Current.HeadTrackingUdpPort = udpPort;
            ht.ConfigureFromConfig();
            Assert(ht.ActiveBoundPort == udpPort && ht.CurrentState.Enabled,
                $"HeadTrackingService must bind loopback UDP port {udpPort}.");

            using (var senderUdp = new System.Net.Sockets.UdpClient())
            {
                WriteDoubles(packet, 0, 0, 0, 30.0, 0, 0); // > 22 deg yaw -> dim
                await senderUdp.SendAsync(packet, packet.Length, new IPEndPoint(IPAddress.Loopback, udpPort));
                for (int i = 0; i < 40 && !ht.CurrentState.IsLookingAtSidePanel; i++)
                    await Task.Delay(10);
                Assert(ht.CurrentState.SignalActive && ht.CurrentState.IsLookingAtSidePanel &&
                       Math.Abs(ht.CurrentState.TargetOpacityFactor - 0.22) < 0.001,
                    $"Live loopback UDP Yaw=30° must activate dim (got {ht.CurrentState}).");
            }

            // Hysteresis: 20° stays dimmed (threshold 22°, exit 18°), 10° restores 1.0
            ht.IngestSampleForTest(new HeadPoseSample(0, 0, 0, 20.0, 0, 0, DateTimeOffset.UtcNow));
            Assert(ht.CurrentState.IsLookingAtSidePanel,
                "Yaw=20° inside 4° hysteresis band must remain dimmed until < 18°.");
            ht.IngestSampleForTest(new HeadPoseSample(0, 0, 0, 10.0, 0, 0, DateTimeOffset.UtcNow));
            Assert(!ht.CurrentState.IsLookingAtSidePanel && Math.Abs(ht.CurrentState.TargetOpacityFactor - 1.0) < 0.001,
                "Returning gaze to Yaw=10° must restore opacity factor to 1.0.");

            // Sub-1.5° jitter while GuiPanelOpen && SignalActive must not bypass StateChanged throttle
            cfg.Current.OverlayDimOnGuiFocus = true;
            watcher.ApplyCapiEnrichment(s => s.GuiFocus = 1);
            ht.IngestSampleForTest(new HeadPoseSample(0, 0, 0, 5.0, 0, 0, DateTimeOffset.UtcNow));
            int jitterEvents = 0;
            Action<HeadTrackingOverlayState> onHtJitter = _ => jitterEvents++;
            ht.StateChanged += onHtJitter;
            ht.IngestSampleForTest(new HeadPoseSample(0, 0, 0, 5.2, 0, 0, DateTimeOffset.UtcNow));
            ht.IngestSampleForTest(new HeadPoseSample(0, 0, 0, 5.4, 0, 0, DateTimeOffset.UtcNow));
            ht.StateChanged -= onHtJitter;
            Assert(jitterEvents == 0,
                $"HeadTrackingService must throttle sub-1.5° jitter even when GuiPanelOpen is true (got {jitterEvents} events).");
            watcher.ApplyCapiEnrichment(s => s.GuiFocus = 0);

            // 3. SpecializedVisionService: Mission Board & Pioneer Supplies / Bartender vision + persistence + voice triggers
            using var galpedia = new GalpediaService(null, Path.Combine(tempDir, "galpedia.json"));
            var stubAi = new StubAiProviderClient();
            var stubCapture = new StubScreenCaptureProvider([0xFF, 0xD8, 0xFF, 0xD9]);
            using var fx = new TestAiQueryFixture(cfg, galpedia, stubAi);
            fx.Ai.ScreenCaptureProvider = stubCapture;
            fx.State.CurrentSystem = "Shinrarta Dezhra";
            fx.State.StationName = "Jameson Memorial";
            fx.State.MassacreStacks.Add(new MassacreStackItem
            {
                IssuingFaction = "The Dark Wheel",
                TargetFaction = "Lori's Crimson Pirates",
                MissionCount = 1,
                RequiredKills = 20,
                TotalReward = 15_000_000
            });
            fx.State.WatchedBgsFactions.Add(new EliteBgsFactionWatchItem
            {
                FactionName = "Sirius Corporation",
                SystemName = "Shinrarta Dezhra",
                InfluencePercent = 42.5,
                State = "Boom"
            });

            var visionDir = Path.Combine(tempDir, "vision");
            var vision = new SpecializedVisionService(cfg, fx.Watcher, fx.Ai, discord: null, alertSpeech: null, storageDirectoryOverride: visionDir);
            fx.Ai.SpecializedVision = vision;

            // Voice trigger detection (EN + ES)
            Assert(AiTextUtilities.IsMissionBoardVisionPrompt("COVAS analiza las misiones del tablón de misiones", "COVAS") &&
                   AiTextUtilities.IsMissionBoardVisionPrompt("scan mission board", null) &&
                   AiTextUtilities.IsPioneerVisionPrompt("escanea Pioneer Supplies", null) &&
                   AiTextUtilities.IsPioneerVisionPrompt("check Bartender offers", null),
                "Mission Board and Pioneer/Bartender voice triggers must match EN & ES commands.");

            stubAi.OnVision = (_, _, _, _, _) => (true, """
                ```json
                {
                  "summary": "Found 1 wishlist material offer and 1 clean massacre stack.",
                  "missions": [
                    {
                      "faction": "Sirius Corporation",
                      "targetFaction": "",
                      "title": "Deliver 12t Tritium",
                      "rewardType": "Materials",
                      "engineeringMaterials": "Pharmaceutical Isolators x4",
                      "rewardCredits": 1200000,
                      "distanceLy": 8.4
                    },
                    {
                      "faction": "Pilots Federation Local Branch",
                      "targetFaction": "Lori's Crimson Pirates",
                      "title": "Massacre Lori's Crimson Pirates",
                      "rewardType": "Credits",
                      "engineeringMaterials": "",
                      "rewardCredits": 22000000,
                      "distanceLy": 11.2
                    },
                    {
                      "faction": "The Dark Wheel",
                      "targetFaction": "Lori's Crimson Pirates",
                      "title": "Massacre Lori's Crimson Pirates",
                      "rewardType": "Credits",
                      "engineeringMaterials": "",
                      "rewardCredits": 19000000,
                      "distanceLy": 11.2
                    }
                  ]
                }
                ```
                """);

            var (okMb, mbSummary, mbRes) = await vision.ScanMissionBoardAsync(speakSummary: false);
            Assert(okMb && mbRes is not null && mbRes.Missions.Count == 3 &&
                   stubCapture.LastMaxWidth == 1600 && stubCapture.LastJpegQuality == 85,
                $"Mission Board scan failed or used wrong capture resolution ({stubCapture.LastMaxWidth}x{stubCapture.LastJpegQuality}): {mbSummary}");

            var matMission = mbRes!.Missions.First(m => m.Faction == "Sirius Corporation");
            var stackMission = mbRes.Missions.First(m => m.Faction == "Pilots Federation Local Branch");
            var overlapMission = mbRes.Missions.First(m => m.Faction == "The Dark Wheel");
            Assert(matMission.IsWishlistMaterialMatch && matMission.IsWatchedBgsFaction &&
                   stackMission.IsValidMassacreStack && !stackMission.OverlapsActiveMassacre &&
                   overlapMission.OverlapsActiveMassacre && !overlapMission.IsValidMassacreStack,
                "Mission Board local evaluation must detect wishlist materials, BGS faction, valid non-overlapping stack, and overlapping massacre.");

            // Pioneer / Bartender vision scan + disk persistence round-trip + Sharing is Caring formatter
            stubAi.OnVision = (_, _, _, _, _) => (true, """
                {"shopKind":"pioneer","summary":"Spotted G3 Maverick Suit with Night Vision.","items":[{"itemName":"Maverick Suit","grade":3,"modifications":"Night Vision, Quieter Footsteps","priceCredits":11250000}]}
                """);
            var (okPio, _, pioRes) = await vision.ScanPioneerOrBartenderAsync(speakSummary: false);
            Assert(okPio && pioRes is not null && pioRes.Items.Count == 1 &&
                   pioRes.Items[0].Grade == 3 && pioRes.Items[0].StarSystem == "Shinrarta Dezhra" &&
                   vision.SavedPioneerFinds.Count == 1,
                "Pioneer scan must extract G3 item with mods, system/station tags, and store it.");

            string shareTxt = SpecializedVisionService.FormatSharingIsCaringText(pioRes!.Items[0]);
            Assert(shareTxt.Contains("Shinrarta Dezhra", StringComparison.Ordinal) &&
                   shareTxt.Contains("Jameson Memorial", StringComparison.Ordinal) &&
                   shareTxt.Contains("G3 Maverick Suit", StringComparison.Ordinal) &&
                   shareTxt.Contains("Night Vision", StringComparison.Ordinal),
                $"Invalid Sharing-is-Caring formatted string: {shareTxt}");

            var edgeMb = SpecializedVisionService.ParseMissionBoardResponse(
                """
                <think>{"ignore":"me"}</think>
                {"summary":"Priority haul","missions":[{"faction":"Sirius Corporation","targetFaction":"","title":"Mats","rewardType":"Material","engineeringMaterials":["Exquisite Focus Crystals","Biotech Conductors"],"rewardCredits":"1,200,000 CR","distanceLy":"12.5 Ly",},],}
                """,
                fx.Watcher.State,
                new[] { "Exquisite Focus Crystals" },
                new[] { "Sirius Corporation" });
            Assert(edgeMb.Missions.Count == 1 &&
                   edgeMb.Missions[0].EngineeringMaterials.Contains("Exquisite Focus Crystals", StringComparison.Ordinal) &&
                   edgeMb.Missions[0].RewardCredits == 1_200_000 &&
                   Math.Abs(edgeMb.Missions[0].DistanceLy - 12.5) < 0.01,
                $"Mission board parser must handle <think>, trailing commas, array materials, and CR/Ly units, got count={edgeMb.Missions.Count}.");

            var edgePio = SpecializedVisionService.ParsePioneerResponse(
                """
                <thinking>noise</thinking>
                {"shopKind":"pioneer","items":[{"itemName":"Dominator Suit","grade":"G3","modifications":["Night Vision","Damage Resistance"],"priceCredits":"1,200,000 CR",}]}
                """,
                fx.Watcher.State);
            Assert(edgePio.Items.Count == 1 &&
                   edgePio.Items[0].Grade == 3 &&
                   edgePio.Items[0].Modifications.Contains("Night Vision", StringComparison.Ordinal) &&
                   edgePio.Items[0].PriceCredits == 1_200_000,
                $"Pioneer parser must parse string grade 'G3', array mods, and formatted CR price.");

            var brokenFallback = SpecializedVisionService.ParseMissionBoardResponse("{ \"missions\": [", fx.Watcher.State, Array.Empty<string>(), Array.Empty<string>());
            Assert(!brokenFallback.Summary.TrimStart().StartsWith('{'),
                $"Broken truncated JSON fallback must not leak raw braces into spoken summary: '{brokenFallback.Summary}'.");

            // Reload from disk in fresh SpecializedVisionService instance
            var reloadedVision = new SpecializedVisionService(cfg, fx.Watcher, fx.Ai, storageDirectoryOverride: visionDir);
            Assert(reloadedVision.SavedPioneerFinds.Count == 1 &&
                   reloadedVision.SavedPioneerFinds[0].ItemName == "Maverick Suit",
                "Saved Pioneer finds must reload deterministically from pioneer-finds.json.");

            // Reject overflow doubles in ReadLong, filter null JSON entries on load, and isolate throwing StateChanged listeners
            var overflowPio = SpecializedVisionService.ParsePioneerResponse(
                """{"shopKind":"pioneer","summary":"ok","items":[{"itemName":"Dominator","grade":3,"modifications":"None","priceCredits":1e30}]}""",
                fx.Watcher.State);
            Assert(overflowPio.Items.Count == 1 && overflowPio.Items[0].PriceCredits == 0,
                $"Overflow double priceCredits should clamp/reject cleanly, got {overflowPio.Items[0].PriceCredits}.");

            string nullEntryDir = Path.Combine(tempDir, "vision_null_entries");
            Directory.CreateDirectory(nullEntryDir);
            File.WriteAllText(Path.Combine(nullEntryDir, "pioneer-finds.json"),
                """[{"Id":"x1","StarSystem":"Sol","StationName":"Abraham Lincoln","ShopKind":"pioneer","ItemName":"Dominator","Grade":3,"Modifications":"","PriceCredits":100}, null]""");
            var nullFilteredVision = new SpecializedVisionService(cfg, fx.Watcher, fx.Ai, storageDirectoryOverride: nullEntryDir);
            Assert(nullFilteredVision.SavedPioneerFinds.Count == 1,
                $"SpecializedVisionService must filter null entries in pioneer-finds.json (count={nullFilteredVision.SavedPioneerFinds.Count}).");
            Action throwingVisionSub = () => throw new InvalidOperationException("Boom");
            nullFilteredVision.StateChanged += throwingVisionSub;
            nullFilteredVision.ClearSavedPioneerFinds();
            nullFilteredVision.StateChanged -= throwingVisionSub;
            Assert(nullFilteredVision.SavedPioneerFinds.Count == 0,
                "ClearSavedPioneerFinds must survive throwing StateChanged subscribers.");

            // Opt-in Discord share when disabled must make 0 network calls and fail cleanly
            int disabledDiscordHttpHits = 0;
            using (var discordMockScope = new MockHttpScope(_ =>
            {
                Interlocked.Increment(ref disabledDiscordHttpHits);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }))
            using (var bgsDis = new EliteBgsWatchlistService(cfg, fx.Watcher, historyFilePath: Path.Combine(tempDir, "bgs_vision_dis.json")))
            using (var discordDis = new DiscordIntegrationService(cfg, fx.Watcher, fx.Hub, bgsDis))
            {
                var visionWithDiscord = new SpecializedVisionService(cfg, fx.Watcher, fx.Ai, discord: discordDis, alertSpeech: null, storageDirectoryOverride: visionDir);
                cfg.Current.EnableDiscord = false;
                var (shareOk, _) = await visionWithDiscord.SharePioneerFindToDiscordAsync(pioRes.Items[0].Id);
                Assert(!shareOk && Volatile.Read(ref disabledDiscordHttpHits) == 0,
                    $"Discord share must fail cleanly with 0 network calls when Discord webhook is disabled (hits={disabledDiscordHttpHits}).");
            }

            // 4. Kestrel REST APIs: /api/accessibility/head-tracking, /api/vision/mission-board, /api/vision/pioneer-finds, POST /api/vision/pioneer-clear
            using var lease = await SharedRestWebHost.LeaseAsync(s =>
            {
                s.HeadTracking = ht;
                s.SpecializedVision = vision;
            });

            string htJson = await lease.Http.GetStringAsync($"{lease.BaseUrl}/api/accessibility/head-tracking");
            string mbJson = await lease.Http.GetStringAsync($"{lease.BaseUrl}/api/vision/mission-board");
            string pioJson = await lease.Http.GetStringAsync($"{lease.BaseUrl}/api/vision/pioneer-finds");
            Assert(htJson.Contains("headTracking", StringComparison.Ordinal) &&
                   mbJson.Contains("Pharmaceutical Isolators", StringComparison.Ordinal) &&
                   pioJson.Contains("Maverick Suit", StringComparison.Ordinal),
                $"Category 10 REST GET mismatch: ht={htJson}, mb={mbJson}, pio={pioJson}");

            using var clearReq = new HttpRequestMessage(HttpMethod.Post, $"{lease.BaseUrl}/api/vision/pioneer-clear");
            clearReq.Headers.Add("Origin", lease.BaseUrl);
            using var clearRes = await lease.Http.SendAsync(clearReq);
            Assert(clearRes.StatusCode == HttpStatusCode.OK && vision.SavedPioneerFinds.Count == 0,
                $"POST /api/vision/pioneer-clear failed: {clearRes.StatusCode}");
        }
    }

    private static async Task TestV080FlightChecklistsCommunityGoalsAndTrophyHeatmapAsync()
    {
        using var tempScope = new TempTestDir("v080_c12");
        string tempDir = tempScope.Path;
        string journalDir = tempScope.Combine("journals");
        string checklistDir = tempScope.Combine("checklist");
        Directory.CreateDirectory(journalDir);
        Directory.CreateDirectory(checklistDir);

        {
            // Write sample Journal file for Trophy Room & 2D Galactic Heatmap
            string jFile = Path.Combine(journalDir, "Journal.2026-12-06T200000.01.log");
            await File.WriteAllLinesAsync(jFile,
            [
                """{"timestamp":"2026-12-06T19:00:00Z","event":"Location","StarSystem":"Sol","StarPos":[0.0,0.0,0.0]}""",
                """{"timestamp":"2026-12-06T19:05:00Z","event":"FSDJump","StarSystem":"Colonia","StarPos":[-9530.5,-910.2,19808.1],"JumpDist":68.4}""",
                """{"timestamp":"2026-12-06T19:10:00Z","event":"Scan","BodyName":"Colonia 2 a","SurfaceGravity":44.129925}""",
                """{"timestamp":"2026-12-06T19:12:00Z","event":"Touchdown","Body":"Colonia 2 a"}""",
                """{"timestamp":"2026-12-06T19:20:00Z","event":"SellOrganicData","BioData":[{"Species":"Stratum Tectonicas","Value":19010800,"Bonus":76043200}]}"""
            ]);

            string cfgPath = Path.Combine(tempDir, "config.json");
            var cfg = new ConfigService(cfgPath);
            cfg.Current.JournalFolderPath = journalDir;
            cfg.Current.EnableAiCopilot = true;
            cfg.Current.AiActiveProvider = "gemini";
            cfg.Current.AiGeminiApiKey = "stub-key";
            cfg.Current.AiSpeakReplies = false;
            cfg.Save();

            var hub = new GameEventHub();
            var bindings = new BindingsService(cfg);
            using var inputSim = new InputSimulatorService(bindings, cfg);
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub, autoStart: false);
            using var checklist = new FlightChecklistService(watcher, hub, checklistDir);

            // 1. FlightChecklist auto-evaluation (Mining limpet controller with 0 -> 64 limpets) & Undocked warning
            checklist.SelectProfile("mining");
            watcher.ApplyCapiEnrichment(s =>
            {
                s.FuelMain = 32;
                s.FuelMax = 32;
                s.ShipModules.Add(new ShipModuleItem { Slot = "Slot01_Size3", Item = "int_dronecontrol_prospector_size3_class5" });
                s.CargoInventory.Clear();
            });
            var limpetRow = checklist.Current.Items.First(i => i.Id == "limpets_ok");
            Assert(!limpetRow.AutoPassed && checklist.Current.AutoWarningCount >= 1,
                "Mining checklist must warn when limpet controller is fitted with 0 limpets in cargo.");

            string undockWarning = "";
            checklist.UndockWarningRaised += msg => undockWarning = msg;
            hub.Publish(new GameJournalEvent("Undocked", DateTimeOffset.UtcNow, ParseJson("""{"StationName":"Jaques Station"}"""), IsHistorical: false));
            Assert(undockWarning.Contains("Limpets", StringComparison.OrdinalIgnoreCase),
                $"Undocked with 0 limpets must fire checklist warning (got '{undockWarning}').");

            watcher.ApplyCapiEnrichment(s =>
            {
                s.CargoInventory.Add(new CargoItem { Name = "drones", DisplayName = "Limpet", Count = 64 });
            });
            Assert(checklist.Current.Items.First(i => i.Id == "limpets_ok").AutoPassed,
                "Adding 64 limpets must auto-pass limpets_ok checklist row.");

            // Custom item persistence & deterministic custom ID + TinyHardpoint exclusion + rebuy_ok :0.0 format
            Assert(checklist.AddCustomItem("Check SRV Fuel"), "AddCustomItem failed.");
            string customId1 = checklist.Current.Items.First(i => i.Label == "Check SRV Fuel").Id;
            checklist.ToggleItem(customId1);
            using (var reloadedChecklist = new FlightChecklistService(watcher, hub, checklistDir))
            {
                var reloadedCustom = reloadedChecklist.Current.Items.FirstOrDefault(i => i.Label == "Check SRV Fuel");
                Assert(reloadedCustom is not null &&
                       reloadedCustom.Id == customId1 &&
                       reloadedCustom.ManualChecked,
                    $"Custom checklist item must keep deterministic FNV-1a ID across instances (id1={customId1}, id2={reloadedCustom?.Id}).");
            }

            checklist.SelectProfile("combat");
            watcher.ApplyCapiEnrichment(s =>
            {
                s.Credits = 2_500_000;
                s.ShipRebuyCost = 1_000_000;
                s.ShipModules.Clear();
                s.ShipModules.Add(new ShipModuleItem { Slot = "TinyHardpoint1", Item = "hpt_heatsinklauncher_tiny" });
            });
            var combatWep = checklist.Current.Items.First(i => i.Id == "weapons_ok");
            var combatRebuy = checklist.Current.Items.First(i => i.Id == "rebuy_ok");
            Assert(!combatWep.AutoPassed && combatRebuy.StatusDetail == "2.5x coverage",
                $"TinyHardpoint utilities must not pass weapons_ok and rebuy_ok must format 2.5x cleanly (wep={combatWep.AutoPassed}, rebuy='{combatRebuy.StatusDetail}').");

            // Zero-LLM checklist voice commands
            using var galpedia = new GalpediaService(null, Path.Combine(tempDir, "galpedia.json"));
            var stubAi = new StubAiProviderClient();
            using var fx = new TestAiQueryFixture(cfg, galpedia, stubAi);
            fx.Ai.FlightChecklist = checklist;
            var (vOk1, _) = await fx.Ai.AskAsync("start mining checklist", speakOverride: false);
            var (vOk2, vRep2) = await fx.Ai.AskAsync("limpets check", speakOverride: false);
            var (vOk3, _) = await fx.Ai.AskAsync("check", speakOverride: false);
            Assert(vOk1 && vOk2 && vOk3 && stubAi.TextCalls.Count == 0 && fx.Ai.ZeroTokenResponses >= 3 &&
                   vRep2.Contains("checked", StringComparison.OrdinalIgnoreCase),
                $"Zero-LLM checklist voice commands failed: turns={stubAi.TextCalls.Count}, zero={fx.Ai.ZeroTokenResponses}, rep='{vRep2}'.");

            // 2. Community Goals enrichment (Journal CommunityGoal event + bands/tier/remaining/haul estimate)
            watcher.ApplyCapiEnrichment(s => s.CargoCapacity = 250);
            string expiryIso = DateTimeOffset.UtcNow.AddDays(3).AddHours(4).ToString("O");
            string cgEventJson = $$"""
                {
                  "event": "CommunityGoal",
                  "CurrentGoals": [
                    {
                      "CGID": 888,
                      "Title": "Galactic Relief Supplies",
                      "SystemName": "Sol",
                      "MarketName": "Abraham Lincoln",
                      "Expiry": "{{expiryIso}}",
                      "IsComplete": false,
                      "CurrentTotal": 8500000,
                      "PlayerContribution": 1250,
                      "NumContributors": 4200,
                      "PlayerPercentileBand": 25,
                      "PlayerInTopRank": false,
                      "TierReached": "Tier 4",
                      "TopTier": { "Name": "Tier 8", "Bonus": "50,000,000 CR" }
                    }
                  ]
                }
                """;
            watcher.MergeCommunityGoals(
                new[]
                {
                    new CommunityGoalItem
                    {
                        Id = 888,
                        Title = "Galactic Relief Supplies",
                        StarSystem = "Sol",
                        StationName = "Abraham Lincoln",
                        CurrentTotal = 8500000,
                        PlayerContribution = 1250,
                        NumContributors = 4200,
                        PlayerPercentileBand = 25,
                        TierReached = "Tier 4",
                        TopTierName = "Tier 8",
                        ExpiryUtc = DateTimeOffset.UtcNow.AddDays(3).AddHours(4),
                        ShipCargoCapacityHint = 250
                    }
                },
                isAuthoritative: true);

            Assert(watcher.State.CommunityGoals.Count == 1, "Expected merged CG in ShipState.");
            var cg = watcher.State.CommunityGoals[0];
            Assert(cg.BandAndTierDisplay.Contains("Top 25%", StringComparison.Ordinal) &&
                   cg.BandAndTierDisplay.Contains("Tier 4/Tier 8", StringComparison.Ordinal) &&
                   cg.RemainingDisplay.Contains("3d", StringComparison.Ordinal) &&
                   cg.HaulEstimateDisplay.Contains("4 trip(s)", StringComparison.Ordinal) &&
                   cgEventJson.Contains("Galactic Relief Supplies", StringComparison.Ordinal),
                $"CommunityGoal formatting mismatch: band='{cg.BandAndTierDisplay}', rem='{cg.RemainingDisplay}', haul='{cg.HaulEstimateDisplay}'.");

            // Also verify Journal ApplyCommunityGoalJournalEvent via direct TelemetryStateEngine parse
            watcher.ApplyCapiEnrichment(s => s.CommunityGoals.Clear());
            watcher.InjectReplayFrame("Journal", cgEventJson);
            Assert(watcher.State.CommunityGoals.Count == 1 && watcher.State.CommunityGoals[0].Id == 888,
                "Journal CommunityGoal event must populate ShipState.CommunityGoals.");

            // 3. Career Trophy Room & 2D Galactic Heatmap
            var trophies = await ExpeditionAnalyticsService.AnalyzeTrophiesAndHeatmapAsync(journalDir, maxFiles: 50);
            Assert(trophies.JournalsScanned == 1 &&
                   trophies.FarthestFromSolLy > 21900 && trophies.FarthestSystemName == "Colonia" &&
                   Math.Abs(trophies.MaxGravityLandedG - 4.50) < 0.05 && trophies.MaxGravityBodyName == "Colonia 2 a" &&
                   trophies.LargestSinglePayoutCredits == 95054000 &&
                   Math.Abs(trophies.LongestJumpLy - 68.4) < 0.01 &&
                   trophies.HeatmapCells.Any(c => c.GridX == -10 && c.GridZ == 19),
                $"Career Trophy / Heatmap calculation mismatch: {trophies}");

            // 4. Kestrel REST routes: /api/checklist/state, POST /api/checklist/action, /api/community-goals, /api/career/trophies
            await using var webScope = await TestWebServerScope.StartAsync(cfg, attach: s => s.FlightChecklist = checklist);
            webScope.Stack.Watcher.ApplyCapiEnrichment(s => s.CargoCapacity = 250);
            webScope.Stack.Watcher.InjectReplayFrame("Journal", cgEventJson);

            string clJson = await webScope.Http.GetStringAsync($"{webScope.BaseUrl}/api/checklist/state");
            string cgJson = await webScope.Http.GetStringAsync($"{webScope.BaseUrl}/api/community-goals");
            string trJson = await webScope.Http.GetStringAsync($"{webScope.BaseUrl}/api/career/trophies");
            Assert(clJson.Contains("limpets_ok", StringComparison.Ordinal) &&
                   cgJson.Contains("Galactic Relief Supplies", StringComparison.Ordinal) &&
                   trJson.Contains("Colonia", StringComparison.Ordinal),
                $"Category 12 REST GET mismatch: cl={clJson}, cg={cgJson}, tr={trJson}");

            using var postCl = new HttpRequestMessage(HttpMethod.Post, $"{webScope.BaseUrl}/api/checklist/action")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { action = "select", profileId = "exploration" }), Encoding.UTF8, "application/json")
            };
            postCl.Headers.Add("Origin", webScope.BaseUrl);
            using var postRes = await webScope.Http.SendAsync(postCl);
            Assert(postRes.StatusCode == HttpStatusCode.OK && checklist.Current.ProfileId == "exploration",
                $"POST /api/checklist/action select failed: {postRes.StatusCode}");
        }
    }

    private static async Task TestV080BindsVaultLauncherUpdaterAndHealthMonitorAsync()
    {
        using var tempScope = new TempTestDir("cat13");
        string tempDir = tempScope.Path;
        string cfgPath = tempScope.Combine("hudnopy.config.json");
        string bindsDir = tempScope.Combine("Bindings");
        string vaultDir = tempScope.Combine("Vault");
        string journalDir = tempScope.Combine("Journals");
        string updatesDir = tempScope.Combine("Updates");
        Directory.CreateDirectory(bindsDir);
        Directory.CreateDirectory(journalDir);

        {
            string hotasXml = """
                <?xml version="1.0" encoding="UTF-8" ?>
                <Root PresetName="MyHotas" MajorVersion="4" MinorVersion="0">
                  <Supercruise><Primary Device="Keyboard" Key="Key_J" /></Supercruise>
                </Root>
                """;
            string customExe = Path.Combine(tempDir, "EDLaunch.exe");
            File.WriteAllBytes(customExe, [0x4D, 0x5A, 0x90, 0x00]); // Valid PE MZ signature

            File.WriteAllText(Path.Combine(bindsDir, "Custom.4.0.binds"), hotasXml, Encoding.UTF8);
            File.WriteAllText(Path.Combine(bindsDir, "StartPreset.4.start"), "Custom\nCustom\nCustom\nCustom", Encoding.UTF8);

            var cfg = new ConfigService(cfgPath);
            cfg.Current.JournalFolderPath = journalDir;
            cfg.Current.BindingsFolderPath = bindsDir;
            cfg.Current.SelectedBindsFile = "";
            cfg.Current.EnableAutoBindsBackup = false;
            cfg.Current.EnableHealthMiniStrip = false;
            cfg.Current.EnableFrontierLatencyProbe = false;

            var bindings = new BindingsService(cfg);
            using var vault = new BindsProfileLauncherService(cfg, bindings, vaultDir);

            // 1. Binds Vault: SHA-256 deduplicated backup, named profiles, restore & launch validation
            var bkp1 = vault.CreateBackupIfChanged("manual-test");
            Assert(bkp1.Created && bkp1.Entry is not null && bkp1.Entry.FileCount == 2,
                $"Expected first .binds backup with 2 files, got Created={bkp1.Created}, msg={bkp1.Message}.");

            var bkpDup = vault.CreateBackupIfChanged("duplicate-check");
            Assert(!bkpDup.Created && vault.Current.BackupCount == 1,
                "Expected SHA-256 deduplication to skip identical backup snapshot.");

            var savedHotas = vault.SaveCurrentAsProfile("HOTAS Desk", "Primary X56 layout");
            Assert(savedHotas.Success && savedHotas.Profile is not null && vault.Current.Profiles.Count == 1,
                $"Failed to save named .binds profile: {savedHotas.Message}");

            var reservedNameProfile = vault.SaveCurrentAsProfile("CON", "Reserved device name guard");
            Assert(reservedNameProfile.Success && reservedNameProfile.Profile is not null &&
                   reservedNameProfile.Profile.Id == "profile-con",
                $"SaveCurrentAsProfile must prefix Windows reserved device names ('{reservedNameProfile.Profile?.Id}').");
            vault.DeleteProfile("profile-con");

            // Residual .tmp / .old staging directories must never show up as profiles
            Directory.CreateDirectory(Path.Combine(vaultDir, "profiles", "orphan.12345.tmp"));
            Directory.CreateDirectory(Path.Combine(vaultDir, "profiles", "orphan.12345.old"));
            vault.RefreshConfig();
            Assert(vault.Current.Profiles.All(static p => !p.Id.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && !p.Id.EndsWith(".old", StringComparison.OrdinalIgnoreCase)),
                "BindsProfileLauncherService must ignore residual .tmp and .old staging directories.");
            string origCreatedUtc = savedHotas.Profile!.CreatedUtc;
            string expectedCreatedUtc = "2025-01-01 00:00:00 UTC";
            string profileJsonPath = Path.Combine(savedHotas.Profile.ProfileDirectory, "profile.json");
            File.WriteAllText(profileJsonPath, File.ReadAllText(profileJsonPath, Encoding.UTF8).Replace(origCreatedUtc, expectedCreatedUtc, StringComparison.Ordinal), Encoding.UTF8);
            var updatedHotas = vault.SaveCurrentAsProfile("HOTAS Desk", "Updated description");
            Assert(updatedHotas.Success && updatedHotas.Profile is not null &&
                   updatedHotas.Profile.CreatedUtc == expectedCreatedUtc,
                $"SaveCurrentAsProfile must preserve CreatedUtc across profile updates (expected '{expectedCreatedUtc}', got '{updatedHotas.Profile?.CreatedUtc}').");

            // Simulate user switching binds cleanly and verify ApplyProfile restores HOTAS + creates pre-switch backup
            string modifiedXml = hotasXml.Replace("MyHotas", "ModifiedXbox", StringComparison.Ordinal);
            File.WriteAllText(Path.Combine(bindsDir, "Custom.4.0.binds"), modifiedXml, Encoding.UTF8);
            bindings.ReloadBindings();
            Assert(bindings.ActivePresetName == "ModifiedXbox", $"Expected ModifiedXbox preset before restore, got '{bindings.ActivePresetName}'.");

            var applied = vault.ApplyProfile(savedHotas.Profile!.Id);
            Assert(applied.Success && bindings.ActivePresetName == "MyHotas" && vault.Current.BackupCount == 2,
                $"ApplyProfile must create pre-switch backup and reload MyHotas (preset='{bindings.ActivePresetName}', backups={vault.Current.BackupCount}).");

            // Restore the pre-switch backup created right before ApplyProfile
            string preSwitchBackupId = vault.Current.Backups[0].Id;
            var restored = vault.RestoreBackup(preSwitchBackupId);
            Assert(restored.Success && bindings.ActivePresetName == "ModifiedXbox",
                $"RestoreBackup failed or preset mismatch: preset='{bindings.ActivePresetName}', msg={restored.Message}");

            // Launch target resolution validation
            var steamTarget = vault.ResolveLaunchTarget("steam");
            var epicTarget = vault.ResolveLaunchTarget("epic");
            var goodCustom = vault.ResolveLaunchTarget("custom", customExe);
            var badUnc = vault.ResolveLaunchTarget("custom", @"\\evil-share\EDLaunch.exe");
            var badForwardUnc = vault.ResolveLaunchTarget("custom", "//evil-share/EDLaunch.exe");
            var badExt = vault.ResolveLaunchTarget("custom", cfgPath);
            cfg.Current.GameLaunchMode = "custom";
            cfg.Current.CustomGameLauncherPath = customExe;
            var dryLaunch = vault.LaunchGame(savedHotas.Profile.Id, dryRun: true);
            Assert(steamTarget.Valid && steamTarget.Target.Contains("359320", StringComparison.Ordinal) &&
                   epicTarget.Valid && epicTarget.IsUri &&
                   goodCustom.Valid && !goodCustom.IsUri &&
                   !badUnc.Valid && !badForwardUnc.Valid && !badExt.Valid &&
                   dryLaunch.Success && bindings.ActivePresetName == "MyHotas",
                "Launcher validation or pre-launch profile switch failed.");

            vault.Dispose();
            vault.Dispose(); // Double-dispose safety

            // 2. GitHub Releases Auto-Updater: notes parser, URL sanitization, SHA-256 + PE MZ download verification
            byte[] fakeInstallerBytes = new byte[128];
            fakeInstallerBytes[0] = 0x4D; // 'M'
            fakeInstallerBytes[1] = 0x5A; // 'Z'
            for (int i = 2; i < fakeInstallerBytes.Length; i++)
                fakeInstallerBytes[i] = (byte)(i * 7);
            string expectedSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fakeInstallerBytes));

            string releaseJson = JsonSerializer.Serialize(new
            {
                tag_name = "v0.9.0",
                name = "HUDnopy v0.9.0 — Galactic Update",
                html_url = "https://github.com/AlonsoLP/HUDnopy/releases/tag/v0.9.0",
                published_at = "2026-12-06T20:00:00Z",
                body = "### Highlights\n- Added Binds Vault\n- Added Health Mini-Strip",
                assets = new[]
                {
                    new
                    {
                        name = "HUDnopy-Setup-v0.9.0.exe",
                        browser_download_url = "https://github.com/AlonsoLP/HUDnopy/releases/download/v0.9.0/HUDnopy-Setup-v0.9.0.exe",
                        size = fakeInstallerBytes.Length,
                        digest = $"sha256:{expectedSha}"
                    }
                }
            });

            using (var relDoc = JsonDocument.Parse(releaseJson))
            {
                var parsed = UpdateCheckService.ParseReleaseJson(relDoc.RootElement, "0.8.0");
                Assert(parsed.Success && parsed.UpdateAvailable &&
                       parsed.LatestVersion == "0.9.0" &&
                       parsed.ReleaseNotes.Contains("Added Binds Vault", StringComparison.Ordinal) &&
                       parsed.InstallerAssetName == "HUDnopy-Setup-v0.9.0.exe" &&
                       parsed.InstallerSha256 == expectedSha,
                    $"ParseReleaseJson mismatch: {parsed}");

                Assert(UpdateCheckService.SanitizeInstallerAssetUrl(parsed.InstallerDownloadUrl) == parsed.InstallerDownloadUrl &&
                       string.IsNullOrEmpty(UpdateCheckService.SanitizeInstallerAssetUrl("https://evil.example.com/AlonsoLP/HUDnopy/releases/download/v0.9.0/app.exe")) &&
                       string.IsNullOrEmpty(UpdateCheckService.SanitizeInstallerAssetUrl("https://github.com/AlonsoLP/HUDnopy/releases/download/v0.9.0/readme.txt")) &&
                       UpdateCheckService.IsAllowedDownloadRedirectHost(new Uri("https://objects.githubusercontent.com/file.exe")) &&
                       !UpdateCheckService.IsAllowedDownloadRedirectHost(new Uri("https://untrusted.example.com/file.exe")) &&
                       UpdateCheckService.SanitizeReleaseUrl("https://github.com/AlonsoLP/HUDnopy/releases/download/v0.9.0/HUDnopy-Setup-v0.9.0.exe") == "https://github.com/AlonsoLP/HUDnopy/releases/latest",
                    "Installer URL or redirect allowlist validation failed.");

                using var okHandler = new DelegateHttpMessageHandler((req, _) =>
                {
                    if (req.RequestUri!.Host == "github.com")
                    {
                        var redir = new HttpResponseMessage(HttpStatusCode.Found);
                        redir.Headers.Location = new Uri("https://objects.githubusercontent.com/github-production-release-asset/HUDnopy-Setup-v0.9.0.exe");
                        return Task.FromResult(redir);
                    }
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(fakeInstallerBytes)
                    });
                });

                var dlOk = await UpdateCheckService.DownloadInstallerAsync(parsed, updatesDir, customHandler: okHandler);
                Assert(dlOk.Success && File.Exists(dlOk.LocalFilePath) &&
                       string.Equals(dlOk.Sha256, expectedSha, StringComparison.OrdinalIgnoreCase),
                    $"Expected verified installer download to succeed: {dlOk.Message}");

                var dryInstall = UpdateCheckService.LaunchDownloadedInstaller(dlOk.LocalFilePath, updatesDir, dryRun: true);
                var badDirLaunch = UpdateCheckService.LaunchDownloadedInstaller(dlOk.LocalFilePath, Path.Combine(tempDir, "UnrelatedDir"), dryRun: true);
                Assert(dryInstall.Success && !badDirLaunch.Success,
                    "LaunchDownloadedInstaller path containment check failed.");

                // Fail-closed on SHA-256 mismatch
                var tamperedMeta = parsed with { InstallerSha256 = new string('A', 64) };
                var dlFail = await UpdateCheckService.DownloadInstallerAsync(tamperedMeta, updatesDir, customHandler: okHandler);
                Assert(!dlFail.Success && !File.Exists(dlFail.LocalFilePath + ".partial"),
                    "SHA-256 mismatch must fail closed and delete partial file.");
            }

            // 3. Process & Network Health Monitor: opt-in isolation, CPU math, classification & REST routes
            int probeCalls = 0;
            int mockedLatency = 42;
            using var health = new SystemHealthMonitorService(cfg, _ =>
            {
                Interlocked.Increment(ref probeCalls);
                int ms = Volatile.Read(ref mockedLatency);
                return Task.FromResult<int?>(ms < 0 ? null : ms);
            });

            var offSnap = await health.SampleNowAsync(forceNetworkProbe: false);
            var forcedOffSnap = await health.SampleNowAsync(forceNetworkProbe: true);
            Assert(!offSnap.Enabled && !forcedOffSnap.Enabled && !forcedOffSnap.GameRunning && probeCalls == 0,
                "Disabled SystemHealthMonitorService must stay idle with 0 network probes even when forceNetworkProbe=true.");

            Assert(Math.Abs(SystemHealthMonitorService.ComputeCpuPercent(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10), 4) - 5.0) < 0.01 &&
                   SystemHealthMonitorService.ClassifyNetworkStatus(false, 20) == "off" &&
                   SystemHealthMonitorService.ClassifyNetworkStatus(true, 42) == "ok" &&
                   SystemHealthMonitorService.ClassifyNetworkStatus(true, 180) == "warn" &&
                   SystemHealthMonitorService.ClassifyNetworkStatus(true, 320) == "degraded" &&
                   SystemHealthMonitorService.ClassifyNetworkStatus(true, null) == "offline",
                "Health monitor CPU math or latency classification mismatch.");

            cfg.Current.EnableHealthMiniStrip = true;
            cfg.Current.EnableFrontierLatencyProbe = false;
            health.RefreshConfig();
            var localOnlySnap = await health.SampleNowAsync(forceNetworkProbe: false);
            Assert(localOnlySnap.Enabled && !localOnlySnap.NetworkProbeEnabled && probeCalls == 0 &&
                   localOnlySnap.SummaryText.Contains("Ping OFF", StringComparison.Ordinal),
                $"Local-only health strip must perform 0 network probes (probes={probeCalls}, summary='{localOnlySnap.SummaryText}').");

            cfg.Current.EnableFrontierLatencyProbe = true;
            health.RefreshConfig();
            var withPingSnap = await health.SampleNowAsync(forceNetworkProbe: true);
            Assert(probeCalls == 1 && withPingSnap.FrontierLatencyMs == 42 && withPingSnap.NetworkStatus == "ok" &&
                   withPingSnap.SummaryText.Contains("42 ms", StringComparison.Ordinal),
                $"Expected mocked latency 42 ms -> ok, got {withPingSnap}.");

            // 4. Kestrel REST endpoints for /api/system/health, /api/system/health/sample, /api/binds/vault, /api/binds/backup
            using var vault2 = new BindsProfileLauncherService(cfg, bindings, vaultDir);
            using (var lease = await SharedRestWebHost.LeaseAsync(s =>
            {
                s.BindsLauncher = vault2;
                s.SystemHealth = health;
            }))
            {
                string hJson = await lease.Http.GetStringAsync($"{lease.BaseUrl}/api/system/health");
                string bJson = await lease.Http.GetStringAsync($"{lease.BaseUrl}/api/binds/vault");
                Assert(hJson.Contains("42 ms", StringComparison.Ordinal) && bJson.Contains("hotas-desk", StringComparison.Ordinal),
                    $"Category 13 REST GET mismatch: health={hJson}, vault={bJson}");

                Volatile.Write(ref mockedLatency, 290);
                using var postSample = new HttpRequestMessage(HttpMethod.Post, $"{lease.BaseUrl}/api/system/health/sample")
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
                postSample.Headers.Add("Origin", lease.BaseUrl);
                using var sampleRes = await lease.Http.SendAsync(postSample);
                string sampleBody = await sampleRes.Content.ReadAsStringAsync();
                Assert(sampleRes.StatusCode == HttpStatusCode.OK && sampleBody.Contains("degraded", StringComparison.Ordinal),
                    $"POST /api/system/health/sample failed: {sampleRes.StatusCode} {sampleBody}");
            }

            health.Dispose();
            health.Dispose(); // Double-dispose safety
        }
    }

    private static async Task TestV080MultiCmdrFieldNotesGalnetSoundboardAndCheatsheetAsync()
    {
        using var tempScope = new TempTestDir("cat17");
        string tempDir = tempScope.Path;
        string journalDir = tempScope.Combine("Journals");
        Directory.CreateDirectory(journalDir);
        string cfgPath = tempScope.Combine("config.json");

        {
            // Write two isolated commander journal files on disk
            string j1 = Path.Combine(journalDir, "Journal.2026-12-01T100000.01.log");
            string j2 = Path.Combine(journalDir, "Journal.2026-12-02T100000.01.log");

            File.WriteAllLines(j1, new[]
            {
                """{"timestamp":"2026-12-01T10:00:00Z","event":"Fileheader","part":1,"language":"English/UK"}""",
                """{"timestamp":"2026-12-01T10:00:01Z","event":"Commander","FID":"F1111111","Name":"Alpha"}""",
                """{"timestamp":"2026-12-01T10:00:02Z","event":"LoadGame","FID":"F1111111","Commander":"Alpha","Ship":"Mandalay","Ship_Localised":"Mandalay"}""",
                """{"timestamp":"2026-12-01T10:00:05Z","event":"CarrierStats","CarrierID":111,"Callsign":"ALP-01","Name":"Alpha Carrier","FuelLevel":500,"SpaceUsage":{"TotalCapacity":25000,"FreeSpace":20000},"Finance":{"CarrierBalance":100000000,"ReserveBalance":0,"AvailableBalance":100000000}}""",
                """{"timestamp":"2026-12-01T10:05:00Z","event":"FSDJump","StarSystem":"Beagle Point","StarPos":[-1111.5,0.0,65279.0],"JumpDist":42.5}"""
            });
            File.SetLastWriteTimeUtc(j1, DateTime.UtcNow.AddDays(-1));

            File.WriteAllLines(j2, new[]
            {
                """{"timestamp":"2026-12-02T10:00:00Z","event":"Fileheader","part":1,"language":"English/UK"}""",
                """{"timestamp":"2026-12-02T10:00:01Z","event":"Commander","FID":"F2222222","Name":"Beta"}""",
                """{"timestamp":"2026-12-02T10:00:02Z","event":"LoadGame","FID":"F2222222","Commander":"Beta","Ship":"CobraMkV","Ship_Localised":"Cobra Mk V"}""",
                """{"timestamp":"2026-12-02T10:01:00Z","event":"FSDJump","StarSystem":"Sol","StarPos":[0.0,0.0,0.0],"JumpDist":12.0}"""
            });
            File.SetLastWriteTimeUtc(j2, DateTime.UtcNow);

            var cfg = new ConfigService(cfgPath);
            cfg.Current.JournalFolderPath = journalDir;
            cfg.Current.EnableAiCopilot = true;
            cfg.Current.AiActiveProvider = "gemini";
            cfg.Current.AiGeminiApiKey = "stub-key";
            cfg.Current.AiSpeakReplies = false;
            cfg.Current.AutoSwitchCommanderProfile = true;
            cfg.Current.EnableCockpitSoundboard = true;
            cfg.Current.CockpitSoundboardGainPercent = 0; // Silent cue event testing

            var hub = new GameEventHub();
            var bindings = new BindingsService(cfg);
            using var inputSim = new InputSimulatorService(bindings, cfg);
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub, autoStart: false);

            // Startup carrier restore on j2 (F2222222) MUST NOT bleed Alpha's ALP-01 carrier!
            watcher.RefreshStateForTest();
            Assert(watcher.State?.CommanderFid == "F2222222" &&
                   !string.Equals(watcher.State?.Carrier?.Callsign, "ALP-01", StringComparison.Ordinal),
                $"Startup restore bled Alpha carrier into Beta state: fid={watcher.State?.CommanderFid}, callsign={watcher.State?.Carrier?.Callsign}");

            using var cmdrSvc = new CommanderProfileService(cfg, watcher, hub);
            using var smugglingRareSvc = new SmugglingAndRareGoodsService(watcher, hub, cfg);
            using var fieldNotesSvc = new FieldNotesService(cfg, watcher);

            cmdrSvc.ActiveCommanderChanged += (_, dir, init) =>
            {
                fieldNotesSvc.SwitchCommanderDirectory(dir, init);
                smugglingRareSvc.SwitchCommanderDirectory(dir, init);
            };

            var scanned = cmdrSvc.ScanJournalFolder();
            Assert(scanned.DiscoveredCount == 2 &&
                   scanned.Profiles.Any(p => p.Fid == "F1111111" && p.CommanderName == "Alpha") &&
                   scanned.Profiles.Any(p => p.Fid == "F2222222" && p.CommanderName == "Beta"),
                $"Expected 2 FIDs discovered, got {scanned.DiscoveredCount}");

            // Switch to F1111111 (Alpha) and populate state
            Assert(cmdrSvc.SwitchCommander("F1111111").Ok, "SwitchCommander(F1111111) failed.");
            lock (ConfigService.StateSyncRoot)
            {
                cfg.Current.MaterialWishlist["Polonium"] = 25;
                cfg.Current.SystemNotes["Beagle Point"] = "Expedition end";
            }
            fieldNotesSvc.AddNote("Alpha surface pin");
            watcher.InjectReplayFrame("Journal", """{"timestamp":"2026-12-06T22:00:00Z","event":"Location","StarSystem":"Lave","StarPos":[0,0,0]}""");
            using (var locDoc = JsonDocument.Parse("""{"event":"Location","StarSystem":"Lave","StarPos":[0,0,0]}"""))
                hub.Publish(new GameJournalEvent("Location", DateTimeOffset.UtcNow, locDoc.RootElement.Clone(), IsHistorical: false));
            using (var buyDoc = JsonDocument.Parse("""{"event":"MarketBuy","Type":"lavianbrandy","Count":6,"BuyPrice":3500}"""))
                hub.Publish(new GameJournalEvent("MarketBuy", DateTimeOffset.UtcNow, buyDoc.RootElement.Clone(), IsHistorical: false));

            Assert(fieldNotesSvc.CurrentSnapshot.TotalCount == 1 && smugglingRareSvc.CurrentRareGoodsSnapshot.ActiveLots == 1,
                "Alpha should have 1 field note and 1 rare lot before switching.");

            // Switch to F2222222 (Beta) -> zero leakage!
            Assert(cmdrSvc.SwitchCommander("F2222222").Ok, "SwitchCommander(F2222222) failed.");
            Assert(cfg.Current.MaterialWishlist.Count == 0 &&
                   cfg.Current.SystemNotes.Count == 0 &&
                   fieldNotesSvc.CurrentSnapshot.TotalCount == 0 &&
                   smugglingRareSvc.CurrentRareGoodsSnapshot.ActiveLots == 0,
                "CMDR Beta received leaked wishlist, notes, field notes, or rare goods from Alpha!");

            // Switch back to F1111111 (Alpha) -> full restoration!
            Assert(cmdrSvc.SwitchCommander("F1111111").Ok, "SwitchCommander back to F1111111 failed.");
            Assert(cfg.Current.MaterialWishlist.TryGetValue("Polonium", out int polo) && polo == 25 &&
                   cfg.Current.SystemNotes.TryGetValue("Beagle Point", out var bpNote) && bpNote == "Expedition end" &&
                   fieldNotesSvc.CurrentSnapshot.TotalCount == 1 &&
                   smugglingRareSvc.CurrentRareGoodsSnapshot.ActiveLots == 1,
                "Alpha state was not fully restored after switching back!");

            // Verify ExpeditionAnalyticsService FID isolation on trophies
            var betaTrophies = await ExpeditionAnalyticsService.AnalyzeTrophiesAndHeatmapAsync(journalDir, commanderFidFilter: "F2222222");
            var alphaTrophies = await ExpeditionAnalyticsService.AnalyzeTrophiesAndHeatmapAsync(journalDir, commanderFidFilter: "F1111111");
            Assert(betaTrophies.Trophies.All(t => !t.LocationDisplay.Contains("Beagle Point", StringComparison.OrdinalIgnoreCase)) &&
                   alphaTrophies.Trophies.Any(t => t.LocationDisplay.Contains("Beagle Point", StringComparison.OrdinalIgnoreCase)),
                "ExpeditionAnalyticsService FID filter did not isolate Beagle Point trophy cleanly.");

            // Verify Windows reserved device names are rejected by SanitizeFid & IsReplay does not switch commander
            Assert(CommanderProfileService.SanitizeFid("CON") == "" &&
                   CommanderProfileService.SanitizeFid("NUL") == "" &&
                   CommanderProfileService.SanitizeFid("com1") == "" &&
                   CommanderProfileService.SanitizeFid("LPT9") == "" &&
                   CommanderProfileService.SanitizeFid("f1111111") == "F1111111",
                "SanitizeFid must reject Windows reserved device names while normalizing valid FIDs.");

            using (var replayLoadDoc = JsonDocument.Parse("""{"event":"LoadGame","FID":"F9999999","Commander":"ReplayGhost","Ship":"SideWinder"}"""))
            {
                hub.Publish(new GameJournalEvent(
                    "LoadGame",
                    DateTimeOffset.UtcNow,
                    replayLoadDoc.RootElement.Clone(),
                    IsHistorical: false,
                    IsReplay: true));
            }
            Assert(cmdrSvc.ActiveFid == "F1111111",
                $"IsReplay LoadGame event must never switch active commander (ActiveFid={cmdrSvc.ActiveFid}).");

            // 2. Voice-to-Pin Field Notes (with Status Lat/Lon) & Zero-LLM COVAS
            watcher.InjectReplayFrame("Journal", """{"timestamp":"2026-12-06T22:10:00Z","event":"Location","StarSystem":"Sol","StarPos":[0,0,0],"Body":"Earth"}""");
            watcher.InjectReplayFrame("Status", """{"timestamp":"2026-12-06T22:10:01Z","event":"Status","Flags":2097152,"Flags2":0,"Latitude":12.5,"Longitude":-45.25,"Altitude":200,"Heading":90,"PlanetRadius":6371000}""");

            using var galpedia = new GalpediaService(null, Path.Combine(tempDir, "galpedia.json"));
            using var galnetSvc = new GalnetService();
            galnetSvc.SetArticlesForTest(new[]
            {
                new GalnetArticle("1", "06 DEC 3312", "Article One", "Body one."),
                new GalnetArticle("2", "05 DEC 3312", "Article Two", "Body two.")
            });
            using var galnetPlayer = new GalnetVoiceReaderService(galnetSvc, null);

            var stubAi = new StubAiProviderClient();
            using var fx = new TestAiQueryFixture(cfg, galpedia, stubAi);
            fx.Ai.CommanderProfiles = cmdrSvc;
            fx.Ai.FieldNotes = fieldNotesSvc;
            fx.Ai.GalnetPlayer = galnetPlayer;

            var (okPin, repPin) = await fx.Ai.AskAsync("save note: epic canyon for screenshots", speakOverride: false);
            var (okFarm, repFarm) = await fx.Ai.AskAsync("how to farm Polonium", speakOverride: false);
            var (okCmdr, repCmdr) = await fx.Ai.AskAsync("active commander", speakOverride: false);
            var (okReadGal, _) = await fx.Ai.AskAsync("read galnet", speakOverride: false);
            var (okNextGal, _) = await fx.Ai.AskAsync("next galnet", speakOverride: false);

            Assert(okPin && repPin.Contains("12.50", StringComparison.Ordinal) &&
                   okFarm && repFarm.Contains("HIP 36601", StringComparison.Ordinal) &&
                   okCmdr && repCmdr.Contains("F1111111", StringComparison.Ordinal) &&
                   okReadGal && okNextGal && galnetPlayer.CurrentSnapshot.CurrentIndex == 1 &&
                   stubAi.TextCalls.Count == 0,
                $"Zero-LLM Cat 17 intents failed or called LLM (calls={stubAi.TextCalls.Count}): pin='{repPin}', farm='{repFarm}'");

            galnetPlayer.Previous();
            Assert(galnetPlayer.CurrentSnapshot.CurrentIndex == 0 && galnetPlayer.CurrentSnapshot.IsPlaying, "GalnetPlayer Previous() mismatch.");
            galnetPlayer.TogglePause();
            Assert(galnetPlayer.CurrentSnapshot.IsPaused && !galnetPlayer.CurrentSnapshot.IsPlaying, "GalnetPlayer TogglePause() mismatch.");
            galnetPlayer.Stop();
            Assert(!galnetPlayer.CurrentSnapshot.IsPlaying && !galnetPlayer.CurrentSnapshot.IsPaused, "GalnetPlayer Stop() mismatch.");

            // Empty articles reset playing/paused state cleanly
            galnetPlayer.Play(0);
            Assert(galnetPlayer.CurrentSnapshot.IsPlaying, "GalnetPlayer Play(0) should enter Playing state.");
            galnetSvc.SetArticlesForTest(Array.Empty<GalnetArticle>());
            Assert(!galnetPlayer.CurrentSnapshot.IsPlaying && !galnetPlayer.CurrentSnapshot.IsPaused && galnetPlayer.CurrentSnapshot.TotalArticles == 0,
                "Clearing GalNet articles must reset GalnetVoiceReaderService playback state.");
            galnetSvc.SetArticlesForTest(new[]
            {
                new GalnetArticle("1", "06 DEC 3312", "Article One", "Body one."),
                new GalnetArticle("2", "05 DEC 3312", "Article Two", "Body two.")
            });

            // 3. Cockpit Acoustic Soundboard cues (replay suppression + live cue trigger)
            using var soundboard = new TelemetrySoundboardService(cfg, watcher, hub, null);
            var cues = new List<string>();
            soundboard.CuePlayed += c => cues.Add(c);

            watcher.SetReplayMode(true);
            watcher.InjectReplayFrame("Status", """{"timestamp":"2026-12-06T22:10:02Z","event":"Status","Flags":1,"Flags2":0,"Fuel":{"FuelMain":32.0,"FuelReservoir":0.5},"Health":0.20}""");
            watcher.SetReplayMode(false);
            Assert(cues.Count == 0, $"Replay telemetry must not fire soundboard cues (got [{string.Join(", ", cues)}]).");

            using (var elwDoc = JsonDocument.Parse("""{"event":"Scan","BodyName":"Sol 3","PlanetClass":"Earthlike body"}"""))
                hub.Publish(new GameJournalEvent("Scan", DateTimeOffset.UtcNow, elwDoc.RootElement.Clone(), IsHistorical: false));
            using (var dockDoc = JsonDocument.Parse("""{"event":"DockingGranted","StationName":"Abraham Lincoln"}"""))
                hub.Publish(new GameJournalEvent("DockingGranted", DateTimeOffset.UtcNow, dockDoc.RootElement.Clone(), IsHistorical: false));
            Assert(soundboard.PreviewCue("hull_critical_30") &&
                   cues.Contains("high_value_scan") &&
                   cues.Contains("docking_granted") &&
                   cues.Contains("hull_critical_30"),
                $"Soundboard cues missing: [{string.Join(", ", cues)}]");

            // 4. Material Cheatsheet catalog + Kestrel REST routes + Double Dispose
            Assert(MaterialFarmingCatalog.Search("Imperial Shielding").Any(e => e.ReferenceSystem == "Achenar"),
                "Cheatsheet search mismatch for Imperial Shielding.");

            using (var lease = await SharedRestWebHost.LeaseAsync(s =>
            {
                s.CommanderProfiles = cmdrSvc;
                s.FieldNotes = fieldNotesSvc;
                s.GalnetPlayer = galnetPlayer;
                s.CockpitSoundboard = soundboard;
            }))
            {
                string cmdrJson = await lease.Http.GetStringAsync($"{lease.BaseUrl}/api/commanders");
                string notesJson = await lease.Http.GetStringAsync($"{lease.BaseUrl}/api/field-notes");
                string farmJson = await lease.Http.GetStringAsync($"{lease.BaseUrl}/api/materials/cheatsheet?q=Polonium");

                Assert(cmdrJson.Contains("F1111111", StringComparison.Ordinal) &&
                       notesJson.Contains("epic canyon", StringComparison.Ordinal) &&
                       farmJson.Contains("HIP 36601", StringComparison.Ordinal),
                    "Web Cat 17 GET routes returned unexpected JSON.");
            }

            cmdrSvc.Dispose();
            cmdrSvc.Dispose();
            galnetPlayer.Dispose();
            galnetPlayer.Dispose();
            Assert(!galnetPlayer.Play().Ok &&
                   !galnetPlayer.Next().Ok &&
                   !galnetPlayer.Previous().Ok &&
                   !galnetPlayer.TogglePause().Ok &&
                   !galnetPlayer.Stop().Ok,
                "Disposed GalnetVoiceReaderService must reject playback controls cleanly.");
            soundboard.Dispose();
            soundboard.Dispose();
        }
    }
}
