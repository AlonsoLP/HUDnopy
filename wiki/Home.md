# HUDnopy Documentation

> **Current Version:** `v0.7.0` — **Modular Core Architecture, .NET 10 Native Modernization & Full-Stack Hardening.**
> Verified against the full codebase: **7 operational views (28 sub-sections)** + **10 Desktop Settings sub-tabs (44 accordions)**, **14 Header Telemetry Modules**, **Universal Touch Detail Inspector**, **69 native alerts** in 7 collapsible groups, **21-station Subspace Cockpit Radio**, **11-voice Piper Neural TTS daemon**, **Offline Whisper STT (`tiny`/`base`)**, **36 whitelisted COVAS Level 3 config keys**, **21 Exobiology genera (`100–1000 m`)**, **7 Spansh route modes**, **11 Engineering Wishlist blueprints**, **10 opt-in community integrations**, **Windows DPAPI encryption**, and **50 automated CI regression test suites**.

HUDnopy is an open-source, local-first Windows companion application for **Elite Dangerous** featuring a native **.NET 10 / WPF** desktop telemetry HUD, an embedded **ASP.NET Core Kestrel HTTPS + WebSocket** responsive Web MFD & PWA for tablets/second monitors, a streaming multi-provider AI Copilot (**COVAS**), and verified **6-language localization** (`en-GB`, `es-ES`, `fr-FR`, `de-DE`, `ru-RU`, `pt-BR`).

---

## Highlights in v0.7.0

- **Two-Layer Modular Architecture & Zero WinForms:** Headless **`HUDnopy.Core`** library (`0` WPF/WinForms/`System.Drawing` references, `Directory.Build.props` single-source versioning, decoupled `CommunitySync/`, `Alerts/`, `TelemetryStateEngine`, `AiCopilot/`, and `WebServer/` collaborators), modular Desktop `IHudView` user controls with **lazy-loaded `SettingsView`** (~46.8% startup XAML reduction), and **9 acyclic Web HUD ES modules** under `Web/js/*.js` with strict `script-src 'self'` CSP (zero `'unsafe-inline'`).
- **.NET 10 Native Modernization & Win32 Adapters:** Native `SseParser` LLM streaming, `[LibraryImport]` P/Invoke, `CoreJsonContext` serialization, Win32 `WpfTrayIcon` (`Shell_NotifyIconW`), `NativeColorDialog` (`ChooseColorW`), `EnumDisplayMonitors` multi-monitor overlay validation, `SecretInputBox` masked API inputs, and single-instance `Mutex` + clean Inno Setup upgrades.

- **Universal Touch Detail Inspector & Tappable Cockpit:** Every Dashboard KPI card (all 7), Header Telemetry Module (all 14), DataGrid/Web table row, bottom status bar text, and External Services Health card opens the frameless `RowDetailOverlay` with horizontal swipe / `◀` / `▶` navigation, contextual 1-tap actions, inline **`🤖 Ask COVAS`**, and 117 localized popup labels (`DetailPopupTranslations`).
- **14 Compact Header Modules & Upgraded Circular Vitals:** Unified `44×44` circular `hullShield`, `fuel`, and `cargo` gauges plus vertical 3-column `SYS | ENG | WEP` power pips (`SYS/ENG/WEP` localized in all 6 languages), `jumps`, `target`, `missions`, `unsold`, galactic `utcClock`, and live `radio` — toggled from a collapsible `Essential / All / None` chip selector.
- **COVAS Level 3 Config Auditor, WhatsApp Chat Bubbles & Voice Ergonomics:** On-demand secret-free config auditing (`QueryAppConfigAudit`), floating FIFO confirmation popup across every tab (`1/N` queue, 120s TTL, `✓✓ Apply All`, zero-LLM 6-language voice confirm/dismiss across **36 whitelisted keys**), WhatsApp-style bubbles with double-tap copy, pinned 18-band live Goertzel microphone spectrum, **Hot-Plug Mic Auto-Disable**, **PTT Auto-Stop**, phonetic/Levenshtein fuzzy **Wake Word** + opt-in **Follow-Up Window (5–60 s)**, and `900 ms` **Barge-In** pre-buffer protection.
- **Unified Settings Redesign, Connected Devices & PWA Polish:** Holographic **Settings → About** (`24 FPS` animations auto-paused when hidden + `EnableUiVisualEffects` toggle), single-column touch typography (`12 / 12.5 / 14 pt`, `MinHeight="38"`+), exclusive persisted accordions per tab, **Per-Alert Exclusive Popup vs Top Banner** visual style + dismissible `×` banner, **Settings → Web Server** **Connected Devices & Session IP Blocklist** (with `1008` disconnect + `RevokeTokensForIp`), and tablet/mobile PWA **Fullscreen (`⛶`)**, smart **Screen Wake Lock (`☀`)**, **Haptic Feedback**, and `hudnopy-shell-v1` Service Worker.
- **Architecture Decoupling & Hardening (Blocks A–H + Phases 3–9, 50 CI Suites):** Multi-part Journal rollover, `±180°` antimeridian Exobiology sample projection, `InMainShip` alert gating, recursive hands-free macro safety, multi-preset `.binds` scope isolation, Windows DPAPI secret storage, RFC `Accept-Encoding q=0` compliance, CSV formula-injection neutralization (`CWE-1236`), headless **Suite #47 Core Architecture Isolation**, decoupled `CommunitySync/`, `Alerts/`, `TelemetryStateEngine`, and `AiCopilot/` verified offline in **Suite #48**, Desktop partials hardening in **Suite #49**, and localization/CI/installer/docs parity in **Suite #50**.

