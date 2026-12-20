// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/js/audio-radio.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Cockpit radio player, audio mixer, spectrum visualizer, PWA wake lock, fullscreen, and haptics.
// -----------------------------------------------------------------------------

import { state } from './state.js';
import { ensureWebVizBars, escapeHtml, postWebJson, safeHttpsUrl, safeStorageGet, safeStorageSet, showToast } from './utils.js';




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
    if (ad) ad.checked = !!opts.autoDuck;
    if (sq) sq.checked = !!opts.squelch;
    if (cd) cd.checked = !!opts.combatDuck;
    if (ws) ws.checked = !!opts.witchspaceStatic;
  }

  if (status) {
    state.webRadioIsPlaying = !!status.IsPlaying;
    if (sel && status.StationId && document.activeElement !== sel) sel.value = status.StationId;
    if (btn) btn.textContent = state.webRadioIsPlaying ? '■ Stop' : '▶ Play';
    if (favBtn) favBtn.textContent = status.IsFavorite ? '★' : '☆';
    if ((!state.webAudioMixerState || state.webAudioMixerState.radioVolume === undefined) &&
        (state.webAudioLocalLockUntil.get('radioVolume') || 0) <= Date.now()) {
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
    const sleepSel = document.getElementById('webRadioSleepTimer');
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

export function applyWebLiveSpectrum(boxId, barsId, bands) {
  const box = document.getElementById(boxId);
  const barsHost = document.getElementById(barsId);
  if (!box || !barsHost || document.hidden || box.offsetParent === null) return;
  const bandCount = Math.min(Array.isArray(bands) ? bands.length : 0, 48);
  if (bandCount <= 0) return;
  if (barsHost.children.length !== bandCount)
    ensureWebVizBars(barsId, bandCount);
  box.classList.add('live-fft');
  const count = Math.min(barsHost.children.length, bandCount);
  for (let i = 0; i < count; i++) {
    const pct = Math.max(0, Math.min(100, Number(bands[i]) || 0));
    const scale = (0.14 + 0.86 * (pct / 100)).toFixed(3);
    barsHost.children[i].style.transform = `scaleY(${scale})`;
  }
  if (boxId === 'webAiVisualizer') {
    clearTimeout(state.webAiVizIdleTimer);
    state.webAiVizIdleTimer = setTimeout(() => {
      state.webAiVizIdleTimer = null;
      const aiBox = document.getElementById('webAiVisualizer');
      const aiBars = document.getElementById('webAiVizBars');
      if (aiBox) aiBox.classList.remove('live-fft');
      if (aiBars) {
        for (let i = 0; i < aiBars.children.length; i++)
          aiBars.children[i].style.transform = '';
      }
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
      showToast('⚠ Radio stream playback failed in browser.');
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
          showToast('🔊 Tap radio toggle to start browser audio');
        }
      }
    });
  }
}

export function renderWebAudioMixer(mixer, radioStatus, radioStations) {
  const sfxCb = document.getElementById('webLocalSfxToggle');
  const radCb = document.getElementById('webLocalRadioToggle');
  if (sfxCb) sfxCb.checked = state.webLocalSfxEnabled;
  if (radCb) radCb.checked = state.webLocalRadioMirror;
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
  state.webAudioLocalLockUntil.set('radioOptions', Date.now() + 800);
  return postWebJson('/api/radio', {
    action: 'options',
    autoDuck: ad ? ad.checked : true,
    squelch: sq ? sq.checked : true,
    combatDuck: cd ? cd.checked : true,
    witchspaceStatic: ws ? ws.checked : true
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
    if (state.webLocalAudioCtx && typeof state.webLocalAudioCtx.close === 'function') {
      try { state.webLocalAudioCtx.close(); } catch { }
      state.webLocalAudioCtx = null;
    }
  });
  if (state.webWakeLockDesired) acquireWebWakeLock();
}

