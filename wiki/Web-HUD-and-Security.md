# Web HUD, PWA & Network Security

HUDnopy embeds a modular **ASP.NET Core Kestrel HTTPS + WebSocket** server (`HUDnopy.Core/Services/WebServerService.cs` + `HUDnopy.Core/Services/WebServer/*`) delivering a touch-first, installable PWA MFD to tablets, phones, and secondary monitors with **Desktop ↔ Web feature parity**.

---

## Web HUD Parity & Tablet PWA Polish (`Web/`)

Every operational cockpit view (everything outside Desktop-only **Settings**) updates live over WebSocket (`/ws`):
- **14 Compact Header Modules & Tappable KPI Cards:** Includes `44×44` circular gauges (`hullShield`, `fuel`, `cargo`), vertical 3-column `SYS | ENG | WEP` pips, galactic `utcClock`, all 7 tappable Dashboard KPI cards, 45-pad diagram, Interactive **2D Orbital System Map**, **2D Exobiology Sample Radar**, Spansh plotters (`2 MB / 1,000 rows` CSV display limit + `#webSpanshAutoCopy`), **Universal Touch Detail Inspector** with horizontal touch swipe & inline `🤖 Ask COVAS`, WhatsApp-style COVAS chat bubbles, floating Level 3 confirmation popup (`#webCovasProposalPopup`), dismissible top alert banner (`#activeAlertBanner`), Cockpit Radio FFT + HTTPS browser mirror, and Control Deck with Auto-Context & double-tap protection (including 2-tap safety confirmation on destructive session/combat/mining resets).
- **Tablet & Mobile Ergonomics:**
  - **Fullscreen (`⛶`) & Smart Screen Wake Lock (`☀`):** Entering fullscreen auto-acquires `navigator.wakeLock` (and cleanly releases it upon exiting fullscreen), while manual Wake Lock (`☀`) stays pinned across transitions and visibility changes.
  - **Differentiated Haptic Feedback (`navigator.vibrate`):** Configurable persisted Deck switch (`#webHapticsToggle`) producing distinct pulses for `tap`, `confirm`, and `warn`.
  - **Notch & Touch Safe Geometry:** `viewport-fit=cover` with `env(safe-area-inset-*)` padding and strict `min-height: 38px` across all buttons, dropdowns, inputs, checkboxes, and manual reconnect badges.
- **Hardened Service Worker (`Web/sw.js` — `hudnopy-shell-v1`):** Scoped caching strictly to same-origin `GET` requests for the static public `/icon.svg` shell asset, explicitly bypassing `/styles.css`, `/manifest.json`, `/api/`, `/ws`, `/login`, HTML, JS, redirected responses, and `Cache-Control: no-store` responses, and returning a clean `503 Offline` response on network miss.

---

## Access Modes & Web Server Management (**Settings → Web Server**)

Controlled by a live status badge (`ACTIVE` / `STOPPED` / `ERROR`), quick toolbar (`🌐`, `📋`, `🔄`, `⏏ Disconnect all`), and **4 exclusive persisted accordions**:

| Accordion | Controls & Security Behavior |
| --- | --- |
| **1. Connection & QR (`ExpWebConnect`)** | Active URL, theme-matched **ISO/IEC 18004 QR code**, 8-digit CSPRNG PIN, and live **Regenerate PIN** (`RegenerateSessionCodeAsync` invalidates existing tokens). In `local` mode (`127.0.0.1`), QR, `.cer` export, and LAN warnings hide automatically. |
| **2. Network & Access (`ExpWebNetwork`)** | Access Mode (`local` loopback only, `code` all LAN interfaces + 8-digit PIN, or `vpn` bound to a selected Tailscale/ZeroTier/WireGuard NIC) + Port (`1024–65535`) with explicit **Apply Port**. |
| **3. HTTPS Certificate & Security (`ExpWebSecurity`)** | Displays SHA-256 fingerprint; 1-click **Trust / Revoke Windows Root Certificate** (`CurrentUser\Root`, purging orphaned leaf certs); **Export Public `.cer`** (`HUDnopy-WebHUD.cer`) for iOS/iPadOS/Android PWA trust. |
| **4. Connected Devices & IP Blocklist (`ExpWebClients`)** | Live `(N)` connected devices table (IP, OS/browser parsed from `User-Agent`, connection time, per-client **Disconnect** & **Block IP** buttons) + expandable **Blocked IPs** panel with **Unblock** / **Unblock all**. |

