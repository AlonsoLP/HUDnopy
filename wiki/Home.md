# HUDnopy Documentation

> **Current Version:** `v0.8.0` — **Tactical & Exploration Suite, Stream Deck/OBS/VR, Multi-CMDR & 10-Block Hardening.**
> Verified against the full codebase: **7 operational views (29 sub-sections)** + **10 Desktop Settings sub-tabs (57 accordions)**, **14 Header Telemetry Modules**, **Universal Touch Detail Inspector** (`118` labels), **79 native alerts** in 7 collapsible groups (`79/79` mapped in Auto audio rules), **21-station Subspace Cockpit Radio**, **14-voice Piper Neural TTS daemon**, **Offline Whisper STT (`tiny`/`base`)**, **36 whitelisted COVAS Level 3 config keys**, **21 Exobiology genera (`100–1000 m`)**, **8 offline Surface Tactical Site schematics**, **7 Spansh route modes** + opt-in `factions.json.gz` index, **11 Engineering Wishlist blueprints**, **12 opt-in community integrations (+ Frontier cAPI)**, **Windows DPAPI encryption**, and **68 automated CI regression test suites**.

HUDnopy is an open-source, local-first Windows companion application for **Elite Dangerous** featuring a native **.NET 10 / WPF** desktop telemetry HUD, an embedded **ASP.NET Core Kestrel HTTPS + WebSocket** responsive Web MFD & PWA for tablets/second monitors, a streaming multi-provider AI Copilot (**COVAS**), and verified **6-language localization** (`en-GB`, `es-ES`, `fr-FR`, `de-DE`, `ru-RU`, `pt-BR`).

---

## Highlights in v0.8.0

