# Web HUD, PWA & Network Security

**Contents:** [Transport Architecture](#web-mfd--transport-security-flow) · [Tablet PWA Pairing](#quick-pairing-tablets--phones-ios--android-pwa) · [Web Parity & Layout Editor](#web-hud-parity--tablet-pwa-polish-web) · [Access Modes](#access-modes--web-server-management-settings--web-server) · [TLS & Hardening](#https-certificates--defense-in-depth-transport-hardening) · [REST & WS Endpoints](#rest--websocket-endpoints-overview)

HUDnopy embeds a modular **ASP.NET Core Kestrel HTTPS + WebSocket** server (`HUDnopy.Core/Services/WebServer/WebServerService.cs` + partials) delivering a touch-first, installable PWA MFD (**19** acyclic ES modules + **OBS Browser Source Overlay**) to tablets, phones, and secondary monitors with **Desktop ↔ Web feature parity**.

## Web MFD & Transport Security Flow

```mermaid
flowchart LR
  TAB["Tablet / Phone PWA"] --> K["Kestrel HTTPS (ECDSA P-256)"]
  OBS["OBS Browser Source"] --> K
  MCP["Local AI Agent (MCP)"] --> K
  SD["Stream Deck / Hardware"] --> K
  WING["Wingman Peer (E2EE)"] --> K
  K --> GATE["PIN Lockout + IP Blocklist + CSP"]
  GATE --> WS["/ws (Live Telemetry MFD)"]
  GATE --> API["/api/* (REST Commands)"]
  GATE --> MCP_EP["POST /mcp (Loopback, 64 KiB Cap)"]
  GATE --> OVR["/obs-overlay (Read-Only Loopback)"]
  GATE --> HW["/ws/hardware + 144x144 SVG Icons"]
  GATE --> WG["/ws/wing (AES-256-GCM Relay)"]
```

## Quick Pairing: Tablets & Phones (iOS & Android PWA)

1. In Desktop **Settings → Web Server → Network & Access**, pick **`code`** (LAN) or **`vpn`** (Tailscale/ZeroTier/WireGuard).
2. Under **HTTPS Certificate & Security**, click **Export Public `.cer`** (`HUDnopy-WebHUD.cer`) and install it on your device:
   - **Android:** *Settings → Security → Encryption & credentials → Install a certificate → CA certificate*.
   - **iOS / iPadOS:** Install the downloaded profile, then enable *Settings → General → About → Certificate Trust Settings → Full Trust*.
3. Open **Connection & QR**, scan the QR code on your tablet/phone, and enter the 8-digit CSPRNG PIN once.
4. Tap **Install App** (`#btnWebInstallPwa`) or **Add to Home Screen** to launch the full-screen `hudnopy-shell-v2` PWA.

| Access Mode | Interface Bound | Authentication | Recommended Use |
| --- | --- | --- | --- |
| **`local`** | `127.0.0.1` (loopback only) | None (host-only) | Second monitor on the same PC |
| **`code`** | Active LAN interfaces | 8-digit CSPRNG PIN + 5-try IP lockout | Home Wi-Fi tablets & phones |
| **`vpn`** | Selected VPN NIC | 8-digit CSPRNG PIN + IP blocklist | Tailscale / ZeroTier / WireGuard |

---

## Web HUD Parity & Tablet PWA Polish (`Web/`)

Every operational cockpit view (everything outside Desktop-only **Settings**) updates live over WebSocket (`/ws`):
- **14 Compact Header Modules & Tappable KPI Cards:** Includes `44×44` circular gauges (`hullShield`, `fuel`, `cargo`), vertical 3-column `SYS | ENG | WEP` pips, galactic `utcClock`, all 7 tappable Dashboard KPI cards (within the 10 layout-editable Web Dashboard cards), 45-pad diagram, Interactive **2D Orbital / Concentric Orrery System Map**, **3D Route Projector**, **2D Galaxy Heatmap**, **2D Exobiology Sample Radar + Vector Genus Guide**, **Surface Tactical Site Schematics**, Spansh plotters (`2 MB / 1,000 rows` CSV display limit + `#webSpanshAutoCopy` + Route Feeder), **Universal Touch Detail Inspector** with horizontal touch swipe & inline `🤖 Ask COVAS`, WhatsApp-style COVAS chat bubbles + savings badge + active profile badge, floating Level 3 confirmation popup (`#webCovasProposalPopup`), dismissible top alert banner (`#activeAlertBanner`), **Process & Network Health Footer Strip** (`#webProcessHealthStrip`), **5 dynamic accessibility color palettes** (`[data-a11y-mode="high-contrast"]` + CSS variable synchronization), Cockpit Radio FFT + HTTPS browser mirror, and Control Deck with 6-context Auto-Context & double-tap protection (including 2-tap safety confirmation on destructive session/combat/mining resets).
- **Tablet & Mobile Ergonomics:**
  - **Fullscreen (`⛶`) & Smart Screen Wake Lock (`☀`):** Entering fullscreen auto-acquires `navigator.wakeLock` (and cleanly releases it upon exiting fullscreen), while manual Wake Lock (`☀`) stays pinned across transitions and visibility changes.
  - **Differentiated Haptic Feedback (`navigator.vibrate`):** Configurable persisted Deck switch (`#webHapticsToggle`) producing distinct pulses for `tap`, `confirm`, and `warn`.
  - **Notch & Touch Safe Geometry:** `viewport-fit=cover` with `env(safe-area-inset-*)` padding and strict `min-height: 38px` across all buttons, dropdowns, inputs, checkboxes, and manual reconnect badges.
- **Visual Panel Layout Editor (`Web/js/layout-editor.js`):** Pointer-Events drag-and-drop card reordering, step arrows, width toggle, hide/restore tray, multi-tablet presets (`default`, `flight`, `exobio`, `combat`, `?preset=` URL param), per-device `localStorage` persistence, and 1-click **`Copy PC`** import from Desktop (`desktopDashboardLayout`).
- **Cockpit Red Shift & Streamer Privacy:** Toggle low-glare dark-crimson night mode (`body.night-red-shift`, `POST /api/ui/night-mode`) and 1-click privacy redaction (`#btnWebStreamerPrivacy`, `POST /api/privacy/streamer-mode`) directly from the Web MFD header.
- **Installable PWA & Service Worker (`Web/sw.js` — `hudnopy-shell-v2`):** Ships `Web/manifest.json` and 180/192/512 PNG icons (`apple-touch-icon.png`, `icon-192.png`, `icon-512.png`) with `beforeinstallprompt` install button (`#btnWebInstallPwa`). Caches only the **4 public icon assets** (`/icon.svg`, `/icon-192.png`, `/icon-512.png`, `/apple-touch-icon.png`) while passing through authenticated HTML/CSS/JS, `/api/`, `/ws`, and `/login` (returning an empty `503` only on cached-icon miss).

---

## Access Modes & Web Server Management (**Settings → Web Server**)

Controlled by a live status badge (`ACTIVE` / `STOPPED` / `ERROR`), quick toolbar (`🌐`, `📋`, `🔄`, `⏏ Disconnect all`), and **5 exclusive persisted accordions** (Connection & QR, Network & Access, HTTPS Certificate & Security, Connected Devices & IP Blocklist, and **OBS Browser Source Overlay** `/obs-overlay` + `/api/obs-state` opt-in read-only streamer view):

| Accordion | Controls & Security Behavior |
| --- | --- |
| **1. Connection & QR (`ExpWebConnect`)** | Active URL, theme-matched **ISO/IEC 18004 QR code**, 8-digit CSPRNG PIN, and live **Regenerate PIN** (`RegenerateSessionCodeAsync` invalidates existing tokens). In `local` mode (`127.0.0.1`), QR, `.cer` export, and LAN warnings hide automatically. |
| **2. Network & Access (`ExpWebNetwork`)** | Access Mode (`local` loopback only, `code` all LAN interfaces + 8-digit PIN, or `vpn` bound to a selected Tailscale/ZeroTier/WireGuard NIC) + Port (`1024–65535`) with explicit **Apply Port**. |
| **3. HTTPS Certificate & Security (`ExpWebSecurity`)** | Displays SHA-256 fingerprint; 1-click **Trust / Revoke Windows Root Certificate** (`CurrentUser\Root`, purging orphaned leaf certs); **Export Public `.cer`** (`HUDnopy-WebHUD.cer`) for iOS/iPadOS/Android PWA trust. |
| **4. Connected Devices & IP Blocklist (`ExpWebClients`)** | Live `(N)` connected devices table (IP, OS/browser parsed from `User-Agent`, connection time, per-client **Disconnect** & **Block IP** buttons) + expandable **Blocked IPs** panel with **Unblock** / **Unblock all**. |
| **5. OBS Browser Source Overlay & Streamer Privacy (`ExpWebObsOverlay`)** | Opt-in toggle for read-only loopback streamer routes (`/obs-overlay`, `/obs-overlay.js`, `/api/obs-state`) cleanly bypassing LAN PIN auth while blocking all command/mutating routes, **6 localized widget toggles** (`obsWidgetShip`..`obsWidgetRadio`), plus **Streamer Privacy** scope (`global` / `obs-only`) and 5 granular redaction toggles. |

### Forced Disconnect & Session IP Blocklist
- **Disconnect (`1008 PolicyViolation`):** Acquires `SendLock`, sends WebSocket close `1008`, revokes that session token in `WebAccessControl`, and switches the client badge to clickable **`DISCONNECTED ↻`** (suppressing automatic reconnect loops).
- **Block IP (`BlockIpAsync`):** Normalizes IPv4-mapped IPv6 addresses (`::ffff:...`), immediately calls `RevokeTokensForIp` to invalidate every session token belonging to that IP, closes matching WebSockets, and rejects all subsequent HTTP/WS traffic from that IP with **`403 Forbidden`** (`BLOCKED` in Web HUD). Loopback IPs (`127.0.0.1`, `::1`) can never be blocked.

---

## HTTPS Certificates & Defense-in-Depth Transport Hardening

- **Local ECDSA P-256 TLS (`WebHttpsCertificate`):** Serialized under `CertCacheLock`, persisted atomically (`web-certificate.dat`), scoped to localhost + active LAN/VPN IPs, RFC 5480 `DigitalSignature`-only Key Usage with RFC 5280 SKI, and disposing `UserKeySet` handles via `DisposeCachedCertificate()`.
- **Source-Generated Snapshots & Pre-Serialized Section Caching (`WebSnapshotPayload`):** Uses `WebSnapshotJsonContext` with `PreSerializedJson` raw UTF-8 byte caching across **32** static/slow-changing payload sections (`14` language bundles, `engineeringCatalog`, `bindings`, `deckTabs`, `galnetArticles`, `systemMap`, `loadoutLinks`, `unifiedFactions`, `unifiedStations`, `unifiedOnFoot`, `unifiedCarrierInventory`, `radioStations`, `radioPresets`, `activeSpanshRoute`, `engineeringWishlist`, `storedModulesAnalysis`, `passengerAdvisor`, `synthesisAdvisor`, and `unlockRoadmap`), plus source-generated `CoreJsonContext` on `/ws/hardware` (reusable buffer writer) and `/api/hardware/state`.
- **Pre-Compressed Static Assets & Exact ES Module Allowlist (`WebServerService.JsModuleFiles`):** Serves memory-cached Brotli + GZip responses (including `/manifest.json`, PNG icons, and `<link rel="modulepreload">` hints) restricted strictly to the **17 acyclic `/js/` modules**: `state.js`, `utils.js`, `audio-radio.js`, `ws.js`, `covas.js`, `ops-exploration.js`, `ops-tactical.js`, `operations.js`, `detail-popup.js`, `avionics-maps.js`, `ops-immersion.js`, `render-helpers.js`, `render-panels.js`, `render-exploration.js`, `render-operations.js`, `render-core.js`, `layout-editor.js` (plus `app.js` and `obs-overlay.js` — **19 ES modules total**), honoring RFC `Accept-Encoding` `q=0` rejections cleanly.
- **Connection Caps, Body Caps & WebSocket Safety:** Enforces `64` concurrent HTTP connections, `32` global `/ws` connections, `8` `/ws` connections per IP (atomic `_wsSlotLock`), `4,096 B` default request body cap (`2 MiB` explicitly scoped to `/api/route-feeder/import` and `POST /api/ai/voice`), `KeepAliveInterval` (`30 s`) / `KeepAliveTimeout` (`15 s`), per-client bounded latest-frame outbound queues (with split `_pendingRadioSpectrum` / `_pendingAiSpectrum` slots so voice spectrum frames never overwrite radio spectrum frames), close-handshake (`CloseReceived`/`CloseSent`) preservation, post-accept session/blocklist TOCTOU revalidation, UTF-8 `SequenceEqual` frame deduplication, and rejection of unsolicited client WS frames (`1008`).
- **OBS Overlay, Local MCP Server, Hardware API & E2EE Wingman Endpoints:**
  - **Local MCP Server (`POST/GET/DELETE /mcp`):** Strictly opt-in (`EnableMcpServer = false`, `EnableMcpWriteTools = false` read-only by default). Implements JSON-RPC 2.0 on loopback only and negotiates the MCP revision in `initialize` (supports `2025-11-25`, `2025-06-18`, `2025-03-26`, and `2024-11-05`: it echoes the client's requested revision when supported, otherwise answers with `2025-11-25`; an unsupported `MCP-Protocol-Version` header returns `400`, while a missing header is assumed to be `2025-03-26`) with **9 tools** (`get_ship_status`, `get_navigation_and_route`, `get_cargo_and_missions`, `get_session_ledger`, `get_active_alerts`, `get_field_notes`, `search_tactical_encounters`, `search_spansh_factions` via local SQLite FTS5, and opt-in `pin_field_note`) and **3 JSON resources** (`hudnopy://telemetry/{ship-state,alerts,session-ledger}`). Supports **Streamable HTTP SSE Notifications** (`GET /mcp` with `25 s` keep-alive pings, `5 s` write timeout, RFC 9110 `Accept: text/event-stream;q=0` rejection; `DELETE /mcp` returning `204`/`404`) via CSPRNG `Mcp-Session-Id` sessions (`MaxSessions = 16`, `MaxSseClients = 8`, `MaxSseClientsPerSession = 2`), `resources/subscribe`/`unsubscribe`, URI-only `notifications/resources/updated` (preserving Streamer Privacy), and `notifications/tools/list_changed` (`annotations.enabled`). Returns `404` when disabled, rejects cross-origin CSRF (`403`), enforces a per-request `64 KiB` body cap (`413`), and applies `StreamerPrivacyService` redaction to every response.
  - **Prometheus / OpenMetrics (`GET/HEAD /metrics`) & Universal CSV Export (`GET /api/export/{dataset}.csv`):** `/metrics` is strictly opt-in (`EnablePrometheusMetrics = false`), loopback-only OpenMetrics `0.0.4` telemetry with zero PII/high-cardinality labels, `HideCredits` masking, and `-1` sentinels for unavailable hull or SRV ship-fuel/cargo values. `/api/export/{dataset}.csv` exports `jumps`, `exobiology`, `carrier`, `mining`, and `cargo` with a single UTF-8 BOM, RFC 4180 quoting, `CWE-1236` formula neutralization, and strict `HideLocation` / `HideCarrier` / `HideCredits` redaction.
  - **OBS Browser Source Overlay:** Strictly opt-in (`EnableObsOverlay`, returning `404` when disabled), read-only loopback routes (`/obs-overlay`, `/obs-overlay.js`, `/api/obs-state`) using query parameters (`layout`, `show`, `scale`, `bg`), `textContent`-safe DOM writes, `double.IsFinite` telemetry guards, and strict `script-src 'self'` CSP while rejecting all mutating endpoints.
  - **Hardware / OpenDeck API (`/api/hardware/state`, `/api/hardware/icon/{key}`, `/api/hardware/catalog`, `POST /api/hardware/action`, `/ws/hardware`):** Opt-in Stream Deck / OpenDeck / clone telemetry & `144×144` SVG icon server (with separate opt-in `EnableHardwareActions` for loopback-only writes) with atomic connection counters, per-IP caps, session expiry checks, and client blocklist synchronization.
  - **E2EE Wingman Sync Host (`/ws/wing`):** Exposes authenticated WebSocket peer relay for end-to-end `HKDF-SHA256` + `AES-256-GCM` Wingman vitals/target/organic-scan exchange (`EnableWingSync`).
- **Auth, CSRF, Headers & Frontend Hygiene:**
  - Constant-time PIN verification (`CryptographicOperations.FixedTimeEquals`) with **per-IP brute-force lockout** (5 failed attempts → 60 s lockout, IPv6 `/64` prefix bucketing, loopback saturation immunity, bounded 256-IP table failing closed when saturated without evicting locked-out IPs).
  - `HttpOnly; Secure; SameSite=Strict` cookies; `413` payload size cap; strict `JsonValueKind.Object` enforcement (`400` on non-object JSON across mutating endpoints).
  - Emits `Referrer-Policy: no-referrer`, `X-Frame-Options: DENY`, `X-Content-Type-Options: nosniff`, `Cache-Control: no-store`, strict CSP (`default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; connect-src 'self' wss://{Host}; base-uri 'none'; frame-ancestors 'none'; form-action 'self'; object-src 'none'; media-src 'self' https: blob:;` — zero script `'unsafe-inline'`, zero inline HTML `on*=` attributes via unified `data-action` delegation), `Sec-Fetch-Site`, and exact `https://{Host}` `Origin` checks.
  - Protects clients with XSS escaping (`escapeHtml`), `safeHttpsUrl`, `safeCsvCell` neutralization, `safeStorageGet`/`Set`, WebSocket `wsEpoch` teardown guards, and `WebAccessControl` PIN exclusion from all COVAS prompts.

---

## REST & WebSocket Endpoints Overview

<details>
<summary><b>Expand complete REST &amp; WebSocket endpoint reference</b></summary>

- **Core Cockpit, Privacy, Audio & Alerts:** `/api/state`, `/api/command/{actionId}`, `/api/privacy/streamer-mode`, `/api/ui/night-mode`, `/api/radio`, `/api/audio/mixer`, `/api/audio/tts-clip/{id}`, `/api/audio/soundboard/*`, `/api/alerts/dismiss`, `/api/theme`, `/api/deck/auto-context`, `/api/client-error`, `/api/comms/*`, `/ws`
- **COVAS, Vision, Immersion & System:** `/api/ai/ask`, `/api/ai/quick`, `/api/ai/voice`, `/api/ai/vision`, `/api/ai/config-proposal/*`, `/api/cadet-tutor/control`, `/api/vision/*`, `/api/screenshots/discovery-card*`, `/api/accessibility/head-tracking`, `/api/galnet/*`, `/api/galpedia/*`, `/api/galaxy-status/refresh`, `/api/macro/cancel`, `/api/voice-macros`, `/api/logbook/*`, `/api/field-notes/*`, `/api/commanders/*`, `POST /api/journals/archive/run`, `POST /api/journals/archive/restore`, `/api/recorder/*`, `/api/plugins*`, `/api/binds/*`, `/api/system/health*`
- **Navigation, Tactical, Operations, MCP & Hardware:** `/api/spansh/*` (`factions`, `route`, `item`, `trade`, `mining`, `colonisation`, etc.), `/api/surface/*`, `/api/exploration/boxel*`, `/api/exploration/codex-scan`, `/api/exploration/lore-visited`, `/api/buckyball/*`, `/api/route-feeder/*`, `/api/route/system-intel`, `/api/carrier/*`, `/api/outfitting/*`, `/api/ship/autonomy`, `/api/ship/rebuy`, `/api/ship/integrity/*`, `/api/trade/*` (incl. `GET /api/trade/rares/nearby` with `HideLocation` redaction), `/api/materials/*`, `/api/wishlist/*`, `/api/colonisation/raven-sync`, `/api/pips/preset`, `/api/mining/filter`, `/api/mining/respawns`, `/api/tactical/*`, `/api/notoriety/adjust`, `/api/slf-crew/audit`, `/api/combat/post-mortem/clear`, `/api/afk-guardian/control`, `/api/cqc/*`, `/api/emergency/*`, `/api/gcz/*`, `/api/powerplay/tactical`, `/api/wing/status`, `/api/checklist/*`, `/api/community-goals`, `/api/career/trophies`, `/api/controls/trainer`, `/api/export/{dataset}.csv`, `GET /metrics`, `POST/GET/DELETE /mcp`, `/api/hardware/*`, `/ws/hardware`, `/ws/wing`, `/obs-overlay`, `/api/obs-state`

</details>

---

[← Keybindings, Macros & Control Deck](Keybindings-and-Control-Deck.md) | [🏠 Wiki Home](Home.md) | [Frontier cAPI & Opt-In Integrations →](Frontier-cAPI-and-Integrations.md)
