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
| `HUDnopy.Tests/` | Zero-dependency automated regression test suite (**35 suites**, including WebSocket, Journal replay, mocked HTTP, fuzzing, property-based invariants, concurrency, EDDN privacy, LAN security, WPF STA layout smoke-test, 2D System Map, Exobiology Radar, Overlay/PWA/Deck/Whisper/Radio, and Galpedia) with optional `--junit` XML output executed on every push/PR and release via GitHub Actions. |
| `Localization/` | Strongly-typed `FrozenDictionary` translation catalogs backed by embedded JSON resources (`en-GB` default) with startup parity and placeholder checks across all 69 alerts and UI sections. |
| `Models/` | Immutable-friendly state snapshots and domain models split by gameplay area (`ShipState`, `ExplorationModels`, `OperationsModels`, `CombatMiningModels`, `FleetAndGoalsModels`, `CarrierState`, `ExternalServiceHealthItem`, `ModuleDisplayCatalog`, `AppConfig` with `System.Text.Json` source generation). |
| `Resources/Languages/` | Complete JSON translation packs for `en-GB`, `es-ES`, `fr-FR`, `de-DE`, `ru-RU`, and `pt-BR`. |
| `Services/` | Independent domain services (`AlertService`, NAudio 3.3 `AudioPlaybackHelper`, `CockpitRadioService`, `PiperTtsService`, `WhisperSttService`, `DeckLayoutService`, `SystemMapLayoutBuilder`, `GalpediaService`, `GameHudThemeImportService`, `UpdateCheckService`, `AppDiagnosticsLogger`, Bindings, Input Simulation, Frontier cAPI, Community Sync, Spansh, Galaxy Status, GalNet, Brotli/GZip Kestrel Web Server). |
| `Services/Integrations/` | Strictly opt-in external integrations: `DiscordIntegrationService` (async Named Pipe IPC + Webhooks), `EliteBgsWatchlistService`, `ArdentMarketService`, and `EdastroCanonnService`. |
| `Services/AiCopilot/` | Modular `partial class AiCopilotService` split into Core, Prompt, Queries (ReAct & actions), and Providers (SSE streaming & TTS normalization). |
| `Services/Telemetry/` | Modular `partial class EliteFileWatcherService` with dirty-checked publishing, unified Local + Spansh + EDSM exploration bodies, Fleet Carrier startup history restoration, and centralized toggle-off purge. |
| `UI/` | Modular `partial class MainWindow` files separated by feature area (`Telemetry`, `Operations`, `Spansh`, `AiCopilot`, `Integrations`, `Localization`, `SettingsAndAlerts`, `DeckEditor`, `V6Features`) plus `HudOverlayWindow` and `FirstRunWizardWindow`. |
| `UI/Controls/` | Reusable WPF controls and attached properties (`UiText`, `TableHeader`, `InputConstraint`, `SectionNavigationPanel`, `SystemMap2DControl`, `ExobiologyRadarControl`, `AudioSpectrumVisualizerControl`). |
| `Web/` | Modular responsive Web MFD & installable PWA (`index.html`, `styles.css`, `app.js`, `manifest.json`, `sw.js`, `icon.svg`) served over HTTPS. |
| `docs/` | Project landing site (`index.html`, `styles.css`, `i18n.js`, `app.js`) and static GitHub Pages OAuth 2.0 callback relay (`callback.html`) for Frontier cAPI. |

## Concurrency & State Safety

- `EliteFileWatcherService` serializes state mutations behind an internal lock and publishes thread-safe snapshots (`ShipState.Snapshot()`) to subscribers so UI threads, WebSocket broadcasts, and AI prompt builders never race on mutable collections.
- External enrichment (such as Frontier cAPI `/profile`, `/fleetcarrier`, `/communitygoals`, `/market`, `/shipyard`, Spansh bodies, and EDSM fallback) merges safely with local Journal freshness precedence; disabling any integration immediately purges its external data while preserving 100% of local Journal telemetry.
- Background network operations and `PeriodicTimer` loops run asynchronously with dedicated HTTP clients, timeouts, rate-limit cooldowns, and unified `AppDiagnosticsLogger` exception logging.

## Security Model

- **Zero plaintext OAuth tokens:** Frontier cAPI access and refresh tokens are encrypted with **Windows DPAPI** (`CryptProtectData`, `CurrentUser` scope) in `%LocalAppData%\HUDnopy\frontier_capi.dat`.
- **Self-signed HTTPS certificate:** The Web HUD certificate is stored DPAPI-encrypted in `web-certificate.dat` next to the executable; optional 1-click trust for local PWA installs only the public certificate into `CurrentUser\Root` without admin privileges.
- **OAuth PKCE (`S256`):** Frontier cAPI uses Authorization Code Flow with PKCE and anti-CSRF `state` tokens; no client secret is stored or required.
- **No external telemetry by default:** EDDN, EDSM, Inara, Spansh, Frontier cAPI, Galpedia, AI Copilot, Update Checker, and the Web Server are all opt-in and independently configurable.
