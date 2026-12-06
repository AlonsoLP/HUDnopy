# Cockpit UI & Navigation Guide

HUDnopy mirrors **100% of its cockpit telemetry, exploration tools, COVAS AI, Radio, and Control Deck** across both the **Desktop WPF Window** and the **HTTPS Web MFD**. Only **Settings** is Desktop-only (for host-side DPAPI credential storage, audio routing, and Web Server control).

---

## All 7 Operational Views (28 Sub-Sections)

| Main Section | Sub-Sections *(Nav Bar)* | What Lives Here | Related Guide |
| --- | --- | --- | --- |
| **1. Dashboard** | *(Unified 2-block overview)* | All **7 Tappable KPI Cards**, **45-Pad Starport Landing Pad Diagram** (live when docked), **Active Alert Banners**, and recent **Activity** summary. | *(This page)* |
| **2. Flight** *(5)* | `Status & resources` · `Ship systems` · `Modules & vehicles` · `On-foot` · **`Combat`** | Live ship vitals (`ShipVitalsGaugeControl` for Hull, Fuel, Cargo), ship flags/PIPs, all outfitted modules + **1-click EDSY/Coriolis export**, Odyssey suit/weapons/health/oxygen, **Combat target telemetry, combat session stats & Massacre Stacks**. | [Flight, Combat & Docking](Flight-Combat-and-Docking.md) |
| **3. Navigation** *(6)* | **`Current system` (+ Galpedia)** · `Route (+ Spansh Plotter)` · `Exploration (2D Map)` · `Surface (Exo Radar & Compass)` · `Fleet carrier` · `Spansh Services (+ DSSA)` | System factions/security + **Galpedia lore card**; live `NavRoute.json` + **Spansh 7-mode Route Plotter & CSV Import**; **Interactive 2D Orbital System Map**; **2D Exobiology Sample Radar** & spherical compass; Fleet Carrier status & Tritium calc; Nearest Services, LYR Ships/Modules, Bodies, Carriers & **EDAstro DSSA**. | [Exploration & Exo](Exploration-Map-and-Exobiology.md) · [Spansh & Galpedia](Spansh-GalNet-and-Galpedia.md) |
| **4. Operations** *(4)* | `Missions` · `Passengers` · `Mining` · `Colonisation` | Active missions grouped by system (pending cargo/expiry warnings); passenger cabin manifest; asteroid prospector + **Spansh Pristine Rings**; Colonisation construction tracker + **Spansh Supplier Finder**. | [Operations & Carrier](Operations-Inventory-and-Carrier.md) |
| **5. Inventory** *(7)* | `Cargo` · `Materials` · `Engineers (& Wishlist)` · `Backpack` · **`Market (+ Ardent & Spansh Trade)`** · `Outfitting` · `Shipyard (+ EDSM)` | Cargo sell-value & colonisation cross-ref; Raw/Manufactured/Encoded materials (`G1–G5`); Engineers + **11-blueprint Wishlist**; Odyssey Backpack + Ship Locker (`All`/`Backpack`/`Locker` filter); local Market + **Ardent Insight** + **Spansh Trade Planner**; Outfitting; Shipyard (+ EDSM fallback) & Stored Ships/Modules. | [Operations & Carrier](Operations-Inventory-and-Carrier.md) |
| **6. Activity** *(6)* | `AI Copilot` · `GalNet` · `Cockpit Radio` · `Exploration milestones` · `Journal (& Expedition Analytics)` · `Commander profile` | **COVAS WhatsApp-style bubbles** + 18-band mic/voice equalizer + Vision + Timers; **GalNet News** + TTS; **21-station Subspace Radio** + 24-band FFT; Exploration milestones; historical **Journal viewer** (CSV/JSON export) + **Expedition Analytics** (Markdown); Commander ranks, Inara profile & Community Goals. | [COVAS & Voice](COVAS-AI-and-Voice.md) · [Audio & Radio](Audio-Mixer-and-Cockpit-Radio.md) |
| **7. Controls** *(1)* | Custom Control Deck tabs + Auto-Context | Interactive touch buttons synced across Desktop & Web (`★ Favorites` + custom/default tabs + `Auto-Context` toggle + Search + Hide Unassigned). | [Keybindings & Deck](Keybindings-and-Control-Deck.md) |

> **Navigation Bar Position:** Switch between Top, Bottom, Left, or Right navigation placement in **Settings → Appearance & window** (`NavigationMenuPosition`).

---

