// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/js/audio-radio.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Cockpit radio player, audio mixer, spectrum visualizer, PWA wake lock, fullscreen, and haptics.
// -----------------------------------------------------------------------------

import { state } from './state.js';
import { ensureWebVizBars, escapeHtml, postWebJson, safeHttpsUrl, safeStorageGet, safeStorageSet, showToast, syncWebQuickToolsBadge } from './utils.js';




export function renderWebCockpitRadio(status, stations, presets, opts, fl) {
  const sel = document.getElementById('webRadioStation');
  const btn = document.getElementById('btnWebRadioToggle');
  const vol = document.getElementById('webRadioVolume');
  const stEl = document.getElementById('webRadioStatus');
  const freqEl = document.getElementById('webRadioFreq');
  const sigEl = document.getElementById('webRadioSignalBadge');
  const npEl = document.getElementById('webRadioNowPlaying');
  const favBtn = document.getElementById('btnWebRadioFavorite');
  const dspSel = document.getElementById('webRadioDspMode');
  const presetsHost = document.getElementById('webRadioPresets');
  const t = (k, fb) => (fl && fl[k]) ? fl[k] : fb;

  if (sel && Array.isArray(stations) && stations.length > 0) {
    const sig = stations.map(x => `${x.Id}:${x.Name}`).join('|');
    if (sig !== state.lastWebRadioStationsSig) {
      state.lastWebRadioStationsSig = sig;
      state.renderSigs.delete('webRadioStatus');
      sel.replaceChildren();
      stations.forEach((x, i) => {
        const opt = document.createElement('option');
        opt.value = x.Id;
        opt.textContent = `${(101.4 + i * 3.4).toFixed(1)} MHz · ${x.Name}`;
        sel.appendChild(opt);
      });
    }
  }

  if (presetsHost && Array.isArray(presets)) {
    const curId = (status && status.StationId) || '';
    const pSig = `${curId}|` + presets.map(x => `${x.Id}:${x.Name}`).join('|');
    if (pSig !== state.lastWebRadioPresetsSig) {
      state.lastWebRadioPresetsSig = pSig;
      presetsHost.innerHTML = presets.map((st, idx) => {
        const active = st.Id && curId && st.Id.toLowerCase() === curId.toLowerCase();
        const rawName = String(st.Name || st.Id || '');
        const label = rawName.length > 18 ? `${rawName.slice(0, 17)}…` : rawName;
        const borderStyle = active ? 'border-color:var(--hud-accent);color:var(--hud-accent);' : '';
        return `<button type="button" class="deck-button" style="min-height:38px;padding:4px 10px;font-size:0.78rem;${borderStyle}" data-action="radio-preset" data-station-id="${escapeHtml(st.Id)}">CH ${idx + 1} · ${escapeHtml(label)}</button>`;
      }).join('');
    }
  }

  if (opts && (state.webAudioLocalLockUntil.get('radioOptions') || 0) <= Date.now()) {
    const ad = document.getElementById('webRadioAutoDuck');
    const sq = document.getElementById('webRadioSquelch');
    const cd = document.getElementById('webRadioCombatDuck');
    const ws = document.getElementById('webRadioWitchspaceStatic');
    const ac = document.getElementById('webRadioAutoContext');
    if (ad) ad.checked = !!opts.autoDuck;
    if (sq) sq.checked = !!opts.squelch;
    if (cd) cd.checked = !!opts.combatDuck;
    if (ws) ws.checked = !!opts.witchspaceStatic;
    if (ac) ac.checked = !!opts.autoContext;
  }

  if (status) {
    state.webRadioIsPlaying = !!status.IsPlaying;
    const sleepSel = document.getElementById('webRadioSleepTimer');
    const mixerVolUnset = (!state.webAudioMixerState || state.webAudioMixerState.radioVolume === undefined) ? 1 : 0;
    const volUnlocked = ((state.webAudioLocalLockUntil.get('radioVolume') || 0) <= Date.now()) ? 1 : 0;
    const activeEl = document.activeElement;
    const focusMask = (activeEl === sel ? 1 : 0) | (activeEl === vol ? 2 : 0) | (activeEl === dspSel ? 4 : 0) | (activeEl === sleepSel ? 8 : 0);
    const radioStatusSig = `${state.sectionLanguage || ''}|${status.IsPlaying ? 1 : 0}|${status.StationId || ''}|${status.StationName || ''}|${status.IsFavorite ? 1 : 0}|${status.VolumePercent ?? 45}|${status.DspMode || ''}|${status.FrequencyMhz || ''}|${status.SignalState || 'standby'}|${status.NowPlaying || ''}|${status.SleepTimerRemainingMinutes || 0}|${status.IsDucked ? 1 : 0}|${status.StatusMessage || ''}|${mixerVolUnset}|${volUnlocked}|${focusMask}`;
    if (state.renderSigs.get('webRadioStatus') === radioStatusSig) return;
    state.renderSigs.set('webRadioStatus', radioStatusSig);

    if (sel && status.StationId && document.activeElement !== sel) sel.value = status.StationId;
    if (btn) btn.textContent = state.webRadioIsPlaying ? '■ Stop' : '▶ Play';
    if (favBtn) favBtn.textContent = status.IsFavorite ? '★' : '☆';
    if (mixerVolUnset && volUnlocked) {
      if (vol && document.activeElement !== vol) vol.value = String(status.VolumePercent ?? 45);
      const volVal = document.getElementById('webRadioVolumeVal');
      if (volVal) volVal.textContent = `${status.VolumePercent ?? 45} %`;
    }
    if (dspSel && status.DspMode && document.activeElement !== dspSel) dspSel.value = status.DspMode;
    if (freqEl && status.FrequencyMhz) freqEl.textContent = `${status.FrequencyMhz} MHz`;
    if (sigEl) {
      const sState = status.SignalState || 'standby';
      const sigMap = {
        locked: [`● ${t('radioSignalLocked', 'SIGNAL LOCK')}`, 'var(--hud-ok)'],
        connecting: [`◌ ${t('radioSignalConnecting', 'TUNING...')}`, 'var(--hud-secondary)'],
        reconnecting: [`◌ ${t('radioSignalReconnecting', 'RECONNECTING')}`, 'var(--hud-secondary)'],
        error: [`▲ ${t('radioSignalError', 'NO CARRIER')}`, 'var(--hud-danger)'],
        standby: [`● ${t('radioSignalStandby', 'STANDBY')}`, 'var(--hud-muted)']
      };
      const [sigText, sigCol] = sigMap[sState] || sigMap.standby;
      sigEl.textContent = sigText;
      sigEl.style.color = sigCol;
      sigEl.style.borderColor = sigCol;
    }
    if (npEl) {
      npEl.textContent = status.NowPlaying
        ? `♪ ${status.NowPlaying}`
        : (status.IsPlaying ? `♪ ${status.StationName} · ${t('radioNowPlayingNone', 'Awaiting ICY transmission metadata...')}` : `♪ ${t('radioNowPlayingNone', 'Awaiting ICY transmission metadata...')}`);
    }
    if (sleepSel && document.activeElement !== sleepSel) {
      const mins = Number(status.SleepTimerRemainingMinutes || 0);
      if (mins <= 0) sleepSel.value = '0';
      else {
        const matchOpt = [...sleepSel.options].find(o => Number(o.value) >= mins && Number(o.value) > 0);
        if (matchOpt) sleepSel.value = matchOpt.value;
      }
    }
    const sleepSuffix = status.SleepTimerRemainingMinutes > 0 ? ` · ⏱ ${status.SleepTimerRemainingMinutes} min` : '';
    if (stEl) stEl.textContent = (status.IsDucked ? `${status.StatusMessage} (Ducked)` : (status.StatusMessage || 'Standby')) + sleepSuffix;
  }
}