- **Exploration, Orrery 2D, 3D Route Projector & Surface Operations:** Spansh L1/L2 GZip LRU multi-system & search caches, opt-in local `factions.json.gz` index (+ automatic **EliteBGS fallback**), concentric **2D Orrery** with 7 filter chips, **Interactive 3D Route Projector**, **Boxel Survey**, **Anomaly & G5 HGE Predictor**, **Exobiology Visual Guide** (+ `+15 m` radius re-entry warning), **8 interactive Guardian/Ancient Ruins/Odyssey Surface Site schematics**, **Planetary Glide Helper & Voice Bearing**, persistent **Route Feeder**, **Career Trophies & 2D Milky Way Heatmap**, **Commander Logbook**, **Voice-to-Pin Field Notes**, and opt-in **Screenshot Manager**.
- **Combat, Survival, Powerplay 2.0 & E2EE Wingman Sync:** Zero-LLM **PIP Advisor** (4 tactical rules + 6 presets), **Anti-Xeno (AX) Tactical Assistant** (7 Thargoid variants + caustic/EMP surge alerts), **Tactical Encounters & Watchlist** (`5,000` LRU + Massacre cross-match), **Powerplay 2.0 Tactical** cycle planner, opt-in **E2EE Wingman Sync** (`HKDF-SHA256` + `AES-256-GCM`, Host/Relay, TLS pinning), **Canopy Breach Protocol** (O₂ timer, synthesis & nearest Spansh repair dock), **Fuel Rats / Hull Seals** distress reports, **Ground Conflict Zone (GCZ)** tracker, and **EliteBGS Post-Tick Delta Watchlist**.
- **Operations, Engineering, Fleet Carrier & Odyssey:** **Multi-Hop Engineering Shopping Trip** (2-opt TSP + Spansh traders), offline **Outfitting Build Comparator** (EDSY/Coriolis), **Ship Fuel Autonomy & Rebuy Auditor**, **Aviation Pre-Flight Checklists** (4 profiles, 10 auto-checks), **Mining Prospector** thresholds & core allowlist, **Session Profitability Ledger** (7 activities, 30 archives), **Smuggling Protocol & Rare Goods 160 Ly Route Planner**, **Odyssey Bartender Safe-Sell** (`SAFE SELL`/`UNLOCK`/`WISHLIST`/`ENG`) + **Material Farming Cheatsheet**, **Community Goals** percentile tracking, Colonisation live stock + **Raven Colonial**, and **Fleet Carrier Upkeep Forecaster & Arbitrage Monitor**.
- **COVAS Token Optimization, Ship Profiles, Vision & Multi-CMDR:** Pruned integration prompts + >20 zero-LLM query categories (`TxtAiSavingsBadge` / `#webAiSavingsBadge`), **5 ship-role + per-ship COVAS Profiles** across **14 Piper voices**, zero-token **Approach Briefings**, Subspace Comms DSP, **Mission Board & Odyssey Pioneer G2/G3 Screen Vision**, **GalNet Voice Playlist**, **Acoustic Soundboard** (5 edge cues), **Visual Timed Macros**, and strict **Multi-CMDR (`FID`) Isolation**.
- **VR/OBS Overlays, Hardware APIs, Accessibility & Open Architecture:** Opt-in **OBS Browser Source Overlay** (`/obs-overlay`), **VR Solo-Overlay mode** (`OverlayHideMainWindow`, `OverlayVrCaptureMode`), **Bass Shaker Haptics** (`22–58 Hz` secondary WASAPI), **Stream Deck Hardware API** (`/api/hardware/*`, 9 `144×144` SVG icons, `/ws/hardware`) & **LED UDP Bridge**, **OpenTrack 6-DOF Head Tracking** auto-dimming, **5 Accessibility Palettes**, opt-in **Mobile Push (ntfy / Telegram)**, **Flight Recorder & Offline Replay** (`.hudrec.gz` zero-egress), **Declarative Plugins (`*.plugin.json`)**, **Portable Profile Bundles**, **`.binds` Vault & Game Launcher**, **Calibrated Game HUD XML Sync**, **Process/Network Health Monitor**, and **1-Click Verified Auto-Updater (`PE MZ` + SHA-256)**.
- **Architecture & 10-Block Full-Stack Hardening (68 CI Suites):** Clean `HUDnopy.Core` + `HUDnopy.Desktop` + 13 acyclic Web ES modules (`hudnopy-shell-v1`), simplified Settings → Integrations cards with anti-spam cooldowns, EDAstro `edsmPOI.csv` migration, `50–200%` fluid desktop zoom persistence, Windows DPAPI protection, CWE-1236 CSV neutralization, and **68 isolated CI regression suites**.

---

## Feature Parity Matrix (Desktop vs. Web HUD)

