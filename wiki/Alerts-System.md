# Alerts System (**82 Native Alerts**)

**Contents:** [Channels & Visual Styles](#alert-channels-exclusive-visual-styles--thresholds) · [Role Presets & Thresholds](#7-quick-role-presets-mainwindowsettingsandalertscs) · [Anomaly & HGE Predictor](#anomaly--hge-predictor-expanomalypredictor) · [Complete 82-Alert Catalog](#complete-catalog-of-all-82-native-alerts-7-categories)

HUDnopy evaluates **82 stateful and event-driven telemetry rules** (`HUDnopy.Core/Services/Alerts/AlertService.cs`) organized into **7 exclusive collapsible category accordions** under **Settings → Alerts**, complete with live `(active/total)` counts, keyword search (`✕` clear), role presets, and per-alert channel routing.

---

## Alert Channels, Exclusive Visual Styles & Thresholds

### 3 Independent Channels Per Alert
Every alert defaults to `VisualEnabled = true`, `SoundEnabled = false`, `VoiceEnabled = false`, and `SoundProfile = "Auto"`:
- **🗣 Voice (`TTS`):** Speaks localized alert text via Piper Neural TTS or Windows SAPI (gated safely on mute/gain).
- **🔊 Sound (`Built-in Synth / Custom Audio`):** Click the **`🔊 Sound`** label on any row to expand its inline profile selector and **`▶` preview** button:
  - **15 Built-In Synthesized Profiles:** `Auto`, `Ping`, `Sonar`, `Chime`, `Warning`, `Alarm`, `CombatLock`, `CombatImpact`, `CombatRedAlert`, `TransportDocking`, `TransportCargo`, `TransportCarrier`, `ExplorationDiscovery`, `ExplorationScan`, `ExplorationSignal`. All **82** native alerts map explicitly to domain-matched rules in `alert-sound-library.json` when set to `Auto`, and Settings sorts sound profile dropdowns cleanly in your active UI culture (`GetProfilesForLanguage`).
  - **Custom Audio Folder Support (`8` exact formats):** Place `.wav`, `.mp3`, `.aif`, `.aiff`, `.m4a`, `.aac`, `.wma`, or `.flac` files in your configured sound directories *(note: `.ogg` is not supported by MediaFoundation/NAudio)*.
- **👁 Visual (`Popup` vs `Banner`, Mutually Exclusive):**
  - Click the **`👁 Visual`** label on any enabled alert row to choose between **`Popup`** (floating corner toast with configurable **`3–30 s`** clamp in `AppConfig`, default `10 s`; **68** alerts default to `popup`) and **`Banner`** (persistent top bar visible until resolved or dismissed; **14** alerts default to `banner`), plus **`▶` preview** testing the exact selected style.
  - Because `VisualStyle` is exclusive per alert, the same event never triggers both a toast popup and a top banner simultaneously.
  - Both Desktop (`AlertStatusBanner`) and Web HUD (`#activeAlertBanner`) support a 1-tap **`×` Dismiss button** (`AlertService.DismissActiveAlert`), suppressing that active condition (`_dismissedConditions`) until the underlying telemetry condition resolves (e.g., refueling above threshold, leaving combat, restoring shields).

> [!TIP]
> **No Duplicate Visual Noise:** Because **`Popup`** and **`Banner`** are mutually exclusive per alert, the same event never shows both a corner toast and a top banner. Tap **`×`** on any persistent condition banner to suppress it until the condition clears in-game.

### 7 Quick Role Presets (`MainWindow.SettingsAndAlerts.cs`)
1. `critical` — **🛡 Critical Only** *(Survival & emergency threats only)*
2. `explore` — **🔭 Exploration** *(Fuel, High-G, discoveries, bio/geo, exobiology CCR, SCO, thermal)*
3. `combat` — **⚔ Combat** *(Shields, hull, heat, under attack, interdiction, target shields, crime/notoriety)*
4. `mining` — **⛏ Mining** *(Cargo full, limpets reminder, prospecting hotspots, wishlist materials, bins)*
5. `trade` — **🛸 Trade & Carrier** *(Docking pad, docking denied, cargo, missions, carrier jump & Tritium)*
6. `all` — **✅ All Enabled**
7. `visual` — **🔇 Visual Only** *(Enables Visual while muting Voice & Sound across all 82 alerts)*

### 8 Configurable Numeric Thresholds (`ExpAlertThresholds`, 6 Cards)
Persisted via a `400 ms` debounce timer *(with validated `AppConfig` hard clamps in parentheses)*:
- **Fuel Low:** `1–95%` *(default `20%`, strictly `> Fuel Critical`)*
- **Fuel Critical:** `1–90%` *(default `10%`, strictly `< Fuel Low`)*
- **Hull Critical:** `1–99%` *(default `50%`)*
- **Mission Warning:** `1–168 hours` *(default `24 h`, strictly `> Mission Critical`)*
- **Mission Critical:** `1–72 hours` *(default `1 h`, strictly `< Mission Warning`)*
- **Cargo Full:** `10–100%` *(default `90%`)*
- **FSD Wear Warning:** `10–100%` *(default `80%`)*
- **High Gravity Warning:** `0.2–20.0 G` *(default `1.5 G`)*

### Anomaly & HGE Predictor (`ExpAnomalyPredictor`)
In addition to general navigation alerts, **Settings → Alerts → Anomaly & HGE Predictor** configures offline `ExplorationAnomalyEngine` rules:
- `EnableAnomalyPredictor`: Master switch (`true` by default).
- `AnomalyHighGravityThresholdG` (default `3.0 G`) & `AnomalyEccentricityThreshold` (default `0.85`): Alerts on extreme surface gravity, eccentric/fast/inclined orbits, and rare star classes.
- `AnomalyEnableShepherdMoons` & `AnomalyEnableRingGrazing`: Alerts on moons orbiting inside or skimming planetary rings.
- `AnomalyEnableHeliumRichBoxel`: Detects Helium-rich Gas Giant boxels (`>= 29% He`).
- `AnomalyEnableHgePredictor`: Evaluates system jumps for **G5 High Grade Emissions** (`Boom`, `CivilUnrest`, `Outbreak`, `War`, `CivilWar`, high-population Allegiance matches) raising `hge-candidate`.

### Safety Gating, Hysteresis & Replay Isolation
- **Combat Info Suppression:** Toggle in **ExpAlertBehavior** to mute low-priority informational audio/visual chatter while actively `UnderAttack`.
- **`InMainShip` & `OnFoot` Telemetry Gating:** `shields-down`, `fuel-low`, `fuel-critical`, `hull-critical`, `route-fuel`, `sco-warning`, `limpets-reminder`, and `cargo-full` evaluate strictly when piloting the main ship — driving an SRV or going On-Foot never causes false main-ship alarms.
- **Precision Rule Refinements:** `exobio-radius-reentry` adds a **`+15 m` hysteresis clearance band**; **Canopy Breach Protocol** protects its countdown `cockpit-breach` banner from being overwritten by lower-detail telemetry passes; `pip-advisor` clears combat alerts cleanly outside a `15 s` attack window; `bgs-watchlist-change` uses a configurable `1.5%` influence delta (`EliteBgsInfluenceAlertThreshold`); **AFK Guardian Mode** emits repeating high-priority acoustic/TTS alarms for shield collapse, hull damage, turret/limpet depletion, and hysteretic low-fuel thresholds; **0% Paintjob Trophy Guard** reminds docked pilots not to repair paint in Advanced Maintenance; and Flight Recorder **`IsReplay`** runs trigger local alerts while blocking Discord/Mobile Push outbound forwards.

---

## Complete Catalog of All 82 Native Alerts (7 Categories)

*(Badge tags: **`[Banner]`** = defaults to Top Banner; **`[Popup]`** = defaults to Toast Popup; **`[Condition]`** = 15 persistent condition alerts auto-cleared on resolution & suppressible via `×`.)*

### 1. Survival and Ship (`catSurvival` — 12)
| Alert ID | Default Style | Trigger & Notes |
| --- | --- | --- |
| `fuel-low` | `Banner` · `Condition` | Main fuel drops `<= FuelLowThresholdPercent` (while `InMainShip`) |
| `fuel-critical` | `Banner` · `Condition` | Main fuel drops `<= FuelCriticalThresholdPercent` (while `InMainShip`) |
| `overheating` | `Banner` · `Condition` | Thermal overload flag in `Status.json` |
| `emergency-drop` | `Popup` | Heat `>= 80%` warning or unscheduled Emergency Supercruise drop |
| `heat-damage` | `Banner` · `Condition` | Active `HeatDamage` journal event; auto-clears on cooldown |
| `hull-critical` | `Banner` · `Condition` | Main ship `HullHealth <= HullCriticalThresholdPercent` |
| `shields-down` | `Banner` · `Condition` | Shields down while `InMainShip`, shield generator fitted, not docked/landed/Silent Running |
| `cockpit-breach` | `Banner` · `Condition` | Canopy breach event (`CockpitBreach`) |
| `fsd-health-low` | `Popup` | FSD integrity drops `<= FsdHealthThresholdPercent` |
| `ship-integrity-wear` | `Popup` | Estimated ship structural integrity drops below warning threshold after supercruise wear (dock reminder for Advanced Maintenance) |
| `module-damage` | `Popup` | Vital module degrades below `80%` or critical `50%` (escalating levels) |
| `afmu-repairs` | `Popup` | AFMU finishes repairing a module to `100%` |

### 2. Combat and Threats (`catCombat` — 16)
| Alert ID | Default Style | Trigger & Notes |
| --- | --- | --- |
| `interdiction` | `Banner` · `Condition` | Ship being interdicted (`BeingInterdicted`) |
| `danger` | `Popup` · `Condition` | `IsInDanger` combat proximity flag |
| `under-attack` | `Banner` · `Condition` | Live `UnderAttack` event on PlayerPilot; auto-clears cleanly |
| `pip-advisor` | `Popup` | Tactical PIP redistribution hint (`PipAdvisorEngine`) |
| `thargoid-contact` | `Popup` | Hyperdiction or Thargoid music track transition |
| `hostile-system` | `Popup` | Entering Anarchy, Low Security, or Hostile Powerplay space (raw-token safe) |
| `shields-restored` | `Popup` | Main shields come back online after collapsing |
| `target-shields-down` | `Popup` | Locked combat target's shields collapse |
| `target-massacre` | `Popup` | Locked target matches an active Massacre stack faction |
| `target-known-pilot` | `Popup` | Locked target matches an operator/tactical Watchlist pilot |
| `fighter-srv-damage` | `Popup` | SLF destroyed or SLF/SRV hull integrity drops `<= 50%` |
| `combat-gear-reminder` | `Popup` | Hardpoints deployed while Landing Gear or Cargo Scoop remain open |
| `ship-scanned` | `Popup` | Ship cargo/manifest scan detected (escalates to Critical if carrying illicit cargo or wanted passengers) |
| `wanted-target` | `Popup` | Locked target has a bounty `>= 200,000 CR` (deduplicated per `(PilotName, Ship)`) |
| `crime-committed` | `Popup` | New fine or bounty incurred (`CommitCrime`) |
| `notoriety-increase` | `Popup` | Commander Notoriety level rises |

### 3. Flight and Navigation (`catNavigation` — 12)
| Alert ID | Default Style | Trigger & Notes |
| --- | --- | --- |
| `jump-arrival` | `Popup` | Arrival summary on `FSDJump` |
| `copilot-safety` | `Popup` | Umbrella flight safety announcements |
| `scoopable-star` | `Popup` | Targeted jump star belongs to `KGBFOAM` fuel classes during `StartJump` |
| `route-fuel` | `Popup` | Fuel is low while the next NavRoute jump star is non-scoopable (`InMainShip`) |
| `route-complete` | `Popup` | Final waypoint in plotted `NavRoute.json` reached |
| `jet-cone-boost` | `Popup` | Neutron star / White Dwarf FSD supercharge complete (`JetConeBoost`) |
| `fuel-scoop-full` | `Popup` | Fuel tank reaches `100%` during scooping |
| `supercruise-assist-off` | `Popup` | Supercruise Assist disengaged / dethrottle alert |
| `high-gravity` | `Banner` · `Condition` | Planetary surface gravity `>= HighGravityThresholdG` during approach/landed; clears on departure |
| `sco-warning` | `Popup` | Supercruise Overcharge active with high heat or low remaining fuel (`InMainShip`) |
| `silent-running` | `Banner` · `Condition` | Silent Running thermal lock engaged |
| `flight-assist-off` | `Popup` | Flight Assist disengaged in normal space |

### 4. Exploration and Odyssey (`catExploration` — 12)
| Alert ID | Default Style | Trigger & Notes |
| --- | --- | --- |
| `exploration-activity` | `Popup` | FSS/DSS milestone & full-system discovery scans |
| `first-discovery` | `Popup` | Scanning an undiscovered body (`WasDiscovered == false`) |
| `high-value-body` | `Popup` | FSS scan reveals Earthlike, Water World, Ammonia World, Terraformable, or high bio/geo body |
| `exploration-anomaly` | `Popup` | Customizable orbital/physical anomaly detected (`ExplorationAnomalyEngine`: shepherd moon, ring grazing, Helium-rich boxel, rare star, extreme orbit/G) |
| `hge-candidate` | `Popup` | Jump destination is a high-probability G5 High Grade Emissions (HGE) system |
| `exobio-sample-ready` | `Popup` | Moved beyond current genus `CCR` distance (`100–1000 m`) and ready to scan next colony |
| `exobio-radius-reentry` | `Popup` | Returned inside the already-sampled exobiology CCR exclusion radius (prevents invalid duplicate scans) |
| `surface-touchdown` | `Popup` | Successful planetary `Touchdown` |
| `odyssey-vitals` | `Popup` | Multi-latch Odyssey low Oxygen (`O₂`), low Health, or extreme lethal temperature |
| `odyssey-temp-warn` | `Popup` | Preventive Odyssey cold/hot suit temperature warning |
| `odyssey-combat-alert` | `Popup` | Suit shields down or deployed into an On-Foot Conflict Zone |
| `srv-copilot` | `Popup` | SRV distance auto-dismiss warning (`1,700 m` / `1,920 m`), low SRV fuel, and cargo transfer reminder before boarding |

### 5. Mining, Cargo and Materials (`catMining` — 8)
| Alert ID | Default Style | Trigger & Notes |
| --- | --- | --- |
| `cargo-activity` | `Popup` | Cargo collection / refining updates |
| `cargo-full` | `Popup` | Cargo hold reaches `>= CargoFullThresholdPercent` |
| `limpets-reminder` | `Popup` | Undocked (`InMainShip`) with an active Limpet Controller fitted and `0` limpets aboard |
| `mining-prospect` | `Popup` | Prospected asteroid has a Core motherlode or tracked mineral `>= MiningMinPercent` (`25%` def) |
| `mining-hotspot` | `Popup` | Pristine Metallic ring / DSS ring hotspot signal discovered |
| `wishlist-material` | `Popup` | Collected/spotted material belongs to your incomplete **Engineering Wishlist** (raw-token safe for Guardian/Thargoid items) |
| `material-full` | `Popup` | Any Raw, Manufactured, or Encoded bin hits `100%` maximum capacity |
| `synthesis-complete` | `Popup` | Field synthesis (`Synthesis`) completed |

### 6. Docking and Carrier (`catDockingCarrier` — 6)
| Alert ID | Default Style | Trigger & Notes |
| --- | --- | --- |
| `docking` | `Popup` | General docking request/completion notifications |
| `docking-pad` | `Popup` | Starport `DockingGranted` with clock hour, row depth & pad size guidance |
| `docking-denied` | `Popup` | Starport `DockingDenied` reason (e.g., *No Space*, *Too Large*, *Hostile*) |
| `carrier-activity` | `Popup` | Fleet Carrier jump / refuel / decommissioning status updates |
| `carrier-jump-countdown` | `Banner` · `Condition` | Fleet Carrier jump `5 min` & `1 min` countdown milestones |
| `carrier-tritium-low` | `Banner` · `Condition` | Carrier Tritium depot below `200 t` (or empty `0 t`); clears after refueling |

### 7. Missions and Operations (`catOperations` — 16)
| Alert ID | Default Style | Trigger & Notes |
| --- | --- | --- |
| `mission-activity` | `Popup` | Mission accepted / completed events |
| `mission-expiry` | `Banner` · `Condition` | Active mission enters `MissionExpiryWarningHours` (`24 h`) or `MissionExpiryCriticalHours` (`1 h`) window |
| `mission-redirected` | `Popup` | Mission destination updated mid-mission (`MissionRedirected`) |
| `passenger-alert` | `Popup` | Wanted / Illegal passenger alert scoped by `MissionID` (raw-token safe) |
| `bounty-reward` | `Popup` | Significant bounty/combat voucher awarded |
| `community-goal-update` | `Popup` | Community Goal tier or contribution change |
| `rank-promotion` | `Popup` | Pilot rank promotion or Engineer invite/unlock |
| `transfer-complete` | `Popup` | Scheduled Ship or Module transfer timer expires and arrives (`Notify()` outside lock) |
| `player-message` | `Popup` | Direct, Friend, Wing, or Squadron commander chat (`ReceiveText`) |
| `external-service-error` | `Popup` | Critical external integration warning (non-transient failures) |
| `galnet-news` | `Popup` | Fresh GalNet article headlines published (`NotifyGalnetArticles`) |
| `plugin-alert` | `Popup` | User-defined alert rule triggered by a Declarative Plugin or Pre-Flight Checklist |
| `bgs-watchlist-change` | `Popup` | Watched EliteBGS faction crosses influence delta, state, or conflict threshold |
| `outfitting-match` | `Popup` | Docked station outfitting stocks modules matching an active comparator build target |
| `rebuy-risk` | `Popup` | Active ship rebuy cost threatens or exceeds current commander credits (`RebuyAuditService`) |
| `bulk-sales-tax` | `Popup` | Docked cargo exceeds `25%` (warning) or `50%` (critical) of station demand, triggering Elite Dangerous Bulk Sales Tax (`BulkSalesTaxEvaluator`) |

---

[← Spansh, GalNet & Galpedia](Spansh-GalNet-and-Galpedia.md) | [🏠 Wiki Home](Home.md) | [Audio Mixer & Cockpit Radio →](Audio-Mixer-and-Cockpit-Radio.md)