const _spectrumCache = new Map();

export function applyWebLiveSpectrum(boxId, barsId, bands) {
  if (document.hidden) return;
  const bandCount = Math.min(Array.isArray(bands) ? bands.length : 0, 48);
  if (bandCount <= 0) return;

  let entry = _spectrumCache.get(boxId);
  if (!entry || !entry.box.isConnected || !entry.barsHost.isConnected) {
    const box = document.getElementById(boxId);
    const barsHost = document.getElementById(barsId);
    if (!box || !barsHost) return;
    entry = {
      box,
      barsHost,
      tabView: box.closest('.tab-view'),
      modSec: box.closest('.module-section'),
      barEls: Array.from(barsHost.children),
      lastScales: new Array(barsHost.children.length).fill('')
    };
    _spectrumCache.set(boxId, entry);
  }
  if (entry.tabView && !entry.tabView.classList.contains('active')) return;
  if (entry.modSec && !entry.modSec.classList.contains('active')) return;
  if (!entry.tabView && !entry.modSec && entry.box.offsetParent === null) return;

  if (entry.barsHost.children.length !== bandCount) {
    ensureWebVizBars(barsId, bandCount);
    entry.barEls = Array.from(entry.barsHost.children);
    entry.lastScales = new Array(entry.barEls.length).fill('');
  }
  if (!entry.box.classList.contains('live-fft')) {
    entry.box.classList.add('live-fft');
    entry.lastScales.fill('');
  }
  const count = Math.min(entry.barEls.length, bandCount);
  for (let i = 0; i < count; i++) {
    const pct = Math.max(0, Math.min(100, Number(bands[i]) || 0));
    const scale = (0.14 + 0.86 * (pct / 100)).toFixed(3);
    if (entry.lastScales[i] !== scale) {
      entry.lastScales[i] = scale;
      entry.barEls[i].style.transform = `scaleY(${scale})`;
    }
  }
  if (boxId === 'webAiVisualizer') {
    clearTimeout(state.webAiVizIdleTimer);
    state.webAiVizIdleTimer = setTimeout(() => {
      state.webAiVizIdleTimer = null;
      const aiEntry = _spectrumCache.get('webAiVisualizer');
      const aiBox = aiEntry?.box?.isConnected ? aiEntry.box : document.getElementById('webAiVisualizer');
      const aiBars = aiEntry?.barsHost?.isConnected ? aiEntry.barsHost : document.getElementById('webAiVizBars');
      if (aiBox) aiBox.classList.remove('live-fft');
      if (aiBars) {
        for (let i = 0; i < aiBars.children.length; i++)
          aiBars.children[i].style.transform = '';
      }
      if (aiEntry) aiEntry.lastScales.fill('');
    }, 450);
  }
}






