<div align="center">

<img src="https://raw.githubusercontent.com/AlonsoLP/HUDnopy/main/HUDnopy.png" alt="HUDnopy Logo" width="108" />

# HUDnopy Documentation

[![.NET 10 Win + Linux + Web MFD](https://img.shields.io/badge/.NET%2010-Win%20%2B%20Linux%20%2B%20Web%20MFD-512BD4)](Architecture-and-Testing.md)
[![Languages](https://img.shields.io/badge/Languages-6%20(100%25%20Parity)-brightgreen)](Installation-and-Setup.md)
[![Alerts](https://img.shields.io/badge/Native%20Alerts-82-FF7100)](Alerts-System.md)
[![CI Suites](https://img.shields.io/badge/CI%20Suites-87%20Passing-00E676)](Architecture-and-Testing.md)
[![License](https://img.shields.io/badge/License-GPL--3.0--only-orange)](https://github.com/AlonsoLP/HUDnopy/blob/main/LICENSE)

**[🌐 Website](https://alonsolp.github.io/HUDnopy/)** · **[⭐ GitHub Repo](https://github.com/AlonsoLP/HUDnopy)** · **[⬇ Latest Release](https://github.com/AlonsoLP/HUDnopy/releases/latest)** · **[🐛 Report a Bug](https://github.com/AlonsoLP/HUDnopy/issues)**

</div>

---

HUDnopy is an open-source, local-first companion application for **Elite Dangerous** built on a pure cross-platform **`.NET 10`** core powering a native **Windows WPF** desktop HUD, a **Linux x64 / SteamOS Proton headless server** (`HUDnopy.Headless`), an embedded **ASP.NET Core Kestrel HTTPS + WebSocket** responsive Web MFD & installable PWA, an **embedded SQLite WAL/FTS5** storage engine, an opt-in **local MCP server** (`POST /mcp`), a streaming multi-provider AI Copilot (**COVAS**), and verified **6-language localization** (`en-GB`, `es-ES`, `fr-FR`, `de-DE`, `ru-RU`, `pt-BR`).

> [!TIP]
> **New to HUDnopy?** Start with **[Installation & Setup](Installation-and-Setup.md)** for the First-Run Wizard and theme setup, then browse **[Cockpit UI & Navigation Guide](Cockpit-UI-Guide.md)** for an overview of all 7 operational views and Visual Layout Editors.

---

## Core Capabilities Overview

- **Live Telemetry, Privacy & Visual Customization:** **7 operational views (29 sub-sections)** + **10 Desktop Settings sub-tabs (51 accordions + 7 dynamic alert groups)**, customizable Dashboard KPI cards (**8** editable on Desktop / **10** on Web, **7** tappable in Touch Detail Inspector) with native drag-and-drop **Visual Panel Layout Editors** (Desktop WPF & Web MFD with 1-click `Copy PC`), **14 Header Telemetry Modules**, **Universal Touch Detail Inspector** (`118` labels), **1-click Streamer Privacy Mode** (`Global` / `OBS-only`), **Cockpit Red Shift Automatic Night Mode**, **5 Accessibility Palettes**, and **strict Multi-CMDR (`FID`) Isolation** across **16** `ICommanderScopedService` stores.
- **Exploration, Orrery 2D, 3D Route Projector, Codex & Lore:** Spansh L1/L2 GZip LRU multi-system & search caches, opt-in local `factions.json.gz` index (+ **EliteBGS fallback**), concentric **2D Orrery** (7 filter chips), **3D Route Projector**, **Boxel Survey**, **Anomaly & G5 HGE Predictor**, **Astrophotography Orbital Alignment & Eclipse Detector**, **Galactic Codex Completion Tracker** (42 regions), **Nearby Lore Radar** (34 Generation Ships, INRA bases & historic beacons), **Exobiology Visual Guide & Radar**, **8 Surface Tactical Site schematics**, **Buckyball Splits & Docking PB Timer**, **Jump Range Sandbox**, **Pad Size Guard**, **Planetary Glide Helper**, **Route Feeder**, **Discovery Cards PNG Generator**, **Career Trophies & 2D Milky Way Heatmap**, **Commander Logbook**, **Voice-to-Pin Field Notes**, and opt-in **Screenshot Manager**.
- **Combat, Survival, CQC, Powerplay 2.0 & E2EE Wingman Sync:** Zero-LLM **PIP Advisor**, **Anti-Xeno (AX) Tactical Assistant**, **Tactical Encounters & Watchlist** (`5,000` LRU + Massacre cross-match), **Combat Post-Mortem Report**, **Active-Play Notoriety Timer + Interstellar Factors**, **SLF Crew Tracker & Wage Auditor**, **AFK Guardian Mode**, **Dedicated CQC / Arena Tracker**, **Powerplay 2.0 Tactical**, opt-in **E2EE Wingman Sync** (`HKDF-SHA256` + `AES-256-GCM`), **Canopy Breach Protocol**, **Fuel Rats / Hull Seals** distress reports, and **Ground Conflict Zone (GCZ)** tracker.
- **Operations, Fleet Maintenance, Engineering & Trade:** **Stored Modules Optimizer** (200-slot cap & duplicates), **Ship Structural Integrity Tracker + 0% Paintjob Trophy Guard**, **Bulk Sales Tax Warning** (`>25%`/`>50%` demand), **Station Quick-Flip Bargains**, **Passenger & Tourism Advisor**, **Asteroid Respawn Tracker** (`2h`/`6d`), **Synthesis Advisor** (18 recipes), **Engineers & Tech Brokers Unlock Roadmap**, **Multi-Hop Engineering Shopping Trip** (2-opt TSP), **Outfitting Build Comparator**, **Ship Autonomy, At-Risk Capital Counter & Rebuy Auditor**, **Aviation Checklists**, **Mining Prospector**, **Session Profitability Ledger**, **Smuggling, Rare Goods Tracker & Nearby Rare Goods Finder (95 stations)**, **Odyssey Bartender Safe-Sell**, **Colonisation + Raven Colonial**, **Community Goals**, and **Fleet Carrier Upkeep Forecaster & Arbitrage Monitor**.
- **COVAS AI, Local MCP, Audio, Alerts & Cross-Platform Extensibility:** Streaming **Ollama / Gemini / OpenAI** COVAS with token optimization, **5 ship-role + per-ship COVAS Profiles**, **New Commander Cadet Tutor**, **Local Chat Translator & Comms Quick-Reply**, **Mission Board & Pioneer G2/G3 Vision**, **Level 3 Config Auditor** (36 whitelisted keys), opt-in **Local MCP Server (`POST /mcp`, 9 tools, 3 resources)**, **Embedded SQLite WAL/FTS5** (`hudnopy-history.db`, `spansh-cache.db`, `JournalIndexStore`), **Per-Host HTTP Circuit Breaker**, **82 native alerts** (7 groups, `82/82` Auto audio rules), **14-voice Piper Neural TTS daemon** (Windows & Linux), **In-process `Whisper.net` STT** (3 models, 6-language prompts, vocal-band VAD), **21-station Cockpit Radio** (`ffmpeg` pipe on Linux), **Bass Shaker Haptics**, **4-channel Audio Mixer** (Windows WASAPI / Linux PulseAudio & PipeWire), **Web MFD offline voice & TTS mirror**, **Stream Deck Hardware API & LED UDP Bridge**, **OBS/VR Overlays**, **OpenTrack 6-DOF**, **Monthly Journal ZIP Auto-Archiver** (transparent `.zip` reading), **Flight Recorder & Offline Replay**, **Declarative Plugins**, **Portable Profile Bundles**, **`.binds` Vault & Game Launcher**, **Calibrated Game HUD XML Sync**, **Velopack Binary Delta Auto-Updater**, **Linux x64 / SteamOS Proton Headless host** (`/dev/uinput`), and **87 automated CI regression test suites**.

---

## Feature Parity Matrix (Desktop vs. Web HUD)

| Feature Area | Exact Location | Desktop WPF | Web HUD / PWA |
| --- | --- | :---: | :---: |
| **Live Header Bar (14 Modules)** | Global top bar | ✅ | ✅ |
| **Dashboard (Customizable KPI Cards, 45-Pad Locator & At-Risk Capital)** | **Dashboard** (`summary`) | ✅ | ✅ |
| **Visual Panel Layout Editor** *(Drag & Drop, Presets, Hide/Restore, `Copy PC`)* | Global top header (`BtnDesktopLayoutEditor` / `#btnWebLayoutEditor`) | ✅ | ✅ |
| **Streamer Privacy Mode** *(`Global` / `OBS-only`, 5 toggles)* | Global header + **Settings → Web Server** | ✅ | ✅ |
| **Cockpit Red Shift Automatic Night Mode** *(`Off` / `On` / `Auto`)* | Global header + **Settings → Theme** | ✅ | ✅ |
| **Ship Status, Systems, Modules (EDSY/Coriolis), On-Foot & Combat** *(Post-Mortem, Notoriety, SLF Crew, AFK Guardian, CQC, AX, Canopy, Rescue, GCZ, Powerplay, Wing)* | **Flight** (`5` sub-sections) | ✅ | ✅ |
| **Current System, Galpedia, Route** *(Spansh, Feeder, Buckyball, Jump Sandbox, Pad Guard)*, **Exploration** *(2D Map/Orrery, 3D Route, Astrophotography, Codex 42 Regions, Lore Radar)*, **Surface, Fleet Carrier & Spansh Services** | **Navigation** (`6` sub-sections) | ✅ | ✅ |
| **Missions, Passengers Advisor, Mining Prospector & Asteroid Respawns, Colonisation** | **Operations** (`4` sub-sections) | ✅ | ✅ |
| **Cargo** *(Bulk Sales Tax, Smuggling, Rares & Nearby Rare Goods Finder)*, **Materials** *(Synthesis & Cheatsheet)*, **Engineers** *(Wishlist, Unlock Roadmap, Shopping Trip)*, **Backpack, Market** *(Quick-Flip, Ardent, Spansh Trade)*, **Outfitting** *(Stored Modules Optimizer, Comparator, Integrity/Paint Guard, Rebuy)*, **Shipyard** | **Inventory** (`7` sub-sections) | ✅ | ✅ |
| **Activity** *(COVAS + Cadet Tutor, Comms Hub & Translator, GalNet, Cockpit Radio, Milestones + Discovery Cards, Journal & Trophies, Commander Logbook, Profile + Multi-CMDR FID)* | **Activity** (`7` sub-sections) | ✅ | ✅ |
| **Touch Control Deck** (`★ Favorites` + `6` Auto-Contexts + Manual) | **Controls** (`controls`) | ✅ | ✅ |
| **Universal Touch Detail Inspector** + Inline `🤖 Ask COVAS` | Any KPI card / Header / Row / Status bar | ✅ | ✅ |
| **COVAS Level 3 Floating Popup** + Voice Confirm | Global top-center across all views | ✅ | ✅ |
| **E2EE Wingman Sync** (`AES-256-GCM`, Host `/ws/wing` / Relay) | **Flight → Combat** (`Wing`) | ✅ | ✅ |
| **Process & Network Health Mini-Strip** *(Opt-in)* | Global footer status bar | ✅ | ✅ |
| **Accessibility Palettes (`5` Okabe-Ito / High-Contrast modes)** | **Settings → Theme** → synced globally | ✅ | ✅ |
| **Local MCP Server** *(Opt-in loopback JSON-RPC 2.0 `POST /mcp`, 9 tools, 3 resources)* | **Settings → Integrations / AI** or `--mcp` on Linux Headless | ✅ *(Host endpoint)* | ✅ *(Served by Host)* |
| **OBS Browser Source Overlay** (`/obs-overlay`, loopback read-only) | Served by Host → OBS Studio | ❌ *(Browser source)* | ✅ *(Opt-in route)* |
| **Settings** *(incl. Monthly Journal ZIP Auto-Archiver, DPAPI Secrets, Audio/Haptics/Wing, Alerts, Deck Editor, Diagnostics, About)* | **Settings** (`10` sub-tabs, `51` accordions + `7` alert groups) | ✅ | ❌ *(Host-only security)* |

---

## Documentation Index

### Getting Started
- **[Installation & Setup](Installation-and-Setup.md)** — Requirements, Windows/Linux Headless/Source builds (**87 suites**), SQLite & storage layout, First-Run Wizard, **7 HUD Theme Presets + 5 Accessibility Palettes + Cockpit Red Shift**, **4 XML/EDHM import paths**, fluid font scale, `InputConstraint`, Multi-CMDR (`FID`) isolation, and holographic **About + Auto-Updater**.
- **[Cockpit UI & Navigation Guide](Cockpit-UI-Guide.md)** — Guided tour of all **7 operational views (29 sub-sections)**, **Customizable Dashboard KPI cards & Visual Layout Editors**, **14 Header Telemetry Modules**, **Streamer Privacy Mode**, **Universal Touch Detail Inspector (`118` labels)**, **Click-Through Tactical Overlay + VR Solo-Overlay (`Ctrl+Alt+O`)**, and **10 Settings sub-tabs (51 accordions + 7 alert groups)**.

### Flight, Exploration & Operations
- **[Flight, Combat & Docking](Flight-Combat-and-Docking.md)** — Ship systems, **45-pad Locator**, **EDSY/Coriolis** export, **PIP Advisor**, **Combat Post-Mortem**, **Active-Play Notoriety Timer**, **SLF Crew Auditor**, **AFK Guardian**, **CQC / Arena Tracker**, **Local Chat Translator & Quick-Reply**, **Powerplay 2.0**, **E2EE Wingman Sync**, **Anti-Xeno**, **Canopy Breach**, **Emergency Rescue**, **Ground CZ**, and **Journal / Analytics + Trophy Heatmap**.
- **[Exploration, 2D Map & Exobiology](Exploration-Map-and-Exobiology.md)** — **2D Orbital Map + Concentric Orrery**, **3D Route Projector**, **Astrophotography Orbital Alignments**, **Galactic Codex Tracker (42 Regions)**, **Nearby Lore Radar**, **Buckyball Splits & Docking PB Timer**, **Jump Range Sandbox**, **Pad Size Guard**, **Discovery Cards PNG Generator**, **Anomaly & HGE Predictor**, **Boxel Survey**, **Exobiology Visual Guide & Radar**, **Planetary Glide Helper**, **Route Feeder**, **Screenshot Manager**, **Commander Logbook**, and **Voice-to-Pin Field Notes**.
- **[Operations, Inventory & Fleet Carrier](Operations-Inventory-and-Carrier.md)** — Missions, **Passenger & Tourism Advisor**, **Mining Prospector & Asteroid Respawn Tracker**, **Bulk Sales Tax Warning & Station Quick-Flip**, **Stored Modules Optimizer**, **Ship Structural Integrity & 0% Paintjob Guard**, **Synthesis Advisor**, **Engineers & Tech Brokers Unlock Roadmap**, **At-Risk Capital Counter**, **Session Ledger**, **Aviation Checklists**, Colonisation + **Raven Colonial**, **Odyssey Bartender Safe-Sell**, **Outfitting Comparator**, **Shopping Trip**, and **Fleet Carrier Manager**.
- **[Spansh, GalNet & Galpedia](Spansh-GalNet-and-Galpedia.md)** — **7 Spansh Route Plotters**, **L1/L2 GZip LRU Cache + opt-in `factions.json.gz` index**, CSV Import, Nearest Services, LYR `-15%`, Deep Search + **EDAstro DSSA**, Trade, **GalNet + Voice Player**, and **Galpedia**.

### Voice, Audio, Alerts & Controls
- **[Alerts System (82 Native Alerts)](Alerts-System.md)** — Complete catalog of all **82 native alerts across 7 groups**, default **Popup vs Banner** routing, **15 dismissible condition alerts**, **7 presets**, thresholds, and **15 built-in sound profiles**.
- **[Audio Mixer & Cockpit Radio](Audio-Mixer-and-Cockpit-Radio.md)** — **4-Channel WASAPI Mixer**, Voice DSP, Roger Beep, **Bass Shaker Haptics**, **Acoustic Soundboard**, and **Subspace Cockpit Radio** (**21 stations `101.4–169.4 MHz`**, 3 DSP filters, 24-band FFT, ducking, Sleep Timer, browser mirror).
- **[COVAS AI Copilot & Voice Pipeline](COVAS-AI-and-Voice.md)** — Ollama/Gemini/OpenAI setup, WhatsApp bubbles, **18-band mic equalizer**, **Cadet Tutor Mode**, zero-LLM telemetry queries, **48 `[[QUERY]]`**, **46 `[[ACTION]]`**, **Ship COVAS Profiles**, **Approach Briefing**, **Mission Board & Pioneer Vision**, **Level 3 Auditor (36 keys)**, **In-process `Whisper.net` (`tiny`/`base`/`small`)**, and **14 Piper Neural TTS voices**.
- **[Keybindings, Macros & Control Deck](Keybindings-and-Control-Deck.md)** — `.binds` Vault & Game Launcher, multi-preset scope isolation, DirectInput Set-1 scan codes, **Deck Editor (`512 KB` import, `6` Auto-Contexts, `5` Radio actions)**, **`7` built-in macros**, **Visual Timed Macros**, **Stream Deck / LED UDP Hardware Bridge**, **OpenTrack Head Tracking**, and **5 `DangerousHandsFreeBindings`**.

### Web HUD, Integrations & Reference
- **[Web HUD, PWA & Network Security](Web-HUD-and-Security.md)** — Access modes (`local`/`code`/`vpn`), **19 acyclic ES modules**, installable PWA (`hudnopy-shell-v2` + PNG icons), **Visual Panel Layout Editor**, **Cockpit Red Shift**, **Streamer Privacy Mode**, **OBS Browser Source Overlay**, **Stream Deck Hardware API**, **Connected Devices & IP Blocklist**, QR pairing, CSP/CSRF headers, and REST API reference.
- **[Frontier cAPI & Opt-In Integrations](Frontier-cAPI-and-Integrations.md)** — OAuth 2.0 + PKCE + DPAPI tokens, **EDDN** (14 schemas), **EDSM**, **Inara**, **Spansh**, **EDCD BGS Tick + EliteBGS v5 Post-Tick Watchlist**, **Ardent**, **EDAstro DSSA & Canonn**, **Raven Colonial**, **Mobile Push (ntfy / Telegram)**, **Discord**, and **Galpedia**.
- **[Diagnostics & Troubleshooting](Diagnostics-and-Troubleshooting.md)** — **Settings → Diagnostics** (**8 accordions** incl. **Monthly Journal ZIP Auto-Archiver**), **Portable Profile Bundle**, **Flight Recorder (`.hudrec.gz`)**, **Declarative Plugins**, **Process/Network Health Monitor**, `ExternalFailure` logging, Support ZIP, Crash Dialog, and troubleshooting.
- **[Architecture, Security & Testing](Architecture-and-Testing.md)** — 7-project modular codebase map (`Core`, `Platform.{Windows,Linux}`, `Headless`, `OpenDeckBridge`, `Desktop`, `Tests`), SQLite WAL/FTS5, Local MCP Server, concurrency/immutable snapshots, deterministic shutdown order, DPAPI / AES-256-GCM security model, and **87 automated CI test suites**.

---

Next: **[Installation & Setup →](Installation-and-Setup.md)**
