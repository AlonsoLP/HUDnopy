# Architecture, Security Model & Testing

---

## High-Level Data Flow

```text
  Elite Dangerous (Status.json, Journal.*.01/02.log, Cargo/Market/Outfitting/Shipyard/Backpack/ModulesInfo/FCMaterials)
         │                                     (or FlightRecorderService IsReplay offline playback @ 1x/2x/5x)
         ▼
  EliteFileWatcherService  ──► Publishes immutable Volatile ShipState snapshots + live GameEventHub
         │
         ├──► Desktop WPF UI (HUDnopy.Desktop: MainWindow + 14 UI/MainWindow partials, 13 Controls, HudOverlayWindow VR QoL)
         │         └─ BeginUiDispatch + _windowLifetimeCts + CleanupUiResourcesOnShutdown()
         │
         ├──► AlertService (79 native rules, 7 categories) ─► AlertSpeechService (Piper TTS / SAPI) + AlertSoundService / Soundboard / Haptics (NAudio 3.3)
         │
         ├──► AiCopilotService (>20 zero-LLM categories, 48 [[QUERY]], 46 [[ACTION]], Level 3 Proposals, Specialized Vision, Ship Profiles, VAD/PTT)
         │
         ├──► Opt-In Integrations (cAPI, EDDN, EDSM, Inara, Spansh + Factions Dump, EDCD/EliteBGS, Ardent, EDAstro/Canonn, Raven Colonial, Mobile Push, Galpedia, Discord)
         │         └─ Completely bypassed (zero egress) whenever GameJournalEvent.IsReplay == true
         │
         └──► WebServerService (Kestrel HTTPS + Brotli/GZip) ─┬─► Responsive Web MFD & PWA (/ws, 13 ES modules)
                                                              ├─► Hardware API (/api/hardware/*, /ws/hardware) & OBS Overlay (/obs-overlay)
                                                              └─► E2EE Wingman Sync (/ws/wing, HKDF-SHA256 + AES-256-GCM)
```

---

## Complete Modular Repository Layout (`HUDnopy.Core` + `HUDnopy.Desktop`)

HUDnopy enforces a strict **two-project architecture** verified by CI Suite #47: **`HUDnopy.Core`** holds all headless domain models, localization, telemetry, alerts, audio/radio, exploration/operations/tactical/hardware services, integrations, AI copilot, and Kestrel Web Server with **zero WPF, WinForms, or `System.Drawing` references**, while **`HUDnopy.Desktop`** (`HUDnopy.Desktop/HUDnopy.Desktop.csproj`) hosts only the WPF shell and desktop OS adapters (`WpfThemeApplier`, `WpfQrCodeRenderer`, `WindowsScreenCaptureProvider`, `WpfScreenshotImageConverter`). Shared version and assembly metadata live in `Directory.Build.props`.

