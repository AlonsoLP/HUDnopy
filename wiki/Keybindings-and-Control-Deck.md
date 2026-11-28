# Keybindings and Control Deck

HUDnopy parses your active Elite Dangerous `.binds` XML profile (`Services/BindingsService.cs`) and turns it into an interactive desktop and Web HUD control deck (`Services/InputSimulatorService.cs`).

## `.binds` Profile Parsing

- Automatically discovers `.binds` files in `%LocalAppData%\Frontier Developments\Elite Dangerous\Options\Bindings` (configurable in **Settings → Game, Files & Controls**).
- Displays human-readable key labels and modifiers localized across all 6 languages.
- Supports filtering out unassigned actions (**Hide unassigned bindings**) and instant hot-reloading after in-game binding edits.

## Touch-First Control Deck Editor (**Settings → Deck**)

HUDnopy includes a full visual Control Deck Editor (`Services/DeckLayoutService.cs`, `UI/MainWindow.DeckEditor.cs`) synchronized in real time between Desktop WPF and the Web HUD:

- **Custom Tabs & `★ Favorites`:** Create, rename, reorder, hide, or delete deck tabs starting from your default `.binds` layout. Starring any button (`★`) automatically populates a dedicated **`★ Favorites`** first tab.
- **Per-Tab Auto-Context:** Assign any tab to activate automatically on live `Status.json` states (`Combat`, `SRV`, `On-Foot (Odyssey)`, `Landing / Docked`, or `Manual`).
- **Button Customization:** Pick any `.binds` action or multi-step inline macro (`DELAY:<ms>`), choose from 12 quick-pick icons, adjust button size with a touch stepper (`0.5×`–`4.0×`), pick quick color swatches or custom `#RRGGBB` accent borders, toggle **⚠ Confirm double tap** for critical bindings, and preview the button live.
- **Live Telemetry Highlighting & Tactile SFX:** Active ship toggles (Landing Gear, Cargo Scoop, Lights, Night Vision, Hardpoints, Silent Running, FA-Off) highlight automatically on the deck, with optional tactile click SFX.
- **Portable JSON Layouts:** Export/Import your custom Control Deck layout as JSON, or restore defaults in one tap.

## Macros, Voice Macros & Window Focus

- Supports multi-step inline **Deck Macros** (`LandingGearToggle, DELAY:150, ShipSpotLightToggle`) and `DeckMacroDefinition` sequences with configurable delays.
- Supports **Zero-LLM Voice Macros** (`Settings → AI Copilot`) that match custom spoken phrases locally in 0 ms and execute `.binds` + `DELAY` sequences without calling any AI provider.
- Supports a system-wide **Global Push-to-Talk Hotkey** (default `Ctrl+Alt+V`) for COVAS voice input in fullscreen or VR without `Alt+Tab`.
- When **Focus game window on input** is enabled, `InputSimulatorService` brings the Elite Dangerous window to the foreground before dispatching Windows `SendInput` scancodes, ensuring reliable execution from both the desktop deck and the remote Web HUD.
