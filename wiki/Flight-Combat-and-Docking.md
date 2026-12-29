# Flight, Combat & Docking

**Contents:** [Ship Vitals & Modules](#ship-vitals-systems--modules-flight) · [45-Pad Locator](#45-pad-starport-landing-pad-locator-dashboard--tts) · [Combat & Tactical](#combat-tactical-systems-wingman-sync--survival-flight--combat) · [Odyssey On-Foot](#odyssey-on-foot-telemetry-flight--on-foot) · [Surface Compass](#spherical-surface-compass--bookmarks-navigation--surface) · [Journal & Analytics](#historical-journal--expedition-analytics-activity--journal)

HUDnopy tracks ship, SRV, Ship-Launched Fighter (SLF), and Odyssey On-Foot telemetry in real time via `Status.json`, `ModulesInfo.json`, and multi-part `Journal` rollover logs (`EliteFileWatcherService`).

---

## Ship Vitals, Systems & Modules (**Flight**)

- **Status & Resources (`status-resources`):** High-contrast circular gauges (`ShipVitalsGaugeControl` on Desktop & `buildWebVitalsSvg` on Web) displaying live **Hull integrity %** (*floor-not-zero* rounding: `39.7% → 39%`, `<1% → 1%`, with exact **1-decimal `0.#%`** precision inside the Touch Detail Inspector), **Shields state**, **Main & Reservoir fuel (`t`)**, and **Cargo hold (`t`)** over subtle themed ship/SRV/on-foot vector backdrop icons.
- **Ship Systems (`ship-systems`):** Status chips (*Landing Gear*, *Cargo Scoop*, *Flight Assist*, *Hardpoints*, *Supercruise*, *Silent Running*, *Analysis Mode*, *Night Vision*, *Overheating*, *Fuel Scoop*), Power Distributor (`SYS | ENG | WEP` half-pips), thermal/speed/pip telemetry, and active ship identity.
- **Modules & Vehicles (`ship-modules`):** Lists every equipped slot from `Loadout` + live power/priority updates from `ModulesInfo.json` (preserving unpowered/disabled slots cleanly instead of deleting them), localized official module names across all 6 languages (`ModuleDisplayCatalog`), and SRV / SLF deployment status.
- **1-Click EDSY & Coriolis Ship Loadout Export (`ShipLoadoutExportService`):**
  - Exports the active ship `Loadout` (stripping cosmetic paintjobs/decals/livery slots) as GZip+Base64 compressed `https://` links for **EDSY** or **Coriolis** (usable from *Flight → Modules*, Dashboard Commander KPI popup, or COVAS `[[ACTION:EXPORT_SHIP|...]]`).
  - Both Desktop (`OpenExternalLoadoutUrl`) and Web HUD validate the `https://` URL and automatically copy the URL to the clipboard whenever it exceeds **2,000 characters**.

---

## 45-Pad Starport Landing Pad Locator (**Dashboard** & **TTS**)

When `DockingGranted` arrives at a rotational starport (`Coriolis`, `Orbis`, or `Ocellus` — verified explicitly as a valid starport), `LandingPadLocatorService` maps all **45 official docking pads** using the canonical **`4, 4, 2, 5` ring layout** (with green mail-slot entry lights on starboard/right):
- Displays an interactive **clock-hour & bay-depth diagram** on both Desktop and Web Dashboard (e.g., *Pad 14 [L] · 02:00 Right · Far Row*).
- Optionally announces spoken docking guidance via Piper TTS / SAPI (*"Pad 14, two o'clock, far row"*), and clears the card automatically on **Undocked** or **`FSDJump`**.

---

## Combat, Tactical Systems, Wingman Sync & Survival (**Flight → Combat**)

Unlike external overlays, Combat, Powerplay, Wing Sync, and Emergency Survival live directly inside **`Flight → Combat`** across Desktop WPF and the Web HUD:

- **Live Target Telemetry (`ShipTargeted`):** Pilot name, combat rank, ship hull model, legal status (*Wanted* / *Clean*, firing `wanted-target` if bounty `>= 200,000 CR`), `target-massacre` and `target-known-pilot` tactical alerts, active shield & hull integrity %, and targeted subsystem — resets cleanly between targets so stale bounties never leak.
- **Combat Session Stats:** Tracks kills, claimed bounty credits, credits/hour, and Combat Zone bonds with **2-tap confirmation reset** in the Web HUD.

### Zero-LLM PIP Advisor (`PipAdvisorEngine`)
Purely advisory (never injects unprompted keypresses) with 4 deterministic vital rules (`pip-advisor` alerts, `15 s` under-attack window) and **6 1-tap quick presets** (`combat`, `tank`, `escape`, `explore`, `mining`, `balanced` via Desktop or `POST /api/pips/preset`):
1. **`shields-down-flee` (Urgency 3):** Threatened, shields down, hull `< 60%`, `ENG < 3` → recommends `escape` (`0-4-2` / `2-4-0`).
2. **`under-fire-low-sys` (Urgency 2):** Threatened, shields up, `SYS < 3` → recommends `tank` (`4-1-1`).
3. **`overheat-high-wep` (Urgency 2):** Overheating with `WEP >= 3` → recommends `balanced` (`2-2-2`).
4. **`hardpoints-no-wep` (Urgency 1):** Hardpoints deployed, `WEP < 1`, not overheating → recommends `combat` (`2-0-4`).

### Tactical Encounters & Pilot Watchlist (`TacticalEncounterService`)
- Persists an atomic JSON LRU store (max **`5,000` entries** in `%AppData%\HUDnopy\tactical-encounters.json`, zero native SQLite dependency) logging `ShipTargeted` per-lock sightings, `Interdicted` attackers, and confirmed kills.
- Assign local Watchlist tags (**`Hostile`**, **`Ganker`**, **`Ally`**) + custom notes (`POST /api/tactical/watchlist`), cross-matching **Massacre Stack targets** automatically (`IsMassacreTarget` + `target-massacre` / `target-known-pilot` alerts).
- Supports CSV import (capped at `2,000` rows) and CWE-1236 formula-safe CSV export (`GET /api/tactical/encounters/export`).

### Powerplay 2.0 Tactical (`PowerplayTacticalService`)
- Tracks Powerplay 2.0 cumulative rank thresholds (`15,000 + (rank - 5) × 8,000` for rank `>= 5`), live merits/hour, **Thursday `07:00 UTC`** weekly cycle tallies, system tactical role (**`reinforce`** / **`undermine`** / **`acquire`**), and deterministic activity recommendations.
- Injected dynamically into COVAS context and exposed at `GET /api/powerplay/tactical`.

### Encrypted Wingman Sync (`WingSyncService`)
Opt-in squad telemetry sharing (**ship vitals**, **combat target**, and live **`ScanOrganic` Exobiology sightings**) secured end-to-end:
- **Cryptography:** `HKDF-SHA256` key derivation + **`AES-256-GCM`** with envelope version (`v`) and timestamp (`ts`) bound into AAD, `4,096 B` max frame size, **`±90 s` clock-skew** tolerance, a **`256`-nonce anti-replay cache**, independent `RandomNumberGenerator`-backed Room IDs, and `CryptographicOperations.ZeroMemory` clearing of plaintext buffers. Room secret key (`WingSyncSecretKey`) is stored DPAPI-encrypted.
- **Modes & Transport Security:**
  - **Host (`WS /ws/wing`):** Embedded Kestrel WebSocket server supporting up to `MaxHostPeers = 8`, `30 s` idle timeout, `4 s` heartbeat, and `SHA-256` certificate pinning.
  - **Client / Relay:** Connects to a Host or relay (`wss://`, or private loopback/RFC1918/Tailscale `ws://`), enforcing TLS `WingSyncCertFingerprint` verification when pinned (`GET /api/wing/status`).

### Anti-Xeno (AX) Tactical Assistant (`AntiXenoTacticalService`)
- Tracks kills across **7 payout-calibrated Thargoid variants** (`Scout`, `Hunter`, `Cyclops`, `Basilisk`, `Medusa`, `Orthrus`, `Hydra`).
- Emits priority caustic damage alerts (`12 s` cooldown, auto-cleared on overheat decontamination, docking, or repair) and **Shutdown Field / EMP surge** banners (`12 s` expiry, `8 s` cooldown) when `EnableAxTacticalAlerts` is enabled, plus zero-LLM voice `ax status` and `/api/tactical/ax*`.

> [!IMPORTANT]
> **Canopy Breach & Code Red Safety:** When your canopy breaches, HUDnopy pins the grade-calibrated O₂ countdown to the Tactical Mini-Overlay and generates ready-to-paste **Fuel Rats / Hull Seals** distress details including **Code Red** main-menu log-out guidance.

### Canopy Breach Protocol, Emergency Rescue & Ground Conflict Zones
- **Canopy Breach Protocol (`CanopyBreachProtocolService`):** Calibrates remaining emergency O₂ countdown strictly to equipped Life Support grade (**A: `25:00` · B: `15:00` · C: `10:00` · D: `07:30` · E: `05:00`**), counts available **`2 Iron + 1 Nickel`** synthesis charges (auto-resetting timer on `Synthesis` *"Life Support"*), protects the critical banner + Mini-HUD overlay timer, and queries opt-in nearest **Spansh `"repair"` docks** with single-jump reachability (`/api/emergency/*`).
- **Emergency Rescue (`EmergencyRescueService`):** Generates ready-to-paste **Fuel Rats** and **Hull Seals** distress templates (CMDR, system, nearest body, game mode, Hull/Fuel %) with automatic **Code Red** O₂ main-menu log-out guidance.
- **Ground Conflict Zone Tracker (`GroundConflictZoneService`):** Monitors Frontline Solutions `DropshipDeploy`, on-foot `FactionKillBond` credits/hour, win/loss rounds, and `90 s` idle dropship/relog reminders (`/api/gcz/*`).

### Combat Post-Mortem, Notoriety, SLF Crew, AFK Guardian & CQC / Arena
- **Combat Post-Mortem Report (`CombatPostMortemService`):** Maintains a rolling **120 s combat window** (`UnderAttack`, `ShieldState`, `HullDamage`, `HeatDamage`, `CockpitBreached`, `Died`, `Resurrect`) sequencing degraded `<85%` modules and capturing pre-death unsold cartography/exobiology, bounties, and rebuy losses (`combat-postmortem.json`, `POST /api/combat/post-mortem/clear`).
- **Active-Play Notoriety Timer & Interstellar Factors (`NotorietyTrackerService`):** Counts down the **2 h per Notoriety point** decay strictly while *Elite Dangerous* is running (`IsGameDetected`), syncs `CommitCrime`/`Statistics`, provides `+/-1`/Reset calibration (`POST /api/notoriety/adjust`), and offers 1-tap nearest Interstellar Factors lookups.
- **SLF Crew Tracker & Wage Auditor (`SlfCrewTrackerService`):** Audits historical NPC crew wages, rank progression, and fighter launches/losses transparently across loose `.log` files and monthly `.zip` archives (`POST /api/slf-crew/audit`), and raises visual + TTS undock warnings when a Fighter Hangar is fitted without an active NPC pilot.
- **AFK Guardian Mode (`AfkGuardianService`):** Monitors `ShieldState` collapse, `HullDamage`, `FighterDestroyed`, `Interdicted`, weapon/turret ammo depletion, limpet exhaustion, and hysteretic low-fuel threshold while armed, pulsing repeating high-priority acoustic/TTS/plugin alarms (`POST /api/afk-guardian/control`).
- **Dedicated CQC / Arena Tracker (`CqcTrackerService`):** Tracks `Statistics.CQC`, rank/progress, live `LoadGame(CQC)` kill streaks, ZIP-aware historical audits (`POST /api/cqc/audit`), and manual match/map logs (`POST /api/cqc/match`).

### Local Chat Translator & Comms Quick-Reply Panel (`CommsHubService`)
- Filters player `ReceiveText` channels (ignoring `$` NPC canned lines) and supports strictly opt-in AI translation into your active HUD language (`"SAME"` skips same-language lines) with optional TTS readout (`EnableCommsTranslator`, `CommsTranslatorSpeakTts`).
- Provides touch-friendly quick-reply presets and voice triggers (e.g., `"send salute"`) transmitted via Unicode `SendInput` (`QuickCommsPanel` focus with CR/LF sanitization) across Desktop `ActivityView` (`CommsHubCard`) and Web HUD (`#webCommsHubCard`, `POST /api/comms/quick-reply`, `POST /api/comms/settings`). Uses your configured [COVAS AI provider](COVAS-AI-and-Voice.md) when translation is enabled.

### Community Goals Evolution & Career Trophies
- **Community Goals (`CommunityGoalItem`):** Displays `PlayerPercentileBand`, `PlayerInTopRank`, `TierReached` / `TopTierName`, `NumContributors`, live `RemainingDisplay`, and cargo-aware `HaulEstimateDisplay` (`GET /api/community-goals`).
- **Career Trophies & 2D Milky Way Heatmap (`ExpeditionAnalyticsService.AnalyzeTrophiesAndHeatmapAsync`):** Scans historical Journal logs (cached cleanly per file) to award 5 personal trophies (*Farthest from Sol*, *Max Gravity Landed*, *Largest Single Payout*, *Longest Jump*, *Most Visited System*) alongside an interactive **`1,000 × 1,000 Ly` 2D Galaxy Heatmap** (`GET /api/career/trophies`).

---

## Odyssey On-Foot Telemetry (**Flight → On-Foot**)

Parses live `Status.json` Odyssey fields (`Oxygen`, `Health`, `Temperature`, `Gravity`, `SelectedWeapon`) alongside **Ship Locker & Backpack (`Backpack.json`)**:
- Multi-latch safety tracking feeds `odyssey-vitals` (low O₂/HP/extreme heat/cold), `odyssey-temp-warn` (preventive surface cold/heat alerts), and `odyssey-combat-alert` (suit shields down or On-Foot Conflict Zone).

---

## Spherical Surface Compass & Bookmarks (**Navigation → Surface**)

When approaching or landing on a planet (`HasLatLong` in `Status.json`):
- **Live Bearing, Pitch & Distance (`SurfaceNavigationService`):** Computes true great-circle **spherical distance** (`m` / `km` / `Mm`) and positive **`0°–359°` compass heading** (`SurfaceHsiCompassControl` with `double.IsFinite` safety) toward any target latitude/longitude (`[-90..90]`, `[-180..180]`), synchronized identically in Desktop and Web HUD.
- **1-Click Target Last Exo Sample:** Immediately plots your Surface Compass toward the previous Exobiology sample coordinate to navigate outside the genus's Clonal Colony Range (`CCR`).
- **Saved Surface Bookmarks:** Store up to **200** named planetary coordinates (`120`-char cap, synced with `ConfigService.StateSyncRoot`), save them hands-free via COVAS (`[[ACTION:BOOKMARK|...]]`), and target them in 1 tap from Desktop or Web HUD.

---

## Historical Journal & Expedition Analytics (**Activity → Journal**)

- **Multi-Part Journal Rollover Continuity:** Drains trailing events seamlessly across `Journal.*.01.log` → `Journal.*.02.log` rollovers without losing session profit, materials, or system state, while ignoring stale snapshots on folder switches.
- **Journal History Viewer & Safe Export:** Searchable per-session log viewer supporting **JSON** and **CSV** export — both Desktop and Web neutralize leading spreadsheet formula triggers (`=`, `+`, `-`, `@`, `\t`, `\r`, `\n` prefixed with `'` before quoting, protecting against **CWE-1236**). Alongside the journal viewer, **Universal CSV Export (`UniversalCsvExportService`)** exports `jumps`, `exobiology`, `carrier`, `mining`, and `cargo` datasets with a single UTF-8 BOM and strict `HideLocation` / `HideCarrier` / `HideCredits` redaction.
- **Flight Safety Copilot (`FlightSafetyCopilotService`) & Search and Rescue (`SearchAndRescueService`):** Tracks real-time **Supercruise Overdrive (SCO)** fuel burn (`T/s`), jump-reserve runway, and rapid `HeatWarning` events; emits **`srv-copilot`** warnings for SRV auto-dismiss distance (`1,700 m` / `1,920 m`), low fuel, and cargo transfer reminders before boarding; escalates accidental **Silent Running** to `Critical` outside combat, illicit smuggling, hardpoints, supercruise, or station approaches; counts **SAR salvage** (occupied/damaged pods, black boxes, Thargoid tissue/pods/bio-storage) with Spansh `search_and_rescue` station lookup; and warns docked pilots before **Thursday `07:00 UTC` non-carrier Megaship maintenance jumps**.
- **Historical Expedition Analytics & Career Trophy Heatmap (`ExpeditionAnalyticsService`):** Analyzes your entire Journal folder (scoped cleanly by **Multi-CMDR `FID`**) for total systems visited, light-years jumped, best jump, bodies scanned/mapped, organic species sold (`BioData[].Value + Bonus`), trading net, galactic exploration **Career Trophies & 2D Heatmap**, and system logbook searches — with **1-click Markdown Expedition Report export**.

---

[← Cockpit UI & Navigation Guide](Cockpit-UI-Guide.md) | [🏠 Wiki Home](Home.md) | [Exploration, 2D Map & Exobiology →](Exploration-Map-and-Exobiology.md)
