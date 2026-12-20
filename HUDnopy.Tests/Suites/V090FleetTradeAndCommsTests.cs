// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Tests/Suites/V090FleetTradeAndCommsTests.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: v0.9.0 regression suites #69-#72: privacy, bulk tax, ZIP archiver, stored modules, integrity, passengers, mining respawns, astrophoto, and comms.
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
    private static async Task TestV090StreamerPrivacyBulkSalesTaxAndJournalArchiverAsync()
    {
        using var tempScope = new TempTestDir("v090_b1");
        string tempDir = tempScope.Path;
        string journalDir = Path.Combine(tempDir, "Journals");
        Directory.CreateDirectory(journalDir);

        // Seed 2 old monthly logs (2025-01) and 5 recent logs (matching min-5 config floor) + Status/Cargo/Market files
        string oldJan1 = Path.Combine(journalDir, "Journal.2025-01-10T100000.01.log");
        string oldJan2 = Path.Combine(journalDir, "Journal.2025-01-12T100000.01.log");
        string recentLog = Path.Combine(journalDir, "Journal.2026-12-10T100000.01.log");
        string[] extraRecentLogs =
        [
            Path.Combine(journalDir, "Journal.2026-12-06T100000.01.log"),
            Path.Combine(journalDir, "Journal.2026-12-07T100000.01.log"),
            Path.Combine(journalDir, "Journal.2026-12-08T100000.01.log"),
            Path.Combine(journalDir, "Journal.2026-12-09T100000.01.log")
        ];

        File.WriteAllLines(oldJan1, new[]
        {
            """{"timestamp":"2025-01-10T10:00:00Z","event":"Fileheader","part":1,"language":"English/UK"}""",
            """{"timestamp":"2025-01-10T10:00:01Z","event":"Commander","FID":"F9991111","Name":"SecretPilot"}""",
            """{"timestamp":"2025-01-10T10:00:02Z","event":"LoadGame","FID":"F9991111","Commander":"SecretPilot","Ship":"Mandalay","Ship_Localised":"Mandalay","ShipIdent":"SP-01"}""",
            """{"timestamp":"2025-01-10T10:05:00Z","event":"FSDJump","StarSystem":"Raxxla Prime","SystemAddress":123456789,"StarPos":[120.5,-45.25,310.0],"JumpDist":45.0}""",
            """{"timestamp":"2025-01-10T10:06:00Z","event":"Scan","BodyName":"Raxxla Prime 1","SystemAddress":123456789,"PlanetClass":"Earthlike body","WasDiscovered":false}"""
        });
        File.WriteAllLines(oldJan2, new[]
        {
            """{"timestamp":"2025-01-12T10:00:00Z","event":"Fileheader","part":1,"language":"English/UK"}""",
            """{"timestamp":"2025-01-12T10:00:01Z","event":"Commander","FID":"F9991111","Name":"SecretPilot"}""",
            """{"timestamp":"2025-01-12T10:01:00Z","event":"CarrierStats","CarrierID":999,"Callsign":"SEC-99","Name":"Shadow Carrier","FuelLevel":500,"SpaceUsage":{"TotalCapacity":25000,"FreeSpace":20000},"Finance":{"CarrierBalance":100000000,"ReserveBalance":0,"AvailableBalance":100000000}}""",
            """{"timestamp":"2025-01-12T10:02:00Z","event":"SellExplorationData","Systems":["Raxxla Prime"],"TotalEarnings":1500000}"""
        });
        foreach (string extraLog in extraRecentLogs)
        {
            File.WriteAllLines(extraLog, new[]
            {
                """{"timestamp":"2026-12-08T10:00:00Z","event":"Fileheader","part":1,"language":"English/UK"}""",
                """{"timestamp":"2026-12-08T10:00:01Z","event":"Commander","FID":"F9991111","Name":"SecretPilot"}"""
            });
            File.SetLastWriteTimeUtc(extraLog, DateTime.UtcNow.AddDays(-1));
        }
        File.WriteAllLines(recentLog, new[]
        {
            """{"timestamp":"2026-12-10T10:00:00Z","event":"Fileheader","part":1,"language":"English/UK"}""",
            """{"timestamp":"2026-12-10T10:00:01Z","event":"Commander","FID":"F9991111","Name":"SecretPilot"}""",
            """{"timestamp":"2026-12-10T10:00:02Z","event":"LoadGame","FID":"F9991111","Commander":"SecretPilot","Ship":"Mandalay","Ship_Localised":"Mandalay","ShipName":"Stardust","ShipIdent":"SP-01","Credits":95000000}""",
            """{"timestamp":"2026-12-10T10:00:05Z","event":"Location","Docked":true,"StarSystem":"Jameson System","SystemAddress":987654321,"StarPos":[10.0,20.0,30.0],"Body":"Jameson Planet","StationName":"Jameson Memorial","StationType":"Orbis"}""",
            """{"timestamp":"2026-12-10T10:01:00Z","event":"Docked","StationName":"Jameson Memorial","StationType":"Orbis","StarSystem":"Jameson System","MarketID":3228826880}"""
        });

        DateTime oldTimestampUtc = DateTime.UtcNow.AddDays(-90);
        File.SetLastWriteTimeUtc(oldJan1, oldTimestampUtc);
        File.SetLastWriteTimeUtc(oldJan2, oldTimestampUtc);
        File.SetLastWriteTimeUtc(recentLog, DateTime.UtcNow);

        File.WriteAllText(Path.Combine(journalDir, "Status.json"), """{"timestamp":"2026-12-10T10:01:05Z","event":"Status","Flags":1,"Flags2":0,"Fuel":{"FuelMain":32.0,"FuelReservoir":0.5}}""");
        File.WriteAllText(Path.Combine(journalDir, "Cargo.json"), """
        {
          "timestamp":"2026-12-10T10:01:05Z",
          "event":"Cargo",
          "Vessel":"Ship",
          "Count":110,
          "Inventory":[
            {"Name":"platinum","Name_Localised":"Platinum","Count":60,"Stolen":0},
            {"Name":"painite","Name_Localised":"Painite","Count":30,"Stolen":0},
            {"Name":"gold","Name_Localised":"Gold","Count":20,"Stolen":0}
          ]
        }
        """);
        File.WriteAllText(Path.Combine(journalDir, "Market.json"), """
        {
          "timestamp":"2026-12-10T10:01:05Z",
          "event":"Market",
          "MarketID":3228826880,
          "StationName":"Jameson Memorial",
          "StarSystem":"Jameson System",
          "Items":[
            {"Name":"$platinum_name;","Name_Localised":"Platinum","Category":"","BuyPrice":0,"SellPrice":275000,"MeanPrice":250000,"Stock":0,"Demand":100},
            {"Name":"$painite_name;","Name_Localised":"Painite","Category":"","BuyPrice":0,"SellPrice":210000,"MeanPrice":200000,"Stock":0,"Demand":100},
            {"Name":"$gold_name;","Name_Localised":"Gold","Category":"","BuyPrice":0,"SellPrice":48000,"MeanPrice":45000,"Stock":0,"Demand":100}
          ]
        }
        """);

        using var httpScope = new MockHttpScope(req =>
        {
            if (req.RequestUri is not null &&
                req.RequestUri.Host.Equals("api.ardent-insight.com", StringComparison.OrdinalIgnoreCase))
            {
                const string ardentJson = """
                [
                  {"stationName":"Low Demand Hub","systemName":"Alpha","sellPrice":280000,"demand":80,"distance":5.2,"stationType":"Orbis"},
                  {"stationName":"High Demand Megaship","systemName":"Beta","sellPrice":265000,"demand":400,"distance":14.5,"stationType":"Orbis"}
                ]
                """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(ardentJson, Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var cfg = CreateIsolatedConfig(tempDir);
        cfg.Current.JournalFolderPath = journalDir;
        cfg.Current.EnableObsOverlay = true;
        cfg.Current.EnableArdentMarketApi = true;
        cfg.Current.EnableAiCopilot = true;
        cfg.Current.AiActiveProvider = "gemini";
        cfg.Current.AiGeminiApiKey = "stub-key";
        cfg.Current.AiSpeakReplies = false;
        cfg.Current.JournalArchiveRetainDays = 30;
        cfg.Current.JournalArchiveRetainMinFiles = 5;

        var privacySvc = new StreamerPrivacyService(cfg);
        using var archiverSvc = new JournalArchiverService(cfg);
        var stubAi = new StubAiProviderClient();

        string? sanitizedTtsText = null;
        await using var webScope = await TestWebServerScope.StartAsync(
            cfg,
            accessMode: "local",
            providerClient: stubAi,
            attachWithStack: (stack, srv) =>
            {
                stack.Alerts.StreamerPrivacy = privacySvc;
                stack.Speech.TextSanitizer = text =>
                {
                    sanitizedTtsText = privacySvc.RedactFreeText(text, stack.Watcher.State, "tts");
                    return sanitizedTtsText;
                };
                stack.Ai.StreamerPrivacy = privacySvc;
                srv.StreamerPrivacy = privacySvc;
                srv.JournalArchiver = archiverSvc;
            });

        var watcher = webScope.Stack.Watcher;
        watcher.RefreshStateForTest();
        var rawState = watcher.State;

        // 1. Bulk Sales Tax Evaluator (25% warn / 50% critical, undocked / carrier / zero-demand skips)
        var bulkSnap = BulkSalesTaxEvaluator.Evaluate(rawState);
        string bulkJson = JsonSerializer.Serialize(bulkSnap, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert(bulkSnap.HasWarnings && bulkSnap.HasCritical && bulkSnap.AffectedCount == 2 &&
               bulkSnap.Items[0].CommodityKey.Contains("platinum", StringComparison.OrdinalIgnoreCase) &&
               bulkSnap.Items[0].Severity == "critical" &&
               bulkSnap.Items[0].RecommendedMinDemand == 240 &&
               bulkSnap.Items[1].CommodityKey.Contains("painite", StringComparison.OrdinalIgnoreCase) &&
               bulkSnap.Items[1].Severity == "warning" &&
               bulkJson.Contains("\"demandPercentDisplay\":", StringComparison.Ordinal) &&
               bulkJson.Contains("\"recommendedMinDemandDisplay\":", StringComparison.Ordinal),
            $"BulkSalesTaxEvaluator mismatch: hasWarn={bulkSnap.HasWarnings}, count={bulkSnap.AffectedCount}, summary='{bulkSnap.Summary}'");

        var undockedCopy = rawState.Snapshot();
        undockedCopy.RawFlags &= ~(uint)EliteStatusFlags.Docked;
        Assert(!BulkSalesTaxEvaluator.Evaluate(undockedCopy).HasWarnings, "Undocked ship must not report Bulk Sales Tax.");

        var carrierCopy = rawState.Snapshot();
        carrierCopy.DockedStationType = "FleetCarrier";
        Assert(!BulkSalesTaxEvaluator.Evaluate(carrierCopy).HasWarnings, "FleetCarrier market must not report Bulk Sales Tax.");

        // Alert #80 firing + deduplication + clear on undock
        var taxAlerts = webScope.Stack.Alerts.Alerts.Where(a => a.AlertId == "bulk-sales-tax").ToList();
        Assert(taxAlerts.Count == 1, $"Expected single bulk-sales-tax alert after refresh, got {taxAlerts.Count}.");
        watcher.RefreshStateForTest();
        Assert(webScope.Stack.Alerts.Alerts.Count(a => a.AlertId == "bulk-sales-tax") == 1,
            "Repeated docked telemetry must deduplicate bulk-sales-tax alert.");

        // ArdentMarketService minDemand filter (>= 240 keeps only High Demand Megaship)
        using var ardentSvc = new ArdentMarketService(cfg, watcher);
        var (ardOk, ardOffers, ardMsg) = await ardentSvc.SearchCommodityAsync("platinum", mode: "sell", minDemand: 240);
        Assert(ardOk && ardOffers.Count == 1 && ardOffers[0].StationName == "High Demand Megaship",
            $"Ardent minDemand=240 filter failed (ok={ardOk}, count={ardOffers.Count}, msg='{ardMsg}').");

        // Zero-LLM AI Copilot Bulk Sales Tax query
        var (aiBulkOk, aiBulkReply) = await webScope.Stack.Ai.AskAsync("bulk sales tax", speakOverride: false);
        Assert(aiBulkOk &&
               aiBulkReply.Contains("Platinum", StringComparison.OrdinalIgnoreCase) &&
               stubAi.TextCalls.Count == 0,
            $"Zero-LLM bulk sales tax query failed (ok={aiBulkOk}, reply='{aiBulkReply}', calls={stubAi.TextCalls.Count}).");

        // 2. Streamer Privacy Mode (obs-only vs global, immutable clone, Alert/TTS redaction, Zero-LLM toggle, REST & OBS)
        rawState.Carrier = new CarrierState { Name = "Shadow Carrier", Callsign = "SEC-99", System = "Jameson System", Destination = "Colonia", Balance = 5_000_000_000 };
        rawState.CurrentTarget = new TargetShipState { PilotName = "CMDR Victim", Faction = "Secret Wing" };
        rawState.ApproachBodyName = "Shinrarta Dezhra A 1";
        rawState.ShipRebuyCost = 12_345_678;
        rawState.CargoValueAtRiskCredits = 987_654;
        rawState.CarrierMaterialsStation = "SEC-99 Bartender";
        rawState.Outfitting = new OutfittingSnapshot { StationName = "Jameson Memorial", StarSystem = "Jameson System" };
        rawState.Shipyard = new ShipyardSnapshot { StationName = "Jameson Memorial", StarSystem = "Jameson System" };
        rawState.EdsmDiscoveryIntel = new EdsmSystemDiscoveryIntel { SystemName = "Jameson System", KnownBodiesCount = 10 };
        rawState.InaraProfile = new InaraCommanderProfile { CommanderName = "SecretPilot", SquadronName = "Secret Squadron" };
        rawState.SystemFactions = [new SystemFactionItem { Name = "Pilots Federation" }];
        rawState.NearestDssaCarriers = [new DssaCarrierItem("DSS-01", "DSSA Near", "Jameson System", "Inner Orion Spur", "Active", 12.3, 0, 0, 0)];
        rawState.ActiveMissions = [new MissionItem { Name = "Courier", DestinationSystem = "Jameson System", DestinationStation = "Jameson Memorial" }];
        rawState.StoredShips = [new StoredShipItem { ShipType = "Anaconda", StarSystem = "Jameson System", StationName = "Jameson Memorial" }];
        rawState.RecentEvents = [new JournalEntryItem { EventType = "FSDJump", Summary = "Jumped to Jameson System", SummaryArguments = ["Jameson System", 42] }];

        privacySvc.SetPrivacy(enabled: true, scope: "obs-only", hideLocation: true, hideCarrier: true, hideTargetsAndCmdr: true, hideCredits: true, redactAlertsAndTts: true);
        Assert(privacySvc.IsActiveForSurface("obs") &&
               !privacySvc.IsActiveForSurface("desktop") &&
               !privacySvc.IsActiveForSurface("web"),
            "obs-only scope must mask OBS without masking Desktop or Web.");

        privacySvc.SetPrivacy(enabled: true, scope: "global");
        Assert(privacySvc.IsActiveForSurface("desktop") &&
               privacySvc.IsActiveForSurface("web") &&
               privacySvc.IsActiveForSurface("obs") &&
               privacySvc.IsActiveForSurface("tts") &&
               privacySvc.IsActiveForSurface("TTS") &&
               privacySvc.IsActiveForSurface("ALERT"),
            "global scope must cover desktop, web, obs, and case-insensitive alert/tts.");

        var masked = privacySvc.CreateSanitizedSnapshot(rawState, "web");
        Assert(masked != rawState &&
               masked.CurrentSystem == StreamerPrivacyService.RedactedTag &&
               masked.StationName == StreamerPrivacyService.RedactedTag &&
               masked.BodyName == StreamerPrivacyService.RedactedTag &&
               masked.ApproachBodyName == StreamerPrivacyService.RedactedTag &&
               masked.StarPos is null &&
               masked.CommanderName == StreamerPrivacyService.MaskedCmdr &&
               masked.InaraProfile is null &&
               masked.EdsmDiscoveryIntel is null &&
               masked.SystemFactions.Count == 0 &&
               masked.NearestDssaCarriers.Count == 0 &&
               masked.Outfitting.StationName == StreamerPrivacyService.RedactedTag &&
               masked.Shipyard.StationName == StreamerPrivacyService.RedactedTag &&
               masked.ActiveMissions[0].DestinationSystem == StreamerPrivacyService.RedactedTag &&
               masked.StoredShips[0].StarSystem == StreamerPrivacyService.RedactedTag &&
               masked.CarrierMaterialsStation == StreamerPrivacyService.RedactedTag &&
               !masked.RecentEvents[0].Summary.Contains("Jameson System", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(masked.RecentEvents[0].SummaryArguments[0]?.ToString(), "Jameson System", StringComparison.OrdinalIgnoreCase) &&
               masked.Carrier?.Name == StreamerPrivacyService.RedactedTag &&
               masked.Carrier?.Callsign == StreamerPrivacyService.MaskedCallsign &&
               masked.Carrier?.Balance == 0 &&
               masked.CurrentTarget?.PilotName == StreamerPrivacyService.RedactedTag &&
               masked.Credits == 0 &&
               masked.ShipRebuyCost == 0 &&
               masked.CargoValueAtRiskCredits == 0 &&
               rawState.CurrentSystem == "Jameson System" &&
               rawState.Credits == 95000000 &&
               rawState.ActiveMissions[0].DestinationSystem == "Jameson System" &&
               rawState.RecentEvents[0].Summary == "Jumped to Jameson System" &&
               Equals(rawState.RecentEvents[0].SummaryArguments[0], "Jameson System"),
            "StreamerPrivacyService must mask all clone fields without mutating raw ShipState.");

        // RedactFreeText prefix ordering & whole-word guard for short system names ("Sol" vs "Sol A 1" and "Solar")
        var shortSysState = new ShipState { CurrentSystem = "Sol", BodyName = "Sol A 1" };
        string shortRedacted = privacySvc.RedactFreeText("Solar flare over Sol A 1 near Sol", shortSysState, "alert");
        Assert(shortRedacted == "Solar flare over [HIDDEN] near [HIDDEN]",
            $"RedactFreeText must replace longest tokens first and avoid corrupting substrings of short tokens: '{shortRedacted}'.");

        // RedactFreeText + extended destination/carrier location tokens + isolated PrivacyChanged event
        var extLocState = new ShipState
        {
            DestinationName = "Hutton Orbital",
            DestinationBody = "Proxima Centauri",
            AssignedLandingStation = "Jameson Dock",
            Carrier = new CarrierState { System = "Colonia", Body = "Colonia 4" }
        };
        string extRedacted = privacySvc.RedactFreeText(
            "Heading to Hutton Orbital at Proxima Centauri (dock Jameson Dock), FC in Colonia orbiting Colonia 4",
            extLocState,
            "alert");
        Assert(!extRedacted.Contains("Hutton Orbital", StringComparison.OrdinalIgnoreCase) &&
               !extRedacted.Contains("Proxima Centauri", StringComparison.OrdinalIgnoreCase) &&
               !extRedacted.Contains("Jameson Dock", StringComparison.OrdinalIgnoreCase) &&
               !extRedacted.Contains("Colonia 4", StringComparison.OrdinalIgnoreCase) &&
               !extRedacted.Contains("Colonia", StringComparison.OrdinalIgnoreCase),
            $"RedactFreeText missed extended location tokens: '{extRedacted}'.");

        int privacyHits = 0;
        Action throwPriv = () => throw new InvalidOperationException("Simulated privacy listener error");
        Action okPriv = () => privacyHits++;
        privacySvc.PrivacyChanged += throwPriv;
        privacySvc.PrivacyChanged += okPriv;
        privacySvc.SetPrivacy(enabled: true);
        privacySvc.PrivacyChanged -= throwPriv;
        privacySvc.PrivacyChanged -= okPriv;
        Assert(privacyHits == 1, "StreamerPrivacyService.PrivacyChanged must isolate throwing subscribers.");

        // InputSimulatorService.SanitizeCommsMessage must not leave a trailing lone high surrogate at 160-char cap
        string emojiTail = new string('a', 159) + "🚀";
        string sanitizedEmoji = InputSimulatorService.SanitizeCommsMessage(emojiTail);
        Assert(sanitizedEmoji.Length == 159 && !char.IsHighSurrogate(sanitizedEmoji[^1]),
            $"SanitizeCommsMessage left a lone high surrogate (len={sanitizedEmoji.Length}).");

        // AppDiagnosticsLogger.RedactSecrets must redact standalone hostname without corrupting substrings inside words
        if (!string.IsNullOrWhiteSpace(Environment.MachineName) && Environment.MachineName.Length >= 3)
        {
            string host = Environment.MachineName;
            string hostSample = $"Connected to {host} while reading prefix{host}suffix";
            string hostRedacted = AppDiagnosticsLogger.RedactSecrets(hostSample);
            Assert(hostRedacted.Contains("[HOST]", StringComparison.Ordinal) &&
                   hostRedacted.Contains($"prefix{host}suffix", StringComparison.OrdinalIgnoreCase),
                $"RedactSecrets hostname word-boundary check failed: '{hostRedacted}'.");
        }

        // RedactFreeText + AlertSpeechService.TextSanitizer
        string redactedAlert = privacySvc.RedactFreeText("Arrived at Jameson System near Shadow Carrier", rawState, "alert");
        Assert(!redactedAlert.Contains("Jameson System", StringComparison.OrdinalIgnoreCase) &&
               !redactedAlert.Contains("Shadow Carrier", StringComparison.OrdinalIgnoreCase),
            $"RedactFreeText failed to mask sensitive tokens: '{redactedAlert}'.");

        webScope.Stack.Speech.SpeakCustomText("Docked at Jameson Memorial for SecretPilot");
        Assert(sanitizedTtsText is not null &&
               !sanitizedTtsText.Contains("Jameson Memorial", StringComparison.OrdinalIgnoreCase) &&
               !sanitizedTtsText.Contains("SecretPilot", StringComparison.OrdinalIgnoreCase),
            $"AlertSpeechService TextSanitizer did not redact TTS text: '{sanitizedTtsText}'.");

        // Zero-LLM AI Copilot Streamer Mode toggle
        var (aiPrivOk, _) = await webScope.Stack.Ai.AskAsync("modo streamer", speakOverride: false);
        Assert(aiPrivOk && !privacySvc.GetSettings().Enabled && stubAi.TextCalls.Count == 0,
            "Zero-LLM Streamer Mode command should toggle privacy OFF without LLM call.");

        // REST /api/privacy/streamer-mode & /api/obs-state
        using (var postPriv = new HttpRequestMessage(HttpMethod.Post, $"{webScope.BaseUrl}/api/privacy/streamer-mode"))
        {
            postPriv.Headers.Add("Origin", webScope.BaseUrl);
            postPriv.Content = new StringContent("""{"enabled":true,"scope":"global"}""", Encoding.UTF8, "application/json");
            using var postPrivRes = await webScope.Http.SendAsync(postPriv);
            Assert(postPrivRes.StatusCode == HttpStatusCode.OK, $"POST /api/privacy/streamer-mode returned {postPrivRes.StatusCode}");
        }

        string obsJson = await webScope.Http.GetStringAsync($"{webScope.BaseUrl}/api/obs-state");
        Assert(obsJson.Contains("\"privacyActive\":true", StringComparison.Ordinal) &&
               !obsJson.Contains("Jameson System", StringComparison.OrdinalIgnoreCase) &&
               !obsJson.Contains("Jameson Memorial", StringComparison.OrdinalIgnoreCase),
            $"/api/obs-state did not redact system/station when privacyActive=true: {obsJson}");

        // 3. Monthly Journal Auto-Archiver + Transparent ZIP Reading + Zip-Slip rejection + Restore
        var previewBefore = archiverSvc.PreviewArchive();
        Assert(previewBefore.CandidateFileCount == 2 &&
               previewBefore.MonthBucketCount == 1 &&
               previewBefore.RetainedRecentFiles == 5 &&
               previewBefore.ExistingArchiveCount == 0,
            $"Journal archive preview mismatch before archive: candidates={previewBefore.CandidateFileCount}, retained={previewBefore.RetainedRecentFiles}");

        DateTime expectedOldJan1Utc = File.GetLastWriteTimeUtc(oldJan1);

        using (var postArchRun = new HttpRequestMessage(HttpMethod.Post, $"{webScope.BaseUrl}/api/journals/archive/run"))
        {
            postArchRun.Headers.Add("Origin", webScope.BaseUrl);
            using var runRes = await webScope.Http.SendAsync(postArchRun);
            Assert(runRes.StatusCode == HttpStatusCode.OK, $"POST /api/journals/archive/run failed: {runRes.StatusCode}");
        }

        string expectedZipPath = Path.Combine(journalDir, JournalArchiverService.ArchiveSubfolderName, "HUDnopy-Journals-2025-01.zip");
        Assert(File.Exists(expectedZipPath) &&
               !File.Exists(oldJan1) &&
               !File.Exists(oldJan2) &&
               File.Exists(recentLog) &&
               File.Exists(Path.Combine(journalDir, "Status.json")),
            "Archiver must compress 2025-01 logs into ZIP, delete archived originals, and preserve recent logs + JSON state files.");

        // Transparent ZIP reading across Core services & Web /api/journal/files|events
        var allEnumerated = JournalArchiverService.EnumerateAllJournals(journalDir, includeArchives: true);
        Assert(allEnumerated.Count == 7 &&
               allEnumerated.Count(e => e.IsArchived) == 2 &&
               allEnumerated.Any(e => !e.IsArchived && e.FileName == Path.GetFileName(recentLog)),
            $"EnumerateAllJournals expected 7 total (2 archived), got {allEnumerated.Count}.");

        var archivedEntry = JournalArchiverService.TryFindJournalByName(journalDir, "Journal.2025-01-10T100000.01.log", includeArchives: true);
        Assert(archivedEntry is not null &&
               archivedEntry.IsArchived &&
               Math.Abs((archivedEntry.LastWriteUtc.UtcDateTime - expectedOldJan1Utc).TotalSeconds) <= 2.5 &&
               JournalArchiverService.ReadJournalLines(archivedEntry).Any(l => l.Contains("Raxxla Prime", StringComparison.Ordinal)),
            $"Transparent TryFindJournalByName / ReadJournalLines / UTC timestamp check failed (delta={(archivedEntry?.LastWriteUtc.UtcDateTime - expectedOldJan1Utc)?.TotalSeconds}s).");

        using var cmdrSvc = new CommanderProfileService(cfg, watcher, webScope.Stack.Hub);
        var multiCmdr = cmdrSvc.ScanJournalFolder(50);
        Assert(multiCmdr.Profiles.Any(p => p.Fid == "F9991111" && p.JournalCount == 7),
            $"CommanderProfileService must count archived+live journals for F9991111 (got {string.Join(", ", multiCmdr.Profiles.Select(p => $"{p.Fid}:{p.JournalCount}"))}).");

        var analytics = await ExpeditionAnalyticsService.AnalyzeFolderAsync(journalDir, maxFiles: 50);
        Assert(analytics.JournalsScanned == 7 &&
               analytics.EarthLikeWorlds >= 1 &&
               analytics.TotalBountiesAndSalesCredits >= 1500000,
            $"ExpeditionAnalyticsService did not read archived ZIP logs (scanned={analytics.JournalsScanned}, elw={analytics.EarthLikeWorlds}, cr={analytics.TotalBountiesAndSalesCredits}).");

        var loadedHist = EliteFileWatcherService.LoadHistoricalJournal(archivedEntry);
        Assert(loadedHist.Count >= 4 && loadedHist.Any(e => e.Summary.Contains("Raxxla Prime", StringComparison.Ordinal)),
            $"EliteFileWatcherService.LoadHistoricalJournal failed for archived ZIP entry (count={loadedHist.Count}).");

        string webFilesJson = await webScope.Http.GetStringAsync($"{webScope.BaseUrl}/api/journal/files");
        string webEventsMaskedJson = await webScope.Http.GetStringAsync($"{webScope.BaseUrl}/api/journal/events?file=Journal.2025-01-10T100000.01.log");
        Assert(webEventsMaskedJson.Contains("[HIDDEN]", StringComparison.Ordinal) &&
               !webEventsMaskedJson.Contains("Raxxla Prime", StringComparison.Ordinal),
            $"Web /api/journal/events must redact archived ZIP entries while Streamer Privacy is active: {webEventsMaskedJson}");

        privacySvc.SetPrivacy(enabled: false);
        string webEventsJson = await webScope.Http.GetStringAsync($"{webScope.BaseUrl}/api/journal/events?file=Journal.2025-01-10T100000.01.log");
        Assert(webFilesJson.Contains("[ZIP]", StringComparison.Ordinal) &&
               webEventsJson.Contains("Raxxla Prime", StringComparison.Ordinal),
            $"Web /api/journal endpoints did not expose archived ZIP journal cleanly: files={webFilesJson}, events={webEventsJson}");

        // Zip-Slip / path-traversal guard on restore + genuine month restore
        var evilRestore = await archiverSvc.RestoreArchiveMonthAsync("../evil.zip");
        Assert(!evilRestore.Success, "RestoreArchiveMonthAsync must reject traversal archive filenames.");

        using (var postRestore = new HttpRequestMessage(HttpMethod.Post, $"{webScope.BaseUrl}/api/journals/archive/restore"))
        {
            postRestore.Headers.Add("Origin", webScope.BaseUrl);
            postRestore.Content = new StringContent("""{"archiveFileName":"HUDnopy-Journals-2025-01.zip","deleteArchiveAfterRestore":true}""", Encoding.UTF8, "application/json");
            using var restoreRes = await webScope.Http.SendAsync(postRestore);
            Assert(restoreRes.StatusCode == HttpStatusCode.OK, $"POST /api/journals/archive/restore failed: {restoreRes.StatusCode}");
        }

        Assert(File.Exists(oldJan1) && File.Exists(oldJan2) && !File.Exists(expectedZipPath) &&
               Math.Abs((File.GetLastWriteTimeUtc(oldJan1) - expectedOldJan1Utc).TotalSeconds) <= 2.5,
            "RestoreArchiveMonthAsync(deleteArchiveAfterRestore: true) must extract logs back with preserved UTC timestamp and remove ZIP.");

        archiverSvc.Dispose();
        var afterDisposeRes = await archiverSvc.ArchiveOldJournalsAsync();
        Assert(!afterDisposeRes.Success, "Disposed JournalArchiverService must fail gracefully without ObjectDisposedException.");

        // 4. Block 1 re-audit regressions: ApplicationServices wiring, StreamerPrivacy HideCarrier/HideCredits, Hull floor, Read(Span<byte>)
        var isolatedCfg = CreateIsolatedConfig(tempDir, "b1_wiring_cfg.json");
        using (var appServices = new ApplicationServices(isolatedCfg, autoStartBackgroundServices: false))
        {
            Assert(appServices.WebServer.CommsHub is not null &&
                   appServices.DeclarativePlugins.StreamerPrivacy is not null &&
                   appServices.HardwareBridge.StreamerPrivacy is not null,
                "ApplicationServices must wire WebServer.CommsHub, DeclarativePlugins.StreamerPrivacy, and HardwareBridge.StreamerPrivacy.");
        }

        var carrierDockedRaw = new ShipState
        {
            CurrentSystem = "Sol",
            StationName = "H9M-T4Z",
            AssignedLandingStation = "Shadow Carrier [H9M-T4Z]",
            DestinationName = "H9M-T4Z",
            Carrier = new CarrierState { Name = "Shadow Carrier", Callsign = "H9M-T4Z" },
            CarrierMaterials = [new CarrierMaterialItem { Name = "graphene", Price = 50000, Stock = 10 }],
            Market = new MarketSnapshot { StationName = "H9M-T4Z", StarSystem = "Sol" },
            SessionStats = new SessionStatsState { StartCredits = 100_000_000, NetCredits = 5_000_000, CreditsPerHour = 1_000_000 },
            ActiveMissions = [new MissionItem { Name = "Courier", Reward = 250_000 }],
            StoredShips = [new StoredShipItem { ShipType = "Cobra", Value = 3_000_000 }],
            StoredModules = [new StoredModuleItem { Name = "int_fsd", BuyPrice = 5_000_000, TransferCost = 25_000 }],
            ExplorationBodies = [new ExplorationBodyItem { BodyName = "Sol 3", EstimatedCredits = 1_200_000, EstimatedExobiologyCredits = 19_000_000 }],
            HasHullTelemetry = true,
            HullHealth = 39.7
        };
        var carrierOnlyPrivacy = new StreamerPrivacySettings(true, "global", HideLocation: false, HideCarrier: true, HideTargetsAndCmdr: false, HideCredits: false, RedactAlertsAndTts: false);
        var carrierMasked = privacySvc.CreateSanitizedSnapshot(carrierDockedRaw, carrierOnlyPrivacy, "web");
        Assert(carrierMasked.StationName == StreamerPrivacyService.MaskedCallsign &&
               carrierMasked.AssignedLandingStation == StreamerPrivacyService.MaskedCallsign &&
               carrierMasked.DestinationName == StreamerPrivacyService.MaskedCallsign &&
               carrierMasked.Market.StationName == StreamerPrivacyService.MaskedCallsign &&
               carrierMasked.CarrierMaterials.Count == 0 &&
               carrierDockedRaw.StationName == "H9M-T4Z" &&
               carrierDockedRaw.CarrierMaterials.Count == 1,
            "HideCarrier must mask carrier station names and clear CarrierMaterials without mutating source state.");

        var creditsOnlyPrivacy = new StreamerPrivacySettings(true, "global", HideLocation: false, HideCarrier: false, HideTargetsAndCmdr: false, HideCredits: true, RedactAlertsAndTts: false);
        var creditsMasked = privacySvc.CreateSanitizedSnapshot(carrierDockedRaw, creditsOnlyPrivacy, "web");
        Assert(creditsMasked.SessionStats.StartCredits is null &&
               creditsMasked.ActiveMissions[0].Reward is null &&
               creditsMasked.StoredShips[0].Value == 0 &&
               creditsMasked.StoredModules[0].BuyPrice == 0 &&
               creditsMasked.StoredModules[0].TransferCost == 0 &&
               creditsMasked.ExplorationBodies[0].EstimatedCredits is null &&
               creditsMasked.ExplorationBodies[0].EstimatedExobiologyCredits is null &&
               carrierDockedRaw.SessionStats.StartCredits == 100_000_000 &&
               carrierDockedRaw.ActiveMissions[0].Reward == 250_000 &&
               carrierDockedRaw.StoredShips[0].Value == 3_000_000,
            "HideCredits must clear all credit/reward/estimate fields without mutating source state.");

        var hwSnap397 = HardwareTelemetrySnapshotBuilder.Build(carrierDockedRaw, "#FF7100");
        var hwSnap04 = HardwareTelemetrySnapshotBuilder.Build(new ShipState { HasHullTelemetry = true, HullHealth = 0.4 }, "#FF7100");
        Assert(hwSnap397.HullPct == 39 && hwSnap04.HullPct == 1,
            $"HardwareTelemetrySnapshotBuilder must floor hull (39.7->39, 0.4->1); got {hwSnap397.HullPct}, {hwSnap04.HullPct}.");

        string archiverSrc = ReadRepoTextCached("HUDnopy.Core", "Infrastructure", "JournalArchiverService.cs");
        Assert(archiverSrc.Contains("public override int Read(Span<byte> buffer)", StringComparison.Ordinal),
            "JournalArchiverService.BoundedReadStream must implement Read(Span<byte>).");
    }

    private static async Task TestV090Block2StoredModulesIntegrityAndPassengersAsync()
    {
        using var tempScope = new TempTestDir("v090_b2");
        string tempDir = tempScope.Path;
        string journalDir = Path.Combine(tempDir, "Journals");
        string cmdrBetaDir = Path.Combine(tempDir, "CmdrBeta");
        Directory.CreateDirectory(journalDir);
        Directory.CreateDirectory(cmdrBetaDir);

        string recentLog = Path.Combine(journalDir, "Journal.2026-12-14T100000.01.log");
        File.WriteAllLines(recentLog, new[]
        {
            """{"timestamp":"2026-12-14T10:00:00Z","event":"Fileheader","part":1,"language":"English/UK"}""",
            """{"timestamp":"2026-12-14T10:00:01Z","event":"Commander","FID":"F7771111","Name":"MaintPilot"}""",
            """{"timestamp":"2026-12-14T10:00:02Z","event":"LoadGame","FID":"F7771111","Commander":"MaintPilot","Ship":"Asp","Ship_Localised":"Asp Explorer","ShipID":42,"ShipName":"Endurance"}""",
            """{"timestamp":"2026-12-14T10:00:05Z","event":"Location","Docked":true,"StarSystem":"Jameson System","StarPos":[10.0,20.0,30.0],"StationName":"Jameson Memorial","StationType":"Orbis"}""",
            """{"timestamp":"2026-12-14T10:00:10Z","event":"Loadout","Ship":"Asp","ShipID":42,"Modules":[{"Slot":"Slot01_Size5","Item":"int_passengercompartment_size5_class1","On":true,"Priority":1,"Health":1.0},{"Slot":"Slot02_Size5","Item":"int_passengercompartment_size5_class3","On":true,"Priority":1,"Health":1.0}]}""",
            """{"timestamp":"2026-12-14T10:00:15Z","event":"StoredModules","StarSystem":"Jameson System","StationName":"Jameson Memorial","Items":[{"Name":"$int_hyperdrive_size5_class5_name;","Name_Localised":"Frame Shift Drive","StorageSlot":1,"StarSystem":"Deciat","StationName":"Farseer Inc","BuyPrice":5103953,"TransferCost":25000,"TransferTime":600,"InTransit":false,"Hot":false,"EngineerModifications":"FSD_LongRange","Level":5},{"Name":"$int_shieldcellbank_size5_class5_name;","StorageSlot":2,"StarSystem":"Jameson System","BuyPrice":8500000,"Hot":true,"InTransit":false},{"Name":"$int_shieldcellbank_size5_class5_name;","StorageSlot":3,"StarSystem":"Lave","StationName":"ABC-123","BuyPrice":8500000,"Hot":false,"InTransit":false}]}""",
            """{"timestamp":"2026-12-14T10:00:20Z","event":"MissionAccepted","MissionID":5001,"Name":"Sightseeing Adventure (Secretive VIP)","PassengerMission":true,"PassengerVIPs":true,"PassengerWanted":false,"PassengerType":"Secretive","PassengerCount":4,"DestinationSystem":"Sothis","DestinationStation":"Newholm Station","Expiry":"2026-12-15T10:00:00Z"}""",
            """{"timestamp":"2026-12-14T10:00:21Z","event":"MissionAccepted","MissionID":5002,"Name":"Transport Criminal","PassengerMission":true,"PassengerVIPs":false,"PassengerWanted":true,"PassengerType":"Criminal","PassengerCount":2,"DestinationSystem":"Sothis","DestinationStation":"Newholm Station","Expiry":"2026-12-15T11:00:00Z"}"""
        });

        File.WriteAllText(Path.Combine(journalDir, "Status.json"), """{"timestamp":"2026-12-14T10:00:25Z","event":"Status","Flags":1,"Flags2":0,"Fuel":{"FuelMain":32.0,"FuelReservoir":0.5}}""");

        var cfg = CreateIsolatedConfig(tempDir);
        cfg.Current.JournalFolderPath = journalDir;
        cfg.Current.EnableAiCopilot = true;
        cfg.Current.AiActiveProvider = "gemini";
        cfg.Current.AiGeminiApiKey = "stub-key";
        cfg.Current.AiSpeakReplies = false;

        var stubAi = new StubAiProviderClient();
        ShipIntegrityService? integritySvc = null;
        await using var webScope = await TestWebServerScope.StartAsync(
            cfg,
            accessMode: "local",
            providerClient: stubAi,
            attachWithStack: (stack, srv) =>
            {
                integritySvc = new ShipIntegrityService(stack.Watcher, stack.Hub, Path.Combine(tempDir, "ship-integrity.json"));
                stack.Alerts.ShipIntegrity = integritySvc;
                stack.Ai.ShipIntegrity = integritySvc;
                srv.ShipIntegrity = integritySvc;
            });

        try
        {
            var watcher = webScope.Stack.Watcher;
            watcher.RefreshStateForTest();
            var rawState = watcher.State;

            // 1. StoredModules Journal parsing & Optimizer (200-slot cap, unengineered dup, carrier badge, filters)
            var modAll = StoredModulesOptimizerService.Analyze(rawState);
            Assert(modAll.TotalCount == 3 &&
                   modAll.MaxSlots == 200 &&
                   modAll.EngineeredCount == 1 &&
                   modAll.UnengineeredDuplicateCount == 1 &&
                   modAll.DuplicateGroupCount == 1 &&
                   modAll.HotCount == 1 &&
                   modAll.FilteredRows.Any(r => r.StarSystem == "Deciat" && r.TransferDisplay.Contains("25,000", StringComparison.Ordinal) && r.TransferDisplay.Contains("10m", StringComparison.Ordinal)) &&
                   modAll.FilteredRows.Any(r => r.StarSystem == "Jameson System" && r.TransferDisplay == "Here" && r.IsUnengineeredDuplicate) &&
                   modAll.FilteredRows.Any(r => r.IsCarrier && r.StationName == "ABC-123"),
                $"StoredModulesOptimizerService full analysis mismatch: {modAll.Summary}");

            var modEng = StoredModulesOptimizerService.Analyze(rawState, onlyEngineered: true);
            var modDup = StoredModulesOptimizerService.Analyze(rawState, onlyDuplicates: true);
            var modQuery = StoredModulesOptimizerService.Analyze(rawState, query: "Farseer");
            Assert(modEng.FilteredRows.Count == 1 &&
                   modDup.FilteredRows.Count == 2 &&
                   modQuery.FilteredRows.Count == 1 &&
                   !string.IsNullOrWhiteSpace(modQuery.FilteredRows[0].Engineering),
                $"StoredModulesOptimizerService filters failed: eng={modEng.FilteredRows.Count}, dup={modDup.FilteredRows.Count}, q={modQuery.FilteredRows.Count}");

            // 2. ShipIntegrityService wear accrual, RepairAll immunity, Alert #81, Repair(Wear) & Died resets, REST reset, CMDR switch
            var siAfterWear = integritySvc!.ApplySupercruiseWear(70.0); // 70 * 0.40 = 28% wear -> 72% <= 75% threshold
            Assert(siAfterWear.EstimatedIntegrityPercent <= 75.0 &&
                   siAfterWear.EffectiveHullResistancePercent < 100.0 &&
                   siAfterWear.NeedsAdvancedMaintenance &&
                   siAfterWear.DockedReminderActive,
                $"ShipIntegrityService wear threshold mismatch: {siAfterWear.StatusSummary}");

            // RepairAll MUST NOT repair structural integrity
            using (var repAllDoc = JsonDocument.Parse("""{"event":"RepairAll","Cost":12000}"""))
                webScope.Stack.Hub.Publish(new GameJournalEvent("RepairAll", DateTimeOffset.UtcNow, repAllDoc.RootElement.Clone(), IsHistorical: false));
            Assert(integritySvc.Current.NeedsAdvancedMaintenance && integritySvc.Current.EstimatedIntegrityPercent <= 75.0,
                "RepairAll must NOT reset Ship Structural Integrity.");

            // Trigger Alert #81 once while docked with wear
            watcher.RefreshStateForTest();
            Assert(webScope.Stack.Alerts.Alerts.Count(a => a.AlertId == "ship-integrity-wear") == 1,
                "Docked state with integrity <=75% must emit Alert #81 ship-integrity-wear once.");

            // Repair(Wear) MUST reset structural integrity to 100%
            using (var repWearDoc = JsonDocument.Parse("""{"event":"Repair","Item":"wear","Cost":45000}"""))
                webScope.Stack.Hub.Publish(new GameJournalEvent("Repair", DateTimeOffset.UtcNow, repWearDoc.RootElement.Clone(), IsHistorical: false));
            Assert(integritySvc.Current.EstimatedIntegrityPercent >= 99.9 && !integritySvc.Current.NeedsAdvancedMaintenance,
                $"Repair(Item='wear') must reset integrity to 100%, got {integritySvc.Current.EstimatedIntegrityPercent}.");

            // Wear again -> Died MUST reset integrity to 100%
            integritySvc.ApplySupercruiseWear(70.0);
            Assert(integritySvc.Current.NeedsAdvancedMaintenance, "Expected wear active before Died reset.");
            using (var diedDoc = JsonDocument.Parse("""{"event":"Died"}"""))
                webScope.Stack.Hub.Publish(new GameJournalEvent("Died", DateTimeOffset.UtcNow, diedDoc.RootElement.Clone(), IsHistorical: false));
            Assert(integritySvc.Current.EstimatedIntegrityPercent >= 99.9, "Died must reset integrity to 100%.");

            // Wear again -> POST /api/ship/integrity/reset MUST reset to 100%
            integritySvc.ApplySupercruiseWear(70.0);
            using (var postReset = new HttpRequestMessage(HttpMethod.Post, $"{webScope.BaseUrl}/api/ship/integrity/reset"))
            {
                postReset.Headers.Add("Origin", webScope.BaseUrl);
                postReset.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                using var res = await webScope.Http.SendAsync(postReset);
                Assert(res.StatusCode == HttpStatusCode.OK && integritySvc.Current.EstimatedIntegrityPercent >= 99.9,
                    $"POST /api/ship/integrity/reset failed ({res.StatusCode}, pct={integritySvc.Current.EstimatedIntegrityPercent}).");
            }

            // Multi-CMDR isolation
            integritySvc.ApplySupercruiseWear(70.0);
            integritySvc.SwitchCommanderDirectory(cmdrBetaDir, isInitialAdoption: false);
            Assert(integritySvc.Current.EstimatedIntegrityPercent >= 99.9,
                "Switching to clean commander directory must isolate ShipIntegrityService state.");

            // 3. PassengerAdvisorService (cabins, seats, Secretive/Wanted detection, grouped stops, DockingRequested priority alert)
            var paxSnap = PassengerAdvisorService.Evaluate(rawState, new DateTimeOffset(2026, 12, 14, 10, 0, 30, TimeSpan.Zero));
            Assert(paxSnap.CabinCount == 2 &&
                   paxSnap.TotalSeats == 22 &&
                   paxSnap.OccupiedSeats == 6 &&
                   paxSnap.FreeSeats == 16 &&
                   paxSnap.HasWanted &&
                   paxSnap.HasSecretive &&
                   paxSnap.GroupedStops.Count == 1 &&
                   paxSnap.GroupedStops[0].MissionCount == 2 &&
                   paxSnap.GroupedStops[0].PassengerCount == 6 &&
                   paxSnap.GroupedStops[0].DestinationSystem == "Sothis",
                $"PassengerAdvisorService mismatch: {paxSnap.Summary}");

            using (var dockReqDoc = JsonDocument.Parse("""{"event":"DockingRequested","StationName":"Robigo Mines"}"""))
                webScope.Stack.Hub.Publish(new GameJournalEvent("DockingRequested", DateTimeOffset.UtcNow, dockReqDoc.RootElement.Clone(), IsHistorical: false));
            Assert(webScope.Stack.Alerts.Alerts.Any(a => a.AlertId == "passenger-alert" && a.Message.Contains("Robigo Mines", StringComparison.Ordinal)),
                "DockingRequested with Wanted/Secretive passenger must emit passenger-alert scan warning.");

            // 4. Zero-LLM COVAS queries & Web camelCase JSON display-property serialization checks
            var webJsonOpts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            string modJson = JsonSerializer.Serialize(modAll, webJsonOpts);
            string paxJson = JsonSerializer.Serialize(paxSnap, webJsonOpts);
            Assert(modJson.Contains("\"priceDisplay\":\"5", StringComparison.Ordinal) &&
                   paxJson.Contains("\"stopsCountDisplay\":\"2 / 6 pax\"", StringComparison.Ordinal),
                $"Web camelCase JSON must serialize StoredModules priceDisplay and PassengerAdvisor stopsCountDisplay: mod={modJson}, pax={paxJson}");

            // Streamer Privacy redaction for StoredModules (no false "Here") & PassengerManifest
            cfg.Current.StreamerPrivacyEnabled = true;
            cfg.Current.StreamerPrivacyScope = "global";
            cfg.Current.StreamerPrivacyHideLocation = true;
            cfg.Current.StreamerPrivacyHideCarrier = true;
            try
            {
                var privSvc = new StreamerPrivacyService(cfg);
                var maskedState = privSvc.CreateSanitizedSnapshot(rawState, "web");
                var modMasked = StoredModulesOptimizerService.Analyze(maskedState, hideSensitiveLocation: true);
                var paxMasked = PassengerAdvisorService.Evaluate(maskedState);
                Assert(modMasked.FilteredRows.All(r => r.StarSystem == StreamerPrivacyService.RedactedTag &&
                                                       (r.StationName == "—" || r.StationName == StreamerPrivacyService.RedactedTag) &&
                                                       r.TransferDisplay != "Here") &&
                       paxMasked.GroupedStops.All(st => st.DestinationSystem == StreamerPrivacyService.RedactedTag &&
                                                        st.DestinationStation == StreamerPrivacyService.RedactedTag),
                    "Streamer Privacy must redact StoredModules/PassengerAdvisor locations and suppress false 'Here' status.");
            }
            finally
            {
                cfg.Current.StreamerPrivacyEnabled = false;
            }

            var (okInt, repInt) = await webScope.Stack.Ai.AskAsync("ship integrity", speakOverride: false);
            var (okMod, repMod) = await webScope.Stack.Ai.AskAsync("stored modules", speakOverride: false);
            var (okPax, repPax) = await webScope.Stack.Ai.AskAsync("passenger advisor", speakOverride: false);
            Assert(okInt && repInt.Contains("100", StringComparison.Ordinal) &&
                   okMod && repMod.Contains("200", StringComparison.Ordinal) &&
                   okPax && repPax.Contains("22", StringComparison.Ordinal) &&
                   stubAi.TextCalls.Count == 0,
                $"Zero-LLM Block 2 intents failed (calls={stubAi.TextCalls.Count}): int='{repInt}', mod='{repMod}', pax='{repPax}'");
        }
        finally
        {
            integritySvc?.Dispose();
        }
    }

    private static async Task TestV090Block3AsteroidRespawnsAndAstrophotographyAsync()
    {
        using var tempScope = new TempTestDir("v090_b3");
        string tempDir = tempScope.Path;
        string journalDir = Path.Combine(tempDir, "Journals");
        string cmdrAlphaDir = Path.Combine(tempDir, "cmdr-alpha");
        string cmdrBetaDir = Path.Combine(tempDir, "cmdr-beta");
        Directory.CreateDirectory(journalDir);
        Directory.CreateDirectory(cmdrAlphaDir);
        Directory.CreateDirectory(cmdrBetaDir);

        string recentLog = Path.Combine(journalDir, "Journal.2026-12-14T150000.01.log");
        File.WriteAllLines(recentLog, new[]
        {
            """{"timestamp":"2026-12-14T15:00:00Z","event":"Fileheader","part":1,"language":"English/UK"}""",
            """{"timestamp":"2026-12-14T15:00:00Z","event":"Location","StarSystem":"Omicron Capricorni B","SystemAddress":555001,"Body":"Omicron Capricorni B 1 A Ring","BodyType":"PlanetaryRing"}""",
            """{"timestamp":"2026-12-14T15:00:01Z","event":"Scan","BodyName":"Omicron Capricorni B 1","BodyID":10,"PlanetClass":"Sudarsky class I gas giant","Radius":55000000.0,"Landable":false,"Rings":[{"Name":"A Ring","RingClass":"eRingClass_Metallic","MassMT":1000000,"InnerRad":70000000.0,"OuterRad":140000000.0}]}""",
            """{"timestamp":"2026-12-14T15:00:02Z","event":"Scan","BodyName":"Omicron Capricorni B 1 a","BodyID":11,"Parents":[{"Planet":10}],"PlanetClass":"Rocky body","Radius":1200000.0,"SemiMajorAxis":350000000.0,"OrbitalPeriod":36000.0,"OrbitalInclination":14.0,"Periapsis":10.0,"MeanAnomaly":20.0,"Eccentricity":0.01,"Landable":true}""",
            """{"timestamp":"2026-12-14T15:00:03Z","event":"Scan","BodyName":"Omicron Capricorni B 1 b","BodyID":12,"Parents":[{"Planet":10}],"PlanetClass":"Icy body","Radius":900000.0,"SemiMajorAxis":420000000.0,"OrbitalPeriod":40000.0,"OrbitalInclination":15.5,"Periapsis":12.0,"MeanAnomaly":21.0,"Eccentricity":0.01,"Landable":false}"""
        });

        var cfg = CreateIsolatedConfig(tempDir);
        cfg.Current.JournalFolderPath = journalDir;
        cfg.Current.EnableAiCopilot = true;
        cfg.Current.AiActiveProvider = "gemini";
        cfg.Current.AiGeminiApiKey = "stub-key";
        cfg.Current.AiSpeakReplies = false;
        cfg.Current.StreamerPrivacyEnabled = false;
        cfg.Current.StreamerPrivacyHideLocation = true;

        var stubAi = new StubAiProviderClient();
        AsteroidRespawnService? respawnSvc = null;
        await using var webScope = await TestWebServerScope.StartAsync(
            cfg,
            accessMode: "local",
            providerClient: stubAi,
            attachWithStack: (stack, srv) =>
            {
                srv.StreamerPrivacy = new StreamerPrivacyService(stack.Config);
                respawnSvc = new AsteroidRespawnService(cmdrAlphaDir, () => stack.Watcher.State, stack.Hub, () => "en-GB");
                stack.Ai.AsteroidRespawns = respawnSvc;
                srv.AsteroidRespawns = respawnSvc;
            });

        try
        {
            webScope.Stack.Watcher.RefreshStateForTest();
            var rawState = webScope.Stack.Watcher.State;
            var baseUtc = new DateTimeOffset(2026, 12, 14, 15, 0, 0, TimeSpan.Zero);

            // 1. Scan MeanAnomaly + ScanTimestampUtc parsing and AstrophotographyService
            var moonA = rawState.ExplorationBodies.FirstOrDefault(b => b.BodyName == "Omicron Capricorni B 1 a");
            Assert(moonA is not null && moonA.MeanAnomalyDegrees.HasValue && Math.Abs(moonA.MeanAnomalyDegrees.Value - 20.0) < 0.01 && moonA.ScanTimestampUtc.HasValue,
                "TelemetryStateEngine Scan must parse MeanAnomaly and ScanTimestampUtc.");

            var astroSnap = AstrophotographyService.Evaluate(rawState, baseUtc.AddMinutes(5), "en-GB");
            Assert(astroSnap.OpportunityCount >= 2 &&
                   astroSnap.HasImminentEclipse &&
                   astroSnap.Opportunities.Any(o => o.Kind == "Eclipse" && o.PrimaryBody == "Omicron Capricorni B 1 a") &&
                   astroSnap.Opportunities.Any(o => o.Kind == "RingedVista" && o.PrimaryBody == "Omicron Capricorni B 1 a"),
                $"AstrophotographyService mismatch: {astroSnap.Summary}");

            var emptyAstro = AstrophotographyService.Evaluate(new ShipState(), baseUtc, "en-GB");
            Assert(emptyAstro.OpportunityCount == 0 && !emptyAstro.HasImminentEclipse, "Empty ShipState astrophotography must be clean.");

            // 2. AsteroidRespawnService manual mark (Laser 2h + Core 6d), persistence reload, ClearReady, RemoveEntry
            Assert(respawnSvc is not null, "AsteroidRespawnService should be attached.");
            var laserEntry = respawnSvc!.MarkRingMined("laser", "Omicron B1 A Ring", "Platinum", utcNowOverride: baseUtc);
            var coreEntry = respawnSvc.MarkRingMined("core", "Col 285 Sector 12 Ring", "Monazite", utcNowOverride: baseUtc);
            Assert((laserEntry.ReadyAtUtc - laserEntry.MinedAtUtc) == TimeSpan.FromHours(2) &&
                   (coreEntry.ReadyAtUtc - coreEntry.MinedAtUtc) == TimeSpan.FromDays(6),
                "Manual laser/core respawn durations mismatch.");

            // Reload from disk in new instance
            using (var reloadedSvc = new AsteroidRespawnService(cmdrAlphaDir, () => webScope.Stack.Watcher.State))
            {
                var snapReloaded = reloadedSvc.GetSnapshot(baseUtc.AddMinutes(10), "en-GB");
                Assert(snapReloaded.ActiveCooldownCount == 2 && snapReloaded.Entries.Count == 2,
                    $"Reloaded respawn count mismatch: {snapReloaded.Entries.Count}");
            }

            // ClearReady after +2h05m clears only laser (2h), preserving core (6d)
            int cleared = respawnSvc.ClearReady(baseUtc.AddHours(2).AddMinutes(5));
            var afterClear = respawnSvc.GetSnapshot(baseUtc.AddHours(2).AddMinutes(5), "en-GB");
            Assert(cleared == 1 && afterClear.ActiveCooldownCount == 1 && afterClear.Entries[0].Mode == "core",
                $"ClearReady after 2h05m mismatch: cleared={cleared}, remaining={afterClear.Entries.Count}");

            // Auto-capture from live Journal events: MiningRefined + SupercruiseEntry (laser) and AsteroidCracked (core + dedupe)
            using (var scExitDoc = JsonDocument.Parse("""{"timestamp":"2026-12-14T16:00:00Z","event":"SupercruiseExit","Body":"HIP 21991 1 A Ring"}"""))
                webScope.Stack.Hub.Publish(new GameJournalEvent("SupercruiseExit", baseUtc.AddHours(1), scExitDoc.RootElement.Clone(), IsHistorical: false));
            using (var refDoc = JsonDocument.Parse("""{"timestamp":"2026-12-14T16:05:00Z","event":"MiningRefined","Type":"Platinum","Type_Localised":"Platinum"}"""))
                webScope.Stack.Hub.Publish(new GameJournalEvent("MiningRefined", baseUtc.AddHours(1).AddMinutes(5), refDoc.RootElement.Clone(), IsHistorical: false));
            using (var scEntryDoc = JsonDocument.Parse("""{"timestamp":"2026-12-14T16:20:00Z","event":"SupercruiseEntry"}"""))
                webScope.Stack.Hub.Publish(new GameJournalEvent("SupercruiseEntry", baseUtc.AddHours(1).AddMinutes(20), scEntryDoc.RootElement.Clone(), IsHistorical: false));
            using (var crackDoc1 = JsonDocument.Parse("""{"timestamp":"2026-12-14T16:30:00Z","event":"AsteroidCracked","Body":"HIP 21991 2 A Ring"}"""))
                webScope.Stack.Hub.Publish(new GameJournalEvent("AsteroidCracked", baseUtc.AddHours(1).AddMinutes(30), crackDoc1.RootElement.Clone(), IsHistorical: false));
            using (var crackDoc2 = JsonDocument.Parse("""{"timestamp":"2026-12-14T16:40:00Z","event":"AsteroidCracked","Body":"HIP 21991 2 A Ring"}"""))
                webScope.Stack.Hub.Publish(new GameJournalEvent("AsteroidCracked", baseUtc.AddHours(1).AddMinutes(40), crackDoc2.RootElement.Clone(), IsHistorical: false));

            var autoSnap = respawnSvc.GetSnapshot(baseUtc.AddHours(1).AddMinutes(41), "en-GB");
            Assert(autoSnap.Entries.Count == 3 &&
                   autoSnap.Entries.Any(e => e.Mode == "laser" && e.RingOrBodyName == "HIP 21991 1 A Ring") &&
                   autoSnap.Entries.Count(e => e.Mode == "core" && e.RingOrBodyName == "HIP 21991 2 A Ring") == 1,
                $"Journal auto-capture/dedupe mismatch: count={autoSnap.Entries.Count}");

            // 3. REST /api/mining/respawns + Streamer Privacy redaction in Web snapshot
            using (var postRespawn = new HttpRequestMessage(HttpMethod.Post, $"{webScope.BaseUrl}/api/mining/respawns"))
            {
                postRespawn.Headers.Add("Origin", webScope.BaseUrl);
                postRespawn.Content = new StringContent("""{"action":"mark-laser","ring":"Delkar 7 A Ring","mineral":"Platinum"}""", Encoding.UTF8, "application/json");
                using var res = await webScope.Http.SendAsync(postRespawn);
                Assert(res.StatusCode == HttpStatusCode.OK, $"POST /api/mining/respawns failed ({res.StatusCode}).");
            }
            var getJson = await webScope.Http.GetStringAsync($"{webScope.BaseUrl}/api/mining/respawns");
            Assert(getJson.Contains("Delkar 7 A Ring", StringComparison.Ordinal),
                $"GET /api/mining/respawns missing new entry: {getJson}");

            lock (ConfigService.StateSyncRoot)
                webScope.Stack.Config.Current.StreamerPrivacyEnabled = true;
            var stateJson = await webScope.Http.GetStringAsync($"{webScope.BaseUrl}/api/state");
            using (var stateDoc = JsonDocument.Parse(stateJson))
            {
                string astroPrimary = stateDoc.RootElement.GetProperty("astrophotography").GetProperty("Opportunities")[0].GetProperty("PrimaryBody").GetString() ?? "";
                string respSystem = stateDoc.RootElement.GetProperty("asteroidRespawns").GetProperty("Entries")[0].GetProperty("SystemName").GetString() ?? "";
                Assert(astroPrimary == StreamerPrivacyService.RedactedTag && respSystem == StreamerPrivacyService.RedactedTag,
                    $"StreamerPrivacy must mask Block 3 Web snapshot location fields (astro='{astroPrimary}', resp='{respSystem}').");
            }

            // 4. Zero-LLM COVAS queries + Multi-CMDR isolation + RemoveEntry
            var (okResp, repResp) = await webScope.Stack.Ai.AskAsync("asteroid respawn", speakOverride: false);
            var (okAstro, repAstro) = await webScope.Stack.Ai.AskAsync("astrophotography", speakOverride: false);
            Assert(okResp && okAstro && repAstro.Contains("Omicron Capricorni B 1 a", StringComparison.Ordinal) &&
                   stubAi.TextCalls.Count == 0,
                $"Zero-LLM Block 3 intents failed (calls={stubAi.TextCalls.Count}): resp='{repResp}', astro='{repAstro}'");

            bool removedOk = respawnSvc.RemoveEntry(coreEntry.Id);
            Assert(removedOk, "RemoveEntry should delete tracked core entry.");
            respawnSvc.SwitchCommanderDirectory(cmdrBetaDir, isInitialAdoption: false);
            Assert(respawnSvc.GetSnapshot(language: "en-GB").Entries.Count == 0,
                "SwitchCommanderDirectory to clean CMDR directory must isolate asteroid respawns.");
        }
        finally
        {
            respawnSvc?.Dispose();
        }
    }

    private static async Task TestV090Block4CommsTranslatorAndQuickReplyAsync()
    {
        using var tempScope = new TempTestDir("v090_b4");
        string tempDir = tempScope.Path;
        string journalDir = Path.Combine(tempDir, "Journals");
        Directory.CreateDirectory(journalDir);

        var cfg = CreateIsolatedConfig(tempDir);
        cfg.Current.JournalFolderPath = journalDir;
        cfg.Current.InterfaceLanguage = "en-GB";
        cfg.Current.EnableAiCopilot = true;
        cfg.Current.AiActiveProvider = "gemini";
        cfg.Current.AiGeminiApiKey = "stub-key";
        cfg.Current.AiSpeakReplies = false;
        cfg.Current.EnableCommsTranslator = false; // opt-in by default
        cfg.Current.StreamerPrivacyEnabled = false;
        cfg.Current.StreamerPrivacyHideTargetsAndCmdr = true;

        var stubAi = new StubAiProviderClient
        {
            OnText = (_, _, msgs, _, _) =>
            {
                string prompt = msgs.LastOrDefault().Content ?? "";
                if (prompt.Contains("Salut", StringComparison.Ordinal))
                    return (true, "Hello commander!");
                if (prompt.Contains("already English", StringComparison.Ordinal))
                    return (true, "SAME");
                return (true, "Translated line");
            }
        };

        var dispatched = new List<(string Channel, string Message)>();
        CommsHubService? commsHub = null;

        await using var webScope = await TestWebServerScope.StartAsync(
            cfg,
            accessMode: "local",
            providerClient: stubAi,
            attachWithStack: (stack, srv) =>
            {
                stack.InputSim.CommsChatDispatcherOverride = (ch, msg, _) =>
                {
                    dispatched.Add((ch, msg));
                    return Task.FromResult((true, $"{ch} {msg}".Trim()));
                };
                srv.StreamerPrivacy = new StreamerPrivacyService(stack.Config);
                commsHub = new CommsHubService(stack.Config, stack.Hub, stack.Ai, stack.InputSim, stack.Speech, () => stack.Watcher.State);
                stack.Ai.CommsHub = commsHub;
                srv.CommsHub = commsHub;
            });

        try
        {
            Assert(commsHub is not null, "CommsHubService should be attached.");

            // 1. NPC ReceiveText ignored; player ReceiveText stored with zero AI calls when opt-in translator is OFF
            using (var npcDoc = JsonDocument.Parse("""{"timestamp":"2026-12-14T18:00:00Z","event":"ReceiveText","From":"$STATION_NoFireZone_entered;","Channel":"npc","Message":"$STATION_NoFireZone_entered;"}"""))
                webScope.Stack.Hub.Publish(new GameJournalEvent("ReceiveText", DateTimeOffset.UtcNow, npcDoc.RootElement.Clone(), IsHistorical: false));
            using (var playerOffDoc = JsonDocument.Parse("""{"timestamp":"2026-12-14T18:00:05Z","event":"ReceiveText","From":"CMDR Alpha","Channel":"local","Message":"o7"}"""))
                webScope.Stack.Hub.Publish(new GameJournalEvent("ReceiveText", DateTimeOffset.UtcNow, playerOffDoc.RootElement.Clone(), IsHistorical: false));

            await commsHub!.WaitForPendingTranslationsAsync(TimeSpan.FromSeconds(2));
            var snapOff = commsHub.GetSnapshot();
            Assert(snapOff.MessageCount == 1 && snapOff.Messages[0].Sender == "CMDR Alpha" && stubAi.TextCalls.Count == 0,
                $"Opt-in isolation failed: count={snapOff.MessageCount}, calls={stubAi.TextCalls.Count}");

            // 2. Enable translator via REST POST /api/comms/settings + verify foreign message translated & SAME skipped
            using (var settingsReq = new HttpRequestMessage(HttpMethod.Post, $"{webScope.BaseUrl}/api/comms/settings"))
            {
                settingsReq.Headers.Add("Origin", webScope.BaseUrl);
                settingsReq.Content = new StringContent("""{"translatorEnabled":true,"addPreset":{"label":"Custom o7","channel":"/w","message":"Custom wing salute!"}}""", Encoding.UTF8, "application/json");
                using var res = await webScope.Http.SendAsync(settingsReq);
                Assert(res.StatusCode == HttpStatusCode.OK, $"POST /api/comms/settings failed ({res.StatusCode}).");
            }

            using (var frDoc = JsonDocument.Parse("""{"timestamp":"2026-12-14T18:01:00Z","event":"ReceiveText","From":"CMDR Pierre","Channel":"local","Message":"Salut commandant!"}"""))
                webScope.Stack.Hub.Publish(new GameJournalEvent("ReceiveText", DateTimeOffset.UtcNow, frDoc.RootElement.Clone(), IsHistorical: false));
            using (var enDoc = JsonDocument.Parse("""{"timestamp":"2026-12-14T18:01:05Z","event":"ReceiveText","From":"CMDR Bob","Channel":"wing","Message":"This is already English"}"""))
                webScope.Stack.Hub.Publish(new GameJournalEvent("ReceiveText", DateTimeOffset.UtcNow, enDoc.RootElement.Clone(), IsHistorical: false));

            await commsHub.WaitForPendingTranslationsAsync(TimeSpan.FromSeconds(5));
            var snapOn = commsHub.GetSnapshot();
            var pierreMsg = snapOn.Messages.FirstOrDefault(m => m.Sender == "CMDR Pierre");
            var bobMsg = snapOn.Messages.FirstOrDefault(m => m.Sender == "CMDR Bob");
            Assert(pierreMsg is not null && pierreMsg.WasTranslated && pierreMsg.TranslatedText == "Hello commander!" &&
                   bobMsg is not null && !bobMsg.WasTranslated && string.IsNullOrEmpty(bobMsg.TranslatedText),
                $"Comms translation mismatch: pierre=({pierreMsg?.WasTranslated},'{pierreMsg?.TranslatedText}'), bob=({bobMsg?.WasTranslated},'{bobMsg?.TranslatedText}')");

            // 3. Quick-Reply dispatch + CR/LF sanitization + REST + Zero-LLM voice trigger
            using (var qrReq = new HttpRequestMessage(HttpMethod.Post, $"{webScope.BaseUrl}/api/comms/quick-reply"))
            {
                qrReq.Headers.Add("Origin", webScope.BaseUrl);
                qrReq.Content = new StringContent("""{"channel":"squadron","message":"Clear\r\nthe\nmail slot!"}""", Encoding.UTF8, "application/json");
                using var res = await webScope.Http.SendAsync(qrReq);
                Assert(res.StatusCode == HttpStatusCode.OK, $"POST /api/comms/quick-reply failed ({res.StatusCode}).");
            }
            Assert(dispatched.Count == 1 && dispatched[0].Channel == "/s" && dispatched[0].Message == "Clear the mail slot!",
                $"Channel/control sanitization mismatch: {string.Join(",", dispatched)}");

            int llmBeforeVoice = stubAi.TextCalls.Count;
            (bool okVoice, string repVoice) = await webScope.Stack.Ai.AskAsync("send salute", speakOverride: false);
            Assert(okVoice && repVoice.Contains("o7 CMDR", StringComparison.Ordinal) &&
                   dispatched.Count == 2 && dispatched[1].Channel == "/l" &&
                   stubAi.TextCalls.Count == llmBeforeVoice,
                $"Voice quick-reply failed: ok={okVoice}, rep='{repVoice}', count={dispatched.Count}");

            // 4. Streamer Privacy masks Sender in /api/state commsHub
            lock (ConfigService.StateSyncRoot)
                webScope.Stack.Config.Current.StreamerPrivacyEnabled = true;
            var stateJson = await webScope.Http.GetStringAsync($"{webScope.BaseUrl}/api/state");
            using (var doc = JsonDocument.Parse(stateJson))
            {
                string maskedSender = doc.RootElement.GetProperty("commsHub").GetProperty("Messages")[0].GetProperty("Sender").GetString() ?? "";
                Assert(maskedSender == StreamerPrivacyService.RedactedTag,
                    $"StreamerPrivacy must mask commsHub Sender, got '{maskedSender}'.");
            }

            // 5. Block 7 regression checks (Operations, Fleet, Trade, Mining, Comms)
            VerifyBlock7OperationsRegressions(tempDir, webScope.Stack.Config, webScope.Stack.Hub, webScope.Stack.InputSim, commsHub);
        }
        finally
        {
            commsHub?.Dispose();
        }
    }

    private static void VerifyBlock7OperationsRegressions(
        string tempDir,
        ConfigService cfg,
        GameEventHub hub,
        InputSimulatorService inputSim,
        CommsHubService commsHub)
    {
        // PassengerAdvisorService: matches int_passengercabin_* and survives non-finite StarPos
        var paxState = new ShipState
        {
            StarPos = [double.NaN, 0.0, 0.0],
            ShipModules = [new ShipModuleItem { Slot = "Slot03_Size5", Item = "int_passengercabin_size5_class1" }],
            ActiveMissions =
            [
                new MissionItem { Name = "Sightseeing Tour", DestinationSystem = "Epsilon Eridani", Expiry = DateTimeOffset.UtcNow.AddHours(2) }
            ]
        };
        var paxSnap = PassengerAdvisorService.Evaluate(paxState);
        Assert(paxSnap.CabinCount == 1 && paxSnap.TotalSeats > 0,
            $"PassengerAdvisorService must detect int_passengercabin_size5_class1 (cabins={paxSnap.CabinCount}, seats={paxSnap.TotalSeats}).");

        // BulkSalesTaxEvaluator: split Cargo stacks aggregated, stale Market mismatch skipped, location redacted
        var bulkState = new ShipState
        {
            RawFlags = (uint)EliteStatusFlags.Docked,
            StationName = "Jameson Memorial",
            CurrentSystem = "Shinrarta Dezhra",
            CargoInventory =
            [
                new CargoItem { Name = "gold", DisplayName = "Gold", Count = 30 },
                new CargoItem { Name = "gold", DisplayName = "Gold", Count = 30 }
            ],
            Market = new MarketSnapshot
            {
                StationName = "Jameson Memorial",
                StarSystem = "Shinrarta Dezhra",
                Items = [new MarketCommodityItem { Name = "gold", DisplayName = "Gold", Demand = 100, SellPrice = 50000 }]
            }
        };
        var bulkMasked = BulkSalesTaxEvaluator.Evaluate(bulkState, hideSensitiveLocation: true);
        Assert(bulkMasked.HasWarnings && bulkMasked.Items[0].CargoCount == 60 &&
               bulkMasked.StationName == StreamerPrivacyService.RedactedTag &&
               !bulkMasked.Summary.Contains("Jameson Memorial", StringComparison.OrdinalIgnoreCase),
            $"BulkSalesTaxEvaluator must aggregate split stacks and redact location (count={bulkMasked.Items.FirstOrDefault()?.CargoCount}, station='{bulkMasked.StationName}').");

        bulkState.Market.StationName = "Other Station";
        var bulkStale = BulkSalesTaxEvaluator.Evaluate(bulkState);
        Assert(!bulkStale.HasWarnings, "BulkSalesTaxEvaluator must ignore stale Market.json from a different station.");

        // ShipIntegrityService: [null] JSON safe + ShipId == 0 tracked + sub-500ms wear accumulation
        string integrityDir = Path.Combine(tempDir, "b7-integrity");
        Directory.CreateDirectory(integrityDir);
        string integrityPath = Path.Combine(integrityDir, "ship-integrity.json");
        File.WriteAllText(integrityPath, "[null]");
        var iHub = new GameEventHub();
        using (var iWatcher = new EliteFileWatcherService(cfg, inputSim, iHub, autoStart: false))
        using (var iSvc = new ShipIntegrityService(iWatcher, iHub, integrityPath))
        {
            iWatcher.ApplyCapiEnrichment(s =>
            {
                s.ShipTypeInternal = "asp";
                s.ShipId = 0;
                s.RawFlags |= (uint)EliteStatusFlags.Supercruise;
            });
            iSvc.ApplySupercruiseWear(0.05);
            iSvc.ApplySupercruiseWear(0.05);
            Assert(iSvc.Current.AccumulatedSupercruiseMinutes >= 0.09,
                $"ShipIntegrityService must accumulate wear across short intervals (got {iSvc.Current.AccumulatedSupercruiseMinutes}).");
            Assert(iSvc.Current.ShipKey.EndsWith(":0", StringComparison.Ordinal),
                $"ShipIntegrityService must preserve ShipId == 0 in ShipKey (got '{iSvc.Current.ShipKey}').");
        }

        // ShipAutonomyService: non-finite inputs guarded & boosted TotalRangeLy >= SingleJumpLy
        var badAutoState = new ShipState
        {
            HasFuelTelemetry = true,
            FuelMain = double.NaN,
            FuelMax = double.PositiveInfinity,
            FuelReservoir = double.NaN,
            MaxJumpRangeLy = 50.0,
            ShipModules = [new ShipModuleItem { Slot = "FrameShiftDrive", Item = "int_hyperdrive_size5_class5" }]
        };
        var sandbox = ShipAutonomyService.BuildJumpSandboxTelemetry(badAutoState);
        Assert(double.IsFinite(sandbox.FuelMainTons) && double.IsFinite(sandbox.FuelMaxTons) && double.IsFinite(sandbox.FuelReserveTons),
            "BuildJumpSandboxTelemetry must sanitize non-finite fuel telemetry.");
        var boostedSim = ShipAutonomyService.SimulateJumpSandbox(
            new JumpSandboxTelemetrySnapshot(400, 50, 20, 32, 0.5, 5.0, 10.5, 0, 64, 0),
            simulatedCargoTons: 0,
            simulatedFuelTons: 20,
            boostMode: "neutron");
        Assert(boostedSim.TotalRangeLy >= boostedSim.SingleJumpLy,
            $"Boosted TotalRangeLy ({boostedSim.TotalRangeLy}) must be >= SingleJumpLy ({boostedSim.SingleJumpLy}).");

        // StoredModulesOptimizerService: same-system remote module with TransferCost > 0 is NOT "Here"; [HIDDEN] not "Here"; redacted query safe
        var storedState = new ShipState
        {
            CurrentSystem = "Sol",
            RawFlags = (uint)EliteStatusFlags.Docked,
            StationName = "Abraham Lincoln",
            StoredModules =
            [
                new StoredModuleItem { Name = "int_hyperdrive_size5_class5", DisplayName = "5A FSD", StarSystem = "Sol", StationName = "Galileo", TransferCost = 12000, TransferTimeSeconds = 300 },
                new StoredModuleItem { Name = "int_shieldgenerator_size5_class5", DisplayName = "5A Shield", StarSystem = StreamerPrivacyService.RedactedTag, StationName = "", TransferCost = 0, TransferTimeSeconds = 0 }
            ]
        };
        var storedAnalysis = StoredModulesOptimizerService.Analyze(storedState, query: "Galileo", hideSensitiveLocation: true);
        Assert(storedAnalysis.FilteredRows.Count == 0,
            "StoredModulesOptimizerService must not leak redacted station/system names through search queries.");
        var storedFull = StoredModulesOptimizerService.Analyze(storedState, hideSensitiveLocation: false);
        Assert(storedFull.FilteredRows.All(r => !string.Equals(r.TransferDisplay, "Here", StringComparison.OrdinalIgnoreCase)),
            "StoredModulesOptimizerService must not label remote same-system or [HIDDEN] modules as 'Here'.");

        // AsteroidRespawnService: [null] JSON safe & core-crack drop does not emit bogus 2h laser cooldown
        string respawnDir = Path.Combine(tempDir, "b7-respawn");
        Directory.CreateDirectory(respawnDir);
        File.WriteAllText(Path.Combine(respawnDir, AsteroidRespawnService.FileName), "[null]");
        var rHub = new GameEventHub();
        using (var rWatcher = new EliteFileWatcherService(cfg, inputSim, rHub, autoStart: false))
        using (var rSvc = new AsteroidRespawnService(respawnDir, () => rWatcher.State, rHub))
        {
            rWatcher.ApplyCapiEnrichment(s => { s.CurrentSystem = "Delkar"; s.BodyName = "Delkar 7 A Ring"; });
            using (var crackDoc = JsonDocument.Parse("""{"event":"AsteroidCracked","Body":"Delkar 7 A Ring"}"""))
                rHub.Publish(new GameJournalEvent("AsteroidCracked", DateTimeOffset.UtcNow, crackDoc.RootElement.Clone(), IsHistorical: false));
            using (var scDoc = JsonDocument.Parse("""{"event":"SupercruiseEntry","StarSystem":"Delkar"}"""))
                rHub.Publish(new GameJournalEvent("SupercruiseEntry", DateTimeOffset.UtcNow.AddSeconds(1), scDoc.RootElement.Clone(), IsHistorical: false));
            Assert(!rSvc.GetSnapshot(language: "en-GB").Entries.Any(e => e.Mode == "laser"),
                "AsteroidRespawnService must not add a bogus 2h laser cooldown after a core-crack drop.");
        }

        // FlightChecklistService: [null] JSON safe & replay gated
        string checkDir = Path.Combine(tempDir, "b7-check");
        Directory.CreateDirectory(checkDir);
        File.WriteAllText(Path.Combine(checkDir, "flight-checklist.json"), "[null]");
        var cHub = new GameEventHub();
        using (var cWatcher = new EliteFileWatcherService(cfg, inputSim, cHub, autoStart: false))
        using (var cSvc = new FlightChecklistService(cWatcher, cHub, checkDir))
        {
            Assert(cSvc.Current is not null, "FlightChecklistService must tolerate [null] JSON cleanly.");
        }

        // SessionLedgerService: default timestamp safe & hideCredits zeroes credits
        string ledgerPath = Path.Combine(tempDir, "b7-ledger.json");
        var lHub = new GameEventHub();
        using (var lSvc = new SessionLedgerService(lHub, ledgerPath))
        {
            using (var bDoc = JsonDocument.Parse("""{"event":"Bounty","TotalReward":250000,"VictimFaction":"Pirates"}"""))
                lHub.Publish(new GameJournalEvent("Bounty", default, bDoc.RootElement.Clone(), IsHistorical: false));
            var rawSnap = lSvc.GetSnapshot(hideCredits: false);
            var maskedSnap = lSvc.GetSnapshot(hideCredits: true);
            Assert(rawSnap.TotalNetCredits == 250000 && maskedSnap.TotalNetCredits == 0,
                $"SessionLedgerService must handle default timestamp and zero credits when masked (raw={rawSnap.TotalNetCredits}, masked={maskedSnap.TotalNetCredits}).");
        }

        // CommsHubService: default presets work and Streamer Privacy redacts body/sender
        var maskedComms = commsHub.GetSnapshot(maskTargetsAndCmdr: true, new ShipState { CurrentSystem = "Sol", CommanderName = "CMDR Alpha" });
        Assert(maskedComms.QuickReplies.Count > 0 && maskedComms.Messages.All(m => m.Sender == StreamerPrivacyService.RedactedTag),
            "CommsHubService must expose presets and redact senders under Streamer Privacy.");
    }
}
