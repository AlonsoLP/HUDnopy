# Spansh, GalNet & Galpedia

**Contents:** [Spansh Plotters](#1-all-7-spansh-route-plotter-modes-navigation--route) · [CSV Import](#2-spansh-csv-route-import) · [Services & Cache](#3-spansh-services-shipmodule-finder--deep-search-navigation--spansh-services) · [Trade & Mining](#4-trade-pristine-mining--colonisation-operations--inventory--market) · [GalNet News](#galnet-news-activity--galnet) · [Galpedia](#galpedia-station-lore--reference-navigation--current-system)

> [!NOTE]
> All **Spansh**, **Ardent**, **EDAstro**, and **Wikipedia Galpedia** features respect opt-in privacy settings (`EnableSpanshSystemData`, `EnableArdentMarketApi`, `EnableEdastroDssa`, `EnableGalpedia`), pause/redact automatically under global **Streamer Privacy (`HideLocation`)**, use cancellation-safe sequence tokens (`Interlocked` sequence guards), and run identically on Desktop and Web HUD.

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
- Enforces safety limits: **`10 MB / 10,000 rows`** on Desktop (`ParseSpanshCsvRoute`), **`1.4 MB` client import / `2 MiB` server upload** for Route Feeder, and **`1,000` displayed rows** on Web HUD (`Web/js/operations.js`).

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
  - **Spansh Multi-System L1/L2 SQLite Cache & Search Cache (`SpanshSystemDataService` / `SpanshSqliteCacheStore`):** Maintains an L1 RAM cache (`20` systems) + unified SQLite WAL **`spansh-cache.db`** L2 GZip LRU store (up to **`500` systems / `50 MiB`**, automatically migrating legacy `Spansh/systems/{id64}.json.gz` files), plus a shared bounded POST search cache (`30 min` static / `5 min` dynamic TTL + `forceRefresh`). Includes live cache inspection and clearing (`SpanshCachePanel` in **Settings → Integrations**).
  - **Opt-In Offline `factions.json.gz` SQLite FTS5 Index (`SpanshFactionsDumpService`):** Disabled by default (`EnableSpanshFactionsDump`, `SpanshFactionsAutoUpdate`). Streams Spansh's compressed faction dump with `ETag` / `If-Modified-Since` `304 Not Modified` support into **`spansh-cache.db`** indexed with **SQLite FTS5** (instant exact → prefix → FTS5/LIKE search, `SpanshFactionSearchBox` in Desktop, `GET /api/spansh/factions` & `#webFactionSearchBox` in Web HUD), 1-click **`★ BGS`** watchlist pinning, 24-hour `IsAutoUpdateDue()` tracking, and automatic fallback into `EliteBgsWatchlistService` whenever the live EliteBGS API returns HTTP 429/503.
- **Nearest DSSA Carriers (`EdastroCanonnService`):** Fetches deep-space permanent Fleet Carrier outposts from EDAstro's daily POI dataset (`https://edastro.com/mapcharts/files/edsmPOI.csv`) sorted by 3D distance.

### 4. Trade, Pristine Mining & Colonisation (**Operations** / **Inventory → Market**)
- **Trade Route Planner (`Inventory → Market`):** 4-hop profit route planner (`15–80 LY` max hop), automatically requiring Large Landing Pads whenever `CargoCapacity >= 200`, paired with **Ardent Insight `minDemand` filtering** (`GET /api/ardent/market?minDemand=...`) used by **Bulk Sales Tax** and **Station Quick-Flip** lookups.
- **Pristine Mining Rings (`Operations → Mining`):** Searches pristine rings across **8 target minerals**: `Platinum`, `Painite`, `Monazite`, `Void Opals`, `Tritium`, `Osmium`, `Musgravite`, and `Low Temperature Diamonds`.
- **Colonisation Supplier Finder (`Operations → Colonisation`):** Locates nearby large-pad suppliers stocked with the pending resource tonnage selected in your Colonisation Depot table.

---

## GalNet News (**Activity → GalNet**)

- Fetches official multi-language Frontier **GalNet News** feeds (`en-GB`, `es-ES`, `fr-FR`, `de-DE`, `ru-RU`, `pt-BR`), falling back cleanly to `en-GB` whenever a localized regional feed returns empty.
- Strips HTML comments/scripts/styles cleanly using lock-free `Volatile` article snapshots, triggers optional **`galnet-news`** notifications for fresh breaking articles, and feeds the sequential **GalNet Voice Player** (`GalnetVoiceReaderService`: *Play / Pause / Next / Previous / Stop*, chunked speech streaming via `AlertSpeechService`, and zero-LLM COVAS voice commands `read galnet` / `next galnet`) synced across Desktop and Web HUD.

---

## Galpedia Station Lore & Reference (**Navigation → Current System**)

Located inside **`Navigation → Current System`** (right alongside live system factions & discovery intel) on both Desktop WPF and Web HUD, and queryable directly through **COVAS** (`[[QUERY:GALPEDIA|...]]`):
- **Built-In Curated Elite Lore:** Instant offline encyclopedia entries for iconic systems, starports, and factions (*Jameson Memorial / Shinrarta Dezhra*, *Colonia*, *Beagle Point*, *Hutton Orbital*, *Sagittarius A\**, etc.) checked **prior to** external cache/network calls.
- **Opt-In Wikipedia & Inara Station Lore (`EnableGalpedia`):**
  - Strictly enforces HTTPS domain allowlists (`wikipedia.org`, `inara.cz`, max 2 same-host summary redirects) when parsing or loading cached articles from `%LocalAppData%\HUDnopy\galpedia_cache.json`.
  - Skips Fleet Carrier callsigns cleanly, never lets transient network errors poison the disk cache, uses atomic `.tmp` saves, and applies sequence tokens so slow lookups never overwrite newer selections.

---

[← Operations, Inventory & Fleet Carrier](Operations-Inventory-and-Carrier.md) | [🏠 Wiki Home](Home.md) | [Alerts System (81 Native Alerts) →](Alerts-System.md)
