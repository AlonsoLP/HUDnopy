# HUDnopy

[![CI Build & Tests](https://github.com/AlonsoLP/HUDnopy/actions/workflows/ci.yml/badge.svg)](https://github.com/AlonsoLP/HUDnopy/actions/workflows/ci.yml)
[![Version](https://img.shields.io/badge/Version-0.8.0-blue.svg)](#hudnopy)
[![.NET 10](https://img.shields.io/badge/.NET-10.0--windows-512BD4)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/Platform-Windows%20WPF%20%2B%20Web%20HUD-0078D6)](#requirements--quick-start)
[![License: GPL-3.0-only](https://img.shields.io/badge/License-GPL--3.0--only-orange.svg)](LICENSE)
[![Languages](https://img.shields.io/badge/Languages-EN%20%7C%20ES%20%7C%20FR%20%7C%20DE%20%7C%20RU%20%7C%20PT-brightgreen)](#localization)

**HUDnopy** is an open-source desktop telemetry HUD, responsive Web MFD, Fleet Carrier manager, Spansh route/trade assistant, and voice-enabled AI Copilot (COVAS) for **Elite Dangerous**.

Built with **.NET 10 / WPF** and an embedded **Kestrel HTTPS + WebSocket** server, HUDnopy runs locally on Windows alongside the game with zero cloud lock-in and full multi-device support for tablets and second monitors.

---

## Key Features

- **Live Telemetry, Touch Inspector, Multi-CMDR & VR/OBS Overlays**
  - Real-time parsing of `Status.json`, Journal multi-part rollover logs, `Cargo.json`, `Market.json`, `Outfitting.json`, `Shipyard.json` (with automatic EDSM Shipyard fallback), `NavRoute.json`, `ModulesInfo.json`, `ShipLocker.json`, `Backpack.json`, and `FCMaterials.json`.
  - **14 Compact Header Telemetry Modules**, **Universal Touch Detail Inspector** (tappable Dashboard KPI cards, Header modules, tables, status bar & service health with inline `🤖 Ask COVAS` and 6-language labels), **45-pad Starport Landing Pad Locator**, live **Elite Server Status & Official EDCD BGS Tick**, **1-click EDSY / Coriolis** ship loadout export, and strict **Multi-CMDR (`FID`) Isolation** across wishlists, notes, field notes, logbooks, rare goods, checklists, encounters, and session ledgers.
  - **Click-Through Tactical Overlay (`Ctrl+Alt+O`)** with **VR Solo-Overlay mode** (SteamVR/OpenKneeboard capture & hide-main-window support), **OpenTrack 6-DOF Head Tracking** + `GuiFocus` auto-dimming, **Canopy Breach O₂ countdown**, **Process & Network Health Mini-Strip**, and opt-in read-only **OBS Browser Source Overlay** (`/obs-overlay`).
- **Exploration, 2D Orrery, 3D Route Projector & Surface Operations**
  - FSS/DSS body scanner table with **Universal Cartographics** estimates, concentric **2D Orrery / Schematic System Map** with 7 filter chips, **Interactive 3D Route & Star Projector**, **Boxel Survey**, **Exploration Anomaly & G5 HGE Predictor**, and **Career Trophies & 2D Milky Way Galaxy Heatmap**.
  - **Exobiology Sample Radar & Visual Guide** (original SVG silhouettes + `+15 m` radius re-entry warning across all 21 genera), **8 Interactive Surface Tactical Site Schematics** (Guardian, Ancient Ruins & Odyssey settlements), **Planetary Glide Helper** & spherical **Surface Compass**, persistent **Route Feeder** (Spansh CSV auto-advance), **Commander Logbook** (Markdown/BBCode), **Voice-to-Pin Field Notes**, and opt-in **Screenshot Manager** (BMP → PNG/JPEG + EXIF + Discord upload).
- **Combat, Survival, Powerplay 2.0 & Encrypted Wingman Sync**
  - Zero-LLM **PIP Advisor** with 6 presets, **Anti-Xeno (AX) Tactical Assistant** (7 Thargoid variants, caustic & shutdown field alerts), **Tactical Encounters LRU & Watchlist** (Massacre stack cross-matching & CWE-1236-safe CSV), **Powerplay 2.0 Tactical** cycle & role planner, and opt-in end-to-end encrypted (`HKDF-SHA256` + `AES-256-GCM`) **Wingman Sync** (Host/Relay with TLS pinning).
  - **Canopy Breach Protocol** (grade-calibrated O₂ timer, synthesis charges & nearest Spansh repair dock), **Fuel Rats / Hull Seals** distress reports, and **Ground Conflict Zone (GCZ)** tracker.
- **Engineering, Inventory, Fleet Carrier & Odyssey Operations**
  - Curated ship & Odyssey **Engineering Wishlist**, **Multi-Hop Engineering Shopping Trip Planner** (2-opt TSP + Spansh Material Traders), offline **Outfitting Build Comparator** (EDSY/Coriolis vs live station stock), **Ship Fuel Autonomy & Rebuy Auditor**, and **Odyssey Bartender Safe-Sell** tags (`SAFE SELL`/`UNLOCK`/`WISHLIST`/`ENG`) + **Material Farming Cheatsheet**.
  - **Aviation Pre-Flight Checklists** (4 profiles, 10 auto-checks), **Mining Prospector** per-mineral thresholds & core allowlist, **Session Profitability Ledger** (7 activities, 30 archives, CSV/Markdown), **Preventive Smuggling Protocol & Rare Goods 160 Ly Route Planner**, **Colonisation live stock + Raven Colonial sync**, **Community Goals** tier/percentile tracking, and **Fleet Carrier Upkeep Forecaster & Market Arbitrage Monitor** + mass-aware **Tritium calculator**.
- **Spansh Suite, GalNet Voice & Galpedia**
  - Built-in **Spansh** plotters (Neutron, Road to Riches, Exomastery, Fleet Carrier, Trade, Pristine Rings, Nearest Services, Colonisation Suppliers, Material Traders, Repair Docks, Ship/Module search), **L1/L2 GZip LRU Multi-System Cache**, and opt-in **Spansh `factions.json.gz` Local Index** (with automatic EliteBGS fallback), plus **GalNet News + Voice Playlist** and **Galpedia** lore cards.
- **COVAS AI Copilot & Multi-Channel NAudio 3.3 Suite**
  - Supports **Local LLMs (Ollama / LM Studio)**, **Google Gemini**, and **OpenAI / Groq / OpenRouter** with WhatsApp-style bubbles, 18-band mic equalizer, real-time **SSE streaming**, **Token Optimization** (active-integration prompt pruning & >20 zero-LLM query categories), **Ship COVAS Profiles** (voice/DSP/verbosity per role or ship), **Level 3 Config Auditor** (FIFO popup + 6-language voice confirm), **Specialized Screen Vision** (Mission Board & Pioneer G2/G3 finder), zero-token **Approach Briefings**, Subspace Comms DSP, fuzzy **Voice Macros** & **Visual Timed Macros**, hot-plug mic detection, PTT auto-stop, and Wake-Word follow-up.
  - Persistent warm **Piper Neural TTS** daemon (~100–150 ms, **14 voices across 6 languages**), **Resident Offline Whisper STT**, **Subspace Cockpit Radio** (21 stations + 24-band FFT), **Cockpit Acoustic Soundboard** (5 edge cues), **Bass Shaker Haptics** (22–58 Hz secondary WASAPI), and **4-Channel WASAPI Audio Mixer**.
- **Frontier cAPI, 12 Opt-In Community Integrations, Secure Web MFD & Hardware APIs**
  - **DPAPI-encrypted Frontier cAPI** (OAuth 2.0 + PKCE) plus 12 strictly opt-in integrations (**EDDN**, **EDSM**, **Inara**, **Spansh + Factions Dump**, **EDCD BGS Tick / EliteBGS Post-Tick**, **Ardent Insight**, **EDAstro DSSA / Canonn**, **Raven Colonial**, **Mobile Push ntfy/Telegram**, **Galpedia**, **Discord RPC/Webhooks**) with automatic Journal CMDR detection, anti-spam cooldowns, and `IsReplay` network isolation.
  - Self-signed **HTTPS Web MFD & Installable PWA** (`19` acyclic ES modules, `7` synchronized tabs, Fullscreen `⛶`, Wake Lock `☀`, haptics, Brotli/GZip pre-compression, `hudnopy-shell-v2` SW, ISO QR pairing, Connected Devices & IP Blocklist), plus opt-in **Stream Deck / Loupedeck Hardware API** (`/api/hardware/*`, `144×144` SVG icons, `/ws/hardware`) and **LED/SimHub UDP Bridge**.
- **Settings, Accessibility, Extensibility & Installer**
  - **Touch-First Unified Settings** (`10` tabs, `57` accordions), **5 Calibrated Accessibility Palettes** (Okabe-Ito colorblind + WCAG AAA High Contrast), **79 native alerts** (`Popup` vs `Top Banner`, 79/79 auto sound rules), **Calibrated Game HUD XML Sync & Restore**, **Control Deck Editor** (`★ Favorites`, 6 auto-contexts, `.binds` Vault & Game Launcher), **Portable Profile Bundles**, **Flight Recorder & Offline Replay**, **Zero-Code Declarative Plugins**, **1-Click Verified Auto-Updater**, **Diagnostics & Support ZIP**, and single-instance Windows x64 Inno Setup installer / portable ZIP.

---

## Requirements & Quick Start

### Prerequisites
- **Windows 10 / 11**
- **[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)**
- **Elite Dangerous** (PC — Live/Odyssey/Horizons)

### Build & Run
```powershell
git clone https://github.com/AlonsoLP/HUDnopy.git
cd HUDnopy
dotnet run --project HUDnopy.Desktop/HUDnopy.Desktop.csproj
```

For a release build and automated regression tests:
```powershell
dotnet build HUDnopy.slnx -c Release -warnaserror
dotnet run --project HUDnopy.Tests/HUDnopy.Tests.csproj -c Release
```

---

## Project Structure

```text
HUDnopy/
├── Directory.Build.props                # Single source of truth for version, copyright, license & assembly metadata
├── HUDnopy.slnx                         # Solution coordinating HUDnopy.Core, HUDnopy.Desktop & HUDnopy.Tests
├── HUDnopy.Core/                        # Headless .NET 10 core library (0 WPF/WinForms/System.Drawing dependencies)
│   ├── Abstractions/                    # Boundary interfaces (theme applier, screen capture, screenshot converter)
│   ├── Audio/                           # AlertSoundService, Speech/Radio/Piper/Whisper/Soundboard & alert-sound-library.json
│   ├── Catalogs/                        # Static catalogs (ModuleDisplay, Odyssey, MaterialMetadata, ExobiologyGuide, SurfaceSites)
│   ├── Infrastructure/                  # ConfigService (DPAPI), AppDiagnosticsLogger, CoreJsonContext, DeclarativePluginService, Updater
│   ├── Localization/                    # FrozenDictionary translation catalogs & 6-language parity validators
│   ├── Models/                          # Domain models (Config/, Exploration/, Operations/, Platform/, Tactical/, Telemetry/)
│   ├── Resources/Languages/             # 6-language JSON packs (en-GB default, es-ES, fr-FR, de-DE, ru-RU, pt-BR)
│   └── Services/
│       ├── AiCopilot/                   # COVAS collaborators (HttpAiProviderClient, SentenceStreamSpeaker, AiPromptBuilder, AiQueryExecutor)
│       ├── Alerts/                      # AlertService rules (TelemetryRules, JournalRules, JournalFactories)
│       ├── CommunitySync/               # EDDN, EDSM & Inara HTTP clients + helpers
│       ├── Exploration/                 # 2D System Map, Exobiology, Anomalies, Boxel Survey, RouteFeeder, Logbook, FieldNotes
│       ├── HardwareAndInput/            # BindingsService, BindsVault, DeckLayoutService, InputSimulator, HeadTracking, Haptics, LED UDP
│       ├── Integrations/                # Frontier cAPI, Spansh + Factions Dump, Discord, EliteBGS, Ardent, EDAstro/Canonn, Raven, Push
│       ├── Operations/                  # CarrierAnalytics, OutfittingComparator, Autonomy, Rebuy, Shopping, Checklists, Ledger, Mining
│       ├── TacticalAndSurvival/         # WingSync E2EE, Powerplay, Encounters, Anti-Xeno, Canopy Breach, Ground CZ, Rescue, Pips
│       ├── Telemetry/                   # Immutable TelemetryStateEngine, EliteFileWatcherService, UnifiedDataMerger & FlightRecorder
│       └── WebServer/                   # Kestrel HTTPS/WebSocket partials (Security, Endpoints, Snapshot, Certificates, AccessControl)
├── HUDnopy.Desktop/                     # Desktop WPF application shell (UseWPF, PublishReadyToRun)
│   ├── HUDnopy.Desktop.csproj           # Desktop executable project referencing HUDnopy.Core
│   ├── App.xaml(.cs)                    # Single-instance Mutex, global exception guard, session cleanup & port wiring
│   ├── MainWindow.xaml(.cs)             # Main WPF shell hosting Dashboard, Cockpit views, Deck, StatusBar & Overlays
│   └── UI/
│       ├── Controls/                    # 13 custom controls (2D Map, Exo Radar, Heatmap, StarMap, SecretInputBox, WpfTrayIcon, etc.)
│       ├── Converters/                  # WPF DataGrid IValueConverter adapters backed by Core localization catalogs
│       ├── MainWindow/                  # 14 modular MainWindow partials (COVAS, Radio, DeckEditor, Inspector, Integrations, etc.)
│       ├── Platform/                    # WpfThemeApplier, WpfQrCodeRenderer, WindowsScreenCaptureProvider, WpfScreenshotImageConverter
│       ├── Themes/                      # Shared WPF styles (SettingsStyles.xaml & accessibility palettes)
│       ├── Views/                       # Modular IHudView UserControls (lazy SettingsView + Navigation, Inventory, Activity views)
│       └── Windows/                     # HudOverlayWindow (WS_EX_TRANSPARENT + VR Solo Overlay) & FirstRunWizardWindow
├── HUDnopy.Tests/                       # Zero-dependency CI runner + 10 domain Suites/*.cs modules + TestDoubles.cs (68 suites)
├── Web/                                 # Modular 13-file ES-Module HTTPS Web MFD, OBS Overlay & PWA (index.html, styles.css, app.js, js/*.js, obs-overlay.{html,js}, manifest.json, sw.js, icon.svg)
├── installer/                           # Inno Setup 6 Windows x64 per-user installer script (HUDnopy.iss)
├── docs/                                # 6-language GitHub Pages landing site & hardened OAuth callback relay (callback.html/js)
├── .github/releases/                    # Active versioned GitHub Release notes (v<Version>.md) & CI/Release/Wiki workflows
└── wiki/                                # Full technical and user documentation (15 pages + _Sidebar.md)
```

---

## Localization

HUDnopy ships with **100% key- and placeholder-verified localization** across 6 languages (default: **English**):
- **English** (`en-GB`, default)
- **Spanish** (`es-ES`)
- **French** (`fr-FR`)
- **German** (`de-DE`)
- **Russian** (`ru-RU`)
- **Portuguese (Brazil)** (`pt-BR`)

---

## Documentation (Wiki)

Detailed user manuals, exact settings catalogs, and technical reference pages live in the [`wiki/`](wiki/Home.md) directory:

### Getting Started
- **[Wiki Home](wiki/Home.md)** — Feature overview, Desktop ↔ Web parity matrix & index
- **[Installation & Setup](wiki/Installation-and-Setup.md)** — Installer/Portable/Source builds (**68 suites**), First-Run Wizard, Multi-CMDR (`FID`) isolation, 5 Accessibility Palettes, Game HUD XML Sync, 1-Click Auto-Updater, and `%LocalAppData%` / `%AppData%` layout
- **[Cockpit UI & Navigation Guide](wiki/Cockpit-UI-Guide.md)** — Guided tour of all 7 operational views (29 sub-sections), 14 Header Modules, Universal Touch Detail Inspector, VR Solo-Overlay & OpenTrack auto-dimming (`Ctrl+Alt+O`), Health Strip, and 10 Settings tabs (57 accordions)

### Flight, Exploration & Operations
- **[Flight, Combat & Docking](wiki/Flight-Combat-and-Docking.md)** — Ship systems, 45-pad Starport Locator, EDSY/Coriolis export, PIP Advisor, Tactical Encounters/Watchlist, Powerplay 2.0, E2EE Wingman Sync, Anti-Xeno (AX), Canopy Breach, Rescue Reports, Ground CZ, Career Trophies & Milky Way Heatmap
- **[Exploration, 2D Map & Exobiology](wiki/Exploration-Map-and-Exobiology.md)** — 2D Orrery & Schematic System Map (7 filters), 3D Route Projector, Procedural Boxel Survey, Anomaly/HGE Predictor, Exobiology Visual Guide, 8 Surface Tactical Site Schematics, Planetary Glide Helper, Route Feeder, Logbook, Field Notes & Screenshot Manager
- **[Operations, Inventory & Fleet Carrier](wiki/Operations-Inventory-and-Carrier.md)** — Checklists, Mining Prospector, Colonisation Net Stock, Session Ledger, Smuggling & Rare Goods, Bartender Safe-Sell, Shopping Trip (TSP), Outfitting Comparator, Ship Autonomy & Rebuy Auditor, and Carrier Upkeep Forecaster & Arbitrage Monitor
- **[Spansh, GalNet & Galpedia](wiki/Spansh-GalNet-and-Galpedia.md)** — 7 Spansh route modes, L1/L2 Multi-System Cache, Opt-In `factions.json.gz` Index (+ EliteBGS fallback), Trade/Mining/Colonisation/Repair/Trader search, GalNet News + Voice Playlist, and Galpedia

### Voice, Audio, Alerts & Controls
- **[Alerts System (79 Native Alerts)](wiki/Alerts-System.md)** — Complete 79-alert catalog across 7 groups, Popup vs Top Banner visual routing, Anomaly Predictor settings, 7 presets, configurable thresholds, and 15 built-in sound profiles
- **[Audio Mixer & Cockpit Radio](wiki/Audio-Mixer-and-Cockpit-Radio.md)** — 4-channel WASAPI mixer, Bass Shaker Haptics, Cockpit Acoustic Soundboard (5 cues), Voice DSP, 21 Subspace Radio stations, 24-band FFT spectrum, and Web browser audio mirror
- **[COVAS AI Copilot & Voice Pipeline](wiki/COVAS-AI-and-Voice.md)** — Ollama/Gemini/OpenAI setup, Token Optimization, Ship COVAS Profiles, Mission/Pioneer Vision, Level 3 Config Auditor (36 whitelisted keys), >20 instant query triggers, 48 `[[QUERY]]`, 46 `[[ACTION]]`, Whisper STT, and 14 Piper voices
- **[Keybindings, Macros & Control Deck](wiki/Keybindings-and-Control-Deck.md)** — Odyssey `.binds` parsing, `.binds` Vault & Game Launcher, Stream Deck Hardware API & LED UDP Bridge, OpenTrack Head Tracking, Touch Control Deck (`★ Favorites`, 6 auto-contexts), Timed Macros, and hands-free safety

### Web HUD, Integrations & Reference
- **[Web HUD, PWA & Network Security](wiki/Web-HUD-and-Security.md)** — Installable PWA (`hudnopy-shell-v2`), 19 ES modules, OBS Browser Source Overlay, WebSocket endpoints (`/ws`, `/ws/hardware`, `/ws/wing`), IP Blocklist, QR pairing, and REST API reference
- **[Frontier cAPI & 12 Opt-In Integrations](wiki/Frontier-cAPI-and-Integrations.md)** — Simplified Integrations UI, Anti-Spam Cooldowns, OAuth 2.0 + PKCE, EDDN, EDSM/Inara, Spansh, EDCD/EliteBGS Post-Tick, Ardent, EDAstro/Canonn, Raven Colonial, Mobile Push (ntfy/Telegram), Discord, Galpedia, and Replay isolation
- **[Diagnostics & Troubleshooting](wiki/Diagnostics-and-Troubleshooting.md)** — Portable Profile Bundles, Flight Recorder & Replay, Declarative Plugins, Health Monitor, Support ZIP, secret redaction rules, and v0.8.0 troubleshooting fixes
- **[Architecture, Security & Testing](wiki/Architecture-and-Testing.md)** — Modular layout (`HUDnopy.Core` + Desktop), WebSocket/replay flows, Local vs. Roaming storage, E2EE/SSRF/DPAPI security model, and 68 CI test suites

---

## License & Disclaimer

HUDnopy is free software licensed under **GPL-3.0-only** — see [LICENSE](LICENSE) for full terms.

*Elite Dangerous* is a registered trademark of Frontier Developments plc. HUDnopy is an independent community project and is not affiliated with or endorsed by Frontier Developments.
