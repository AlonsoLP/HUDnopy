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
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using HUDnopy.Localization;
using HUDnopy.Models;
using HUDnopy.Services;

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
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_alert_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var cfgSvc = new ConfigService();
            cfgSvc.Current.JournalFolderPath = tempDir;
            cfgSvc.Current.CaptureUnhandledEvents = false;
            var bindings = new BindingsService(cfgSvc);
            var inputSim = new InputSimulatorService(bindings, cfgSvc);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfgSvc, inputSim, hub);
            var alerts = new AlertService(cfgSvc, watcher, hub);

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
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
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
        Assert(swText.Contains("/ws", StringComparison.Ordinal) && swText.Contains("/api/", StringComparison.Ordinal),
            "PWA service worker must bypass live /ws and /api/ endpoints.");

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
        string radioTempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_v050_radio_{Guid.NewGuid():N}");
        Directory.CreateDirectory(radioTempDir);
        try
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
        finally
        {
            try { Directory.Delete(radioTempDir, recursive: true); } catch { }
        }

        // 5. NAudio 3.3 Master Mixer, Voice DSP normalization & Device enumeration
        var mixCfg = new AppConfig { AudioMasterVolumePercent = 50, AudioVoiceVolumePercent = 80, AlertSoundVolumePercent = 60, RadioVolumePercent = 100 };
        Assert(Math.Abs(AudioPlaybackHelper.ComputeChannelGain(mixCfg, "voice") - 0.4f) < 0.001f, "Expected 0.5 * 0.8 = 0.4 voice gain.");
        mixCfg.AudioMasterMuted = true;
        Assert(AudioPlaybackHelper.ComputeChannelGain(mixCfg, "radio") == 0f, "Master mute must zero all channels.");
        Assert(AudioPlaybackHelper.NormalizeVoiceDspMode("helmet") == "eva" && AudioPlaybackHelper.NormalizeVoiceDspMode("ship") == "covas", "Voice DSP mode normalization failed.");
        Assert(AudioPlaybackHelper.GetOutputDevices().Count >= 1, "Expected at least default output device entry.");
    }

    private static Task TestBlockBAlertsAudioAndRadioHardeningAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hudnopy_blockb_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string cfgPath = Path.Combine(tempDir, "config.json");
        try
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
            var inputSim = new InputSimulatorService(bindings, cfg);
            var hub = new GameEventHub();
            using var watcher = new EliteFileWatcherService(cfg, inputSim, hub);
            var alerts = new AlertService(cfg, watcher, hub);
            watcher.RefreshStateForTest();

            var raisedIds = new List<string>();
            alerts.AlertRaised += a => raisedIds.Add(a.AlertId);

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

            // 7. IDisposable cleanup on AlertSoundService & AlertSpeechService
            using var soundSvc = new AlertSoundService(alerts, cfg);
            using var piperSvc = new PiperTtsService();
            using var speechSvc = new AlertSpeechService(alerts, cfg, piperSvc);
            using var whisperSvc = new WhisperSttService();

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
            Task.WaitAll(concurrentTasks.ToArray());

            return Task.CompletedTask;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
