# Installation & Setup

---

## Prerequisites

- **Windows 10 or Windows 11 (x64)**
- **Elite Dangerous** *(PC — Live / Odyssey / Horizons. Legacy and Beta sessions run safely while community EDSM/Inara uploads are blocked automatically.)*
- **[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)** *(Only needed if building from source; official releases are self-contained.)*

---

## Installing or Running from Source

### Option 1 — Official Windows Releases
Download from [GitHub Releases](https://github.com/AlonsoLP/HUDnopy/releases/latest):
- **Per-User Installer (`HUDnopy-v0.7.0-Setup.exe`):** Built with Inno Setup 6 (`PrivilegesRequired=lowest`, `MinVersion=10.0.14393`, single-instance `AppMutex`), installs per-user under `%LocalAppData%\Programs\HUDnopy` with no admin/UAC prompt, creates Start Menu and optional Desktop icons, cleans obsolete binaries/`Web/` files cleanly across upgrades (`[InstallDelete]`) while preserving `config.json*` and paired `web-certificate.dat`, and optionally prompts to remove personal data on interactive uninstall.
- **Portable Archive (`HUDnopy-v0.7.0-win-x64-portable.zip`):** Self-contained Windows x64 ReadyToRun archive; extract to any writable folder and launch `HUDnopy.exe`.
- *(Windows SmartScreen note)* Because open-source builds are unsigned, Windows SmartScreen may show an initial prompt (**More info → Run anyway**). Verify integrity anytime with `SHA256SUMS.txt` attached to each release.

### Option 2 — Build & Test from Source
```powershell
git clone https://github.com/AlonsoLP/HUDnopy.git
cd HUDnopy
dotnet run --project HUDnopy.csproj
```

To produce a Release build and execute all **50 automated test suites** (`HUDnopy.Tests`, zero third-party test framework dependencies):
```powershell
dotnet build HUDnopy.csproj -c Release
dotnet run --project HUDnopy.Tests/HUDnopy.Tests.csproj -c Release
```

---

## Runtime Files & `%LocalAppData%\HUDnopy\` Fallback

HUDnopy probes directory write access using a GUID-unique test file (`ConfigService.IsDirectoryWritable`). When the application directory is writable (portable / per-user install), user files live next to `HUDnopy.exe`; if launched from a read-only folder (e.g., `Program Files`), HUDnopy falls back cleanly to **`%LocalAppData%\HUDnopy\`**:

| Artifact | Purpose | Storage & Hardening |
| --- | --- | --- |
| `config.json` / `config.json.bak` | App settings, alerts, Deck tabs, themes & API settings | Atomic `.tmp` + `File.Move`; **third-party API keys & Discord Webhook URL encrypted at rest via Windows DPAPI** (`dpapi:<base64>`, fail-closed on encryption error) |
| `frontier_capi.dat` | Frontier cAPI OAuth 2.0 + PKCE access/refresh tokens | **Windows DPAPI** (`CurrentUser`) encrypted binary; plaintext byte buffers zeroed immediately after save/load |
| `web-certificate.dat` | Self-signed RSA-2048 HTTPS certificate for Web HUD & PWA | Serialized creation under `CertCacheLock`, atomic `.tmp` write, `UserKeySet` disposal cleanup |
| `logs/hudnopy-YYYY-MM-DD.log` | Sanitized daily diagnostic logs & Support ZIPs | Always written under `%LocalAppData%\HUDnopy\logs\` (7-day rolling pruning, up to 3 × 5 MB parts/day) |
| `cache/galpedia.json` | Optional Galpedia Wikipedia/station cache | `%LocalAppData%\HUDnopy\cache\` (atomic write, HTTPS-allowlist checked on load) |
| `piper/` & `whisper/` | Optional offline Piper Neural TTS & Whisper STT engines/models | App directory or `%LocalAppData%\HUDnopy\` |
| `sounds/` | Optional user custom alert audio folders | Scanned for the 8 NAudio-supported extensions |

---

## First-Run Wizard & Game Paths

On first launch (`HasCompletedFirstRunWizard == false`), HUDnopy opens a 4-step **First-Run Wizard**:
1. **Interface Language & Paths:** Selects one of 6 verified languages (`en-GB` default, `es-ES`, `fr-FR`, `de-DE`, `ru-RU`, `pt-BR`) and auto-detects:
   - **Journal Folder:** `%UserProfile%\Saved Games\Frontier Developments\Elite Dangerous`
   - **Bindings Folder:** `%LocalAppData%\Frontier Developments\Elite Dangerous\Options\Bindings` (supports `.4.start` multi-preset files and direct `.binds` profile selection)
2. **HUD Theme & Game HUD / EDHM Import:** Pick one of the 7 built-in presets or import colors directly from Elite Dangerous (`GraphicsConfigurationOverride.xml`) or **EDHM_UI** — previewed cleanly and saved only if you finish the wizard.
3. **Web HUD / PWA Access Mode & TLS Root Trust:** Pick `local`, `code`, or `vpn`, and optionally trust the local self-signed HTTPS root certificate (`CurrentUser\Root`) on Windows.
4. **Companion Features:** Toggle **COVAS AI Copilot** or external community integrations, or jump directly to **Settings**.

> Re-run the wizard anytime from **Settings → About → 🪄 Launch First-Run Wizard**.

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

### Automatic Game HUD / EDHM Color Import (`GameHudThemeImportService`)
Clicking **Import Game HUD Theme** searches these 4 real game configuration paths in priority order (skipping unmodified identity orange XML matrices and enforcing a perceptual luminance floor `>= 0.14` for readability):
1. `%LocalAppData%\Frontier Developments\Elite Dangerous\Options\Graphics\GraphicsConfigurationOverride.xml` *(applies Frontier's 3×3 `MatrixRed`/`MatrixGreen`/`MatrixBlue` transform to `#FF7100` and `#FFB300`)*
2. `%LocalAppData%\EDHM_UI\ODYSS\Themes\CurrentSettings.json`
3. `%UserProfile%\EDHM_UI\ODYSS\Themes\CurrentSettings.json`
4. `%LocalAppData%\EDHM_UI\CurrentSettings.json`

---

## Holographic `Settings → About` & Touchscreen Ergonomics

- **Touchscreen Ergonomics Everywhere:** All interactive buttons, combo boxes, steppers (`40×40 px`), expanders (`MinHeight="40"`), and text boxes (`MinHeight="38"`+ across Desktop WPF and `>= 38px` in Web HUD) are sized for fingers and touch displays.
- **`InputConstraint` Validation:** Numeric fields, `#RRGGBB` hex inputs, URLs, coordinates, and search boxes reject invalid characters/formats cleanly across paste, drag-and-drop (preserving `IsReadOnly` and undo stacks), and IME composition.
- **Holographic `Settings → About`:** Displays the animated `HUDnopy.png` orbital emblem (`24 FPS`, automatically stopped when not visible for 0% idle CPU/GPU usage), an instant **`✨ Visual effects`** toggle (`EnableUiVisualEffects`), a clickable **`v0.7.0`** badge opening GitHub Releases, an opt-in **Update Checker**, **Copy System Info**, and 3 collapsible info accordions (*Ecosystem*, *Environment & Tech Stack*, *License & Legal*).

> Next: explore every view and clickable element in **[Cockpit UI & Navigation Guide](Cockpit-UI-Guide.md)**.
