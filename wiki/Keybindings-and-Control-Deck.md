# Keybindings, Macros & Control Deck

HUDnopy converts your real *Elite Dangerous* control bindings into a live, synchronized **Control Deck** across Desktop WPF and the HTTPS Web HUD.

---

## `.binds` Profile Parsing & Hardware Input (`BindingsService` & `InputSimulatorService`)

- **Odyssey Multi-Preset Scope Isolation (`StartPreset.4.start`):**
  - Parses Frontier's 1-line and 4-line `.start` files (`General`, `Ship`, `SRV`, `OnFoot`), merging scoped bindings without letting On-Foot presets overwrite Ship/General/SRV actions (while keeping Odyssey Ship Mode Switches like `GalaxyMapOpen` and `SystemMapOpen` in `Ship` scope).
  - Enforces XML DTD prohibition (`DtdProcessing.Prohibit`), validates relative `SelectedBindsFile` containment inside `BindingsFolderPath`, marks `UsingDefaultBindings = true` cleanly on parse errors, and drops unmapped default keys when overridden by valid profiles.
- **DirectInput Set-1 Hardware Scan Codes:**
  - Differentiates keyboard-simulatable actions (`CanSimulate = true`, using Primary → Secondary keyboard fallback) from HOTAS/joystick-only inputs while preserving non-keyboard modifier prefixes.
  - Emits DirectInput **Set-1 hardware scan codes** (including `RightShift` extended flags, valid `scanCode` checks, non-US ISO layout fidelity, and guaranteed `try/finally` key-up + full-loop modifier release).
  - Targets only verified *Elite Dangerous* processes (`FindEliteDangerousWindow` excludes web browsers and `EDLaunch.exe`).

---

## Touch-First Control Deck Editor (**Settings → Deck**)

Configured via **4 exclusive persisted accordions** (all controls `MinHeight >= 38` px):
1. **Deck Tabs (`ExpDeckTabs`):** Create, rename, reorder, or remove custom tabs (preserving at least 1 tab), and pick an **Auto-Context** rule (matching `DeckLayoutService.ResolveAutoContextTabId` — **4 Auto-Contexts + Manual**):
   - **`combat`** — *Combat* (`UnderAttack` / `IsInDanger` / `HardpointsDeployed`)
   - **`srv`** — *SRV* (`InSRV`)
   - **`onfoot`** — *On-Foot (Odyssey)* (`OnFoot`)
   - **`landing`** — *Docking & Landing* (`LandingGearDown` / `Docked` / `Landed`)
   - **`""` (Empty)** — *Manual switching only*
   - Toggling **Auto-Context** in Desktop or Web HUD switches active Deck tabs dynamically as ship state transitions.
2. **Buttons in Selected Tab (`ExpDeckButtons`):** Lists buttons with live `(N)` count, reorder controls, 1-tap **Duplicate**, **Move to Tab**, and **Edit Button** jump.
3. **Add / Edit Button (`ExpDeckBtnEditor`):**
   - **Action Picker + Search Filter (`✕` clear):** Clean human-readable labels (internal `.binds` `ActionId` kept searchable & in tooltips). Supports:
     - All parsed `.binds` actions (plus **11 live-state-highlighted actions** via `EvaluateLiveActiveState`: `LandingGearToggle`, `ToggleCargoScoop`, `DeployHardpointToggle`, `NightVisionToggle`, `ShipLightsToggle`, `SilentRunning`, `Supercruise`, `FlightAssist`, `PlayerHUDModeToggle`, `OrderDefensiveBehaviour`/`Fighter`, `GalaxyMapOpen`/`SystemMapOpen` + equivalents)
     - **5 Virtual Cockpit Radio Actions (`IsVirtualRadioAction`):** `RadioPlayStop`, `RadioNextStation`, `RadioPrevStation`, `RadioVolumeUp`, `RadioVolumeDown`
     - **Custom Multi-Step Macro:** Reveals the conditional sequence text box cleanly only when selected
   - **Styling & Safety:** Custom icon glyph, normalized `#RRGGBB` accent color swatch, **`Size Scale` stepper (`0.5×` – `4.0×`)**, **`★ Favorite`** toggle (populates the virtual **`★ Favorites`** tab across Desktop and Web), and **Double-Tap Safety Confirmation** (2nd tap required within `3 s`; highlighted amber/red).
   - Desktop taps play optional **Control Deck Click SFX**, and Web HUD taps trigger differentiated **haptic vibration feedback** (`tap` / `confirm` / `warn`).
4. **JSON Backup & Import (`ExpDeckBackup`):** Atomic `.tmp` JSON Export and strictly validated JSON Import (max **`2 MB`**, max **`32` tabs**, max **`128` buttons per tab**, reserving `__favorites__` ID, sanitizing `AccentHex`, requiring valid `ActionId`).

---

## Macros, Built-In Presets & Dangerous Binding Guard

- **Multi-Step Sequence Syntax:** Chain actions, custom macro IDs, and pauses with `Seq:` or commas:
  - Example: `Seq:SetSpeedZero,DeployHeatSink,DELAY:350,UseShieldCell`
- **Hardened Execution Guards:**
  - `SemaphoreSlim` serializes concurrent `ExecuteActionAsync` triggers cleanly.
  - Capped at **32 steps**, cumulative **`15,000 ms` delay limit** (`MaxTotalDelayMs`), zero-step rejection, and mutual-recursion protection failing closed at `depth >= 3`.

### 4 Built-In Control Deck Macros (`InputSimulatorService.ExecuteMacroAsync`)
| Macro ID | Executed Sequence |
| --- | --- |
| `Macro:CombatPosture` | `ResetPowerDistribution, IncreaseSystemsPower, IncreaseSystemsPower, IncreaseWeaponsPower, IncreaseWeaponsPower, DeployHardpointToggle` |
| `Macro:EscapePosture` | `ResetPowerDistribution, IncreaseSystemsPower, IncreaseSystemsPower, IncreaseEnginesPower, IncreaseEnginesPower, UseBoostJuice` |
| `Macro:ExplorationPosture` | `ResetPowerDistribution, IncreaseEnginesPower, IncreaseEnginesPower, PlayerHUDModeToggle` |
| `Macro:SilentEscape` | `ToggleButtonUpInput, DeployHeatSink, UseBoostJuice` |

### 4 Default Zero-LLM Voice Macros (`VoiceMacroDefinition.CreateDefaults`)
| Trigger Phrases (ES / EN) | Action Executed |
| --- | --- |
| *"modo combate"* / *"combat mode"* | `Macro:CombatPosture` |
| *"evasión máxima"* / *"escape mode"* | `Macro:EscapePosture` |
| *"escape silencioso"* / *"silent escape"* | `Macro:SilentEscape` |
| *"preparar aterrizaje"* / *"landing prep"* | `SetSpeedZero, DELAY:150, LandingGearToggle, DELAY:150, ShipSpotLightToggle` |

### 5 `DangerousHandsFreeBindings` (Blocked Recursively When Triggered Hands-Free)
1. `EjectAllCargo`
2. `EjectAllCargo_Buggy`
3. `SilentRunning`
4. `ToggleButtonUpInput`
5. `Macro:SilentEscape`

*(Additionally, destructive/sensitive AI actions `WISHLIST_CLEAR` and `DISCORD_SCREENSHOT` are blocked during unattended Hands-Free voice execution.)*
