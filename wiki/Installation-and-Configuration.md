# Installation and Configuration

## Prerequisites

- **OS:** Windows 10 or Windows 11 (64-bit)
- **Runtime / SDK:** [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- **Game:** Elite Dangerous (Live / Odyssey / Horizons) with access to the standard Saved Games and Options folders

## Building & Running from Source

```powershell
git clone https://github.com/AlonsoLP/HUDnopy.git
cd HUDnopy
dotnet run --project HUDnopy.csproj
```

To build and run the automated regression test suite (38 suites):

```powershell
dotnet build HUDnopy.csproj -c Release
dotnet run --project HUDnopy.Tests/HUDnopy.Tests.csproj -c Release
```

## Runtime Files & Locations

| File / Folder | Location | Purpose |
|---|---|---|
| `config.json` / `config.json.bak` | Next to `HUDnopy.exe` (portable) or `%LocalAppData%\HUDnopy\` (if install directory is read-only) | User settings, thresholds, paths, custom deck tabs, and integration flags; third-party API keys (`EdsmApiKey`, `InaraApiKey`, `AiGeminiApiKey`, `AiOpenAiApiKey`) and `DiscordWebhookUrl` are DPAPI-encrypted (`CurrentUser`) at rest and excluded from Git. |
| `web-certificate.dat` | Next to `HUDnopy.exe` (portable) or `%LocalAppData%\HUDnopy\` (if install directory is read-only) | DPAPI-encrypted self-signed HTTPS certificate for the Web HUD. |
| `frontier_capi.dat` | `%LocalAppData%\HUDnopy\` | DPAPI-encrypted Frontier cAPI OAuth tokens. |
| `Piper\` | `%LocalAppData%\HUDnopy\Piper\` | Portable Piper neural TTS engine and downloaded ONNX voice models. |
| `whisper\` | `%LocalAppData%\HUDnopy\whisper\` | Portable `whisper.cpp` (`whisper-server.exe` / `whisper-cli.exe`) and downloaded GGML models (`tiny`/`base`). |
| `Spansh\` | `%LocalAppData%\HUDnopy\Spansh\` | Local disk cache for Spansh system intelligence lookups. |
| `logs\` | `%LocalAppData%\HUDnopy\logs\` | Daily rolling diagnostic logs (7-day retention, 5 MB cap, secrets and Windows username paths automatically removed). |

## First-Run Wizard & Game Paths

On first launch (without an existing `config.json`), the 4-step **First-Run Wizard** guides you through selecting your UI language, verifying Elite Dangerous Journal & Bindings folders (with folder pickers), choosing a HUD theme, and optionally enabling the Web HUD with 1-click HTTPS trust for PWA. You can re-run the wizard anytime from **Settings → About**.

Under **Settings → Game, Files & Controls**:

- **Journal Folder:** Defaults to `%UserProfile%\Saved Games\Frontier Developments\Elite Dangerous`.
- **Bindings Folder:** Defaults to `%LocalAppData%\Frontier Developments\Elite Dangerous\Options\Bindings`.
- **Active `.binds` Profile:** Select any detected `.binds` file; changes apply immediately. Use **Reload** if you edited bindings in-game.

## Appearance, Touch Ergonomics, Click-Through Overlay & Header Modules

Open **Settings → Appearance & Window**:

- **Interface Language:** Defaults to **English (`en-GB`)** with 100% key-verified translations in Spanish (`es-ES`), French (`fr-FR`), German (`de-DE`), Russian (`ru-RU`), and Portuguese (`pt-BR`). Base ISO-639 codes (`en`, `es`, `pt`) and regional variants (`en-US`, `es-MX`, `pt-PT`) are normalized automatically.
- **Accent & Secondary Theme + Game HUD / EDHM Importer:** Choose a preset, enter custom `#RRGGBB` HEX colors (applied live automatically), or click **Import HUD / EDHM Theme** to read Elite Dangerous `GraphicsConfigurationOverride.xml` or EDHM UI active themes. Themes propagate dynamically to Desktop, QR pairing, and Web HUD.
- **Navigation Position, Adaptive Layout & Font Scaling:** Place the navigation bar on any edge, optionally hide menu text labels, and scale desktop typography (`70%`–`200%`) with `Ctrl + Mouse Wheel`, the cockpit slider, or `−`/`+` touch buttons. All 2-column views automatically collapse to 1 column when narrowing the window or increasing font scale.
- **Touch-First Controls & Instant Auto-Save:** All interactive controls across Desktop and Web use ≥38 px touch targets, custom cockpit sliders with `−`/`+` steppers, strict input validation (`InputConstraint` / `sanitizeWebInput`), and instant auto-save.
- **Header Modules:** Choose which telemetry widgets appear in the top header bar (mirrored in the Web HUD).
- **Click-Through Tactical Overlay (`🪟` / `Ctrl+Alt+O`):** Frameless, translucent, always-on-top Win32 `WS_EX_TRANSPARENT` cockpit overlay showing live vitals and priority contextual alerts (landing pad, high-G, exobiology, next jump). Toggle `Ctrl+Alt+O` to unlock and drag-reposition or re-lock click-through mode.
- **System Tray:** Optionally start minimized to the Windows notification area.
- **Settings → About (`ℹ️`):** Displays version, author, license, opt-in GitHub Releases update checker, First-Run Wizard launcher, and community links.

## Alerts, Audio, Radio & Diagnostics

- For **69 native alerts**, thresholds, 7 collapsible groups, the **4-channel WASAPI Audio Mixer**, custom sound folders, and **Subspace Cockpit Radio**, see **[Alerts, Audio and Subspace Radio](Alerts-Audio-and-Radio.md)**.
- For **live session diagnostics**, the unified crash/issue wizard, **Support ZIP** privacy redaction, and common fixes, see **[Diagnostics and Troubleshooting](Diagnostics-and-Troubleshooting.md)**.
