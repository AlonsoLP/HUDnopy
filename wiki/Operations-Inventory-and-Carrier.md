# Operations, Inventory & Fleet Carrier

---

## Operations (**Missions, Passengers, Mining & Colonisation**)

- **Missions (`operations → missions`):** Groups active missions by destination star system, formats localized remaining expiry countdowns, warns on pending undelivered haulage cargo, and escalates expiring missions (`MissionExpiryWarningHours` / `MissionExpiryCriticalHours`).
- **Passengers (`operations → passengers`):** Displays cabin manifests, VIP flags, and **Wanted Passenger** security warnings (`passenger-alert` fires cleanly by `MissionID`).
- **Mining (`operations → mining`):**
  - Live **Asteroid Prospector** tracker highlighting motherlode fissures and desired minerals above your configured minimum percentage (`MiningMinPercent`, default `25%`) — sets alerts & COVAS mining announcements.
  - Built-in **Spansh Pristine Mining Rings** finder (8 target minerals; see [Spansh, GalNet & Galpedia](Spansh-GalNet-and-Galpedia.md)).
- **Colonisation (`operations → colonisation`):** Tracks live active Starport / Outpost Construction Depot tonnage (`MarketID`-scoped matching), cross-references goods already sitting in your Cargo Hold, and links to **Spansh Colonisation Supplier Finder**.

---

## Inventory (**Cargo, Materials, Wishlist, Backpack, Market, Outfitting & Shipyard**)

- **Cargo (`inventory → cargo`):** Separates Legal vs Stolen inventory, tracks active market demand/profit while docked, cross-references Colonisation requirements, and provides 1-tap **Ardent Market** profit search from the Touch Detail Inspector.
- **Materials (`inventory → materials`) & Ship Locker / Backpack (`inventory → backpack`):**
  - Displays Raw, Manufactured, and Encoded bins (`G1–G5`) with exact bin capacities and `material-full` alerts at `100%`.
  - Reads live Odyssey `Backpack.json` + `ShipLocker.json` (supporting localized `All` / `Backpack` / `Ship Locker` filtering on both Desktop and Web HUD) and handles `BackpackChange` per-entry singular→plural category types cleanly.
- **Market (`inventory → market`), Outfitting & Shipyard (`inventory → shipyard`):**
  - Reads docked `Market.json`, `Outfitting.json`, and `Shipyard.json`. When docked without `Shipyard.json` data, **EDSM Shipyard Fallback** automatically populates available hulls (when EDSM sync is enabled).
  - **Inventory → Market** also hosts the live **Ardent Insight Market API** lookup (*Best Sell / Best Buy*) and the **Spansh 4-Hop Trade Route Planner**.
  - **Stored Ships & Stored Modules** include 1-tap Touch Detail inspection and COVAS queries (`"Where is my Imperial Cutter?"`).

---

## Engineers & Curated Engineering Wishlist (`inventory → engineers`)

Track Engineer invite/unlock progress (restored automatically from the **20 most recent historical Journal files** on startup so Engineers stay populated even in Part 2+ journals) alongside HUDnopy's **Engineering Wishlist**:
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

HUDnopy restores Fleet Carrier state from recent historical Journals on startup (`CarrierStats`, `CarrierJumpRequest`, `CarrierLocation`) and reconciles live Journal telemetry with **Frontier cAPI** (never letting older cached cAPI data overwrite fresher live local Journal fuel/location):
- **Jump Countdown & Fuel Alerts:** Tracks active jump destination/body (`CarrierLocation` preserved cleanly when Body is omitted) and schedules `carrier-jump-countdown` (5-min & 1-min TTS warnings) plus `carrier-tritium-low` (`< 200 t` or `0 t` depot).
- **Financial Runway & Bartender / Market:** Shows carrier credits balance, upkeep reserve, weekly maintenance runway in weeks/months, `FCMaterials.json` bartender inventory, and cAPI cargo market orders (preserving **concurrent Sell + Buy listings** for the same commodity).
- **Mass-Aware Tritium Calculator:**
  - Uses Frontier's live mass curve: `5 + (leg / 8) * (1 + (usedCapacity + depotFuel) / 25000)` across each `<= 500 LY` jump.
  - Computes total route Tritium required, remaining depot jump range, and handles up to `100,000 LY` routes cleanly (with `Cargo >= 0` & positive step-cost safety guards).
  - Can also be calculated hands-free via COVAS (`[[ACTION:TRITIUM_CALC|22000]]`).
