# HUDnopy Wiki

> **Current Version:** `v0.5.0` *(2D System Map, Subspace Audio, 69 Alerts & Touch-First Immersion release: Interactive 2D Orbital System Map & Exobiology Radar, 69 native alerts in 7 collapsible role-based groups, 21-station Subspace Cockpit Radio with real 24-band FFT & 4-channel WASAPI Audio Mixer, Touch-First Control Deck Editor with `★ Favorites`, Galpedia station lore, Click-Through Tactical Overlay, Installable PWA with 1-click HTTPS trust, Resident Offline Whisper STT, First-Run Wizard, live External Services LED Health Monitor, sanitized Crash/Issue Diagnostics, and 38 automated CI test suites).*

Welcome to the official documentation for **HUDnopy** — an open-source Elite Dangerous telemetry HUD, Web MFD, Fleet Carrier manager, Spansh toolkit, and voice-enabled AI Copilot.

## Documentation Index

### Getting Started
1. **[Installation and Configuration](Installation-and-Configuration.md)**
   - Building from source, First-Run Wizard, game folder paths, HUD/EDHM themes, font scaling, and Click-Through Tactical Overlay.

### Cockpit Features
2. **[Alerts, Audio and Subspace Radio](Alerts-Audio-and-Radio.md)**
   - 69 native alerts in 7 collapsible groups, presets & thresholds, 4-channel WASAPI audio mixer, custom sound libraries, and 21-station Subspace Cockpit Radio with 24-band FFT.
3. **[AI Copilot and Voice (COVAS, Whisper & Piper TTS)](AI-Copilot-and-Voice.md)**
   - Ollama/LM Studio, Google Gemini, or OpenAI-compatible providers; Push-to-Talk; Hands-Free VAD; Resident Offline Whisper STT; and Piper Neural TTS.
4. **[Spansh and Commander Tools](Spansh-and-Commander-Tools.md)**
   - Interactive 2D Orbital System Map, 2D Exobiology Radar, Row Detail HUD Popup, Spansh route/trade/mining plotters, Galpedia, and Fleet Carrier tritium calculator.
5. **[Keybindings and Control Deck](Keybindings-and-Control-Deck.md)**
   - `.binds` profile parsing, Touch-First Control Deck Editor (`Settings → Deck`), `★ Favorites`, automatic context switching, and multi-step macros.

### Integrations & Web
6. **[Web HUD and Security](Web-HUD-and-Security.md)**
   - Embedded Kestrel HTTPS/WebSocket server, installable PWA with 1-click local HTTPS trust, access modes, session codes, VPN binding, certificate fingerprint verification, and QR pairing.
7. **[Frontier cAPI and Community Sync](Frontier-cAPI-and-Community-Sync.md)**
   - Frontier Companion API (OAuth 2.0 + PKCE + DPAPI), EDDN, EDSM, Inara, Galpedia, External Services LED Health Monitor, and toggle-off data hygiene.

### Reference & Support
8. **[Diagnostics and Troubleshooting](Diagnostics-and-Troubleshooting.md)**
   - Live session issues log, unified sanitized Crash/Issue Wizard, privacy-safe Support ZIP exports, and common troubleshooting.
9. **[Architecture](Architecture.md)**
   - Codebase layout, telemetry ingestion pipeline, event bus, thread safety, and security architecture.
