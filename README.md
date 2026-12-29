<div align="center">

<img src="HUDnopy.png" alt="HUDnopy Logo" width="108" />

# HUDnopy

[![CI Build & Tests](https://github.com/AlonsoLP/HUDnopy/actions/workflows/ci.yml/badge.svg)](https://github.com/AlonsoLP/HUDnopy/actions/workflows/ci.yml)
[![Version](https://img.shields.io/badge/Version-1.3.1-blue.svg)](https://github.com/AlonsoLP/HUDnopy/releases/latest)
[![Website](https://img.shields.io/badge/Website-alonsolp.github.io%2FHUDnopy-FF7100.svg)](https://alonsolp.github.io/HUDnopy/)
[![.NET 10](https://img.shields.io/badge/.NET-10.0%20(Win%20%2B%20Linux)-512BD4)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/Platform-Windows%20WPF%20%C2%B7%20Linux%20Headless%20%C2%B7%20Web%20MFD-0078D6)](#download--quick-start)
[![License: GPL-3.0-only](https://img.shields.io/badge/License-GPL--3.0--only-orange.svg)](LICENSE)
[![Languages](https://img.shields.io/badge/Languages-EN%20%7C%20ES%20%7C%20FR%20%7C%20DE%20%7C%20RU%20%7C%20PT-brightgreen)](#localization)

**Open-source desktop telemetry HUD, installable HTTPS Web MFD, Fleet Carrier manager, Spansh route/trade assistant, and voice-enabled AI Copilot (COVAS) for Elite Dangerous.**

**[🌐 Website](https://alonsolp.github.io/HUDnopy/)** · **[⬇ Download Latest Release](https://github.com/AlonsoLP/HUDnopy/releases/latest)** · **[📚 Documentation Wiki](wiki/Home.md)** · **[🐛 Report a Bug](https://github.com/AlonsoLP/HUDnopy/issues)**

</div>

---

Built natively on a pure cross-platform **`.NET 10`** core (zero WinForms), HUDnopy powers a **Windows WPF** desktop HUD, a **Linux x64 / SteamOS Proton headless server**, an embedded **Kestrel HTTPS + WebSocket** MFD/PWA, and an opt-in **local MCP server** — running locally with zero cloud lock-in and full multi-device support for tablets, phones, VR overlays, and second monitors.

## At a Glance

| Area | Details |
| :--- | :--- |
| **Architecture** | 7 Modular `.NET 10` Projects: Pure Core + Windows/Linux Adapters + Linux Headless + OpenDeck NativeAOT Bridge + WPF Shell + Tests |
| **Storage & AI Bridge** | Embedded SQLite WAL/FTS5 (`hudnopy-history.db`, `spansh-cache.db`, `JournalIndexStore`) · Opt-In Local MCP Server (`POST /mcp`) |
| **Voice & Audio** | Warm Piper Neural TTS (Windows & Linux, 14 voices, 6 langs) · In-process `Whisper.net` STT (3 models) · `NAudio 3.4` WASAPI + Linux PulseAudio/PipeWire & `ffmpeg` radio · Web MFD voice/TTS mirror |
| **Web MFD / PWA** | Installable PWA (`hudnopy-shell-v2`) · 19 acyclic ES modules · 7 synchronized tabs · OBS Browser Source Overlay |
| **Alerts & i18n** | 82 native alerts (82/82 automatic sound rules) · 100% parity across 6 languages (`en-GB`, `es-ES`, `fr-FR`, `de-DE`, `ru-RU`, `pt-BR`) |
| **Integrations & Security** | Windows DPAPI / Linux AES-256-GCM (`enc:v1:`) secrets · 12 strictly opt-in integrations · Streamer Privacy · E2EE Wing Sync · `SHA256SUMS.txt` |
| **Verification** | 87 automated CI regression suites · Dual-OS Release builds (`windows-latest` + `ubuntu-latest`, `-warnaserror`) |

---

## Highlights in v1.3

- **OpenDeck / Elgato Stream Deck & Clones (`HUDnopy.OpenDeckBridge`, OpenAction NativeAOT):** Ships a standalone zero-dependency `net10.0` NativeAOT bridge on Windows & Linux (`hudnopy-opendeck-win.exe` / `hudnopy-opendeck-linux`), 1-click `com.hudnopy.deck.sdPlugin` installer & ZIP exporter (4 universal actions incl. `$B1` encoder dial, **20 live `144×144` SVG LCD icons**, SHA-256 TLS pinning, `150 ms` clone-friendly throttle, opt-in `EnableHardwareActions`, Headless `--install-opendeck-plugin` & `--export-opendeck-plugin <zip>`).
- **On-Demand `Whisper.net` Vulkan GPU Acceleration:** Strictly opt-in (`WhisperUseGpuVulkan = false`) version-pinned `Whisper.net.Runtime.Vulkan` downloader (`api.nuget.org` allowlist, Zip-Slip/symlink/size-bomb-safe staging, zero release bloat, automatic CPU fallback).
- **MCP Streamable HTTP Notifications (`GET /mcp` SSE & `DELETE /mcp`):** Adds CSPRNG `Mcp-Session-Id` sessions, `resources/subscribe`/`unsubscribe`, URI-only `notifications/resources/updated`, `notifications/tools/list_changed`, keep-alive pings, trailing-edge throttled broadcasts, and extended loopback/CSRF guards.
- **Flight Safety Copilot, `.binds` Trainer, Prometheus `/metrics` & Universal CSV:** Adds real-time Supercruise Overdrive (SCO) burn/reserve/heat monitoring, the **82nd native alert (`srv-copilot`)** for SRV auto-dismiss/fuel/cargo reminders, Critical escalation for accidental Silent Running, an interactive 6-context `.binds` Controls Trainer (Desktop & Web), opt-in OpenMetrics `GET/HEAD /metrics`, and CWE-1236-safe Universal CSV export (`jumps`, `exobiology`, `carrier`, `mining`, `cargo`) with strict Streamer Privacy redaction.
- **SAR Assistant, Megaship Guard, Contextual Auto-DJ & 8-Cue Soundboard:** Adds live Search & Rescue cargo breakdown (incl. Thargoid salvage) with Spansh lookup, Thursday `07:00 UTC` Megaship maintenance warnings, opt-in state-driven Radio Auto-DJ (`12 s` hysteresis, `20 s` cooldown), and 3 new discrete Soundboard cues (`high_g_creak`, `neutron_crackle`, `thermal_pulse` — 8 cues total).
- **12-Block Stability, Multi-CMDR, Privacy & Performance Audit (`v1.3.1`, `87` CI Suites, `7` Projects):** Completes full bug, optimization, and regression sweeps across Blocks 1–12 — adding `SpanshSqliteCacheStore` schema v2, GPU `ScaleTransform` spectrum rendering, RAF-coalesced Web HUD updates, atomic `volatile` lock-free fast-paths, full-ancestor `HasReparsePointInPath` & `FileMode.CreateNew` atomic writes, strict `SwitchCommanderDirectory` Multi-CMDR isolation (`ScreenshotManagerService.HistoryVersion`), saturating credit arithmetic, `RedactAlertsAndTts=false` parity, Linux Headless ReadyToRun restore parity, and **35 new regression sections** in Suite #86 (Sections 26–60).

---

## Key Features

### Live Telemetry, Touch Inspector, Multi-CMDR & VR/OBS Overlays
- Real-time parsing of `Status.json`, Journal multi-part rollover logs (plus transparent `.zip` archives), `Cargo.json`, `Market.json`, `Outfitting.json`, `Shipyard.json` (with automatic EDSM Shipyard fallback), `NavRoute.json`, `ModulesInfo.json`, `ShipLocker.json`, `Backpack.json`, and `FCMaterials.json`.
- **14 Compact Header Telemetry Modules**, **Universal Touch Detail Inspector** (inline `Ask COVAS` & 6-language labels), **Desktop & Web Visual Panel Layout Editors** (`Copy PC`), **Streamer Privacy Mode**, **Cockpit Red Shift**, **45-pad Starport Locator**, live **Elite Server Status & EDCD BGS Tick**, **1-click EDSY / Coriolis** export, and **Multi-CMDR (`FID`) Isolation** across **16** `ICommanderScopedService` stores.
- **Click-Through Tactical Overlay (`Ctrl+Alt+O`)** with **VR Solo-Overlay** mode, **OpenTrack 6-DOF Head Tracking** + `GuiFocus` auto-dimming, **Canopy Breach O₂ countdown**, **Process & Network Health Strip**, and opt-in read-only **OBS Browser Source Overlay** (`/obs-overlay`).

### Exploration, 2D Orrery, 3D Route Projector, Codex & Surface Operations
- FSS/DSS scanner table with **Universal Cartographics** estimates, concentric **2D Orrery / Schematic System Map** (7 filters), **Interactive 3D Route & Star Projector**, **Boxel Survey**, **Exploration Anomaly & G5 HGE Predictor**, and **Career Trophies & 2D Milky Way Heatmap**.
- **Astrophotography Orbital Alignment & Eclipse Detector**, **Galactic Codex Tracker (42 Regions)**, **Nearby Lore Radar (34 Landmarks)**, **Buckyball Splits & Docking PB Timer**, **Jump Range Sandbox**, **Pad Size Guard**, and **Discovery Cards PNG Generator**.
- **Exobiology Sample Radar & Visual Guide** (SVG silhouettes + `+15 m` radius re-entry warning across 21 genera), **8 Interactive Surface Tactical Site Schematics**, **Planetary Glide Helper**, spherical **Surface Compass**, persistent **Route Feeder** (Spansh CSV auto-advance), **Commander Logbook** (Markdown/BBCode), **Field Notes**, and opt-in **Screenshot Manager**.

### Combat, Survival, Arena, Powerplay 2.0 & Encrypted Wingman Sync
- Zero-LLM **PIP Advisor** (6 presets), **Anti-Xeno (AX) Tactical Assistant** (7 Thargoid variants), **Tactical Encounters LRU & Watchlist** (Massacre stack cross-matching & CWE-1236-safe CSV), **Combat Post-Mortem Report**, **Active-Play Notoriety Timer + Interstellar Factors**, **SLF Crew Tracker & Wage Auditor**, **AFK Guardian Mode**, and **Dedicated CQC / Arena Tracker**.
- **Local Chat Translator & Comms Quick-Reply**, **Powerplay 2.0 Tactical** cycle & role planner, and opt-in end-to-end encrypted (`HKDF-SHA256` + `AES-256-GCM`) **Wingman Sync** (Host/Relay with TLS pinning).
- **Canopy Breach Protocol** (grade-calibrated O₂ timer & nearest Spansh repair dock), **Fuel Rats / Hull Seals** distress reports, and **Ground Conflict Zone (GCZ)** tracker.

### Engineering, Inventory, Fleet Carrier & Odyssey Operations
- Ship & Odyssey **Engineering Wishlist**, **Engineers & Tech Brokers Unlock Roadmap**, **Synthesis Advisor** (18 recipes), **Multi-Hop Shopping Trip Planner** (2-opt TSP + Spansh Material Traders), offline **Outfitting Build Comparator**, **Stored Modules Optimizer** (200-slot cap & duplicates), **Ship Structural Integrity + 0% Paintjob Trophy Guard**, **At-Risk Capital & Rebuy Auditor**, and **Odyssey Bartender Safe-Sell** tags + **Material Farming Cheatsheet**.
- **Aviation Pre-Flight Checklists** (4 profiles, 10 auto-checks), **Passenger & Tourism Advisor**, **Mining Prospector** + **Asteroid Respawn Tracker (`2h`/`6d`)**, **Session Profitability Ledger** (7 activities, 30 archives, CSV/Markdown), **Bulk Sales Tax Warning & Station Quick-Flip Bargains**, **Smuggling Protocol, Rare Goods 160 Ly Route Planner & Nearby Rare Goods Finder (95 stations)**, **Colonisation live stock + Raven Colonial**, **Community Goals**, and **Fleet Carrier Upkeep Forecaster & Arbitrage Monitor**.

### Spansh Suite, GalNet Voice & Galpedia
- Built-in **Spansh** plotters (Neutron, Road to Riches, Exomastery, Fleet Carrier, Trade, Pristine Rings, Nearest Services, Colonisation Suppliers, Material Traders, Repair Docks, Ship/Module search), **L1/L2 GZip LRU Multi-System Cache**, and opt-in **Spansh `factions.json.gz` Local Index** (with automatic EliteBGS fallback).
- **GalNet News + Voice Playlist** and **Galpedia** lore cards.

### COVAS AI Copilot & Multi-Channel NAudio 3.4 Suite
- Supports **Ollama / LM Studio**, **Google Gemini**, and **OpenAI / Groq / OpenRouter** with real-time **SSE streaming**, **Token Optimization** (>20 zero-LLM query categories), **New Commander Cadet Tutor Mode**, **Ship COVAS Profiles**, **Level 3 Config Auditor**, **Mission Board & Pioneer G2/G3 Screen Vision**, Subspace Comms DSP, fuzzy **Voice Macros**, **Visual Timed Macros**, and Wake-Word follow-up.
- Persistent warm **Piper Neural TTS** daemon (~100–150 ms, **14 voices across 6 languages**, Windows & Linux x64), **In-Process Offline `Whisper.net` STT** (3 models: `tiny`/`base`/`small`, 6-language prompts, vocal-band VAD), **Subspace Cockpit Radio** (21 stations + 24-band FFT; `ffmpeg` pipe on Linux), **Cockpit Acoustic Soundboard** (8 edge cues), **Bass Shaker Haptics** (22–58 Hz), **4-Channel Audio Mixer** (Windows WASAPI / Linux PulseAudio & PipeWire), and **Web MFD Offline Voice & TTS Mirror**.

### Frontier cAPI, 12 Opt-In Integrations, Web MFD & Hardware APIs
- **DPAPI-encrypted Frontier cAPI** (OAuth 2.0 + PKCE) plus **12 strictly opt-in integrations**:
  1. **EDDN** (14 schemas) · 2. **EDSM** · 3. **Inara** · 4. **Spansh** (+ local `factions.json.gz`) · 5. **EDCD BGS Tick** · 6. **EliteBGS Post-Tick Watchlist** · 7. **Ardent Insight Market API** · 8. **EDAstro DSSA / Canonn** · 9. **Raven Colonial** · 10. **Mobile Push (ntfy / Telegram)** · 11. **Galpedia** · 12. **Discord RPC / Webhooks**.
- Self-signed **ECDSA P-256 HTTPS Web MFD & Installable PWA** (`19` acyclic ES modules, `7` synchronized tabs, Fullscreen `⛶`, Wake Lock `☀`, Brotli/GZip pre-compression, source-generated `WebSnapshotJsonContext` with `32` pre-serialized sections, `hudnopy-shell-v2` SW, ISO QR pairing, Connected Devices & IP Blocklist), plus opt-in **Stream Deck / Loupedeck Hardware API** (`/api/hardware/*`, `144×144` SVG icons, `/ws/hardware`) and **LED/SimHub UDP Bridge**.

### Settings, Accessibility, Extensibility & Installer
- **Touch-First Unified Settings** (`10` tabs, `51` accordions + `7` dynamic alert groups), **5 Calibrated Accessibility Palettes** (Okabe-Ito colorblind + WCAG AAA High Contrast), **82 native alerts** (`Popup` vs `Top Banner`, 82/82 auto sound rules), **Game HUD XML Sync & Restore**, **Control Deck Editor** (`★ Favorites`, 6 auto-contexts, `.binds` Vault & Game Launcher), **Portable Profile Bundles**, **Flight Recorder & Offline Replay**, **Zero-Code Declarative Plugins**, **Velopack Binary Delta Auto-Updater** (+ verified SHA-256 fallback), **Diagnostics & Support ZIP**, and per-user Windows x64 Velopack installer / portable ZIP.

---

## Download & Quick Start

### Option A — Download & Install (Recommended for Players)
No .NET SDK required — official release packages are self-contained for **Windows 10 / 11 (x64)** and **Linux (x64)**:

1. Visit the **[Latest GitHub Release](https://github.com/AlonsoLP/HUDnopy/releases/latest)** and download:
   - **`HUDnopyApp-win-Setup.exe`** — Per-user Windows Velopack installer (no admin UAC prompt; installs to `%LocalAppData%\HUDnopyApp\current\` with automatic binary delta updates via `releases.win.json`, keeping user config, SQLite databases, and tablet TLS certificates safely isolated in `%LocalAppData%\HUDnopy\`).
   - **`HUDnopy-v1.3.1-win-x64-portable.zip`** — Self-contained Windows archive; extract anywhere and run `HUDnopy.exe`.
   - **`HUDnopy-v1.3.1-linux-x64-headless.tar.gz`** — Self-contained Linux x64 / SteamOS Proton headless server; extract and run `./HUDnopy.Headless --help` (supports `--port`, `--journals`, `--binds`, `--config`, `--lan`, `--mcp`, `--install-opendeck-plugin`, `--export-opendeck-plugin <zip>`).
2. *(Optional)* Verify your download against **`SHA256SUMS.txt`**.
3. Launch **Elite Dangerous** and start **HUDnopy**. Enable the HTTPS Web MFD in Settings (or pass `--lan` on Linux) if you want to pair a phone or tablet via QR code.

> **Windows SmartScreen Notice:** Because releases are open-source and not commercially code-signed, Windows SmartScreen may display an *"Unknown publisher"* prompt on first launch. Click **More info → Run anyway**, or verify the hash with `SHA256SUMS.txt`.

### Option B — Build from Source (Developers)

**Prerequisites:** Windows 10 / 11, **[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)**, Elite Dangerous (PC — Live/Odyssey/Horizons), and optionally Node.js for JS syntax validation.

```powershell
git clone https://github.com/AlonsoLP/HUDnopy.git
cd HUDnopy
dotnet run --project HUDnopy.Desktop/HUDnopy.Desktop.csproj
```

For a strict Release build, automated regression suite, and Web/Docs JS checks:
```powershell
dotnet build HUDnopy.slnx -c Release -warnaserror
dotnet run --project HUDnopy.Tests/HUDnopy.Tests.csproj -c Release
node --check Web/sw.js docs/app.js docs/i18n.js docs/callback.js
```

---

## Security & Privacy

- **100% Local-First:** Reads Elite Dangerous journal and JSON files directly on your PC with no account required and zero forced cloud telemetry.
- **Strictly Opt-In Network:** All 12 community integrations and the local MCP server (`POST /mcp`) start disabled with zero background network traffic when toggled off.
- **Encrypted Secrets:** API keys, webhooks, and OAuth tokens are encrypted locally via **Windows DPAPI** or **Linux `AES-256-GCM` (`enc:v1:`)** (fail-closed) and redacted in diagnostics logs and support ZIPs.
- **Hardened Exports & Streams:** CSV exports neutralize formula injection (`CWE-1236`), **Streamer Privacy Mode** redacts sensitive HUD/OBS/TTS data in real time, and official binaries include `SHA256SUMS.txt`.

---

## Project Structure

```text
HUDnopy/
├── Directory.Build.props                # Single source of truth for version, copyright, license & assembly metadata
├── HUDnopy.slnx                         # Solution coordinating all 7 projects (Core, Platform.{Windows,Linux}, Headless, OpenDeckBridge, Desktop, Tests)
├── HUDnopy.Core/                        # Pure net10.0 headless core engine (0 WPF/WinForms/System.Drawing dependencies)
│   ├── Abstractions/                    # PlatformServices, IAudioOutputBackend, ISecretProtector, IInputInjector, ICertificateTrustStore, IElitePathResolver, ICommanderScopedService, IDiscoveryCardRenderer
│   ├── Storage/                         # Embedded SQLite WAL/FTS5 engine (Sqlite/, Indexing/, Caches/, Repositories/)
│   ├── Audio/                           # AlertSoundService, Speech/Radio/Piper/Whisper/Soundboard & alert-sound-library.json
│   ├── Catalogs/                        # Static catalogs (ModuleDisplay, Odyssey, ExobiologyGuide, SurfaceSites, Codex, Lore, RareGoodsFinder)
│   ├── Infrastructure/                  # ConfigService, StreamerPrivacyService, JournalArchiverService, HttpCircuitBreaker, Diagnostics, Plugins, Updater
│   ├── Localization/                    # FrozenDictionary translation catalogs & 6-language parity validators
│   ├── Models/                          # Domain models (AiCopilot/, Config/, Exploration/, Operations/, Platform/, Tactical/, Telemetry/)
│   ├── Resources/Languages/             # 6-language JSON packs (en-GB default, es-ES, fr-FR, de-DE, ru-RU, pt-BR)
│   └── Services/
│       ├── AiCopilot/                   # COVAS orchestrator, LocalQueries, HttpAiProviderClient, AiPromptBuilder, AiQueryExecutor, CadetTutorService
│       ├── Alerts/                      # AlertService rules (TelemetryRules, JournalRules, JournalFactories)
│       ├── CommunitySync/               # EDDN, EDSM & Inara HTTP clients + helpers
│       ├── Exploration/                 # 2D System Map, Exobiology, Anomalies, Boxel Survey, Astrophotography, Codex, Lore, Buckyball, PadSizeGuard
│       ├── HardwareAndInput/            # BindingsService, BindsVault, DeckLayoutService, InputSimulator, HeadTracking, Haptics, LED UDP
│       ├── Integrations/                # Frontier cAPI, Spansh + Factions Dump, Discord, EliteBGS, Ardent, EDAstro/Canonn, Raven, Push
│       ├── Mcp/                         # Opt-in local MCP JSON-RPC 2.0 server (9 tools, 3 telemetry resources)
│       ├── Operations/                  # CommsHubService + subfolders:
│       │   ├── FleetAndEngineering/     # CarrierAnalytics, OutfittingComparator, StoredModules, ShipIntegrity, Autonomy, Rebuy, UnlockRoadmap, Synthesis
│       │   ├── Mining/                  # MiningProspector, AsteroidRespawnService
│       │   └── Trade/                   # BulkSalesTax, StationQuickFlip, PassengerAdvisor, ShoppingTrip, Checklists, Ledger
│       ├── TacticalAndSurvival/         # WingSync E2EE, Powerplay, CombatPostMortem, Notoriety, SLF Crew, AfkGuardian, CQC, AX, Canopy, GCZ
│       ├── Telemetry/                   # Immutable TelemetryStateEngine, EliteFileWatcherService, UnifiedDataMerger & FlightRecorder
│       └── WebServer/                   # Kestrel HTTPS/WebSocket partials (Security, Endpoints, Endpoints.Mcp, Snapshot, WebSnapshotPayload, Certificates, AccessControl)
├── HUDnopy.Platform.Windows/            # Windows adapters (net10.0-windows: DPAPI, SendInput, Root Cert Store, Elite paths)
├── HUDnopy.Platform.Linux/              # Linux/SteamOS adapters (pure net10.0: AES-256-GCM enc:v1:, PulseAudio/PipeWire + ffmpeg radio, /dev/uinput/ydotool/xdotool, NSS certutil, Proton 359320 discovery)
├── HUDnopy.Headless/                    # Pure net10.0 CLI console host (Web MFD, telemetry, SQLite & optional MCP server)
├── HUDnopy.OpenDeckBridge/              # Standalone NativeAOT OpenAction / Stream Deck bridge (zero external deps, pure net10.0)
├── HUDnopy.Desktop/                     # Desktop WPF application shell (UseWPF, zero WinForms, Velopack, PublishReadyToRun)
│   ├── HUDnopy.Desktop.csproj           # Desktop executable project referencing HUDnopy.Core & Velopack
│   ├── Program.cs                       # VelopackApp.Build().Run() bootstrap before WPF startup
│   ├── App.xaml(.cs)                    # Single-instance Mutex, global exception guard, session cleanup & port wiring
│   ├── MainWindow.xaml(.cs)             # Main WPF shell hosting Dashboard, Cockpit views, Deck, StatusBar & Overlays
│   └── UI/
│       ├── Controls/                    # 13 custom controls (2D Map, Exo Radar, Heatmap, StarMap, SecretInputBox, WpfTrayIcon, etc.)
│       ├── Converters/                  # WPF DataGrid IValueConverter adapters backed by Core localization catalogs
│       ├── MainWindow/                  # 16 modular MainWindow partials (COVAS, Radio, DeckEditor, DashboardLayout, Inspector, Integrations, etc.)
│       ├── Platform/                    # VelopackUpdateService, WpfThemeApplier, WpfQrCodeRenderer, ScreenCapture, ScreenshotConverter, WpfDiscoveryCardRenderer
│       ├── Themes/                      # Shared WPF styles (SettingsStyles.xaml & accessibility/Night palettes)
│       ├── Views/                       # 5 modular IHudView UserControls (SettingsView, NavigationView, OperationsView, InventoryView, ActivityView)
│       └── Windows/                     # HudOverlayWindow (WS_EX_TRANSPARENT + VR Solo Overlay) & FirstRunWizardWindow
├── HUDnopy.Tests/                       # Zero-dependency CI runner + 20 domain Suites/*.cs + Suites/TestDoubles.cs (87 suites)
├── Web/                                 # 19 acyclic ES modules (app.js, obs-overlay.js & 17 js/*.js), obs-overlay.html, manifest.json, sw.js (hudnopy-shell-v2), icon.svg & PWA PNG icons
├── docs/                                # 6-language GitHub Pages site (strict CSP, og-preview.png) & hardened OAuth callback relay (callback.html/js)
├── .github/workflows/                   # CI build/test, Release packaging & Wiki sync workflows
├── .github/releases/                    # Active versioned GitHub Release notes (v<Version>.md)
└── wiki/                                # Full technical and user documentation (15 pages + _Sidebar.md)
```

---

## Localization

HUDnopy ships with **100% key- and placeholder-verified localization** across 6 languages (default: **English**):
- **English** (`en-GB`, default) · **Spanish** (`es-ES`) · **French** (`fr-FR`) · **German** (`de-DE`) · **Russian** (`ru-RU`) · **Portuguese (Brazil)** (`pt-BR`)

---

## Documentation (Wiki)

Detailed user manuals, exact settings catalogs, and technical reference pages live in the [`wiki/`](wiki/Home.md) directory:

### Getting Started
- **[Wiki Home](wiki/Home.md)** — Feature overview, Desktop ↔ Web parity matrix & index
- **[Installation & Setup](wiki/Installation-and-Setup.md)** — Windows/Linux/Source builds (**87 suites**), Headless CLI, First-Run Wizard, Multi-CMDR (`FID`) isolation, 5 Accessibility Palettes, Game HUD XML Sync, 1-Click Auto-Updater, and SQLite/storage layout
- **[Cockpit UI & Navigation Guide](wiki/Cockpit-UI-Guide.md)** — All 7 operational views (29 sub-sections), 14 Header Modules, Visual Panel Layout Editors (`Copy PC`), Streamer Privacy, Cockpit Red Shift, Touch Detail Inspector, VR Solo-Overlay & OpenTrack (`Ctrl+Alt+O`), and 10 Settings tabs (51 accordions + 7 alert groups)

### Flight, Exploration & Operations
- **[Flight, Combat & Docking](wiki/Flight-Combat-and-Docking.md)** — 45-pad Starport Locator, EDSY/Coriolis export, PIP Advisor, Encounters/Watchlist, Combat Post-Mortem, Notoriety Timer, SLF Crew Auditor, AFK Guardian, CQC Tracker, Powerplay 2.0, E2EE Wingman Sync, Anti-Xeno (AX), Canopy Breach, Rescue Reports & Ground CZ
- **[Exploration, 2D Map & Exobiology](wiki/Exploration-Map-and-Exobiology.md)** — 2D Orrery (7 filters), 3D Route Projector, Boxel Survey, Anomaly/HGE Predictor, Astrophotography, Galactic Codex (42 Regions), Nearby Lore Radar (34 Landmarks), Buckyball Timer, Jump Range Sandbox, Pad Size Guard, Discovery Cards PNG, Exobiology Guide, 8 Surface Schematics & Logbook
- **[Operations, Inventory & Fleet Carrier](wiki/Operations-Inventory-and-Carrier.md)** — Checklists, Mining Prospector & Asteroid Respawn (`2h`/`6d`), Passenger Advisor, Bulk Sales Tax & Quick-Flip, Stored Modules Optimizer, Ship Integrity + 0% Paint Guard, Unlock Roadmap, Synthesis Advisor (18 recipes), At-Risk Capital, Shopping Trip (TSP), Outfitting Comparator & Carrier Forecaster
- **[Spansh, GalNet & Galpedia](wiki/Spansh-GalNet-and-Galpedia.md)** — 7 Spansh route modes, L1/L2 Multi-System Cache, Opt-In `factions.json.gz` Index (+ EliteBGS fallback), Trade/Mining/Colonisation/Repair/Trader search, GalNet News + Voice Playlist, and Galpedia

### Voice, Audio, Alerts & Controls
- **[Alerts System (82 Native Alerts)](wiki/Alerts-System.md)** — Complete 82-alert catalog across 7 groups, Popup vs Top Banner visual routing, Anomaly Predictor settings, 7 presets, configurable thresholds, and 15 built-in sound profiles
- **[Audio Mixer & Cockpit Radio](wiki/Audio-Mixer-and-Cockpit-Radio.md)** — 4-channel WASAPI mixer, Bass Shaker Haptics, Cockpit Acoustic Soundboard (8 cues), Voice DSP, 21 Subspace Radio stations, 24-band FFT spectrum, and Web browser audio mirror
- **[COVAS AI Copilot & Voice Pipeline](wiki/COVAS-AI-and-Voice.md)** — Ollama/Gemini/OpenAI setup, Token Optimization, Cadet Tutor Mode, Local Chat Translator, Ship COVAS Profiles, Mission/Pioneer Vision, Level 3 Config Auditor (36 whitelisted keys), >20 instant query triggers, 48 `[[QUERY]]`, 46 `[[ACTION]]`, Whisper STT, and 14 Piper voices
- **[Keybindings, Macros & Control Deck](wiki/Keybindings-and-Control-Deck.md)** — Odyssey `.binds` parsing, `.binds` Vault & Game Launcher, Stream Deck Hardware API & LED UDP Bridge, OpenTrack Head Tracking, Touch Control Deck (`★ Favorites`, 6 auto-contexts), Timed Macros, and hands-free safety

### Web HUD, Integrations & Reference
- **[Web HUD, PWA & Network Security](wiki/Web-HUD-and-Security.md)** — Installable PWA (`hudnopy-shell-v2`), 19 ES modules, Web Visual Layout Editor (`Copy PC`), Streamer Privacy & Night Mode, OBS Browser Source Overlay, WebSocket endpoints (`/ws`, `/ws/hardware`, `/ws/wing`), IP Blocklist, QR pairing, and REST API reference
- **[Frontier cAPI & 12 Opt-In Integrations](wiki/Frontier-cAPI-and-Integrations.md)** — Simplified Integrations UI, Anti-Spam Cooldowns, OAuth 2.0 + PKCE, EDDN, EDSM, Inara, Spansh, EDCD, EliteBGS Post-Tick, Ardent, EDAstro/Canonn, Raven Colonial, Mobile Push (ntfy/Telegram), Discord, Galpedia, and Replay isolation
- **[Diagnostics & Troubleshooting](wiki/Diagnostics-and-Troubleshooting.md)** — Monthly Journal ZIP Auto-Archiver, Portable Profile Bundles, Flight Recorder & Replay, Declarative Plugins, Health Monitor, Support ZIP, secret redaction rules, and troubleshooting fixes
- **[Architecture, Security & Testing](wiki/Architecture-and-Testing.md)** — 7-project modular layout (`Core`, `Platform.{Windows,Linux}`, `Headless`, `OpenDeckBridge`, `Desktop`, `Tests`), SQLite WAL/FTS5, Local MCP Server, security model, and **87** CI test suites

---

## Contributing & Support

- **Bug Reports & Feature Requests:** Open an issue on [GitHub Issues](https://github.com/AlonsoLP/HUDnopy/issues). For runtime bugs, attach the sanitized **Support ZIP** generated under **Settings → Diagnostics** (API keys, webhooks, and tokens are automatically redacted).
- **Pull Requests:** Contributions are welcome under **GPL-3.0-only**. Please keep changes clean with `-warnaserror`, preserve 6-language parity, and verify all **87** test suites pass before submitting.

## License & Disclaimer

HUDnopy is free software licensed under **GPL-3.0-only** — see [LICENSE](LICENSE) for full terms.

*Elite Dangerous* is a registered trademark of Frontier Developments plc. HUDnopy is an independent community project and is not affiliated with or endorsed by Frontier Developments.
