# Diagnostics & Troubleshooting

---

## Built-In Diagnostics (**Settings → Diagnostics**)

HUDnopy ships an automated, privacy-first diagnostics console organized across **3 exclusive persisted accordions**:

1. **Session Issues (`ExpDiagIssues`):**
   - Aggregates runtime faults with **storm deduplication** (collapsing repeated identical exceptions into one row with an occurrence count).
   - Separates application bugs from external network noise via `AppDiagnosticsLogger.ExternalFailure` — transient `HttpRequestException` / DNS / timeout glitches from community APIs log cleanly at **`INFO`** level without falsely lighting up the bottom-bar `🐛` bug badge.
   - Includes **Copy Issue**, double-click copy, and full stack inspection inside the **Universal Touch Detail Inspector**.
2. **Unhandled Game Events (`ExpDiagUnhandled`):**
   - Optional capture (`unhandled_events.jsonl`, deduplicated up to `2,000` distinct event signatures per session) with live keyword filter (`✕` clear) and `📋 JSON` inspection.
3. **Support Bundle & Environment Health (`ExpDiagSupport`):**
   - Live sanitized **Environment Summary** (*Windows/runtime version, paths, active mics, Web HUD status, installed TTS/STT engines*) with 1-click **Copy Environment Summary**.
   - **`📦 Export Support ZIP`:** Bundles `crash-report.txt`, 7-day rolling daily logs (`%LocalAppData%\HUDnopy\logs\`, up to 3 × 5 MB parts/day), 40-entry breadcrumb ring buffer, Web HUD client error events (capped at `5/min` rolling), and sanitized config/deck diagnostics.
   - **Automatic Privacy Redaction (`AppDiagnosticsLogger.SanitizeText`):** Strips third-party API keys (including `sk-...`, `AIza...`, `gsk_...`, and multi-word quoted JSON secrets), Discord webhooks (`/api/vN/webhooks/...`), OAuth access/refresh tokens, `id_token` & standalone JWT tokens, `?code=` callback query secrets, `code_verifier`, `session_code`, `hudnopy-session` cookies, `Basic` auth headers, URL `userinfo`, `dpapi:` ciphertext blobs, commander names, system notes, and Windows user profile paths (`C:\Users\<name>`, including spaced usernames).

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
- **TLS / PWA Install Warning:** Export **`HUDnopy-WebHUD.cer`** from **Settings → Web Server → HTTPS Certificate & Security**, install it on Android (*CA Certificate*) or iOS/iPadOS (*Install Profile + Enable Full Trust in Certificate Trust Settings*), then reload the HTTPS URL to enable the `hudnopy-shell-v1` Service Worker and **Add to Home Screen**.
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