## Dashboard: 7 Tappable KPI Cards

Tap anywhere on any of the **7 Dashboard KPI cards** (on Desktop or Web HUD; nested quick-action buttons like Sync/Copy remain clickable independently) to inspect full live details inside the **Touch Detail Inspector** (`1/7..7/7` swipeable navigation):

1. **Commander & Ship:** Credits balance, Legal status/notoriety, Powerplay allegiance/merits, Squadron, Fleet Carrier summary, Pilot ranks (Combat/Trade/Exploration/Exobiology/Mercenary/CQC/Empire/Federation), and direct 1-tap **EDSY / Coriolis** loadout export actions.
2. **Current Location:** Star system, station/settlement/body, system security/economy/allegiance, surface latitude/longitude/altitude, controlling & local factions, personal **System Note**, Copy System, and Open in Inara.
3. **Ship Vitals:** Hull %, Shields state/modifiers, Main & Reservoir fuel (`t`), Cargo occupancy, Power Distributor `SYS/ENG/WEP` pips, and damaged vital modules.
4. **Session & Galaxy / BGS:** Net session credits profit, estimated unsold Cartography + Exobiology credits, **EDCD BGS Tick** UTC timestamp + countdown, Elite Server status, and 1-tap Sync trigger.
5. **Visual Alerts:** All currently active alert banners + 1-tap **Clear / Dismiss Active Alerts**.
6. **Next Route Stage:** Next jump star system & star class (`KGBFOAM` scoopability indicator), remaining route jumps, jumps to next fuel star (or no-fuel-star warning), and 1-tap Copy Next System.
7. **Recent Activity:** Latest Journal/telemetry events and expedition highlights.

---

## Global Header Telemetry Bar (**14 Modules**)

Configure which telemetry pills, circular gauges, and indicators appear in the persistent header bar under **Settings → Appearance & window → Header Telemetry Modules** (showing a live `(active/14)` counter with **Essential**, **All**, and **None** presets):

| Module ID | Desktop & Web Visual | Click-to-Inspect Details |
| --- | --- | --- |
| `system` | Star system badge | Allegiance, security, system note, Inara link, Copy System |
| `location` | Station / body / surface coords pill | Pad/station type, planetary coordinates, distance |
| `route` | Destination & remaining LY pill | Next waypoint, star class, fuel-star status, Copy System |
| `jumps` | Remaining jumps pill | Full route progress & total jumps remaining |
| `hullShield` | **`44×44` Circular Gauge** | Exact Hull %, Shield Up/Down state, Hardpoints/Silent Running/Overheat flags |
| `fuel` | **`44×44` Circular Gauge** | Main tank + reservoir tonnage (`t`), low/critical thresholds, scoopability |
| `cargo` | **`44×44` Circular Gauge** *(with crate backdrop icon)* | Occupied vs total hold (`t`), active mission/stolen cargo breakdown |
| `pips` | **`64×44` Vertical 3-Column Widget** | `SYS \| ENG \| WEP` localized column labels + 4 bottom-to-top half-pip bars |
| `target` | Target ship / bounty pill | Pilot name, ship hull, combat rank, Wanted/Clean status, bounty (`CR`), shield/hull % |
| `missions` | Active missions pill | Active mission count & combined reward total (`CR`) |
| `unsold` | Unsold discoveries pill | Combined Cartography + Exobiology value (`CR`) & scanned bodies count |
| `credits` | Commander credits pill | Current credit balance (`CR`) & active ship name |
| `utcClock` | **Galactic UTC Clock** pill *(refreshed every 30 s)* | Live UTC time synchronized with EDCD BGS Tick estimates |
| `radio` | Cockpit Radio status pill | Current playing station / frequency / ducking / mute state |

---

## Universal Touch Detail Inspector (`RowDetailOverlay`)

