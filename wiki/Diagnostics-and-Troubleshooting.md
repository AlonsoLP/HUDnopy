# Diagnostics and Troubleshooting

HUDnopy includes a built-in, privacy-safe diagnostic system under **Settings → Diagnostics** and a live **Issues** indicator in the bottom status bar.

---

## Diagnostics, Crash Dialog & Support ZIP

- **Recent Session Issues (`ERROR` / `WARN`):** Displays warnings and errors recorded during the current session in real time on both Desktop (**Settings → Diagnostics**) and the Web HUD bottom bar popup.
- **Unified Themed Crash / Issue Wizard (`🐛 Report issue / Wizard`):** Captures unhandled UI/background exceptions or recent session warnings into a sanitized crash report with 1-click **📦 Export Support ZIP + GitHub Issue**, **📋 Copy Report**, and **📂 Open Logs**.
- **Daily Rolling Logs (`%LocalAppData%\HUDnopy\logs\`):** Stores `hudnopy-YYYY-MM-DD.log` (7-day retention, 5 MB cap) including desktop exceptions, WPF data-binding warnings, Web Server HTTP 500 errors, and Web HUD JavaScript errors (`POST /api/client-error`).
- **📦 Export Support ZIP:** Generates `HUDnopy-Support-YYYYMMDD-HHmmss.zip` containing `environment.txt`, `config.sanitized.json`, `crash-report.txt`, recent breadcrumbs, and the last 3 days of logs.
- **Automatic Privacy Redaction:** API keys, OAuth tokens, Discord webhooks, passwords, commander names, AI memory, personal system notes, surface bookmarks, watched factions, local LAN IPs, and your Windows user folder path (`C:\Users\[USER]\`) are **automatically stripped** before any log, crash report, or Support ZIP is written.

---

## Common Troubleshooting

### Game telemetry does not update
- Confirm Elite Dangerous is running in **Live (Odyssey/Horizons)** and verify the Journal path in **Settings → Game, Files & Controls** (`%UserProfile%\Saved Games\Frontier Developments\Elite Dangerous`).
- HUDnopy intentionally suppresses false fuel/shield alerts while Elite Dangerous is on the main menu or loading screen (`Flags == 0 && Flags2 == 0`).

### Browser shows a TLS warning for the Web HUD or PWA
- For local desktop PWA (`https://localhost`), click **🔒 Trust HTTPS Cert (PWA)** in **Settings → Web Server** (installs only the public certificate in `CurrentUser\Root`, no admin rights required).
- For tablets/phones on your LAN, verify the **SHA-256 fingerprint** in **Certificate Info** before accepting the self-signed certificate. If your local IP changed, regenerate the certificate in **Settings → Web Server**.

### Piper TTS or Offline Whisper STT fails to download
- Both engines are 100% opt-in and downloaded from GitHub Releases into `%LocalAppData%\HUDnopy\Piper\` and `%LocalAppData%\HUDnopy\whisper\`.
- Check the bottom status bar or **Settings → Diagnostics** for the exact HTTP/network message, and ensure your firewall/antivirus allows `piper.exe` and `whisper-server.exe`.

### Frontier cAPI shows an error or expired token
- Click **Authorize** in **Settings → Integrations → Frontier cAPI** to refresh your OAuth 2.0 + PKCE login. Note that Frontier's cAPI servers occasionally enter maintenance (`HTTP 418`), which HUDnopy handles automatically with backoff.
