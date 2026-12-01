# Alerts, Audio & Subspace Radio

HUDnopy pairs a **69-alert telemetry engine** with a unified **NAudio 3.3 WASAPI 4-channel audio mixer** and a built-in **Subspace Cockpit Radio** transceiver.

---

## Native Alerts (**Settings → Alerts**)

HUDnopy evaluates **69 native alerts** in real time from `Status.json` and Elite Dangerous Journal events, organized into **7 collapsible role-based groups** with active/total counters and per-group master toggles (**Visual / Sound / Voice**):

1. **Survival and ship (11):** Low/critical fuel, overheating, thermal warning / emergency drop, heat damage / module malfunction, critical hull, shields down, cockpit breach, FSD integrity wear, critical module damaged, AFMU repair complete.
2. **Combat and threats (13):** Interdiction, danger, under attack, Thargoid contact / hyperdiction, anarchy / hostile system jump, shields restored, target shields down, SLF destroyed / SRV critical hull, landing gear / cargo scoop out in combat, ship scanned / illegal scan, high-bounty wanted target, crime committed, notoriety increase.
3. **Flight and navigation (12):** System arrival, hazardous star on jump, scoopable star on jump, route fuel range, route destination reached, FSD jet-cone supercharge, fuel tank full (100%), Supercruise Assist disengaged, high gravity approach, critical SCO overdrive, silent running active, Flight Assist Off.
4. **Exploration and Odyssey (8):** Exploration milestones (FSS/DSS/Codex/Organics), first discovery, high-value body / bio signals, exobiology sample distance reached, planetary touchdown / liftoff, on-foot Odyssey vitals, on-foot suit temperature warning, Odyssey on-foot combat alert.
5. **Mining, cargo and materials (8):** Cargo activity, cargo hold full, limpets reminder, mining prospect hit, pristine ring / mining hotspots, wishlist material collected, material storage full (100%), synthesis complete.
6. **Docking and carrier (6):** Docking / undocking, landing pad assigned (with directional bay guidance), docking denied, Fleet Carrier activity, Fleet Carrier jump countdown (5 min / 1 min), Fleet Carrier Tritium low.
7. **Missions and operations (11):** Mission activity, mission expiry, mission redirected / ready to turn in, VIP passenger alert, bounty / combat rewards, Community Goal update, rank promotion / Engineer unlock, ship / module transfer arrived, direct / wing / squadron chat message, external integration error, new GalNet article.

### Toolbar, Presets & Thresholds
- **Compact Toolbar & Exclusive Accordions:** Choose a 1-click **Preset** (*Critical only*, *Exploration*, *Combat*, *Mining*, *Trade and carrier*, *All enabled*, *Visual only*) + **Apply** or search by name/description across the 7 exclusive collapsible category accordions.
- **Visual Style, Previews & Dimming:** Every row supports choosing between **Popup** toast and **Top Banner** visual alert styles, along with unified **`▶`** preview buttons for **Visual**, **Sound**, and **Voice**. Disabling Sound on a row automatically disables and dims its sound profile dropdown and preview button.
- **Thresholds & Behavior:** Configure fuel low/critical %, hull critical %, mission expiry warning/critical hours, **Cargo full %** (`50–100%`), **FSD wear %** (`20–95%`), **High gravity G** (`0.5–5.0 G`), **Visual banner duration** (`3–15 s`), and **Suppress info alerts in combat or interdiction**. False alerts on the main menu/loading screen (`Flags == 0 && Flags2 == 0`) are suppressed automatically.

---

## Unified 4-Channel WASAPI Audio Mixer (**Settings → Voice & Audio**)

Powered by **NAudio 3.3** shared-mode `WasapiPlayer` (`IAudioClient3` low latency, MMCSS audio thread priority, automatic `WaveOut` fallback):

- **4 Independent Channels:** *Master*, *Radio*, *COVAS Voice*, and *Alerts / SFX* in single-column touch rows with `−`/`+` steppers and **mute-lock at `0%`** (muting locks the slider and steppers in a visually dimmed state and restores the previous level when unmuted).
- **Per-Channel WASAPI Output Routing:** Route each channel independently to any Windows audio output device (e.g., COVAS Voice to headset, Radio to speakers) or follow the Windows default device automatically.
- **COVAS Voice DSP & SFX:** Choose `Natural (Original)`, `Ship COVAS (AI)`, or `EVA Helmet / Intercom`, plus optional **Roger Beep** and tactile **Control Deck click SFX**.
- **Custom Alert Sound Libraries:** Link local folders containing `WAV`, `MP3`, `AIFF`, `M4A`, `AAC`, `WMA`, or `FLAC` files. Unlinking a folder preserves your files on disk and cleanly marks missing profile assignments.

---

## Subspace Cockpit Radio (**Activity → Cockpit Radio**)

- **21 Curated Stations** across 5 cockpit genres (*Elite Dangerous Community*, *Space Exploration & NASA Comms*, *Epic/Cinematic*, *Spacesynth/Synthwave/Combat*, and *Cockpit Chillout*) plus custom stream URLs, **6 quick presets (`CH 1`–`CH 6`)**, favorites, and a **sleep timer** (`Off` / `15` / `30` / `60 min`).
- **Real 24-Band FFT Equalizer & DSP:** Live pre-fader 24-band FFT spectrum rendered on Desktop and streamed over WebSocket to the Web HUD, live ICY `NowPlaying` track metadata, 3 `BiQuadFilter` DSP modes (*Hi-Fi Original*, *Cockpit Warm*, *Subspace Comms*), and synthesized tuning squelch & Witchspace static.
- **Automatic Ducking & COVAS Control:** Automatically lowers radio volume whenever COVAS/TTS speaks (`Auto-Duck COVAS`) or during combat (`Combat Duck`), and can be controlled by voice via COVAS (`[[ACTION:RADIO|...]]`).