export function playWebAfkSirenBeep() {
  try {
    const Ctx = window.AudioContext || window.webkitAudioContext;
    if (!Ctx) return;
    if (!state.webLocalAudioCtx) state.webLocalAudioCtx = new Ctx();
    const ctx = state.webLocalAudioCtx;
    const playTone = () => {
      if (ctx.state !== 'running') return;
      const now = ctx.currentTime;
      const osc = ctx.createOscillator();
      const gain = ctx.createGain();
      osc.type = 'sawtooth';
      osc.frequency.setValueAtTime(880, now);
      osc.frequency.exponentialRampToValueAtTime(520, now + 0.28);
      gain.gain.setValueAtTime(0.16, now);
      gain.gain.exponentialRampToValueAtTime(0.001, now + 0.3);
      osc.connect(gain);
      gain.connect(ctx.destination);
      osc.onended = () => {
        try { osc.disconnect(); } catch { }
        try { gain.disconnect(); } catch { }
      };
      osc.start(now);
      osc.stop(now + 0.32);
    };
    if (ctx.state === 'suspended') {
      ctx.resume().then(playTone).catch(() => { });
    } else {
      playTone();
    }
  } catch { }
}

export function playWebLocalClickSfx() {
  if (!state.webLocalSfxEnabled) return;
  try {
    const Ctx = window.AudioContext || window.webkitAudioContext;
    if (!Ctx) return;
    if (!state.webLocalAudioCtx) state.webLocalAudioCtx = new Ctx();
    const ctx = state.webLocalAudioCtx;
    const playTone = () => {
      if (ctx.state !== 'running') return;
      const now = ctx.currentTime;
      const osc = ctx.createOscillator();
      const gain = ctx.createGain();
      osc.type = 'sine';
      osc.frequency.setValueAtTime(1820, now);
      osc.frequency.exponentialRampToValueAtTime(880, now + 0.028);
      gain.gain.setValueAtTime(0.08, now);
      gain.gain.exponentialRampToValueAtTime(0.001, now + 0.032);
      osc.connect(gain);
      gain.connect(ctx.destination);
      osc.onended = () => {
        try { osc.disconnect(); } catch { }
        try { gain.disconnect(); } catch { }
      };
      osc.start(now);
      osc.stop(now + 0.035);
    };
    if (ctx.state === 'suspended') {
      ctx.resume().then(playTone).catch(() => { });
    } else {
      playTone();
    }
  } catch { }
}

export function toggleWebLocalSfx(enabled) {
  state.webLocalSfxEnabled = !!enabled;
  safeStorageSet('hudnopy_web_local_sfx', state.webLocalSfxEnabled ? '1' : '0');
  if (state.webLocalSfxEnabled) playWebLocalClickSfx();
}

let _radioVolumeSyncTimer = null;
let _ttsCurrentObjectUrl = '';
let _ttsPlaybackEpoch = 0;
let _ttsFetchAbort = null;
let _ttsCancelPlay = null;
let _ttsAutoplayToastShown = false;

function syncWebLocalTtsVolume() {
  const audioEl = document.getElementById('webLocalTtsAudio');
  if (!audioEl) return;
  const mix = state.webAudioMixerState || {};
  const masterVol = Number.isFinite(Number(mix.masterVolume)) ? Number(mix.masterVolume) : 100;
  const voiceVol = Number.isFinite(Number(mix.voiceVolume)) ? Number(mix.voiceVolume) : 100;
  const isMuted = !!(mix.masterMuted || mix.voiceMuted);
  audioEl.muted = isMuted;
  audioEl.volume = isMuted ? 0 : Math.max(0, Math.min(1, (masterVol / 100) * (voiceVol / 100)));
}

function stopAndClearWebTtsQueue() {
  _ttsPlaybackEpoch++;
  state.webLocalTtsQueue.length = 0;
  state.webLocalTtsPlaying = false;
  if (_ttsFetchAbort) {
    try { _ttsFetchAbort.abort(); } catch { }
    _ttsFetchAbort = null;
  }
  const cancelPlay = _ttsCancelPlay;
  _ttsCancelPlay = null;
  if (cancelPlay) cancelPlay();
  const audioEl = document.getElementById('webLocalTtsAudio');
  if (audioEl) {
    audioEl.onended = null;
    audioEl.onerror = null;
    try { audioEl.pause(); } catch { }
    if (audioEl.src) { audioEl.removeAttribute('src'); audioEl.load(); }
  }
  if (_ttsCurrentObjectUrl) {
    try { URL.revokeObjectURL(_ttsCurrentObjectUrl); } catch { }
    _ttsCurrentObjectUrl = '';
  }
}

