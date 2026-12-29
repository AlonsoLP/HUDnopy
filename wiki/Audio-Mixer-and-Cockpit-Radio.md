# Audio Mixer & Subspace Cockpit Radio

**Contents:** [4-Channel WASAPI Mixer](#unified-4-channel-wasapi-audio-mixer-settings--voice--audio) · [21 Radio Stations](#21-built-in-curated-stations-1014--1694-mhz--galnet-voice-player) · [DSP Modes & Spectrum](#3-exact-radio-dsp-modes-radiodspsampleprovider) · [Bass Shaker Haptics & Soundboard](#bass-shaker-haptics--cockpit-acoustic-soundboard)

HUDnopy runs a unified **NAudio 3.4 WASAPI** shared-mode audio pipeline (`AudioPlaybackHelper`, `AlertSpeechService`, `AlertSoundService`, `CockpitRadioService`) keeping voice synthesis, sound effects, and internet cockpit radio completely lock-safe and synced across Desktop and Web HUD.

---

## Unified 4-Channel WASAPI Audio Mixer (**Settings → Voice & Audio**)

| Mixer Channel | Volume & Mute | Device Routing & Audio Processing |
| --- | --- | --- |
| **Master** | `0–100%` + Mute | Scales **COVAS Voice**, **Alerts/SFX**, and **Cockpit Radio** simultaneously; setting any channel to `0%` auto-locks it muted cleanly |
| **COVAS Voice** | `0–100%` + Mute | Dedicated **WASAPI output device** + **Voice DSP** (`Natural` direct, `Ship COVAS` cockpit bandpass + soft saturation + subtle echo, `EVA Helmet` tight radio bandpass) + toggleable **Roger Beep** |
| **Alerts / SFX** | `0–100%` + Mute | Dedicated **WASAPI output device** + toggleable **Control Deck Click SFX** (`PlayDeckClickSfx`) + **8 custom audio extensions** (`.wav`, `.mp3`, `.aif`, `.aiff`, `.m4a`, `.aac`, `.wma`, `.flac`) |
| **Cockpit Radio** | `0–100%` + Mute | Dedicated **WASAPI output device** (`AudioRadioOutputDeviceId`) + synchronized bidirectionally between Desktop **Settings → Voice & Audio**, **Activity → Cockpit Radio**, and Web HUD **Activity → Audio Mixer** |

- **Thread-Safe NAudio Hardware Lifecycle & Seqlock Spectrum:** Output devices (`MMDevice` COM handles) are disposed immediately after opening `WasapiOut`, strict per-role device routing respects selected **Voice/Alerts**, **Radio**, and **Haptics** devices cleanly, `VoiceDspSampleProvider` and `RadioDspSampleProvider` publish lock-free **seqlock spectrum snapshots** with IIR denormal flushing (`float.IsFinite`), and opt-in **Subspace Comms DSP (`AiChatterUseCommsDsp`)** routes COVAS event chatter and authority/scan text (`ReceiveText`).

> [!NOTE]
> **Custom Audio, Linux Backend & Browser Mirror:** On Windows, custom alert audio accepts 8 NAudio formats (`.wav`, `.mp3`, `.aif`, `.aiff`, `.m4a`, `.aac`, `.wma`, `.flac` — `.ogg` is unsupported). On Linux x64, `IAudioOutputBackend` routes all NAudio DSP chains natively through `PulseSimpleWavePlayer` (`libpulse-simple.so.0` / PulseAudio & PipeWire), decodes Cockpit Radio via SSRF-proof `FfmpegPipeWaveStream` (`pipe:0`), supports managed `.wav`/`.aif`/`.aiff` custom alert audio, and mirrors TTS clips to Web MFD browsers (`#webLocalTtsToggle`, `media-src 'self' https: blob:`). The Web HUD browser radio mirror plays **HTTPS** stations directly on tablets/phones.

---

## Subspace Cockpit Radio (**Activity → Cockpit Radio**)

### 21 Built-In Curated Stations (`101.4 – 169.4 MHz`) + GalNet Voice Player
Streaming radio uses hardened URL validation (`MapToIPv4()`, IPv6 ULA blocking, DNS `ConnectCallback` check) and pooled `ArrayPool<byte>` ICY buffers, alongside the sequential **GalNet Voice Player** (`GalnetVoiceReaderService`: *Play / Pause / Next / Previous / Stop*):

| Freq (MHz) | Station ID | Name & Genre | Default Preset |
| --- | --- | --- | :---: |
| `101.4` | `sidewinder` | **Radio Sidewinder** — *Elite Dangerous Sci-Fi & News* | ★ `CH 1` |
| `104.8` | `lave` | **Lave Radio** — *Elite Community Talk & Sci-Fi Music* | ★ `CH 2` |
| `108.2` | `hutton` | **Hutton Orbital Radio** — *For the Mug! 24/7 Truckers* | ★ `CH 3` |
| `111.6` | `somafm-missioncontrol` | **SomaFM · Mission Control** — *NASA Comms & Ambient* | ★ `CH 4` |
| `115.0` | `somafm-deepspaceone` | **SomaFM · Deep Space One** — *Deep Space Electronic* | ★ `CH 5` |
| `118.4` | `somafm-spacestation` | **SomaFM · Space Station Soma** — *Spaced-out Electronica* | ★ `CH 6` |
| `121.8` | `somafm-synphaera` | **SomaFM · Synphaera Space** — *Cosmic Electronic* | — |
| `125.2` | `somafm-dronezone` | **SomaFM · Drone Zone** — *Minimal Atmospheric* | — |
| `128.6` | `somafm-darkzone` | **SomaFM · Dark Zone** — *The Abyss / Deep Dark Ambient* | — |
| `132.0` | `ambient-sleeping-pill` | **Ambient Sleeping Pill** — *Deep Chill Space Ambient* | — |
| `135.4` | `stereoscenic-modern` | **Arecibo · Modern Ambient** — *Deep Ambient Exploration* | — |
| `138.8` | `nightride-fm` | **Nightride FM · Synthwave** — *Outrun & Retrowave* | — |
| `142.2` | `nightride-chillsynth` | **Nightride FM · ChillSynth** — *Chillwave Cruising* | — |
| `145.6` | `nightride-datawave` | **Nightride FM · Datawave** — *Cyberpunk Synth* | — |
| `149.0` | `nightride-darksynth` | **Nightride FM · DarkSynth** — *Combat / High Energy* | — |
| `152.4` | `somafm-defcon` | **SomaFM · DEF CON Radio** — *Hacker Electronic* | — |
| `155.8` | `somafm-vaporwaves` | **SomaFM · Vaporwaves** — *Retro Future* | — |
| `159.2` | `somafm-groove` | **SomaFM · Groove Salad** — *Downtempo Lounge* | — |
| `162.6` | `somafm-secretagent` | **SomaFM · Secret Agent** — *Smuggler / Noir Lounge* | — |
| `166.0` | `somafm-metal` | **SomaFM · Metal Detector** — *AX / Conflict Zone Heavy* | — |
| `169.4` | `somafm-cliqhop` | **SomaFM · cliqhop idm** — *Glitch & IDM* | — |

*(Supports up to **12 favorites** saved with Copy-on-Write safety plus `CustomRadioStations` HTTP/HTTPS URLs.)*

### 3 Exact Radio DSP Modes (`RadioDspSampleProvider`)
Every mode clamps `BiQuadFilter` cutoffs strictly below `0.45 × sampleRate` (preventing Nyquist instability) and applies smooth `250 ms` gain ramping:
1. **`hifi` (Direct Hi-Fi):** Clean unprocessed digital stream pass-through.
2. **`cockpit` (Cockpit Cabin):** `55 Hz` high-pass + `14.5 kHz` low-pass + `160 Hz (+3 dB)` low-shelf warmth for a realistic cockpit speaker profile.
3. **`comms` / `subspace` (Subspace Comms):** `360 Hz` high-pass + `3.1 kHz` low-pass + `1.4 kHz (+3.5 dB)` mid-band peaking EQ + `tanh(x * 1.35) * 0.85` soft analog saturation.

### Spectrum, Ducking, Sleep Timer & Browser Mirror
- **Pre-Fader 24-Band FFT Spectrum:** A 512-point Hann FFT analyzer samples the decoded stream *prior* to volume scaling (`up to 13.5 kHz` with `+0..+16 dB` treble tilt), keeping equalizer bars responsive at low listening volumes and streaming frames live to Desktop (`AudioSpectrumVisualizerControl`) and Web HUD.
- **Auto-Ducking, Contextual Auto-DJ & Subspace FX:** Drops Radio gain to **`25%`** automatically whenever COVAS speaks (`AlertSpeechService`) or during active combat (`UnderAttack`); optionally injects a `300 ms` tuning squelch on station change and a `340 ms` Witchspace static burst on Hyperspace transit. Opt-in **Contextual Auto-DJ** (`RadioAutoContextEnabled = false`) switches between 3 configurable station IDs based on game state with `12 s` stability hysteresis, `20 s` cooldown, and manual/OpenDeck station override protection.
- **ICY Metadata & Auto-Reconnect:** Polls Shoutcast/Icecast `StreamTitle` headers every `22 s` (preserving apostrophes and surviving transient metadata timeouts) and retries stream drops up to 3 times (`2s / 4s / 6s` backoff).
- **Sleep Timer:** Desktop (`CmbRadioSleepTimer`) & Web (`#webRadioSleepTimer`) dropdowns offer **`Off`, `15 min`, `30 min`, `60 min`** (API accepts `0–240 min`); timer state persists cleanly across station switches.
- **Control Deck Integration (`5` Virtual Actions):** Bind **`RadioPlayStop`**, **`RadioNextStation`**, **`RadioPrevStation`**, **`RadioVolumeUp`**, or **`RadioVolumeDown`** directly onto any Control Deck tab.
- **Web HUD Browser Audio Mirror (`#webLocalRadioAudio` & `#webLocalTtsToggle`):** Streams active **HTTPS** radio stations and opt-in offline TTS clips (`GET /api/audio/tts-clip/{id}`) directly on your tablet/phone (`CSP media-src 'self' https: blob:;`) honoring `radioMuted`/`masterMuted` and `0%`, and pausing/clearing `src` cleanly whenever stopped or tuned to non-HTTPS streams.

---

## Bass Shaker Haptics & Cockpit Acoustic Soundboard

### Bass Shaker Haptics (`HapticTelemetryService`)
Opt-in sub-bass NAudio 3.4 PCM16 WAV synthesizer (**`22–58 Hz`** at `44.1 kHz`, capped at `2` concurrent pulses, configurable `HapticOutputDeviceId` & `HapticGainPercent` `0–100%`, default `75%`) built for ButtKicker / tactile transducers:
- **5 Distinct Waveform Profiles:**
  - `Impact` (`34 → 22 Hz`, `180 ms`): hull hits, shield collapse (`ShieldsUp == false` debounced), `UnderAttack` / `HullDamage`.
  - `FsdJump` (`26 → 48 → 22 Hz`, `520 ms`): `StartJump` / `FSDJump` hyperspace ignition & exit surge.
  - `Touchdown` (`28 → 24 Hz`, `160 ms`): planetary landing & station docking clamps.
  - `HeatPulse` (`52 Hz`, `260 ms`): sustained `HeatDamage` warning thump.
  - `Mechanical`: tactile gear, cargo scoop, and hardpoints deployment feedback.
- **Zero-Idle Overhead & Offline Testing:** Performs zero audio I/O or cooldown stamping while `EnableHaptics` is disabled, caches unity-gain PCM waves, and supports instant per-pulse auditioning in **Settings → Voice & Audio**.

### Cockpit Acoustic Soundboard (`TelemetrySoundboardService`)
Opt-in discrete non-verbal acoustic telemetry cues (`EnableCockpitSoundboard`, `CockpitSoundboardGainPercent` `0–100%`, Web HUD `/api/audio/soundboard/*`) with cue prioritization, initial baseline suppression, and automatic suppression during Flight Recorder replay (`IsReplay`):
1. `fuel_scoop_full` — Main tank reaches `100%` while scooping
2. `hull_critical_30` — Hull drops to `<= 30%`
3. `high_value_scan` — Valuable FSS `Scan` or Odyssey `ScanOrganic` bio sample
4. `fsd_ready` — Frame Shift Drive finishes cooldown cleanly
5. `docking_granted` — Station assigns a landing pad (`DockingGranted`)
6. `high_g_creak` — Metallic hull stress creaks when maneuvering on high-gravity planets (`>= 2.0 G`, with baseline/replay reset & `< 1.8 G` hysteresis)
7. `neutron_crackle` — Electrostatic crackle on `JetConeBoost` or approaching Neutron / White Dwarf stars
8. `thermal_pulse` — Discrete thermal warning pulse on `HeatWarning`

---

[← Alerts System (82 Native Alerts)](Alerts-System.md) | [🏠 Wiki Home](Home.md) | [COVAS AI Copilot & Voice Pipeline →](COVAS-AI-and-Voice.md)