```text
HUDnopy/
├── Directory.Build.props                # Single source of truth for Version, Authors, Copyright, License & AssemblyMetadata
├── HUDnopy.slnx                         # Solution linking HUDnopy.Core, HUDnopy.Desktop & HUDnopy.Tests
├── HUDnopy.Desktop/
│   ├── HUDnopy.Desktop.csproj           # Desktop WPF executable shell (UseWPF, PublishReadyToRun)
│   ├── App.xaml / App.xaml.cs           # Single-instance Mutex, global exception circuit breaker, OnSessionEnding & Core port injection
│   ├── MainWindow.xaml / .xaml.cs       # Main WPF cockpit shell, BeginUiDispatch, tray lifecycle & safe shutdown
│   └── UI/
│       ├── Windows/                     # HudOverlayWindow (WS_EX_TRANSPARENT + VR QoL), FirstRunWizardWindow
│       ├── Platform/                    # WpfThemeApplier, WpfQrCodeRenderer, WindowsScreenCaptureProvider, WpfScreenshotImageConverter
│       ├── Converters/                  # LocalizationConverters.cs (WPF IValueConverters backed by Core localization catalogs)
│       ├── MainWindow/                  # 14 modular partials (AiCopilot, AudioAndRadio, DeckEditor, DetailInspector, DiagnosticsAndAbout, Integrations, Localization, Operations, Overlay, SettingsAndAlerts, Spansh, TacticalAndUtilities, Telemetry, WebAndFilters)
│       ├── Controls/                    # 13 custom controls (SystemMap2D, ExobiologyRadar, RouteStarMap, GalaxyHeatmap, SurfaceSiteSchematic, AvionicsVisualControls, DetailGrid, InputConstraint, NativeColorDialog, SecretInputBox, TableHeader, UiText, WpfTrayIcon)
│       ├── Themes/                      # Shared WPF styles (SettingsStyles.xaml + DynamicResource accessibility palettes)
│       └── Views/                       # IHudView modular views: lazy-loaded SettingsView (ViewConfigHost) + NavigationView, InventoryView, ActivityView
├── HUDnopy.Core/                        # Headless .NET 10 class library (0 WPF/WinForms/System.Drawing dependencies)
│   ├── HUDnopy.Core.csproj              # AspNetCore.App, NAudio 3.3, System.Speech, ProtectedData + embedded resources
│   ├── Abstractions/                    # Core boundary ports (IHudThemeApplier, IScreenCaptureProvider, IScreenshotImageConverter, etc.)
│   ├── Audio/                           # AlertSoundService, AlertSpeechService, AudioPlaybackHelper, CockpitRadioService, Piper/Whisper, Soundboard, GalNet Voice & alert-sound-library.json
│   ├── Catalogs/                        # Static catalogs (ExobiologyVisualGuideCatalog, MaterialMetadataCatalog, ModuleDisplayCatalog, OdysseyMaterialCatalog, SurfaceSiteTacticalCatalog)
│   ├── Infrastructure/                  # ConfigService (DPAPI), AppDiagnosticsLogger, CoreJsonContext, Auto-Updater, DeclarativePluginService, ProfileBundleService, SystemHealthMonitorService, QrCodeGenerator, GameHudThemeImportService
│   ├── Localization/                    # LanguageCatalog (FrozenDictionary + cultures), DictionaryTranslationCatalog & 22 typed *Translations catalogs (`118` detailPopup keys)
│   ├── Models/                          # Domain models split into Config/, Exploration/, Operations/, Platform/, Tactical/, Telemetry/
│   ├── Resources/Languages/             # 6 JSON packs (en-GB, es-ES, fr-FR, de-DE, ru-RU, pt-BR) — 100% key & placeholder parity
│   └── Services/
│       ├── ApplicationServices.cs       # Core composition root managing service startup & deterministic reverse-dependency shutdown
│       ├── AiCopilot/                   # Collaborators (HttpAiProviderClient with SseParser, SentenceStreamSpeaker, AiPromptBuilder, AiQueryExecutor, AiConfigProposalManager, SpecializedVisionService, ShipCovasProfileResolver) & Actions partial
│       ├── Alerts/                      # AlertService coordinator + TelemetryRules, JournalRules, JournalFactories partials
│       ├── CommunitySync/               # EddnSyncClient, EdsmSyncClient, InaraSyncClient, CommunitySyncService & helpers
│       ├── Exploration/                 # SystemMapLayoutBuilder, ExobiologyPredictor, ExplorationAnomalyEngine, BoxelSurveyService, RouteFeederService, PlanetaryNavigationAssistService, ExpeditionAnalyticsService, CommanderLogbookService, FieldNotesService, ScreenshotManagerService, SurfaceNavigationService
│       ├── HardwareAndInput/            # BindingsService, BindsProfileLauncherService, DeckLayoutService (512 KB JSON import cap), InputSimulatorService, HeadTrackingService, HapticTelemetryService, HardwareTelemetryBridgeService
│       ├── Integrations/                # FrontierCapiService, SpanshSystemDataService (4 partials), SpanshFactionsDumpService, DiscordIntegrationService, EliteBgsWatchlistService, ArdentMarketService, EdastroCanonnService, GalpediaService, GalnetService, GalaxyStatusService, MobilePushNotificationService, RavenColonialService
│       ├── Operations/                  # CarrierAnalytics, OutfittingComparator, ShipAutonomy, RebuyAudit, ShoppingPlanner, Wishlist, Checklists, SessionLedger, MiningProspector, SmugglingAndRareGoods, LoadoutExport, LandingPadLocator
│       ├── TacticalAndSurvival/         # WingSyncService (E2EE), PowerplayTacticalService, TacticalEncounterService, AntiXenoTacticalService, CanopyBreachProtocolService, GroundConflictZoneService, EmergencyRescueService, PipAdvisorEngine
│       ├── Telemetry/                   # TelemetryStateEngine partials, EliteFileWatcherService partials, UnifiedDataMerger & FlightRecorderService
│       └── WebServer/                   # WebServerService + Security, Endpoints (×5), Snapshot, WebHttpsCertificate, WebAccessControl, WebUiDocument
├── Web/                                 # index.html (modulepreload + data-action), styles.css, app.js, js/*.js (13 ES modules), obs-overlay.{html,js}, manifest.json, sw.js, icon.svg
├── installer/                           # HUDnopy.iss (Inno Setup 6 per-user installer: AppMutex, MinVersion, [InstallDelete], [UninstallDelete])
├── docs/                                # 6-language GitHub Pages site + hardened OAuth callback.html + callback.js
├── wiki/                                # 15 domain-structured Markdown docs + _Sidebar.md (synced by wiki-sync.yml)
└── HUDnopy.Tests/                       # Zero-dependency CI runner (Program.cs) + 10 domain Suites/*.cs files + TestDoubles.cs (68 suites, --filter, JUnit XML)
```