export function toggleWebLocalTtsMirror(enabled) {
  state.webLocalTtsMirror = !!enabled;
  _ttsAutoplayToastShown = false;
  safeStorageSet('hudnopy_web_local_tts', state.webLocalTtsMirror ? '1' : '0');
  if (!state.webLocalTtsMirror) {
    stopAndClearWebTtsQueue();
  } else {
    // Prime #webLocalTtsAudio inside the user gesture with a tiny muted silent WAV Blob (allowed under media-src 'self' https: blob:).
    const audioEl = document.getElementById('webLocalTtsAudio');
    if (audioEl && !state.webLocalTtsPlaying) {
      const unlockEpoch = _ttsPlaybackEpoch;
      try {
        const silentWav = new Uint8Array([
          0x52,0x49,0x46,0x46, 0x26,0x00,0x00,0x00, 0x57,0x41,0x56,0x45,
          0x66,0x6d,0x74,0x20, 0x10,0x00,0x00,0x00, 0x01,0x00, 0x01,0x00,
          0x80,0x3e,0x00,0x00, 0x00,0x7d,0x00,0x00, 0x02,0x00, 0x10,0x00,
          0x64,0x61,0x74,0x61, 0x02,0x00,0x00,0x00, 0x00,0x00
        ]);
        const unlockUrl = URL.createObjectURL(new Blob([silentWav], { type: 'audio/wav' }));
        audioEl.muted = true;
        audioEl.src = unlockUrl;
        const cleanupUnlock = () => {
          if (unlockEpoch === _ttsPlaybackEpoch && audioEl.src === unlockUrl) {
            audioEl.removeAttribute('src');
          }
          try { URL.revokeObjectURL(unlockUrl); } catch { }
        };
        const p = audioEl.play();
        if (p && typeof p.then === 'function') p.then(cleanupUnlock, cleanupUnlock);
        else cleanupUnlock();
      } catch { }
    }
  }
}

export function enqueueWebTtsClip(clipId) {
  if (!state.webLocalTtsMirror || !clipId)
    return;
  if (state.webLocalTtsQueue.length >= 4)
    state.webLocalTtsQueue.shift();
  state.webLocalTtsQueue.push(String(clipId));
  if (!state.webLocalTtsPlaying)
    void playNextWebTtsClip();
}

async function playNextWebTtsClip() {
  if (!state.webLocalTtsMirror || state.webLocalTtsPlaying)
    return;
  const nextId = state.webLocalTtsQueue.shift();
  if (!nextId)
    return;
  const audioEl = document.getElementById('webLocalTtsAudio');
  if (!audioEl) {
    state.webLocalTtsQueue.length = 0;
    return;
  }
  const epoch = _ttsPlaybackEpoch;
  state.webLocalTtsPlaying = true;
  const abortCtrl = new AbortController();
  _ttsFetchAbort = abortCtrl;
  const timeoutId = setTimeout(() => { try { abortCtrl.abort(); } catch { } }, 15000);
  let objUrl = '';
  try {
    const res = await fetch(`/api/audio/tts-clip/${encodeURIComponent(nextId)}`, {
      cache: 'no-store',
      signal: abortCtrl.signal
    });
    if (epoch !== _ttsPlaybackEpoch || !state.webLocalTtsMirror)
      return;
    if (res.status === 401) {
      stopAndClearWebTtsQueue();
      location.replace('/login');
      return;
    }
    if (!res.ok)
      return;

    const blob = await res.blob();
    clearTimeout(timeoutId);
    if (_ttsFetchAbort === abortCtrl) _ttsFetchAbort = null;
    if (epoch !== _ttsPlaybackEpoch || !state.webLocalTtsMirror)
      return;

    objUrl = URL.createObjectURL(blob);
    if (_ttsCurrentObjectUrl) {
      try { URL.revokeObjectURL(_ttsCurrentObjectUrl); } catch { }
    }
    _ttsCurrentObjectUrl = objUrl;
    syncWebLocalTtsVolume();
    audioEl.src = objUrl;

    await new Promise(resolve => {
      let finished = false;
      let playWatchdog = setTimeout(() => done(), 120000);
      const done = () => {
        if (finished) return;
        finished = true;
        clearTimeout(playWatchdog);
        if (_ttsCancelPlay === done) _ttsCancelPlay = null;
        audioEl.onended = null;
        audioEl.onerror = null;
        audioEl.onabort = null;
        audioEl.onloadedmetadata = null;
        if (audioEl.src === objUrl) {
          const wasUnfinished = !audioEl.ended;
          if (!audioEl.paused) {
            try { audioEl.pause(); } catch { }
          }
          audioEl.removeAttribute('src');
          if (wasUnfinished) audioEl.load();
        }
        if (_ttsCurrentObjectUrl === objUrl) {
          try { URL.revokeObjectURL(objUrl); } catch { }
          _ttsCurrentObjectUrl = '';
        }
        resolve();
      };
      _ttsCancelPlay = done;
      audioEl.onended = done;
      audioEl.onerror = done;
      audioEl.onabort = done;
      audioEl.onloadedmetadata = () => {
        if (finished) return;
        if (Number.isFinite(audioEl.duration) && audioEl.duration > 0) {
          clearTimeout(playWatchdog);
          playWatchdog = setTimeout(() => done(), Math.min(120000, Math.max(5000, Math.ceil((audioEl.duration + 5) * 1000))));
        }
      };
      const p = audioEl.play();
      if (p && typeof p.catch === 'function') {
        p.catch(err => {
          if (err && err.name === 'NotAllowedError' && !_ttsAutoplayToastShown) {
            _ttsAutoplayToastShown = true;
            showToast(state.operationsTranslations?.webVoiceMirrorTapToast || '🔊 Tap voice mirror toggle to allow browser audio');
          }
          done();
        });
      }
    });
  } catch {
    if (objUrl) {
      try { URL.revokeObjectURL(objUrl); } catch { }
      if (_ttsCurrentObjectUrl === objUrl) _ttsCurrentObjectUrl = '';
    }
  } finally {
    clearTimeout(timeoutId);
    if (_ttsFetchAbort === abortCtrl) _ttsFetchAbort = null;
    if (epoch === _ttsPlaybackEpoch) {
      state.webLocalTtsPlaying = false;
      if (state.webLocalTtsMirror && state.webLocalTtsQueue.length > 0)
        void playNextWebTtsClip();
    }
  }
}

