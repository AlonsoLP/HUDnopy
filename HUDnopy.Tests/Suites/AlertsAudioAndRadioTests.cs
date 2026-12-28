// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Tests/Suites/AlertsAudioAndRadioTests.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Regression tests for AlertService rules, Exobiology predictor insights,
//              Control Deck, Offline Whisper STT, NAudio mixer/DSP, Cockpit Radio, and Block B.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using HUDnopy.Localization;
using HUDnopy.Models;
using HUDnopy.Services;
using NAudio.Wave;
using Whisper.net.LibraryLoader;

namespace HUDnopy.Tests;

internal static partial class Program
{
    private static void TestAlertsAndExobiology()
    {
        // 1. ExobiologyPredictor species distance & valuation
        Assert(ExobiologyPredictor.GetRequiredDistanceMeters("Stratum Tectonicas") == 500,
            "Expected Stratum Tectonicas distance = 500 m.");
        Assert(ExobiologyPredictor.GetRequiredDistanceMeters("Bacterium Aurasus") == 500,
            "Expected Bacterium distance = 500 m.");
        long baseVal = ExobiologyPredictor.EstimateSpeciesCredits("Stratum Tectonicas", firstFootfall: false);
        long ffVal = ExobiologyPredictor.EstimateSpeciesCredits("Stratum Tectonicas", firstFootfall: true);
        Assert(baseVal > 0 && ffVal == baseVal * 5, $"Expected 5x First Footfall multiplier, got base={baseVal}, ff={ffVal}.");

        // 2. AlertService fuel low -> critical escalation & DismissAllActiveAlerts
        using var tempScope = new TempTestDir("alert");
        {
            var cfgSvc = CreateIsolatedConfig(tempScope.Path);
            var bindings = new BindingsService(cfgSvc);
            using var inputSim = new InputSimulatorService(bindings, cfgSvc);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfgSvc, inputSim, hub, autoStart: false);
            using var alerts = new AlertService(cfgSvc, watcher, hub);

            // Publish a live critical journal alert (UnderAttack + HullDamage) and verify alert creation & dismissal
            using var dmgDoc = JsonDocument.Parse("""{"timestamp":"2026-11-22T00:00:02Z","event":"HullDamage","Health":0.25,"PlayerPilot":true,"Fighter":false}""");
            hub.Publish(new GameJournalEvent("HullDamage", DateTimeOffset.UtcNow, dmgDoc.RootElement.Clone(), IsHistorical: false));
            using var atkDoc = JsonDocument.Parse("""{"timestamp":"2026-11-22T00:00:03Z","event":"UnderAttack","Target":"You"}""");
            hub.Publish(new GameJournalEvent("UnderAttack", DateTimeOffset.UtcNow, atkDoc.RootElement.Clone(), IsHistorical: false));

            Assert(alerts.Alerts.Count > 0, "Expected at least one recorded alert after live HullDamage/UnderAttack events.");
            alerts.DismissAllActiveAlerts();
            Assert(alerts.ActiveAlerts.Count == 0,
                $"Expected all active alerts dismissed, got remaining={alerts.ActiveAlerts.Count}.");

            // 3. Verify all 43 newly exposed/added native alerts, speech previews, and threshold defaults across all 6 languages
            string[] newAlertIds = [
                "odyssey-vitals", "cargo-full", "fuel-scoop-full", "exobio-sample-ready", "fsd-health-low",
                "high-gravity", "sco-warning", "module-damage", "under-attack", "ship-scanned",
                "wanted-target", "route-fuel", "limpets-reminder", "mining-prospect", "wishlist-material",
                "silent-running", "flight-assist-off", "heat-damage", "carrier-tritium-low",
                "shields-restored", "fighter-srv-damage", "target-shields-down",
                "scoopable-star", "high-value-body", "docking-pad", "docking-denied", "route-complete", "jet-cone-boost",
                "material-full", "community-goal-update", "player-message",
                "emergency-drop", "afmu-repairs", "odyssey-temp-warn",
                "mission-redirected", "hostile-system", "rank-promotion",
                "first-discovery", "mining-hotspot", "carrier-jump-countdown",
                "transfer-complete", "synthesis-complete", "passenger-alert",
                "thargoid-contact", "notoriety-increase", "combat-gear-reminder",
                "supercruise-assist-off", "surface-touchdown", "odyssey-combat-alert",
                "external-service-error", "galnet-news"
            ];
            Assert(cfgSvc.Current.CargoFullThresholdPercent is >= 50 and <= 100, "CargoFullThresholdPercent out of range.");
            Assert(cfgSvc.Current.FsdHealthThresholdPercent is >= 20 and <= 95, "FsdHealthThresholdPercent out of range.");
            Assert(cfgSvc.Current.HighGravityThresholdG is >= 0.5 and <= 5.0, "HighGravityThresholdG out of range.");
            Assert(cfgSvc.Current.AlertToastDurationSeconds is >= 3 and <= 15, "AlertToastDurationSeconds out of range.");
            foreach (string lang in LanguageCatalog.Languages)
            {
                var defs = AlertDefinitions.ForLanguage(lang);
                foreach (string id in newAlertIds)
                {
                    var def = defs.FirstOrDefault(d => d.Id == id);
                    Assert(def is not null, $"Missing alert definition '{id}' in {lang}.");
                    string preview = AlertSpeechTranslations.FormatPreview(def!, cfgSvc.Current, lang);
                    Assert(!string.IsNullOrWhiteSpace(preview), $"Empty speech preview for '{id}' in {lang}.");
                }
            }
        }
    }

    private static void TestV050OverlayPwaDeckWhisperRadio()
    {
        // 1. PWA assets integrity (manifest.json, sw.js, icon.svg)
        string webRoot = Path.Combine(FindRepoRoot(), "Web");
        string manifestPath = Path.Combine(webRoot, "manifest.json");
        string swPath = Path.Combine(webRoot, "sw.js");
        string iconPath = Path.Combine(webRoot, "icon.svg");
        Assert(File.Exists(manifestPath) && File.Exists(swPath) && File.Exists(iconPath),
            "PWA assets (manifest.json, sw.js, icon.svg) must exist in Web/.");
        using (var doc = JsonDocument.Parse(File.ReadAllText(manifestPath)))
        {
            Assert(doc.RootElement.GetProperty("display").GetString() == "standalone", "PWA manifest must set display=standalone.");
            Assert(doc.RootElement.GetProperty("icons").GetArrayLength() >= 1, "PWA manifest must define at least one icon.");
        }
        string swText = File.ReadAllText(swPath);
        string swCodeOnly = System.Text.RegularExpressions.Regex.Replace(swText, @"//.*$|/\*[\s\S]*?\*/", "", System.Text.RegularExpressions.RegexOptions.Multiline);
        Assert(swCodeOnly.Contains("SHELL_ASSETS = ['/icon.svg', '/icon-192.png', '/icon-512.png', '/apple-touch-icon.png']", StringComparison.Ordinal) &&
               swCodeOnly.Contains("if (!STATIC_CACHEABLE.has(p))", StringComparison.Ordinal),
            "PWA service worker must allowlist only static icon assets and pass through /ws, /api/, HTML/CSS/JS.");

        // 2. AppConfig v0.5.0 defaults & DeckTabs round-trip
        var cfg = new AppConfig();
        Assert(cfg.OverlayClickThrough && cfg.OverlayOpacity is > 0.25 and <= 1.0, "Invalid default overlay config.");
        Assert(cfg.AiSttEngine == "auto" && cfg.WhisperModelId == "tiny", "Whisper STT must default to opt-in 'auto' mode.");
        Assert(cfg.RadioAutoDuckEnabled && cfg.RadioVolumePercent is >= 0 and <= 100, "Invalid default radio config.");
        cfg.DeckTabs.Add(new DeckTabDefinition
        {
            Id = "flight",
            Name = "Flight",
            Buttons =
            [
                new CustomDeckButtonItem { Label = "Landing Gear", Icon = "🛬", ActionId = "LandingGearToggle", Order = 1, IsVisible = true },
                new CustomDeckButtonItem { Label = "Cargo Scoop", Icon = "📦", ActionId = "ToggleCargoScoop", Order = 0, IsVisible = true }
            ]
        });
        string cfgJson = JsonSerializer.Serialize(cfg, AppConfigJsonContext.Default.AppConfig);
        var roundTrip = JsonSerializer.Deserialize(cfgJson, AppConfigJsonContext.Default.AppConfig);
        Assert(roundTrip is not null && roundTrip.DeckTabs.Count == 1 && roundTrip.DeckTabs[0].Buttons.Count == 2, "DeckTabs failed JSON round-trip.");
        Assert(roundTrip!.DeckTabs[0].Buttons.OrderBy(b => b.Order).First().ActionId == "ToggleCargoScoop", "DeckTabs button ordering failed.");

        // 2b. DeckLayoutService: ★ FAVORITES tab first, 0.5x-4.0x scale clamping, live active state, auto-context & JSON export/import
        var sampleTabs = new List<DeckTabDefinition>
        {
            new()
            {
                Id = "flight", Name = "Vuelo", Icon = "🚀", AutoContext = "landing", Order = 0, IsVisible = true,
                Buttons = new List<CustomDeckButtonItem>
                {
                    new() { Id = "b1", Label = "Tren", Icon = "🛬", ActionId = "LandingGearToggle", IsFavorite = true, RequireConfirmation = false, SizeScale = 2.5, Order = 0 },
                    new() { Id = "b2", Label = "Eject", Icon = "💣", ActionId = "EjectAllCargo", IsFavorite = false, RequireConfirmation = true, SizeScale = 9.0, Order = 1 }
                }
            }
        };
        string exportedDeck = DeckLayoutService.ExportTabsJson(sampleTabs);
        Assert(DeckLayoutService.TryImportTabsJson(exportedDeck, out var importedTabs, out string importErr), $"Deck import failed: {importErr}");
        Assert(importedTabs.Count == 1 && Math.Abs(importedTabs[0].Buttons[1].SizeScale - 4.0) < 0.01, "SizeScale must clamp to max 4.0x on import.");
        var fakeShip = new ShipState { RawFlags = (uint)EliteStatusFlags.LandingGearDown };
        Assert(DeckLayoutService.EvaluateLiveActiveState("LandingGearToggle", fakeShip), "Expected LandingGearToggle active when LandingGearDown.");
        using var radioScope = new TempTestDir("v050_radio");
        string radioTempDir = radioScope.Path;
        {
            var cfgDeck = new AppConfig { UseCustomDeckLayout = true, DeckTabs = importedTabs, InterfaceLanguage = "es-ES" };
            var bindingsSvc = new BindingsService(new ConfigService(Path.Combine(radioTempDir, "bindings-cfg.json")));
            var resolved = DeckLayoutService.BuildResolvedTabs(cfgDeck, bindingsSvc, fakeShip, "es-ES", hideUnassigned: false);
            Assert(resolved.Count == 2 && resolved[0].IsFavoritesTab && resolved[0].Name == "FAVORITOS",
                $"Expected ★ FAVORITOS tab first, got {resolved.FirstOrDefault()?.Name}");
            Assert(DeckLayoutService.ResolveAutoContextTabId(resolved, fakeShip) == "flight", "Auto-context landing tab resolution failed.");

            // 3. Offline Whisper STT helpers (zero network calls)
            Assert(WhisperSttService.NormalizeWhisperLanguage("es-ES") == "es", "Expected 'es' for es-ES.");
            Assert(WhisperSttService.NormalizeWhisperLanguage("en-GB") == "en", "Expected 'en' for en-GB.");
            Assert(WhisperSttService.SanitizeTranscript(" [BLANK_AUDIO]  Deploy landing gear (music) \n ") == "Deploy landing gear",
                "Whisper transcript sanitizer failed to strip bracketed noise.");
            Assert(WhisperSttService.Catalog.Count >= 2, "Expected tiny and base Whisper models in catalog.");

            // 4. Cockpit Radio stations, URL validation & COVAS auto-ducking math
            Assert(CockpitRadioService.BuiltInStations.Count >= 3, "Expected >= 3 built-in Elite Dangerous radio stations.");
            Assert(CockpitRadioService.IsValidStreamUrl("https://stream.laveradio.com/laveradio.mp3"), "Valid HTTPS stream rejected.");
            Assert(!CockpitRadioService.IsValidStreamUrl("file:///C:/secret.mp3"), "Non-HTTP(S) radio stream URL must be rejected.");
            float normalGain = CockpitRadioService.ComputeEffectiveGain(80, isDucked: false);
            float duckedGain = CockpitRadioService.ComputeEffectiveGain(80, isDucked: true);
            Assert(Math.Abs(normalGain - 0.8f) < 0.001f && Math.Abs(duckedGain - 0.2f) < 0.001f,
                $"Auto-ducking gain mismatch: normal={normalGain}, ducked={duckedGain}");
            Assert(CockpitRadioService.ParseIcyMetadataTitle("StreamTitle='Solar Fields - Discovering';StreamUrl='';") == "Solar Fields - Discovering",
                "ICY StreamTitle parser failed.");
            Assert(CockpitRadioService.NormalizeDspMode("subspace") == "comms" && CockpitRadioService.NormalizeDspMode("cockpit") == "cockpit",
                "DSP mode normalization failed.");
            var radioCfg = new ConfigService(Path.Combine(radioTempDir, "radio-cfg.json"));
            using var radioSvc = new CockpitRadioService(radioCfg);
            Assert(radioSvc.GetFrequencyMhz("sidewinder") == "101.4", "Expected 101.4 MHz for Radio Sidewinder.");
            Assert(radioSvc.GetPresetStations().Count == 6, "Expected 6 quick-access radio presets.");
            radioSvc.SetSleepTimerMinutes(15);
            Assert(radioSvc.GetStatus().SleepTimerRemainingMinutes > 0, "Expected active sleep timer remaining minutes.");
            radioSvc.SetSleepTimerMinutes(0);
            Assert(radioSvc.GetStatus().SleepTimerRemainingMinutes == 0, "Expected cleared sleep timer.");
            var deckVolRes = radioSvc.TryHandleDeckActionAsync("RadioVolumeUp").GetAwaiter().GetResult();
            Assert(deckVolRes.Handled && deckVolRes.Success, "Expected RadioVolumeUp deck action to be handled.");
        }

        // 5. NAudio 3.4 Master Mixer, Voice DSP normalization & Device enumeration
        var mixCfg = new AppConfig { AudioMasterVolumePercent = 50, AudioVoiceVolumePercent = 80, AlertSoundVolumePercent = 60, RadioVolumePercent = 100 };
        Assert(Math.Abs(AudioPlaybackHelper.ComputeChannelGain(mixCfg, "voice") - 0.4f) < 0.001f, "Expected 0.5 * 0.8 = 0.4 voice gain.");
        mixCfg.AudioMasterMuted = true;
        Assert(AudioPlaybackHelper.ComputeChannelGain(mixCfg, "radio") == 0f, "Master mute must zero all channels.");
        Assert(AudioPlaybackHelper.NormalizeVoiceDspMode("helmet") == "eva" && AudioPlaybackHelper.NormalizeVoiceDspMode("ship") == "covas", "Voice DSP mode normalization failed.");
        Assert(AudioPlaybackHelper.GetOutputDevices().Count >= 1, "Expected at least default output device entry.");
    }

    private static async Task TestBlockBAlertsAudioAndRadioHardeningAsync()
    {
        using var tempScope = new TempTestDir("blockb");
        string tempDir = tempScope.Path;
        string cfgPath = tempScope.Combine("config.json");
        {
            var cfg = new ConfigService(cfgPath);
            cfg.Current.JournalFolderPath = tempDir;
            cfg.Current.CaptureUnhandledEvents = false;
            cfg.Current.MaterialWishlist["guardian_powercell"] = 10;
            cfg.Current.AlertPreferences["high-gravity"] = new AlertChannelPreferences { VisualEnabled = true, VisualStyle = "banner" };
            cfg.Current.AlertPreferences["silent-running"] = new AlertChannelPreferences { VisualEnabled = true, VisualStyle = "banner" };
            cfg.Current.AlertPreferences["carrier-tritium-low"] = new AlertChannelPreferences { VisualEnabled = true, VisualStyle = "banner" };
            cfg.Current.AlertPreferences["shields-down"] = new AlertChannelPreferences { VisualEnabled = true, VisualStyle = "banner" };

            // Seed initial game journal (shieldless -> SRV -> main ship with shields)
            string journalPath = Path.Combine(tempDir, "Journal.2026-12-01T190000.01.log");
            File.WriteAllLines(journalPath,
            [
                """{"timestamp":"2026-12-01T19:00:00Z","event":"Fileheader","part":1,"gameversion":"4.0.0","Odyssey":true}""",
                """{"timestamp":"2026-12-01T19:00:01Z","event":"LoadGame","Commander":"BlockBTest","Ship":"Sidewinder","ShipID":10,"Credits":500000,"FuelCapacity":32.0}""",
                """{"timestamp":"2026-12-01T19:00:02Z","event":"Loadout","Ship":"Sidewinder","ShipID":10,"HullHealth":1.0,"CargoCapacity":16,"Modules":[{"Slot":"Slot01_Size2","Item":"int_shieldgenerator_size2_class1","On":true,"Priority":0,"Health":1.0}]}""",
                """{"timestamp":"2026-12-01T19:00:03Z","event":"Materials","Raw":[{"Name":"guardian_powercell","Count":200}],"Manufactured":[],"Encoded":[]}"""
            ]);
            string statusPath = Path.Combine(tempDir, "Status.json");
            uint mainShipShieldsFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.ShieldsUp);
            File.WriteAllText(statusPath,
                $"{{\"timestamp\":\"2026-12-01T19:00:04Z\",\"Flags\":{mainShipShieldsFlags},\"Flags2\":0,\"Fuel\":{{\"FuelMain\":20.0,\"FuelReservoir\":0.5}},\"Balance\":1}}");

            var bindings = new BindingsService(cfg);
            using var inputSim = new InputSimulatorService(bindings, cfg);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub, autoStart: false);
            using var alerts = new AlertService(cfg, watcher, hub);
            watcher.RefreshStateForTest();

            // 1. Real shields drop (true -> false in MainShip) MUST fire shields-down; steady false -> false MUST NOT re-fire
            uint mainShipNoShieldsFlags = (uint)EliteStatusFlags.InMainShip;
            File.WriteAllText(statusPath,
                $"{{\"timestamp\":\"2026-12-01T19:00:05Z\",\"Flags\":{mainShipNoShieldsFlags},\"Flags2\":0,\"Fuel\":{{\"FuelMain\":20.0,\"FuelReservoir\":0.5}},\"Balance\":12}}");
            watcher.RefreshStateForTest();
            Assert(alerts.ActiveAlerts.Any(a => a.AlertId == "shields-down"),
                "Expected shields-down when shields transition true -> false in main ship.");

            // Dismiss shields-down and keep shields down on next poll: must remain suppressed!
            var sdActive = alerts.ActiveAlerts.First(a => a.AlertId == "shields-down");
            Assert(alerts.DismissActiveAlert(sdActive.Id), "DismissActiveAlert must return true.");
            File.WriteAllText(statusPath,
                $"{{\"timestamp\":\"2026-12-01T19:00:06Z\",\"Flags\":{mainShipNoShieldsFlags},\"Flags2\":0,\"Fuel\":{{\"FuelMain\":19.9,\"FuelReservoir\":0.5}},\"Balance\":123}}");
            watcher.RefreshStateForTest();
            Assert(!alerts.ActiveAlerts.Any(a => a.AlertId == "shields-down"),
                "Dismissed shields-down must stay suppressed on steady poll cycles while still down.");

            // 2. Deploying SRV with FuelMain: 0.0 must NOT fire fuel-critical or shields-down
            uint srvFlags = (uint)EliteStatusFlags.InSRV;
            File.WriteAllText(statusPath,
                $"{{\"timestamp\":\"2026-12-01T19:00:07Z\",\"Flags\":{srvFlags},\"Flags2\":0,\"Fuel\":{{\"FuelMain\":0.0,\"FuelReservoir\":0.45}},\"Balance\":1234}}");
            watcher.RefreshStateForTest();
            Assert(!alerts.ActiveAlerts.Any(a => a.AlertId is "fuel-critical" or "shields-down"),
                "Deploying SRV with FuelMain=0.0 must NOT trigger main-ship fuel-critical or shields-down.");

            // 3. Silent Running banner must auto-clear when disabled
            uint silentFlags = (uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.SilentRunning);
            File.WriteAllText(statusPath,
                $"{{\"timestamp\":\"2026-12-01T19:00:08Z\",\"Flags\":{silentFlags},\"Flags2\":0,\"Fuel\":{{\"FuelMain\":20.0,\"FuelReservoir\":0.5}},\"Balance\":12345}}");
            watcher.RefreshStateForTest();
            Assert(alerts.ActiveAlerts.Any(a => a.AlertId == "silent-running"),
                "Silent Running should add active banner when enabled.");
            File.WriteAllText(statusPath,
                $"{{\"timestamp\":\"2026-12-01T19:00:09Z\",\"Flags\":{mainShipShieldsFlags},\"Flags2\":0,\"Fuel\":{{\"FuelMain\":20.0,\"FuelReservoir\":0.5}},\"Balance\":123456}}");
            watcher.RefreshStateForTest();
            Assert(!alerts.ActiveAlerts.Any(a => a.AlertId == "silent-running"),
                "Silent Running active banner must auto-clear when Silent Running ends.");

            // 4. IsScoopableStarClass rejects AeBe and MS while accepting G/K_OrangeGiant
            Assert(!EliteFileWatcherService.IsScoopableStarClass("AeBe") &&
                   !EliteFileWatcherService.IsScoopableStarClass("MS") &&
                   EliteFileWatcherService.IsScoopableStarClass("G") &&
                   EliteFileWatcherService.IsScoopableStarClass("K_OrangeGiant"),
                "IsScoopableStarClass must reject AeBe/MS and accept G/K_OrangeGiant.");

            // 5. Historical journal event must be ignored, while live MaterialCollected / Promotion Soldier / FSSDiscoveryScan BodyCount / wanted-target dedup work
            using (var histDoc = JsonDocument.Parse("""{"timestamp":"2026-12-01T19:00:10Z","event":"UnderAttack","Target":"You"}"""))
                hub.Publish(new GameJournalEvent("UnderAttack", DateTimeOffset.UtcNow, histDoc.RootElement.Clone(), IsHistorical: true));
            Assert(!alerts.Alerts.Any(a => a.AlertId == "under-attack"),
                "AlertService must ignore Journal events marked IsHistorical=true.");

            using (var matDoc = JsonDocument.Parse("""{"timestamp":"2026-12-01T19:00:11Z","event":"MaterialCollected","Category":"Raw","Name":"guardian_powercell","Count":3}"""))
                hub.Publish(new GameJournalEvent("MaterialCollected", DateTimeOffset.UtcNow, matDoc.RootElement.Clone(), IsHistorical: false));
            Assert(alerts.Alerts.Any(a => a.AlertId == "wishlist-material"),
                "MaterialCollected with guardian_powercell must match MaterialWishlist with underscores intact.");

            using (var promDoc = JsonDocument.Parse("""{"timestamp":"2026-12-01T19:00:12Z","event":"Promotion","Soldier":4}"""))
                hub.Publish(new GameJournalEvent("Promotion", DateTimeOffset.UtcNow, promDoc.RootElement.Clone(), IsHistorical: false));
            Assert(alerts.Alerts.Any(a => a.AlertId == "rank-promotion" && a.Message.Contains("Mercenary (4)", StringComparison.Ordinal)),
                "Promotion 'Soldier' must fire rank-promotion as Mercenary.");

            using (var fssDoc = JsonDocument.Parse("""{"timestamp":"2026-12-01T19:00:13Z","event":"FSSDiscoveryScan","BodyCount":24,"NonBodyCount":2}"""))
                hub.Publish(new GameJournalEvent("FSSDiscoveryScan", DateTimeOffset.UtcNow, fssDoc.RootElement.Clone(), IsHistorical: false));
            Assert(alerts.Alerts.Any(a => a.AlertId == "exploration-activity" && a.Message.Contains("24", StringComparison.Ordinal)),
                "FSSDiscoveryScan must read BodyCount=24.");

            // wanted-target dedup on same pilot+ship
            int wantedBefore = alerts.Alerts.Count(a => a.AlertId == "wanted-target");
            using (var tgtDoc = JsonDocument.Parse("""{"timestamp":"2026-12-01T19:00:14Z","event":"ShipTargeted","TargetLocked":true,"Ship":"ferdelance","PilotName":"Red Beard","ScanStage":3,"LegalStatus":"Wanted","Bounty":350000,"HullHealth":90.0}"""))
            {
                hub.Publish(new GameJournalEvent("ShipTargeted", DateTimeOffset.UtcNow, tgtDoc.RootElement.Clone(), IsHistorical: false));
                hub.Publish(new GameJournalEvent("ShipTargeted", DateTimeOffset.UtcNow, tgtDoc.RootElement.Clone(), IsHistorical: false));
            }
            int wantedAfter = alerts.Alerts.Count(a => a.AlertId == "wanted-target");
            Assert(wantedAfter - wantedBefore == 1,
                $"wanted-target must fire once per locked target instead of spamming (fired {wantedAfter - wantedBefore} times).");

            // Galnet news seed + new article trigger & invalid culture resilience
            alerts.NotifyGalnetArticles([new GalnetArticle("g1", "01 DEC 3312", "Seed Article", "Body")]);
            Assert(!alerts.Alerts.Any(a => a.AlertId == "galnet-news"), "First GalNet batch must seed silently.");
            alerts.NotifyGalnetArticles([new GalnetArticle("g2", "01 DEC 3312", "Breaking News", "Body"), new GalnetArticle("g1", "01 DEC 3312", "Seed Article", "Body")]);
            Assert(alerts.Alerts.Any(a => a.AlertId == "galnet-news"), "New unseen GalNet article must raise galnet-news alert.");

            var badCultureSpeech = AlertSpeechTranslations.FormatAlert(
                new AlertNotification("1", "overheating", "Overheating", "Hot", AlertSeverity.Critical, DateTimeOffset.Now)
                { Localization = new AlertLocalization("overheating") },
                "invalid-xx-ZZ");
            Assert(!string.IsNullOrWhiteSpace(badCultureSpeech), "AlertSpeechTranslations must normalize unknown language strings.");

            // 6. CockpitRadio ICY apostrophe regex & DSP NaN/Infinity sanitization
            string parsedTitle = CockpitRadioService.ParseIcyMetadataTitle("StreamTitle='Guns N' Roses - Don't Cry';StreamUrl='';");
            Assert(parsedTitle == "Guns N' Roses - Don't Cry",
                $"ParseIcyMetadataTitle must preserve apostrophes (got '{parsedTitle}').");

            var src = new NaNTestSampleProvider();
            var radioDsp = new CockpitRadioService.RadioDspSampleProvider(src, "cockpit", 1.0f, 0);
            float[] dspBuf = new float[1024];
            radioDsp.Read(dspBuf);
            Assert(dspBuf.All(float.IsFinite), "RadioDspSampleProvider output must remain finite after NaN/Infinity input samples.");
            Assert(radioDsp.GetSpectrumSnapshot().All(float.IsFinite), "RadioDspSampleProvider FFT bands must remain finite.");

            var voiceDsp = new AudioPlaybackHelper.VoiceDspSampleProvider(src, "covas", 1.0f, false);
            float[] vBuf = new float[1024];
            voiceDsp.Read(vBuf);
            Assert(vBuf.All(float.IsFinite), "VoiceDspSampleProvider output must remain finite after NaN/Infinity input samples.");
            Assert(voiceDsp.GetSpectrumSnapshot().All(float.IsFinite), "VoiceDspSampleProvider FFT bands must remain finite.");

            // 7. IDisposable cleanup on AlertSoundService, AlertSpeechService & WhisperSttService
            {
                using var soundSvc = new AlertSoundService(alerts, cfg);
                using var piperSvc = new PiperTtsService();
                using var speechSvc = new AlertSpeechService(alerts, cfg, piperSvc);
                using var whisperSvc = new WhisperSttService();
                soundSvc.Dispose();
                soundSvc.Dispose();
                speechSvc.Dispose();
                speechSvc.Dispose();
            }

            // 8. Phase 3B regressions:
            // (a) Synthesis resets _warnedFullMaterials when material count drops below cap
            File.AppendAllLines(journalPath,
            [
                """{"timestamp":"2026-12-01T19:00:15Z","event":"Materials","Raw":[{"Name":"iron","Count":300}],"Manufactured":[],"Encoded":[]}"""
            ]);
            watcher.RefreshStateForTest();
            using (var matCapDoc1 = JsonDocument.Parse("""{"timestamp":"2026-12-01T19:00:16Z","event":"MaterialCollected","Category":"Raw","Name":"iron","Count":1}"""))
                hub.Publish(new GameJournalEvent("MaterialCollected", DateTimeOffset.UtcNow, matCapDoc1.RootElement.Clone(), IsHistorical: false));
            int matFullBeforeSynth = alerts.Alerts.Count(a => a.AlertId == "material-full");
            Assert(matFullBeforeSynth >= 1, "MaterialCollected at cap for iron (300/300) must raise material-full.");

            File.AppendAllLines(journalPath,
            [
                """{"timestamp":"2026-12-01T19:00:17Z","event":"Materials","Raw":[{"Name":"iron","Count":295}],"Manufactured":[],"Encoded":[]}"""
            ]);
            watcher.RefreshStateForTest();
            using (var synthDoc = JsonDocument.Parse("""{"timestamp":"2026-12-01T19:00:18Z","event":"Synthesis","Name":"SRV Repair"}"""))
                hub.Publish(new GameJournalEvent("Synthesis", DateTimeOffset.UtcNow, synthDoc.RootElement.Clone(), IsHistorical: false));
            Assert(alerts.Alerts.Any(a => a.AlertId == "synthesis-complete"),
                "Synthesis must still raise synthesis-complete notification.");

            File.AppendAllLines(journalPath,
            [
                """{"timestamp":"2026-12-01T19:00:19Z","event":"Materials","Raw":[{"Name":"iron","Count":300}],"Manufactured":[],"Encoded":[]}"""
            ]);
            watcher.RefreshStateForTest();
            using (var matCapDoc2 = JsonDocument.Parse("""{"timestamp":"2026-12-01T19:00:20Z","event":"MaterialCollected","Category":"Raw","Name":"iron","Count":5}"""))
                hub.Publish(new GameJournalEvent("MaterialCollected", DateTimeOffset.UtcNow, matCapDoc2.RootElement.Clone(), IsHistorical: false));
            Assert(alerts.Alerts.Count(a => a.AlertId == "material-full") > matFullBeforeSynth,
                "Synthesis must clear full-material warning cache so refilling to max raises material-full again.");

            // (b) Dismissing a non-condition alert configured as banner must NOT permanently suppress future occurrences
            cfg.Current.AlertPreferences["jump-arrival"] = new AlertChannelPreferences { VisualEnabled = true, VisualStyle = "banner" };
            using (var jump1 = JsonDocument.Parse("""{"timestamp":"2026-12-01T19:00:19Z","event":"FSDJump","StarSystem":"Lave"}"""))
                hub.Publish(new GameJournalEvent("FSDJump", DateTimeOffset.UtcNow, jump1.RootElement.Clone(), IsHistorical: false));
            var jumpBanner = alerts.ActiveAlerts.FirstOrDefault(a => a.AlertId == "jump-arrival");
            Assert(jumpBanner is not null, "Non-condition alert set to banner style must appear in ActiveAlerts.");
            Assert(alerts.DismissActiveAlert(jumpBanner!.Id), "DismissActiveAlert must dismiss non-condition banner.");
            Assert(!alerts.ActiveAlerts.Any(a => a.AlertId == "jump-arrival"), "Dismissed jump-arrival banner must be removed from ActiveAlerts.");
            using (var jump2 = JsonDocument.Parse("""{"timestamp":"2026-12-01T19:00:20Z","event":"FSDJump","StarSystem":"Leesti"}"""))
                hub.Publish(new GameJournalEvent("FSDJump", DateTimeOffset.UtcNow, jump2.RootElement.Clone(), IsHistorical: false));
            Assert(alerts.ActiveAlerts.Any(a => a.AlertId == "jump-arrival"),
                "Dismissing a non-condition banner must NOT permanently suppress subsequent occurrences.");

            // (c) Concurrent telemetry, Journal, and GalNet alerts without race exceptions or deadlocks
            var concurrentTasks = new List<Task>();
            for (int t = 0; t < 4; t++)
            {
                int worker = t;
                concurrentTasks.Add(Task.Run(() =>
                {
                    for (int iter = 0; iter < 25; iter++)
                    {
                        using var jDoc = JsonDocument.Parse($"{{\"timestamp\":\"2026-12-01T19:01:{iter:00}Z\",\"event\":\"FSDJump\",\"StarSystem\":\"Conc_{worker}_{iter}\"}}");
                        hub.Publish(new GameJournalEvent("FSDJump", DateTimeOffset.UtcNow, jDoc.RootElement.Clone(), IsHistorical: false));
                        alerts.NotifyGalnetArticles([new GalnetArticle($"cg_{worker}_{iter}", "01 DEC 3312", $"GalNet {worker}-{iter}", "Body")]);
                        _ = alerts.ActiveAlerts;
                        _ = alerts.Alerts;
                    }
                }));
            }
            await Task.WhenAll(concurrentTasks);

            await TestBlock2RegressionsAsync();
        }
    }

    private static async Task TestBlock2RegressionsAsync()
    {
        using var tempScope = new TempTestDir("block2");
        string tempDir = tempScope.Path;
        string cfgPath = tempScope.Combine("config.json");
        {
            // 1. Config with null SoundProfile in AlertPreferences must not crash AlertSoundService startup
            var cfg = new ConfigService(cfgPath);
            cfg.Current.JournalFolderPath = tempDir;
            cfg.Current.CaptureUnhandledEvents = false;
            cfg.Current.SpeechQueueMode = "tactical";
            cfg.Current.AlertPreferences["under-attack"] = new AlertChannelPreferences { VisualEnabled = false, VisualStyle = "popup", VoiceEnabled = true };
            cfg.Current.AlertPreferences["heat-damage"] = new AlertChannelPreferences { VisualEnabled = true, VisualStyle = "popup", VoiceEnabled = true };
            cfg.Current.AlertPreferences["jump-arrival"] = new AlertChannelPreferences { VisualEnabled = true, VisualStyle = "popup", SoundProfile = null! };

            string journalPath = Path.Combine(tempDir, "Journal.2026-12-04T190000.01.log");
            string statusPath = Path.Combine(tempDir, "Status.json");
            DateTimeOffset soonExpiry = DateTimeOffset.UtcNow.AddHours(1);
            File.WriteAllLines(journalPath,
            [
                """{"timestamp":"2026-12-04T19:00:00Z","event":"Fileheader","part":1,"gameversion":"4.0.0","Odyssey":true}""",
                """{"timestamp":"2026-12-04T19:00:01Z","event":"LoadGame","Commander":"Block2Test","Ship":"Anaconda","ShipID":1,"Credits":1000000,"FuelCapacity":32.0}""",
                $"{{\"timestamp\":\"2026-12-04T19:00:02Z\",\"event\":\"Missions\",\"Active\":[{{\"MissionID\":9001,\"Name\":\"Mission_Delivery_name\",\"LocalisedName\":\"Data Delivery\",\"Expiry\":\"{soonExpiry:O}\"}}],\"Failed\":[],\"Complete\":[]}}"
            ]);
            // Menu / loading screen telemetry (Flags = 0 -> HasStatusTelemetry = false)
            File.WriteAllText(statusPath, """{"timestamp":"2026-12-04T19:00:03Z","Flags":0,"Flags2":0}""");

            var bindings = new BindingsService(cfg);
            using var inputSim = new InputSimulatorService(bindings, cfg);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub, autoStart: false);
            using var alerts = new AlertService(cfg, watcher, hub);
            using var soundSvc = new AlertSoundService(alerts, cfg);
            Assert(cfg.Current.AlertPreferences["jump-arrival"].SoundProfile == "Auto",
                "AlertSoundService must migrate null SoundProfile back to 'Auto' without throwing.");

            // Repeated ticks with !HasStatusTelemetry must NOT fire mission-expiry spam or break initial-load suppression
            watcher.RefreshStateForTest();
            watcher.RefreshStateForTest();
            Assert(!alerts.Alerts.Any(a => a.AlertId == "mission-expiry"),
                "Expiring missions must not spam notifications while HasStatusTelemetry is false.");

            // Condition alerts with VisualEnabled=false or VisualStyle='popup' must stay relevant for tactical TTS
            using (var atk = JsonDocument.Parse("""{"timestamp":"2026-12-04T19:00:05Z","event":"UnderAttack","Target":"You"}"""))
                hub.Publish(new GameJournalEvent("UnderAttack", DateTimeOffset.UtcNow, atk.RootElement.Clone(), IsHistorical: false));
            using (var heat = JsonDocument.Parse("""{"timestamp":"2026-12-04T19:00:06Z","event":"HeatDamage"}"""))
                hub.Publish(new GameJournalEvent("HeatDamage", DateTimeOffset.UtcNow, heat.RootElement.Clone(), IsHistorical: false));
            Assert(alerts.IsAlertStillRelevant("under-attack", null) && alerts.IsAlertStillRelevant("heat-damage", null),
                "Condition alerts configured as voice-only or popup must remain active in IsAlertStillRelevant.");

            // StartJump M_RedGiant with underscore preserved must trigger scoopable-star
            using (var jump = JsonDocument.Parse("""{"timestamp":"2026-12-04T19:00:07Z","event":"StartJump","JumpType":"Hyperspace","StarSystem":"Betelgeuse","StarClass":"M_RedGiant"}"""))
                hub.Publish(new GameJournalEvent("StartJump", DateTimeOffset.UtcNow, jump.RootElement.Clone(), IsHistorical: false));
            Assert(alerts.Alerts.Any(a => a.AlertId == "scoopable-star" && a.Message.Contains("Betelgeuse", StringComparison.Ordinal)),
                "StartJump with StarClass='M_RedGiant' must fire scoopable-star.");

            // HeatWarning must NOT suppress Star SupercruiseExit emergency drop within 20s
            using (var hw = JsonDocument.Parse("""{"timestamp":"2026-12-04T19:00:08Z","event":"HeatWarning"}"""))
                hub.Publish(new GameJournalEvent("HeatWarning", DateTimeOffset.UtcNow, hw.RootElement.Clone(), IsHistorical: false));
            using (var scExit = JsonDocument.Parse("""{"timestamp":"2026-12-04T19:00:09Z","event":"SupercruiseExit","Body":"Sol","BodyType":"Star"}"""))
                hub.Publish(new GameJournalEvent("SupercruiseExit", DateTimeOffset.UtcNow, scExit.RootElement.Clone(), IsHistorical: false));
            Assert(alerts.Alerts.Count(a => a.AlertId == "emergency-drop") >= 2,
                "HeatWarning and star SupercruiseExit must use independent cooldowns.");

            // MultiSellExplorationData Discovered, CommitCrime Bounty, CargoTransfer Transfers, ReceiveText friend
            using (var multiSell = JsonDocument.Parse("""{"timestamp":"2026-12-04T19:00:10Z","event":"MultiSellExplorationData","Discovered":[{"SystemName":"A","NumBodies":5},{"SystemName":"B","NumBodies":3}],"TotalEarnings":450000}"""))
                hub.Publish(new GameJournalEvent("MultiSellExplorationData", DateTimeOffset.UtcNow, multiSell.RootElement.Clone(), IsHistorical: false));
            Assert(alerts.Alerts.Any(a => a.AlertId == "exploration-activity" && a.Message.Contains("2", StringComparison.Ordinal)),
                "MultiSellExplorationData must read Discovered array count.");

            using (var crime = JsonDocument.Parse("""{"timestamp":"2026-12-04T19:00:11Z","event":"CommitCrime","CrimeType":"assault","Bounty":2500}"""))
                hub.Publish(new GameJournalEvent("CommitCrime", DateTimeOffset.UtcNow, crime.RootElement.Clone(), IsHistorical: false));
            Assert(alerts.Alerts.Any(a => a.AlertId == "crime-committed" && a.Message.Contains("2", StringComparison.Ordinal) && a.Message.Contains("500", StringComparison.Ordinal)),
                "CommitCrime must read Bounty when Fine is absent.");

            using (var cargoTr = JsonDocument.Parse("""{"timestamp":"2026-12-04T19:00:12Z","event":"CargoTransfer","Transfers":[{"Type":"tritium","Type_Localised":"Tritium","Count":42,"Direction":"tocarrier"}]}"""))
                hub.Publish(new GameJournalEvent("CargoTransfer", DateTimeOffset.UtcNow, cargoTr.RootElement.Clone(), IsHistorical: false));
            Assert(alerts.Alerts.Any(a => a.AlertId == "cargo-activity" && a.Message.Contains("Tritium", StringComparison.Ordinal) && a.Message.Contains("42", StringComparison.Ordinal)),
                "CargoTransfer must extract commodity and count from Transfers array.");

            using (var friendMsg = JsonDocument.Parse("""{"timestamp":"2026-12-04T19:00:13Z","event":"ReceiveText","Channel":"friend","From":"Wingmate","Message":"o7 CMDR"}"""))
                hub.Publish(new GameJournalEvent("ReceiveText", DateTimeOffset.UtcNow, friendMsg.RootElement.Clone(), IsHistorical: false));
            Assert(alerts.Alerts.Any(a => a.AlertId == "player-message" && a.Message.Contains("Wingmate", StringComparison.Ordinal)),
                "ReceiveText must handle friend direct-message channel.");

            // FetchRemoteModule must schedule transfer-complete upon arrival
            DateTimeOffset transferTs = DateTimeOffset.UtcNow;
            using (var remoteMod = JsonDocument.Parse($"{{\"timestamp\":\"{transferTs:O}\",\"event\":\"FetchRemoteModule\",\"StoredItem\":\"int_shieldgenerator_size5_class5\",\"StoredItem_Localised\":\"5A Shield Generator\",\"TransferTime\":0.05}}"))
                hub.Publish(new GameJournalEvent("FetchRemoteModule", transferTs, remoteMod.RootElement.Clone(), IsHistorical: false));
            int statusTickOffset = 0;
            var transferSw = System.Diagnostics.Stopwatch.StartNew();
            while (transferSw.ElapsedMilliseconds < 500)
            {
                if (DateTimeOffset.UtcNow >= transferTs.AddMilliseconds(55))
                {
                    int sec = 14 + (statusTickOffset++ % 40);
                    File.WriteAllText(statusPath, $$"""{"timestamp":"2026-12-04T19:00:{{sec:D2}}Z","Flags":{{(uint)(EliteStatusFlags.InMainShip | EliteStatusFlags.ShieldsUp)}},"Flags2":0,"Balance":777}""");
                    watcher.RefreshStateForTest();
                    if (alerts.Alerts.Any(a => a.AlertId == "transfer-complete" && a.Message.Contains("5A Shield Generator", StringComparison.Ordinal)))
                        break;
                }
                await Task.Delay(15);
            }
            Assert(alerts.Alerts.Any(a => a.AlertId == "transfer-complete" && a.Message.Contains("5A Shield Generator", StringComparison.Ordinal)),
                "FetchRemoteModule must trigger transfer-complete once arrival timer matures.");

            // HullDamage with PlayerPilot=false while InSRV must NOT mislabel mothership damage as SRV
            File.WriteAllText(statusPath, $$"""{"timestamp":"2026-12-04T19:00:15Z","Flags":{{(uint)EliteStatusFlags.InSRV}},"Flags2":0,"Balance":778}""");
            watcher.RefreshStateForTest();
            int vehAlertsBefore = alerts.Alerts.Count(a => a.AlertId == "fighter-srv-damage");
            using (var shipDmg = JsonDocument.Parse("""{"timestamp":"2026-12-04T19:00:16Z","event":"HullDamage","Health":0.25,"PlayerPilot":false,"Fighter":false}"""))
                hub.Publish(new GameJournalEvent("HullDamage", DateTimeOffset.UtcNow, shipDmg.RootElement.Clone(), IsHistorical: false));
            Assert(alerts.Alerts.Count(a => a.AlertId == "fighter-srv-damage") == vehAlertsBefore,
                "HullDamage with PlayerPilot=false while in SRV must not raise SRV vehicle damage alert.");

            // Radio stream URL SSRF rejection & whitespace trimming
            Assert(CockpitRadioService.IsValidStreamUrl("  https://stream.laveradio.com/laveradio.mp3  "),
                "Trimmed public HTTPS stream URL must be accepted.");
            Assert(!CockpitRadioService.IsValidStreamUrl("http://127.0.0.1:8080/stream.mp3") &&
                   !CockpitRadioService.IsValidStreamUrl("http://localhost/stream.mp3") &&
                   !CockpitRadioService.IsValidStreamUrl("http://169.254.169.254/latest/meta-data") &&
                   !CockpitRadioService.IsValidStreamUrl("https://user:pass@stream.laveradio.com/laveradio.mp3"),
                "CockpitRadioService.IsValidStreamUrl must reject loopback, link-local, localhost, and embedded credentials.");

            // BiQuadFilter NaN latch-up recovery: after initial NaN + huge spike, subsequent AC sine must stay finite AND non-zero
            var spikeRadioSrc = new SpikeSineSampleProvider();
            var radioRecover = new CockpitRadioService.RadioDspSampleProvider(spikeRadioSrc, "comms", 1.0f, 0);
            float[] radioRecoverBuf = new float[1024];
            radioRecover.Read(radioRecoverBuf);
            Assert(radioRecoverBuf.All(float.IsFinite) && radioRecoverBuf.Skip(64).Any(s => MathF.Abs(s) > 0.001f),
                "RadioDspSampleProvider must recover non-zero finite audio after NaN/extreme spike.");

            var spikeVoiceSrc = new SpikeSineSampleProvider();
            var voiceRecover = new AudioPlaybackHelper.VoiceDspSampleProvider(spikeVoiceSrc, "eva", 1.0f, false);
            float[] voiceRecoverBuf = new float[1024];
            voiceRecover.Read(voiceRecoverBuf);
            Assert(voiceRecoverBuf.All(float.IsFinite) && voiceRecoverBuf.Skip(64).Any(s => MathF.Abs(s) > 0.001f),
                "VoiceDspSampleProvider must recover non-zero finite audio after NaN/extreme spike.");

            // Streamed COVAS sentences queued alongside tactical alerts must not throw or cancel on enqueue/stop
            cfg.Current.AudioVoiceMuted = true;
            using var piper = new PiperTtsService();
            using var speech = new AlertSpeechService(alerts, cfg, piper);
            speech.SpeakStreamSentence("Sentence one.", interruptPrevious: true);
            speech.SpeakStreamSentence("Sentence two.", interruptPrevious: false);
            speech.SpeakStreamSentence("Sentence three.", interruptPrevious: false);
            speech.SpeakStreamSentence("Sentence four.", interruptPrevious: false);
            using (var infoScan = JsonDocument.Parse("""{"timestamp":"2026-12-04T19:00:17Z","event":"FSSDiscoveryScan","BodyCount":5}"""))
                hub.Publish(new GameJournalEvent("FSSDiscoveryScan", DateTimeOffset.UtcNow, infoScan.RootElement.Clone(), IsHistorical: false));
            speech.StopSpeaking();
            Assert(!speech.IsSpeaking, "Speech stop must cleanly stop speaking state without deadlock.");

            // Block 2 Hardening regressions: radio SSRF IPv4-mapped/ULA/0.0.0.0, Piper traversal, Whisper SanitizeTranscript, and AlertService state/banner contracts
            Assert(!CockpitRadioService.IsValidStreamUrl("https://[::ffff:127.0.0.1]/stream.mp3") &&
                   !CockpitRadioService.IsValidStreamUrl("https://[fc00::1]/stream.mp3") &&
                   !CockpitRadioService.IsValidStreamUrl("http://0.0.0.0/stream.mp3"),
                "CockpitRadioService.IsValidStreamUrl must reject IPv4-mapped loopback, IPv6 ULA, and 0.0.0.0 URLs.");

            bool threwOnTraversal = false;
            try { _ = piper.GetVoiceModelPath("..\\evil"); }
            catch (ArgumentException) { threwOnTraversal = true; }
            bool threwOnSlash = false;
            try { _ = piper.GetVoiceModelPath("foo/bar"); }
            catch (ArgumentException) { threwOnSlash = true; }
            Assert(threwOnTraversal && threwOnSlash && !piper.IsVoiceInstalled("..\\evil"),
                "PiperTtsService must reject voice path traversal while returning false safely from IsVoiceInstalled.");

            Assert(WhisperSttService.SanitizeTranscript("[BLANK_AUDIO]  Hello\n (music)   CMDR! ") == "Hello CMDR!",
                "WhisperSttService.SanitizeTranscript must strip bracketed/parenthesized noise and collapse whitespace.");

            // AlertService: exact notificationId matching, canopy breach banner preservation, malformed JSON tolerance, Died/Resurrect cleanup, and SRV cargo guard
            cfg.Current.AlertPreferences["under-attack"] = new AlertChannelPreferences { VisualEnabled = true, VisualStyle = "banner", VoiceEnabled = true };
            cfg.Current.AlertPreferences["cockpit-breach"] = new AlertChannelPreferences { VisualEnabled = true, VisualStyle = "banner", VoiceEnabled = true };
            using (var atkBannerDoc = JsonDocument.Parse("""{"timestamp":"2026-12-04T19:00:18Z","event":"UnderAttack","Target":"You"}"""))
                hub.Publish(new GameJournalEvent("UnderAttack", DateTimeOffset.UtcNow, atkBannerDoc.RootElement.Clone(), IsHistorical: false));
            var activeAtk = alerts.ActiveAlerts.FirstOrDefault(a => a.AlertId == "under-attack");
            Assert(activeAtk is not null &&
                   alerts.IsAlertStillRelevant("under-attack", activeAtk.Id) &&
                   !alerts.IsAlertStillRelevant("under-attack", "stale-other-id") &&
                   alerts.IsAlertStillRelevant("under-attack", null),
                "AlertService.IsAlertStillRelevant must match exact notificationId when specified while preserving null alertId fallback.");

            alerts.NotifyCanopyBreachProtocol(new CanopyBreachSnapshot(
                Active: true,
                LifeSupportGrade: "A",
                MaxOxygenSeconds: 1500,
                RemainingSeconds: 180,
                RemainingDisplay: "03:00",
                SynthesisChargesAvailable: 2,
                IronCount: 4,
                NickelCount: 2,
                RepairSearchAttempted: true,
                NearestRepairSystem: "Sol",
                NearestRepairStation: "Abraham Lincoln",
                NearestRepairDistanceLy: 0.0,
                WithinSingleJump: true,
                GuidanceText: "Repair"));
            watcher.ApplyCapiEnrichment(s => s.CockpitBreached = true);
            using (var breachJournal = JsonDocument.Parse("""{"timestamp":"2026-12-04T19:00:19Z","event":"CockpitBreached"}"""))
                hub.Publish(new GameJournalEvent("CockpitBreached", DateTimeOffset.UtcNow, breachJournal.RootElement.Clone(), IsHistorical: false));
            var canopyBanner = alerts.ActiveAlerts.FirstOrDefault(a => a.AlertId == "cockpit-breach");
            Assert(canopyBanner is not null && canopyBanner.Message.Contains("Abraham Lincoln", StringComparison.Ordinal),
                "Live CockpitBreached telemetry/journal events must preserve an active NotifyCanopyBreachProtocol banner.");

            // Malformed non-object Journal data must be ignored cleanly
            using (var malformedDoc = JsonDocument.Parse("[1,2,3]"))
                hub.Publish(new GameJournalEvent("Scan", DateTimeOffset.UtcNow, malformedDoc.RootElement.Clone(), IsHistorical: false));

            using (var diedDoc = JsonDocument.Parse("""{"timestamp":"2026-12-04T19:00:20Z","event":"Died"}"""))
                hub.Publish(new GameJournalEvent("Died", DateTimeOffset.UtcNow, diedDoc.RootElement.Clone(), IsHistorical: false));
            Assert(!alerts.IsAlertStillRelevant("under-attack", null) && !alerts.IsAlertStillRelevant("cockpit-breach", null),
                "Died journal event must clear active under-attack and cockpit-breach conditions.");

            int errsBefore = alerts.Alerts.Count(a => a.AlertId == "external-service-error");
            alerts.ReportExternalServiceError("INARA", "Rate limited");
            alerts.ReportExternalServiceError("INARA", "Rate limited");
            Assert(alerts.Alerts.Count(a => a.AlertId == "external-service-error") == errsBefore + 1,
                "ReportExternalServiceError must deduplicate repeated identical service errors.");
            alerts.ClearExternalServiceError("INARA");
            alerts.ReportExternalServiceError("INARA", "Rate limited");
            Assert(alerts.Alerts.Count(a => a.AlertId == "external-service-error") == errsBefore + 2,
                "ClearExternalServiceError must allow re-reporting after recovery.");

            // Block 3 Audit regressions: ActiveAlerts StreamerPrivacy, ResolveOrganicBodyName system filter, WantedEnemy, missing BodyName mining-hotspot, replay transfer-complete, ClearExternalServiceError queue compaction, GalnetVoiceReaderService unstick, AlertSpeechService sanitizer drop, CockpitRadioService subscriber isolation
            for (int c = 0; c < 70; c++)
            {
                alerts.ReportExternalServiceError("TEMP_RECOVERY", "blip");
                alerts.ClearExternalServiceError("TEMP_RECOVERY");
            }
            int errsAfterCompaction = alerts.Alerts.Count(a => a.AlertId == "external-service-error");
            alerts.ReportExternalServiceError("INARA", "Rate limited");
            Assert(alerts.Alerts.Count(a => a.AlertId == "external-service-error") == errsAfterCompaction,
                "Repeated ClearExternalServiceError cycles must compact order queue without evicting active service errors.");

            {
                var privacySvc = new StreamerPrivacyService(cfg);
                lock (ConfigService.StateSyncRoot)
                {
                    cfg.Current.StreamerPrivacyEnabled = true;
                    cfg.Current.StreamerPrivacyScope = "global";
                    cfg.Current.StreamerPrivacyHideLocation = true;
                    cfg.Current.StreamerPrivacyRedactAlertsAndTts = true;
                }
                watcher.ApplyCapiEnrichment(s =>
                {
                    s.CurrentSystem = "Colonia";
                    s.StationName = "Jaques Station";
                });
                alerts.StreamerPrivacy = privacySvc;
                try
                {
                    alerts.NotifyCanopyBreachProtocol(new CanopyBreachSnapshot(
                        Active: true,
                        LifeSupportGrade: "A",
                        MaxOxygenSeconds: 1500,
                        RemainingSeconds: 120,
                        RemainingDisplay: "02:00",
                        SynthesisChargesAvailable: 1,
                        IronCount: 2,
                        NickelCount: 2,
                        RepairSearchAttempted: true,
                        NearestRepairSystem: "Colonia",
                        NearestRepairStation: "Jaques Station",
                        NearestRepairDistanceLy: 0.0,
                        WithinSingleJump: true,
                        GuidanceText: "Repair"));
                    var redactedBanner = alerts.ActiveAlerts.FirstOrDefault(a => a.AlertId == "cockpit-breach");
                    Assert(redactedBanner is not null &&
                           !redactedBanner.Message.Contains("Colonia", StringComparison.OrdinalIgnoreCase) &&
                           !redactedBanner.Message.Contains("Jaques Station", StringComparison.OrdinalIgnoreCase),
                        $"ActiveAlerts must redact system/station under StreamerPrivacy (got '{redactedBanner?.Message}').");
                }
                finally
                {
                    alerts.StreamerPrivacy = null;
                    lock (ConfigService.StateSyncRoot)
                        cfg.Current.StreamerPrivacyEnabled = false;
                }
            }

            watcher.ApplyCapiEnrichment(s =>
            {
                s.CurrentSystem = "NewBioSys";
                s.BodyName = "";
                s.ExplorationBodies =
                [
                    new ExplorationBodyItem { SystemName = "OldBioSys", BodyId = 2, BodyName = "OldBioSys 2" },
                    new ExplorationBodyItem { SystemName = "NewBioSys", BodyId = 2, BodyName = "NewBioSys 2" }
                ];
            });
            using (var bioNoNameDoc = JsonDocument.Parse("""{"timestamp":"2026-12-04T19:01:00Z","event":"ScanOrganic","ScanType":"Analyse","Species":"Stratum Tectonicas","Genus":"Stratum","Body":2}"""))
                hub.Publish(new GameJournalEvent("ScanOrganic", DateTimeOffset.UtcNow, bioNoNameDoc.RootElement.Clone(), IsHistorical: false));
            var latestBioAlert = alerts.Alerts.FirstOrDefault(a => a.AlertId == "exploration-activity");
            Assert(latestBioAlert is not null &&
                   latestBioAlert.Message.Contains("NewBioSys 2", StringComparison.Ordinal) &&
                   !latestBioAlert.Message.Contains("OldBioSys 2", StringComparison.Ordinal),
                $"ResolveOrganicBodyName must match BodyId within the current system (got '{latestBioAlert?.Message}').");

            int wantedBefore = alerts.Alerts.Count(a => a.AlertId == "wanted-target");
            using (var wantedEnemyDoc = JsonDocument.Parse("""{"timestamp":"2026-12-04T19:01:05Z","event":"ShipTargeted","TargetLocked":true,"ScanStage":3,"Ship":"FerDeLance","PilotName":"Raider","LegalStatus":"WantedEnemy","Bounty":325000}"""))
                hub.Publish(new GameJournalEvent("ShipTargeted", DateTimeOffset.UtcNow, wantedEnemyDoc.RootElement.Clone(), IsHistorical: false));
            Assert(alerts.Alerts.Count(a => a.AlertId == "wanted-target") == wantedBefore + 1,
                "ShipTargeted with LegalStatus='WantedEnemy' must trigger wanted-target alert.");

            int hotspotBefore = alerts.Alerts.Count(a => a.AlertId == "mining-hotspot");
            using (var noBodySignalsDoc = JsonDocument.Parse("""{"timestamp":"2026-12-04T19:01:10Z","event":"SAASignalsFound","Signals":[{"Type":"Platinum","Count":2}]}"""))
                hub.Publish(new GameJournalEvent("SAASignalsFound", DateTimeOffset.UtcNow, noBodySignalsDoc.RootElement.Clone(), IsHistorical: false));
            Assert(alerts.Alerts.Count(a => a.AlertId == "mining-hotspot") == hotspotBefore,
                "SAASignalsFound without BodyName must not synthesize 'Ring' and trigger mining-hotspot.");

            int transferBefore = alerts.Alerts.Count(a => a.AlertId == "transfer-complete");
            using (var replayTransferDoc = JsonDocument.Parse("""{"timestamp":"2025-01-01T10:00:00Z","event":"ShipyardTransfer","ShipType":"Krait_MkII","TransferTime":300}"""))
                hub.Publish(new GameJournalEvent("ShipyardTransfer", new DateTimeOffset(2025, 1, 1, 10, 0, 0, TimeSpan.Zero), replayTransferDoc.RootElement.Clone(), IsHistorical: false, IsReplay: true));
            watcher.ApplyCapiEnrichment(s => s.LastUpdated = DateTime.UtcNow);
            Assert(alerts.Alerts.Count(a => a.AlertId == "transfer-complete") == transferBefore,
                "ShipyardTransfer during replay must not trigger immediate transfer-complete alert.");

            using (var galnetSvc = new GalnetService())
            {
                galnetSvc.SetArticlesForTest([new GalnetArticle("1", "06 DEC 3312", "Headline", "Body text.")]);
                using var mutedGalnetPlayer = new GalnetVoiceReaderService(galnetSvc, speech);
                mutedGalnetPlayer.Play(0);
                Assert(!mutedGalnetPlayer.CurrentSnapshot.IsPlaying,
                    "GalnetVoiceReaderService.Play must not stay stuck in IsPlaying=true when voice channel is muted/idle.");
            }

            cfg.Current.AudioVoiceMuted = false;
            speech.TextSanitizer = _ => "   ";
            try
            {
                speech.SpeakCustomText("Redacted text");
                Assert(!speech.IsSpeaking,
                    "AlertSpeechService must discard speech requests when TextSanitizer returns blank/whitespace.");
            }
            finally
            {
                speech.TextSanitizer = null;
                cfg.Current.AudioVoiceMuted = true;
            }

            using (var testRadio = new CockpitRadioService(cfg))
            {
                bool secondListenerCalled = false;
                testRadio.StatusChanged += _ => throw new InvalidOperationException("Simulated listener fault");
                testRadio.StatusChanged += _ => secondListenerCalled = true;
                Assert(testRadio.SelectStation("lave") && secondListenerCalled,
                    "CockpitRadioService.StatusChanged must isolate subscriber exceptions cleanly.");
            }

            // Block 3 second-pass regressions:
            // 1. Scan with TerraformState='Not terraformable' must not fire high-value-body; 'Terraformable' must.
            int hvbBefore = alerts.Alerts.Count(a => a.AlertId == "high-value-body");
            using (var nonTerraDoc = JsonDocument.Parse("""{"timestamp":"2026-12-20T12:00:00Z","event":"Scan","BodyName":"TestSys 1","StarSystem":"TestSys","PlanetClass":"High metal content body","TerraformState":"Not terraformable","WasDiscovered":true}"""))
                hub.Publish(new GameJournalEvent("Scan", DateTimeOffset.UtcNow, nonTerraDoc.RootElement.Clone(), IsHistorical: false));
            Assert(alerts.Alerts.Count(a => a.AlertId == "high-value-body") == hvbBefore,
                "Scan with TerraformState='Not terraformable' must NOT trigger high-value-body.");

            using (var terraDoc = JsonDocument.Parse("""{"timestamp":"2026-12-20T12:00:01Z","event":"Scan","BodyName":"TestSys 2","StarSystem":"TestSys","PlanetClass":"High metal content body","TerraformState":"Terraformable","WasDiscovered":true}"""))
                hub.Publish(new GameJournalEvent("Scan", DateTimeOffset.UtcNow, terraDoc.RootElement.Clone(), IsHistorical: false));
            Assert(alerts.Alerts.Count(a => a.AlertId == "high-value-body") == hvbBefore + 1,
                "Scan with TerraformState='Terraformable' MUST trigger high-value-body.");

            // 2. ReceiveText truncation must not split a UTF-16 surrogate pair (emoji) at index 116.
            string msgWithEmoji = new string('A', 116) + "🚀" + " trailing text";
            using (var msgDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                timestamp = "2026-12-20T12:00:02Z",
                @event = "ReceiveText",
                Channel = "player",
                From = "CMDR Test",
                Message = msgWithEmoji
            })))
            {
                hub.Publish(new GameJournalEvent("ReceiveText", DateTimeOffset.UtcNow, msgDoc.RootElement.Clone(), IsHistorical: false));
            }
            var playerMsgAlert = alerts.Alerts.FirstOrDefault(a => a.AlertId == "player-message");
            Assert(playerMsgAlert is not null && !playerMsgAlert.Message.Any(char.IsSurrogate),
                $"ReceiveText truncation must not leave unpaired UTF-16 surrogates (got '{playerMsgAlert?.Message}').");

            // 3. ICY StreamTitle truncation must not split a UTF-16 surrogate pair at index 119.
            string icyTitle = new string('B', 119) + "🚀" + " end";
            string parsedIcy = CockpitRadioService.ParseIcyMetadataTitle($"StreamTitle='{icyTitle}';StreamUrl='';");
            Assert(!parsedIcy.Any(char.IsSurrogate) && parsedIcy.EndsWith("…", StringComparison.Ordinal),
                $"ParseIcyMetadataTitle must not split surrogate pair at index 119 (got '{parsedIcy}').");

            // 4. TelemetrySoundboardService must not re-arm hull_critical_30 on frames without HasHullTelemetry.
            lock (ConfigService.StateSyncRoot)
                cfg.Current.EnableCockpitSoundboard = true;
            var hullCues = new List<string>();
            using (var sb = new TelemetrySoundboardService(cfg, watcher, hub, null))
            {
                sb.CuePlayed += cue => { if (cue == "hull_critical_30") hullCues.Add(cue); };
                watcher.ApplyCapiEnrichment(s => { s.HasStatusTelemetry = true; s.RawFlags = (uint)EliteStatusFlags.InMainShip; s.HasHullTelemetry = true; s.HullHealth = 80.0; });
                watcher.ApplyCapiEnrichment(s => { s.HasStatusTelemetry = true; s.RawFlags = (uint)EliteStatusFlags.InMainShip; s.HasHullTelemetry = true; s.HullHealth = 25.0; });
                watcher.ApplyCapiEnrichment(s => { s.HasStatusTelemetry = true; s.RawFlags = (uint)EliteStatusFlags.InMainShip; s.HasHullTelemetry = false; s.HullHealth = 100.0; });
                watcher.ApplyCapiEnrichment(s => { s.HasStatusTelemetry = true; s.RawFlags = (uint)EliteStatusFlags.InMainShip; s.HasHullTelemetry = true; s.HullHealth = 24.0; });
            }
            Assert(hullCues.Count == 1,
                $"hull_critical_30 must not re-arm on frames with HasHullTelemetry=false (fired {hullCues.Count} times).");

            // 5. Block 3 pass-3 regressions
            // 5a. Multi-frame replay suppression + IsReplay Journal suppression + non-finite hull/fuel guards
            var replayCues = new List<string>();
            using (var sbReplay = new TelemetrySoundboardService(cfg, watcher, hub, null))
            {
                sbReplay.CuePlayed += cue => replayCues.Add(cue);
                watcher.SetReplayMode(true);
                try
                {
                    watcher.InjectReplayFrame("Status", """{"timestamp":"2026-12-20T12:00:00Z","event":"Status","Flags":16777216,"Flags2":0,"Fuel":{"FuelMain":32.0,"FuelReservoir":0.5}}""");
                    watcher.InjectReplayFrame("Journal", """{"timestamp":"2026-12-20T12:00:01Z","event":"HullDamage","Health":0.20,"PlayerPilot":true}""");
                    watcher.InjectReplayFrame("Journal", """{"timestamp":"2026-12-20T12:00:02Z","event":"DockingGranted","StationName":"Jameson Memorial"}""");
                    using var repScanDoc = JsonDocument.Parse("""{"event":"Scan","PlanetClass":"Earthlike body"}""");
                    hub.Publish(new GameJournalEvent("Scan", DateTimeOffset.UtcNow, repScanDoc.RootElement.Clone(), IsHistorical: false, IsReplay: true));
                }
                finally
                {
                    watcher.SetReplayMode(false);
                }

                watcher.ApplyCapiEnrichment(s => { s.HasStatusTelemetry = true; s.RawFlags = (uint)EliteStatusFlags.InMainShip; s.HasHullTelemetry = true; s.HullHealth = double.NaN; s.HasFuelTelemetry = false; s.HasFuelCapacity = true; s.FuelMain = 32; s.FuelMax = 32; });
            }
            Assert(replayCues.Count == 0,
                $"TelemetrySoundboardService must suppress cues across all replay frames, IsReplay journal events, and NaN/unconfirmed fuel frames (got [{string.Join(", ", replayCues)}]).");

            // 5b. Passenger NPC ReceiveText truncation must not split UTF-16 surrogate pairs
            watcher.ApplyCapiEnrichment(s =>
            {
                s.ActiveMissions = [new MissionItem { Id = "pax-1", Name = "VIP Tour", PassengerMission = true }];
                s.PassengerManifest = [new PassengerItem { MissionId = "pax-1", Type = "VIP" }];
            });
            string paxEmojiMsg = new string('P', 116) + "🚀" + " unhappy passenger";
            using (var paxDoc = JsonDocument.Parse(JsonSerializer.Serialize(new { @event = "ReceiveText", Channel = "npc", From = "$Passenger_Name;", Message = paxEmojiMsg })))
                hub.Publish(new GameJournalEvent("ReceiveText", DateTimeOffset.UtcNow, paxDoc.RootElement.Clone(), IsHistorical: false));
            var paxAlert = alerts.Alerts.FirstOrDefault(a => a.AlertId == "passenger-alert");
            Assert(paxAlert is not null && !paxAlert.Message.Any(char.IsSurrogate),
                $"Passenger NPC ReceiveText truncation must not leave unpaired UTF-16 surrogates (got '{paxAlert?.Message}').");

            // 5c. Non-finite AlertService telemetry and notifications must not emit NaN/Infinity
            watcher.ApplyCapiEnrichment(s =>
            {
                s.HasStatusTelemetry = true;
                s.RawFlags = (uint)EliteStatusFlags.InMainShip;
                s.HasHullTelemetry = true;
                s.HullHealth = double.NaN;
                s.ApproachBodyName = "Sol 1";
                s.ApproachBodyGravityG = double.PositiveInfinity;
                s.FsdHealthPercent = double.NaN;
                s.ShipModules = [new ShipModuleItem { Slot = "PowerPlant", DisplayName = "PP", HealthPercent = double.NaN }];
            });
            alerts.NotifyBgsWatchlistChange(new BgsWatchChangeEvent("TestFac", "Sol", "influence", 10, double.NaN, double.PositiveInfinity, "None", "Boom", "", "", DateTimeOffset.UtcNow));
            alerts.NotifyRebuyRisk(new RebuyAuditSnapshot(1000, 5000, double.NaN, 2, 0, "critical", "", DateTimeOffset.UtcNow));
            var latestBgs = alerts.Alerts.FirstOrDefault(a => a.AlertId == "bgs-watchlist-change");
            var latestRebuy = alerts.Alerts.FirstOrDefault(a => a.AlertId == "rebuy-risk");
            Assert(latestBgs is not null && !latestBgs.Message.Contains("NaN", StringComparison.OrdinalIgnoreCase) && !latestBgs.Message.Contains("Infinity", StringComparison.OrdinalIgnoreCase) &&
                   latestRebuy is not null && !latestRebuy.Message.Contains("NaN", StringComparison.OrdinalIgnoreCase) &&
                   !alerts.ActiveAlerts.Any(a => a.AlertId is "hull-critical" or "high-gravity"),
                "AlertService must sanitize non-finite values in telemetry rules and BGS/Rebuy notifications.");

            // 5d. CockpitRadioService SetSleepTimerMinutes after Dispose must not notify & delegates IsForbiddenIpAddress
            int postDisposeRadioEvents = 0;
            using (var radio = new CockpitRadioService(cfg))
            {
                radio.StatusChanged += _ => postDisposeRadioEvents++;
                radio.Dispose();
                radio.SetSleepTimerMinutes(10);
            }
            Assert(postDisposeRadioEvents == 0 &&
                   !CockpitRadioService.IsValidStreamUrl("http://127.0.0.1:8080/stream.mp3") &&
                   !CockpitRadioService.IsValidStreamUrl("http://192.168.1.10/stream.mp3") &&
                   !CockpitRadioService.IsValidStreamUrl("http://[fc00::1]/stream.mp3"),
                "CockpitRadioService must not emit StatusChanged after Dispose and must block forbidden IPs.");

            // 5e. GalnetVoiceReaderService clearing articles must call StopSpeaking / exit Playing
            using (var b3Galnet = new GalnetService())
            using (var b3Piper = new PiperTtsService())
            using (var b3Speech = new AlertSpeechService(alerts, cfg, b3Piper))
            using (var b3Reader = new GalnetVoiceReaderService(b3Galnet, b3Speech))
            {
                bool prevMuted = cfg.Current.AudioVoiceMuted;
                cfg.Current.AudioVoiceMuted = false;
                try
                {
                    b3Galnet.SetArticlesForTest([new GalnetArticle("g1", "20 DEC 3312", "Title", "Body text.")]);
                    b3Reader.Play(0);
                    Assert(b3Reader.CurrentSnapshot.IsPlaying,
                        "GalnetVoiceReaderService.Play(0) must enter Playing state when voice is unmuted.");
                    b3Galnet.SetArticlesForTest(Array.Empty<GalnetArticle>());
                    Assert(!b3Reader.CurrentSnapshot.IsPlaying && !b3Reader.CurrentSnapshot.IsPaused,
                        "GalnetVoiceReaderService must stop playback when article list is cleared.");
                }
                finally
                {
                    cfg.Current.AudioVoiceMuted = prevMuted;
                }
            }

            // 5f. Block 3 audit regressions: Whisper default data path, wrapped DSP phase, GalNet multi-chunk transitions, canopy banner reset
            using (var defaultWhisper = new WhisperSttService())
            {
                string expectedRoot = Path.GetFullPath(HttpClientHeaderDefaults.GetLocalDataPath("whisper"));
                string actualModelPath = Path.GetFullPath(defaultWhisper.GetModelPath("tiny"));
                Assert(actualModelPath.StartsWith(expectedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
                    $"WhisperSttService default model path must reside under '{expectedRoot}', got '{actualModelPath}'.");

                // v1.2.0 V1 + M1: bundled cross-platform Whisper.net engine, small-q5_1 catalog, 6-language prompts & WAV parser
                Assert(defaultWhisper.IsEngineInstalled(), "Whisper.net bundled engine must report installed on all platforms.");
                Assert(WhisperSttService.Catalog.Any(static m => m.Id == "small" && m.FileName == "ggml-small-q5_1.bin"),
                    "WhisperSttService catalog must include small-q5_1 model.");
                string esHint = WhisperSttService.BuildLocalizedPromptHint("es-ES", "COVAS");
                string deHint = WhisperSttService.BuildLocalizedPromptHint("de-DE", "NOVA");
                string ruHint = WhisperSttService.BuildLocalizedPromptHint("ru-RU", "COVAS");
                Assert(esHint.Contains("Supercrucero", StringComparison.Ordinal) &&
                       deHint.Contains("NOVA", StringComparison.Ordinal) && deHint.Contains("Treibstoff", StringComparison.Ordinal) &&
                       ruHint.Contains("суперкруиз", StringComparison.Ordinal),
                    "WhisperSttService.BuildLocalizedPromptHint must localize Elite vocabulary per language.");

                byte[] validWav = BuildTestWavWithListChunk(sampleRate: 16000, samples: 1600);
                Assert(WhisperSttService.TryExtractPcm16MonoFloats(validWav, out float[] parsed) && parsed.Length == 1600,
                    $"TryExtractPcm16MonoFloats must parse WAV containing LIST metadata chunk (got {parsed.Length}).");

                // Stereo 48 kHz -> 16 kHz mono downmix + linear resample (4800 stereo frames -> 1600 mono floats)
                byte[] stereo48k = BuildTestStereoWav(sampleRate: 48000, frames: 4800, streamingDataSize: false);
                Assert(WhisperSttService.TryExtractPcm16MonoFloats(stereo48k, out float[] resampled16k) && resampled16k.Length == 1600,
                    $"TryExtractPcm16MonoFloats must downmix stereo 48 kHz to 16 kHz mono (got {resampled16k.Length}).");

                // Streaming encoder placeholder data chunk size 0xFFFFFFFF fallback
                byte[] streamingWav = BuildTestStereoWav(sampleRate: 16000, frames: 800, streamingDataSize: true);
                Assert(WhisperSttService.TryExtractPcm16MonoFloats(streamingWav, out float[] streamFloats) && streamFloats.Length == 800,
                    $"TryExtractPcm16MonoFloats must tolerate 0xFFFFFFFF streaming data chunk size (got {streamFloats.Length}).");

                Assert(!WhisperSttService.TryExtractPcm16MonoFloats("NOTAWAVHEADER012345678901234567890123456789012345"u8, out _),
                    "TryExtractPcm16MonoFloats must reject corrupt WAV headers.");
                defaultWhisper.StopResidentServer();
            }

            // v1.2.1 Option B: On-demand opt-in Whisper.net Vulkan GPU runtime extraction, host allowlist & CPU fallback policy
            {
                Assert(!new AppConfig().WhisperUseGpuVulkan, "AppConfig.WhisperUseGpuVulkan must default to false (strictly opt-in).");

                string pkgVer = WhisperSttService.GetWhisperPackageVersion();
                Assert(!string.IsNullOrWhiteSpace(pkgVer) && !pkgVer.Contains('+', StringComparison.Ordinal),
                    $"GetWhisperPackageVersion must return clean SemVer without build metadata (got '{pkgVer}').");

                string vkUrl = WhisperSttService.BuildVulkanPackageDownloadUrl(pkgVer);
                Assert(vkUrl.StartsWith("https://api.nuget.org/v3-flatcontainer/whisper.net.runtime.vulkan/", StringComparison.Ordinal) &&
                       WhisperSttService.IsAllowedVulkanDownloadUri(new Uri(vkUrl)) &&
                       !WhisperSttService.IsAllowedVulkanDownloadUri(new Uri("https://huggingface.co/file.nupkg")) &&
                       !WhisperSttService.IsAllowedModelDownloadUri(new Uri(vkUrl)) &&
                       !WhisperSttService.IsAllowedVulkanDownloadUri(new Uri("http://api.nuget.org/pkg.nupkg")) &&
                       !WhisperSttService.IsAllowedVulkanDownloadUri(new Uri("https://1.2.3.4/pkg.nupkg")),
                    "Model and Vulkan download host allowlists must remain strictly isolated and HTTPS-only.");

                using var vkScope = new TempTestDir("v121_whisper_vulkan");
                using var vkSvc = new WhisperSttService(vkScope.Path);
                string probePath = vkSvc.GetVulkanLibraryProbePath();
                string? probeDir = Path.GetDirectoryName(probePath);
                string winTarget = vkSvc.GetVulkanRuntimeDirectory("win-x64");
                Assert(probeDir is not null &&
                       string.Equals(Path.GetFullPath(winTarget), Path.GetFullPath(Path.Combine(probeDir, "runtimes", "vulkan", "win-x64")), StringComparison.OrdinalIgnoreCase),
                    "Vulkan probe path directory must align with Whisper.net NativeLibraryLoader runtimes/vulkan/<rid> layout.");

                string fakeWinPkg = vkScope.Combine("win-vulkan.nupkg");
                string evilEscaped = vkScope.Combine("evil.dll");
                using (var z = ZipFile.Open(fakeWinPkg, ZipArchiveMode.Create))
                {
                    byte[] payload = new byte[20_000];
                    foreach (string name in WhisperSttService.GetExpectedVulkanFiles("win-x64"))
                    {
                        using var s = z.CreateEntry($"build/win-x64/{name}").Open();
                        s.Write(payload);
                    }
                    // Foreign RID and Zip-Slip traversal entries must be ignored safely
                    using (var foreign = z.CreateEntry("build/linux-x64/libwhisper.so").Open())
                        foreign.Write(payload);
                    using (var slip = z.CreateEntry("build/win-x64/../../evil.dll").Open())
                        slip.Write(payload);
                }

                WhisperSttService.ExtractVulkanRuntimeFromNupkg(fakeWinPkg, winTarget, "win-x64");
                Assert(vkSvc.IsVulkanRuntimeInstalled("win-x64"), "Valid win-x64 Vulkan archive must satisfy IsVulkanRuntimeInstalled.");
                Assert(!File.Exists(evilEscaped) && Directory.GetFiles(winTarget).Length == 5,
                    "ExtractVulkanRuntimeFromNupkg must extract only the 5 allowlisted RID binaries and block Zip-Slip.");

                // Linux RID archive check
                string fakeLinuxPkg = vkScope.Combine("linux-vulkan.nupkg");
                string linuxTarget = vkSvc.GetVulkanRuntimeDirectory("linux-x64");
                using (var z = ZipFile.Open(fakeLinuxPkg, ZipArchiveMode.Create))
                {
                    byte[] payload = new byte[20_000];
                    foreach (string name in WhisperSttService.GetExpectedVulkanFiles("linux-x64"))
                    {
                        using var s = z.CreateEntry($"build/linux-x64/{name}").Open();
                        s.Write(payload);
                    }
                }
                WhisperSttService.ExtractVulkanRuntimeFromNupkg(fakeLinuxPkg, linuxTarget, "linux-x64");
                Assert(vkSvc.IsVulkanRuntimeInstalled("linux-x64"), "Valid linux-x64 Vulkan archive must satisfy IsVulkanRuntimeInstalled.");

                // Truncated/missing file package must fail closed without leaving partial target directory
                string badPkg = vkScope.Combine("bad-vulkan.nupkg");
                string badTarget = vkScope.Combine("bad-target", "runtimes", "vulkan", "win-x64");
                using (var z = ZipFile.Open(badPkg, ZipArchiveMode.Create))
                {
                    using var s = z.CreateEntry("build/win-x64/whisper.dll").Open();
                    s.Write(new byte[128]);
                }
                bool threwBad = false;
                try { WhisperSttService.ExtractVulkanRuntimeFromNupkg(badPkg, badTarget, "win-x64"); }
                catch (InvalidDataException) { threwBad = true; }
                Assert(threwBad && !Directory.Exists(badTarget),
                    "ExtractVulkanRuntimeFromNupkg must reject truncated/incomplete packages without leaving partial output.");

                // Pure runtime selection matrix
                var selOff = WhisperSttService.ResolveRuntimeSelection(false, true, true, false, null, probePath);
                var selMissing = WhisperSttService.ResolveRuntimeSelection(true, false, true, false, null, probePath);
                var selNoLoader = WhisperSttService.ResolveRuntimeSelection(true, true, false, false, null, probePath);
                var selDisabled = WhisperSttService.ResolveRuntimeSelection(true, true, true, true, null, probePath);
                var selCpuLocked = WhisperSttService.ResolveRuntimeSelection(true, true, true, false, RuntimeLibrary.Cpu, probePath);
                var selVkOk = WhisperSttService.ResolveRuntimeSelection(true, true, true, false, null, probePath);
                var selVkReuse = WhisperSttService.ResolveRuntimeSelection(true, true, true, false, RuntimeLibrary.Vulkan, probePath);
                bool badVerThrew = false;
                try { WhisperSttService.BuildVulkanPackageDownloadUrl("../1.9.6"); }
                catch (ArgumentException) { badVerThrew = true; }
                Assert(badVerThrew, "BuildVulkanPackageDownloadUrl must reject path-traversal characters.");

                Assert(!selOff.TryVulkan && selOff.LibraryPath is null &&
                       !selMissing.TryVulkan &&
                       !selNoLoader.TryVulkan &&
                       !selDisabled.TryVulkan &&
                       !selCpuLocked.TryVulkan &&
                       selVkOk.TryVulkan && selVkOk.LibraryPath == probePath && selVkOk.Order.SequenceEqual([RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu]) &&
                       selVkReuse.TryVulkan,
                    "ResolveRuntimeSelection must fall back to CPU unless opt-in, installed, loader-ready, not disabled, and compatible with LoadedLibrary.");
            }

            // v1.2.0 Pass-3: AiConfigProposalManager accepts & applies WhisperModelId="small" and AiCopilotService respects pre-cancelled externalCt
            using (var p3Scope = new TempTestDir("v120_pass3_ai"))
            {
                var p3Cfg = new ConfigService(p3Scope.Combine("cfg.json"));
                p3Cfg.Current.EnableAiCopilot = true;
                p3Cfg.Current.WhisperModelId = "tiny";
                using var p3Galpedia = new GalpediaService();
                using var p3Fx = new TestAiQueryFixture(p3Cfg, p3Galpedia);
                string smallReply = "Proposing. [[PROPOSE_CONFIG|WhisperModelId|small|Switch to Small Whisper model?]]";
                p3Fx.Ai.ExtractConfigProposals(ref smallReply);
                var props = p3Fx.Ai.GetPendingConfigProposals();
                Assert(props.Count == 1 && props[0].Value == "small",
                    "AiConfigProposalManager must accept and normalize WhisperModelId='small'.");
                var (applied, _) = p3Fx.Ai.ApplyConfigProposal(props[0].Id);
                Assert(applied && p3Cfg.Current.WhisperModelId == "small",
                    "AiConfigProposalManager must apply WhisperModelId='small' to AppConfig.");

                using var cancelledCts = new CancellationTokenSource();
                cancelledCts.Cancel();
                var (askOk, askReply) = p3Fx.Ai.AskAsync("status", externalCt: cancelledCts.Token).GetAwaiter().GetResult();
                var (voiceOk, _, voiceReply) = p3Fx.Ai.AskWithAudioWavAsync(BuildTestWavWithListChunk(16000, 1600), externalCt: cancelledCts.Token).GetAwaiter().GetResult();
                Assert(!askOk && string.IsNullOrEmpty(askReply) && !voiceOk && string.IsNullOrEmpty(voiceReply),
                    "AskAsync and AskWithAudioWavAsync must return cleanly on pre-cancelled externalCt.");
            }

            // v1.2.0 M2: Vocal-band VAD rejects loud 80 Hz engine rumble and accepts speech-band signal
            {
                byte[] rumble = BuildSinePcm16(80.0, 0.25, 16000, 1600);
                var rumbleF = AudioPlaybackHelper.AnalyzeVoiceFramePcm16(rumble, 16000);
                Assert(!AudioPlaybackHelper.IsVoiceActivityFrame(rumbleF, 0.015),
                    $"80 Hz sub-bass rumble must be rejected by vocal-band VAD (vocalRatio={rumbleF.VocalBandRatio:F3}).");

                byte[] speechTone = BuildDualSinePcm16(700.0, 1400.0, 0.12, 16000, 1600);
                var speechF = AudioPlaybackHelper.AnalyzeVoiceFramePcm16(speechTone, 16000);
                Assert(speechF.VocalBandRatio > 0.5 && AudioPlaybackHelper.IsVoiceActivityFrame(speechF, 0.015),
                    $"Speech-band tone must pass vocal-band VAD (rms={speechF.Rms:F3}, vocalRms={speechF.VocalRms:F3}, zcr={speechF.Zcr:F3}, vocalRatio={speechF.VocalBandRatio:F3}).");

                // Deep male close-mic voice & USB mic DC-bias speech must NOT be falsely rejected
                byte[] maleVoice = BuildMultiSinePcm16([120.0, 240.0, 480.0, 900.0], 0.14, 16000, 1600, dcOffset: 0.0);
                var maleF = AudioPlaybackHelper.AnalyzeVoiceFramePcm16(maleVoice, 16000);
                Assert(AudioPlaybackHelper.IsVoiceActivityFrame(maleF, 0.015),
                    $"Deep male voice must pass vocal-band VAD (vocalRms={maleF.VocalRms:F3}, zcr={maleF.Zcr:F3}, vocalRatio={maleF.VocalBandRatio:F3}).");

                byte[] dcBiasedSpeech = BuildMultiSinePcm16([350.0, 900.0, 1600.0], 0.12, 16000, 1600, dcOffset: 0.04);
                var dcF = AudioPlaybackHelper.AnalyzeVoiceFramePcm16(dcBiasedSpeech, 16000);
                Assert(AudioPlaybackHelper.IsVoiceActivityFrame(dcF, 0.015),
                    $"DC-biased speech must pass vocal-band VAD (vocalRms={dcF.VocalRms:F3}, zcr={dcF.Zcr:F3}, vocalRatio={dcF.VocalBandRatio:F3}).");
            }

            // v1.2.0 M3: Piper ExtractTarGzSafely extracts valid files + intra-dir SONAME symlinks and rejects Tar-Slip/hardlink/byte cap
            using (var tarScope = new TempTestDir("piper_tar"))
            {
                string goodTar = tarScope.Combine("good.tar.gz");
                CreateTestTarGz(goodTar, [("piper/hello.txt", "ok"u8.ToArray()), ("piper/libtest.so.1", "sobytes"u8.ToArray())],
                    symlinks: [("piper/libtest.so", "libtest.so.1")]);
                string outGood = tarScope.Combine("out_good");
                Directory.CreateDirectory(outGood);
                PiperTtsService.ExtractTarGzSafely(goodTar, outGood, 16, 1024);
                Assert(File.ReadAllText(Path.Combine(outGood, "piper", "hello.txt")) == "ok" &&
                       File.ReadAllText(Path.Combine(outGood, "piper", "libtest.so")) == "sobytes",
                    "ExtractTarGzSafely must extract valid regular files and intra-directory SONAME symlinks.");

                string badSymTar = tarScope.Combine("badsym.tar.gz");
                CreateTestTarGz(badSymTar, [("piper/libtest.so.1", "so"u8.ToArray())],
                    symlinks: [("piper/escape.so", "../outside.so")]);
                bool badSymBlocked = false;
                try { PiperTtsService.ExtractTarGzSafely(badSymTar, tarScope.Combine("out_badsym"), 16, 1024); }
                catch (InvalidDataException) { badSymBlocked = true; }
                Assert(badSymBlocked, "ExtractTarGzSafely must reject escaping symlinks.");

                string badHardTar = tarScope.Combine("badhard.tar.gz");
                CreateTestTarGzWithHardLink(badHardTar, "piper/a.txt", "piper/b.txt");
                bool hardBlocked = false;
                try { PiperTtsService.ExtractTarGzSafely(badHardTar, tarScope.Combine("out_hard"), 16, 1024); }
                catch (InvalidDataException) { hardBlocked = true; }
                Assert(hardBlocked, "ExtractTarGzSafely must reject hard-link entries.");

                string badTar = tarScope.Combine("slip.tar.gz");
                CreateTestTarGz(badTar, [("../evil.txt", "bad"u8.ToArray())]);
                bool slipBlocked = false;
                try { PiperTtsService.ExtractTarGzSafely(badTar, tarScope.Combine("out_bad"), 16, 1024); }
                catch (InvalidDataException) { slipBlocked = true; }
                Assert(slipBlocked, "ExtractTarGzSafely must reject Tar-Slip '../' entries.");

                bool sizeBlocked = false;
                try { PiperTtsService.ExtractTarGzSafely(goodTar, tarScope.Combine("out_cap"), 16, 1); }
                catch (InvalidDataException) { sizeBlocked = true; }
                Assert(sizeBlocked, "ExtractTarGzSafely must enforce maxUncompressedBytes.");
            }

            {
                var silence = new NAudio.Wave.SilenceProvider(NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(44100, 2)).ToSampleProvider();
                var dsp = new CockpitRadioService.RadioDspSampleProvider(silence, "hifi", 1.0f, initialSquelchMs: 0);
                dsp.TriggerStaticBurst(600);
                float[] dspBuf = new float[2048];
                bool allFinite = true;
                for (int iter = 0; iter < 30; iter++)
                {
                    dsp.Read(dspBuf);
                    for (int s = 0; s < dspBuf.Length; s++)
                    {
                        if (!float.IsFinite(dspBuf[s]))
                        {
                            allFinite = false;
                            break;
                        }
                    }
                    if (!allFinite)
                        break;
                }
                Assert(allFinite, "RadioDspSampleProvider static burst must stay strictly finite across repeated buffers.");
            }

            using (var chunkGalnet = new GalnetService())
            using (var chunkReader = new GalnetVoiceReaderService(chunkGalnet, null))
            {
                string longBody = string.Join(" ", Enumerable.Repeat("Long supercruise broadcast sentence for chunked playback testing.", 20));
                chunkGalnet.SetArticlesForTest([new GalnetArticle("g2", "21 DEC 3312", "Long Bulletin", longBody)]);
                chunkReader.Play(0);
                Assert(chunkReader.CurrentSnapshot.IsPlaying, "Multi-chunk GalnetVoiceReaderService.Play(0) must enter Playing.");
                chunkReader.TogglePause();
                Assert(chunkReader.CurrentSnapshot.IsPaused && !chunkReader.CurrentSnapshot.IsPlaying,
                    "Multi-chunk GalnetVoiceReaderService.TogglePause() must enter Paused.");
                chunkReader.TogglePause();
                Assert(chunkReader.CurrentSnapshot.IsPlaying && !chunkReader.CurrentSnapshot.IsPaused,
                    "Multi-chunk GalnetVoiceReaderService.TogglePause() resume must return to Playing.");
                chunkReader.Stop();
                Assert(!chunkReader.CurrentSnapshot.IsPlaying && !chunkReader.CurrentSnapshot.IsPaused,
                    "Multi-chunk GalnetVoiceReaderService.Stop() must leave reader idle.");
            }

            {
                alerts.NotifyCanopyBreachProtocol(new CanopyBreachSnapshot(
                    Active: true,
                    LifeSupportGrade: "D",
                    MaxOxygenSeconds: 450,
                    RemainingSeconds: 420,
                    RemainingDisplay: "7:00",
                    SynthesisChargesAvailable: 2,
                    IronCount: 4,
                    NickelCount: 2,
                    RepairSearchAttempted: true,
                    NearestRepairSystem: "Sol",
                    NearestRepairStation: "Abraham Lincoln",
                    NearestRepairDistanceLy: 0.0,
                    WithinSingleJump: true,
                    GuidanceText: "Breach test"));
                using (var loadDoc = JsonDocument.Parse("""{"event":"LoadGame","Commander":"Test"}"""))
                    hub.Publish(new GameJournalEvent("LoadGame", DateTimeOffset.UtcNow, loadDoc.RootElement.Clone(), IsHistorical: false));
                watcher.ApplyCapiEnrichment(s =>
                {
                    s.HasStatusTelemetry = true;
                    s.RawFlags = (uint)EliteStatusFlags.InMainShip;
                    s.RawFlags2 = (uint)EliteStatusFlags2.None;
                });
                watcher.InjectReplayFrame("Status", """{"timestamp":"2026-12-21T12:00:00Z","event":"Status","Flags":16777216,"Flags2":0}""");
                watcher.ApplyCapiEnrichment(s =>
                {
                    s.HasStatusTelemetry = true;
                    s.CockpitBreached = true;
                    s.RawFlags = (uint)EliteStatusFlags.InMainShip;
                });
                // Clear canopy-breach check via LoadGame reset: if _canopyProtocolBannerActive had stayed true, re-trigger would be skipped
                Assert(alerts.ActiveAlerts.Any(a => a.AlertId == "cockpit-breach"),
                    "AlertService must re-trigger 'cockpit-breach' after LoadGame resets canopy protocol banner state.");
            }

            // 5g. Block 3 (v1.2.0) audit regressions: PATH CWE-426, AnomalyDetectionOptions parity, WAV sequence synthesis, error-lock dedup
            {
                string validDir = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
                string badPathEnv = string.Join(Path.PathSeparator, [".", "rel/piper", validDir]);
                string? resolvedPiper = PiperTtsService.FindExecutableInPathEnv(badPathEnv, "piper", static _ => true);
                Assert(string.Equals(resolvedPiper, Path.Combine(validDir, "piper"), StringComparison.Ordinal),
                    $"PiperTtsService.FindExecutableInPathEnv must skip relative PATH entries (got '{resolvedPiper}').");

                var anomCfg = new AppConfig
                {
                    EnableAnomalyPredictor = true,
                    AnomalyHighGravityThresholdG = 2.5,
                    AnomalyEccentricityThreshold = 0.80,
                    AnomalyEnableShepherdMoons = false,
                    AnomalyEnableRingGrazing = true,
                    AnomalyEnableHeliumRichBoxel = false
                };
                var testBody = new ExplorationBodyItem
                {
                    Id = "b1",
                    SystemName = "TestSys",
                    BodyName = "TestSys 1",
                    Landable = true,
                    SurfaceGravity = 3.2 * 9.80665,
                    Eccentricity = 0.82
                };
                var viaCfg = ExplorationAnomalyEngine.EvaluateBodyAnomalies(testBody, [testBody], anomCfg, "en-GB");
                var viaOpts = ExplorationAnomalyEngine.EvaluateBodyAnomalies(
                    testBody,
                    [testBody],
                    ExplorationAnomalyEngine.AnomalyDetectionOptions.FromConfig(anomCfg),
                    "en-GB");
                Assert(viaCfg.Count == viaOpts.Count && viaCfg.Zip(viaOpts).All(p => p.First == p.Second),
                    "AnomalyDetectionOptions overload must produce identical results to AppConfig overload.");
                var disabledOpts = new ExplorationAnomalyEngine.AnomalyDetectionOptions(
                    EnableAnomalyPredictor: false,
                    HighGravityThresholdG: 2.5,
                    EccentricityThreshold: 0.80);
                var viaDisabled = ExplorationAnomalyEngine.EvaluateBodyAnomalies(testBody, [testBody], disabledOpts, "en-GB");
                Assert(!viaDisabled.Any(static h => h.IsCritical),
                    "AnomalyDetectionOptions with EnableAnomalyPredictor=false must not emit critical anomalies.");

                byte[] toneWav = AlertSoundService.SynthesizeInstrumentSequenceBytes([(880.0, 100)], gapMs: 0);
                Assert(toneWav.Length == 44 + 2205 * 2 &&
                       toneWav.AsSpan(0, 4).SequenceEqual("RIFF"u8) &&
                       toneWav.AsSpan(8, 4).SequenceEqual("WAVE"u8),
                    $"SynthesizeInstrumentSequenceBytes must emit valid 4454-byte PCM16 WAV (got {toneWav.Length}).");

                int beforeErrs = alerts.Alerts.Count(static a => a.AlertId == "external-service-error" && a.Message.Contains("Block3TestSvc", StringComparison.Ordinal));
                alerts.ReportExternalServiceError("Block3TestSvc", "timeout");
                alerts.ReportExternalServiceError("Block3TestSvc", "timeout");
                int afterDupErrs = alerts.Alerts.Count(static a => a.AlertId == "external-service-error" && a.Message.Contains("Block3TestSvc", StringComparison.Ordinal));
                Assert(afterDupErrs == beforeErrs + 1,
                    "AlertService.ReportExternalServiceError must deduplicate repeated identical failures.");
                alerts.ClearExternalServiceError("Block3TestSvc");
                alerts.ReportExternalServiceError("Block3TestSvc", "timeout");
                int afterClearErrs = alerts.Alerts.Count(static a => a.AlertId == "external-service-error" && a.Message.Contains("Block3TestSvc", StringComparison.Ordinal));
                Assert(afterClearErrs == beforeErrs + 2,
                    "AlertService.ClearExternalServiceError must allow re-reporting after recovery.");
            }
        }
    }

    private static byte[] BuildTestStereoWav(int sampleRate, int frames, bool streamingDataSize)
    {
        int dataBytes = frames * 4;
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((ushort)1);
        bw.Write((ushort)2);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 4);
        bw.Write((ushort)4);
        bw.Write((ushort)16);
        bw.Write("data"u8);
        bw.Write(streamingDataSize ? 0xFFFFFFFFu : (uint)dataBytes);
        for (int i = 0; i < frames; i++)
        {
            short v = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / sampleRate) * 6000);
            bw.Write(v);
            bw.Write((short)-v);
        }
        return ms.ToArray();
    }

    private static byte[] BuildTestWavWithListChunk(int sampleRate, int samples)
    {
        int dataBytes = samples * 2;
        byte[] listPayload = "INFOINAM\x04\x00\x00\x00test"u8.ToArray();
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write("RIFF"u8);
        bw.Write(4 + (8 + 16) + (8 + listPayload.Length) + (8 + dataBytes));
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((ushort)1);
        bw.Write((ushort)1);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((ushort)2);
        bw.Write((ushort)16);
        bw.Write("LIST"u8);
        bw.Write(listPayload.Length);
        bw.Write(listPayload);
        bw.Write("data"u8);
        bw.Write(dataBytes);
        for (int i = 0; i < samples; i++)
            bw.Write((short)(Math.Sin(2.0 * Math.PI * 440.0 * i / sampleRate) * 8000));
        return ms.ToArray();
    }

    private static byte[] BuildSinePcm16(double freqHz, double amp, int sampleRate, int samples)
    {
        byte[] buf = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
        {
            short s = (short)Math.Clamp(Math.Sin(2.0 * Math.PI * freqHz * i / sampleRate) * amp * 32767.0, -32768, 32767);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(i * 2, 2), s);
        }
        return buf;
    }

    private static byte[] BuildDualSinePcm16(double f1, double f2, double amp, int sampleRate, int samples)
    {
        byte[] buf = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
        {
            double v = 0.5 * (Math.Sin(2.0 * Math.PI * f1 * i / sampleRate) + Math.Sin(2.0 * Math.PI * f2 * i / sampleRate));
            short s = (short)Math.Clamp(v * amp * 32767.0, -32768, 32767);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(i * 2, 2), s);
        }
        return buf;
    }

    private static byte[] BuildMultiSinePcm16(double[] freqsHz, double amp, int sampleRate, int samples, double dcOffset)
    {
        byte[] buf = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
        {
            double v = 0;
            for (int f = 0; f < freqsHz.Length; f++)
                v += Math.Sin(2.0 * Math.PI * freqsHz[f] * i / sampleRate);
            v = (v / freqsHz.Length * amp) + dcOffset;
            short s = (short)Math.Clamp(v * 32767.0, -32768, 32767);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(i * 2, 2), s);
        }
        return buf;
    }

    private static void CreateTestTarGz(string path, (string Name, byte[] Data)[] entries, (string Name, string LinkTarget)[]? symlinks = null)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var gz = new System.IO.Compression.GZipStream(fs, System.IO.Compression.CompressionLevel.Fastest);
        using var tar = new System.Formats.Tar.TarWriter(gz, System.Formats.Tar.TarEntryFormat.Pax);
        foreach (var (name, data) in entries)
        {
            var entry = new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, name)
            {
                DataStream = new MemoryStream(data, writable: false)
            };
            tar.WriteEntry(entry);
        }
        if (symlinks is not null)
        {
            foreach (var (name, linkTarget) in symlinks)
            {
                var sym = new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.SymbolicLink, name)
                {
                    LinkName = linkTarget
                };
                tar.WriteEntry(sym);
            }
        }
    }

    private static void CreateTestTarGzWithHardLink(string path, string fileName, string linkName)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var gz = new System.IO.Compression.GZipStream(fs, System.IO.Compression.CompressionLevel.Fastest);
        using var tar = new System.Formats.Tar.TarWriter(gz, System.Formats.Tar.TarEntryFormat.Pax);
        tar.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, fileName)
        {
            DataStream = new MemoryStream("x"u8.ToArray(), writable: false)
        });
        tar.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.HardLink, linkName)
        {
            LinkName = fileName
        });
    }
}
