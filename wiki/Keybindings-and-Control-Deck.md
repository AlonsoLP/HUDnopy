# Keybindings, Macros & Control Deck

**Contents:** [`.binds` Parsing & Scan Codes](#binds-profile-parsing--hardware-input-bindingsservice--inputsimulatorservice) · [Control Deck Editor](#touch-first-control-deck-editor-settings--deck) · [Macros & Safety Gate](#macros-built-in-presets--dangerous-binding-guard) · [`.binds` Vault, Hardware API & OpenTrack](#binds-vault-hardware-api-led-udp-bridge--opentrack)

HUDnopy converts your real *Elite Dangerous* control bindings into a live, synchronized **Control Deck** across Desktop WPF and the HTTPS Web HUD.

---

## `.binds` Profile Parsing & Hardware Input (`BindingsService` & `InputSimulatorService`)

- **Odyssey Multi-Preset Scope Isolation (`StartPreset.4.start`):**
  - Parses Frontier's 1-line and 4-line `.start` files (`General`, `Ship`, `SRV`, `OnFoot`), merging scoped bindings without letting On-Foot presets overwrite Ship/General/SRV actions (while keeping Odyssey Ship Mode Switches like `GalaxyMapOpen` and `SystemMapOpen` in `Ship` scope).
  - Enforces XML DTD prohibition (`DtdProcessing.Prohibit`), validates relative `SelectedBindsFile` containment inside `BindingsFolderPath`, marks `UsingDefaultBindings = true` cleanly on parse errors, and drops unmapped default keys when overridden by valid profiles.
- **Zero-Focus-Steal WPF Control Deck & Cross-Platform `IInputInjector`:**
  - Desktop WPF Control Deck buttons, category tabs, `ChkAutoContextDeck`, 4 Power Distributor PIPs, 10 Quick Flight actions, 4 Combat PIP presets, and dynamic Comms quick-reply buttons use `Focusable="False"` so clicking them never steals keyboard focus from *Elite Dangerous*.
  - On **Linux / SteamOS Proton**, `LinuxInputInjector` prefers direct kernel **`/dev/uinput`** virtual USB keyboard injection via source-generated `[LibraryImport]` calls to `libc` (`ioctl`/`write`, zero external tool or per-key process spawn, works on Wayland, X11, and SteamOS gamescope; grant access via `KERNEL=="uinput", GROUP="input", MODE="0660", OPTIONS+="static_node=uinput"` and `sudo usermod -aG input "$USER"`). If `/dev/uinput` is not writable or fails to initialize, it falls back cleanly to **Wayland (`ydotool`)** or **X11 (`xdotool`)** using safe `ArgumentList` execution (zero shell strings, extended numpad/lock/F13–F24/`OEM_102` mappings, and `/proc/<pid>/cmdline` Proton detection). Non-ASCII chat text delegates to `xdotool` when X11 is available.
- **DirectInput Set-1 Hardware Scan Codes (Windows):**
  - Differentiates keyboard-simulatable actions (`CanSimulate = true`, using Primary → Secondary keyboard fallback) from HOTAS/joystick-only inputs while preserving non-keyboard modifier prefixes.
  - Emits DirectInput **Set-1 hardware scan codes** (including `RightShift` extended flags, valid `scanCode` checks, non-US ISO layout fidelity, and guaranteed `try/finally` key-up + full-loop modifier release).
  - Targets only verified *Elite Dangerous* processes (`FindEliteDangerousWindow` excludes web browsers and `EDLaunch.exe`).

---

## Touch-First Control Deck Editor (**Settings → Deck**)

Configured via **4 exclusive persisted accordions** (all controls `MinHeight >= 38` px):
1. **Deck Tabs (`ExpDeckTabs`):** Create, rename, reorder, or remove custom tabs (preserving at least 1 tab), and pick an **Auto-Context** rule (`DeckLayoutService.ResolveAutoContextTabId` evaluates in strict priority order: `onfoot → srv → landing → mining → combat → exploration` across **6 Auto-Contexts + Manual**):
   - **`onfoot`** — *On-Foot (Odyssey)* (`OnFoot`)
   - **`srv`** — *SRV* (`InSRV`)
   - **`landing`** — *Docking & Landing* (`LandingGearDown || Docked || Landed`)
   - **`mining`** — *Mining* (`HardpointsDeployed && AnalysisMode && !IsInDanger`)
   - **`combat`** — *Combat* (`HardpointsDeployed || IsInDanger`)
   - **`exploration`** — *Exploration* (`Supercruise && AnalysisMode`)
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
4. **JSON Backup & Import (`ExpDeckBackup`):** Atomic `.tmp` JSON Export and strictly validated JSON Import (`512 KB` effective `DeckLayoutService.TryImportTabsJson` cap, max **`32` tabs**, max **`128` buttons per tab**, reserving `__favorites__` ID, sanitizing `AccentHex`, requiring valid `ActionId`).

---

## Macros, Built-In Presets & Dangerous Binding Guard

- **Multi-Step Sequence Syntax:** Chain `.binds` actions, `Action*N` repeat counts (expanding repeated inputs automatically), custom macro IDs, and pauses (`DELAY:20..5000` ms) with `Seq:` or commas:
  - Example: `Seq:SetSpeedZero,DeployHeatSink,DELAY:350,UseShieldCell,IncreaseSystemsPower*2`
- **Hardened Execution Guards & Visual Timed Macro Builder:**
  - `SemaphoreSlim` serializes concurrent `ExecuteActionAsync` triggers cleanly and exposes live cancellation (`CancelActiveMacro()`, `POST /api/macro/cancel`).
  - `ValidateAndNormalizeMacroSteps()` caps macros at **32 steps**, enforces a cumulative **`25,000 ms` delay limit** (`MaxTotalDelayMs`), rejects empty steps and nested `Macro:` / `Seq:` recursion inside `Seq:` chains, and fails closed at `depth >= 3`. Both Desktop Settings and Web HUD (`#webTimedMacrosCard`, `/api/voice-macros`) include a **Visual Timed Macro Builder**.

### 7 Built-In Control Deck Macros (`InputSimulatorService.ExecuteMacroAsync`)
| Macro ID | Executed Sequence |
| --- | --- |
| `Macro:CombatPosture` | `ResetPowerDistribution, IncreaseSystemsPower*2, IncreaseWeaponsPower*2, DeployHardpointToggle` |
| `Macro:EscapePosture` | `ResetPowerDistribution, IncreaseSystemsPower*2, IncreaseEnginesPower*2, UseBoostJuice` |
| `Macro:ExplorationPosture` | `ResetPowerDistribution, IncreaseEnginesPower*2, PlayerHUDModeToggle` |
| `Macro:SilentEscape` | `ToggleButtonUpInput, DeployHeatSink, UseBoostJuice` |
| `Macro:TakeoffSequence` | `LandingGearToggle, DELAY:2000, ResetPowerDistribution, IncreaseEnginesPower*4, UseBoostJuice` |
| `Macro:LandingPrep` | `SetSpeedZero, DELAY:150, LandingGearToggle, DELAY:150, ShipSpotLightToggle` |
| `Macro:ExplorationFss` | `SetSpeedZero, DELAY:200, PlayerHUDModeToggle, DELAY:150, ExplorationFSSEnter` |

### 5 Default Zero-LLM Voice Macros (`VoiceMacroDefinition.CreateDefaults`)
| Trigger Phrases (ES / EN) | Action Executed |
| --- | --- |
| *"modo combate"* / *"postura de combate"* / *"combat mode"* / *"combat posture"* | `Macro:CombatPosture` |
| *"evasión máxima"* / *"modo escape"* / *"escape mode"* / *"evasive maneuvers"* | `Macro:EscapePosture` |
| *"escape silencioso"* / *"modo sigilo"* / *"silent escape"* / *"silent running"* | `Macro:SilentEscape` |
| *"preparar aterrizaje"* / *"landing prep"* / *"tren de aterrizaje"* | `SetSpeedZero, DELAY:150, LandingGearToggle, DELAY:150, ShipSpotLightToggle` |
| *"secuencia de despegue"* / *"despegue rapido"* / *"takeoff sequence"* / *"launch sequence"* | `Macro:TakeoffSequence` |

> [!WARNING]
> **Recursive Hands-Free Safety Block:** The 5 bindings below (plus `WISHLIST_CLEAR` and `DISCORD_SCREENSHOT`) are blocked during unattended Hands-Free voice turns, even when wrapped inside `Seq:`, `*N` repeats, or custom macros.

### 5 `DangerousHandsFreeBindings` (Blocked Recursively When Triggered Hands-Free)
1. `EjectAllCargo`
2. `EjectAllCargo_Buggy`
3. `SilentRunning`
4. `ToggleButtonUpInput`
5. `Macro:SilentEscape`

*(Additionally, destructive/sensitive AI actions `WISHLIST_CLEAR` and `DISCORD_SCREENSHOT` are blocked during unattended Hands-Free voice execution.)*

---

## `.binds` Vault, Hardware API, LED UDP Bridge & OpenTrack

### `.binds` Vault & Game Launcher (`BindsProfileLauncherService`)
- **Automated Patch Backups (`BindsVault/`):** Watches `BindingsFolderPath` for edits, creates deduplicated SHA-256 `.binds` snapshots up to a rolling history cap, and lets you save named hardware presets (**HOTAS / Xbox / VR**, always creating a pre-switch safety backup cleanly while enforcing vault containment validation).
- **Integrated Launcher:** Supports Steam (`steam://rungameid/359320`), Epic Games URI, standard `EDLaunch.exe`, or validated local `.exe` executables (blocking forward-slash/UNC remote executables) via Desktop **Settings → Paths (`ExpPathsBindsLauncher`)** and `/api/binds/vault`, `/api/binds/backup`.

### Interactive `.binds` Controls Trainer (`ControlsTrainerService`)
- Classifies primary and secondary HOTAS, keyboard, mouse, and gamepad bindings across **6 contexts** (`flight`, `combat`, `srv`, `onfoot`, `fss`, `camera`) via `GET /api/controls/trainer` (localized via `DeckTranslations.Present`), synchronized between Desktop `ViewControls` (`BtnToggleBindsTrainer`, `BindsTrainerPanel`, `GridBindsTrainer`) and Web `#tab-deck` (`#webBindsTrainerCard`, auto-refreshing on `deckConfigRevision`).

### OpenDeck / Elgato Stream Deck & Clones (`HUDnopy.OpenDeckBridge`), Hardware API & LED UDP Bridge (`HardwareTelemetrySnapshotBuilder`, `HardwareTelemetrySvgRenderer` & `HardwareTelemetryBridgeService`)
- **HTTP/WS Hardware Endpoints (Opt-In):** Exposes compact `< 1 KB` JSON state (`GET /api/hardware/state`), action catalog (`GET /api/hardware/catalog`), real-time push stream (`WS /ws/hardware`), loopback-only opt-in action dispatch (`POST /api/hardware/action`, `EnableHardwareActions = false` default with `Origin` / `Sec-Fetch-Site` / `Content-Type` guards), and dynamically updated **`144×144` SVG LCD icons** (`GET /api/hardware/icon/{key}.svg`) across **20 live icon keys** (plus `OFFLINE` tile) with XML 1.0 control/surrogate sanitization.
- **Standalone NativeAOT OpenAction Bridge (`HUDnopy.OpenDeckBridge`):** Zero-dependency `net10.0` executable (`hudnopy-opendeck-win.exe` / `hudnopy-opendeck-linux`) featuring fail-closed SHA-256 TLS pinning, dual WebSocket loops, `150 ms` clone-friendly trailing-edge SVG throttle, `50 ms` `radio_volume` / `85 ms` `pip_cycle` dial coalescing, monotonic `SendSeq` ordering, and `OFFLINE` reconnect backoff.
- **Plugin Packager (`OpenDeckPluginPackager`):** Installs or exports `com.hudnopy.deck.sdPlugin` (4 universal actions incl. `$B1` encoder dial, CSP-clean `sendToPlugin` Property Inspector, Unix `0755` permissions, symlink guards, isolated `hardware-bridge.json` discovery omitted from ZIPs) from Desktop **Settings** or Headless CLI (`--install-opendeck-plugin`, `--export-opendeck-plugin <zip>`).
- **Semantic RGB LED Patterns (`ResolveLedState`, 6 states):**
  - `alert_critical` (`#FF1A1A`, `blink_fast`) → `shields_down` (`#FF0055`, `pulse`) → `landing` (`#FFB300`, `solid`) → `supercruise` (`#2299FF`, `sweep`) → `hardpoints` (`#FF5500`, `solid`) → `normal` (theme accent, `solid`).
- **UDP LED Bridge:** Streams JSON telemetry packets (`IsAllowedLocalOrLanHost`) strictly to loopback or RFC1918 private LAN UDP targets (supporting IPv4/IPv6 `::1` mapping without COM/`System.IO.Ports`).

### OpenTrack 6-DoF Head Tracking (`HeadTrackingService`)
- Listens on configurable loopback UDP (`127.0.0.1:4242` default) for 48-byte IEEE 754 **OpenTrack 6-DoF** packets with configurable yaw/pitch thresholds (`HeadTrackingYawThresholdDeg` `8–70°`, default `22°`; `HeadTrackingPitchThresholdDeg` `8–60°`, default `18°`), `4°` exit hysteresis, and an active `SignalTimeout` timer.
- Automatically dims the desktop Mini-Overlay cleanly (`ApplyHeadTrackingDim`) and collapses secondary lines when looking away toward cockpit side panels, with `GuiFocus != 0` fallback (`OverlayDimOnGuiFocus`).

---

[← COVAS AI Copilot & Voice Pipeline](COVAS-AI-and-Voice.md) | [🏠 Wiki Home](Home.md) | [Web HUD, PWA & Network Security →](Web-HUD-and-Security.md)
