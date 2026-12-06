# Flight, Combat & Docking

HUDnopy tracks ship, SRV, Ship-Launched Fighter (SLF), and Odyssey On-Foot telemetry in real time via `Status.json`, `ModulesInfo.json`, and multi-part `Journal` rollover logs (`EliteFileWatcherService`).

---

## Ship Vitals, Systems & Modules (**Flight**)

- **Status & Resources (`status-resources`):** High-contrast circular gauges (`ShipVitalsGaugeControl` on Desktop & `buildWebVitalsSvg` on Web) displaying live **Hull integrity %**, **Shields state**, **Main & Reservoir fuel (`t`)**, and **Cargo hold (`t`)** over subtle themed ship/SRV/on-foot vector backdrop icons.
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

## Combat, Target Scan & Massacre Stack Tracker (**Flight → Combat**)

Unlike external overlays, Combat telemetry lives directly inside **`Flight → Combat`** across Desktop and Web HUD:
- **Live Target Telemetry (`ShipTargeted`):** Pilot name, combat rank, ship hull model, legal status (*Wanted* / *Clean*, triggering `wanted-target` alert if bounty `>= 200,000 CR`), active shield & hull integrity %, and targeted subsystem — resets cleanly between targets so stale bounties never leak.
- **Combat Session Stats:** Kill counter, combat bonds, bounties earned, and session duration (resettable anytime from UI — with 2-tap confirmation on Web HUD — or COVAS `[[ACTION:RESET_SESSION|combat]]`).
- **Massacre Stack Tracker:** Aggregates active pirate/faction massacre missions per target faction so you can stack wing/solo missions cleanly without over-committing kills to one faction.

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
- **Journal History Viewer & Safe Export:** Searchable per-session log viewer supporting **JSON** and **CSV** export — both Desktop and Web neutralize leading spreadsheet formula triggers (`=`, `+`, `-`, `@`, `\t`, `\r` prefixed with `'` before quoting, protecting against **CWE-1236**).
- **Historical Expedition Analytics (`ExpeditionAnalyticsService`):** Analyzes your entire Journal folder for total systems visited, light-years jumped, best jump, bodies scanned/mapped, organic species sold (`BioData[].Value + Bonus`), trading net, and system logbook searches — with **1-click Markdown Expedition Report export**.
