# HUDnopy

[![CI Build & Tests](https://github.com/AlonsoLP/HUDnopy/actions/workflows/ci.yml/badge.svg)](https://github.com/AlonsoLP/HUDnopy/actions/workflows/ci.yml)
[![Version](https://img.shields.io/badge/Version-0.6.0-blue.svg)](#hudnopy)
[![.NET 10](https://img.shields.io/badge/.NET-10.0--windows-512BD4)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/Platform-Windows%20WPF%20%2B%20Web%20HUD-0078D6)](#)
[![License: GPL-3.0-only](https://img.shields.io/badge/License-GPL--3.0--only-orange.svg)](LICENSE)
[![Languages](https://img.shields.io/badge/Languages-EN%20%7C%20ES%20%7C%20FR%20%7C%20DE%20%7C%20RU%20%7C%20PT-brightgreen)](#localization)

> [!NOTE]
> **HUDnopy `v0.6.0`** — Touch-First Cockpit UX, COVAS Level 3 Config Proposals, Unified Settings & Deep Security Hardening: **Universal Touch Detail Inspector** (tappable Dashboard KPI cards, **14 compact Header Telemetry Modules**, DataGrid rows, status bar & service health cards with inline `🤖 Ask COVAS` across Desktop + Web), **COVAS Level 3 Config Auditor & floating confirmation popup** (`✓✓ Apply All` + 6-language Hands-Free voice confirm/dismiss), **WhatsApp-style chat bubbles** with pinned 18-band live mic equalizer, **Hot-Plug Microphone Auto-Disable**, **PTT Auto-Stop**, **Wake-Word Follow-Up Window**, holographic **Settings → About**, unified exclusive persisted **Settings accordions**, per-alert **Popup vs Top Banner** visual styles, **Connected Devices & Session IP Blocklist** in Web Server, **PWA Fullscreen / Wake Lock / Haptics**, **EDCD BGS Tick Detector (`tick.edcd.io`)**, **DPAPI-encrypted secrets**, and **48 automated CI test suites**. Feedback and bug reports are always welcome.

**HUDnopy** is an open-source desktop telemetry HUD, responsive Web MFD, Fleet Carrier manager, Spansh route/trade assistant, and voice-enabled AI Copilot (COVAS) for **Elite Dangerous**.

Built with **.NET 10 / WPF** and an embedded **Kestrel HTTPS + WebSocket** server, HUDnopy runs locally on Windows alongside the game with zero cloud lock-in and full multi-device support for tablets and second monitors.

---

## Key Features

- **Live Telemetry, 14 Header Modules, Touch Inspector & Click-Through Overlay**
  - Real-time parsing of `Status.json`, Journal multi-part rollover logs, `Cargo.json`, `Market.json`, `Outfitting.json`, `Shipyard.json` (with automatic EDSM Shipyard fallback), `NavRoute.json`, `ModulesInfo.json`, `ShipLocker.json`, `Backpack.json`, and `FCMaterials.json`.
  - **14 Compact Header Telemetry Modules** (`hullShield` / `fuel` / `cargo` `44×44` circular gauges, 3-column vertical `SYS | ENG | WEP` power pips, `system`, `location`, `route`, `jumps`, `target`, `missions`, `unsold`, `utcClock`, `radio`), **Universal Touch Detail Inspector** (tappable Dashboard KPI cards, Header modules, tables, status bar & service health with inline `🤖 Ask COVAS` and 6-language labels), **45-pad Starport Landing Pad Locator**, live **Elite Server Status & Official EDCD BGS Tick (`tick.edcd.io`)**, **1-click EDSY / Coriolis** ship loadout export, and a **Click-Through Tactical Overlay** (`Ctrl+Alt+O`).
- **Exploration, Exobiology & Surface Compass**
  - FSS/DSS body scanner table with estimated **Universal Cartographics** payouts, **Exobiology** genus predictions, 3-sample genetic diversity tracker, **live spherical Surface Compass** with 1-click *Last Exo Sample* targeting, and **Historical Expedition Analytics** with Markdown export.
- **Engineering Wishlist, Inventory & Fleet Carrier**
  - Curated ship & Odyssey **Engineering Wishlist** with live missing-material calculation, instant docked **Cargo sell-value & colonisation cross-reference**, and official multilingual in-game module names across all 6 languages.
  - Full **Fleet Carrier** dashboard (jump countdown with TTS warnings, financial runway, bartender market, cAPI cargo hold, and mass-aware **Tritium calculator**).
- **Combat, Mining, Missions & Spansh / GalNet**
  - Live target telemetry, combat session stats, massacre stack tracker, missions grouped by system with pending-cargo warnings, asteroid prospector, BGS/Powerplay, colonisation tracker, and historical Journal viewer.
  - Built-in **Spansh** plotters (Neutron, Road to Riches, Exomastery, Fleet Carrier, Trade, Pristine Mining Rings, Nearest Services, Colonisation Suppliers, and Li Yong-Rui Ship/Module search) plus multi-language **GalNet News**.
- **COVAS AI Copilot (Level 3 Proposals, WhatsApp Bubbles & Screen Vision) & NAudio 3.3 Audio**
  - Supports **Local LLMs (Ollama / LM Studio)**, **Google Gemini** (`gemini-flash-lite-latest` default with `x-goog-api-key` header), and **OpenAI / Groq / OpenRouter** with **WhatsApp-style left/right chat bubbles** (selection + double-tap copy), pinned **18-band Goertzel microphone spectrum equalizer**, real-time **SSE sentence-by-sentence streaming**, **Multimodal Cockpit Screen Vision**, configurable **Thinking Mode** (`no`/`auto`/`yes`), instant **zero-LLM telemetry queries**, 2-step read-only `[[QUERY]]` analytics across all 6 languages, **Level 3 Config Auditor** with floating FIFO confirmation popup (`✓✓ Apply All` + 6-language Hands-Free voice confirm/dismiss), fuzzy **zero-LLM Voice Macros**, **Hot-Plug Microphone Auto-Disable**, **PTT Auto-Stop on Silence**, opt-in **Wake-Word Follow-Up Window**, phonetic/fuzzy wake word, persistent memory, and voice timers.
  - Built-in **Piper Neural TTS** running as a **persistent warm daemon** (~100–150 ms per sentence, 11 voices across 6 languages), **Resident Offline Whisper STT**, **Subspace Cockpit Radio** (21 stations, 24-band FFT spectrum, DSP modes, auto-ducking), and a **4-Channel WASAPI Audio Mixer** with per-channel device routing and mute-lock.
- **Frontier cAPI, 10 Opt-In Community Integrations, Secure Web MFD & Diagnostics**
  - Official **Frontier Companion API (cAPI)** via OAuth 2.0 + PKCE and **Windows DPAPI** encrypted tokens & `config.json` API keys/webhooks, plus strictly opt-in integrations for **EDDN** (14 schemas + SHA-256 dedup), **EDSM**, **Inara**, **Spansh**, **EDCD BGS Tick / EliteBGS v5**, **Ardent Insight**, **EDAstro DSSA**, **Canonn R&D**, **Galpedia**, and **Discord** (async Named Pipe Rich Presence + rich Webhook embeds).
  - Self-signed **HTTPS Web MFD & Installable PWA** (7 synchronized tabs, Fullscreen `⛶`, smart Wake Lock `☀`, haptic feedback, `viewport-fit=cover`, Brotli/GZip pre-compressed assets, `hudnopy-shell-v0.6.0` Service Worker) with theme-matched ISO QR-code pairing, **Connected Devices & Session IP Blocklist**, forced `1008` disconnect + token revocation, VPN binding, and auto-context `.binds` Control Deck.
  - **Touch-First Unified Settings & Hardened Security:** Exclusive single-open persisted Settings accordions, holographic **Settings → About** with 24 FPS effects toggle, **69 native alerts** with per-alert exclusive **Popup** vs **Top Banner** visual styles & dismissible top banner, Touch Control Deck Editor (`★ Favorites`, Duplicate, Move to Tab, multi-step macros), strict CSV/input/URL/header hardening, and **Diagnostics & Support ZIP** (`Settings → Diagnostics`).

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
dotnet run --project HUDnopy.csproj
```

For a release build and automated regression tests:
```powershell
dotnet build HUDnopy.csproj -c Release
dotnet run --project HUDnopy.Tests/HUDnopy.Tests.csproj -c Release
```

---

## Project Structure

```text
HUDnopy/
├── Directory.Build.props            # Single source of truth for version, copyright, license & assembly metadata
├── HUDnopy.slnx                     # Solution coordinating HUDnopy.Core, HUDnopy Desktop & HUDnopy.Tests
├── HUDnopy.csproj                   # Desktop WPF application host (App.xaml, MainWindow.xaml & UI/)
├── HUDnopy.Core/                    # Headless .NET 10 core library (0 WPF/WinForms dependencies)
│   ├── Audio/                       # Default alert sound library metadata (alert-sound-library.json)
│   ├── Localization/                # Strongly-typed FrozenDictionary translation catalogs & parity validators
│   ├── Models/                      # Domain models (ShipState, Exploration, Operations, ModuleDisplayCatalog, AppConfig)
│   ├── Resources/Languages/         # 6-language JSON packs (en-GB default, es-ES, fr-FR, de-DE, ru-RU, pt-BR)
│   └── Services/
│       ├── AiCopilot/               # Modular COVAS collaborators (IAiProviderClient, HttpAiProviderClient, SentenceStreamSpeaker, AiTextUtilities, AiPromptBuilder, AiQueryExecutor, AiConfigProposalManager) & Actions partial
│       ├── Alerts/                  # Modular AlertService rule partials (TelemetryRules, JournalRules, JournalFactories)
│       ├── CommunitySync/           # EDDN, EDSM (sync + read queries), and Inara HTTP clients + helpers
│       ├── Integrations/            # Opt-in external integrations (Discord, EliteBGS, Ardent, EDAstro/Canonn)
│       ├── Telemetry/               # Pure in-memory TelemetryStateEngine + EliteFileWatcherService I/O shell partials
│       ├── WebServer/               # Modular WebServerService partials (Security, Endpoints, Snapshot)
│       └── *.cs                     # Alerts/Sync facades, Audio (NAudio 3.3), Piper TTS, Diagnostics, cAPI, Spansh, Web Server & Core Ports
├── MainWindow.xaml(.cs)             # Slim Desktop WPF shell (hosts Dashboard, Cockpit, Operations, Deck, StatusBar & Overlays)
├── UI/
│   ├── Controls/                    # Reusable WPF controls, DetailGrid attached semantics, attached localization & InputConstraint
│   ├── Converters/                  # WPF DataGrid IValueConverter adapters backed by Core localization catalogs
│   ├── Themes/                      # Shared WPF style dictionaries (SettingsStyles.xaml)
│   ├── Views/                       # Modular IHudView UserControls (lazy SettingsView + eager Navigation, Inventory, Activity views)
│   └── MainWindow.*.cs & Wpf*.cs    # Modular MainWindow partials + Desktop theme/QR/screen-capture adapters
├── HUDnopy.Tests/                   # Zero-dependency CI runner + domain Suites/*.cs modules (48 suites, --filter, JUnit XML)
├── Web/                             # Modular ES-Module HTTPS Web HUD & PWA (index.html, styles.css, app.js, js/*.js, manifest.json, sw.js, icon.svg)
├── installer/                       # Inno Setup 6 Windows x64 per-user installer script (HUDnopy.iss)
├── docs/                            # Modular GitHub Pages site (index.html, styles.css, i18n.js, app.js) & OAuth callback relay
└── wiki/                            # Full technical and user documentation (GitHub Wiki source)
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
- **[Wiki Home](wiki/Home.md)** — `v0.6.0` highlights, Desktop ↔ Web parity matrix & index
- **[Installation & Setup](wiki/Installation-and-Setup.md)** — Installer/Portable/Source builds (**48 suites**), First-Run Wizard, `%LocalAppData%` fallback, 7 HUD Theme Presets, and XML/EDHM import
- **[Cockpit UI & Navigation Guide](wiki/Cockpit-UI-Guide.md)** — Guided tour of all 7 operational views (28 sub-sections), 14 Header Modules, Universal Touch Detail Inspector, Click-Through Overlay (`Ctrl+Alt+O`), and 10 Settings tabs (44 accordions)

### Flight, Exploration & Operations
- **[Flight, Combat & Docking](wiki/Flight-Combat-and-Docking.md)** — Ship systems, 45-pad Starport Locator, EDSY/Coriolis export, Combat & Massacres, On-Foot telemetry, Surface Compass, and safe Journal CSV/Expedition exports
- **[Exploration, 2D Map & Exobiology](wiki/Exploration-Map-and-Exobiology.md)** — Interactive 2D System Map, 2D Exobiology Sample Radar, all 21 genera (`100–1000 m`), anomaly detectors, and Universal Cartographics formulas
- **[Operations, Inventory & Fleet Carrier](wiki/Operations-Inventory-and-Carrier.md)** — Missions, Mining, Colonisation, Cargo/Market, 11 curated Engineering Wishlist blueprints, and Fleet Carrier Tritium calculator
- **[Spansh, GalNet & Galpedia](wiki/Spansh-GalNet-and-Galpedia.md)** — All 7 Spansh route modes, CSV import, Deep Search + EDAstro DSSA, Trade/Mining/Colonisation search, GalNet News, and Galpedia

### Voice, Audio, Alerts & Controls
- **[Alerts System (69 Native Alerts)](wiki/Alerts-System.md)** — Complete 69-alert catalog across 7 groups, Popup vs Top Banner visual routing, 7 presets, 8 thresholds, and 15 built-in sound profiles
- **[Audio Mixer & Cockpit Radio](wiki/Audio-Mixer-and-Cockpit-Radio.md)** — 4-channel WASAPI mixer, Voice DSP, 21 Subspace Radio stations (`101.4–169.4 MHz`), 24-band FFT spectrum, and Web browser audio mirror
- **[COVAS AI Copilot & Voice Pipeline](wiki/COVAS-AI-and-Voice.md)** — Ollama/Gemini/OpenAI setup, WhatsApp chat bubbles, Level 3 Config Auditor (36 whitelisted keys), 11 instant queries, 47 `[[QUERY]]`, 45 `[[ACTION]]`, Whisper STT (`tiny`/`base`), and 11 Piper Neural TTS voices
- **[Keybindings, Macros & Control Deck](wiki/Keybindings-and-Control-Deck.md)** — Scoped Odyssey `.binds` parsing, DirectInput Set-1 scan codes, Touch Control Deck Editor (`★ Favorites`, 4 auto-contexts, 5 Radio actions), built-in macros, and recursive hands-free safety

### Web HUD, Integrations & Reference
- **[Web HUD, PWA & Network Security](wiki/Web-HUD-and-Security.md)** — Installable PWA (`hudnopy-shell-v0.6.0`), Fullscreen/Wake Lock/Haptics, access modes, Connected Devices & IP Blocklist, QR pairing, and HTTP/WS/CSRF hardening
- **[Frontier cAPI & 10 Opt-In Integrations](wiki/Frontier-cAPI-and-Integrations.md)** — OAuth 2.0 + PKCE + DPAPI tokens, EDDN (14 schemas), EDSM/Inara, Spansh, EDCD BGS Tick (`tick.edcd.io`) & EliteBGS, Ardent, EDAstro/Canonn, Discord, and Galpedia
- **[Diagnostics & Troubleshooting](wiki/Diagnostics-and-Troubleshooting.md)** — 3 Diagnostics accordions, secret redaction rules, Support ZIP, Crash Dialog, and common fixes
- **[Architecture, Security & Testing](wiki/Architecture-and-Testing.md)** — Modular layout (`HUDnopy.Core` + Desktop), concurrency/immutable snapshots, deterministic shutdown order, DPAPI model, and 48 CI test suites

---

## License & Disclaimer

HUDnopy is free software licensed under **GPL-3.0-only** — see [LICENSE](LICENSE) for full terms.

*Elite Dangerous* is a registered trademark of Frontier Developments plc. HUDnopy is an independent community project and is not affiliated with or endorsed by Frontier Developments.
