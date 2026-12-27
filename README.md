<div align="center">

<img src="HUDnopy.png" alt="HUDnopy Logo" width="108" />

# HUDnopy

[![CI Build & Tests](https://github.com/AlonsoLP/HUDnopy/actions/workflows/ci.yml/badge.svg)](https://github.com/AlonsoLP/HUDnopy/actions/workflows/ci.yml)
[![Version](https://img.shields.io/badge/Version-1.0.1-blue.svg)](https://github.com/AlonsoLP/HUDnopy/releases/latest)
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
| **Architecture** | 6 Modular `.NET 10` Projects: Pure Core + Windows/Linux Adapters + Linux Headless + WPF Shell + Tests |
| **Storage & AI Bridge** | Embedded SQLite WAL/FTS5 (`hudnopy-history.db`, `spansh-cache.db`, `JournalIndexStore`) · Opt-In Local MCP Server (`POST /mcp`) |
| **Voice & Audio** | Warm Piper Neural TTS (14 voices, 6 languages, ~100–150 ms) · Offline Whisper STT · `NAudio 3.4` 4-ch WASAPI Mixer · Bass Shaker Haptics · 21 Radio Stations |
| **Web MFD / PWA** | Installable PWA (`hudnopy-shell-v2`) · 19 acyclic ES modules · 7 synchronized tabs · OBS Browser Source Overlay |
| **Alerts & i18n** | 81 native alerts (81/81 automatic sound rules) · 100% parity across 6 languages (`en-GB`, `es-ES`, `fr-FR`, `de-DE`, `ru-RU`, `pt-BR`) |
| **Integrations & Security** | Windows DPAPI / Linux AES-256-GCM (`enc:v1:`) secrets · 12 strictly opt-in integrations · Streamer Privacy · E2EE Wing Sync · `SHA256SUMS.txt` |
| **Verification** | 83 automated CI regression suites · Dual-OS Release builds (`windows-latest` + `ubuntu-latest`, `-warnaserror`) |

---

## Highlights in v1.0

- **Embedded SQLite WAL/FTS5 Storage Engine (`HUDnopy.Core/Storage/`):** Consolidates historical commander data into `hudnopy-history.db` (Session Ledger retaining up to `5,000` sessions, Tactical Encounters, Buckyball PBs, Combat Post-Mortem, Field Notes) with automatic non-destructive `.json` → `.json.bak` migration; adds `spansh-cache.db` (GZip L2 LRU `500` systems / `50 MiB` + instant FTS5 faction search) and incremental `JournalIndexStore`.
- **Opt-In Local MCP Server & Control Deck Focus Isolation:** Exposes 9 read/query tools (+ opt-in `pin_field_note`) and 3 telemetry resources over loopback `POST /mcp` (JSON-RPC 2.0, negotiated MCP revisions `2024-11-05` → `2025-11-25`, read-only by default, Streamer Privacy enforced, CSRF/`64 KiB` guards), and sets `Focusable="False"` on WPF Control Deck, PIPs, Quick Flight, and Comms quick-reply controls so clicking never steals focus from *Elite Dangerous*.
- **Pure `net10.0` Cross-Platform Core & Linux x64 / SteamOS Proton Headless:** Splits platform adapters into `HUDnopy.Platform.Windows` (`DPAPI`, `SendInput`) and `HUDnopy.Platform.Linux` (`AES-256-GCM` `enc:v1:` `0600` keystore, `xdotool`/`ydotool`, NSS `certutil`, Proton AppID `359320` + Flatpak/microSD `libraryfolders.vdf` discovery), bundled in the self-contained **`HUDnopy.Headless`** CLI host.
- **Dependencies, Dual-OS CI/Release & 12-Block Deep Audit:** Upgrades `NAudio` to `3.4.0` (PR #12) and `actions/cache` to `v6` (PR #11), adds unified Windows + Linux release publishing with `SHA256SUMS.txt`, unifies Settings panel styling/spacing, and passes **83/83** automated CI regression suites with zero warnings.
- **Maintenance in v1.0.1:** MCP `initialize` now negotiates the protocol revision (`2024-11-05` → `2025-11-25`) and validates the `MCP-Protocol-Version` header; AGENTS.md rules are enforced at compile time via `BannedApiAnalyzers`, warnings are errors in every build, CI publishes `dotnet-coverage` reports, and the Windows package drops 8 unused WPF framework language packs.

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
- **Aviation Pre-Flight Checklists** (4 profiles, 10 auto-checks), **Passenger & Tourism Advisor**, **Mining Prospector** + **Asteroid Respawn Tracker (`2h`/`6d`)**, **Session Profitability Ledger** (7 activities, 30 archives, CSV/Markdown), **Bulk Sales Tax Warning & Station Quick-Flip Bargains**, **Smuggling Protocol & Rare Goods 160 Ly Route Planner**, **Colonisation live stock + Raven Colonial**, **Community Goals**, and **Fleet Carrier Upkeep Forecaster & Arbitrage Monitor**.

### Spansh Suite, GalNet Voice & Galpedia
- Built-in **Spansh** plotters (Neutron, Road to Riches, Exomastery, Fleet Carrier, Trade, Pristine Rings, Nearest Services, Colonisation Suppliers, Material Traders, Repair Docks, Ship/Module search), **L1/L2 GZip LRU Multi-System Cache**, and opt-in **Spansh `factions.json.gz` Local Index** (with automatic EliteBGS fallback).
- **GalNet News + Voice Playlist** and **Galpedia** lore cards.

### COVAS AI Copilot & Multi-Channel NAudio 3.4 Suite
- Supports **Ollama / LM Studio**, **Google Gemini**, and **OpenAI / Groq / OpenRouter** with real-time **SSE streaming**, **Token Optimization** (>20 zero-LLM query categories), **New Commander Cadet Tutor Mode**, **Ship COVAS Profiles**, **Level 3 Config Auditor**, **Mission Board & Pioneer G2/G3 Screen Vision**, Subspace Comms DSP, fuzzy **Voice Macros**, **Visual Timed Macros**, and Wake-Word follow-up.
- Persistent warm **Piper Neural TTS** daemon (~100–150 ms, **14 voices across 6 languages**), **Resident Offline Whisper STT**, **Subspace Cockpit Radio** (21 stations + 24-band FFT), **Cockpit Acoustic Soundboard** (5 edge cues), **Bass Shaker Haptics** (22–58 Hz secondary WASAPI), and **4-Channel WASAPI Audio Mixer**.

### Frontier cAPI, 12 Opt-In Integrations, Web MFD & Hardware APIs
- **DPAPI-encrypted Frontier cAPI** (OAuth 2.0 + PKCE) plus **12 strictly opt-in integrations**:
  1. **EDDN** (14 schemas) · 2. **EDSM** · 3. **Inara** · 4. **Spansh** (+ local `factions.json.gz`) · 5. **EDCD BGS Tick** · 6. **EliteBGS Post-Tick Watchlist** · 7. **Ardent Insight Market API** · 8. **EDAstro DSSA / Canonn** · 9. **Raven Colonial** · 10. **Mobile Push (ntfy / Telegram)** · 11. **Galpedia** · 12. **Discord RPC / Webhooks**.
- Self-signed **HTTPS Web MFD & Installable PWA** (`19` acyclic ES modules, `7` synchronized tabs, Fullscreen `⛶`, Wake Lock `☀`, Brotli/GZip pre-compression, `hudnopy-shell-v2` SW, ISO QR pairing, Connected Devices & IP Blocklist), plus opt-in **Stream Deck / Loupedeck Hardware API** (`/api/hardware/*`, `144×144` SVG icons, `/ws/hardware`) and **LED/SimHub UDP Bridge**.

### Settings, Accessibility, Extensibility & Installer
- **Touch-First Unified Settings** (`10` tabs, `51` accordions + `7` dynamic alert groups), **5 Calibrated Accessibility Palettes** (Okabe-Ito colorblind + WCAG AAA High Contrast), **81 native alerts** (`Popup` vs `Top Banner`, 81/81 auto sound rules), **Game HUD XML Sync & Restore**, **Control Deck Editor** (`★ Favorites`, 6 auto-contexts, `.binds` Vault & Game Launcher), **Portable Profile Bundles**, **Flight Recorder & Offline Replay**, **Zero-Code Declarative Plugins**, **1-Click Verified Auto-Updater**, **Diagnostics & Support ZIP**, and per-user Windows x64 Inno Setup installer / portable ZIP.

---

## Download & Quick Start

### Option A — Download & Install (Recommended for Players)
No .NET SDK required — official release packages are self-contained for **Windows 10 / 11 (x64)** and **Linux (x64)**:

1. Visit the **[Latest GitHub Release](https://github.com/AlonsoLP/HUDnopy/releases/latest)** and download:
   - **`HUDnopy-v1.0.1-Setup.exe`** — Per-user Windows Inno Setup installer (no admin UAC prompt; preserves existing settings, SQLite databases, and tablet TLS certificates on upgrade).
   - **`HUDnopy-v1.0.1-win-x64-portable.zip`** — Self-contained Windows archive; extract anywhere and run `HUDnopy.exe`.
   - **`HUDnopy-v1.0.1-linux-x64-headless.tar.gz`** — Self-contained Linux x64 / SteamOS Proton headless server; extract and run `./HUDnopy.Headless --help` (supports `--port`, `--journals`, `--binds`, `--config`, `--lan`, `--mcp`).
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
├── HUDnopy.slnx                         # Solution coordinating all 6 projects (Core, Platform.{Windows,Linux}, Headless, Desktop, Tests)
├── HUDnopy.Core/                        # Pure net10.0 headless core engine (0 WPF/WinForms/System.Drawing dependencies)
│   ├── Abstractions/                    # PlatformServices, ISecretProtector, IInputInjector, ICertificateTrustStore, IElitePathResolver, ICommanderScopedService, IDiscoveryCardRenderer
│   ├── Storage/                         # Embedded SQLite WAL/FTS5 engine (Sqlite/, Indexing/, Caches/, Repositories/)
│   ├── Audio/                           # AlertSoundService, Speech/Radio/Piper/Whisper/Soundboard & alert-sound-library.json
│   ├── Catalogs/                        # Static catalogs (ModuleDisplay, Odyssey, ExobiologyGuide, SurfaceSites, Codex, Lore)
│   ├── Infrastructure/                  # ConfigService, StreamerPrivacyService, JournalArchiverService, Diagnostics, Plugins, Updater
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
│       └── WebServer/                   # Kestrel HTTPS/WebSocket partials (Security, Endpoints, Endpoints.Mcp, Snapshot, Certificates, AccessControl)
├── HUDnopy.Platform.Windows/            # Windows adapters (net10.0-windows: DPAPI, SendInput, Root Cert Store, Elite paths)
├── HUDnopy.Platform.Linux/              # Linux/SteamOS adapters (pure net10.0: AES-256-GCM enc:v1:, xdotool/ydotool, NSS certutil, Proton 359320 discovery)
├── HUDnopy.Headless/                    # Pure net10.0 CLI console host (Web MFD, telemetry, SQLite & optional MCP server)
├── HUDnopy.Desktop/                     # Desktop WPF application shell (UseWPF, zero WinForms, PublishReadyToRun)
│   ├── HUDnopy.Desktop.csproj           # Desktop executable project referencing HUDnopy.Core
│   ├── App.xaml(.cs)                    # Single-instance Mutex, global exception guard, session cleanup & port wiring
│   ├── MainWindow.xaml(.cs)             # Main WPF shell hosting Dashboard, Cockpit views, Deck, StatusBar & Overlays
│   └── UI/
│       ├── Controls/                    # 13 custom controls (2D Map, Exo Radar, Heatmap, StarMap, SecretInputBox, WpfTrayIcon, etc.)
│       ├── Converters/                  # WPF DataGrid IValueConverter adapters backed by Core localization catalogs
│       ├── MainWindow/                  # 16 modular MainWindow partials (COVAS, Radio, DeckEditor, DashboardLayout, Inspector, Integrations, etc.)
│       ├── Platform/                    # WpfThemeApplier, WpfQrCodeRenderer, ScreenCapture, ScreenshotConverter, WpfDiscoveryCardRenderer
│       ├── Themes/                      # Shared WPF styles (SettingsStyles.xaml & accessibility/Night palettes)
│       ├── Views/                       # 5 modular IHudView UserControls (SettingsView, NavigationView, OperationsView, InventoryView, ActivityView)
│       └── Windows/                     # HudOverlayWindow (WS_EX_TRANSPARENT + VR Solo Overlay) & FirstRunWizardWindow
├── HUDnopy.Tests/                       # Zero-dependency CI runner + 16 domain Suites/*.cs + Suites/TestDoubles.cs (83 suites)
├── Web/                                 # 19 acyclic ES modules (app.js, obs-overlay.js & 17 js/*.js), obs-overlay.html, manifest.json, sw.js (hudnopy-shell-v2), icon.svg & PWA PNG icons
├── installer/                           # Inno Setup 6 Windows x64 per-user installer script (HUDnopy.iss)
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
- **[Installation & Setup](wiki/Installation-and-Setup.md)** — Windows/Linux/Source builds (**83 suites**), Headless CLI, First-Run Wizard, Multi-CMDR (`FID`) isolation, 5 Accessibility Palettes, Game HUD XML Sync, 1-Click Auto-Updater, and SQLite/storage layout
- **[Cockpit UI & Navigation Guide](wiki/Cockpit-UI-Guide.md)** — All 7 operational views (29 sub-sections), 14 Header Modules, Visual Panel Layout Editors (`Copy PC`), Streamer Privacy, Cockpit Red Shift, Touch Detail Inspector, VR Solo-Overlay & OpenTrack (`Ctrl+Alt+O`), and 10 Settings tabs (51 accordions + 7 alert groups)

### Flight, Exploration & Operations
- **[Flight, Combat & Docking](wiki/Flight-Combat-and-Docking.md)** — 45-pad Starport Locator, EDSY/Coriolis export, PIP Advisor, Encounters/Watchlist, Combat Post-Mortem, Notoriety Timer, SLF Crew Auditor, AFK Guardian, CQC Tracker, Powerplay 2.0, E2EE Wingman Sync, Anti-Xeno (AX), Canopy Breach, Rescue Reports & Ground CZ
- **[Exploration, 2D Map & Exobiology](wiki/Exploration-Map-and-Exobiology.md)** — 2D Orrery (7 filters), 3D Route Projector, Boxel Survey, Anomaly/HGE Predictor, Astrophotography, Galactic Codex (42 Regions), Nearby Lore Radar (34 Landmarks), Buckyball Timer, Jump Range Sandbox, Pad Size Guard, Discovery Cards PNG, Exobiology Guide, 8 Surface Schematics & Logbook
- **[Operations, Inventory & Fleet Carrier](wiki/Operations-Inventory-and-Carrier.md)** — Checklists, Mining Prospector & Asteroid Respawn (`2h`/`6d`), Passenger Advisor, Bulk Sales Tax & Quick-Flip, Stored Modules Optimizer, Ship Integrity + 0% Paint Guard, Unlock Roadmap, Synthesis Advisor (18 recipes), At-Risk Capital, Shopping Trip (TSP), Outfitting Comparator & Carrier Forecaster
- **[Spansh, GalNet & Galpedia](wiki/Spansh-GalNet-and-Galpedia.md)** — 7 Spansh route modes, L1/L2 Multi-System Cache, Opt-In `factions.json.gz` Index (+ EliteBGS fallback), Trade/Mining/Colonisation/Repair/Trader search, GalNet News + Voice Playlist, and Galpedia

### Voice, Audio, Alerts & Controls
- **[Alerts System (81 Native Alerts)](wiki/Alerts-System.md)** — Complete 81-alert catalog across 7 groups, Popup vs Top Banner visual routing, Anomaly Predictor settings, 7 presets, configurable thresholds, and 15 built-in sound profiles
- **[Audio Mixer & Cockpit Radio](wiki/Audio-Mixer-and-Cockpit-Radio.md)** — 4-channel WASAPI mixer, Bass Shaker Haptics, Cockpit Acoustic Soundboard (5 cues), Voice DSP, 21 Subspace Radio stations, 24-band FFT spectrum, and Web browser audio mirror
- **[COVAS AI Copilot & Voice Pipeline](wiki/COVAS-AI-and-Voice.md)** — Ollama/Gemini/OpenAI setup, Token Optimization, Cadet Tutor Mode, Local Chat Translator, Ship COVAS Profiles, Mission/Pioneer Vision, Level 3 Config Auditor (36 whitelisted keys), >20 instant query triggers, 48 `[[QUERY]]`, 46 `[[ACTION]]`, Whisper STT, and 14 Piper voices
- **[Keybindings, Macros & Control Deck](wiki/Keybindings-and-Control-Deck.md)** — Odyssey `.binds` parsing, `.binds` Vault & Game Launcher, Stream Deck Hardware API & LED UDP Bridge, OpenTrack Head Tracking, Touch Control Deck (`★ Favorites`, 6 auto-contexts), Timed Macros, and hands-free safety

### Web HUD, Integrations & Reference
- **[Web HUD, PWA & Network Security](wiki/Web-HUD-and-Security.md)** — Installable PWA (`hudnopy-shell-v2`), 19 ES modules, Web Visual Layout Editor (`Copy PC`), Streamer Privacy & Night Mode, OBS Browser Source Overlay, WebSocket endpoints (`/ws`, `/ws/hardware`, `/ws/wing`), IP Blocklist, QR pairing, and REST API reference
- **[Frontier cAPI & 12 Opt-In Integrations](wiki/Frontier-cAPI-and-Integrations.md)** — Simplified Integrations UI, Anti-Spam Cooldowns, OAuth 2.0 + PKCE, EDDN, EDSM, Inara, Spansh, EDCD, EliteBGS Post-Tick, Ardent, EDAstro/Canonn, Raven Colonial, Mobile Push (ntfy/Telegram), Discord, Galpedia, and Replay isolation
- **[Diagnostics & Troubleshooting](wiki/Diagnostics-and-Troubleshooting.md)** — Monthly Journal ZIP Auto-Archiver, Portable Profile Bundles, Flight Recorder & Replay, Declarative Plugins, Health Monitor, Support ZIP, secret redaction rules, and troubleshooting fixes
- **[Architecture, Security & Testing](wiki/Architecture-and-Testing.md)** — 6-project modular layout (`Core`, `Platform.{Windows,Linux}`, `Headless`, `Desktop`, `Tests`), SQLite WAL/FTS5, Local MCP Server, security model, and **83** CI test suites

---

## Contributing & Support

- **Bug Reports & Feature Requests:** Open an issue on [GitHub Issues](https://github.com/AlonsoLP/HUDnopy/issues). For runtime bugs, attach the sanitized **Support ZIP** generated under **Settings → Diagnostics** (API keys, webhooks, and tokens are automatically redacted).
- **Pull Requests:** Contributions are welcome under **GPL-3.0-only**. Please keep changes clean with `-warnaserror`, preserve 6-language parity, and verify all **83** test suites pass before submitting.

## License & Disclaimer

HUDnopy is free software licensed under **GPL-3.0-only** — see [LICENSE](LICENSE) for full terms.

*Elite Dangerous* is a registered trademark of Frontier Developments plc. HUDnopy is an independent community project and is not affiliated with or endorsed by Frontier Developments.
