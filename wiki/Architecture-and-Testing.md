# Architecture, Security Model & Testing

**Contents:** [Data Flow Diagram](#high-level-data-flow) · [Repository Layout](#complete-modular-repository-layout-7-projects) · [Concurrency & Shutdown](#concurrency-snapshot-safety--deterministic-shutdown) · [Security & Storage](#security-architecture-summary--storage-isolation) · [87 CI Test Suites](#automated-verification-87-ci-test-suites---filter----junit)

---

## High-Level Data Flow

```mermaid
flowchart TD
  ED["Elite Dangerous (Journals, Status, Cargo, Market, ModulesInfo)"] --> FW["EliteFileWatcherService (Volatile ShipState + GameEventHub)"]
  REC["FlightRecorderService (IsReplay 1x / 2x / 5x)"] --> FW
  FW --> DB["SQLite WAL/FTS5 (hudnopy-history.db, spansh-cache.db, journal-index.db)"]
  FW --> WPF["HUDnopy.Desktop (Windows WPF Shell + Platform.Windows)"]
  FW --> LIN["HUDnopy.Headless (Linux x64 / SteamOS + Platform.Linux)"]
  FW --> ALT["AlertService (82 rules) + NAudio 3.4 (Piper, Soundboard, Haptics)"]
  FW --> AI["AiCopilotService (Zero-LLM, 48 QUERY, 46 ACTION, Vision, Cadet)"]
  FW --> INT["12 Opt-In Integrations (Bypassed during IsReplay)"]
  FW --> WEB["WebServerService (Kestrel HTTPS + Brotli / GZip)"]
  WEB --> MFD["Web MFD & PWA (/ws, 19 ES modules, hudnopy-shell-v2)"]
  WEB --> MCP["Opt-In Local MCP Server (POST /mcp, JSON-RPC 2.0)"]
  WEB --> HW["Hardware API (/ws/hardware) & OBS Overlay (/obs-overlay)"]
  WEB --> WING["E2EE Wingman Sync (/ws/wing, AES-256-GCM)"]
```

---

## Complete Modular Repository Layout (7 Projects)

HUDnopy enforces a strict **7-project cross-platform architecture** verified by CI Suites #47 and #83: **`HUDnopy.Core`** targets pure **`net10.0`** and holds all headless domain models, SQLite storage, localization, telemetry, alerts, audio/radio, exploration/operations/tactical/hardware services, OpenDeck packager, integrations, AI copilot, MCP server, and Kestrel Web Server with **zero WPF, WinForms, or `System.Drawing` references**; **`HUDnopy.Platform.Windows`** (`net10.0-windows`) and **`HUDnopy.Platform.Linux`** (pure `net10.0`) implement OS boundaries; **`HUDnopy.Headless`** (pure `net10.0`) runs the standalone Linux/cross-platform console host; **`HUDnopy.OpenDeckBridge`** (pure `net10.0`, NativeAOT) bridges OpenAction / Stream Deck hosts to the loopback Hardware API; and **`HUDnopy.Desktop`** (`net10.0-windows`, `UseWPF`) hosts the Windows WPF shell. Shared version and assembly metadata live in `Directory.Build.props`.

<details>
<summary><b>Expand complete repository directory tree</b></summary>

```text
HUDnopy/
├── Directory.Build.props                # Single source of truth for Version, Authors, Copyright, License & AssemblyMetadata
├── HUDnopy.slnx                         # Solution linking all 7 projects (Core, Platform.{Windows,Linux}, Headless, OpenDeckBridge, Desktop, Tests)
├── HUDnopy.Platform.Windows/            # Windows OS adapters (net10.0-windows: DPAPI, SendInput, Root Cert Store, Elite paths)
├── HUDnopy.Platform.Linux/              # Linux/SteamOS adapters (pure net10.0: AES-256-GCM enc:v1:, PulseAudio/PipeWire + ffmpeg radio, /dev/uinput/ydotool/xdotool, NSS certutil, Proton 359320 discovery)
├── HUDnopy.Headless/                    # Pure net10.0 CLI console host (Web MFD, telemetry, SQLite stores & optional MCP server)
├── HUDnopy.OpenDeckBridge/              # Standalone NativeAOT OpenAction / Stream Deck bridge (zero external deps, pure net10.0)
├── HUDnopy.Desktop/
│   ├── HUDnopy.Desktop.csproj           # Desktop WPF executable shell (UseWPF, Velopack 1.2.161, PublishReadyToRun)
│   ├── Program.cs                       # VelopackApp.Build().Run() bootstrap prior to WPF startup & single-instance mutex
│   ├── App.xaml / App.xaml.cs           # Single-instance Mutex, global exception circuit breaker, OnSessionEnding & Core port injection
│   ├── MainWindow.xaml / .xaml.cs       # Main WPF cockpit shell, BeginUiDispatch, tray lifecycle & safe shutdown
│   └── UI/
│       ├── Windows/                     # HudOverlayWindow (WS_EX_TRANSPARENT + VR QoL), FirstRunWizardWindow
│       ├── Platform/                    # VelopackUpdateService, WpfThemeApplier, WpfQrCodeRenderer, WindowsScreenCaptureProvider, WpfScreenshotImageConverter, WpfDiscoveryCardRenderer
│       ├── Converters/                  # LocalizationConverters.cs (WPF IValueConverters backed by Core localization catalogs)
│       ├── MainWindow/                  # 16 modular partials (AiCopilot, AudioAndRadio, DashboardLayout, DeckEditor, DetailInspector, DiagnosticsAndAbout, ExplorationAndLore, Integrations, Localization, Operations, Overlay, SettingsAndAlerts, Spansh, TacticalAndUtilities, Telemetry, WebAndFilters)
│       ├── Controls/                    # 13 custom controls (SystemMap2D, ExobiologyRadar, RouteStarMap, GalaxyHeatmap, SurfaceSiteSchematic, AvionicsVisualControls, DetailGrid, InputConstraint, NativeColorDialog, SecretInputBox, TableHeader, UiText, WpfTrayIcon)
│       ├── Themes/                      # Shared WPF styles (SettingsStyles.xaml + DynamicResource accessibility palettes)
│       └── Views/                       # 5 IHudView modular views: NavigationView, OperationsView, InventoryView, ActivityView + lazy-loaded SettingsView (ViewConfigHost)
├── HUDnopy.Core/                        # Pure net10.0 class library (0 WPF/WinForms/System.Drawing dependencies)
│   ├── HUDnopy.Core.csproj              # AspNetCore.App, Microsoft.Data.Sqlite 11.0.1, NAudio 3.4.0, System.Speech 11.0.1, ProtectedData 11.0.1, Whisper.net 1.9.6 & Runtime
│   ├── Abstractions/                    # PlatformServices + OS/Core ports (IAudioOutputBackend, ISecretProtector, IInputInjector, ICertificateTrustStore, IElitePathResolver, ICommanderScopedService, IHudThemeApplier, IScreenCaptureProvider, IDiscoveryCardRenderer)
│   ├── Storage/                         # Embedded SQLite WAL/FTS5 engine: Sqlite/ (HudnopyDatabase, SchemaMigrations), Indexing/ (JournalIndexStore), Caches/ (SpanshSqliteCacheStore), Repositories/ (CommanderHistoryDatabase, TacticalEncounter, SessionLedger, CommanderHistory)
│   ├── Audio/                           # AlertSoundService, AlertSpeechService, AudioPlaybackHelper, CockpitRadioService, Piper/Whisper, Soundboard, GalNet Voice & alert-sound-library.json
│   ├── Catalogs/                        # Static catalogs (ExobiologyVisualGuide, GalacticCodex, LoreRadar, MaterialMetadata, ModuleDisplay, OdysseyMaterial, RareGoodsFinder, ShipPadSize, SurfaceSiteTactical)
│   ├── Infrastructure/                  # ConfigService (DPAPI), StreamerPrivacyService, JournalArchiverService, HttpCircuitBreaker, AppDiagnosticsLogger, CoreJsonContext, Auto-Updater, DeclarativePluginService, ProfileBundleService, SystemHealthMonitorService, QrCodeGenerator, GameHudThemeImportService
│   ├── Localization/                    # LanguageCatalog (FrozenDictionary + cultures), DictionaryTranslationCatalog & 22 typed *Translations catalogs (`118` detailPopup keys)
│   ├── Models/                          # Domain models split into AiCopilot/, Config/, Exploration/, Operations/, Platform/, Tactical/, Telemetry/
│   ├── Resources/Languages/             # 6 JSON packs (en-GB, es-ES, fr-FR, de-DE, ru-RU, pt-BR) — 100% key & placeholder parity
│   └── Services/
│       ├── ApplicationServices.cs       # Core composition root managing service startup & deterministic reverse-dependency shutdown
│       ├── AiCopilot/                   # Collaborators (HttpAiProviderClient with SseParser, SentenceStreamSpeaker, AiPromptBuilder, AiQueryExecutor, AiConfigProposalManager, SpecializedVisionService, ShipCovasProfileResolver, CadetTutorService) + LocalQueries & Actions partials
│       ├── Alerts/                      # AlertService coordinator + TelemetryRules, JournalRules, JournalFactories partials
│       ├── CommunitySync/               # EddnSyncClient, EdsmSyncClient, InaraSyncClient, CommunitySyncService & helpers
│       ├── Exploration/                 # Astrophotography, BuckyballTimer, CodexTracker, LoreRadar, SystemMapLayoutBuilder, ExobiologyPredictor, ExplorationAnomalyEngine, BoxelSurvey, RouteFeeder, PlanetaryNavigationAssist, ExpeditionAnalytics, CommanderLogbook, FieldNotes, ScreenshotManager, SurfaceNavigation
│       ├── HardwareAndInput/            # BindingsService, BindsProfileLauncherService, ControlsTrainerService, DeckLayoutService (512 KB JSON import cap), HardwareTelemetrySnapshotBuilder, HardwareTelemetrySvgRenderer, InputSimulatorService, HeadTrackingService, HapticTelemetryService, HardwareTelemetryBridgeService, PrometheusMetricsBuilder
│       ├── Integrations/                # FrontierCapiService, SpanshSystemDataService (4 partials), SpanshFactionsDumpService, DiscordIntegrationService, EliteBgsWatchlistService, ArdentMarketService, EdastroCanonnService, GalpediaService, GalnetService, GalaxyStatusService, MobilePushNotificationService, RavenColonialService
│       ├── Mcp/                         # Opt-in local MCP JSON-RPC 2.0 server (McpProtocolModels, HudnopyMcpServerService: 9 tools, 3 resources)
│       ├── OpenDeck/                    # OpenDeckModels, OpenDeckPluginPackager generating com.hudnopy.deck.sdPlugin + hardware-bridge.json
│       ├── Operations/                  # Trade/ (BulkSalesTax, StationQuickFlip, CarrierAnalytics, SmugglingAndRareGoods), FleetAndEngineering/ (StoredModulesOptimizer, ShipIntegrity, PadSizeGuard, ShipAutonomy, SynthesisAdvisor, UnlockRoadmap, EngineeringWishlist, ShoppingPlanner, RebuyAudit, OutfittingComparator, LandingPadLocator, LoadoutExport), Mining/ (AsteroidRespawn, MiningProspector) + PassengerAdvisor, CommsHub, Checklists, SessionLedger, UniversalCsvExportService
│       ├── TacticalAndSurvival/         # FlightSafetyCopilotService, SearchAndRescueService, WingSyncService (E2EE), PowerplayTactical, NotorietyTracker, SlfCrewTracker, CombatPostMortem, AfkGuardian, CqcTracker, TacticalEncounter, AntiXenoTactical, CanopyBreachProtocol, GroundConflictZone, EmergencyRescue, PipAdvisorEngine
│       ├── Telemetry/                   # TelemetryStateEngine partials, EliteFileWatcherService partials, UnifiedDataMerger & FlightRecorderService
│       └── WebServer/                   # WebServerService + Security, Endpoints.cs, Endpoints.{Navigation,Operations,Tactical,Immersion,Hardware,Mcp}, Snapshot, WebSnapshotPayload, WebHttpsCertificate, WebAccessControl, WebUiDocument
├── Web/                                 # index.html (modulepreload + data-action), styles.css, app.js, js/*.js (17 acyclic ES modules), obs-overlay.{html,js}, manifest.json, sw.js (hudnopy-shell-v2), PNG icons & icon.svg
├── docs/                                # 6-language GitHub Pages site (strict style-src 'self' CSP, og-preview.png) & hardened OAuth callback relay
├── wiki/                                # 15 domain-structured Markdown docs + _Sidebar.md (synced by wiki-sync.yml)
└── HUDnopy.Tests/                       # Zero-dependency CI runner (Program.cs) + Suites/ (20 domain suite files + TestDoubles.cs; 87 suites, --filter, JUnit XML)
```

</details>

---

## Concurrency, Snapshot Safety & Deterministic Shutdown

- **Immutable Snapshot Swaps & Pre-Serialized Web Payloads:** `EliteFileWatcherService` updates internal collections cleanly (copy-on-write lists, locked `SystemNotes`) and swaps `Volatile.Write(ref _publishedState, _state.Snapshot())` *prior* to invoking `GameEventHub.Publish` or `StateUpdated`. `WebServerService.Snapshot` emits strongly-typed DTOs via source-generated `WebSnapshotJsonContext` with **32** `PreSerializedJson` raw UTF-8 cached sections (verified byte-for-byte against reflection and invalidated atomically under `StreamerPrivacy`).
- **UI & Background Coordination:** Background notifications marshal through `BeginUiDispatch` checking `_isExplicitExit || Dispatcher.HasShutdownStarted`; async UI searches discard stale replies using monotonic `Interlocked` sequence counters.
- **Lock-Free Native Audio Teardown:** `CockpitRadioService`, `AlertSpeechService`, `PiperTtsService`, and `WhisperSttService` detach handles under short locks and dispose unmanaged `WaveOut`, `WaveIn`, or child processes outside locks to prevent AB-BA deadlocks and orphan processes.
- **Clean Shutdown Sequence:** `ExitApplicationDefinitively()` (and `App.OnSessionEnding` via `CleanupUiResourcesOnShutdown()`) flushes pending debounced timers, cancels `_windowLifetimeCts` / `_routeDetailEnrichCts` / Spansh & AI turn CTS tokens, tears down hotkeys, overlay, and Win32 tray icon (`WpfTrayIcon`), awaits **Kestrel `StopAsync()` + `Dispose()` first** so no live Web request hits disposed services, and then disposes `AiCopilot`, integrations, `_fileWatcher` (`ShipState`), and audio/speech/radio/Whisper/Piper sequentially in reverse dependency order (`ApplicationServices.Dispose()`). Uses .NET 10 `[LibraryImport]` P/Invoke, `System.Net.ServerSentEvents.SseParser`, and `CoreJsonContext` source generation across the headless core.

---

## Security Architecture Summary & Storage Isolation

- **Storage Isolation (`%LocalAppData%\HUDnopy` / Config Dir vs `%AppData%\HUDnopy`):** The active config directory (typically `%LocalAppData%\HUDnopy\`, XDG data dir on Linux, or portable app folder) stores settings & Control Deck layout (`config.json`), `BindsVault/`, `Commanders/<FID>/`, `hudnopy-history.db` (SQLite WAL), `Logbook/`, `Vision/`, `Checklists/`, and `route-feeder.json`, while machine-bound storage also holds `spansh-cache.db` (GZip LRU + FTS5), `journal-index.db`, `galpedia_cache.json`, `whisper/`, `Piper/`, `logs/`, `web-certificate.dat` (`0600` on non-Windows), `frontier_capi.dat` (`0600` on non-Windows), and Linux `.keystore.key` (`0600`). Roaming (`%AppData%\HUDnopy\`) stores `Plugins/`, `Recordings/`, and `bgs-watchlist-history.json`.
- **Fail-Closed Cross-Platform Secrets:** API keys, Discord webhook URLs, Push tokens (`PushNtfyToken`, `PushTelegramBotToken`), Raven Colonial (`rcc-key`), Wing Sync keys (`WingSyncSecretKey`), and Frontier cAPI tokens encrypt via **Windows DPAPI** (`dpapi:`) or **Linux `AES-256-GCM`** (`enc:v1:` with `0700` dir, inter-process lockfile, `0600` keystore, and `Flush(true)`); failures fail closed instead of persisting plaintext. Portable `.zip` Profile Bundles strip all secrets cleanly on export (`CWE-1236`-safe CSVs, Zip-Slip-verified imports, and graceful corrupt-SQLite handling).
- **Strict Network, MCP, E2EE & SSRF Hardening:** ECDSA P-256 HTTPS (`EphemeralKeySet` public-cert cache), `HttpOnly; Secure; SameSite=Strict` cookies, per-IP brute-force lockouts & session revocation, `Origin` + `Sec-Fetch-Site` enforcement, loopback-only opt-in `POST /mcp` (`404` disabled, `403` CSRF, `64 KiB` / `413` body cap, Streamer Privacy redaction), `Referrer-Policy: no-referrer`, `X-Frame-Options: DENY`, strict CSP (`script-src 'self'` without `'unsafe-inline'`, zero inline HTML event handlers, ES module allowlist under `/js/{file}`), RFC `q=0` compression compliance, `hudnopy-shell-v2` SW rules (caching public static shell assets only), `HKDF-SHA256` + `AES-256-GCM` Wingman E2EE (`±90 s` timestamp window + AAD binding + 256-nonce replay filter), live public-routable DNS IP validation (`IsPublicRoutableIp`) on plugin webhooks/streams, loopback/RFC1918 containment on UDP hardware bridges, and PE `MZ` + SHA-256 self-updater verification.
- **Input, Replay & Execution Containment:** Multi-preset `.binds` scope isolation, DTD-prohibited XML readers, validated `Process.Start` HTTPS launches, Set-1 scan code simulation scoped to *Elite Dangerous* windows, zero-egress `IsReplay` firewall across all integrations, and recursive dangerous hands-free macro gating (`DangerousHandsFreeBindings`).

---

## Automated Verification (**87 CI Test Suites**, `--filter` & `--junit`)

`HUDnopy.Tests` runs natively in CI (`.github/workflows/ci.yml` & `release.yml` alongside ESM `--input-type=module --check` on `Web/app.js`, `Web/js/*.js`, and `Web/obs-overlay.js`, `node --check` on `Web/sw.js` and `docs/*.js`, plus `Web/manifest.json` JSON validation) with zero external NuGet test packages, `--filter` / `--junit` XML reporting, `30 s` per-suite `WaitAsync` timeouts, RAII temp/mock-HTTP isolation (`LocalDataDirectoryOverride`, `RoamingDataDirectoryOverride`), and warm `SharedRestWebHost` reuse:
- **Suites #1–#10:** Nested 6-language JSON parity & `string.Format` placeholders (including `alerts` and `navigation`), `ModuleDisplayCatalog`, all 45 Landing Pads, Spherical Surface Math, 11 Engineering Wishlist blueprints, COVAS helpers, EDSY/Coriolis export, Expedition Analytics.
- **Suites #11–#20:** Web HUD & WPF XAML contracts, synthetic Journal/Status/Cargo lifecycle, COVAS tags, `.binds` & `LanguageCatalog` boundary normalization, Desktop ↔ Web parity, external community integrations, zero-network opt-in isolation & double-`Dispose`, Alerts & Exobiology math.
- **Suites #21–#32:** Live Kestrel loopback HTTP/WebSocket concurrency stress, 12-event full session replay, mocked Spansh/EDSM/Ardent HTTP, DPAPI config round-trip, deterministic fuzzing, property-based invariants, 8-thread `EventHub` stress, EDDN privacy/dedup, LAN auth/CSP/429 security, External Data Unification, sanitized Support ZIP & WPF `MainWindow` STA layout smoke-test.
- **Suites #33–#38:** EDHM/Exo Radar/2D System Map/SemVer, Overlay/PWA/Deck/Whisper/Cockpit Radio, Galpedia, COVAS Level 3 proposals/Voice Confirmation/BGS Tick, Touch Detail Inspector/Popup vs Banner routing/Web actions, DPAPI & macro cycle security.
- **Suites #39–#46 *(Deep Hardening)*:** Snapshot ordering, Odyssey `Backpack.json`, `±180°` antimeridian wrap, ICY regex & DSP `NaN` guards, COVAS hands-free & URI checks, Spansh/cAPI/Discord/UpdateCheck edge cases, ISO QR matrix & `InputConstraint` drop/paste, WebServer `q=0`/object-JSON/413/IP revocation, and localization, `ParseGlobalHotkey`, `docs/callback.html`, CI & installer contracts.
- **Suite #47 *(Core Architecture Isolation)*:** Verifies by reflection that `HUDnopy.Core` has **zero** WPF, WinForms, or `System.Drawing` assembly references, shares `Directory.Build.props` version metadata with Desktop `HUDnopy`, embeds `HUDnopy.HUDnopy.ico` for headless `/favicon.ico`, and delegates theme application (`IHudThemeApplier`) and screen capture (`IScreenCaptureProvider`) cleanly through core boundary ports.
- **Suite #48 *(COVAS Orchestration with Stub Provider)*:** Verifies `AiCopilotService` orchestration offline against a stubbed `IAiProviderClient` (`AskAsync` history & streaming chunks, 2-step ReAct `[[QUERY]]` loop, `AskWithAudioWavAsync` `[[IGNORE]]`/`[[SILENCE]]`/`[[WAKE]]`/`[[PROPOSAL_CONFIRM]]` & follow-up window, `AskWithScreenVisionAsync` capture forwarding, `SentenceStreamSpeaker` decimal/tag handling, injected provider disposal ownership, and `HttpAiProviderClient` SSE + HTTP 400 thinking-fallback via `FakeHttpMessageHandler`).
- **Suite #49 *(MainWindow & Desktop UI Hardening)*:** Verifies `CockpitRadioService.SelectStation`, `MainWindow.ResolveNextNavWaypoint`, inspector helpers, `ParseGlobalHotkey`, `IsValidMacroSequence`, DeckEditor lock ordering, privacy sanitization, dynamic theme brushes, custom visual controls, and `SettingsView.xaml` contracts.
- **Suite #50 *(Localization, Contracts, Velopack Packaging & Docs Hardening)*:** Verifies cached `LanguageCatalog.GetCulture`, `DictionaryTranslationCatalog.StripEscapedBraces`, bounded `JournalTranslations.Summary` / `AlertSpeechTranslations` / `SpanshTranslations` / `OperationsTranslations` fallbacks, Velopack packaging/entry-point & `release.yml` contracts, `SettingsView.xaml` version alignment, Web JS `state.*Translations` key parity, `es-ES` comma-decimal formatting resilience, anti-mojibake, and `docs/` / `README.md` / `wiki/` parity (including zero embedded release notes and valid internal Wiki links).
- **Suites #51–#68 *(Tactical, Exploration, Operations & Immersion Subsystems)*:** Covers Spansh LRU/search cache + `factions.json.gz` dump & COVAS token optimization (#51), Immersion/Logbook/Ship COVAS Profiles/Timed Macros/Screenshot Manager (#52), Mobile Push/Game HUD XML Sync/OBS Overlay/VR QoL (#53), Orrery/Anomaly+HGE Predictor/Shopping Trip/Boxel/3D Route Projector (#54), Exobiology Guide/Tactical Sites/Raven Colonial (#55), PIP Advisor/Mining Thresholds/Tactical Encounters/Session Ledger (#56), Portable Profile Bundle/Flight Recorder/Declarative Plugins (#57), Bass Shaker Haptics/Stream Deck Hardware API/LED UDP (#58), Powerplay 2.0/Wing Sync E2EE/BGS Post-Tick (#59), Outfitting Build Comparator/Autonomy/Rebuy Auditor (#60), Accessibility Palettes/OpenTrack/Specialized Vision (#61), Emergency Rescue/Canopy Breach/Bartender Safe-Sell/Ground CZ (#62), Aviation Checklists/CGs/Trophy Heatmap (#63), `.binds` Vault/Auto-Updater/Health Monitor (#64), Planetary Glide/Voice Bearing/Route Feeder (#65), Carrier Upkeep Forecaster/Market Arbitrage (#66), Anti-Xeno/Smuggling/Rare Goods (#67), and Multi-CMDR FID Isolation/Field Notes/GalNet Voice/Soundboard/Cheatsheet (#68).
- **Suites #69–#79 *(Fleet Maintenance, Privacy, PWA, Combat Analytics & Galactic Lore)*:** Covers Streamer Privacy, Bulk Sales Tax & Journal ZIP Archiver (#69), Stored Modules Optimizer, Ship Integrity & Passenger Advisor (#70), Asteroid Respawn Tracker & Astrophotography (#71), Local Chat Translator & Comms Quick-Reply (#72), Synthesis Advisor, Notoriety Timer & SLF Crew Auditor (#73), Real PWA, Cockpit Red Shift & Visual MFD Layout Editor (#74), Combat Post-Mortem, Buckyball Splits/PB & Unlock Roadmap (#75), At-Risk Capital, AFK Guardian & 0% Paint Trophy Guard (#76), Jump Range Sandbox, Station Quick-Flip & Pad Size Guard (#77), Discovery Cards PNG, Cadet Tutor & CQC Tracker (#78), and Galactic Codex Tracker (42 Regions) & Nearby Lore Radar (#79).
- **Suites #80–#87 *(SQLite WAL/FTS5, Local MCP Server, Focus Isolation, Linux Headless/Audio, Velopack, Flight Safety & OpenDeck)*:** Covers embedded SQLite WAL engine, `spansh-cache.db` FTS5/L2 LRU & atomic `JournalIndexStore` (#80), `hudnopy-history.db` historical repositories, `5,000`-session retention & non-destructive legacy JSON migration (#81), opt-in local MCP server (`POST /mcp`, JSON-RPC 2.0, `404`/`403`/`413`, privacy redaction) & Control Deck `Focusable="False"` contracts (#82), pure `net10.0` decoupling, Linux `AES-256-GCM`/`/dev/uinput`/`ydotool`/`xdotool`/Proton `359320` discovery, Windows DPAPI, `HeadlessOptions` CLI & release/packaging/build-hardening contracts (#83), Linux PulseAudio/PipeWire backend, `PulseSimpleWavePlayer` & SSRF-proof `ffmpeg` radio pipe (#84), Velopack delta updater, ephemeral `current\` data protection & release contracts (#85), Prometheus `/metrics`, SCO/SRV Copilot, Silent Running, Controls Trainer, SAR, Radio Auto-DJ, Soundboard & Universal CSV (#86), and OpenDeck / Stream Deck SVG Renderer, Hardware API security, plugin packager & NativeAOT bridge (#87).
- **Compile-time gates & coverage:** `Directory.Build.props` enables `TreatWarningsAsErrors` for every project (NuGet advisories `NU1901`–`NU1904` stay warnings) and wires **`Microsoft.CodeAnalysis.BannedApiAnalyzers`** (`RS0030`, build-time only) with `BannedSymbols.txt` (parameterless `HttpClient`, `HttpClientHandler`, `Process.Start(string)`, `Path.GetTempFileName`, static string `Regex` helpers, WinForms) and `BannedSymbols.NoUi.txt` (`System.Drawing` in `HUDnopy.Core`, `Platform.Windows`, `Platform.Linux`, `Headless`, and `OpenDeckBridge`). The Windows CI job runs the 87-suite runner under **`dotnet-coverage`** (`coverage.settings.xml`, shipping assemblies only), writes a per-assembly line-rate table to the job summary, and uploads the `hudnopy-coverage-report` Cobertura artifact.

---

[← Diagnostics & Troubleshooting](Diagnostics-and-Troubleshooting.md) | [🏠 Wiki Home](Home.md)
