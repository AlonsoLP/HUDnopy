# AI Copilot and Voice (COVAS, Whisper & Piper TTS)

HUDnopy includes a built-in conversational AI Copilot (**COVAS**) with live ship telemetry awareness, optional safe game actions, voice input (Push-to-Talk, Hands-Free VAD, and **Resident Offline Whisper STT**), and local neural speech synthesis via **Piper TTS**. For the 4-channel WASAPI Audio Mixer and Subspace Cockpit Radio, see **[Alerts, Audio and Subspace Radio](Alerts-Audio-and-Radio.md)**.

## AI Provider Setup

Open **Settings → AI Copilot** and enable the master toggle. Exactly **one** provider is active at a time:

1. **Local (Ollama / LM Studio):**
   - Point **Endpoint** to your local OpenAI-compatible server (default: `http://localhost:11434/v1`).
   - Click **🔄** to query `/v1/models` and pick an installed model.
   - Voice input uses **Offline Whisper STT** (recommended) or Windows built-in speech recognition (`System.Speech.Recognition`).
2. **Cloud: Google Gemini API:**
   - Default model: `gemini-flash-lite-latest`. Paste your Gemini API key and click **🔄** to list available `generateContent` models.
   - Supports configurable **Thinking Mode** (`no`, `auto`, `yes`) with a subtle `COVAS ⚡` / `COVAS 🧠` indicator in `auto` mode.
   - Voice input sends captured 16 kHz mono WAV audio directly to Gemini's multimodal streaming endpoint (or transcribes locally with Offline Whisper STT).
3. **Cloud: OpenAI / Groq / OpenRouter:**
   - Configure the base endpoint URL, API key, and model via **🔄**.
   - Voice input transcribes captured audio via `/audio/transcriptions` or locally with Offline Whisper STT.

## Resident Offline Whisper STT

- Select **Whisper Offline (Local)** in **Settings → AI Copilot** to download portable `whisper.cpp` and a GGML model (`tiny` ~75 MB or `base` ~142 MB) into `%LocalAppData%\HUDnopy\whisper\` (100% opt-in, works with any LLM provider).
- Keeps `whisper-server.exe` resident on a local loopback port (lazy-started on first transcription, released automatically on exit or engine switch) for **~120–250 ms offline transcription**, with automatic `whisper-cli.exe` fallback.

## Streaming, ReAct Queries, Screen Vision, Voice Macros & Safe Actions

- **Real-Time SSE Streaming & 429/503 Retry:** Gemini, OpenAI, Groq, and Ollama stream responses sentence-by-sentence directly into chat and TTS so COVAS starts speaking on Sentence 1, with automatic backoff retry on transient HTTP `429`/`503` responses.
- **Multimodal Cockpit Screen Vision:** Click **👁 Vision** (Desktop & Web HUD `POST /api/ai/vision`) or ask by voice (*"look at my screen"*) to capture a JPEG cockpit screenshot and analyze it with your multimodal LLM.
- **Instant Zero-LLM Cockpit Queries & Turn-1 Pre-Injection:** Common telemetry questions (fuel, hull, system, credits, landing pad, cargo, jump range, session balance, mining, surface vitals, radio) answer in **0 ms without calling an LLM**, and Turn-1 prompt pre-injection supplies relevant materials, engineers, stored ships, market commodities, Fleet Carrier cargo, and Galpedia context immediately.
- **2-Step Read-Only Queries (`[[QUERY:...]]`) with 60 s Cache:** COVAS can query live local telemetry (`MATERIAL`, `EXPLORATION`, `MISSIONS`, `REPORT`, `PROFILE`, `FLEET`, `STATION`, `SYNTHESIS`, `ODYSSEY_GEAR`, `EXOBIO_VALUE`, `RECENT_EVENTS`), historical logs (`LOGBOOK`), **Galpedia** (`GALPEDIA`), Frontier cAPI (`CAPI_JOURNAL`), EDSM (`SYSTEM`, `EDSM_STATIONS`, `EDSM_NEARBY`), Ardent (`ARDENT`), and Spansh (`SPANSH`, `SPANSH_BODIES`, `SPANSH_CARRIERS`).
- **Safe Actions, Config Proposals & Radio Control:** When **Allow safe actions** is enabled, COVAS can execute whitelisted `.binds` actions, **`[[ACTION:RADIO|...]]`** (play/stop/next/prev/station/volume), `PIP_PRESET`, `MINING_FILTER`, `SURFACE_TARGET`, `WISHLIST_CLEAR`, `RESET_SESSION`, Spansh searches/routes, EDSY/Coriolis exports, GalNet read-aloud, clipboard copies, surface bookmarks, Discord sharing, voice timers, and persistent commander memory (`REMEMBER` / `FORGET`). COVAS can also propose safe settings changes via **`[[PROPOSE_CONFIG|...]]`** (queued in a FIFO confirmation popup on both Desktop and Web HUD with 6-language hands-free voice confirm/dismiss).

## Voice Input Modes & Piper Neural TTS

In **Activity → AI Copilot**:
- **🎤 Speak (Push-to-Talk) & Global Hotkey:** Record 16 kHz mono audio via **NAudio 3.3** (with optional auto-stop on silence), or use the configurable **Global PTT Hotkey** (default `Ctrl+Alt+V`) directly from fullscreen/VR without `Alt+Tab`.
- **🎙 Hands-Free (VAD) & Wake Word:** Adaptive EMA noise-floor + Zero-Crossing Rate (ZCR) VAD with `600 ms` endpointing, sustained-voice barge-in, **opt-in** configurable Wake-Word Follow-Up Window (off by default; `15 s` default, `5–60 s` range), **NAudio 3.3 `EffectChain`** (`GateEffect` + `CompressorEffect`), and automatic microphone hot-swap reconnection.
- **Web Chat:** Available in the Web HUD (`POST /api/ai/ask` and `POST /api/ai/vision`) with browser Web Speech API dictation, Pre-Flight Check, live 18-band COVAS voice spectrum, and Markdown chat export.

Open **Settings → Voice & Audio**:
- **Piper Neural TTS & Windows SAPI:** Free, offline neural speech synthesis using open-source ONNX models (`rhasspy/piper-voices`) running as a **persistent warm `piper.exe --json-input` daemon** with **parallel sentence pre-synthesis** (~100–150 ms per sentence, **11 curated voices** across 6 languages, unified exponential speed curve `-5` to `+5`), or immediate Windows SAPI playback.
- **Audio Mixer, Voice DSP & Radio Ducking:** See **[Alerts, Audio and Subspace Radio](Alerts-Audio-and-Radio.md)** for the 4-channel WASAPI mixer, per-channel output routing, COVAS Voice DSP modes, and automatic radio ducking.
