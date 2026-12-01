# Web HUD and Security

HUDnopy embeds an **ASP.NET Core Kestrel** HTTPS and WebSocket server that serves a modular responsive MFD (`Web/index.html`, `Web/styles.css`, `Web/app.js`, `Web/manifest.json`, `Web/sw.js`, `Web/icon.svg`) with **7 synchronized tabs**, **100% Desktop ↔ Web feature parity**, touch-friendly ≥38 px controls, **Interactive 2D System Map (SVG)**, **2D Exobiology Sample Radar (Canvas)**, **Row Detail HUD Popup**, **Live 24-band Radio FFT Spectrum**, **External Services LED Health Strip**, **Galpedia**, and `rem`-based adaptive 2↔1 column layouts for tablets, phones, and secondary monitors.

## Access Modes

Configure the Web Server under **Settings → Web Server**:

| Mode | Behavior | Recommended Use |
|---|---|---|
| **This PC only** *(Default)* | Binds strictly to `localhost` / `127.0.0.1`. | Second monitor on the same PC. |
| **Session Code** | Requires a rotating 8-digit session code displayed in Settings (can be regenerated live without restarting Kestrel; browser sessions expire after 12 hours, with per-client disconnect and session IP blocking). | Tablets or phones on a shared LAN. |
| **VPN Interface** | Listens only on the selected active VPN network interface plus `localhost`. | Remote access over your own VPN (e.g., WireGuard/Tailscale). |
| **Unrestricted** | Accepts any client that can reach the configured port. | Trusted private home networks only. |

> HUDnopy never modifies Windows Firewall rules or configures VPN software automatically.

## HTTPS Certificate, Fingerprint Verification & Installable PWA

- On startup, `WebHttpsCertificate` generates a self-signed TLS certificate and stores it DPAPI-encrypted in `web-certificate.dat` next to the executable (or in `%LocalAppData%\HUDnopy\` if the install directory is read-only), automatically regenerating if corrupt.
- **Optional 1-Click Local HTTPS Trust for PWA:** The certificate is never installed automatically, but you can click **🔒 Trust HTTPS Cert (PWA)** in **Settings → Web Server** (or Step 3 of the First-Run Wizard) to install only the public certificate into your Windows `CurrentUser\Root` store (no admin prompt required). This allows installing HUDnopy as a standalone Chrome/Edge PWA on `https://localhost` without TLS warnings, and can be reversed at any time with one click.
- On remote devices (tablets/phones), verify the **SHA-256 fingerprint** shown in **Certificate Info** before accepting the self-signed certificate.
- Access the Web HUD using `localhost` or a direct IP address (custom hostnames are rejected to mitigate DNS rebinding attacks).

## QR Code Pairing, Browser Audio & Transport Optimizations

- **Theme-Matched ISO-Standard QR Pairing:** When the Web Server is running, HUDnopy renders a native vector QR code (`QrCodeGenerator.cs`, ISO/IEC 18004 4-module quiet zone) styled in the active HUD accent color over a dark cockpit background so you can scan and open the Web HUD on a tablet or phone without typing IP addresses or ports.
- **Web Audio & Live Spectrum:** Streams real-time 24-band Radio FFT and 18-band COVAS AI FFT frames over WebSocket, plus optional browser-side tactile Deck Click SFX and local radio audio mirror.
- **Pre-Compressed Brotli / GZip Assets:** `index.html`, `styles.css`, and `app.js` are lazily pre-compressed into in-memory Brotli and GZip buffers (`Content-Encoding: br/gzip`, `Vary: Accept-Encoding`) for fast mobile loading with zero per-request CPU overhead.
- **Parallel WebSocket Broadcasts & Frame Deduplication:** Broadcasts run in parallel across connected clients with per-socket locks, 5-second per-client send timeouts, zombie-socket abort cleanup, UTF-8 `SequenceEqual` frame deduplication, and RFC 6455 clean close handshakes.
- **Security Hardening & Client Error Telemetry:** All POST/mutating endpoints and `/ws` enforce exact `Origin` validation, `/api/*` endpoints check `Sec-Fetch-Site`, Kestrel enforces concurrent connection limits (`64` total / `32` WebSockets global, `8` per IP), headers include strict `Content-Security-Policy` / `nosniff` / `no-store`, and failed logins trigger **per-IP** `429 Too Many Requests` lockouts (5 failures → 1-minute lockout per IP, bounded to 256 tracked IPs so one attacker cannot lock out legitimate LAN clients). The live `SessionCode` is also strictly excluded from AI Copilot context prompts so it is never transmitted to cloud LLM providers. Unexpected HTTP 500 errors and browser JavaScript errors (`POST /api/client-error`, with host/LAN IP stripped) are logged cleanly to `%LocalAppData%\HUDnopy\logs\` and surfaced in the bottom status bar Issues popup.
