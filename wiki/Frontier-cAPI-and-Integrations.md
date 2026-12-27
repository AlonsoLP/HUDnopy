# Frontier cAPI & Opt-In Integrations

> [!IMPORTANT]
> **Strict Opt-In & Streamer Privacy:** All external services in HUDnopy start **disabled** with **zero outbound network traffic** (enforced automatically by CI Test Suite #19). Disabling an integration clears its cached external telemetry, and enabling global **Streamer Privacy Mode** automatically pauses live uploads and notifications across **EDDN, EDSM, Inara, Canonn, Raven Colonial, Discord, and Mobile Push**.

---

## Official Frontier Companion API (cAPI)

### OAuth 2.0 + PKCE Security (`FrontierCapiService`)
- **Direct PKCE Auth:** Connects directly to `auth.frontierstore.net` using `S256` PKCE and [`docs/callback.html`](https://github.com/AlonsoLP/HUDnopy/blob/main/docs/callback.html) + `docs/callback.js` (`noindex, nofollow`, strict `Content-Security-Policy`, anti-framing guard, strict `<port>.<nonce>` `state` regex validation without fallback port forwarding, and `code`/`state`/`error`/`error_description` query allowlisting).
- **Windows DPAPI Token Storage:** Saves OAuth refresh/access tokens encrypted via **Windows DPAPI (`CurrentUser`)** inside `frontier_capi.dat`, immediately zeroing plaintext byte arrays in memory and guarding `Disconnect()` vs concurrent `401` token refreshes with `_authEpoch`.
- **Resilience:** Aborts remaining calls immediately on HTTP **`418` (*Maintenance*)** or **`429` (*Rate Limit*)**, invalidates permanently rejected `invalid_grant` refresh tokens cleanly, and reconciles cAPI Carrier/Market/Shipyard/Profile/Journal data cleanly with fresher local Journal telemetry (`localCarrierFresh` checks).

---

## Opt-In Community & Galaxy Integrations

Third-party API keys, tokens, PSKs, and webhook URLs are **encrypted at rest in `config.json` via Windows DPAPI** (`dpapi:<base64>`) and redacted automatically from logs, Support ZIPs, and COVAS config audits.

| Integration | Scope, Legacy Guards & Hardening |
| --- | --- |
| **1. EDDN (`eddn.edcd.io`)** | Relays **14 official schemas** (`journal/1`, `commodity/3`, `outfitting/2`, `shipyard/2`, `fssdiscoveryscan/1`, `fssallbodiesfound/1`, `fssbodysignals/1`, `scanbarycentre/1`, `navroute/1`, `navbeaconscan/1`, `dockinggranted/1`, `fcmaterials_journal/1`, `approachsettlement/1`, `codexentry/1`), stripping personal flags/`Lat`/`Lon`, skipping empty `NavRoute`, and committing SHA-256 deduplication fingerprints strictly after HTTP `2xx`. |
| **2. EDSM** | Bidirectional commander sync (blocked automatically in **Legacy/Beta** sessions), automatic **Shipyard fallback**, system traffic/deaths/factions intel, discovery badges, and system notes via HTTPS POST. |
| **3. Inara** | Commander profile, Squadron/Allegiance, Community Goals fallback, and event sync (blocked automatically in **Legacy/Beta**), dropping poison batches instead of looping forever and enforcing `429`/`5xx` cooldowns. |
| **4. Spansh** | System body/station enrichment (`EnableSpanshSystemData` + L1/L2 GZip LRU cache under `Spansh/systems/`), **7-mode Route Plotter**, opt-in offline **`factions.json.gz`** index (`SpanshFactionsDumpService`), Services, Ships/LYR, Bodies, Carriers, Trade, Mining, and Colonisation queries. |
| **5. Official EDCD BGS Tick Detector + EliteBGS v5** | Tracks live galaxy BGS Tick primarily via **`https://tick.edcd.io/api/tick`** (with `elitebgs.app` fallback), plus **EliteBGS v5 Post-Tick Watchlist** tracking influence deltas, state transitions, conflicts, and `+24h` UTC tick countdowns. |
| **6. Ardent Insight Market API** | Live commodity Best Sell / Best Buy offers with strict HTTP `404` fallback and corrupt-JSON cache protection. |
| **7. EDAstro DSSA** | Fetches nearest deep-space DSSA Fleet Carriers from EDAstro's daily POI dataset (**`https://edastro.com/mapcharts/files/edsmPOI.csv`** via RFC-4180 CSV parsing) sorted by 3D distance. |
| **8. Canonn R&D** | Opt-in scientific exobiology/biological discovery telemetry relay (**`https://us-central1-canonn-api-236217.cloudfunctions.net/postEvent`**) with bounded burst concurrency. |
| **9. Discord (IPC Rich Presence + Webhooks)** | Local async **Named Pipe** Rich Presence plus HTTPS Webhook embeds (incl. Pioneer Finds & Screenshot Manager PNG/JPEG uploads) strictly validated to `/api/webhooks/` URLs with redirects disabled and `429` throttling. |
| **10. Galpedia** | Curated offline Elite lore + opt-in Wikipedia/Inara lookup strictly enforcing HTTPS domain allowlists (`wikipedia.org`, `inara.cz`), atomic `.tmp` cache writes, and transient-failure cache skipping. |
| **11. Raven Colonial** | Opt-in Colonisation project & material sync with DPAPI-encrypted `rcc-key` (`SecretInputBox` + log redaction), `_syncGate` serialization, atomic `/last` conditional stamp check, `15 s` manual + `429` cooldowns, and auto-contribution on `ColonisationContribution`. |
| **12. Mobile Push (ntfy / Telegram)** | Opt-in DPAPI-protected alerts (`PushNtfyToken`, `PushTelegramBotToken`) with SSRF validation (`TryValidateNtfyUrl`), covering **5 triggers**: Fleet Carrier jumps, low Tritium (`50–1,000 t` + `50 t` hysteresis), COVAS timer completion, valuable ELW / Exobiology discoveries, and EliteBGS conflicts. |

---

## Live External Services LED Monitor, Anti-Spam Cooldowns & Isolation

- **Simplified Settings → Integrations UX:** All 9 integration cards (`ExpInt*`) display right-aligned `ON` / `OFF` header badges (`RefreshIntegrationHeaderBadges`). Frontier cAPI uses fixed standard PKCE/port defaults, and EDSM / Inara detect your active Commander automatically from live Journal telemetry without manual CMDR fields or legacy cross-service buttons.
- **Core Anti-Spam Rate Limiting & UI Countdowns:** Manual action buttons enforce Core-layer cooldowns (`60 s` Frontier cAPI, Inara CGs & Spansh Factions Dump; `35 s` Inara sync; `30 s` Inara profile & EliteBGS manual refresh; `15 s` EDSM sync & Raven Colonial forced sync; `10 s` Discord & Mobile Push test notifications) with synchronized live **`⏳ Xs`** UI countdown locks.
- **Bottom Status Bar LEDs & Startup Retry:** Real-time connection LEDs for enabled services; clicking any service opens its metrics in the **Touch Detail Inspector** with a 1-tap refresh trigger. Startup and `LoadGame` schedule one cancellable `15 s` delayed retry if slow logins initially left data empty.
- **Zero-Egress Replay (`IsReplay`) & Multi-CMDR (`FID`) Isolation:** Flight Recorder playback cleanly suppresses all outbound uploaders (`EDDN`, `EDSM`, `Inara`, `RavenColonial`, `Discord`, `MobilePush`), and switching active Commander (`FID`) resets community sync pipelines cleanly without mixing histories.
- **Transient Error Hygiene (`ExternalFailure`) & Per-Host HTTP Circuit Breaker (`HttpCircuitBreaker`):** Network timeouts, DNS outages, or upstream `5xx` errors log at `INFO` level so brief external downtime never falsely lights up the bottom-bar `🐛` bug indicator. All external `HttpClientHeaderDefaults` clients wrap `TransientHttpRetryHandler` inside a zero-dependency per-host circuit breaker (`Closed` / `Open` / `HalfOpen` single-flight probe skipping retries via `HUDnopy.CircuitProbe`, bounded `128`-host registry, exponential cooldown `45s → 90s → 180s`, `Retry-After` honoring capped at `180s`, handler-internal timeout enforcement, and loopback bypass). `SystemHealthMonitorService` opts out so live Frontier status probes always execute.

---

[← Web HUD, PWA & Network Security](Web-HUD-and-Security.md) | [🏠 Wiki Home](Home.md) | [Diagnostics & Troubleshooting →](Diagnostics-and-Troubleshooting.md)
