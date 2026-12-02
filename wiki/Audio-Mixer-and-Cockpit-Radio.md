# Audio Mixer & Subspace Cockpit Radio

HUDnopy runs a unified **NAudio 3.3 WASAPI** shared-mode audio pipeline (`AudioPlaybackHelper`, `AlertSpeechService`, `AlertSoundService`, `CockpitRadioService`) keeping voice synthesis, sound effects, and internet cockpit radio completely lock-safe and synced across Desktop and Web HUD.

---

## Unified 4-Channel WASAPI Audio Mixer (**Settings → Voice & Audio**)

| Mixer Channel | Volume & Mute | Device Routing & Audio Processing |
| --- | --- | --- |
| **Master** | `0–100%` + Mute | Scales **COVAS Voice**, **Alerts/SFX**, and **Cockpit Radio** simultaneously; setting any channel to `0%` auto-locks it muted cleanly |
| **COVAS Voice** | `0–100%` + Mute | Dedicated **WASAPI output device** + **Voice DSP** (`Natural` direct, `Ship COVAS` cockpit bandpass + soft saturation + subtle echo, `EVA Helmet` tight radio bandpass) + toggleable **Roger Beep** |
| **Alerts / SFX** | `0–100%` + Mute | Dedicated **WASAPI output device** + toggleable **Control Deck Click SFX** (`PlayDeckClickSfx`) + **8 custom audio extensions** (`.wav`, `.mp3`, `.aif`, `.aiff`, `.m4a`, `.aac`, `.wma`, `.flac`) |
| **Cockpit Radio** | `0–100%` + Mute | Synchronized bidirectionally between Desktop **Settings → Voice & Audio**, **Activity → Cockpit Radio**, and Web HUD **Activity → Audio Mixer** |

- **Thread-Safe NAudio Hardware Lifecycle:** Output devices (`MMDevice` COM handles) are disposed immediately after opening `WasapiOut`, playback gates protect `Init`/`Play` cancellation cleanly, and `float.IsFinite` checks guard both Voice and Radio DSP `BiQuadFilter` chains against `NaN` spikes.

---

## Subspace Cockpit Radio (**Activity → Cockpit Radio**)

### 21 Built-In Curated Stations (`101.4 – 169.4 MHz`)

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
- **Auto-Ducking & Subspace FX:** Drops Radio gain to **`25%`** automatically whenever COVAS speaks (`AlertSpeechService`) or during active combat (`UnderAttack`); optionally injects a `300 ms` tuning squelch on station change and a `340 ms` Witchspace static burst on Hyperspace transit.
- **ICY Metadata & Auto-Reconnect:** Polls Shoutcast/Icecast `StreamTitle` headers every `22 s` (preserving apostrophes and surviving transient metadata timeouts) and retries stream drops up to 3 times (`2s / 4s / 6s` backoff).
- **Sleep Timer:** Desktop (`CmbRadioSleepTimer`) & Web (`#webRadioSleepTimer`) dropdowns offer **`Off`, `15 min`, `30 min`, `60 min`** (API accepts `0–240 min`); timer state persists cleanly across station switches.
- **Control Deck Integration (`5` Virtual Actions):** Bind **`RadioPlayStop`**, **`RadioNextStation`**, **`RadioPrevStation`**, **`RadioVolumeUp`**, or **`RadioVolumeDown`** directly onto any Control Deck tab.
- **Web HUD Browser Audio Mirror (`#webLocalRadioAudio`):** Streams active **HTTPS** stations directly on your tablet/phone (`CSP media-src 'self' https:;`) honoring `radioMuted`/`masterMuted` and `0%`, and pausing/clearing `src` cleanly whenever stopped or tuned to non-HTTPS streams.