export function toggleWebLocalRadioMirror(enabled) {
  state.webLocalRadioMirror = !!enabled;
  state.webLocalRadioAutoplayBlockedUrl = '';
  safeStorageSet('hudnopy_web_local_radio', state.webLocalRadioMirror ? '1' : '0');
  syncWebLocalRadioMirror(state.lastPayload && state.lastPayload.radioStatus, state.lastPayload && state.lastPayload.radioStations, !!enabled);
}

function syncWebLocalRadioMirror(status, stations, userInitiated = false) {
  const audioEl = document.getElementById('webLocalRadioAudio');
  if (!audioEl) return;
  if (!audioEl.dataset.errBound) {
    audioEl.dataset.errBound = '1';
    audioEl.addEventListener('error', () => {
      if (!state.webLocalRadioCurrentUrl) return;
      showToast(state.operationsTranslations?.webRadioPlaybackFailedToast || '⚠ Radio stream playback failed in browser.');
    });
  }
  const st = (state.webLocalRadioMirror && status && status.IsPlaying && Array.isArray(stations))
    ? stations.find(x => x.Id === status.StationId)
    : null;
  const url = st && st.StreamUrl ? safeHttpsUrl(st.StreamUrl) : null;
  if (!url) {
    if (!audioEl.paused) audioEl.pause();
    if (audioEl.src) { audioEl.removeAttribute('src'); audioEl.load(); }
    state.webLocalRadioCurrentUrl = '';
    state.webLocalRadioAutoplayBlockedUrl = '';
    return;
  }
  const rawVol = status.VolumePercent ?? 45;
  const parsedVol = Number.isFinite(Number(rawVol)) ? Number(rawVol) : 45;
  const isMuted = !!(state.webAudioMixerState && (state.webAudioMixerState.radioMuted || state.webAudioMixerState.masterMuted));
  const vol = isMuted ? 0 : Math.max(0, Math.min(1, parsedVol / 100));
  audioEl.muted = isMuted;
  audioEl.volume = status.IsDucked ? vol * 0.25 : vol;
  const urlChanged = state.webLocalRadioCurrentUrl !== url;
  if (urlChanged) {
    state.webLocalRadioCurrentUrl = url;
    state.webLocalRadioAutoplayBlockedUrl = '';
    audioEl.src = url;
  }
  if (urlChanged || (userInitiated && audioEl.paused)) {
    audioEl.play().catch(err => {
      if (err && err.name === 'NotAllowedError') {
        if (state.webLocalRadioAutoplayBlockedUrl !== url) {
          state.webLocalRadioAutoplayBlockedUrl = url;
          showToast(state.operationsTranslations?.webRadioMirrorTapToast || '🔊 Tap radio toggle to start browser audio');
        }
      }
    });
  }
}

