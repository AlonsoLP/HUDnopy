# Spansh, GalNet & Galpedia

All **Spansh**, **EDAstro**, and **Wikipedia Galpedia** features respect opt-in privacy settings (`EnableSpanshSystemData`, `EnableEdastroDssa`, `EnableGalpedia`), use cancellation-safe sequence tokens (`Interlocked` sequence guards so slow earlier queries never overwrite newer UI results), and run cleanly on both Desktop and Web HUD.

---

## Spansh Plotters & Search Suite (`SpanshSystemDataService`)

### 1. All 7 Spansh Route Plotter Modes (**Navigation → Route**)
Jump range is clamped safely to **`10–120 LY`**, and completed routes support **1-tap next-waypoint auto-copy** (matching `#webSpanshAutoCopy` on Web HUD and clipboard auto-advance on each `FSDJump`):

| Mode ID | Route Type | Key Behavior / Parameters |
| --- | --- | --- |
| `neutron` | **Neutron Highway** | Supercharge routing (`60%` efficiency) using live ship jump range |
| `riches` | **Road to Riches** | High-value cartography scanner route (`min 300,000 CR`, loops back automatically if Destination is empty) |
| `exomastery` | **Exobiology Mastery** | High-value Stratum/Fonticulua/Odyssey planets (`min 1,000,000 CR`, auto-loops if Destination is empty) |
| `carrier` | **Fleet Carrier Plotter** | Computes multi-jump carrier routes using your live **Carrier used capacity + Tritium cargo** |
| `ammonia` | **Ammonia Worlds** | Finds Ammonia World systems within `40 LY` radius (`min 100,000 CR`) |
| `tourist` | **Tourist Route** | Scenic/POI route planning |
| `galaxy` | **Galaxy Route Plotter** | Full galaxy plot supporting `×4` supercharge boost |

### 2. Spansh CSV Route Import
Import `.csv` exports generated externally from [spansh.co.uk](https://spansh.co.uk):
- Matches columns automatically by substring (`System` or col `0` fallback, `Distance`, `Body`, `Fuel`/`Tritium`), neutralizing quotes safely with a proper CSV row parser.
- Enforces safety limits: **`10 MB / 10,000 rows`** on Desktop (`ParseSpanshCsvRoute`), **`2 MB / 1,000 rows`** on Web HUD display (`Web/js/operations.js`).

### 3. Spansh Services, Ship/Module Finder & Deep Search (**Navigation → Spansh Services**)
- **4 Nearest Service Buttons:**
  1. `material_trader` (**Material Trader**)
  2. `tech_broker` (**Tech Broker**)
  3. `interstellar_factors` (**Interstellar Factors**)
  4. `tritium` (**Tritium Refill / Market**)
- **Ship & Module Finder (`SearchShipOrModuleAsync`):** Query any ship hull or module (e.g., `5A Frame Shift Drive (SCO)` or `Anaconda`) with an optional **Li Yong-Rui (`-15%`) Discount** toggle.
- **Deep Body Material Search (`SearchBodiesAsync`):** Find planetary bodies near your system rich in specific raw surface materials (*Polonium*, *Selenium*, *Antimony*, etc.).
- **Fleet Carrier Services Search (`SearchFleetCarriersAsync`) + EDAstro DSSA:**
  - Filters Spansh Fleet Carriers across **5 services**: `Vista Genomics`, `Universal Cartographics`, `Repair`, `Refuel`, and `Shipyard`.
  - **Nearest DSSA Carriers (`EdastroCanonnService`):** Fetches deep-space permanent Fleet Carrier outposts sorted by 3D distance (strictly dropping incomplete entries lacking finite 3D coordinates rather than defaulting to Sol `0,0,0`).

### 4. Trade, Pristine Mining & Colonisation (**Operations** / **Inventory → Market**)
- **Trade Route Planner (`Inventory → Market`):** 4-hop profit route planner (`15–80 LY` max hop), automatically requiring Large Landing Pads whenever `CargoCapacity >= 200`.
- **Pristine Mining Rings (`Operations → Mining`):** Searches pristine rings across **8 target minerals**: `Platinum`, `Painite`, `Monazite`, `Void Opals`, `Tritium`, `Osmium`, `Musgravite`, and `Low Temperature Diamonds`.
- **Colonisation Supplier Finder (`Operations → Colonisation`):** Locates nearby large-pad suppliers stocked with the pending resource tonnage selected in your Colonisation Depot table.

---

## GalNet News (**Activity → GalNet**)

- Fetches official multi-language Frontier **GalNet News** feeds (`en-GB`, `es-ES`, `fr-FR`, `de-DE`, `ru-RU`, `pt-BR`), falling back cleanly to `en-GB` whenever a localized regional feed returns empty.
- Strips HTML comments/scripts/styles cleanly, triggers optional **`galnet-news`** notifications for fresh breaking articles, and supports 1-tap **Read Aloud / Stop TTS** from both Desktop and Web HUD (and full article reading in the Touch Detail Inspector).

---

## Galpedia Station Lore & Reference (**Navigation → Current System**)

Located inside **`Navigation → Current System`** (right alongside live system factions & discovery intel) on both Desktop WPF and Web HUD, and queryable directly through **COVAS** (`[[QUERY:GALPEDIA|...]]`):
- **Built-In Curated Elite Lore:** Instant offline encyclopedia entries for iconic systems, starports, and factions (*Jameson Memorial / Shinrarta Dezhra*, *Colonia*, *Beagle Point*, *Hutton Orbital*, *Sagittarius A\**, etc.) checked **prior to** external cache/network calls.
- **Opt-In Wikipedia & Inara Station Lore (`EnableGalpedia`):**
  - Strictly enforces HTTPS domain allowlists (`wikipedia.org`, `inara.cz`) when parsing or loading cached articles from `%LocalAppData%\HUDnopy\cache\galpedia.json`.
  - Transient network errors never poison the disk cache, atomic `.tmp` saves protect cache integrity, and lookup sequence tokens keep Desktop/Web views consistent.