---

## Concurrency, Snapshot Safety & Deterministic Shutdown

- **Immutable Snapshot Swaps:** `EliteFileWatcherService` updates internal collections cleanly (copy-on-write lists, locked `SystemNotes`) and swaps `Volatile.Write(ref _publishedState, _state.Snapshot())` *prior* to invoking `GameEventHub.Publish` or `StateUpdated`.
- **UI & Background Coordination:** Background notifications marshal through `BeginUiDispatch` checking `_isExplicitExit || Dispatcher.HasShutdownStarted`; async UI searches discard stale replies using monotonic `Interlocked` sequence counters.
- **Lock-Free Native Audio Teardown:** `CockpitRadioService`, `AlertSpeechService`, `PiperTtsService`, and `WhisperSttService` detach handles under short locks and dispose unmanaged `WaveOut`, `WaveIn`, or child processes outside locks to prevent AB-BA deadlocks and orphan processes.
- **Clean Shutdown Sequence:** `ExitApplicationDefinitively()` (and `App.OnSessionEnding` via `CleanupUiResourcesOnShutdown()`) flushes pending debounced timers, cancels `_windowLifetimeCts` / `_routeDetailEnrichCts` / Spansh & AI turn CTS tokens, tears down hotkeys, overlay, and Win32 tray icon (`WpfTrayIcon`), awaits **Kestrel `StopAsync()` + `Dispose()` first** so no live Web request hits disposed services, and then disposes `AiCopilot`, integrations, `_fileWatcher` (`ShipState`), and audio/speech/radio/Whisper/Piper sequentially in reverse dependency order (`ApplicationServices.Dispose()`). Uses .NET 10 `[LibraryImport]` P/Invoke, `System.Net.ServerSentEvents.SseParser`, and `CoreJsonContext` source generation across the headless core.

---

## Security Architecture Summary & Storage Isolation