export function renderWebAudioMixer(mixer, radioStatus, radioStations) {
  const sfxCb = document.getElementById('webLocalSfxToggle');
  const radCb = document.getElementById('webLocalRadioToggle');
  const ttsCb = document.getElementById('webLocalTtsToggle');
  if (sfxCb) sfxCb.checked = state.webLocalSfxEnabled;
  if (radCb) radCb.checked = state.webLocalRadioMirror;
  if (ttsCb) ttsCb.checked = state.webLocalTtsMirror;
  if (mixer) {
    const merged = { ...mixer };
    if ((state.webAudioLocalLockUntil.get('radioMuted') || 0) > Date.now() && state.webAudioMixerState.radioMuted !== undefined)
      merged.radioMuted = state.webAudioMixerState.radioMuted;
    if ((state.webAudioLocalLockUntil.get('radioVolume') || 0) > Date.now() && state.webAudioMixerState.radioVolume !== undefined)
      merged.radioVolume = state.webAudioMixerState.radioVolume;
    state.webAudioMixerState = merged;
    mixer = merged;
  }
  syncWebLocalRadioMirror(radioStatus, radioStations);
  syncWebLocalTtsVolume();
  if (!mixer) return;
  const applyMuteSlider = (sliderId, minusId, plusId, valId, muteBtnId, savedVal, muted) => {
    const s = document.getElementById(sliderId);
    const m = document.getElementById(minusId);
    const p = document.getElementById(plusId);
    const v = document.getElementById(valId);
    const b = document.getElementById(muteBtnId);
    if (b) {
      b.textContent = muted ? '🔇' : '🔊';
      b.classList.toggle('muted-active', !!muted);
    }
    const volLocked = (state.webAudioLocalLockUntil.get('radioVolume') || 0) > Date.now();
    if (s) {
      s.disabled = !!muted;
      if (document.activeElement !== s && !volLocked) s.value = muted ? '0' : String(savedVal);
    }
    if (m) m.disabled = !!muted;
    if (p) p.disabled = !!muted;
    if (v && !volLocked) {
      v.textContent = muted ? '0 %' : `${savedVal} %`;
      v.style.opacity = muted ? '0.45' : '1';
      v.style.color = muted ? 'var(--hud-muted)' : 'var(--hud-accent)';
    }
  };
  applyMuteSlider('webRadioVolume', 'btnWebRadioVolMinus', 'btnWebRadioVolPlus', 'webRadioVolumeVal', 'btnWebMuteRadio', mixer.radioVolume ?? 45, !!mixer.radioMuted);
}

export function previewWebRadioVolume(val) {
  const num = Math.max(0, Math.min(100, Number(val) || 0));
  state.webAudioLocalLockUntil.set('radioVolume', Date.now() + 800);
  if (state.webAudioMixerState) state.webAudioMixerState.radioVolume = num;
  const valEl = document.getElementById('webRadioVolumeVal');
  if (valEl) valEl.textContent = `${num} %`;
}

async function setWebAudioMixer(patch) {
  playWebLocalClickSfx();
  return postWebJson('/api/audio/mixer', patch);
}

export function stepWebSlider(id, delta, onApply) {
  const el = document.getElementById(id);
  if (!el) return;
  const min = Number(el.min || 0);
  const max = Number(el.max || 100);
  const next = Math.max(min, Math.min(max, Math.round((Number(el.value) || 0) + delta)));
  el.value = String(next);
  if (id === 'webRadioVolume') {
    state.webAudioLocalLockUntil.set('radioVolume', Date.now() + 800);
    if (state.webAudioMixerState) state.webAudioMixerState.radioVolume = next;
  }
  const valEl = document.getElementById(`${id}Val`);
  if (valEl) valEl.textContent = `${next} %`;
  if (typeof onApply === 'function') onApply(next);
}

export async function toggleWebAudioMute(channel) {
  if (state.webAudioMuteBusy) return;
  state.webAudioMuteBusy = true;
  const key = `${channel}Muted`;
  const prevMuted = !!state.webAudioMixerState[key];
  const nextMuted = !prevMuted;
  state.webAudioMixerState[key] = nextMuted;
  state.webAudioLocalLockUntil.set(key, Date.now() + 800);
  try {
    const res = await setWebAudioMixer({ [key]: nextMuted });
    if (!res || res.success === false || res.ok === false) {
      state.webAudioMixerState[key] = prevMuted;
      state.webAudioLocalLockUntil.delete(key);
    }
  } catch {
    state.webAudioMixerState[key] = prevMuted;
    state.webAudioLocalLockUntil.delete(key);
  } finally {
    state.webAudioMuteBusy = false;
  }
}

export async function stepWebRadioStation(dir) {
  return postWebJson('/api/radio', { action: dir === 'prev' ? 'prev' : 'next' });
}

export async function playWebRadioPreset(stationId) {
  if (state.webLocalRadioAutoplayBlockedUrl) {
    const audioEl = document.getElementById('webLocalRadioAudio');
    if (audioEl && audioEl.paused && audioEl.src) {
      audioEl.play().then(() => { state.webLocalRadioAutoplayBlockedUrl = ''; }).catch(() => { });
    }
  }
  return postWebJson('/api/radio', { action: 'play', stationId });
}

export async function toggleWebRadioFavorite() {
  const sel = document.getElementById('webRadioStation');
  return postWebJson('/api/radio', { action: 'favorite', stationId: sel ? sel.value : '' });
}

export async function setWebRadioDsp(mode) {
  return postWebJson('/api/radio', { action: 'dsp', dspMode: mode });
}

export async function setWebRadioSleep(mins) {
  return postWebJson('/api/radio', { action: 'sleep', sleepMinutes: Number(mins) || 0 });
}

export async function updateWebRadioOptions() {
  const ad = document.getElementById('webRadioAutoDuck');
  const sq = document.getElementById('webRadioSquelch');
  const cd = document.getElementById('webRadioCombatDuck');
  const ws = document.getElementById('webRadioWitchspaceStatic');
  const ac = document.getElementById('webRadioAutoContext');
  state.webAudioLocalLockUntil.set('radioOptions', Date.now() + 800);
  return postWebJson('/api/radio', {
    action: 'options',
    autoDuck: ad ? ad.checked : true,
    squelch: sq ? sq.checked : true,
    combatDuck: cd ? cd.checked : true,
    witchspaceStatic: ws ? ws.checked : true,
    autoContext: ac ? ac.checked : false
  });
}

