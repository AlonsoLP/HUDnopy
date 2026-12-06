# COVAS AI Copilot & Voice Pipeline

HUDnopy's modular AI Copilot (`HUDnopy.Core/Services/AiCopilotService.cs` + `HUDnopy.Core/Services/AiCopilot/*`) unifies local/cloud LLM streaming with zero-token cockpit analytics, multimodal screen vision, Level 3 safe self-configuration, offline Whisper STT, and a RAM-resident Piper Neural TTS daemon.

---

## AI Providers & Chat Interface (**Settings → AI Copilot** & **Activity → AI Copilot**)

### 3 Supported Providers
1. **Ollama / LM Studio *(Local, Free, Private)*:** Connects to loopback endpoints (e.g., `http://localhost:11434`), fetches installed models automatically, and supports local vision models (`llava`, `qwen2.5-vl`, `gemma3`).
2. **Google Gemini *(Default: `gemini-flash-lite-latest`)*:** DPAPI-encrypted API key transmitted strictly via **`x-goog-api-key` HTTP header** (never in query URLs). Supports real-time **SSE streaming**, direct native audio input, Screen Vision, and configurable **Thinking Mode** (`off` / `auto` / `on` — internal `thought:true` parts stripped cleanly).
3. **OpenAI / Groq / OpenRouter:** Supports OpenAI-compatible SSE streaming, model discovery, and Screen Vision (`TryBuildAiEndpointUri` blocks plain non-loopback `http://` URLs whenever an API key is supplied).

### WhatsApp-Style Chat Bubbles & Pinned 18-Band Mic Equalizer
- **WhatsApp-Style Bubbles (Desktop & Web Parity):** **CMDR** bubbles align right (`#182232`), **COVAS** bubbles align left (`#10151E`) with live token streaming inside the active bubble, read-only `Ctrl+C` selection, **double-click / double-tap anywhere on a bubble to copy**, **150-bubble** UI cap on Desktop / **200-bubble** UI cap on Web HUD, and a clean 4-button toolbar (**`⏹ Stop Voice`**, **`📋 Copy Chat`**, **`📝 Export Chat`**, **`🧹 Clear Chat`**).
- **Pinned 18-Band Goertzel Spectrum (`AiAudioVisualizer`):** Pinned above the chat log on Desktop & Web so it stays visible while chatting, animating real-time PCM16 microphone capture during Push-To-Talk / Hands-Free VAD as well as COVAS speech playback.
- **Screen Vision (`👁`), Commander Memory & Voice Timers:** Analyze a compressed snapshot of *Elite Dangerous*, store up to **20** persistent commander notes (`AiCommanderMemory`), and run spoken timers (`0–180 min`).

---

## Zero-LLM Instant Queries, 47 `[[QUERY]]` & 45 `[[ACTION]]` Handlers

### 11 Zero-LLM Instant Telemetry Queries (`0 ms`, 0 Tokens, All 6 Languages)
Short voice/text commands (`<= 6 words`) answer directly from live `ShipState` with zero LLM call:
1. **Fuel level** *(fuel / combustible / carburant / treibstoff / топливо / combustivel)*
2. **Hull & shields** *(hull / casco / coque / hulle / корпус)*
3. **Assigned landing pad** *(landing pad / plataforma / aire d atterrissage / landeplatz / площадка / onde pouso)*
4. **Remaining route jumps** *(jumps left / saltos / sauts / sprunge / прыжки / quantos saltos)*
5. **Credit balance** *(credits / balance / creditos / кредиты)*
6. **Current system & location** *(where am i / donde estoy / ou suis je / wo bin ich / где я / onde estou)*
7. **Cargo hold** *(cargo / carga / soute / fracht / груз / porao)*
8. **Limpets count** *(limpets / drones / drohnen / дроны)*
9. **Unsold exploration & exobiology value** *(unsold exploration / valor sin vender / donnees non vendues / unverkaufte daten / непроданные данные / dados nao vendidos)*
10. **Current locked target** *(target / objetivo / cible / ziel / цель / alvo)*
11. **Next jump star scoopable?** *(next star / siguiente estrella / prochaine etoile / nachster stern / следующая звезда / proxima estrela)*

### 47 Read-Only `[[QUERY:...]]` Analytics (Up to 3 Per Turn)
- **30 Local/Telemetry Queries:** `MATERIAL`, `EXPLORATION`, `MISSIONS`, `REPORT`, `PROFILE`, `FLEET`, `CARGO_PROFIT`, `WISHLIST`, `SURFACE`, `PASSENGERS`, `SERVER`, `ALERTS`, `LANDING_PAD`, `FUEL_EMERGENCY`, `EXPEDITION`, `WEB_HUD`, `SPANSH_SYSTEM`, `LOGBOOK`, `CAPI_JOURNAL`, `STATION`, `SYNTHESIS`, `ODYSSEY_GEAR`, `EXOBIO_VALUE`, `RECENT_EVENTS`, `GALPEDIA`, `LOADOUT`, `TARGET`, `SERVICES_HEALTH`, `RADIO`, `BOOKMARKS`.
- **17 Remote Cached Queries *(60-second TTL)*:** `SYSTEM`, `EDSM_TRAFFIC`, `EDSM_DISTANCE`, `EDSM_DISCOVERY`, `EDSM_STATIONS`, `EDSM_NEARBY`, `SPANSH`, `SPANSH_BODIES`, `SPANSH_CARRIERS`, `SPANSH_TRADE`, `SPANSH_MINING`, `ARDENT`, `CARGO_BEST_SELL`, `DSSA`, `BGS`, `INARA`, `COMMUNITY_GOALS`.

