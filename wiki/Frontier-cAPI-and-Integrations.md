# Frontier cAPI & 10 Opt-In Integrations

All external services in HUDnopy are **strictly opt-in** (disabled in default `AppConfig`) and produce **zero outbound network traffic** when turned off (enforced automatically by CI Test Suite #19). Disabling an integration also clears its cached external telemetry cleanly.

---

## Official Frontier Companion API (cAPI)

### OAuth 2.0 + PKCE Security (`FrontierCapiService`)
- **Direct PKCE Auth:** Connects directly to `auth.frontierstore.net` using `S256` PKCE and [`docs/callback.html`](https://github.com/AlonsoLP/HUDnopy/blob/main/docs/callback.html) + `docs/callback.js` (`noindex, nofollow`, strict `Content-Security-Policy`, anti-framing guard, strict `<port>.<nonce>` `state` regex validation without fallback port forwarding, and `code`/`state`/`error`/`error_description` query allowlisting).
- **Windows DPAPI Token Storage:** Saves OAuth refresh/access tokens encrypted via **Windows DPAPI (`CurrentUser`)** inside `frontier_capi.dat`, immediately zeroing plaintext byte arrays in memory and guarding `Disconnect()` vs concurrent `401` token refreshes with `_authEpoch`.
- **Resilience:** Aborts remaining calls immediately on HTTP **`418` (*Maintenance*)** or **`429` (*Rate Limit*)**, invalidates permanently rejected `invalid_grant` refresh tokens cleanly, and reconciles cAPI Carrier/Market/Shipyard/Profile/Journal data cleanly with fresher local Journal telemetry (`localCarrierFresh` checks).

---

## All 10 Opt-In Community & Galaxy Integrations

Third-party API keys and Discord Webhook URLs are **encrypted at rest in `config.json` via Windows DPAPI** (`dpapi:<base64>`) and redacted automatically from logs, Support ZIPs, and COVAS config audits.

| Integration | Scope, Legacy Guards & Hardening |
| --- | --- |
| **1. EDDN (`eddn.edcd.io`)** | Relays **14 official schemas** (`journal/1`, `commodity/3`, `outfitting/2`, `shipyard/2`, `fssdiscoveryscan/1`, `fsssignaldiscovered/1`, `fssbodysignals/1`, `scanbarycentre/1`, `navroute/1`, `navbeaconscan/1`, `dockinggranted/1`, `dockingdenied/1`, `approachsettlement/1`, `codexentry/1`), stripping personal flags/`Lat`/`Lon`, skipping empty `NavRoute`, and committing SHA-256 deduplication fingerprints strictly after HTTP `2xx`. |
| **2. EDSM** | Bidirectional commander sync (blocked automatically in **Legacy/Beta** sessions), automatic **Shipyard fallback**, system traffic/deaths/factions intel, discovery badges, and system notes via HTTPS POST. |
| **3. Inara** | Commander profile, Squadron/Allegiance, Community Goals fallback, and event sync (blocked automatically in **Legacy/Beta**), dropping poison batches instead of looping forever and enforcing `429`/`5xx` cooldowns. |
| **4. Spansh** | System body/station enrichment (strictly gated on `EnableSpanshSystemData`), **7-mode Route Plotter**, Services, Ships/LYR, Bodies, Carriers, Trade, Mining, and Colonisation queries with bounded reads & 250-entry TTL caches. |
| **5. Official EDCD BGS Tick Detector + EliteBGS v5** | Tracks live galaxy BGS Tick primarily via **`https://tick.edcd.io/api/tick`** (with `elitebgs.app` fallback), plus **EliteBGS v5 Watchlist** tracking influence, active states, conflicts (`_notifiedConflicts`), and `+24h` UTC tick countdowns. |
| **6. Ardent Insight Market API** | Live commodity Best Sell / Best Buy offers with strict HTTP `404` fallback and corrupt-JSON cache protection. |
| **7. EDAstro DSSA** | Fetches nearest deep-space DSSA Fleet Carriers sorted by 3D distance (filtering out incomplete records missing finite 3D coords instead of defaulting to `0,0,0`). |
| **8. Canonn R&D** | Opt-in scientific exobiology/biological discovery telemetry relay with bounded burst concurrency. |
| **9. Discord (IPC Rich Presence + Webhooks)** | Local async **Named Pipe** Rich Presence (*system, ship, activity, timestamps*) plus HTTPS Webhook embeds (*First Footfall / ELW*, *Carrier Jump*, *BGS Alert*) strictly validated to `/api/webhooks/` URLs with HTTP redirects disabled (`AllowAutoRedirect = false`) and serialized `429` throttling. |
| **10. Galpedia** | Curated offline Elite lore + opt-in Wikipedia/Inara lookup strictly enforcing HTTPS domain allowlists (`wikipedia.org`, `inara.cz`), atomic `.tmp` cache writes, and transient-failure cache skipping. |

---

## Live External Services LED Monitor & Startup Sync

- **Bottom Status Bar LEDs:** Real-time connection LEDs for enabled services; clicking any service opens its sync/cache breakdown in the **Touch Detail Inspector** with a 1-tap refresh trigger.
- **Cancellable Startup / LoadGame Retry:** Synchronizes all enabled integrations automatically on startup and live `LoadGame`, scheduling one cancellable `15 s` delayed retry (`_windowLifetimeCts.Token`) if slow initial logins left an integration empty.
- **Transient Error Hygiene (`ExternalFailure`):** Network timeouts, DNS outages, or upstream `5xx` errors log at `INFO` level so brief external downtime never falsely lights up the bottom-bar `🐛` bug indicator.
