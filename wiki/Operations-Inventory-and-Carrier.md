# Operations, Inventory & Fleet Carrier

**Contents:** [Operations](#operations-missions-passengers-mining--colonisation) · [Inventory & Fleet Maintenance](#inventory-cargo-materials-wishlist-backpack-market-outfitting--shipyard) · [Engineers & Unlock Roadmap](#engineers-tech-brokers-unlock-roadmap--wishlist-inventory--engineers) · [Fleet Carrier Manager](#fleet-carrier-manager-navigation--fleet-carrier)

---

## Operations (**Missions, Passengers, Mining & Colonisation**)

- **Missions (`operations → missions`):** Groups active missions by destination star system, tracks expiring deadlines (`MissionExpiryWarningHours` / `MissionExpiryCriticalHours`), and hosts configurable **Aviation Pre-Flight Checklists** (`FlightChecklistService`).
- **Passengers & Tourism Advisor (`operations → passengers`, `PassengerAdvisorService`):** Parses installed passenger cabins and seat counts (`ModulesInfo.json`), flags **`Wanted`** and **`Secretive`** scan risks on `DockingRequested`/`Scanned`, and groups tourist beacons/stops by destination system with expiry countdowns (`passenger-alert` fires cleanly by `MissionID`).
- **Mining & Asteroid Respawn Tracker (`operations → mining`):**
  - **Asteroid Prospector Thresholds (`MiningProspectorEvaluator`):** Configure per-mineral yield thresholds (`Platinum:25, Osmium:15`, editable in Desktop & Web via `POST /api/mining/filter`), optional motherlode core mineral allowlists (`MiningTargetCores`), and depleted asteroid detection (`Remaining <= 0.01`). Emits live Desktop/Web verdict badges, alerts, and deduplicated `mining-prospect` COVAS announcements.
  - **Asteroid Respawn Tracker (`AsteroidRespawnService`):** Persists per-CMDR Laser Mining (**`2 h`**) and Core Mining (**`6 d`**) ring cooldowns (`asteroid-respawns.json`), auto-capturing `AsteroidCracked` (30-min dedupe) and post-refining ring exits, plus manual marking, removal, and ready-entry cleanup (`GET/POST /api/mining/respawns`).
  - Built-in **Spansh Pristine Mining Rings** finder (8 target minerals; see [Spansh, GalNet & Galpedia](Spansh-GalNet-and-Galpedia.md)).
- **Colonisation (`operations → colonisation`):**
  - Tracks live active Starport / Outpost Construction Depot tonnage (`MarketID`-scoped matching) and automatically subtracts onboard **Ship (`CargoInventory`) + Fleet Carrier (`CarrierCargo`)** holdings to compute net remaining `NetToBuyAmount`.
  - Synchronizes `ColonisationNeeded` live into docked market tables and supports the **`Colonisation Only`** filter across Desktop & Web, plus 1-tap **Spansh Colonisation Supplier Finder**.
  - **Opt-In Raven Colonial Integration (`RavenColonialService`):** Syncs depot construction progress with encrypted DPAPI `rcc-key` storage (`SecretInputBox`), logger redaction, 15 s manual + HTTP 429 cooldowns, atomic `/last` stamps, and `/api/colonisation/raven-sync`.
- **Session Ledger (`SessionLedgerService`):**
  - Tracks real-time net credits, CR/h velocity, and event counts across **7 activity buckets** (attributing refined mining tonnage cleanly to `MarketSell` payouts), plus G4/G5/Data rare materials collected.
  - Archives up to **30 historical sessions** with comparison against your historical average CR/h, supports multi-CMDR `FID` directory switching, and exports CSV (`CWE-1236`-safe) and Markdown reports.
- **Multi-Hop Engineering Shopping Trip (`EngineeringShoppingPlannerService`):**
  - Plans an optimal Nearest-Neighbor + 2-opt TSP route across offline Bubble Engineers (`EngineerLocationCatalog`) and opt-in Spansh **Material Traders** (`material_trader_raw`, `material_trader_manufactured`, `material_trader_encoded`, `has_large_pad`) via `/api/wishlist/shopping-trip` with zero external HTTP calls when Spansh is disabled.
- **Aviation Pre-Flight Checklists (`FlightChecklistService`):**
  - Provides **4 flight profiles** (`standard`, `mining`, `exploration`, `combat`) combining live telemetry auto-checks (`fuel_full`, `hull_ok`, `limpets_ok`, `rebuy_ok`, `mining_gear`, `fuel_scoop`, `afmu_srv`, `artemis_suit`, `shields_ok`, `weapons_ok`) with custom user items persisted atomically to `flight-checklist.json`.
  - Warns cleanly on `Undocked` if required checks are incomplete and integrates with Web HUD (`/api/checklist/*`) and COVAS zero-LLM voice queries.

---

## Inventory (**Cargo, Materials, Wishlist, Backpack, Market, Outfitting & Shipyard**)

> [!WARNING]
> **Protect Worn 0% Paintjobs & Avoid Bulk Sales Tax:** Enable **`ProtectZeroPaintjob`** per ship in Outfitting to get docked Advanced Maintenance reminders before accidentally clicking *Repair Paint*, and watch the **`bulk-sales-tax`** alert whenever your cargo exceeds **`25%` / `50%`** of a station's market demand.

- **Cargo, Bulk Sales Tax Warning, Smuggling Protocol & Rare Goods (`inventory → cargo`):**
  - Separates Legal vs Stolen inventory, tracks active market demand/profit, highlights **Colonisation** requirements, and provides 1-tap **Ardent Market** profit search.
  - **Bulk Sales Tax Warning (`BulkSalesTaxEvaluator`):** Cross-references docked `Cargo.json` with `Market.json` (excluding Fleet Carriers and 0-demand items) to flag commodities exceeding **`25%`** (warning) or **`50%`** (critical) of station demand, emits alert **`bulk-sales-tax`**, and links 1-tap **Ardent** searches filtered by `minDemand`.
  - **Preventive Smuggling Protocol (`SmugglingAndRareGoodsService`):** Monitors stolen cargo tons, wanted passenger counts, and heatsink launcher ammo to emit preventive silent-running reminders on High/Medium security `FSDTarget` / `StartJump` and station `SupercruiseExit`.
  - **Rare Goods Tracker (`RareGoodsCatalog`):** Persists purchased Rare Goods lots (`rare-goods.json`) per CMDR and raises an alert once distance from origin reaches the **`~160 LY` optimal sell plateau** (`/api/trade/smuggling-rares`, `/api/trade/rares/clear`).
  - **Nearby Rare Goods Finder (`RareGoodsFinderCatalog`):** Offline 3D proximity catalog of **95 Spansh-verified rare commodity source stations** with exact `(X, Y, Z)` coordinates, arrival distance (`LS`), landing pad size (`L`/`M`), typical allocation tonnage, permit requirements, and legality flags. Supports live filtering by distance (`LY`), arrival (`LS`), **Large pad only**, **Exclude permit-locked**, **Exclude illegal/restricted**, and text search, with **1-click system copy**, automatic fallback to **Sol** when live `StarPos` is unavailable, full Desktop WPF ↔ Web HUD parity, zero-LLM COVAS queries, and `GET /api/trade/rares/nearby` (enforcing **Streamer Privacy `HideLocation`** anti-trilateration redaction). All 95 entries resolve seamlessly in `RareGoodsCatalog` for live lot tracking.
- **Materials, Synthesis Advisor (`inventory → materials`), Ship Locker / Backpack (`inventory → backpack`) & Cheatsheet:**
  - Displays Raw, Manufactured, and Encoded bins (`G1–G5`) with exact bin capacities and `material-full` alerts at `100%`.
  - **Synthesis Advisor (`SynthesisAdvisorService`):** Cross-references live materials across **18 core recipes** (FSD Jumponium 25%/50%/100%, AFMU B/S/P, Life Support O₂, SRV survival, limpets, and munitions), identifies the limiting ingredient, and warns on sparse-sector FSD reserves.
  - **Offline Material Farming Cheatsheet (`MaterialFarmingCatalog`):** Instant guidance on high-efficiency sites/signals (*Jameson Crash Site*, *Crystalline Shards*, *HGE*, *Dav's Hope*, etc.) available in Desktop, Web HUD (`/api/materials/cheatsheet`), and COVAS (`how to farm <material>`).
  - Reads live Odyssey `Backpack.json` + `ShipLocker.json` and uses **`OdysseyMaterialCatalog`** to tag items **`SAFE SELL`**, **`UNLOCK`**, **`WISHLIST`**, or **`ENG`** so **Bartender Safe-Sell** never sells Engineer unlocks or wishlist items.
- **Market (`inventory → market`), Outfitting & Shipyard (`inventory → shipyard`):**
  - Reads docked `Market.json`, `Outfitting.json`, and `Shipyard.json` (with **EDSM Shipyard Fallback**) plus **Ardent Insight**, the **`Colonisation Only`** market toggle, and the **Spansh 4-Hop Trade Route Planner**.
  - **Station Quick-Flip Bargains (`StationQuickFlipEvaluator`):** Highlights docked commodities priced significantly below galactic `MeanPrice` (`>=15%` or `>=2,000 CR/t` discount) scaled to free cargo capacity, paired with anti-bulk-tax Ardent buyer lookups (`minDemand >= loadTons * 4`).
  - **Stored Modules Optimizer (`StoredModulesOptimizerService`):** Indexes `StoredModules` / cAPI data to locate engineered modules across stations and Fleet Carriers, flag the **200-slot limit** and unengineered duplicate excess, and display transfer cost & time estimates.
  - **Outfitting Build Comparator (`OutfittingBuildComparatorService`):** Decodes compressed **EDSY** (`#/I=...`), **Coriolis** (`?data=...`), raw Loadout JSON, or internal module IDs (bounded `256 KiB` GZip limit), cross-matches missing or non-engineered stock upgrades (`SafeUpgradeFamilies`, deliberately excluding D-rated Sensors/Life Support downgrades) against live station `Outfitting.json`, and raises deduplicated `outfitting-match` alerts (`/api/outfitting/compare`, `/api/outfitting/target`).
  - **Ship Structural Integrity Tracker & 0% Paintjob Trophy Guard (`ShipIntegrityService`):** Tracks per-ship supercruise wear (`ship-integrity.json`, reducing effective hull resistance down to `70%`), intentionally ignores `RepairAll`, resets on `Repair(Item="wear")`, `Died`, or manual reset (`POST /api/ship/integrity/reset`), raises **`ship-integrity-wear`** alerts when docked, and offers a per-ship **`ProtectZeroPaintjob`** toggle (`POST /api/ship/integrity/paint-guard`) warning pilots not to repair worn 0% paint in Advanced Maintenance.
  - **Ship Autonomy (`ShipAutonomyService`):** Calculates cargo-weighted jump range, remaining full jumps, continuous EWMA `FuelMain + FuelReservoir` burn rate (paused when docked/scooping/jumping), active MW power draw, and live thermal state (`Nominal`, `SCO Overdrive`, `Silent Running`, `Overheating`) via `/api/ship/autonomy`.
  - **At-Risk Capital Counter & Rebuy Auditor (`RebuyAuditService`):** Aggregates `TotalAtRiskCredits` (rebuy + cargo + unsold cartography + unsold exobiology + combat bounties) with High-G (`>= 1.5 G`) risk flags alongside `safe` / `warning` / `critical` insurance coverage and cooldown-gated `rebuy-risk` alerts (`/api/ship/rebuy`).

---

## Engineers, Tech Brokers Unlock Roadmap & Wishlist (`inventory → engineers`)

Track Engineer invite/unlock progress (restored automatically from the **20 most recent historical Journal files** on startup so Engineers stay populated even in Part 2+ journals) alongside HUDnopy's **Unlock Roadmap** and **Engineering Wishlist**:
- **Unlock Roadmap (`UnlockRoadmapService`):** Cross-references **15 curated Bubble/Colonia/Odyssey Engineers** and **8 Guardian / Human Tech Broker recipes** against `EngineerProgress`, `MaterialsInventory`, `CargoInventory`, and `ShipLockerInventory` to surface ready-to-unlock milestones and exact missing items.
- Evaluates missing materials across **Ship Materials + Odyssey Ship Locker + Backpack** simultaneously (supporting up to **256 wishlist entries**, target roll counts `1–300`, synchronized under `ConfigService.StateSyncRoot`).
- Warns automatically via the **`wishlist-material`** alert whenever a prospected asteroid, mission reward, or signal drops a material you are missing!

### All 11 Curated Wishlist Blueprints (`EngineeringWishlistService.Catalog`)

| Blueprint ID | Scope | Category / Goal |
| --- | --- | --- |
| `fsd_range_g5` | Ship Core | **FSD Increased Range (Grade 5, 5 rolls)** |
| `fsd_mass_manager` | Ship Experimental | **FSD Mass Manager Experimental** |
| `thrusters_dirty_g5` | Ship Core | **Thrusters Dirty Drive Tuning (Grade 5)** |
| `pp_armoured_g5` | Ship Core | **Power Plant Armoured (Grade 5)** |
| `pp_overcharged_g5` | Ship Core | **Power Plant Overcharged (Grade 5)** |
| `pd_charge_g5` | Ship Core | **Power Distributor Charge Enhanced (Grade 5)** |
| `shield_thermal_g5` | Ship Optional | **Shield Generator Thermal Resistant (Grade 5)** |
| `mc_overcharged_g5` | Ship Hardpoint | **Multi-Cannon Overcharged (Grade 5)** |
| `hull_heavy_g5` | Ship Armour | **Hull / Armour Heavy Duty (Grade 5)** |
| `odyssey_suit_g5` | **Odyssey** | **Artemis / Maverick / Dominator Suit G4 → G5** |
| `odyssey_weapon_g5` | **Odyssey** | **Odyssey Personal Weapon G4 → G5** |

*(Evaluates live Grade 5 ship recipes and Odyssey G4 → G5 recipes `5/5/5/12/12`. Custom material targets can also be toggled or adjusted manually per material from the Materials table or Web HUD `/api/wishlist/update`.)*

---

## Fleet Carrier Manager (**Navigation → Fleet Carrier**)

HUDnopy restores Fleet Carrier state from recent historical Journals on startup (`CarrierStats`, `CarrierJumpRequest`, `CarrierLocation` — scoped strictly to the active Commander FID) and reconciles live Journal telemetry with **Frontier cAPI** (never letting older cached cAPI data overwrite fresher live local Journal fuel/location):
- **Jump Countdown & Fuel Alerts:** Tracks active jump destination/body (`CarrierLocation` preserved cleanly when Body is omitted) and schedules `carrier-jump-countdown` (5-min & 1-min TTS warnings + opt-in mobile push) plus `carrier-tritium-low` (`< 200 t` or `0 t` depot, with configurable push threshold `50–1,000 t` and `50 t` hysteresis).
- **Financial Runway, Upkeep Forecaster & Arbitrage (`CarrierOperationsAnalyticsService` + `CarrierCrewCatalog`):**
  - Breaks down weekly crew upkeep across individual carrier services (calculating exact suspended-service savings) and forecasts multi-week **Financial Runway** (`RunwayWeeks` / `RunwayMonths` / `ProjectedDepletionDateUtc`) with configurable `CarrierUpkeepWarningWeeks` alerts.
  - Monitors concurrent Buy & Sell cAPI / `CarrierTradeOrder` market orders for **`100% filled`** completion and **low-stock alerts** (`CarrierLowStockThresholdTons`, `5–5,000 t`, default `50 t`), reads `FCMaterials.json` bartender inventory, and compares order spreads live against docked markets or opt-in **Ardent** station prices (`/api/carrier/analytics`, `/api/carrier/arbitrage`).
- **Mass-Aware Tritium Calculator:**
  - Uses Frontier's live mass curve: `5 + (leg / 8) * (1 + (usedCapacity + depotFuel) / 25000)` across each `<= 500 LY` jump.
  - Computes total route Tritium required, remaining depot jump range, and handles up to `100,000 LY` routes cleanly (with `Cargo >= 0` & positive step-cost safety guards).
  - Can also be calculated hands-free via COVAS (`[[ACTION:TRITIUM_CALC|22000]]`) or `carrier upkeep`.

---

[← Exploration, 2D Map & Exobiology](Exploration-Map-and-Exobiology.md) | [🏠 Wiki Home](Home.md) | [Spansh, GalNet & Galpedia →](Spansh-GalNet-and-Galpedia.md)