### Forced Disconnect & Session IP Blocklist
- **Disconnect (`1008 PolicyViolation`):** Acquires `SendLock`, sends WebSocket close `1008`, revokes that session token in `WebAccessControl`, and switches the client badge to clickable **`DISCONNECTED ↻`** (suppressing automatic reconnect loops).
- **Block IP (`BlockIpAsync`):** Normalizes IPv4-mapped IPv6 addresses (`::ffff:...`), immediately calls `RevokeTokensForIp` to invalidate every session token belonging to that IP, closes matching WebSockets, and rejects all subsequent HTTP/WS traffic from that IP with **`403 Forbidden`** (`BLOCKED` in Web HUD). Loopback IPs (`127.0.0.1`, `::1`) can never be blocked.

---

## HTTPS Certificates & Defense-in-Depth Transport Hardening

- **Local RSA-2048 TLS (`WebHttpsCertificate`):** Serialized under `CertCacheLock`, persisted atomically (`web-certificate.dat`), scoped to localhost + active LAN/VPN IPs, and disposing `UserKeySet` handles via `DisposeCachedCertificate()`.
- **Pre-Compressed Static Assets & Compression:** In-memory Brotli + GZip responses (including an immutable `FrozenDictionary` allowlist for `/js/{file}` ES modules paired with `<link rel="modulepreload">` hints) matching RFC `Accept-Encoding` `q=0` rejections cleanly.
- **Connection Caps & WebSocket Safety:** Enforces `64` concurrent HTTP connections, `32` global `/ws` connections, `8` `/ws` connections per IP (atomic `_wsSlotLock`), `KeepAliveInterval` (`30 s`) / `KeepAliveTimeout` (`15 s`), per-client bounded latest-frame outbound queues (`EnqueueState`/`EnqueueSpectrum`) so slow clients never stall broadcasts, close-handshake (`CloseReceived`/`CloseSent`) preservation, post-accept session/blocklist TOCTOU revalidation, UTF-8 `SequenceEqual` frame deduplication, and rejection of unsolicited client WS frames (`1008`).
- **Auth, CSRF, Headers & Frontend Hygiene:**
  - Constant-time PIN verification (`CryptographicOperations.FixedTimeEquals`) with **per-IP brute-force lockout** (5 failed attempts → 60 s lockout, IPv6 `/64` prefix bucketing, loopback saturation immunity, bounded 256-IP table failing closed when saturated without evicting locked-out IPs).
  - `HttpOnly; Secure; SameSite=Strict` cookies; `413` payload size cap; strict `JsonValueKind.Object` enforcement (`400` on non-object JSON across mutating endpoints).
  - Emits `Referrer-Policy: no-referrer`, `X-Frame-Options: DENY`, `X-Content-Type-Options: nosniff`, `Cache-Control: no-store`, strict CSP (`default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; connect-src 'self' wss://{Host}; base-uri 'none'; frame-ancestors 'none'; form-action 'self'; object-src 'none'; media-src 'self' https:;` — zero script `'unsafe-inline'`, zero inline HTML `on*=` attributes via unified `data-action` delegation), `Sec-Fetch-Site`, and exact `https://{Host}` `Origin` checks.
  - Protects clients with XSS escaping (`escapeHtml`), `safeHttpsUrl`, `safeCsvCell` neutralization, `safeStorageGet`/`Set`, WebSocket `wsEpoch` teardown guards, and `WebAccessControl` PIN exclusion from all COVAS prompts.