export async function toggleWebRadio() {
  if (state.webRadioToggleBusy) return;
  state.webRadioToggleBusy = true;
  const btn = document.getElementById('btnWebRadioToggle');
  if (btn) btn.disabled = true;
  try {
    if (state.webLocalRadioAutoplayBlockedUrl) {
      const audioEl = document.getElementById('webLocalRadioAudio');
      if (audioEl && audioEl.paused && audioEl.src) {
        audioEl.play().then(() => { state.webLocalRadioAutoplayBlockedUrl = ''; }).catch(() => { });
      }
    }
    const sel = document.getElementById('webRadioStation');
    const stationId = sel ? sel.value : '';
    await postWebJson('/api/radio', { action: state.webRadioIsPlaying ? 'stop' : 'play', stationId });
  } finally {
    state.webRadioToggleBusy = false;
    if (btn) btn.disabled = false;
  }
}

export async function changeWebRadioStation() {
  if (!state.webRadioIsPlaying) return;
  const sel = document.getElementById('webRadioStation');
  if (!sel) return;
  return postWebJson('/api/radio', { action: 'play', stationId: sel.value });
}

export function setWebRadioVolume(val) {
  const num = Math.max(0, Math.min(100, Math.round(Number(val) || 0)));
  state.webAudioLocalLockUntil.set('radioVolume', Date.now() + 800);
  if (state.webAudioMixerState) state.webAudioMixerState.radioVolume = num;
  if (_radioVolumeSyncTimer) clearTimeout(_radioVolumeSyncTimer);
  _radioVolumeSyncTimer = setTimeout(() => {
    _radioVolumeSyncTimer = null;
    void postWebJson('/api/radio', { action: 'volume', volume: num });
  }, 150);
}





export function triggerWebHaptic(kind = 'tap') {
  if (!state.webHapticsEnabled || typeof navigator === 'undefined' || typeof navigator.vibrate !== 'function') return;
  try {
    if (kind === 'confirm') navigator.vibrate([15, 35, 25]);
    else if (kind === 'warn') navigator.vibrate([35, 30, 35]);
    else navigator.vibrate(15);
  } catch { }
}

export function toggleWebHaptics(enabled) {
  state.webHapticsEnabled = !!enabled;
  safeStorageSet('hudnopy_web_haptics', state.webHapticsEnabled ? '1' : '0');
  if (state.webHapticsEnabled) triggerWebHaptic('tap');
}

function refreshWebFullscreenButton() {
  const btn = document.getElementById('btnWebFullscreen');
  if (!btn) return;
  const supported = !!(document.fullscreenEnabled || document.webkitFullscreenEnabled);
  btn.hidden = !supported;
  if (!supported) return;
  const active = !!(document.fullscreenElement || document.webkitFullscreenElement);
  btn.classList.toggle('active', active);
  syncWebQuickToolsBadge();
  if (!active && state.webWakeLockAutoFromFullscreen) {
    state.webWakeLockAutoFromFullscreen = false;
    if (!state.webWakeLockDesired) releaseWebWakeLock();
  }
}

export async function toggleWebFullscreen() {
  triggerWebHaptic('tap');
  const active = !!(document.fullscreenElement || document.webkitFullscreenElement);
  try {
    if (!active) {
      const el = document.documentElement;
      if (el.requestFullscreen) await el.requestFullscreen();
      else if (el.webkitRequestFullscreen) await el.webkitRequestFullscreen();
      if ('wakeLock' in navigator && !state.webWakeLockDesired && !state.webWakeLockSentinel) {
        state.webWakeLockAutoFromFullscreen = true;
        await acquireWebWakeLock();
      }
    } else {
      if (document.exitFullscreen) await document.exitFullscreen();
      else if (document.webkitExitFullscreen) await document.webkitExitFullscreen();
    }
  } catch { }
  refreshWebFullscreenButton();
}

function refreshWebWakeLockButton() {
  const btn = document.getElementById('btnWebWakeLock');
  if (!btn) return;
  const supported = typeof navigator !== 'undefined' && 'wakeLock' in navigator;
  btn.hidden = !supported;
  if (!supported) return;
  btn.classList.toggle('active', !!state.webWakeLockSentinel || state.webWakeLockDesired || state.webWakeLockAutoFromFullscreen);
  syncWebQuickToolsBadge();
}