- **Storage Isolation (`%AppData%\HUDnopy` vs `%LocalAppData%\HUDnopy`):** Roaming data holds portable user settings (`config.json`, `deck_layout.json`, `BindsVault/`, `Commanders/<FID>/`, `Replays/`, `Plugins/`, `Logbook/`, `FieldNotes/`), while Local data holds machine-bound telemetry caches (`Spansh/systems/`, `factions-index.json.gz`, `galpedia_cache.json`, `whisper/`, `piper/`, `logs/`, `web-certificate.dat`, `frontier_capi.dat`).
- **DPAPI Fail-Closed Secrets:** API keys, Discord webhook URLs, Push tokens (`PushNtfyToken`, `PushTelegramBotToken`), Raven Colonial (`rcc-key`), Wing Sync keys (`WingSyncSecretKey`), and Frontier cAPI tokens encrypt via Windows `ProtectedData` (`CurrentUser`); failures fail closed instead of persisting plaintext. Portable `.zip` Profile Bundles strip all secrets cleanly on export (`CWE-1236`-safe CSVs & Zip-Slip-verified imports).
- **Strict Network, E2EE & SSRF Hardening:** RSA-2048 HTTPS (`EphemeralKeySet` public-cert cache), `HttpOnly; Secure; SameSite=Strict` cookies, per-IP brute-force lockouts & session revocation, `Origin` + `Sec-Fetch-Site` enforcement, `Referrer-Policy: no-referrer`, `X-Frame-Options: DENY`, strict CSP (`script-src 'self'` without `'unsafe-inline'`, zero inline HTML event handlers, ES module allowlist under `/js/{file}`), RFC `q=0` compression compliance, `hudnopy-shell-v1` SW rules (caching static public `/icon.svg` only), `HKDF-SHA256` + `AES-256-GCM` Wingman E2EE (`±90 s` timestamp window + AAD binding + 256-nonce replay filter), live public-routable DNS IP validation (`IsPublicRoutableIp`) on plugin webhooks/streams, loopback/RFC1918 containment on UDP hardware bridges, and PE `MZ` + SHA-256 self-updater verification.
- **Input, Replay & Execution Containment:** Multi-preset `.binds` scope isolation, DTD-prohibited XML readers, validated `Process.Start` HTTPS launches, Set-1 scan code simulation scoped to *Elite Dangerous* windows, zero-egress `IsReplay` firewall across all integrations, and recursive dangerous hands-free macro gating (`DangerousHandsFreeBindings`).

---

## Automated Verification (**68 CI Test Suites**, `--filter` & `--junit`)

