# Architecture

HUDnopy is structured as a modular **.NET 10 WPF** desktop application hosting an embedded **ASP.NET Core Kestrel** server. All background services are composed in `Services/ApplicationServices.cs` and communicate through an in-process event hub (`Services/GameEventHub.cs`).

## High-Level Data Flow

```text
Elite Dangerous Files (Status.json, Journal.*.log, Cargo/Market/NavRoute/...)
        │
        ▼
Services/Telemetry/EliteFileWatcherService (partial classes)
   ├── Core        : Directory watchers, process detection, state publication, cAPI merge
   ├── Snapshots   : Status.json, Cargo, Market, Outfitting, Shipyard, NavRoute, Modules, Locker
   ├── Journal     : Streaming Journal parser & gameplay event handlers
   └── Exploration : FSS/DSS body history, exobiology tracking, unsold credit accounting
        │
        ├──► GameEventHub (JournalEventReceived / SnapshotFileUpdated)
        │       ├──► AlertService ──► AlertSoundService / AlertSpeechService (Piper / SAPI)
        │       ├──► CommunitySyncService (EDDN / EDSM / Inara)
        │       ├──► FrontierCapiService (Auto-sync on LoadGame / Docked)
        │       ├──► SpanshSystemDataService (System intelligence enrichment)
        │       └──► AiCopilotService (Dynamic immersion commentary)
        │
        └──► StateUpdated(ShipState snapshot)
                ├──► MainWindow (WPF Desktop UI & Click-Through Tactical Overlay)
                └──► WebServerService (HTTPS + WebSocket broadcast to Web/index.html)
```

## Directory Layout

| Directory | Responsibility |
|---|---|
| `HUDnopy.Tests/` | Zero-dependency automated regression test suite (**38 suites**, including WebSocket, Journal replay, mocked HTTP, fuzzing, property-based invariants, concurrency, EDDN privacy, LAN security, DPAPI/macro recursion/per-IP lockout hardening, WPF STA layout smoke-test, 2D System Map, Exobiology Radar, Overlay/PWA/Deck/Whisper/Radio, Galpedia, and COVAS Level 3 proposals) with optional `--junit` XML output executed on every push/PR and release via GitHub Actions. |
| `Localization/` | Strongly-typed `FrozenDictionary` translation catalogs backed by embedded JSON resources (`en-GB` default) with startup parity and placeholder checks across all 69 alerts and UI sections. |
| `Models/` | Immutable-friendly state snapshots and domain models split by gameplay area (`ShipState`, `ExplorationModels`, `OperationsModels`, `CombatMiningModels`, `FleetAndGoalsModels`, `CarrierState`, `ExternalServiceHealthItem`, `ModuleDisplayCatalog`, `AppConfig` with `System.Text.Json` source generation). |
| `Resources/Languages/` | Complete JSON translation packs for `en-GB`, `es-ES`, `fr-FR`, `de-DE`, `ru-RU`, and `pt-BR`. |
| `Services/` | Independent domain services (`AlertService`, NAudio 3.3 `AudioPlaybackHelper`, `CockpitRadioService`, `PiperTtsService`, `WhisperSttService`, `DeckLayoutService`, `SystemMapLayoutBuilder`, `GalpediaService`, `GameHudThemeImportService`, `UpdateCheckService`, `AppDiagnosticsLogger`, Bindings, Input Simulation, Frontier cAPI, Community Sync, Spansh, Galaxy Status, GalNet). |
| `Services/WebServer/` | Modular `partial class WebServerService` split into Security, Endpoints, and Snapshot (paired with `Services/WebServerService.cs`; Brotli/GZip Kestrel HTTPS + WebSocket broadcasts). |
| `Services/Integrations/` | Strictly opt-in external integrations: `DiscordIntegrationService` (async Named Pipe IPC + Webhooks), `EliteBgsWatchlistService`, `ArdentMarketService`, and `EdastroCanonnService`. |
| `Services/AiCopilot/` | Modular `partial class AiCopilotService` split into Core, Prompt, Queries (ReAct), Actions, ConfigProposals (Level 3 confirmation queue), and Providers (SSE streaming & TTS normalization). |
| `Services/Telemetry/` | Modular `partial class EliteFileWatcherService` with dirty-checked publishing, unified Local + Spansh + EDSM exploration bodies, Fleet Carrier startup history restoration, and centralized toggle-off purge. |
| `UI/` | Modular `partial class MainWindow` files separated by feature area (`Telemetry`, `Operations`, `Spansh`, `AiCopilot`, `Integrations`, `Localization`, `SettingsAndAlerts`, `DeckEditor`, `V6Features`) plus `HudOverlayWindow` and `FirstRunWizardWindow`. |
| `UI/Controls/` | Reusable WPF controls and attached properties (`UiText`, `TableHeader`, `InputConstraint`, `SectionNavigationPanel`, `SystemMap2DControl`, `ExobiologyRadarControl`, and `AvionicsVisualControls.cs` containing `AudioSpectrumVisualizerControl` + 6 vector avionics gauges). |
| `Web/` | Modular responsive Web MFD & installable PWA (`index.html`, `styles.css`, `app.js`, `manifest.json`, `sw.js`, `icon.svg`) served over HTTPS. |
| `installer/` | Inno Setup 6 Windows x64 per-user installer script (`HUDnopy.iss`). |
| `docs/` | Project landing site (`index.html`, `styles.css`, `i18n.js`, `app.js`, `robots.txt`, `sitemap.xml`) and static GitHub Pages OAuth 2.0 callback relay (`callback.html`) for Frontier cAPI. |

