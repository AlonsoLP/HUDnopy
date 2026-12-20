# Exploration, 2D Orbital Map & Exobiology

**Contents:** [2D Map, Orrery & 3D Route](#interactive-2d-orbital-system-map-concentric-orrery--3d-route-projector-navigation--exploration) · [Exobiology Radar & 21 Genera](#2d-exobiology-sample-radar-navigation--surface) · [Anomaly & HGE Predictor](#automatic-anomaly--g5-hge-predictors-explorationanomalyengine-expanomalypredictor) · [Surface Tactical Sites](#offline-surface-tactical-site-schematics-8-layouts) · [Glide, Codex, Lore & Discovery Cards](#planetary-glide-helper-route-feeder-exobiology-visual-guide-logbook--screenshots) · [Cartographics Formulas](#universal-cartographics-payout-formulas-explorationvalueestimator)

HUDnopy combines live local FSS/DSS Journal scans with opt-in **Spansh** and **EDSM** system data inside an interactive 2D system visualizer, a heading-up Exobiology diversity radar, and precision payout estimators.

---

## Interactive 2D Orbital System Map, Concentric Orrery & 3D Route Projector (**Navigation → Exploration**)

- **Schematic Mode, Concentric Orrery 2D & 7 Filter Chips (`SystemMapLayoutBuilder` + `SystemMap2DControl`):** Switch seamlessly between the hierarchical orbital tree layout and a concentric distance-scaled **2D Orrery** with **7 live body filter chips** (`All`, `Bio`, `Geo`, `TF`, `Pristine`, `Stations`, `High-G`) and semantic node badges (`GEO`, `TF`, `PRIS`, `💎`, `🧬`).
- **Interactive 3D Route & Star Environment Projector (`RouteStarMapControl` / `#webRouteStarMapCanvas`):** Zero-dependency rotatable X/Y/Z projection of `NavRoute.json` or synced **Spansh** routes showing KGBFOAM/Neutron/Dry-streak indicators, your recent visited trail, and nearest **DSSA** Fleet Carriers.
- **Procedural Boxel Survey (`BoxelSurveyService`):** Decodes procedural system mass codes **`a–h`** (`10` to `1,280 Ly` boxel cubes: `a=10, b=20, c=40, d=80, e=160, f=320, g=640, h=1280`), profiles expected stellar/bio yields, tracks Helium-rich gas giants (`>= 29% He`), scans local Journal logs **and archived monthly `.zip` journals transparently** (`60` default, `1–150` max files), copies next sequential candidates, and supports opt-in **Spansh** unvisited existence checks (`POST /api/exploration/boxel-check`).
- **True Orbital Tree Layout:**
  - Renders root stars, **pure companion letter stars** (e.g., *Sirius B*), binary star parent brackets, planets, moons, and **L-shaped nested sub-moons** directly from Elite Dangerous `Scan` `Parents` chains.
  - Handles multi-word systems cleanly (accurate boundary prefix stripping so `HIP 366010` never mangles), protects against cyclic parent chains, sorts siblings deterministically by `BodyID`, and unifies Local Journal + Spansh + EDSM bodies **without duplicates**.
- **Astronomical Classifications & Visuals:**
  - Color-coded star/planet palettes, atmospheric haze rings, tilted planetary rings, terraformable (`💎`) and bio-signal (`🧬`) indicators.
  - Accurately classifies **`SupermassiveBlackHole`** (e.g., *Sagittarius A\**), Wolf-Rayet subtypes (**`W`**, **`WN`**, **`WNC`**, **`WC`**, **`WO`**), **`Earthlike body`** / **`Earth-like world`**, Water Worlds, and Ammonia Worlds, and preserves surface materials & atmosphere composition across secondary scans.
  - Clicking any body row/node opens the **Universal Touch Detail Inspector** showing orbital eccentricity to 3 decimals (`0.###`), gravity (`G`), surface temperature (`K`), volcanism, rings, stations, discovery state, estimated credits, and inline `🤖 Ask COVAS`.

---

## 2D Exobiology Sample Radar (**Navigation → Surface**)

The **2D Exobiology Sample Radar** (`ExobiologyRadarControl` on Desktop & SVG radar on Web HUD) projects up to 3 collected genetic sample coordinates relative to your live position and ship/SRV heading:
- Uses **`±180°` antimeridian longitude wrapping** and `double.IsFinite` spherical bearing math so radar vectors stay rock-solid near planetary poles and across the `±180°` date line.
- Renders red/green **Clonal Colony Range (`CCR`) circles**: wait until your radar indicator moves outside the red circle (`CCR` distance) and turns green (also announced by the `exobio-sample-ready` alert) before scanning the next colony.

### Complete Exobiology Genus Catalog (`ExobiologyPredictor` — 21 Genera)

Base payouts shown in **Credits (`CR`)**; **First Footfall** multiplies payouts by **`×5`** (`!WasFootfalled`, with fallback `!WasDiscovered || !WasMapped` when `WasFootfalled` is omitted):

> [!TIP]
> **First Footfall Bonus & `+15 m` Hysteresis:** Undiscovered atmospheric planets with *Stratum Tectonicas* pay **`95.05M CR`** (`×5` First Footfall). HUDnopy enforces a **`+15 m` clearance hysteresis band** (`exobio-radius-reentry`) so stepping back inside a cleared diversity radius warns you before scanning.

#### 15 Odyssey Atmospheric Genera (`100 m – 1000 m`)
*(Gated on planetary atmosphere presence before pre-DSS heuristic prediction)*

| Genus | CCR Distance | Base Payout | Notable High-Value Species |
| --- | --- | --- | --- |
| **Electricae** | **1,000 m** | `6,284,600 CR` | Radialem / Pluma |
| **Osseus** | **800 m** | `3,156,300 CR` | Discus (`12.93M`), Spiralis, Pellebantus |
| **Tubus** | **800 m** | `5,727,600 CR` | Cavas (`11.88M`), Rosarium (`2.64M`), Sororibus |
| **Stratum** | **500 m** | `1,362,000 CR` | **Tectonicas (`19,010,800 CR` → `95.05M` FF!)**, **Cucumisis (`16,202,800 CR`)** |
| **Fonticulua** | **500 m** | `1,901,080 CR` | **Fluctus (`20,000,000 CR`)**, Segmentatus (`19.01M`), Lapida |
| **Bacterium** | **500 m** | `1,000,000 CR` | **Informem (`8,418,000 CR`)**, Volu (`7.77M`), Verrata |
| **Cactoida** | **300 m** | `3,667,600 CR` | Vermis (`16,202,800 CR`), Pullulanta, Lapis |
| **Fungoida** | **300 m** | `2,680,300 CR` | Gelata (`3.33M`), Bullarum, Setisis (`1.67M`) |
| **Tussock** | **200 m** | `2,832,500 CR` | **Stigmasis (`19,010,800 CR`)**, Virgam (`14.31M`), Serrati |
| **Aleoida** | **150 m** | `3,385,200 CR` | **Gravis (`12,934,900 CR`)**, Laminiae, Coronamus |
| **Clypeus** | **150 m** | `8,418,000 CR` | **Speculumi (`16,202,800 CR`)**, Margaritus (`11.88M`), Lacrimam |
| **Concha** | **150 m** | `7,774,700 CR` | **Biconcavis (`19,010,800 CR`)**, Labiata, Aureolas |
| **Frutexa** | **150 m** | `1,632,500 CR` | **Flammasis (`10,326,000 CR`)**, Collum (`1.64M`), Fera |
| **Recepta** | **150 m** | `12,934,900 CR` | **Deltahedronix (`16,202,800 CR`)**, Umbrux, Conditivus (`14.31M`) |
| **Fumerola** | **100 m** | `7,528,000 CR` | Extremus (`16,202,800 CR`), Aquatis, Carbosis |

#### 6 Horizons Organic Sites (`100 m` CCR)
*(Supports localized multilingual Codex/Surface signal tokens across all 6 languages)*

| Horizons Genus | CCR Distance | Base Payout |
| --- | --- | --- |
| **Amphora** *(Amphora Plant)* | **100 m** | `3,626,400 CR` |
| **Crystalline** *(Crystalline Shards)* | **100 m** | `1,628,800 CR` |
| **Brain Tree** | **100 m** | `1,593,700 CR` |
| **Sinuous Tubers** | **100 m** | `1,514,500 CR` |
| **Anemone** | **100 m** | `1,499,900 CR` |
| **Bark Mound** | **100 m** | `1,471,900 CR` |

### Automatic Anomaly & G5 HGE Predictors (`ExplorationAnomalyEngine`, `ExpAnomalyPredictor`)
Flags customizable orbital/planetary extremes and jump-target **G5 High Grade Emissions (HGE)** candidates (`Population >= 1,000,000`, High-Tech/Industrial boom/civil unrest states) into live alerts (`exploration-anomaly`, `hge-candidate`), tuned under **Settings → Alerts → Anomaly & HGE Predictor**:
1. **High / Extreme Gravity:** Configurable `AnomalyHighGravityThresholdG` (`1.5–10.0 G`, default `3.0 G`).
2. **Shepherd Moons & Ring-Grazing Orbits:** Independent toggles for moons embedded inside or closely grazing planetary ring radii.
3. **Eccentric, Inclined & Ultra-Fast Orbits:** Configurable `AnomalyEccentricityThreshold` (`0.50–0.99`, default `0.85`), steep inclination, and fast orbital periods.
4. **Rare Stars & Helium-Rich Boxels:** Wolf-Rayet / Carbon / Neutron / Black Hole stars and gas giants with **`>= 29%` Helium**.
5. **Giant Rings, Landable Terraformables & Close-Orbit Stars.**

---

## Offline Surface Tactical Site Schematics (**8 Layouts**)

HUDnopy embeds an offline tactical site library (`SurfaceSiteTacticalCatalog` / `SurfaceSiteSchematicControl` / `GET /api/surface/tactical-sites`) with interactive click-to-check objective markers across **8 surface locations**:
- **Guardian Structures (3):** *Guardian Module Structure*, *Guardian Weapon Structure*, and *Guardian Vessel / SLF Structure* (Energy Pylons, Sentinel spawn points, Relic Tower & Data Terminal).
- **Ancient Ruins (2):** *Ancient Ruins Alpha* and *Ancient Ruins Beta* with **Ram Tah Obelisk relic-pair combinations**.
- **Odyssey Settlements (3):** *Industrial*, *High-Tech*, and *Military* layouts highlighting Power Center, Command/Alarms, Security Auth terminals, and Extraction pads.

---

## Planetary Glide Helper, Route Feeder, Exobiology Visual Guide, Logbook & Screenshots

- **Exobiology Visual Guide (`ExobiologyVisualGuideCatalog`) & `+15 m` Re-Entry Hysteresis:** Displays original GPL-3.0 vector silhouettes and 6-language habitat recognition tips for all **15 Odyssey genera** (`ExoGuidePanel` / `#webExoGuidePanel`). `AlertService` applies a **`+15 m` clearance hysteresis band** (`exobio-radius-reentry`) so stepping back inside a cleared diversity radius warns you before scanning.
- **Planetary Glide Helper (`PlanetaryNavigationAssistService`, `/api/surface/*`):** Smooths velocity (`EMA alpha = 0.45`) to classify **Supercruise approach (`25–500 km`)** angles (`> 54°` Too Steep · `24°–50°` Optimal Glideslope · `< 18°` Shallow) and **Final descent (`5–2,500 m`)** sink rate (`< -45 m/s` GPWS Sink Rate), announces voice milestones (`50 km`, `10 km`, `2 km`, `500 m`, `<= 150 m` Arrival) with subtle NAudio instrument glide tones (`EnableGlideHelperAudio`), and responds to `navigate to <lat>, <lon>`, `clear surface target`, and `glide status`.
- **Persistent Route Feeder (`RouteFeederService`, `/api/route-feeder/*`):** Imports plain-text lists or **Spansh CSV** exports (up to **`2,000` waypoints** / `1.4 MB` client import, `2 MiB` server upload), advances automatically on `FSDJump`, `Location`, **and `CarrierJump`**, auto-copies the next waypoint (`RouteFeederAutoCopy`), announces hops via TTS (`RouteFeederVoiceAnnounce`), and supports `StepNext` / `StepPrevious` plus voice `next route system`.
- **Opt-In Screenshot Manager (`ScreenshotManagerService`, `ExpPathsScreenshots`):** Watches Journal `Screenshot` events with immediate path-traversal rejection and high-res BMP stabilization retries; converts `.bmp` → **`.png` or `.jpg`** (`50–100` quality, default `92`) using filename templates (`{date}`, `{system}`, `{body}`, `{lat}`, `{lon}`), system subfolders, embedded EXIF/metadata, optional verified-only BMP cleanup, and opt-in **Discord webhook upload** (`8 MiB` cap), synced across Desktop & Web tables (last 20 captures).
- **Commander Logbook (`CommanderLogbookService`, `/api/logbook/*`) & Voice-to-Pin Field Notes (`FieldNotesService`, `/api/field-notes*`):** Summarizes `session`, `7d`, `30d`, or `expedition` milestones into Markdown & Inara BBCode (zero-LLM template or single-turn COVAS AI narrative, `[[ACTION:LOGBOOK_GENERATE|...]]`, capped at `50` entries / `8 MiB`), while Field Notes pins System/Body/Lat/Lon notes cleanly via `save note: <text>` (bypassing word/connector caps) and `list field notes`.
- **Astrophotography Orbital Alignment & Eclipse Detector (`AstrophotographyService`):** Uses Keplerian `MeanAnomaly` propagation from `Scan` events to forecast imminent sibling-moon eclipses/transits, close orbital approaches, and well-lit landable ringed-planet vistas across Desktop `NavigationView` and Web HUD (`#webAstrophotographyCard`).
- **Galactic Codex Completion Tracker (`CodexTrackerService`, `GalacticCodexCatalog`):** Tracks `CodexEntry` discoveries across all **42 official Frontier galactic sectors** (`InferRegionFromStarPos` heuristic + ZIP-aware historical scan via `POST /api/exploration/codex-scan`), highlighting missing phenomenon, biology, geology, and ruin entries for the active sector.
- **Nearby Lore Radar (`LoreRadarService`, `LoreRadarCatalog`):** Measures live 3D distances from `StarPos` to **34 curated landmarks** (**16 Generation Ships**, **10 INRA Bases**, **8 Historic Beacons**), auto-marking visits on arrival, raising discreet `< 50 LY` unvisited proximity alerts, and supporting manual visited toggles (`POST /api/exploration/lore-visited`).
- **Buckyball Splits & Docking PB Timer (`BuckyballTimerService`):** Synchronizes precision timers across `Undocked` → `FSDJump` splits → `DockingGranted`/`Docked` (halting cleanly on `Died`), tracks per-`(ShipType, StationType)` docking personal bests, and supports manual Start/Reset and CWE-1236-safe CSV export (`POST /api/buckyball/control`, `GET /api/buckyball/export-csv`).
- **Jump Range Sandbox (`ShipAutonomyService.SimulateJumpSandbox`) & Pad Size Guard (`PadSizeGuardEvaluator`):** Simulates single-jump and multi-jump tank range live as you slide cargo tonnage, fuel load, and FSD boosts; crosses your current ship hull (`ShipPadSizeCatalog`, including SCO hulls) against active destinations, missions, and cached Spansh station metadata to warn before arriving at Outposts without Large pads.
- **Discovery Cards PNG Generator (`WpfDiscoveryCardRenderer` + `ScreenshotManagerService`):** Pure WPF/WIC compositor (zero `System.Drawing`/WinForms) overlaying System, Body, Gravity, distance to Sol, Biology, CMDR, Ship, and active theme accent onto your latest screenshot and exporting shareable PNGs (`DiscoveryCards/*.png`, `POST /api/screenshots/discovery-card`, `GET /api/screenshots/discovery-card/latest`) with Discord sharing and Streamer Privacy redaction.

---

## Universal Cartographics Payout Formulas (`ExplorationValueEstimator`)

HUDnopy computes accurate scan + DSS mapping payouts matching Frontier's live curve:
- **Stars:** `k + (StellarMass × k / 66.25)` where `k = 22,628` (Neutron, Black Hole, SMBH), `14,057` (White Dwarfs `D*`), or `1,200` (main sequence & others).
- **Planets:** `k + (k × MassEarth^0.2 × 0.56591828)` with base + terraformable constants `k`:
  - **Earth-Like World (`ELW`):** `181,126` (base + terra combined)
  - **Water World (`WW`):** `64,831` *(+ `116,295` if terraformable)*
  - **Ammonia World (`AW`):** `96,932`
  - **Metal-Rich Body (`MRB`):** `21,790` *(+ `65,631` if terraformable)*
  - **High Metal Content (`HMC`) & Class II Gas Giant:** `9,654` *(+ `100,677` if terraformable)*
  - **Class I Gas Giant:** `1,656`
  - **Rocky / Icy / Other Gas Giants:** `300` *(+ `93,328` if terraformable)*
- **DSS Mapping Multipliers & Floor Ordering:**
  - *First Discovery + First Mapped:* `×3.699622554` · *First Mapped only:* `×8.0956` · *Already Mapped:* `×3.3333333333` · *Efficiency Target Bonus:* `×1.25`.
  - Applies the **minimum `500 CR` body value floor** strictly *after* mapping/efficiency multipliers and *before* the **First Discovery** multiplier (**`×2.6`** for planets, **`×1.5`** for stars — matching live in-game Universal Cartographics payouts).

---

[← Flight, Combat & Docking](Flight-Combat-and-Docking.md) | [🏠 Wiki Home](Home.md) | [Operations, Inventory & Fleet Carrier →](Operations-Inventory-and-Carrier.md)