### 45 Embedded `[[ACTION:...]]` Handlers (Up to 8 Per Reply)
- **Flight, Navigation & Deck:** `BIND`, `HUD_MODE`, `PIP_PRESET` (`combat`, `tank`, `escape`, `explore`, `mining`, `balanced`), `SURFACE_TARGET`, `BOOKMARK`, `NAV_BOOKMARK`, `COPY`, `UI`, `DELAY` (`100–5000 ms`), `ALERTS_CLEAR`, `RESET_SESSION` (`combat`|`mining`), `MINING_FILTER`.
- **Spansh, Exports & Comms:** `SPANSH`, `SPANSH_ROUTE`, `SPANSH_ITEM`, `SPANSH_TRADE`, `SPANSH_MINING`, `COLONISATION_SUPPLIER`, `EXPORT_SHIP` (`edsy`|`coriolis`), `TRITIUM_CALC` (`0–100,000 LY`), `GALNET_READ`, `WISHLIST_ADD`, `WISHLIST_CLEAR`, `REMEMBER`, `FORGET`, `TIMER` (`0–180 min`), `NOTE`, `INARA_OPEN`.
- **Discord & Community Sync:** `DISCORD`, `DISCORD_SUMMARY` (`session`|`ship`), `DISCORD_EXPEDITION`, `DISCORD_SCREENSHOT`, `DISCORD_CARRIER`, `DISCORD_BUILD`, `CAPI_SYNC`, `CAPI_JOURNAL`, `BGS_REFRESH`, `DSSA_FIND`, `ARDENT_SEARCH`, `GALAXY_REFRESH`.
- **Config-Proposal Routed & Radio:** `RADIO` (`play` / `stop` / station / `volume:0..100` → Level 3), `VOICE_RATE` (→ Level 3), `BGS_WATCH_ADD` / `BGS_WATCH_REMOVE` (→ Level 3), `TOGGLE_INTEGRATION` (→ Level 3).

---

## Level 3 Config Auditor & Global Floating Confirmation Popup

1. **On-Demand Config Audit (`QueryAppConfigAudit`):** Automatically summarizes your live non-secret settings (audio gains/mutes, Whisper model, wake word, alert thresholds, BGS watchlist, enabled integrations) in all **6 languages** while **strictly excluding** API keys, Discord webhooks, cAPI tokens, and the Web HUD PIN.
2. **Global Floating Popup (`CovasProposalPopup` / `#webCovasProposalPopup`):**
   - Visible top-center across **all tabs** on both Desktop and Web HUD (`1/N` FIFO badge, max `30` queued, `120 s` auto-expiration TTL, `1-tap ✓ Apply`, `✓✓ Apply All`, and `✕ Dismiss`).
   - **Zero-LLM 6-Language Voice Confirmation:** Say *"Confirm" / "Apply" / "Confirm all" / "Cancel" / "Dismiss all"* (`<= 4 words`, matching ES/EN/FR/DE/RU/PT triggers and safe wake-word bypass for explicit verbs) to accept or reject proposals instantaneously without calling the LLM.

### All 36 Whitelisted `[[PROPOSE_CONFIG|key|value|question]]` Keys
*(Numeric words & `%`/`s`/`g` unit suffixes parsed across all 6 languages; positive volume changes auto-unmute cleanly; `RemoveBgsFaction` uses fuzzy Whisper matching.)*

| Group (Count) | Exact Whitelisted Keys & Validated Ranges / Values |
| --- | --- |
| **Integrations (13)** | `EnableEliteBgsWatchlist`, `AddBgsFaction` *(string)*, `RemoveBgsFaction` *(fuzzy match)*, `EnableEdsmSync`, `EnableInaraSync`, `EnableEddnUpload`, `EnableFrontierCapi`, `EnableSpanshSystemData`, `EnableArdentMarketApi`, `EnableGalpedia`, `EnableEdastroDssa`, `EnableCanonnUpload`, `EnableDiscord` |
| **COVAS Voice & STT (8)** | `AiRequireWakeWord` *(bool)*, `AiWakeWord` *(`2–24 chars`)*, `AiWakeWordFollowUpEnabled` *(bool)*, `AiWakeWordFollowUpSeconds` *(`5–60 s`)*, `AiPttAutoStopOnSilence` *(bool)*, `AiAutoDisableWhenNoMic` *(bool)*, `AiSpeakReplies` *(bool)*, `WhisperModelId` *(`tiny` \| `base`)* |
| **Audio Mixer & Voice DSP (11)** | `AudioMasterVolumePercent` *(`0–100`)*, `AudioMasterMuted` *(bool)*, `AudioVoiceVolumePercent` *(`0–100`)*, `AudioVoiceMuted` *(bool)*, `AlertSoundVolumePercent` *(`0–100`)*, `AudioAlertsMuted` *(bool)*, `RadioVolumePercent` *(`0–100`)*, `AudioRadioMuted` *(bool)*, `SpeechRate` *(`-5..+5`)*, `AudioVoiceDspMode` *(`natural` \| `covas` \| `eva`)*, `AudioRogerBeepEnabled` *(bool)* |
| **Alert Thresholds (4)** | `FuelLowThresholdPercent` *(`10–60%`)*, `FuelCriticalThresholdPercent` *(`5–30%`, `< FuelLow`)*, `HullCriticalThresholdPercent` *(`15–80%`)*, `HighGravityThresholdG` *(`0.5–5.0 G`, step `0.1`)* |