## Concurrency & State Safety

- `EliteFileWatcherService` serializes state mutations behind an internal lock and publishes thread-safe snapshots (`ShipState.Snapshot()`) to subscribers so UI threads, WebSocket broadcasts, and AI prompt builders never race on mutable collections.
- `ConfigService` uses ordered locking (`_writeLock` → `StateSyncRoot` → `DeckLayoutService.DeckTabsSyncRoot`) and `DeckLayoutService.SnapshotDeckTabs` so UI Deck edits, Web HUD reads, and atomic disk writes never race.
- External enrichment (such as Frontier cAPI `/profile`, `/fleetcarrier`, `/communitygoals`, `/market`, `/shipyard`, Spansh bodies, and EDSM fallback) merges safely with local Journal freshness precedence; disabling any integration immediately purges its external data while preserving 100% of local Journal telemetry.
- Background network operations and `PeriodicTimer` loops run asynchronously with dedicated HTTP clients, timeouts, rate-limit cooldowns, and unified `AppDiagnosticsLogger` exception logging.

## Security Model

- **Zero plaintext OAuth tokens or API secrets at rest:** Frontier cAPI tokens (`%LocalAppData%\HUDnopy\frontier_capi.dat`) and all persisted third-party secrets in `config.json` (`EdsmApiKey`, `InaraApiKey`, `DiscordWebhookUrl`, `AiGeminiApiKey`, `AiOpenAiApiKey`, plus `config.json.bak`) are encrypted with **Windows DPAPI** (`ProtectedData`, `CurrentUser` scope).
- **Read-only install resilience:** `config.json` and `web-certificate.dat` reside next to `HUDnopy.exe` in portable installs and automatically fall back to `%LocalAppData%\HUDnopy\` if the application folder is read-only.
- **Self-signed HTTPS certificate & Web HUD hardening:** The Web HUD certificate is stored DPAPI-encrypted in `web-certificate.dat`; optional 1-click trust for local PWA installs only the public certificate into `CurrentUser\Root` without admin privileges. LAN PIN logins enforce per-IP rate limiting (5 failures → 1 min lockout per IP, bounded to 256 tracked IPs), exact `Origin` + `Sec-Fetch-Site` API checks, Kestrel/WebSocket caps, and exclusion of the live `SessionCode` from cloud LLM prompts.
- **OAuth PKCE (`S256`):** Frontier cAPI uses Authorization Code Flow with PKCE and anti-CSRF `state` tokens; no client secret is stored or required.
- **No external telemetry by default:** EDDN, EDSM, Inara, Spansh, Frontier cAPI, Galpedia, AI Copilot, Update Checker, and the Web Server are all opt-in and independently configurable.