| Feature Area | Exact Location | Desktop WPF | Web HUD / PWA |
| --- | --- | :---: | :---: |
| **Live Header Bar (14 Modules)** | Global top bar | ✅ | ✅ |
| **Dashboard (7 KPI Cards & 45-Pad Locator)** | **Dashboard** (`summary`) | ✅ | ✅ |
| **Ship Status, Systems, Modules (EDSY/Coriolis), On-Foot, Combat & Massacres** | **Flight** (`5` sub-sections) | ✅ | ✅ |
| **Current System, Galpedia, Route + Spansh 7-Mode Plotter, 2D Map, Exobiology Radar, Surface Compass, Fleet Carrier & Spansh Searches** | **Navigation** (`6` sub-sections) | ✅ | ✅ |
| **Missions, Passengers, Mining Prospector + Pristine Rings, Colonisation + Suppliers** | **Operations** (`4` sub-sections) | ✅ | ✅ |
| **Cargo, Materials, Engineers & Wishlist, Backpack/Locker, Market (+ Ardent & Spansh Trade), Outfitting, Shipyard (+ EDSM Fallback)** | **Inventory** (`7` sub-sections) | ✅ | ✅ |
| **Activity** (`7` sub-sections: COVAS AI Copilot, GalNet (+ Voice Player), Cockpit Radio, Exploration Milestones, Journal (& Expedition Analytics), **Commander Logbook**, Commander Profile) | **Activity** (`7` sub-sections) | ✅ | ✅ |
| **Touch Control Deck** (`★ Favorites` + `6` Auto-Contexts: `combat`, `srv`, `onfoot`, `landing`, `mining`, `exploration` + Manual) | **Controls** (`controls`) | ✅ | ✅ |
| **Universal Touch Detail Inspector** + Inline `🤖 Ask COVAS` | Any KPI card / Header / Row / Status bar | ✅ | ✅ |
| **COVAS Level 3 Floating Popup** + Voice Confirm | Global top-center across all views | ✅ | ✅ |
| **E2EE Wingman Sync** (`AES-256-GCM`, Host `/ws/wing` / Relay) | **Flight → Combat** (`Wing`) | ✅ | ✅ |
| **Process & Network Health Mini-Strip** *(Opt-in)* | Global footer status bar | ✅ | ✅ |
| **Accessibility Palettes (`5` Okabe-Ito / High-Contrast modes)** | **Settings → Theme** → synced globally | ✅ | ✅ |
| **OBS Browser Source Overlay** (`/obs-overlay`, loopback read-only) | Served by Host → OBS Studio | ❌ *(Browser source)* | ✅ *(Opt-in route)* |
| **Settings** (Themes & Palettes, Paths/.binds Vault, Web/OBS, Integrations + Push/Raven, AI/Vision, Audio/Haptics/Wing, Alerts/Anomalies, Deck Editor, Diagnostics/Recorder/Plugins, About/Updater) | **Settings** (`10` sub-tabs, `57` accordions) | ✅ | ❌ *(Host-only security)* |

---

## Documentation Index

### Getting Started
- **[Installation & Setup](Installation-and-Setup.md)** — Requirements, Installer/Portable/Source builds (**68 suites**), `%LocalAppData%` fallback & v0.8.0 storage folders, First-Run Wizard, **7 HUD Theme Presets + 5 Accessibility Palettes**, **4 XML/EDHM import paths**, fluid font scale, `InputConstraint`, and holographic **About + Auto-Updater**.
- **[Cockpit UI & Navigation Guide](Cockpit-UI-Guide.md)** — Complete guided tour of all **7 operational views (29 sub-sections)**, all **7 Dashboard KPI cards**, all **14 Header Telemetry Modules**, the **Universal Touch Detail Inspector (`118` labels)**, **Click-Through Tactical Overlay + VR Solo-Overlay (`Ctrl+Alt+O`)**, and the **10 Settings sub-tabs (57 accordions)**.

### Flight, Exploration & Operations
- **[Flight, Combat & Docking](Flight-Combat-and-Docking.md)** — Ship systems, **45-pad Locator**, **EDSY/Coriolis** export, **PIP Advisor**, **Powerplay 2.0**, **E2EE Wingman Sync**, **Anti-Xeno**, **Canopy Breach**, **Emergency Rescue**, **Ground CZ**, **Smuggling/Rares**, **Spherical Surface Compass**, and **Journal / Analytics + Trophy Heatmap**.
- **[Exploration, 2D Map & Exobiology](Exploration-Map-and-Exobiology.md)** — **2D Orbital Map + Concentric Orrery**, **3D Route Projector**, **Anomaly & HGE Predictor**, **Boxel Survey**, **Exobiology Visual Guide (`21` genera) & Radar**, **Planetary Glide Helper**, **Persistent Route Feeder**, **Screenshot Manager**, **Commander Logbook**, and **Voice-to-Pin Field Notes**.
- **[Operations, Inventory & Fleet Carrier](Operations-Inventory-and-Carrier.md)** — Missions, **Mining Prospector thresholds**, **Session Ledger**, **Aviation Checklists**, Colonisation + **Raven Colonial**, **Odyssey Bartender Safe-Sell**, **Outfitting Build Comparator**, **Fuel Autonomy & Rebuy Auditor**, **Multi-Hop Shopping Trip**, **11 Engineering Wishlist blueprints**, and **Fleet Carrier Manager (Upkeep Forecaster & Arbitrage)**.
- **[Spansh, GalNet & Galpedia](Spansh-GalNet-and-Galpedia.md)** — **7 Spansh Route Plotters**, **L1/L2 GZip LRU Cache + opt-in `factions.json.gz` index**, CSV Import, Nearest Services, LYR `-15%`, Deep Search + **EDAstro DSSA (`edsmPOI.csv`)**, Trade, **GalNet + Voice Player**, and **Galpedia**.