---

## Voice Input, Wake Word, Whisper STT & Piper Neural TTS

- **Global Push-to-Talk (`Ctrl+Alt+V` or custom hotkey):** Works globally even while *Elite Dangerous* is focused (`60 s` max recording safety cap, general hotkey parsing across `Ctrl`/`Alt`/`Shift` + `A–Z`/`0–9`/`Space`/`F1–F24`). Supports opt-in **`AiPttAutoStopOnSilence`** (~`960 ms` silence auto-submit).
- **Hands-Free Adaptive VAD & Barge-In:** Self-calibrating ambient noise floor + ZCR speech detector with a **`900 ms` barge-in pre-buffer grace window** so interrupting COVAS TTS preserves opening words cleanly.
- **Strict Wake Word + Fuzzy Match + Follow-Up Window:** Matches `"COVAS"` phonetically (`v`/`b`, `k`/`c`, `z`/`s` + Levenshtein `<= 1`: `"cobas"`, `"kovas"`, `"copas"`) in Whisper STT and strictly classifies Gemini audio via `[[WAKE]]`/`[[IGNORE]]`. Opt-in **Follow-Up Window** (off by default; `5–60 s`, default `15 s`) allows natural follow-up turns without repeating `"COVAS"`.
- **Hot-Plug Mic Auto-Disable (`AiAutoDisableWhenNoMic`, default `true`):** Watches Windows `MMDeviceEnumerator` (`250 ms` debounce) & Web `devicechange`, disposing `WaveIn` handles cleanly when unplugged and guarding Safari/Firefox/Brave empty device lists prior to permission grant.
- **Dangerous Hands-Free Gate (`DangerousHandsFreeBindings`):** Blocks **`EjectAllCargo`**, **`EjectAllCargo_Buggy`**, **`SilentRunning`**, **`ToggleButtonUpInput`**, and **`Macro:SilentEscape`** recursively (failing closed at `depth >= 3`) across `Seq:` and custom macros during unattended Hands-Free execution, and explicitly blocks `WISHLIST_CLEAR` and `DISCORD_SCREENSHOT` during Hands-Free voice turns.

### Resident Offline Whisper STT (`WhisperSttService.Catalog` — 2 Models)
Runs `whisper-server.exe` on loopback HTTP (`~120–250 ms`, Elite vocabulary `--prompt`: `COVAS, BGS, tick, FSD, Supercruise`, auto-recovery + CLI fallback):
- **`tiny`** (`ggml-tiny.bin`, **~75 MB**) — Fastest inference, multilingual
- **`base`** (`ggml-base.bin`, **~142 MB**) — Balanced accuracy, multilingual

### Warm Piper Neural TTS Daemon (`PiperTtsService.Catalog` — 11 Voices Across 6 Languages)
Kept warm in RAM with parallel next-sentence pre-synthesis (`~100–150 ms`; engine ~20 MB, ~60 MB per voice; ★ = included in the **6-Language Pack** download):

| Language | Voice ID | Quality | Pack★ | Notes |
| --- | --- | --- | :---: | --- |
| `es-ES` | `es_ES-davefx-medium` | Medium | ★ | Spanish Male (natural telemetry) |
| `es-ES` | `es_ES-sharvard-medium` | Medium | — | Spanish Female / Dual neutral |
| `es-ES` | `es_MX-claude-high` | **High** | — | Latin American Spanish |
| `en-GB` | `en_GB-alba-medium` | Medium | ★ | British Female *(COVAS classic)* |
| `en-GB` | `en_GB-northern_english_male-medium` | Medium | — | British Male |
| `en-GB` | `en_US-lessac-medium` | Medium | — | Clear Neutral US English |
| `fr-FR` | `fr_FR-siwis-medium` | Medium | ★ | French Female |
| `de-DE` | `de_DE-thorsten-medium` | Medium | ★ | German Male |
| `ru-RU` | `ru_RU-dmitri-medium` | Medium | ★ | Russian Male |
| `ru-RU` | `ru_RU-irina-medium` | Medium | — | Russian Female |
| `pt-BR` | `pt_BR-faber-medium` | Medium | ★ | Brazilian Portuguese Male |