async function acquireWebWakeLock() {
  if (typeof navigator === 'undefined' || !('wakeLock' in navigator)) return;
  if (state.webWakeLockInFlight) return state.webWakeLockInFlight;
  const req = (async () => {
    try {
      const sentinel = await navigator.wakeLock.request('screen');
      if (!state.webWakeLockDesired && !state.webWakeLockAutoFromFullscreen) {
        try { await sentinel.release(); } catch { }
        state.webWakeLockSentinel = null;
        return;
      }
      if (state.webWakeLockSentinel && state.webWakeLockSentinel !== sentinel) {
        try { await state.webWakeLockSentinel.release(); } catch { }
      }
      state.webWakeLockSentinel = sentinel;
      sentinel.addEventListener('release', () => {
        if (state.webWakeLockSentinel === sentinel) state.webWakeLockSentinel = null;
        refreshWebWakeLockButton();
      });
    } catch {
      state.webWakeLockSentinel = null;
    } finally {
      state.webWakeLockInFlight = null;
      refreshWebWakeLockButton();
    }
  })();
  state.webWakeLockInFlight = req;
  return req;
}

async function releaseWebWakeLock() {
  if (state.webWakeLockSentinel) {
    try { await state.webWakeLockSentinel.release(); } catch { }
    state.webWakeLockSentinel = null;
  }
  refreshWebWakeLockButton();
}

export async function toggleWebWakeLock() {
  triggerWebHaptic('tap');
  state.webWakeLockAutoFromFullscreen = false;
  if (state.webWakeLockDesired || state.webWakeLockSentinel) {
    state.webWakeLockDesired = false;
    safeStorageSet('hudnopy_web_wakelock', '0');
    await releaseWebWakeLock();
  } else {
    state.webWakeLockDesired = true;
    safeStorageSet('hudnopy_web_wakelock', '1');
    await acquireWebWakeLock();
  }
}

let _deferredPwaPrompt = null;

function isIosStandaloneEligible() {
  if (typeof navigator === 'undefined') return false;
  const ua = navigator.userAgent || '';
  const isIos = /iPad|iPhone|iPod/i.test(ua) || (navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1);
  return isIos && !navigator.standalone && !window.matchMedia?.('(display-mode: standalone)')?.matches;
}

function refreshPwaInstallButton() {
  const btn = document.getElementById('btnWebInstallPwa');
  if (!btn) return;
  const standalone = !!window.matchMedia?.('(display-mode: standalone)')?.matches || !!navigator.standalone;
  btn.hidden = standalone || (!_deferredPwaPrompt && !isIosStandaloneEligible());
}

export async function promptWebPwaInstall() {
  triggerWebHaptic('tap');
  if (_deferredPwaPrompt) {
    try {
      await _deferredPwaPrompt.prompt();
      await _deferredPwaPrompt.userChoice;
    } catch { }
    _deferredPwaPrompt = null;
    refreshPwaInstallButton();
    return;
  }
  const msg = (state.flightTranslations && state.flightTranslations.webInstallIosHint)
    || 'On Safari / iPadOS: tap Share and "Add to Home Screen".';
  showToast(msg);
}

export function initWebPwaTools() {
  state.webLocalSfxEnabled = safeStorageGet('hudnopy_web_local_sfx') === '1';
  state.webLocalRadioMirror = safeStorageGet('hudnopy_web_local_radio') === '1';
  state.webLocalTtsMirror = safeStorageGet('hudnopy_web_local_tts') === '1';
  const ttsCb = document.getElementById('webLocalTtsToggle');
  if (ttsCb) ttsCb.checked = state.webLocalTtsMirror;
  state.webHapticsEnabled = safeStorageGet('hudnopy_web_haptics') !== '0';
  state.webWakeLockDesired = safeStorageGet('hudnopy_web_wakelock') === '1';
  const hapWrap = document.getElementById('webHapticsToggleWrap');
  const hapChk = document.getElementById('webHapticsToggle');
  if (hapWrap && typeof navigator !== 'undefined' && typeof navigator.vibrate === 'function') {
    hapWrap.hidden = false;
    if (hapChk) hapChk.checked = state.webHapticsEnabled;
  }
  window.addEventListener('beforeinstallprompt', e => {
    e.preventDefault();
    _deferredPwaPrompt = e;
    refreshPwaInstallButton();
  });
  window.addEventListener('appinstalled', () => {
    _deferredPwaPrompt = null;
    refreshPwaInstallButton();
  });
  refreshPwaInstallButton();
  refreshWebFullscreenButton();
  refreshWebWakeLockButton();
  document.addEventListener('fullscreenchange', refreshWebFullscreenButton);
  document.addEventListener('webkitfullscreenchange', refreshWebFullscreenButton);
  document.addEventListener('visibilitychange', () => {
    if (document.visibilityState === 'visible' && (state.webWakeLockDesired || state.webWakeLockAutoFromFullscreen) && !state.webWakeLockSentinel) {
      acquireWebWakeLock();
    }
  });
  window.addEventListener('pagehide', () => {
    if (_radioVolumeSyncTimer) {
      clearTimeout(_radioVolumeSyncTimer);
      _radioVolumeSyncTimer = null;
    }
    stopAndClearWebTtsQueue();
    if (state.webLocalAudioCtx && typeof state.webLocalAudioCtx.close === 'function') {
      try { state.webLocalAudioCtx.close(); } catch { }
      state.webLocalAudioCtx = null;
    }
  });
  if (state.webWakeLockDesired) acquireWebWakeLock();
}