`HUDnopy.Tests` runs natively in CI (`.github/workflows/ci.yml` & `release.yml` alongside ESM `--input-type=module --check` on `Web/app.js`, `Web/js/*.js`, and `Web/obs-overlay.js`, `node --check` on `Web/sw.js` and `docs/*.js`, plus `Web/manifest.json` JSON validation) with zero external NuGet test packages, `--filter` / `--junit` XML reporting, `30 s` per-suite `WaitAsync` timeouts, RAII temp/mock-HTTP isolation (`LocalDataDirectoryOverride`, `RoamingDataDirectoryOverride`), and warm `SharedRestWebHost` reuse:
- **Suites #1–#10:** Nested 6-language JSON parity & `string.Format` placeholders (including `alerts` and `navigation`), `ModuleDisplayCatalog`, all 45 Landing Pads, Spherical Surface Math, 11 Engineering Wishlist blueprints, COVAS helpers, EDSY/Coriolis export, Expedition Analytics.
- **Suites #11–#20:** Web HUD & WPF XAML contracts, synthetic Journal/Status/Cargo lifecycle, COVAS tags, `.binds` & `LanguageCatalog` boundary normalization, Desktop ↔ Web parity, v0.3.0 integrations, zero-network opt-in isolation & double-`Dispose`, Alerts & Exobiology math.
- **Suites #21–#32:** Live Kestrel loopback HTTP/WebSocket concurrency stress, 12-event full session replay, mocked Spansh/EDSM/Ardent HTTP, DPAPI config round-trip, deterministic fuzzing, property-based invariants, 8-thread `EventHub` stress, EDDN privacy/dedup, LAN auth/CSP/429 security, External Data Unification, sanitized Support ZIP & WPF `MainWindow` STA layout smoke-test.
- **Suites #33–#38:** v0.5.0 EDHM/Exo Radar/2D System Map/SemVer, Overlay/PWA/Deck/Whisper/Cockpit Radio, Galpedia, v0.6.0 COVAS Level 3 proposals/Voice Confirmation/BGS Tick, Touch Detail Inspector/Popup vs Banner routing/Web actions, DPAPI & macro cycle security.
- **Suites #39–#46 *(Second-Round Deep Hardening, Blocks A–H)*:** Snapshot ordering, Odyssey `Backpack.json`, `±180°` antimeridian wrap, ICY regex & DSP `NaN` guards, COVAS hands-free & URI checks, Spansh/cAPI/Discord/UpdateCheck edge cases, ISO QR matrix & `InputConstraint` drop/paste, WebServer `q=0`/object-JSON/413/IP revocation, and Block H localization, `ParseGlobalHotkey`, `docs/callback.html`, CI & installer contracts.
- **Suite #47 *(Core Architecture Isolation)*:** Verifies by reflection that `HUDnopy.Core` has **zero** WPF, WinForms, or `System.Drawing` assembly references, shares `Directory.Build.props` version metadata with Desktop `HUDnopy`, embeds `HUDnopy.HUDnopy.ico` for headless `/favicon.ico`, and delegates theme application (`IHudThemeApplier`) and screen capture (`IScreenCaptureProvider`) cleanly through core boundary ports.
- **Suite #48 *(COVAS Orchestration with Stub Provider)*:** Verifies `AiCopilotService` orchestration offline against a stubbed `IAiProviderClient` (`AskAsync` history & streaming chunks, 2-step ReAct `[[QUERY]]` loop, `AskWithAudioWavAsync` `[[IGNORE]]`/`[[SILENCE]]`/`[[WAKE]]`/`[[PROPOSAL_CONFIRM]]` & follow-up window, `AskWithScreenVisionAsync` capture forwarding, `SentenceStreamSpeaker` decimal/tag handling, injected provider disposal ownership, and `HttpAiProviderClient` SSE + HTTP 400 thinking-fallback via `FakeHttpMessageHandler`).
- **Suite #49 *(Block 8 MainWindow & Partials Hardening)*:** Verifies `CockpitRadioService.SelectStation` (updates active station cleanly without starting playback while stopped), `MainWindow.ResolveNextNavWaypoint` (returns `null` at final waypoint without wrapping), `UnwrapExplorationBody` / `UnwrapStationName` inspector helpers, `ParseGlobalHotkey` `"Ctrl+Alt+O"` fallback behavior, `IsValidMacroSequence` bounds/validation, and `SettingsView.xaml` zoom tick (`5`) & Deck preview width (`72`) contracts.
- **Suite #50 *(Localization, Contracts, Installer & Docs Hardening)*:** Verifies cached `LanguageCatalog.GetCulture`, `DictionaryTranslationCatalog.StripEscapedBraces`, bounded `JournalTranslations.Summary` fallbacks, `App.SingleInstanceMutexName` ↔ `HUDnopy.iss` parity, `SettingsView.xaml` version alignment, Web JS `state.*Translations` key parity, `es-ES` comma-decimal formatting resilience, and `docs/` / `README.md` / `wiki/` parity.
- **Suites #51–#68 *(v0.8.0 Domain Subsystems)*:** Covers Spansh LRU/search cache + `factions.json.gz` dump & COVAS token optimization (#51), Immersion/Logbook/Ship COVAS Profiles/Timed Macros/Screenshot Manager (#52), Mobile Push/Game HUD XML Sync/OBS Overlay/VR QoL (#53), Orrery/Anomaly+HGE Predictor/Shopping Trip/Boxel/3D Route Projector (#54), Exobiology Guide/Tactical Sites/Raven Colonial (#55), PIP Advisor/Mining Thresholds/Tactical Encounters/Session Ledger (#56), Portable Profile Bundle/Flight Recorder/Declarative Plugins (#57), Bass Shaker Haptics/Stream Deck Hardware API/LED UDP (#58), Powerplay 2.0/Wing Sync E2EE/BGS Post-Tick (#59), Outfitting Build Comparator/Autonomy/Rebuy Auditor (#60), Accessibility Palettes/OpenTrack/Specialized Vision (#61), Emergency Rescue/Canopy Breach/Bartender Safe-Sell/Ground CZ (#62), Aviation Checklists/CGs/Trophy Heatmap (#63), `.binds` Vault/Auto-Updater/Health Monitor (#64), Planetary Glide/Voice Bearing/Route Feeder (#65), Carrier Upkeep Forecaster/Market Arbitrage (#66), Anti-Xeno/Smuggling/Rare Goods (#67), and Multi-CMDR FID Isolation/Field Notes/GalNet Voice/Soundboard/Cheatsheet (#68).
