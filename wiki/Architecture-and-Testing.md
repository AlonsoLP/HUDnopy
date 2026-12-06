# Architecture, Security Model & Testing

---

## High-Level Data Flow

```text
  Elite Dangerous (Status.json, Journal.*.01/02.log, Cargo/Market/Outfitting/Shipyard/Backpack/ModulesInfo/FCMaterials)
         │
         ▼
  EliteFileWatcherService  ──► Publishes immutable Volatile ShipState snapshots + live GameEventHub
         │
         ├──► Desktop WPF UI (MainWindow + 11 UI partials, 10 UI/Controls, HudOverlayWindow)
         │         └─ BeginUiDispatch + _windowLifetimeCts + CleanupUiResourcesOnShutdown()
         │
         ├──► AlertService (69 native rules, 7 categories) ─► AlertSpeechService (Piper TTS / SAPI) + AlertSoundService (NAudio 3.3)
         │
         ├──► AiCopilotService (11 instant 0 ms queries, 47 [[QUERY]], 45 [[ACTION]], Level 3 Proposals, Vision, VAD/PTT)
         │
         ├──► 10 Opt-In Integrations (cAPI, EDDN, EDSM, Inara, Spansh, EDCD Tick/EliteBGS, Ardent, EDAstro/Canonn, Galpedia, Discord)
         │
         └──► WebServerService (Kestrel HTTPS + WebSocket + Brotli/GZip) ─► Responsive Web MFD & PWA (Web/)
```

---

## Complete Modular Repository Layout (`HUDnopy.Core` + Desktop)

HUDnopy enforces a strict **two-project architecture** verified by CI Suite #47: **`HUDnopy.Core`** holds all headless domain models, localization, telemetry, alerts, audio/radio, integrations, AI copilot, and Kestrel Web Server with **zero WPF, WinForms, or `System.Drawing` references**, while **`HUDnopy`** (`HUDnopy.csproj`) hosts only the WPF shell and desktop OS adapters (`WpfThemeApplier`, `WpfQrCodeRenderer`, `WindowsScreenCaptureProvider`). Shared version and assembly metadata live in `Directory.Build.props`.

