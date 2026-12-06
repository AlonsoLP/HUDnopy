# Exploration, 2D Orbital Map & Exobiology

HUDnopy combines live local FSS/DSS Journal scans with opt-in **Spansh** and **EDSM** system data inside an interactive 2D system visualizer, a heading-up Exobiology diversity radar, and precision payout estimators.

---

## Interactive 2D Orbital System Map (**Navigation → Exploration**)

- **True Orbital Tree Layout (`SystemMapLayoutBuilder` + `SystemMap2DControl`):**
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

### 6 Automatic Body Anomaly Detectors
`ExobiologyPredictor` also flags high-interest orbital/planetary extremes directly in body detail popups:
1. **High Gravity** *(Landable body `>= 2.0 G`)*
2. **Eccentric Orbit** *(`Eccentricity >= 0.85`)*
3. **Giant Ring** *(Outer ring radius `>= 500,000 km`)*
4. **Ultra-Fast Orbit** *(Orbital period `<= 8 hours`)*
5. **Landable Terraformable**
6. **Close-Orbit to Star** *(Arrival/orbital proximity `<= 15 Ls`)*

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
