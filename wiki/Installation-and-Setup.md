# Installation & Setup

**Contents:** [Prerequisites](#prerequisites) · [Installing or Running from Source](#installing-or-running-from-source) · [Runtime Files & Storage](#runtime-files--localappdatahudnopy-fallback) · [First-Run Wizard](#first-run-wizard--game-paths) · [Themes & EDHM Import](#appearance-themes--game-hud--edhm-importer) · [Multi-CMDR Isolation](#multi-cmdr-fid-isolation-commanderprofileservice--icommanderscopedservice) · [Auto-Updater & Touch Ergonomics](#holographic-settings--about-1-click-auto-updater--touchscreen-ergonomics)

---

## Prerequisites

- **Windows 10 or Windows 11 (x64)** *(for Desktop WPF + Web MFD)* **or Linux x64 / SteamOS** *(for the `HUDnopy.Headless` Web MFD & MCP host)*
- **Elite Dangerous** *(PC — Live / Odyssey / Horizons. Legacy and Beta sessions run safely while community EDSM/Inara uploads are blocked automatically.)*
- **[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)** *(Only needed if building from source; official Windows and Linux releases are self-contained.)*

---

## Installing or Running from Source

### Option 1 — Official Windows Releases
Download from [GitHub Releases](https://github.com/AlonsoLP/HUDnopy/releases/latest):
- **Per-User Velopack Installer (`HUDnopyApp-win-Setup.exe`):** Built with Velopack (`vpk 1.2.161`), installs per-user under `%LocalAppData%\HUDnopyApp\current\` (alongside `Update.exe`) with no admin/UAC prompt, creates Start Menu and Desktop shortcuts, applies compact binary **delta updates** (`releases.win.json` + `.nupkg`) seamlessly, and isolates all user data (`config.json`, `web-certificate.dat`, SQLite databases, logs, Piper/Whisper models) permanently under `%LocalAppData%\HUDnopy\` so upgrades never overwrite user state.
- **Portable Archive (`HUDnopy-v<Version>-win-x64-portable.zip`):** Self-contained Windows x64 ReadyToRun archive; extract to any writable folder and launch `HUDnopy.exe`.

> [!NOTE]
> **Windows SmartScreen:** Because open-source builds are unsigned, Windows SmartScreen may show an initial prompt (**More info → Run anyway**). Verify binary integrity anytime using `SHA256SUMS.txt` attached to each GitHub Release.

### Option 2 — Official Linux x64 / SteamOS Proton Headless Release
Download **`HUDnopy-v<Version>-linux-x64-headless.tar.gz`** from [GitHub Releases](https://github.com/AlonsoLP/HUDnopy/releases/latest) (self-contained .NET 10 + `libe_sqlite3.so`):
```bash
mkdir -p hudnopy-headless && tar -xzf HUDnopy-v<Version>-linux-x64-headless.tar.gz -C hudnopy-headless
./hudnopy-headless/HUDnopy.Headless --help
```
- **Auto-Discovery:** `LinuxElitePathResolver` automatically detects *Elite Dangerous* Proton prefixes (**AppID `359320`**) across native Steam, Flatpak Steam/SteamOS, Snap/XDG paths, and secondary/microSD libraries listed in `libraryfolders.vdf`.
- **CLI Flags:** `--port <1024-65535>`, `--journals <dir>`, `--binds <dir>`, `--config <file>`, `--lan` (enables PIN-protected LAN access mode `"code"`), `--mcp` (enables loopback local MCP server), `--install-opendeck-plugin`, `--export-opendeck-plugin <zip>`, `--help`, and `--version`.
- **Input & Secrets:** Prefers direct kernel **`/dev/uinput`** injection (zero external tool, works on Wayland, X11, and SteamOS gamescope when the user belongs to group `input` with a udev rule), falling back cleanly to `ydotool` (Wayland) or `xdotool` (X11). Stores TLS trust via user NSS `certutil`, and encrypts secrets locally using `AES-256-GCM` (`enc:v1:`) with a `0600` XDG keystore.

### Option 3 — Build & Test from Source
```powershell
git clone https://github.com/AlonsoLP/HUDnopy.git
cd HUDnopy
dotnet run --project HUDnopy.Desktop/HUDnopy.Desktop.csproj
```

To produce a Release build and execute all **87 automated test suites** (`HUDnopy.Tests`, zero third-party test framework dependencies):
```powershell
dotnet build HUDnopy.slnx -c Release -warnaserror
dotnet run --project HUDnopy.Tests/HUDnopy.Tests.csproj -c Release
```

---

## Runtime Files & `%LocalAppData%\HUDnopy\` Fallback

HUDnopy probes directory write access using a GUID-unique test file (`ConfigService.IsDirectoryWritable`). When the application directory is writable (portable / per-user install), user files live next to `HUDnopy.exe`; if launched from a read-only folder (e.g., `Program Files`), HUDnopy falls back cleanly to **`%LocalAppData%\HUDnopy\`**:

| Artifact | Purpose | Storage & Hardening |
| --- | --- | --- |
| `config.json` / `config.json.bak` | App settings, alerts, Deck tabs, themes & API settings | Atomic `.tmp` + `File.Move`; **third-party API keys & Discord Webhook URL encrypted at rest via Windows DPAPI** (`dpapi:<base64>`) or **Linux `AES-256-GCM`** (`enc:v1:<base64>`, `0600` `.keystore.key`), fail-closed on encryption error |
| `frontier_capi.dat` | Frontier cAPI OAuth 2.0 + PKCE access/refresh tokens | **Windows DPAPI** / **Linux `AES-256-GCM`** encrypted binary (`0600` on non-Windows); plaintext byte buffers zeroed immediately after save/load |
| `web-certificate.dat` | Self-signed ECDSA P-256 HTTPS certificate for Web HUD & PWA | Serialized creation under `CertCacheLock`, atomic `.tmp` write (`0600` on non-Windows), `UserKeySet` disposal cleanup |
| `hudnopy-history.db` | Embedded SQLite WAL database for Tactical Encounters, Session Ledger (`5,000` archived sessions), Buckyball PBs, Combat Post-Mortem & Field Notes | Shared per-CMDR SQLite WAL storage (`CommanderHistoryDatabase`); automatic non-destructive migration from legacy `.json` files (`.json` → `.json.bak`, corrupt JSON left untouched) |
| `spansh-cache.db` | Unified SQLite WAL L2 GZip system cache & **FTS5** offline factions index | Bounded LRU up to **`500` systems / `50 MiB`** (`SpanshSqliteCacheStore`) + tokenized FTS5 faction search with automatic migration from legacy `.json.gz` files |
| `journal-index.db` | Incremental SQLite journal index for Expedition Analytics & Career Trophies | Keyed by `(source_key, file_length, last_write_ticks)` with atomic bitmask merging (`JournalIndexStore`) |
| `logs/hudnopy-YYYY-MM-DD.log` | Sanitized daily diagnostic logs & Support ZIPs | Always written under `%LocalAppData%\HUDnopy\logs\` (or XDG data dir on Linux); 7-day rolling pruning, up to 3 × 5 MB parts/day |
| `galpedia_cache.json` | Optional Galpedia Wikipedia/station cache | `%LocalAppData%\HUDnopy\galpedia_cache.json` (atomic write, HTTPS-allowlist checked on load) |
| `piper/` & `whisper/` | Optional offline Piper Neural TTS & `Whisper.net` STT engines/models | `%LocalAppData%\HUDnopy\Piper\` & `%LocalAppData%\HUDnopy\whisper\` (cross-platform Windows & Linux x64; local PulseAudio/PipeWire or Web MFD TTS mirror) |
| `sounds/` | Optional user custom alert audio folders | Scanned for the 8 NAudio-supported extensions |
| `Commanders/` | Multi-CMDR `FID`-isolated profile payloads & `registry.json` | `%LocalAppData%\HUDnopy\Commanders\{FID}\` (`CommanderProfileService`) |
| `BindsVault/` | `.binds` Vault backups, launcher manifests & snapshots | Backed up cleanly prior to game upgrades (`BindsProfileLauncherService`) |
| `Recordings/`, `Plugins/`, `Logbook/`, `Vision/`, `Checklists/` | Recorded `.hudrec.gz` sessions & declarative `*.plugin.json` (`%AppData%\HUDnopy\`), CMDR logbooks, Pioneer vision finds & checklists (`%LocalAppData%\HUDnopy\`) | Atomic per-file JSON/GZip persistence (`bgs-watchlist-history.json` in `%AppData%\HUDnopy\`; `route-feeder.json`, `galpedia_cache.json` in `%LocalAppData%\HUDnopy\`; historical encounters/ledger/Buckyball/post-mortem/field-notes stored in `hudnopy-history.db`) |

---

## First-Run Wizard & Game Paths

On first launch (`HasCompletedFirstRunWizard == false`), HUDnopy opens a 4-step **First-Run Wizard**:
1. **Interface Language & Paths:** Selects one of 6 verified languages (`en-GB` default, `es-ES`, `fr-FR`, `de-DE`, `ru-RU`, `pt-BR`) and auto-detects:
   - **Journal Folder:** `%UserProfile%\Saved Games\Frontier Developments\Elite Dangerous`
   - **Bindings Folder:** `%LocalAppData%\Frontier Developments\Elite Dangerous\Options\Bindings` (supports `.4.start` multi-preset files and direct `.binds` profile selection)
2. **HUD Theme & Game HUD / EDHM Import:** Pick one of the 7 built-in presets or import colors directly from Elite Dangerous (`GraphicsConfigurationOverride.xml`) or **EDHM_UI** — previewed cleanly using tactile **`44 px` toggle switches** and saved only if you finish the wizard.
3. **Web HUD / PWA Access Mode & TLS Root Trust:** Pick `local`, `code`, or `vpn`, and optionally trust the local self-signed HTTPS root certificate (`CurrentUser\Root`) on Windows.
4. **Companion Features:** Toggle **COVAS AI Copilot** or external community integrations, or jump directly to **Settings**.

> [!TIP]
> Re-run the setup wizard anytime from **Settings → About → 🪄 Launch First-Run Wizard**.

---

## Appearance, Themes & Game HUD / EDHM Importer

### 7 Built-In HUD Theme Presets (**Settings → Appearance & window → Theme**)

| Preset Name | Primary Accent (`HudAccentBrush`) | Secondary Accent (`HudSecondaryBrush`) |
| --- | --- | --- |
| **Classic HUD Orange** | `#FF7100` | `#FFB300` |
| **Deep Amber** | `#FF9800` | `#FFD54F` |
| **Imperial Cyan** | `#00E5FF` | `#80D8FF` |
| **Federation Blue** | `#2979FF` | `#82B1FF` |
| **Alliance Green** | `#00E676` | `#69F0AE` |
| **Tactical Alert Red** | `#FF1744` | `#FF8A80` |
| **Guardian Violet** | `#D500F9` | `#EA80FC` |

You can also customize **Primary** and **Secondary** hex colors manually (using a native color picker with `#RRGGBB` input validation) or tune **Desktop HUD Font Scale** seamlessly (`50–200%`, `5%` steps) via **`Ctrl + Mouse Wheel`** or the Appearance slider. Third-party API keys and Discord webhook URLs in Desktop Settings are protected by `SecretInputBox` masked inputs with an explicit reveal toggle. Whenever a hidden sub-tab or collapsible Settings accordion is expanded (`ScheduleDesktopFontScale`), HUDnopy syncs the active zoom scale automatically without double-scaling inherited text.

### Accessibility Color Palettes (**5 Calibrated Modes**) & Cockpit Red Shift

In **Settings → Appearance & window → Theme Customization** (`ExpThemeConfig`), HUDnopy includes **5 live accessibility palettes** (`ColorAccessibilityCatalog`) plus **Cockpit Red Shift Automatic Night Mode** (`NightModeSetting`: `off` / `on` / `auto` schedule by start/end hour), synchronized instantaneously between Desktop WPF (`IHudThemeApplier.ApplyPalette`) and Web HUD CSS variables (`[data-a11y-mode="high-contrast"]`, `body.night-red-shift`, and semantic CSS tokens):
- **`standard`** — Uses your active theme preset or custom Primary/Secondary colors.
- **`deuteranopia` / `protanopia` / `tritanopia`** — Calibrated **Okabe-Ito** colorblind-safe status, OK/warn/danger, and radar hues while preserving your primary cockpit theme feel.
- **`high-contrast`** — **WCAG AAA** high-contrast cockpit surfaces, stronger borders, and pure white/cyan/amber contrast polarity.

### Automatic Game HUD / EDHM Import & Calibrated XML Sync (`GameHudThemeImportService`)
Clicking **Import Game HUD Theme** searches these 4 real game configuration paths in priority order (skipping unmodified identity orange XML matrices and enforcing a perceptual luminance floor `>= 0.14` for readability):
1. `%LocalAppData%\Frontier Developments\Elite Dangerous\Options\Graphics\GraphicsConfigurationOverride.xml` *(applies Frontier's 3×3 `MatrixRed`/`MatrixGreen`/`MatrixBlue` transform to `#FF7100` and `#FFB300`)*
2. `%LocalAppData%\EDHM_UI\ODYSS\Themes\CurrentSettings.json`
3. `%UserProfile%\EDHM_UI\ODYSS\Themes\CurrentSettings.json`
4. `%LocalAppData%\EDHM_UI\CurrentSettings.json`

HUDnopy also supports exporting **7 portrait-safe calibrated 3×3 XML presets** (`CalibratedPresets`: `classic-orange`, `deep-amber`, `imperial-cyan`, `federation-blue`, `alliance-green`, `tactical-red`, `guardian-violet`) back into *Elite Dangerous* via **`Apply to Game HUD XML`**:
- Automatically checks for an active **EDHM_UI** installation and displays an explicit non-destructive warning before touching game XML.
- Creates a permanent `.hudnopy.bak` backup of your original `GraphicsConfigurationOverride.xml` prior to the first write and lets you revert anytime via **Restore Game XML Backup**.

---

## Multi-CMDR (`FID`) Isolation (`CommanderProfileService` & `ICommanderScopedService`)

Playing multiple Commanders on the same PC (alternate accounts or Legacy/Live profiles) stays 100% separated by Frontier `FID` (`F123456` from `Commander` / `LoadGame` Journal events):
- Enabled by default (`AutoSwitchCommanderProfile = true`), tracked in `%LocalAppData%\HUDnopy\Commanders\registry.json`, with a manual profile selector in **Activity → Commander profile** (and `/api/commanders/*`).
- All **16 `ICommanderScopedService` stores** automatically isolate per-Commander **Rare Goods**, **Aviation Checklists**, **Tactical Encounters**, **Session Ledger**, **Field Notes**, **Ship Structural Integrity / Paint Guard**, **Asteroid Respawns**, **Notoriety Timer**, **SLF Crew Audit**, **Combat Post-Mortem**, **Buckyball Records**, **Cadet Milestones**, **CQC Tracker**, **Codex Discoveries**, **Lore Visited Marks**, and **Pioneer Vision Finds** (`SpecializedVisionService`), while `CommanderProfileService` persists per-FID **Engineering Wishlist**, **Surface Bookmarks**, **System Notes**, and **COVAS Memory**, and `CommanderLogbookService` writes globally to `Logbook/logbook-entries.json`.
- Global DPAPI-protected API keys/tokens and audio/hardware settings stay safely shared on the local PC without cross-leaking history.

---

## Holographic `Settings → About`, 1-Click Auto-Updater & Touchscreen Ergonomics

- **Touchscreen Ergonomics Everywhere:** All interactive buttons, combo boxes, steppers (`40×40 px`), expanders (`MinHeight="40"`), and text boxes (`MinHeight="38"`+ across Desktop WPF and `>= 38px` in Web HUD) are sized for fingers and touch displays.
- **`InputConstraint` Validation:** Numeric fields, `#RRGGBB` hex inputs, URLs, coordinates, and search boxes reject invalid characters/formats cleanly across paste, drag-and-drop (preserving `IsReadOnly` and undo stacks), and IME composition.
- **1-Click Delta Auto-Updater (`VelopackUpdateService` + `UpdateCheckService`):** Opt-in update checking inside **Settings → About**. When installed via Velopack, downloads compact binary **delta patches** (falling back automatically to full `.nupkg` when needed) from GitHub Releases (`releases.win.json`), shuts down cleanly, swaps `current\`, and relaunches. For portable ZIP builds, `UpdateCheckService` enforces strict HTTPS download/redirect allowlists, verifies **PE `MZ` executable header + SHA-256 checksum (fail-closed)**, and launches the installer cleanly.
- **Holographic `Settings → About`:** Displays the animated `HUDnopy.png` orbital emblem (`24 FPS`, automatically stopped when not visible for 0% idle CPU/GPU usage), an instant **`✨ Visual effects`** toggle (`EnableUiVisualEffects`), a clickable version badge opening GitHub Releases, an opt-in **Update Checker**, **Copy System Info**, and 3 collapsible info accordions (*Ecosystem*, *Environment & Tech Stack*, *License & Legal*).

---

[← Home](Home.md) | [🏠 Wiki Home](Home.md) | [Cockpit UI & Navigation Guide →](Cockpit-UI-Guide.md)