```text
HUDnopy/
├── Directory.Build.props                # Single source of truth for Version, Authors, Copyright, License & AssemblyMetadata
├── HUDnopy.slnx                         # Solution linking HUDnopy.Core, HUDnopy (Desktop) & HUDnopy.Tests
├── HUDnopy.csproj                       # Desktop WPF executable shell (UseWPF, PublishReadyToRun, strict DefaultItemExcludes)
├── App.xaml / App.xaml.cs               # Single-instance Mutex, global exception circuit breaker, OnSessionEnding, Freezable trace filter & Core port injection
├── MainWindow.xaml / .xaml.cs           # Main WPF cockpit shell, BeginUiDispatch, tray lifecycle & safe shutdown
├── UI/
│   ├── FirstRunWizardWindow.cs          # 4-step touch onboarding & theme/TLS setup wizard
│   ├── HudOverlayWindow.cs              # WS_EX_TRANSPARENT + WS_EX_NOACTIVATE multi-monitor Click-Through overlay
│   ├── WpfThemeApplier.cs               # IHudThemeApplier implementation updating WPF dynamic theme brushes
│   ├── WpfQrCodeRenderer.cs             # WPF vector DrawingImage renderer for Core QrCodeGenerator.BuildMatrix
│   ├── WindowsScreenCaptureProvider.cs  # IScreenCaptureProvider implementation (Win32 EnumDisplaySettingsW/GetSystemMetrics + GDI+ JPEG resize)
│   ├── Converters/LocalizationConverters.cs # WPF IValueConverters backed by Core localization catalogs
│   ├── MainWindow.AiCopilot.cs          # WhatsApp chat bubbles, Level 3 popup, Whisper STT, PTT/VAD recorder & hotkeys
│   ├── MainWindow.AudioAndRadio.cs      # Audio mixer sliders/DSP, Cockpit Radio controls, sleep timer & avionics gauges
│   ├── MainWindow.DeckEditor.cs         # 4-accordion Deck Editor, macros & atomic 2 MB JSON export/import
│   ├── MainWindow.DetailInspector.cs    # Universal Touch Detail Inspector (GetParentSafe + DetailGrid.Kind), Ask COVAS inline, swipe/Ardent
│   ├── MainWindow.Integrations.cs       # Community APIs, TLS cert trust UI, Connected Devices/IP Blocklist & startup sync
│   ├── MainWindow.Localization.cs       # Recursive LogicalTree UI & DataGrid header/formatter translation binder
│   ├── MainWindow.Operations.cs         # Surface compass, theme pickers, diagnostics & Support ZIP
│   ├── MainWindow.Overlay.cs            # Click-through multi-monitor overlay toggle, window lifecycle & global hotkey
│   ├── MainWindow.SettingsAndAlerts.cs  # Alert accordions/thresholds (400 ms debounce), Piper controls, header modules & zoom
│   ├── MainWindow.Spansh.cs             # Spansh plotters, CSV import (10 MB / 10k rows), trade, mining, GalNet & Galpedia
│   ├── MainWindow.Telemetry.cs          # Telemetry tables, Tritium calc, safe CSV export (CWE-1236) & EDSY/Coriolis
│   ├── Controls/                        # SystemMap2DControl, ExobiologyRadarControl, AvionicsVisualControls, DetailGrid, InputConstraint, NativeColorDialog, SecretInputBox, TableHeader, UiText, WpfTrayIcon
│   ├── Themes/                          # Shared WPF styles (SettingsStyles.xaml)
│   └── Views/                           # IHudView modular views: lazy-loaded SettingsView (ViewConfigHost) + eager NavigationView, InventoryView, ActivityView
├── HUDnopy.Core/                        # Headless .NET 10 class library (0 WPF/WinForms/System.Drawing dependencies)
│   ├── HUDnopy.Core.csproj              # AspNetCore.App, NAudio 3.3, System.Speech, ProtectedData + embedded resources
│   ├── Audio/                           # Default alert sound library metadata (alert-sound-library.json)
│   ├── Models/                          # ShipState (Volatile snapshots), ExplorationModels, OperationsModels, HeaderTelemetry, AlertModels, CarrierState, AppConfig, ExternalServiceHealthItem, MaterialMetadataCatalog, ModuleDisplayCatalog, UnifiedViewModels
│   ├── Localization/                    # LanguageCatalog (cached Cultures + TryNormalize + ResolveOrDefault), DictionaryTranslationCatalog & 22 typed *Translations catalogs
│   ├── Resources/Languages/             # 6 JSON packs (en-GB, es-ES, fr-FR, de-DE, ru-RU, pt-BR) — 100% key & placeholder parity
│   └── Services/
│       ├── ApplicationServices.cs       # Core composition root managing service startup & deterministic reverse-dependency shutdown
│       ├── IHudThemeApplier.cs / IScreenCaptureProvider.cs # Platform boundary ports injected from Desktop
│       ├── AiCopilot/                   # Collaborators (IAiProviderClient, HttpAiProviderClient with SseParser, SentenceStreamSpeaker, AiTextUtilities, AiPromptBuilder, AiQueryExecutor, AiConfigProposalManager) & Actions partial
│       ├── Alerts/                      # AlertService partials (TelemetryRules, JournalRules, JournalFactories)
│       ├── CommunitySync/               # EddnSyncClient, EdsmSyncClient, InaraSyncClient & CommunitySyncHelpers
│       ├── Integrations/                # DiscordIntegrationService, EliteBgsWatchlistService, ArdentMarketService, EdastroCanonnService
│       ├── Telemetry/                   # Pure I/O-free TelemetryStateEngine (with TimeProvider) & EliteFileWatcherService I/O shell partials (JournalEventHelpers)
│       ├── WebServer/                   # Partials: Security, Endpoints, Snapshot + WebUiDocument
│       ├── WebServerService.cs          # Kestrel _lifecycleLock, immutable record caches & /ws slot management
│       ├── WebHttpsCertificate.cs       # Atomic RSA-2048 cert persistence, KeyEncipherment & TryLoadExistingWithoutRegenerating()
│       ├── WebAccessControl.cs          # CSPRNG PIN, per-IP/IPv6-/64 256-entry lockout, IP-normalized token tracking & RevokeTokensForIp
│       ├── ConfigService.cs             # Atomic writes, Windows DPAPI secret encryption, %LocalAppData% fallback & StateSyncRoot
│       ├── AlertService.cs              # Tactical alert coordinator & cooldown/suppression orchestrator (with Alerts/* partials)
│       ├── AlertSpeechService.cs / AlertSoundService.cs / AudioPlaybackHelper.cs / CockpitRadioService.cs
│       ├── PiperTtsService.cs / WhisperSttService.cs
│       ├── BindingsService.cs / InputSimulatorService.cs / DeckLayoutService.cs
│       ├── CommunitySyncService.cs / FrontierCapiService.cs / SpanshSystemDataService.cs / GalaxyStatusService.cs / GalnetService.cs / GalpediaService.cs / UpdateCheckService.cs
│       ├── AppDiagnosticsLogger.cs / CoreJsonContext.cs / GameEventHub.cs / IGameEventSource.cs / JsonElementExtensions.cs / QrCodeGenerator.cs / GameHudThemeImportService.cs
│       └── LandingPadLocatorService.cs / SurfaceNavigationService.cs / ExpeditionAnalyticsService.cs / EngineeringWishlistService.cs / ExobiologyPredictor.cs / ExplorationValueEstimator.cs / ShipLoadoutExportService.cs / SystemMapLayoutBuilder.cs / UnifiedDataMerger.cs
├── Web/                                 # index.html (modulepreload + data-action), styles.css, app.js, js/*.js (9 ES modules), manifest.json, sw.js, icon.svg
├── installer/                           # HUDnopy.iss (Inno Setup 6 per-user installer: AppMutex, MinVersion, [InstallDelete], [UninstallDelete])
├── docs/                                # 6-language GitHub Pages site + hardened OAuth callback.html + callback.js
├── wiki/                                # 15 domain-structured Markdown docs + _Sidebar.md (synced by wiki-sync.yml)
└── HUDnopy.Tests/                       # Slim zero-dependency CI runner (Program.cs) + 8 domain/helper Suites/*.cs files (50 suites, --filter, JUnit XML)
```

