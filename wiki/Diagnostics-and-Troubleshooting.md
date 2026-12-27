# Diagnostics & Troubleshooting

**Contents:** [Diagnostics Console (8 Accordions)](#built-in-diagnostics-settings--diagnostics) · [Crash Handling](#resilient-crash-handling-appxamlcs) · [Common Troubleshooting](#common-troubleshooting)

> [!TIP]
> When opening a bug report on [GitHub Issues](https://github.com/AlonsoLP/HUDnopy/issues), attach the sanitized **Support ZIP** generated under **Settings → Diagnostics → Support Bundle**. All API keys, OAuth tokens, webhooks, session cookies, and user profile paths are automatically redacted.

---

## Built-In Diagnostics (**Settings → Diagnostics**)

HUDnopy ships an automated, privacy-first diagnostics & extensibility console organized across **8 exclusive persisted accordions**:

1. **Session Issues (`ExpDiagIssues`):**
   - Aggregates runtime faults with **storm deduplication** (collapsing repeated identical exceptions into one row with an occurrence count).
   - Separates application bugs from external network noise via `AppDiagnosticsLogger.ExternalFailure` — transient `HttpRequestException` / DNS / timeout glitches from community APIs log cleanly at **`INFO`** level without falsely lighting up the bottom-bar `🐛` bug badge.
   - Includes **Copy Issue**, double-click copy, and full stack inspection inside the **Universal Touch Detail Inspector**.
2. **Unhandled Game Events (`ExpDiagUnhandled`):**
   - Optional capture (`unhandled_events.jsonl`, deduplicated up to `2,000` distinct event signatures per session) with live keyword filter (`✕` clear) and `📋 JSON` inspection.
3. **Support Bundle & Environment Health (`ExpDiagSupport`):**
   - Live sanitized **Environment Summary** (*Windows/runtime version, paths, active mics, Web HUD status, installed TTS/STT engines*) with 1-click **Copy Environment Summary**.
   - **`📦 Export Support ZIP`:** Bundles `crash-report.txt`, 7-day rolling daily logs (`%LocalAppData%\HUDnopy\logs\`, up to 3 × 5 MB parts/day), 40-entry breadcrumb ring buffer, Web HUD client error events (capped at `5/min` rolling), and sanitized config/deck diagnostics.
   - **Automatic Privacy Redaction (`AppDiagnosticsLogger.SanitizeText`):** Strips third-party API keys (`sk-...`, `AIza...`, `gsk_...`), Discord webhooks (`/api/vN/webhooks/...`), Telegram bot tokens, Raven Colonial `rcc-key` headers, Wing Sync secrets (`WingSyncSecretKey`), Push ntfy tokens (`PushNtfyToken`), OAuth tokens, `id_token` & JWT tokens, `?code=` secrets, `session_code`, `hudnopy-session` cookies, `Basic` auth headers, `dpapi:` & Linux `enc:v1:` ciphertext, commander names, Windows user profile paths (`C:\Users\<name>`), and Unix home paths (`/home/<user>`, `/Users/<user>` while preserving REST `/users/...` routes).
4. **Portable Profile Bundle (`ExpProfileBundle`, `ProfileBundleService`):** Exports and imports portable `.zip` backups (config, companions, custom plugins, and SQLite-backed history from `hudnopy-history.db` when legacy JSON files are absent, handling corrupt DBs gracefully) with strict Zip-Slip (`IsPathInside`) & entry-size guards, stripping all DPAPI / AES-256-GCM secrets cleanly on export while preserving existing local secrets and creating an automatic pre-import backup on import.
5. **Flight Recorder & Replay (`ExpFlightRecorder`, `FlightRecorderService`):** Captures telemetry sessions into `.hudrec.gz` streams (`100 MiB` decompression limit) and replays them offline at **`1x` / `2x` / `5x`** speed with live UI & local alerts while keeping all external network uploaders (`EDDN`, `EDSM`, `Inara`, `RavenColonial`, `Discord`, `MobilePush`) **100% blocked**.
6. **Declarative Plugins (`ExpDeclarativePlugins`, `DeclarativePluginService`):** Loads zero-code `*.plugin.json` manifests defining custom Dashboard/Web HUD cards, Journal alert triggers (`plugin-alert`), voice macros, and opt-in SSRF-hardened HTTPS webhooks (`AllowPluginWebhooks`, validating live public-routable DNS IPs and suppressed in replay mode).
7. **Process & Network Health Monitor (`ExpDiagHealthMonitor`, `SystemHealthMonitorService`):** Strictly opt-in mini-strip in the Desktop shell (`ProcessHealthMiniStrip`) and Web HUD footer (`#webProcessHealthStrip`) tracking `EliteDangerous64`/`32` CPU & RAM alongside optional Frontier server `HEAD` latency probes (zero network traffic when disabled).
8. **Monthly Journal Auto-Archiver (`ExpDiagJournalArchiver`, `JournalArchiverService`):** Opt-in maintenance tool that previews eligible old `Journal.*.log` files (`PreviewArchive`), compresses them into monthly `Archive/HUDnopy-Journals-YYYY-MM.zip` bundles with verify-before-delete and lock-aware retention of live/recent logs, supports 64 MiB Zip-Slip-guarded restore (`RestoreArchiveMonthAsync`), and enables **transparent `.zip` reading** across all historical readers (Carrier/Engineer restore, Exploration history, Profile, Expedition Analytics, Logbook, Boxel Survey, Web `/api/journal/*`, and Desktop Journal dropdown).

### Resilient Crash Handling (`App.xaml.cs`)
- Unhandled UI dispatcher exceptions hit a rate-limited circuit breaker that recovers gracefully when safe, logging the fault and notifying the status bar.
- Fatal crashes probe dispatcher responsiveness (`2 s` timeout) before presenting the HUD-themed Crash Dialog (falling back cleanly to native `MessageBox` on a deadlocked UI thread) while disposing background services cleanly.

---

## Common Troubleshooting

### Game telemetry is not updating
1. Verify **Journal Folder** and **Bindings Folder** in **Settings → Game, files & controls**, then click **Reload Game Files**.
2. Confirm *Elite Dangerous* is **PC Live / Odyssey / Horizons** (Legacy/Beta logs are read cleanly, though EDSM/Inara community uploads remain disabled automatically).
3. Changing `JournalFolderPath` resets stale telemetry and triggers a fresh background scan of recent journals.

### Tablet or browser shows a TLS warning, `DISCONNECTED ↻`, or `BLOCKED`
- **TLS / PWA Install Warning:** Export **`HUDnopy-WebHUD.cer`** from **Settings → Web Server → HTTPS Certificate & Security**, install it on Android (*CA Certificate*) or iOS/iPadOS (*Install Profile + Enable Full Trust in Certificate Trust Settings*), then reload the HTTPS URL to enable the `hudnopy-shell-v2` Service Worker and **Add to Home Screen**.
- **`DISCONNECTED ↻` Badge:** You were explicitly disconnected from Desktop (`1008 PolicyViolation`) so the browser intentionally stays offline until you tap the badge to reconnect.
- **`BLOCKED` / `403`:** Your device IP was placed on the session blocklist in **Settings → Web Server → Connected Devices**. Click **Unblock** (or **Unblock all**) on the Desktop host.
- **`429` Too Many Requests:** 5 wrong PIN guesses trigger a 60-second lockout **scoped strictly to that client IP**. Wait 1 minute or click **Regenerate PIN** in **Connection & QR**.

### Microphone hot-plug, Push-To-Talk, or Wake Word issues
- If voice controls look grayed out, verify Windows has an enabled capture microphone (or check `AiAutoDisableWhenNoMic` under **Settings → AI Copilot → Speech Input**).
- On web browsers (Safari/Firefox/Brave), grant microphone permission once so `enumerateDevices()` reveals your mic instead of an empty privacy list.
- For consistent `"COVAS"` triggering across accents, switch STT to **Resident Whisper Offline (`base` ~142 MB)** or enable the opt-in **Wake-Word Follow-Up Window (5–60 s)**.

### Global Hotkey (`Ctrl+Alt+V` / `Ctrl+Alt+O`) fails to register
- Another desktop tool (GeForce Experience, Discord, OBS, etc.) already holds that system shortcut. Customize the hotkey in `config.json` / Settings to any free combination (`Ctrl`, `Alt`, `Shift` + `A–Z`, `0–9`, `Space`, `F1–F24`).

### Piper TTS or Whisper STT download fails, or Frontier cAPI reports `418` / `invalid_grant`
- Inspect **Settings → Diagnostics → Session Issues** for exact network errors when downloading Piper/Whisper from GitHub/HuggingFace; once installed, both run **100% offline**.
- Frontier weekly Thursday server maintenance returns HTTP `418` and pauses sync safely; if tokens were revoked (`invalid_grant`), click **Disconnect** then **Authorize with Frontier** to obtain a fresh DPAPI-protected PKCE token.

### OpenTrack UDP port `4242` collision or overlay dimming stays stuck
- Verify OpenTrack outputs UDP to `127.0.0.1` on the exact port configured in HUDnopy (**4242** default), avoiding duplicate listeners on the same port.
- Head tracking includes an active signal timeout and `GuiFocus != 0` fallback: closing OpenTrack restores full overlay opacity automatically once the signal expires.

### E2EE Wingman Sync fails to connect or drops messages
- Every wingmate must use the exact same shared **Secret Key** (`HKDF-SHA256` + `AES-256-GCM`) and have system clocks synced within **`±90 s`** (replay protection drops stale timestamps and duplicate nonces automatically).
- Private Relay URLs require `wss://` (or `ws://` strictly for loopback/RFC1918/Tailscale addresses), with optional self-signed TLS SHA-256 pinning configured under **Settings → Voice & Audio**.

### OBS Browser Source returns `404` or transparent background fails
- Enable **OBS Browser Source Overlay** (`EnableObsOverlay`) under **Settings → Web Server → OBS Browser Source Overlay** — `/obs-overlay` and `/api/obs-state` intentionally fail closed with **`404`** when disabled.
- Use loopback URL `https://127.0.0.1:<Port>/obs-overlay?layout=bar&bg=transparent` inside OBS (checking *Shutdown source when not visible* cleanly if needed).

### Local MCP Server (`POST /mcp`) returns `404`, `403`, or `413`
- **`404`:** Enable **Local MCP Server** in **Settings → AI Copilot / Integrations** (or pass `--mcp` to `HUDnopy.Headless`) — it fails closed when disabled.
- **`403`:** Only loopback clients without cross-origin browser `Origin` headers are accepted to block CSRF.
- **`413`:** JSON-RPC request payloads are capped at `64 KiB` (`McpServerConstants.MaxRequestBytes`).

### Linux Headless / SteamOS Proton paths or key injection fail
- Pass `--journals <dir>` and `--binds <dir>` explicitly if your Steam Proton library lives outside standard Steam/Flatpak/`libraryfolders.vdf` paths.
- For direct kernel key injection on Wayland, X11, or SteamOS gamescope (recommended, zero external process overhead), allow user access to `/dev/uinput` with a udev rule (`KERNEL=="uinput", GROUP="input", MODE="0660", OPTIONS+="static_node=uinput"` in `/etc/udev/rules.d/99-hudnopy-uinput.rules`, plus `sudo usermod -aG input "$USER"` and re-login). Alternatively, install `ydotool` + `ydotoold` (Wayland) or `xdotool` (X11). `HUDnopy.Headless` prints the active `Input:` backend on startup.

### Streamer Privacy Mode redacts locations or stops Copy/Inara buttons
- Check the header **`BtnStreamerPrivacy`** (Desktop) or **`#btnWebStreamerPrivacy`** (Web MFD) toggle and its scope (`global` vs `obs-only`) under **Settings → Web Server**. When active, redacted fields (`[HIDDEN]`) intentionally suppress clipboard copy, external Inara/EDSY/Coriolis links, and remote lookups to avoid accidental stream leaks.

### Game HUD XML / EDHM import, `.hudnopy.bak` restore, or Multi-CMDR FID separation
- Before writing calibrated `GraphicsConfigurationOverride.xml` matrices, HUDnopy always writes a permanent **`.hudnopy.bak`** backup alongside any detected EDHM UI warning so you can restore the exact original file cleanly in 1 click.
- If switching between two Frontier accounts/Commanders, HUDnopy isolates wishlists, Rare Goods, notes, checklists, bookmarks, and all **16 `ICommanderScopedService` stores** under per-CMDR `FID` folders (`Commanders/<FID>/`) once `LoadGame` identifies the active Commander (while `CommanderLogbookService` writes globally to `Logbook/logbook-entries.json`).

---

[← Frontier cAPI & Opt-In Integrations](Frontier-cAPI-and-Integrations.md) | [🏠 Wiki Home](Home.md) | [Architecture, Security & Testing →](Architecture-and-Testing.md)
