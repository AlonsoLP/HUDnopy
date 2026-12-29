# COVAS AI Copilot & Voice Pipeline

**Contents:** [Providers Comparison](#3-supported-providers) · [Voice Pipeline Diagram](#voice--ai-pipeline-overview) · [Chat, Cadet Tutor & Vision](#whatsapp-style-chat-bubbles-token-savings--pinned-18-band-mic-equalizer) · [Zero-LLM, 48 Queries & 46 Actions](#zero-llm-instant-telemetry-48-query--46-action-handlers) · [Level 3 Config Auditor (36 Keys)](#level-3-config-auditor--global-floating-confirmation-popup) · [Whisper STT & 14 Piper Voices](#voice-input-wake-word-whisper-stt--piper-neural-tts)

HUDnopy's modular AI Copilot (`HUDnopy.Core/Services/AiCopilot/AiCopilotService.cs` + `HUDnopy.Core/Services/AiCopilot/*`) unifies local/cloud LLM streaming with zero-token cockpit analytics, multimodal screen vision (including Mission Board & Pioneer/Bartender OCR), Ship COVAS Profiles, Approach Briefings, Level 3 safe self-configuration, offline Whisper STT, and a RAM-resident Piper Neural TTS daemon.

## Voice & AI Pipeline Overview

```mermaid
flowchart LR
  MIC["Mic / PTT / Hands-Free VAD"] --> STT["In-Process Whisper.net STT (tiny / base / small)"]
  STT --> WAKE{"Wake Word / Follow-Up"}
  WAKE --> ZERO{"Zero-LLM Match?"}
  ZERO -- "Yes (0 tokens)" --> FAST["Instant Local Telemetry Reply"]
  ZERO -- "No" --> LLM["LLM SSE Stream (Ollama / Gemini / OpenAI)"]
  LLM --> TAGS["ReAct [[QUERY]] (48) & [[ACTION]] (46)"]
  TAGS --> PROP["Level 3 Config Proposal Popup (36 keys)"]
  FAST --> TTS["Piper Neural TTS (14 voices) + WASAPI DSP"]
  LLM --> TTS
```

---

## AI Providers & Chat Interface (**Settings → AI Copilot** & **Activity → AI Copilot**)

### 3 Supported Providers
1. **Ollama / LM Studio *(Local, Free, Private)*:** Connects to loopback endpoints (e.g., `http://localhost:11434`), fetches installed models automatically, and supports local vision models (`llava`, `qwen2.5-vl`, `gemma3`).
2. **Google Gemini *(Default: `gemini-flash-lite-latest`)*:** DPAPI-encrypted API key transmitted strictly via **`x-goog-api-key` HTTP header** (never in query URLs). Supports real-time **SSE streaming** (bounded `4 MB` / `45 s` idle timeout), direct native audio input, Screen Vision, and configurable **Thinking Mode** (`off` / `auto` / `on` mapped to `"no"` / `"auto"` / `"yes"` — `<thinking>` / `thought:true` parts stripped cleanly).
3. **OpenAI / Groq / OpenRouter:** Supports OpenAI-compatible SSE streaming, model discovery, and Screen Vision (`TryBuildAiEndpointUri` blocks plain non-loopback `http://` URLs whenever an API key is supplied).

| Provider | Cost | Privacy | Screen Vision | Native Audio | Recommended Setup |
| --- | --- | --- | :---: | :---: | --- |
| **Ollama / LM Studio** | Free | 100% Local | ✅ *(vision models)* | ❌ *(use Whisper)* | `qwen2.5` / `llama3.2` / `llava` |
| **Google Gemini** | Free tier / Paid | Cloud (`x-goog-api-key`) | ✅ | ✅ | `gemini-flash-lite-latest` |
| **OpenAI / Groq / OpenRouter** | Paid / Free tiers | Cloud (DPAPI key) | ✅ *(model-dependent)* | ❌ *(use Whisper)* | OpenAI-compatible SSE models |

### WhatsApp-Style Chat Bubbles, Token Savings & Pinned 18-Band Mic Equalizer
- **WhatsApp-Style Bubbles (Desktop & Web Parity):** **CMDR** bubbles align right (`#182232`), **COVAS** bubbles align left (`#10151E`) with live token streaming inside the active bubble (`SentenceStreamSpeaker` + in-flight `[[CALLSIGN:...]]` tag stripping), read-only `Ctrl+C` selection, **double-click / double-tap anywhere on a bubble to copy**, **150-bubble** UI cap on Desktop / **200-bubble** UI cap on Web HUD, and a clean 4-button toolbar (**`⏹ Stop Voice`**, **`📋 Copy Chat`**, **`📝 Export Chat`**, **`🧹 Clear Chat`**).
- **Prompt Caching & Token Optimization (`AiPromptBuilder`):** Dynamically prunes disabled integration `[[QUERY:...]]` / `[[ACTION:...]]` clauses and omits action/proposal sections on read-only turns while preserving LLM prompt prefix/KV caching, pre-injects ready **Spansh** / **Powerplay** / offline faction summaries, and tracks real-time **`ZeroTokenResponses` vs `LlmTurns`** savings (`TxtAiSavingsBadge` in Desktop, `aiMetrics` + `#webAiSavingsBadge` in Web HUD).
- **Pinned 18-Band Goertzel Spectrum (`AiAudioVisualizer`):** Pinned above the chat log on Desktop & Web so it stays visible while chatting, animating real-time PCM16 microphone capture during Push-To-Talk / Hands-Free VAD as well as COVAS speech playback.
- **New Commander Cadet Tutor (`CadetTutorService`):** Opt-in Zero-LLM coaching mode (`EnableCadetTutorMode`, optional `CadetTutorSpeakTts`) delivering **16 localized 2-sentence guidance tips** once per milestone per Commander `FID` (first interdiction, fuel scoop, overheating, high-G, canopy breach, shields down, FSS/DSS, low fuel, etc.) across Desktop `CadetTutorCard`, Web `#webCadetTutorCard`, and `POST /api/cadet-tutor/control`.
- **Screen Vision (`👁`), Commander Memory & Voice Timers:** Analyze a compressed snapshot of *Elite Dangerous*, store up to **20** persistent commander notes (`AiCommanderMemory`), and run spoken timers (`0–180 min`, firing optional mobile push + alert upon expiry).

### Ship COVAS Profiles, Approach Briefing & Specialized Vision
- **Ship COVAS Profiles (`ShipCovasProfileResolver`):**
  - Automatically classifies the active loadout across **5 ship roles** (`combat`, `exploration`, `mining`, `trade`, `carrier`) or applies per-ship custom overrides.
  - Dynamically overrides COVAS **Personality**, **Verbosity** (tuning LLM `maxTokensOverride` & thinking budget), **Voice DSP** (`natural`, `covas`, `eva`), and **Piper Neural TTS voice** (safely falling back to installed voices if an override is not yet downloaded), showing active profile badges in Desktop (`TxtAiActiveProfileBadge`) and Web (`#webAiProfileBadge`).
- **Approach Briefing & Tactical Signal Filtering (`AiApproachBriefing`, `AiChatterUseCommsDsp`):**
  - Opt-in spoken settlement/station briefing on `ApproachSettlement` and `SupercruiseExit` (with 3-minute deduplication), subspace Comms DSP chatter (`ReceiveText` authority & scan narration), and a proactive warning cue when jumping (`StartJump`) to a **non-scoopable star below `30%` fuel**.
  - Tactical `FSSSignalDiscovered` callouts automatically exclude player **Fleet/Squadron Carriers**, Megaships, Stations, Outposts, Installations, and Nav Beacons (preventing false alerts from carrier names containing keywords like *"Guardian"*), and restrict HGE fallback detection strictly to `SignalType == "USS"`.
  - For player chat translation and quick-reply presets, see **[Local Chat Translator & Comms Quick-Reply](Flight-Combat-and-Docking.md)**.
- **Specialized Screen Vision (`SpecializedVisionService`):**
  - Runs high-legibility stateless capture (`1600 px`, JPEG quality `85`, `maxTokensOverride: 1600`) triggered from UI buttons, REST (`/api/vision/mission-board`, `/api/vision/pioneer`, `/api/vision/pioneer-finds`), or 6-language voice triggers:
    - **Mission Board Analyzer:** Evaluates visible offers against missing `EngineeringWishlistService` materials, overlapping vs non-overlapping **Massacre Stacks**, and watched **BGS** factions.
    - **Pioneer Supplies / Bartender OCR:** Detects G2/G3 pre-engineered weapons & suits, persists verified finds atomically to `pioneer-finds.json`, formats *Sharing is Caring* clipboard posts, and supports explicit opt-in Discord sharing.

---

## Zero-LLM Instant Telemetry, 48 `[[QUERY]]` & 46 `[[ACTION]]` Handlers

### >20 Zero-LLM Instant Telemetry & Command Categories (`0 ms`, 0 Tokens, All 6 Languages)
Short voice/text commands answer directly from live `ShipState` and local services with zero LLM tokens:
- **Core Cockpit & Vitals:** Fuel level, hull & shields, assigned landing pad, remaining route jumps, credit balance, current system/location, cargo hold, limpets count, unsold exploration/exobiology value, locked target, next jump star scoopability, UTC time, active commander FID, and Mission Board / Pioneer vision voice triggers (`SpecializedVisionService`).
- **Tactical, Exploration & Economy Commands:** Pre-flight checklists, surface navigation coordinates, Persistent Route Feeder (`next jump`), Carrier upkeep & arbitrage, Anti-Xeno posture, smuggling/rare goods tracking & **Nearby Rare Goods Finder** (`"nearby rare goods"`, `"materias raras cercanas"` — privacy-redacted under `HideLocation`), Voice-to-Pin Field Notes (`save note: ...`), GalNet Voice Player (`read galnet`, `next galnet`), Material Farming Cheatsheet (`how to farm ...`), offline Spansh Faction lookup, **Streamer Privacy** (`streamer mode`), **Bulk Sales Tax**, **Stored Modules**, **Ship Integrity**, **Asteroid Respawns**, **Astrophotography**, **Synthesis / Jumponium**, **Notoriety**, **Combat Post-Mortem**, **Buckyball Splits**, **Unlock Roadmap**, **At-Risk Capital**, **AFK Guardian**, **Jump Range Sandbox**, **Station Quick-Flip**, **Pad Size Guard**, **Cadet Mode**, **CQC / Arena**, **Galactic Codex**, **Lore Radar**, and **Comms Quick-Reply** voice presets (`send salute`, etc.).

### 48 Read-Only `[[QUERY:...]]` Analytics (Up to 3 Per Turn)
- **Local & Cached System/Faction Queries:** `MATERIAL`, `EXPLORATION`, `MISSIONS`, `REPORT`, `PROFILE`, `FLEET`, `CARGO_PROFIT`, `WISHLIST`, `SURFACE`, `PASSENGERS`, `SERVER`, `ALERTS`, `LANDING_PAD`, `FUEL_EMERGENCY`, `EXPEDITION`, `WEB_HUD`, `SPANSH_SYSTEM`, `LOGBOOK`, `CAPI_JOURNAL`, `STATION`, `SYNTHESIS`, `ODYSSEY_GEAR`, `EXOBIO_VALUE`, `RECENT_EVENTS`, `GALPEDIA`, `LOADOUT`, `TARGET`, `SERVICES_HEALTH`, `RADIO`, `BOOKMARKS`, `FACTION` (queries Spansh offline factions dump + EliteBGS fallback).
- **17 Remote Cached Queries *(60-second TTL)*:** `SYSTEM`, `EDSM_TRAFFIC`, `EDSM_DISTANCE`, `EDSM_DISCOVERY`, `EDSM_STATIONS`, `EDSM_NEARBY`, `SPANSH`, `SPANSH_BODIES`, `SPANSH_CARRIERS`, `SPANSH_TRADE`, `SPANSH_MINING`, `ARDENT`, `CARGO_BEST_SELL`, `DSSA`, `BGS`, `INARA`, `COMMUNITY_GOALS`.

### 46 Embedded `[[ACTION:...]]` Handlers (Up to 8 Per Reply)
- **Flight, Navigation & Deck:** `BIND`, `HUD_MODE`, `PIP_PRESET` (`combat`, `tank`, `escape`, `explore`, `mining`, `balanced`), `SURFACE_TARGET`, `BOOKMARK`, `NAV_BOOKMARK`, `COPY`, `UI`, `DELAY` (`100–5000 ms`), `ALERTS_CLEAR`, `RESET_SESSION` (`combat`|`mining`), `MINING_FILTER`.
- **Spansh, Logbook, Exports & Comms:** `SPANSH`, `SPANSH_ROUTE`, `SPANSH_ITEM`, `SPANSH_TRADE`, `SPANSH_MINING`, `COLONISATION_SUPPLIER`, `EXPORT_SHIP` (`edsy`|`coriolis`), `TRITIUM_CALC` (`0–100,000 LY`), `GALNET_READ`, `LOGBOOK_GENERATE`, `WISHLIST_ADD`, `WISHLIST_CLEAR`, `REMEMBER`, `FORGET`, `TIMER` (`0–180 min`), `NOTE`, `INARA_OPEN`.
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
| **COVAS Voice & STT (8)** | `AiRequireWakeWord` *(bool)*, `AiWakeWord` *(`2–24 chars`)*, `AiWakeWordFollowUpEnabled` *(bool)*, `AiWakeWordFollowUpSeconds` *(`5–60 s`)*, `AiPttAutoStopOnSilence` *(bool)*, `AiAutoDisableWhenNoMic` *(bool)*, `AiSpeakReplies` *(bool)*, `WhisperModelId` *(`tiny` \| `base` \| `small`)* |
| **Audio Mixer & Voice DSP (11)** | `AudioMasterVolumePercent` *(`0–100`)*, `AudioMasterMuted` *(bool)*, `AudioVoiceVolumePercent` *(`0–100`)*, `AudioVoiceMuted` *(bool)*, `AlertSoundVolumePercent` *(`0–100`)*, `AudioAlertsMuted` *(bool)*, `RadioVolumePercent` *(`0–100`)*, `AudioRadioMuted` *(bool)*, `SpeechRate` *(`-5..+5`)*, `AudioVoiceDspMode` *(`natural` \| `covas` \| `eva`)*, `AudioRogerBeepEnabled` *(bool)* |
| **Alert Thresholds (4)** | `FuelLowThresholdPercent` *(`10–60%`)*, `FuelCriticalThresholdPercent` *(`5–30%`, `< FuelLow`)*, `HullCriticalThresholdPercent` *(`15–80%`)*, `HighGravityThresholdG` *(`0.5–5.0 G`, step `0.1`)* |

---

## Voice Input, Wake Word, Whisper STT & Piper Neural TTS

- **Global Push-to-Talk (`Ctrl+Alt+V` or custom hotkey):** Works globally even while *Elite Dangerous* is focused (`60 s` max recording safety cap, general hotkey parsing across `Ctrl`/`Alt`/`Shift` + `A–Z`/`0–9`/`Space`/`F1–F24`). Supports opt-in **`AiPttAutoStopOnSilence`** (~`960 ms` silence auto-submit).
- **Hands-Free Adaptive VAD & Barge-In:** Self-calibrating ambient noise floor + ZCR speech detector with a **`900 ms` barge-in pre-buffer grace window** so interrupting COVAS TTS preserves opening words cleanly.
- **Strict Wake Word + Fuzzy Match + Follow-Up Window:** Matches `"COVAS"` phonetically (`v`/`b`, `k`/`c`, `z`/`s` + Levenshtein `<= 1`: `"cobas"`, `"kovas"`, `"copas"`) in Whisper STT and strictly classifies Gemini audio via `[[WAKE]]`/`[[IGNORE]]`. Opt-in **Follow-Up Window** (off by default; `5–60 s`, default `15 s`) allows natural follow-up turns without repeating `"COVAS"`.
- **Hot-Plug Mic Auto-Disable (`AiAutoDisableWhenNoMic`, default `true`):** Watches Windows `MMDeviceEnumerator` (`250 ms` debounce) & Web `devicechange`, disposing `WaveIn` handles cleanly when unplugged and guarding Safari/Firefox/Brave empty device lists prior to permission grant.
> [!WARNING]
> **Hands-Free Safety Gate (`DangerousHandsFreeBindings`):** **`EjectAllCargo`**, **`EjectAllCargo_Buggy`**, **`SilentRunning`**, **`ToggleButtonUpInput`**, and **`Macro:SilentEscape`** are blocked recursively (failing closed at `depth >= 3`, including `*N` repeat suffixes) across `Seq:` and custom macros during unattended Hands-Free execution, alongside `WISHLIST_CLEAR` and `DISCORD_SCREENSHOT`.

### In-Process Offline Whisper STT (`WhisperSttService.Catalog` — 3 Models)
Runs cross-platform in-process `Whisper.net` inference on Windows & Linux x64 (zero external subprocesses, localized 6-language Elite vocabulary prompts, and Web MFD WAV upload fallback):
- **`tiny`** (`ggml-tiny.bin`, **~75 MB**) — Fastest inference, multilingual
- **`base`** (`ggml-base.bin`, **~142 MB**) — Balanced accuracy, multilingual
- **`small`** (`ggml-small-q5_1.bin`, **~190 MB**) — Higher quantized accuracy, multilingual
- **On-Demand Opt-In Vulkan GPU Acceleration (`WhisperUseGpuVulkan = false`):** Downloads the version-pinned `Whisper.net.Runtime.Vulkan` package strictly on demand from `api.nuget.org` (HTTPS allowlist, Zip-Slip/symlink/size-bomb-safe staging, `win-x64` / `linux-x64` / `linux-arm64` RID filtering), verifies the Vulkan loader before initialization, and falls back to CPU automatically on missing loaders or runtime failures.

### Warm Piper Neural TTS Daemon (`PiperTtsService.Catalog` — 14 Voices Across 6 Languages)
Kept warm in RAM with parallel next-sentence pre-synthesis (`~100–150 ms`; engine ~20 MB, ~60 MB per voice; ★ = included in the **6-Language Pack** download; also configurable per ship role via **Ship COVAS Profiles**):

| Language | Voice ID | Quality | Pack★ | Notes |
| --- | --- | --- | :---: | --- |
| `es-ES` | `es_ES-davefx-medium` | Medium | ★ | Spanish Male (natural telemetry) |
| `es-ES` | `es_ES-sharvard-medium` | Medium | — | Spanish Female / Dual neutral |
| `es-ES` | `es_MX-claude-high` | **High** | — | Latin American Spanish |
| `en-GB` | `en_GB-alba-medium` | Medium | ★ | British Female *(COVAS classic)* |
| `en-GB` | `en_GB-northern_english_male-medium` | Medium | — | British Male |
| `en-GB` | `en_US-lessac-medium` | Medium | — | Clear Neutral US English |
| `fr-FR` | `fr_FR-siwis-medium` | Medium | ★ | French Female |
| `fr-FR` | `fr_FR-tom-medium` | Medium | — | French Male |
| `de-DE` | `de_DE-thorsten-medium` | Medium | ★ | German Male |
| `de-DE` | `de_DE-kerstin-low` | Low | — | German Female |
| `ru-RU` | `ru_RU-dmitri-medium` | Medium | ★ | Russian Male |
| `ru-RU` | `ru_RU-irina-medium` | Medium | — | Russian Female |
| `pt-BR` | `pt_BR-faber-medium` | Medium | ★ | Brazilian Portuguese Male |
| `pt-BR` | `pt_BR-edresson-low` | Low | — | Brazilian Portuguese Alt |

---

[← Audio Mixer & Cockpit Radio](Audio-Mixer-and-Cockpit-Radio.md) | [🏠 Wiki Home](Home.md) | [Keybindings, Macros & Control Deck →](Keybindings-and-Control-Deck.md)