Tapping any Dashboard KPI card, Header Telemetry Module, table/DataGrid row, bottom Status Bar message, or External Services Health card opens a frameless cockpit inspector overlay (translated into all **6 languages** via `DetailPopupTranslations`, 117 keys):
- **Touch & Keyboard Navigation:** Swipe left/right on touchscreens, click **`◀` / `▶`**, or press arrow keys on Desktop to step smoothly across items in the current table or Dashboard cards (`Dashboard` cards show `1/7..7/7`). Row tracking in the Web HUD survives background WebSocket ticks seamlessly by `(tbodyId, rowIndex)`.
- **Rich Telemetry Enrichers:** Automatically computes hidden/collapsed columns and extra domain metrics (orbital eccentricity, landable/gravity/volcanism/bio-geo/species/exobiology payout & rings for bodies; slot/power/priority/health/engineering for ship modules; G1–G5 capacity & Wishlist target for materials; Ardent Insight search for cargo; destination/expiry for missions; Unhandled event `📋 JSON` copy; full stack trace on Diagnostic Issues).
- **1-Tap Contextual Action Bar:** Dynamically surfaces context actions like *Copy System*, *Copy JSON / Issue*, *Search in Ardent*, *Read Aloud (TTS)* (on GalNet, Journal, Exploration Events, Surface Events), *Open in Inara*, or *Force Integration Sync*.
- **Inline Hybrid `🤖 Ask COVAS` Box:** Appears inside the popup whenever COVAS is enabled and Hands-Free mode is idle — asks a tailored, 950-char context-grounded question directly in the popup with an **`💬 Open in COVAS`** jump button.

---

## Click-Through Tactical Overlay (`Ctrl+Alt+O`)

Click **🪟 Overlay** in the header bar or press **`Ctrl+Alt+O`** to display a lightweight, always-on-top miniature cockpit HUD (`HudOverlayWindow`):
- Uses Win32 `WS_EX_TRANSPARENT` + `WS_EX_NOACTIVATE` with `SWP_FRAMECHANGED` so clicks pass cleanly through to *Elite Dangerous* without ever stealing game focus.
- Press **`Ctrl+Alt+O`** again to unlock drag repositioning; saved window coordinates are validated against connected displays using Win32 `EnumDisplayMonitors` + `GetMonitorInfoW` and 64-bit `GetWindowLongPtr`/`SetWindowLongPtr` (with DPI overlap checks) so the overlay never strands off-screen.
- Shows live Shield/Hull/Fuel bars, active Landing Pad clock/row guidance, next NavRoute jump/distance, High-G warning badge, and surface altitude/vertical speed.

---

## Desktop Settings Map (**10 Sub-Tabs · 44 Exclusive Accordions**)

Settings uses single-open persisted accordions (`SettingsExpandedPanels`) so only one panel is open per tab:

1. **Appearance & window (`3`):** *Appearance & window* (`ExpInterfaceAppearance`: Language, Font Scale, Navigation Position, Visual Effects) · *Theme Customization* (`ExpThemeConfig`: 7 presets, custom Primary/Secondary hex, Game HUD/EDHM Import) · *Header Telemetry Modules* (`ExpHeaderModules`: 14 modules + presets).
2. **Game, files & controls (`2`):** *Paths & Game Files* (`ExpPathsFiles` + Reload button) · *Bindings & Profile* (`ExpPathsControls`).
3. **Web Server (`4`):** *Connection & QR* (`ExpWebConnect`) · *Network & Access* (`ExpWebNetwork`) · *HTTPS Certificate & Security* (`ExpWebSecurity`) · *Connected Devices & IP Blocklist* (`ExpWebClients`).
*(All Desktop third-party API keys and webhook URLs in Settings use masked `SecretInputBox` controls with a reveal toggle.)*
4. **Integrations (`7`):** *Frontier cAPI* · *EDSM* · *Inara* · *EDDN & Community* · *Spansh System Data* · *EliteBGS Watchlist* · *Discord Presence & Webhooks*.
5. **AI Copilot (`4`):** *AI Provider & Models* · *Behavior & Arrival Briefing* · *Tactical Alerts & Voice Macros* · *Speech Input, Wake Word & Hotkeys*.
6. **Voice & Audio (`4`):** *Speech Engine (Piper Neural TTS / SAPI)* · *Alert Sounds Volume & Custom Folders* · *4-Channel Audio Mixer & Voice DSP* · *WASAPI Device Routing*.
7. **Alerts (`9`):** *Thresholds & Values* (`8` thresholds across 6 cards) · *Visual Behavior & Toast Duration* · + **7 Dynamic Alert Categories** (`CatSurvival` .. `CatOperations`).
8. **Control Deck (`4`):** *Deck Tabs* · *Buttons in Tab* · *Add / Edit Button* · *JSON Backup & Import*.
9. **Diagnostics (`3`):** *Session Issues* · *Unhandled Game Events* · *Support Bundle & Environment Summary*.
10. **About (`3`):** *Ecosystem Partner Links* · *Environment & Tech Stack* · *License & Legal* *(plus holographic hero & First-Run Wizard button)*.