---

## Feature Parity Matrix (Desktop vs. Web HUD)

| Feature Area | Exact Location | Desktop WPF | Web HUD / PWA |
| --- | --- | :---: | :---: |
| **Live Header Bar (14 Modules)** | Global top bar | ✅ | ✅ |
| **Dashboard (7 KPI Cards & 45-Pad Locator)** | **Dashboard** (`summary`, `alerts-activity`) | ✅ | ✅ |
| **Ship Status, Systems, Modules (EDSY/Coriolis), On-Foot, Combat & Massacres** | **Flight** (`5` sub-sections) | ✅ | ✅ |
| **Current System, Galpedia, Route + Spansh 7-Mode Plotter, 2D Map, Exobiology Radar, Surface Compass, Fleet Carrier & Spansh Searches** | **Navigation** (`6` sub-sections) | ✅ | ✅ |
| **Missions, Passengers, Mining Prospector + Pristine Rings, Colonisation + Suppliers** | **Operations** (`4` sub-sections) | ✅ | ✅ |
| **Cargo, Materials, Engineers & Wishlist, Backpack/Locker, Market (+ Ardent & Spansh Trade), Outfitting, Shipyard (+ EDSM Fallback)** | **Inventory** (`7` sub-sections) | ✅ | ✅ |
| **COVAS AI Copilot, GalNet, Cockpit Radio, Exploration Milestones, Journal/Expedition Analytics, Commander Profile** | **Activity** (`6` sub-sections) | ✅ | ✅ |
| **Touch Control Deck** (`★ Favorites` + 4 Auto-Contexts: `combat`, `srv`, `onfoot`, `landing` + Manual) | **Controls** (`controls`) | ✅ | ✅ |
| **Universal Touch Detail Inspector** + Inline `🤖 Ask COVAS` | Any KPI card / Header / Row / Status bar | ✅ | ✅ |
| **COVAS Level 3 Floating Popup** + Voice Confirm | Global top-center across all views | ✅ | ✅ |
| **Settings** (Themes, Game Paths, Web Server, Integrations, AI, Audio/Radio, Alerts, Deck Editor, Diagnostics, About) | **Settings** (`10` sub-tabs, `44` accordions) | ✅ | ❌ *(Host-only security)* |

---

## Documentation Index

### Getting Started
- **[Installation & Setup](Installation-and-Setup.md)** — Requirements, Installer/Portable/Source builds (**50 suites**), `%LocalAppData%` fallback, First-Run Wizard, **7 exact HUD Theme Presets**, **4 XML/EDHM import paths**, fluid font scale, `InputConstraint`, and holographic **About**.
- **[Cockpit UI & Navigation Guide](Cockpit-UI-Guide.md)** — Complete guided tour of all **7 operational views (28 sub-sections)**, all **7 Dashboard KPI cards**, all **14 Header Telemetry Modules**, the **Universal Touch Detail Inspector**, **Click-Through Tactical Overlay (`Ctrl+Alt+O`)**, and the **10 Settings sub-tabs (44 accordions)**.