---

## Concurrency, Snapshot Safety & Deterministic Shutdown

- **Immutable Snapshot Swaps:** `EliteFileWatcherService` updates internal collections cleanly (copy-on-write lists, locked `SystemNotes`) and swaps `Volatile.Write(ref _publishedState, _state.Snapshot())` *prior* to invoking `GameEventHub.Publish` or `StateUpdated`.
- **UI & Background Coordination:** Background notifications marshal through `BeginUiDispatch` checking `_isExplicitExit || Dispatcher.HasShutdownStarted`; async UI searches discard stale replies using monotonic `Interlocked` sequence counters.
- **Lock-Free Native Audio Teardown:** `CockpitRadioService`, `AlertSpeechService`, `PiperTtsService`, and `WhisperSttService` detach handles under short locks and dispose unmanaged `WaveOut`, `WaveIn`, or child processes outside locks to prevent AB-BA deadlocks and orphan processes.
- **Clean Shutdown Sequence:** `ExitApplicationDefinitively()` (and `App.OnSessionEnding` via `CleanupUiResourcesOnShutdown()`) flushes pending debounced timers, cancels `_windowLifetimeCts` / `_routeDetailEnrichCts` / Spansh & AI turn CTS tokens, tears down hotkeys, overlay, and Win32 tray icon (`WpfTrayIcon`), awaits **Kestrel `StopAsync()` + `Dispose()` first** so no live Web request hits disposed services, and then disposes `AiCopilot`, integrations, `_fileWatcher` (`ShipState`), and audio/speech/radio/Whisper/Piper sequentially in reverse dependency order (`ApplicationServices.Dispose()`). Uses .NET 10 `[LibraryImport]` P/Invoke, `System.Net.ServerSentEvents.SseParser`, and `CoreJsonContext` source generation across the headless core.

---

## Security Architecture Summary

- **DPAPI Fail-Closed Secrets:** API keys, Discord webhook URLs, and Frontier cAPI tokens encrypt via Windows `ProtectedData` (`CurrentUser`); failures fail closed instead of persisting plaintext.
- **Strict Network & Browser Hardening:** RSA-2048 HTTPS, `HttpOnly; Secure; SameSite=Strict` cookies, per-IP brute-force lockouts & session revocation, `Origin` + `Sec-Fetch-Site` enforcement, `Referrer-Policy: no-referrer`, `X-Frame-Options: DENY`, strict CSP (`script-src 'self'` without `'unsafe-inline'`, zero inline HTML event handlers, ES module allowlist under `/js/{file}`), RFC `q=0` compression compliance, `hudnopy-shell-v1` SW rules (caching static public `/icon.svg` only), HTTPS domain/scheme allowlists with redirect disabling on webhooks, and `CWE-1236` CSV formula neutralization.
- **Input & Execution Containment:** Multi-preset `.binds` scope isolation, DTD-prohibited XML readers, validated `Process.Start` HTTPS launches, Set-1 scan code simulation scoped to *Elite Dangerous* windows, and recursive dangerous hands-free macro gating (`DangerousHandsFreeBindings`).

---

## Automated Verification (**50 CI Test Suites**)

