// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Tests/Program.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Zero-dependency automated regression test runner with --filter and
//              JUnit XML reporting orchestrating domain suites under HUDnopy.Tests/Suites/.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml.Linq;
using HUDnopy.Services;

namespace HUDnopy.Tests;

internal static partial class Program
{
    private sealed record TestCaseResult(
        string Name,
        bool Passed,
        bool Skipped,
        long ElapsedMs,
        string? ShortMessage,
        string? StackTrace);

    private static int _passed;
    private static int _failed;
    private static int _skipped;
    private static string? _filter;
    private static string? _junitPath;
    private static readonly TimeSpan AsyncTestTimeout = TimeSpan.FromSeconds(30);
    private static readonly List<TestCaseResult> _results = new();

    [GeneratedRegex(@"\{(\d+)(?:,-?\d+)?(?::[^}]+)?\}")]
    private static partial Regex GetFormatPlaceholderRegex();
    private static readonly Regex FormatPlaceholderRegex = GetFormatPlaceholderRegex();

    private static async Task<int> Main(string[] args)
    {
        try { System.Windows.Application.ResourceAssembly = typeof(HUDnopy.App).Assembly; } catch { }
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.Equals("--filter", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Console.Error.WriteLine("Missing value for --filter.");
                    return 2;
                }
                _filter = args[++i];
            }
            else if (arg.StartsWith("--filter=", StringComparison.OrdinalIgnoreCase))
            {
                _filter = arg["--filter=".Length..];
                if (string.IsNullOrWhiteSpace(_filter))
                {
                    Console.Error.WriteLine("Missing value for --filter=.");
                    return 2;
                }
            }
            else if (arg.Equals("--junit", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Console.Error.WriteLine("Missing value for --junit.");
                    return 2;
                }
                _junitPath = args[++i];
            }
            else if (arg.StartsWith("--junit=", StringComparison.OrdinalIgnoreCase))
            {
                _junitPath = arg["--junit=".Length..];
                if (string.IsNullOrWhiteSpace(_junitPath))
                {
                    Console.Error.WriteLine("Missing value for --junit=.");
                    return 2;
                }
            }
            else
            {
                Console.Error.WriteLine($"Unknown option: {arg}");
                return 2;
            }
        }

        var totalSw = Stopwatch.StartNew();
        Console.WriteLine("=== HUDnopy Automated Test Suite ===");
        if (!string.IsNullOrWhiteSpace(_filter))
            Console.WriteLine($"Filter: \"{_filter}\"");

        string prevLogsDir = AppDiagnosticsLogger.LogsDirectory;
        string testLogsDir = Path.Combine(Path.GetTempPath(), $"hudnopy_test_logs_{Guid.NewGuid():N}");
        string testLocalDataDir = Path.Combine(Path.GetTempPath(), $"hudnopy_test_local_{Guid.NewGuid():N}");
        string testRoamingDataDir = Path.Combine(Path.GetTempPath(), $"hudnopy_test_roaming_{Guid.NewGuid():N}");
        Directory.CreateDirectory(testLogsDir);
        Directory.CreateDirectory(testLocalDataDir);
        Directory.CreateDirectory(testRoamingDataDir);
        AppDiagnosticsLogger.LogsDirectory = testLogsDir;
        HttpClientHeaderDefaults.LocalDataDirectoryOverride = testLocalDataDir;
        HttpClientHeaderDefaults.RoamingDataDirectoryOverride = testRoamingDataDir;
        WebHttpsCertificate.ClearResolvedPathCacheForTest();
        try
        {
            RunTest("1. Localization: 6-language JSON 100% key parity (baseline: en-GB)", TestLocalizationParity);
            RunTest("2. Localization: string.Format placeholder parity across all 6 languages", TestLocalizationFormatPlaceholders);
            RunTest("3. Default Config: English (en-GB) is primary default language", TestDefaultLanguageIsEnglish);
            RunTest("4. ModuleDisplayCatalog: Official localized module names (6 languages)", TestModuleDisplayCatalog);
            RunTest("5. LandingPadLocatorService: All 45 pads resolve cleanly", TestLandingPadLocator);
            RunTest("6. SurfaceNavigationService: Spherical distance & bearing math", TestSurfaceNavigation);
            RunTest("7. EngineeringWishlistService: Catalog, ToString, and live evaluation", TestEngineeringWishlist);
            RunTest("8. COVAS AI Helpers: Speech normalization, Auto thinking classifier, voice macro match", TestAiCopilotHelpers);
            RunTest("9. ShipLoadoutExportService: EDSY & Coriolis GZip+Base64 URL generation", TestShipLoadoutExport);
            RunTest("10. ExpeditionAnalyticsService: Journal folder analytics & logbook query", TestExpeditionAnalytics);
            RunTest("11. Web HUD Assets: index.html, styles.css, and app.js integrity", TestWebAssetsIntegrity);
            RunTest("12. EliteFileWatcherService: Synthetic Journal, Status, Cargo & LandingPad lifecycle", TestTelemetryWatcherSynthetic);
            RunTest("13. COVAS AI Tags & Local Queries: [[QUERY]]/[[ACTION]] sanitizer and tag formats", TestCovasTagSanitizer);
            RunTest("14. BindingsService & LanguageCatalog: .binds XML parsing & ISO-639 normalization", TestBindingsAndLanguageCatalog);
            RunTest("15. Desktop <-> Web Parity: Web HUD sections match Desktop navigation keys", TestDesktopWebSectionParity);
            RunTest("16. External Integrations v0.3.0: Opt-in toggles, parsers, DSSA 3D sort & Discord IPC", TestExternalIntegrationsV3);
            RunTest("17. WPF XAML Contracts: MainWindow DataGrid headers, UiText keys & ComboBox rules", TestWpfXamlContracts);
            RunTest("18. Web HUD Contracts: All data-*-key, HTML handlers & JS syntax balance", TestWebHudContracts);
            await RunTestAsync("19. Opt-In Isolation & Dispose Idempotency: 0 network when disabled & double-Dispose safe", TestOptInIsolationAndDisposeAsync);
            RunTest("20. AlertService & ExobiologyPredictor: Fuel/hull alerts, dismissal & species insights", TestAlertsAndExobiology);
            await RunTestAsync("21. WebServerService Loopback HTTP: Asset serving & /api/theme 400 validation", TestWebServerLoopbackHttpAsync);
            await RunTestAsync("22. WebServerService WebSocket (/ws): Live snapshot contract & broadcast", TestWebSocketIntegrationAsync);
            RunTest("23. Journal Replay: Full 12-event commander session state machine", TestFullSessionJournalReplay);
            await RunTestAsync("24. Mocked External HTTP APIs: Spansh polling, EDSM intel & Ardent 404 fallback", TestMockedExternalHttpIntegrationsAsync);
            RunTest("25. ConfigService Persistence: AppConfig JSON round-trip & unknown-field resilience", TestConfigRoundTripAndResilience);
            RunTest("26. Deterministic Fuzzing: Corrupt JSON/XML & adversarial COVAS inputs", TestDeterministicFuzzingAndCorruptionResilience);
            RunTest("27. Property-Based Invariants: Surface math, 45x5x6 pads, 3D geometry & EDSY GZip", TestPropertyBasedInvariants);
            await RunTestAsync("28. Concurrency & Thread-Safety: 8-thread EventHub & 5-client WS broadcast stress", TestConcurrencyAndThreadSafetyAsync);
            await RunTestAsync("29. EDDN Privacy & Deduplication: Personal-key strip, Lat/Lon & SHA-256 dedup", TestEddnSanitizationAndDeduplicationAsync);
            await RunTestAsync("30. Web LAN Security & Auth: 302/401/429 rate-limit, Secure cookies & CSP headers", TestWebLanSecurityAndAuthAsync);
            RunTest("31. External Data Unification: Spansh/Local bodies merge, toggle-off purge & CG precedence", TestExternalDataUnificationAndToggleResilience);
            RunTest("32. Crash Sanitization, Support ZIP & WPF MainWindow Layout Smoke-Test", TestCrashSanitizationAndWpfLayoutSmoke);
            RunTest("33. v0.5.0 Visual & Immersion: HUD/EDHM import, Exo radar math, 2D System Map & Update semver", TestVisualImmersionV050);
            RunTest("34. v0.5.0 Overlay, PWA, Deck Editor, Whisper Offline STT & Cockpit Radio", TestV050OverlayPwaDeckWhisperRadio);
            await RunTestAsync("35. GalpediaService: Subject extraction, curated Elite lore & mocked Wikipedia cache", TestGalpediaServiceAsync);
            RunTest("36. v0.6.0 COVAS Proposals, Voice Confirmation, Wake Word, 6-Language Triggers & BGS Tick", TestV060CovasProposalsVoiceAndTriggers);
            await RunTestAsync("37. v0.6.0 Regression: DetailPopupTranslations, Alert Banner/Popup Styles & Web HUD Actions", TestV060DetailPopupAlertsAndWebActionsAsync);
            await RunTestAsync("38. Security & Safety Hardening: ConfigService DPAPI, InputSimulator Macro Recursion & Per-IP Lockout", TestSecurityAndSafetyHardeningAsync);
            RunTest("39. Block A Telemetry & Models Hardening: Snapshot Order, Backpack/Modules, Antimeridian, Hull & Merger", TestBlockATelemetryAndModelHardening);
            await RunTestAsync("40. Block B Alerts, Audio & Radio Hardening: Shields/SRV/Dismissal, Raw Materials, ICY & DSP NaN", TestBlockBAlertsAudioAndRadioHardeningAsync);
            await RunTestAsync("41. Block C COVAS Hardening: Hands-Free Seq/Macro Gate, Thought Skip, URL Security, BGS & Dispose", TestBlockCCovasHardeningAsync);
            await RunTestAsync("42. Block D Exploration, Map, Exobiology, Nav & Calculators Hardening", TestBlockDExplorationMapNavAndCalculatorsAsync);
            await RunTestAsync("43. Block E Integrations, Discord, Galpedia, Spansh, CAPI & Update Hardening", TestBlockEIntegrationsHardeningAsync);
            await RunTestAsync("44. Block F Controls, Bindings, Input, QR, Security & Config Hardening", TestBlockFControlsInputSecurityConfigAsync);
            await RunTestAsync("45. Block G WebServer Concurrency, Security, Endpoints, Web HUD & PWA Hardening", TestBlockGWebServerAndPwaHardeningAsync);
            RunTest("46. Block H Desktop UI, Localization, Docs & Installer Hardening", TestBlockHDesktopUiLocalizationAndDocs);
            RunTest("47. Architecture Isolation: HUDnopy.Core has 0 WPF/WinForms/Drawing refs & shared metadata", TestCoreArchitectureIsolation);
            await RunTestAsync("48. COVAS Orchestration: AskAsync, 2-step ReAct [[QUERY]], Voice Gate, Vision & HttpAiProviderClient SSE", TestCovasOrchestrationWithStubProviderAsync);
            RunTest("49. Block 8 MainWindow & Partials Hardening: Radio SelectStation, Nav Waypoint, Inspector Unwrap, Hotkey & Macro", TestBlock8MainWindowAndPartialsHardening);
            RunTest("50. Block 9 Localization, Contracts, Installer & Docs Hardening", TestBlock9LocalizationContractsInstallerAndDocsHardening);
            await RunTestAsync("51. v0.8.0 Spansh LRU/Search Cache, Opt-In Factions Dump & COVAS Token Optimization", TestV080SpanshCacheFactionsDumpAndCovasTokenOptimizationAsync);
            await RunTestAsync("52. v0.8.0 Immersion, Commander Logbook, Ship COVAS Profiles, Timed Macros & Screenshot Manager", TestV080ImmersionLogbookProfilesMacrosAndScreenshotsAsync);
            await RunTestAsync("53. v0.8.0 Mobile Push, Game HUD XML Sync, OBS Overlay & VR Solo-Overlay", TestV080MobilePushHudXmlObsOverlayAndVrOverlayAsync);
            await RunTestAsync("54. v0.8.0 Navigation Orrery, Anomaly/HGE Predictor, Shopping Trip, Boxel Survey & 3D Route Projector", TestV080NavigationOrreryAnomaliesShoppingBoxelAndStarMapAsync);
            await RunTestAsync("55. v0.8.0 Exobiology Guide, Guardian/Surface Tactical Sites & Raven Colonial", TestV080ExobiologyGuideGuardianSitesAndRavenColonialAsync);
            await RunTestAsync("56. v0.8.0 PIP Advisor, Mining Thresholds, Tactical Encounters & Session Ledger", TestV080PipAdvisorMiningThresholdsEncountersAndLedgerAsync);
            await RunTestAsync("57. v0.8.0 Portable Profile Bundle, Flight Recorder Replay & Declarative Plugins", TestV080ProfileBundleFlightRecorderAndDeclarativePluginsAsync);
            await RunTestAsync("58. v0.8.0 Bass Shaker Haptics, Stream Deck Hardware API & LED UDP Bridge", TestV080HapticsStreamDeckHardwareApiAndUdpLedBridgeAsync);
            await RunTestAsync("59. v0.8.0 Powerplay 2.0 Tactical, Encrypted Wingman Sync & BGS Watchlist Post-Tick", TestV080PowerplayTacticalWingSyncE2eeAndBgsPostTickAsync);
            await RunTestAsync("60. v0.8.0 Outfitting Build Comparator, Fuel Autonomy & Rebuy Auditor", TestV080OutfittingComparatorAutonomyAndRebuyAuditAsync);
            await RunTestAsync("61. v0.8.0 Accessibility Palettes, OpenTrack Head Tracking & Specialized Vision", TestV080AccessibilityHeadTrackingAndSpecializedVisionAsync);
            await RunTestAsync("62. v0.8.0 Emergency Rescue, Canopy Breach, Bartender Safe Sell & Ground CZ", TestV080EmergencyRescueCanopyBreachBartenderAndGczAsync);
            await RunTestAsync("63. v0.8.0 Aviation Checklists, Community Goals & Career Trophy Heatmap", TestV080FlightChecklistsCommunityGoalsAndTrophyHeatmapAsync);
            await RunTestAsync("64. v0.8.0 .binds Vault & Launcher, Auto-Updater & Process/Network Health Monitor", TestV080BindsVaultLauncherUpdaterAndHealthMonitorAsync);
            await RunTestAsync("65. v0.8.0 Planetary Glide Helper, Voice Bearing & Persistent Route Feeder", TestV080PlanetaryGlideVoiceBearingAndRouteFeederAsync);
            await RunTestAsync("66. v0.8.0 Carrier Upkeep Forecaster & Market Order Arbitrage Monitor", TestV080CarrierUpkeepForecasterAndMarketArbitrageAsync);
            await RunTestAsync("67. v0.8.0 Anti-Xeno Tactical, Smuggling Protocol & Rare Goods Route Planner", TestV080AntiXenoSmugglingAndRareGoodsAsync);
            await RunTestAsync("68. v0.8.0 Multi-CMDR FID Isolation, Field Notes, GalNet Voice, Soundboard & Cheatsheet", TestV080MultiCmdrFieldNotesGalnetSoundboardAndCheatsheetAsync);
            await RunTestAsync("69. v0.9.0 Block 1: Streamer Privacy, Bulk Sales Tax & Journal ZIP Archiver", TestV090StreamerPrivacyBulkSalesTaxAndJournalArchiverAsync);
            await RunTestAsync("70. v0.9.0 Block 2: Stored Modules Optimizer, Ship Integrity & Passenger Advisor", TestV090Block2StoredModulesIntegrityAndPassengersAsync);
            await RunTestAsync("71. v0.9.0 Block 3: Asteroid Respawn Tracker & Astrophotography Orbital Alignments", TestV090Block3AsteroidRespawnsAndAstrophotographyAsync);
            await RunTestAsync("72. v0.9.0 Block 4: Local Chat Translator & Comms Quick-Reply Panel", TestV090Block4CommsTranslatorAndQuickReplyAsync);
            await RunTestAsync("73. v0.9.0 Block A: Synthesis Advisor, Notoriety Timer & SLF Crew Auditor", TestV090BlockASynthesisNotorietyAndSlfCrewAsync);
            await RunTestAsync("74. v0.9.0 Block B: Real PWA, Cockpit Red Shift Night Mode & MFD Layout Editor", TestV090BlockBPwaNightModeAndLayoutEditorAsync);
            await RunTestAsync("75. v0.9.0 Block C: Combat Post-Mortem, Buckyball Splits/PB & Unlock Roadmap", TestV090BlockCPostMortemBuckyballAndUnlockRoadmapAsync);
            await RunTestAsync("76. v0.9.0 Block D: At-Risk Capital, AFK Guardian & 0% Paint Trophy Guard", TestV090BlockDAtRiskAfkGuardianAndPaintGuardAsync);
            await RunTestAsync("77. v0.9.0 Block E: Jump Range Sandbox, Station Quick-Flip & Pad Size Guard", TestV090BlockEJumpSandboxQuickFlipAndPadGuardAsync);
            await RunTestAsync("78. v0.9.0 Block F: Discovery Cards PNG, Cadet Tutor & Dedicated CQC Tracker", TestV090BlockFDiscoveryCardsCadetTutorAndCqcAsync);
            await RunTestAsync("79. v0.9.0 Block G: Galactic Codex Tracker (42 Regions) & Nearby Lore Radar", TestV090BlockGCodexTrackerAndLoreRadarAsync);
            await RunTestAsync("80. v1.0.0 Block 1A: SQLite WAL Engine, Spansh FTS5/L2 Cache & Incremental Journal Indexer", TestV100Block1ASqliteSpanshAndJournalIndexAsync);
            await RunTestAsync("81. v1.0.0 Block 1B: SQLite Historical Repositories & Non-Destructive JSON Migration", TestV100Block1BHistoricalRepositoriesAndMigrationAsync);
            await RunTestAsync("82. v1.0.0 Block 2: Opt-In Local MCP Server, Streamer Privacy & Control Deck Focusable=False", TestV100Block2McpServerAndDeckFocusAsync);
            await RunTestAsync("83. v1.0.0 Block 3: Pure net10.0 Decoupling, Linux/Windows Adapters & Headless Host", TestV100Block3CrossPlatformDecouplingAsync);
            await RunTestAsync("84. v1.2.0 Block D3: Linux PulseAudio/PipeWire Backend, PulseSimpleWavePlayer & ffmpeg Radio Pipe", TestV120BlockD3LinuxAudioAsync);
            await RunTestAsync("85. v1.2.0 Block D4: Velopack Delta Updater, Ephemeral current\\ Data Protection & Release Contracts", TestV120BlockD4VelopackAsync);
            await RunTestAsync("86. v1.2.1 Flight Safety & Makers: Prometheus /metrics, SCO, SRV Copilot, Silent Running, Controls Trainer & Universal CSV", TestV121FlightSafetyAndMakersAsync);
            await RunTestAsync("87. v1.2.1 OpenDeck / Stream Deck (OpenAction): SVG Renderer, Hardware API Security, Packager & NativeAOT Bridge", TestV121OpenDeckHardwareAsync);
        }
        finally
        {
            await SharedRestWebHost.ShutdownAsync();
            ExpeditionAnalyticsService.DisposeDefaultIndexStoreForTests();
            AppDiagnosticsLogger.LogsDirectory = prevLogsDir;
            WebHttpsCertificate.DisposeCachedCertificate();
            string resolvedCert = WebHttpsCertificate.GetResolvedCertificatePathForTest();
            string leakedCert = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "web-certificate.dat");
            try { if (File.Exists(resolvedCert)) File.Delete(resolvedCert); } catch { }
            try { if (File.Exists(leakedCert)) File.Delete(leakedCert); } catch { }
            HttpClientHeaderDefaults.LocalDataDirectoryOverride = null;
            HttpClientHeaderDefaults.RoamingDataDirectoryOverride = null;
            WebHttpsCertificate.ClearResolvedPathCacheForTest();
            try { if (Directory.Exists(testLogsDir)) Directory.Delete(testLogsDir, recursive: true); } catch { }
            try { if (Directory.Exists(testLocalDataDir)) Directory.Delete(testLocalDataDir, recursive: true); } catch { }
            try { if (Directory.Exists(testRoamingDataDir)) Directory.Delete(testRoamingDataDir, recursive: true); } catch { }
        }

        totalSw.Stop();
        if (!string.IsNullOrWhiteSpace(_filter) && _passed + _failed == 0)
        {
            Console.Error.WriteLine($"No tests matched filter \"{_filter}\".");
            return 2;
        }
        if (!string.IsNullOrWhiteSpace(_junitPath))
            WriteJunitXmlReport(_junitPath, totalSw.ElapsedMilliseconds);

        Console.WriteLine();
        Console.WriteLine($"Results: {_passed} passed, {_failed} failed{(_skipped > 0 ? $", {_skipped} skipped" : "")} ({totalSw.ElapsedMilliseconds} ms).");
        if (string.IsNullOrWhiteSpace(_filter) && _results.Count > 0)
        {
            var slowest = _results
                .Where(static r => !r.Skipped)
                .OrderByDescending(static r => r.ElapsedMs)
                .Take(3)
                .Select(static r =>
                {
                    int colon = r.Name.IndexOf(':');
                    string shortName = colon > 0 ? r.Name[..colon] : r.Name;
                    return $"{shortName} ({r.ElapsedMs} ms)";
                });
            Console.WriteLine($"Slowest: {string.Join(", ", slowest)}.");
        }
        return _failed == 0 ? 0 : 1;
    }

    private static string SanitizeXmlText(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "";
        var sb = new System.Text.StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            if (char.IsSurrogatePair(value, i))
            {
                sb.Append(value[i]);
                sb.Append(value[i + 1]);
                i++;
                continue;
            }
            char c = value[i];
            if (System.Xml.XmlConvert.IsXmlChar(c))
                sb.Append(c);
        }
        return sb.ToString();
    }

    private static void WriteJunitXmlReport(string outputPath, long totalMs)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var suite = new XElement("testsuite",
            new XAttribute("name", "HUDnopy.Tests"),
            new XAttribute("tests", _results.Count),
            new XAttribute("failures", _failed),
            new XAttribute("errors", 0),
            new XAttribute("skipped", _skipped),
            new XAttribute("time", (totalMs / 1000.0).ToString("0.000", CultureInfo.InvariantCulture)));

        foreach (var r in _results)
        {
            var tc = new XElement("testcase",
                new XAttribute("classname", "HUDnopy.Tests"),
                new XAttribute("name", SanitizeXmlText(r.Name)),
                new XAttribute("time", (r.ElapsedMs / 1000.0).ToString("0.000", CultureInfo.InvariantCulture)));

            if (r.Skipped)
                tc.Add(new XElement("skipped"));
            else if (!r.Passed)
            {
                var failure = new XElement("failure",
                    new XAttribute("message", SanitizeXmlText(r.ShortMessage ?? "Test failed")));
                string sanitizedTrace = SanitizeXmlText(r.StackTrace);
                if (!string.IsNullOrEmpty(sanitizedTrace))
                    failure.Value = sanitizedTrace;
                tc.Add(failure);
            }

            suite.Add(tc);
        }

        new XDocument(new XDeclaration("1.0", "utf-8", null), suite).Save(outputPath);
        Console.WriteLine($"JUnit XML report written to {outputPath}");
    }

    private static bool MatchesFilter(string name) =>
        string.IsNullOrWhiteSpace(_filter) || name.Contains(_filter, StringComparison.OrdinalIgnoreCase);

    private static void RunTest(string name, Action test)
    {
        if (!MatchesFilter(name))
        {
            _skipped++;
            _results.Add(new TestCaseResult(name, true, true, 0, null, null));
            return;
        }

        var sw = Stopwatch.StartNew();
        try
        {
            test();
            sw.Stop();
            Console.WriteLine($"[PASS] {name} ({sw.ElapsedMilliseconds} ms)");
            _passed++;
            _results.Add(new TestCaseResult(name, true, false, sw.ElapsedMilliseconds, null, null));
        }
        catch (Exception ex)
        {
            sw.Stop();
            Console.WriteLine($"[FAIL] {name}: {ex.Message}");
            _failed++;
            _results.Add(new TestCaseResult(name, false, false, sw.ElapsedMilliseconds, ex.Message, ex.ToString()));
        }
    }

    private static async Task RunTestAsync(string name, Func<Task> test)
    {
        if (!MatchesFilter(name))
        {
            _skipped++;
            _results.Add(new TestCaseResult(name, true, true, 0, null, null));
            return;
        }

        var sw = Stopwatch.StartNew();
        try
        {
            using var timeoutCts = new CancellationTokenSource();
            var runTask = test();
            var completed = await Task.WhenAny(runTask, Task.Delay(AsyncTestTimeout, timeoutCts.Token));
            if (completed != runTask)
            {
                sw.Stop();
                _ = runTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                string msg = $"Timed out after {AsyncTestTimeout.TotalSeconds:0}s";
                Console.WriteLine($"[FAIL] {name}: {msg}");
                _failed++;
                _results.Add(new TestCaseResult(name, false, false, sw.ElapsedMilliseconds, msg, null));
                return;
            }
            timeoutCts.Cancel();
            await runTask;
            sw.Stop();
            Console.WriteLine($"[PASS] {name} ({sw.ElapsedMilliseconds} ms)");
            _passed++;
            _results.Add(new TestCaseResult(name, true, false, sw.ElapsedMilliseconds, null, null));
        }
        catch (Exception ex)
        {
            sw.Stop();
            Console.WriteLine($"[FAIL] {name}: {ex.Message}");
            _failed++;
            _results.Add(new TestCaseResult(name, false, false, sw.ElapsedMilliseconds, ex.Message, ex.ToString()));
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static string? _cachedRepoRoot;
    private static readonly Dictionary<string, Dictionary<string, Dictionary<string, string>>> CachedLanguageSections = new(StringComparer.OrdinalIgnoreCase);

    private static string FindRepoRoot()
    {
        if (_cachedRepoRoot is not null)
            return _cachedRepoRoot;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "HUDnopy.slnx")))
                return _cachedRepoRoot = dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate HUDnopy.slnx repository root.");
    }

    private static string GetLanguagesDirectory() =>
        Path.Combine(FindRepoRoot(), "HUDnopy.Core", "Resources", "Languages");

    private static Dictionary<string, Dictionary<string, string>> LoadLanguageSections(string lang)
    {
        if (CachedLanguageSections.TryGetValue(lang, out var cached))
            return cached;
        string path = Path.Combine(GetLanguagesDirectory(), $"{lang}.json");
        Assert(File.Exists(path), $"Missing language file: {path}");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var sections = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var sec in doc.RootElement.EnumerateObject())
        {
            if (sec.Value.ValueKind != JsonValueKind.Object)
                continue;
            var entries = new Dictionary<string, string>(StringComparer.Ordinal);
            void Collect(string prefix, JsonElement obj)
            {
                foreach (var prop in obj.EnumerateObject())
                {
                    string key = prefix.Length == 0 ? prop.Name : $"{prefix}.{prop.Name}";
                    if (prop.Value.ValueKind == JsonValueKind.String)
                        entries[key] = prop.Value.GetString() ?? "";
                    else if (prop.Value.ValueKind == JsonValueKind.Object)
                        Collect(key, prop.Value);
                    else
                        throw new InvalidDataException($"Unexpected JSON value kind '{prop.Value.ValueKind}' at {lang}.{sec.Name}.{key}.");
                }
            }
            Collect("", sec.Value);
            sections[sec.Name] = entries;
        }
        CachedLanguageSections[lang] = sections;
        return sections;
    }
}