### Voice, Audio, Alerts & Controls
- **[Alerts System (79 Native Alerts)](Alerts-System.md)** — Complete catalog of all **79 native alerts across 7 groups**, default **Popup (65) vs Banner (14)** routing, **15 dismissible condition alerts**, **7 presets**, thresholds, and **15 built-in sound profiles**.
- **[Audio Mixer & Cockpit Radio](Audio-Mixer-and-Cockpit-Radio.md)** — **4-Channel WASAPI Mixer**, Voice DSP, Roger Beep, **Bass Shaker Haptics**, **Acoustic Soundboard**, and **Subspace Cockpit Radio** (**21 stations `101.4–169.4 MHz`**, 3 DSP filters, 24-band FFT, ducking, Sleep Timer, browser mirror).
- **[COVAS AI Copilot & Voice Pipeline](COVAS-AI-and-Voice.md)** — Ollama/Gemini/OpenAI setup, WhatsApp bubbles, **18-band mic equalizer**, **>20 zero-LLM telemetry categories**, **48 `[[QUERY]]`**, **46 `[[ACTION]]`**, **Ship COVAS Profiles**, **Approach Briefing**, **Mission Board & Pioneer Vision**, **Level 3 Auditor (36 keys)**, **Whisper (`tiny`/`base`)**, and **14 Piper Neural TTS voices**.
- **[Keybindings, Macros & Control Deck](Keybindings-and-Control-Deck.md)** — `.binds` Vault & Game Launcher, multi-preset scope isolation, DirectInput Set-1 scan codes, **Deck Editor (`512 KB` import, `6` Auto-Contexts, `5` Radio actions)**, **`7` built-in macros (`25,000 ms` delay cap)**, **Visual Timed Macros**, **Stream Deck / LED UDP Hardware Bridge**, **OpenTrack Head Tracking**, and **5 `DangerousHandsFreeBindings`**.

### Web HUD, Integrations & Reference
- **[Web HUD, PWA & Network Security](Web-HUD-and-Security.md)** — Access modes (`local`/`code`/`vpn`), **13 ES modules**, **OBS Browser Source Overlay**, **Stream Deck Hardware API**, **Connected Devices & IP Blocklist**, Installable PWA (`hudnopy-shell-v1`), QR pairing, HTTP/WS limits, CSP/CSRF headers, and `docs/callback.html`.
- **[Frontier cAPI & Opt-In Integrations](Frontier-cAPI-and-Integrations.md)** — OAuth 2.0 + PKCE + DPAPI tokens, **EDDN** (14 schemas), **EDSM**, **Inara**, **Spansh**, **EDCD BGS Tick + EliteBGS v5 Post-Tick Watchlist**, **Ardent**, **EDAstro DSSA & Canonn**, **Raven Colonial**, **Mobile Push (ntfy / Telegram)**, **Discord**, and **Galpedia**.
- **[Diagnostics & Troubleshooting](Diagnostics-and-Troubleshooting.md)** — **Settings → Diagnostics** (**7 accordions**), **Portable Profile Bundle**, **Flight Recorder (`.hudrec.gz`)**, **Declarative Plugins**, **Process/Network Health Monitor**, `ExternalFailure` logging, Support ZIP, Crash Dialog, and troubleshooting.
- **[Architecture, Security & Testing](Architecture-and-Testing.md)** — Two-project `HUDnopy.Core` + `HUDnopy.Desktop` codebase map, concurrency/immutable snapshots, deterministic shutdown order, DPAPI security model, and **68 automated CI test suites**.