`HUDnopy.Tests` runs natively in CI (`.github/workflows/ci.yml` & `release.yml` alongside ESM `--input-type=module --check` on `Web/app.js` + `Web/js/*.js` and `node --check` on `Web/sw.js`, `docs/i18n.js`, `docs/app.js`, `docs/callback.js`) with zero external NuGet test packages:
- **Suites #1–#10:** Nested 6-language JSON parity & `string.Format` placeholders (including `alerts` and `navigation`), `ModuleDisplayCatalog`, all 45 Landing Pads, Spherical Surface Math, 11 Engineering Wishlist blueprints, COVAS helpers, EDSY/Coriolis export, Expedition Analytics.
- **Suites #11–#20:** Web HUD & WPF XAML contracts, synthetic Journal/Status/Cargo lifecycle, COVAS tags, `.binds` & `LanguageCatalog` boundary normalization, Desktop ↔ Web parity, v0.3.0 integrations, zero-network opt-in isolation & double-`Dispose`, Alerts & Exobiology math.
- **Suites #21–#32:** Live Kestrel loopback HTTP/WebSocket concurrency stress, 12-event full session replay, mocked Spansh/EDSM/Ardent HTTP, DPAPI config round-trip, deterministic fuzzing, property-based invariants, 8-thread `EventHub` stress, EDDN privacy/dedup, LAN auth/CSP/429 security, External Data Unification, sanitized Support ZIP & WPF `MainWindow` STA layout smoke-test.
- **Suites #33–#38:** v0.5.0 EDHM/Exo Radar/2D System Map/SemVer, Overlay/PWA/Deck/Whisper/Cockpit Radio, Galpedia, v0.6.0 COVAS Level 3 proposals/Voice Confirmation/BGS Tick, Touch Detail Inspector/Popup vs Banner routing/Web actions, DPAPI & macro cycle security.
- **Suites #39–#46 *(Second-Round Deep Hardening, Blocks A–H)*:** Snapshot ordering, Odyssey `Backpack.json`, `±180°` antimeridian wrap, ICY regex & DSP `NaN` guards, COVAS hands-free & URI checks, Spansh/cAPI/Discord/UpdateCheck edge cases, ISO QR matrix & `InputConstraint` drop/paste, WebServer `q=0`/object-JSON/413/IP revocation, and Block H localization, `ParseGlobalHotkey`, `docs/callback.html`, CI & installer contracts.
- **Suite #47 *(Core Architecture Isolation)*:** Verifies by reflection that `HUDnopy.Core` has **zero** WPF, WinForms, or `System.Drawing` assembly references, shares `Directory.Build.props` version metadata with Desktop `HUDnopy`, embeds `HUDnopy.HUDnopy.ico` for headless `/favicon.ico`, and delegates theme application (`IHudThemeApplier`) and screen capture (`IScreenCaptureProvider`) cleanly through core boundary ports.
- **Suite #48 *(COVAS Orchestration with Stub Provider)*:** Verifies `AiCopilotService` orchestration offline against a stubbed `IAiProviderClient` (`AskAsync` history & streaming chunks, 2-step ReAct `[[QUERY]]` loop, `AskWithAudioWavAsync` `[[IGNORE]]`/`[[SILENCE]]`/`[[WAKE]]`/`[[PROPOSAL_CONFIRM]]` & follow-up window, `AskWithScreenVisionAsync` capture forwarding, `SentenceStreamSpeaker` decimal/tag handling, injected provider disposal ownership, and `HttpAiProviderClient` SSE + HTTP 400 thinking-fallback via `FakeHttpMessageHandler`).
- **Suite #49 *(Block 8 MainWindow & Partials Hardening)*:** Verifies `CockpitRadioService.SelectStation` (updates active station cleanly without starting playback while stopped), `MainWindow.ResolveNextNavWaypoint` (returns `null` at final waypoint without wrapping), `UnwrapExplorationBody` / `UnwrapStationName` inspector helpers, `ParseGlobalHotkey` `"Ctrl+Alt+O"` fallback behavior, `IsValidMacroSequence` bounds/validation, and `SettingsView.xaml` zoom tick (`5`) & Deck preview width (`72`) contracts.
- **Suite #50 *(Block 9 Localization, Contracts, Installer & Docs Hardening)*:** Verifies cached `LanguageCatalog.GetCulture`, `DictionaryTranslationCatalog.StripEscapedBraces`, bounded `JournalTranslations.Summary` fallbacks, `App.SingleInstanceMutexName` ↔ `HUDnopy.iss` parity (`AppMutex`, `MinVersion`, `VersionInfoVersion`, `[InstallDelete]`, `WorkingDir`, post-uninstall prompt), `docs/` CSP/anti-framing/reduced-motion/query scrubbing, and `README.md` / `wiki/` factual parity.