### Flight, Exploration & Operations
- **[Flight, Combat & Docking](Flight-Combat-and-Docking.md)** — Ship systems, **45-pad Landing Pad Locator**, **EDSY/Coriolis** export, **Combat & Massacres** (`Flight`), On-Foot vitals, **Spherical Surface Compass & Bookmarks**, and **Journal / Historical Expedition Analytics** (safe CSV/JSON/Markdown exports).
- **[Exploration, 2D Map & Exobiology](Exploration-Map-and-Exobiology.md)** — **2D Orbital System Map**, **2D Exobiology Sample Radar**, full table of **21 Exobiology Genera (`100–1000 m`) & payouts**, **6 Body Anomaly Detectors**, and **Universal Cartographics** calculation formulas.
- **[Operations, Inventory & Fleet Carrier](Operations-Inventory-and-Carrier.md)** — Missions, Passengers, Mining Prospector, Colonisation, Cargo/Market/Outfitting/Shipyard, Materials + **11 curated Engineering Wishlist blueprints**, and full **Fleet Carrier Manager** (Tritium curve, runway & concurrent cAPI orders).
- **[Spansh, GalNet & Galpedia](Spansh-GalNet-and-Galpedia.md)** — All **7 Spansh Route Plotters**, CSV Import, Nearest Services, Ship/Module LYR `-15%`, Deep Body & Carrier/DSSA searches, Trade, 8 Pristine Mining Minerals, **GalNet**, and **Galpedia** (`Navigation → Current System`).

### Voice, Audio, Alerts & Controls
- **[Alerts System (69 Native Alerts)](Alerts-System.md)** — Complete catalog of all **69 native alerts across 7 groups**, default **Popup (55) vs Banner (14)** routing, **15 dismissible condition alerts**, **7 presets**, **8 numeric thresholds**, **15 built-in sound profiles**, and **8 custom audio formats**.
- **[Audio Mixer & Cockpit Radio](Audio-Mixer-and-Cockpit-Radio.md)** — **4-Channel NAudio 3.3 WASAPI Mixer**, Voice DSP, Roger Beep, and **Subspace Cockpit Radio** (**complete table of all 21 stations `101.4–169.4 MHz`**, 3 exact DSP filters, 24-band FFT, ducking, Sleep Timer, browser mirror).
- **[COVAS AI Copilot & Voice Pipeline](COVAS-AI-and-Voice.md)** — Ollama/Gemini/OpenAI setup, WhatsApp chat bubbles, **18-band mic equalizer**, **11 zero-LLM queries**, **47 `[[QUERY]]`**, **45 `[[ACTION]]`**, **Level 3 Auditor & all 36 whitelisted config keys**, PTT + Auto-Stop, VAD + Barge-In, Hot-Plug Mic, Fuzzy Wake Word + Follow-Up, **Whisper (`tiny`/`base`)**, and **11 Piper Neural TTS voices**.
- **[Keybindings, Macros & Control Deck](Keybindings-and-Control-Deck.md)** — Multi-preset `.binds` scope isolation, DirectInput Set-1 hardware scan codes, **Control Deck Editor** (`★ Favorites`, **4 Auto-Contexts**, **5 virtual Radio actions**), **4 built-in macros**, **4 default voice macros**, and **5 `DangerousHandsFreeBindings`**.

### Web HUD, Integrations & Reference
- **[Web HUD, PWA & Network Security](Web-HUD-and-Security.md)** — Access modes (`local`/`code`/`vpn`), **Connected Devices & Session IP Blocklist**, Installable PWA (`hudnopy-shell-v1`, Fullscreen, Wake Lock, Haptics, `.cer`), QR pairing, HTTP/WS limits, CSP/CSRF headers, and `docs/callback.html`.
- **[Frontier cAPI & 10 Opt-In Integrations](Frontier-cAPI-and-Integrations.md)** — OAuth 2.0 + PKCE + DPAPI tokens, **EDDN** (14 schemas), **EDSM**, **Inara**, **Spansh**, **EDCD BGS Tick (`tick.edcd.io`) + EliteBGS v5**, **Ardent**, **EDAstro DSSA & Canonn**, **Discord**, **Galpedia**, Legacy/Beta protections, and LED Health Monitor.
- **[Diagnostics & Troubleshooting](Diagnostics-and-Troubleshooting.md)** — **Settings → Diagnostics** 3 accordions, `ExternalFailure` logging, Crash Dialog, exact `AppDiagnosticsLogger` redaction rules, Support ZIP, and full troubleshooting guide.
- **[Architecture, Security & Testing](Architecture-and-Testing.md)** — Two-project `HUDnopy.Core` + Desktop codebase map (`HUDnopy.Core/Services/*`, `UI/MainWindow.*.cs`), concurrency/immutable snapshots, deterministic shutdown order, DPAPI security model, and **50 automated CI test suites**.
