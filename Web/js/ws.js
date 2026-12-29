// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/js/ws.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: WebSocket transport, backoff reconnection, command dispatch, and initial state fetch.
// -----------------------------------------------------------------------------

import { state, hooks } from './state.js';
import { fetchWithTimeout, reportWebClientError, safeReadJson, showToast } from './utils.js';
import { applyWebLiveSpectrum, enqueueWebTtsClip, playWebLocalClickSfx, triggerWebHaptic } from './audio-radio.js';

export async function sendCmd(actionId) {
  playWebLocalClickSfx();
  triggerWebHaptic(String(actionId || '').startsWith('Macro:') ? 'confirm' : 'tap');
  try {
    const res = await fetchWithTimeout('/api/command/' + encodeURIComponent(actionId), { method: 'POST' }, 10000);
    if (res.status === 401) {
      location.replace('/login');
      return;
    }
    const data = await safeReadJson(res);
    if (!data) {
      if (!res.ok) throw new Error(`HTTP ${res.status}`);
      return;
    }
    if (!res.ok || data.success === false || data.ok === false) triggerWebHaptic('warn');
    showToast(data.message || (state.inputTranslations ? state.inputTranslations.commandFallback.replace('{0}', actionId) : 'Command: ' + actionId));
    if (res.ok && data.state && state.lastPayload && data.sectionLanguage === state.sectionLanguage) {
      state.lastPayload.state = data.state;
      state.lastPayload.onFootStatus = data.onFootStatus;
      state.lastPayload.operationsView = data.operationsView;
      state.lastPayload.carrierView = data.carrierView;
      hooks.onWsState?.(state.lastPayload);
    }
  } catch (e) {
    console.error('Command request failed:', e);
    triggerWebHaptic('warn');
    showToast(state.inputTranslations ? state.inputTranslations.commandError : 'Error sending command');
  }
}






function flushPendingStateRender() {
  state.wsRenderRafId = 0;
  if (document.hidden) return;
  const next = state.pendingWsStatePayload;
  if (!next) return;
  state.pendingWsStatePayload = null;
  try {
    hooks.onWsState?.(next);
  } catch (e) {
    console.error('Invalid state update:', e);
    reportWebClientError(e && e.message ? e.message : String(e), 'ws.onmessage', e && e.stack ? e.stack : '');
    document.body.classList.add('localized');
  }
}

function scheduleStateRender(data) {
  state.pendingWsStatePayload = data;
  state.lastPayload = data;
  if (document.hidden) return;
  if (typeof requestAnimationFrame === 'function') {
    if (!state.wsRenderRafId) state.wsRenderRafId = requestAnimationFrame(flushPendingStateRender);
  } else {
    flushPendingStateRender();
  }
}

function clearWsReconnectTimer() {
  if (state.wsReconnectTimer) {
    clearTimeout(state.wsReconnectTimer);
    state.wsReconnectTimer = null;
  }
}

function setConnBadgeReconnectable(isReconnectable) {
  const badge = document.getElementById('connBadge');
  if (!badge) return;
  badge.classList.toggle('reconnectable', !!isReconnectable);
  if (isReconnectable) {
    const triggerReconnect = () => {
      badge.onclick = null;
      badge.onkeydown = null;
      badge.removeAttribute('role');
      badge.removeAttribute('tabindex');
      badge.classList.remove('reconnectable');
      badge.style.cursor = '';
      state.wsBackoffMs = 1500;
      connectWs();
    };
    badge.style.cursor = 'pointer';
    badge.setAttribute('role', 'button');
    badge.setAttribute('tabindex', '0');
    badge.onclick = triggerReconnect;
    badge.onkeydown = (e) => {
      if (e.key === 'Enter' || e.key === ' ') {
        e.preventDefault();
        triggerReconnect();
      }
    };
  } else {
    badge.onclick = null;
    badge.onkeydown = null;
    badge.removeAttribute('role');
    badge.removeAttribute('tabindex');
    badge.style.cursor = '';
  }
}

function markWebWsBlocked() {
  clearWsReconnectTimer();
  state.connectionKey = 'blocked';
  const badge = document.getElementById('connBadge');
  if (!badge) return;
  setConnBadgeReconnectable(false);
  badge.textContent = (state.inputTranslations && state.inputTranslations.blocked) || 'BLOCKED';
  badge.style.color = 'var(--hud-danger)';
  badge.style.borderColor = 'var(--hud-danger)';
}

function scheduleWsReconnect() {
  if (state.connectionKey === 'blocked') return;
  clearWsReconnectTimer();
  const delay = state.wsBackoffMs;
  state.wsBackoffMs = Math.min(30000, Math.round(state.wsBackoffMs * 1.6));
  state.wsReconnectTimer = setTimeout(() => {
    state.wsReconnectTimer = null;
    connectWs();
  }, delay);
}

export function connectWs() {
  clearWsReconnectTimer();
  const myEpoch = ++state.wsEpoch;
  if (state.activeWs) {
    const oldWs = state.activeWs;
    state.activeWs = null;
    oldWs.onopen = null;
    oldWs.onmessage = null;
    oldWs.onclose = null;
    try { oldWs.close(); } catch { }
  }
  const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
  let ws;
  try {
    ws = new WebSocket(`${proto}//${location.host}/ws`);
  } catch {
    scheduleWsReconnect();
    return;
  }
  state.activeWs = ws;
  const badge = document.getElementById('connBadge');

  ws.onopen = () => {
    if (myEpoch !== state.wsEpoch) {
      try { ws.close(); } catch { }
      return;
    }
    state.wsBackoffMs = 1500;
    state.connectionKey = 'connected';
    setConnBadgeReconnectable(false);
    if (badge) {
      badge.textContent = (state.inputTranslations && state.inputTranslations[state.connectionKey]) || 'WEB CONNECTED';
      badge.style.color = 'var(--hud-accent)';
      badge.style.borderColor = 'var(--hud-accent)';
    }
  };
  ws.onmessage = (ev) => {
    if (myEpoch !== state.wsEpoch) return;
    state.lastWsMessageAt = Date.now();
    try {
      const data = JSON.parse(ev.data);
      if (data && data.type === 'radio_spectrum' && Array.isArray(data.bands)) {
        applyWebLiveSpectrum('webRadioVisualizer', 'webRadioVizBars', data.bands);
        return;
      }
      if (data && data.type === 'ai_spectrum' && Array.isArray(data.bands)) {
        applyWebLiveSpectrum('webAiVisualizer', 'webAiVizBars', data.bands);
        return;
      }
      if (data && data.type === 'tts_clip' && typeof data.id === 'string') {
        enqueueWebTtsClip(data.id);
        return;
      }
      state.wsStateReceived = true;
      scheduleStateRender(data);
    } catch (e) {
      console.error('Invalid state update:', e);
      reportWebClientError(e && e.message ? e.message : String(e), 'ws.onmessage', e && e.stack ? e.stack : '');
      document.body.classList.add('localized');
    }
  };
  ws.onclose = (ev) => {
    if (state.activeWs === ws) state.activeWs = null;
    if (myEpoch !== state.wsEpoch) return;
    if (state.connectionKey === 'blocked') return;
    if (badge) {
      badge.style.color = 'var(--hud-danger)';
      badge.style.borderColor = 'var(--hud-danger)';
    }
    // Code 1008 (PolicyViolation) means the desktop host explicitly disconnected or blocked this client:
    // stop auto-reconnecting so the disconnect button actually keeps the client offline until manual reconnect.
    if (ev && ev.code === 1008) {
      state.connectionKey = 'disconnected';
      if (badge) badge.textContent = (state.inputTranslations && state.inputTranslations.disconnected) || 'DISCONNECTED ↻';
      setConnBadgeReconnectable(true);
      probeAuthState(myEpoch, false);
      return;
    }
    setConnBadgeReconnectable(true);
    state.connectionKey = 'reconnecting';
    if (badge) badge.textContent = (state.inputTranslations && state.inputTranslations[state.connectionKey]) || 'RECONNECTING';
    probeAuthState(myEpoch, true);
  };
}

function probeAuthState(epoch, shouldReconnect) {
  const ac = typeof AbortController !== 'undefined' ? new AbortController() : null;
  const timer = ac ? setTimeout(() => ac.abort(), 4000) : null;
  fetch('/api/state', { cache: 'no-store', signal: ac ? ac.signal : undefined }).then(response => {
    if (timer) clearTimeout(timer);
    if (epoch !== state.wsEpoch) return;
    if (response.status === 401)
      location.replace('/login');
    else if (response.status === 403)
      markWebWsBlocked();
    else if (shouldReconnect)
      scheduleWsReconnect();
  }, () => {
    if (timer) clearTimeout(timer);
    if (shouldReconnect && epoch === state.wsEpoch)
      scheduleWsReconnect();
  });
}

export function initWsConnectivityListeners() {
  const triggerFastReconnect = (forceStaleCheck = false) => {
    if (state.connectionKey === 'blocked' || state.connectionKey === 'disconnected') return;
    const isClosed = !state.activeWs || state.activeWs.readyState >= WebSocket.CLOSING;
    const isHalfOpen = forceStaleCheck && state.activeWs && state.activeWs.readyState === WebSocket.OPEN &&
      state.lastWsMessageAt > 0 && (Date.now() - state.lastWsMessageAt) > 15000;
    if (isClosed || isHalfOpen) {
      state.wsBackoffMs = 1500;
      connectWs();
    }
  };
  window.addEventListener('online', () => triggerFastReconnect(true));
  document.addEventListener('visibilitychange', () => {
    if (!document.hidden) {
      if (state.pendingWsStatePayload) {
        if (state.wsRenderRafId && typeof cancelAnimationFrame === 'function') {
          cancelAnimationFrame(state.wsRenderRafId);
          state.wsRenderRafId = 0;
        }
        flushPendingStateRender();
      }
      triggerFastReconnect(true);
    }
  });
  window.addEventListener('pagehide', () => {
    if (state.wsRenderRafId && typeof cancelAnimationFrame === 'function') {
      cancelAnimationFrame(state.wsRenderRafId);
      state.wsRenderRafId = 0;
    }
  });
}


export function fetchInitialState() {

fetchWithTimeout('/api/state', { cache: 'no-store' }, 10000)
  .then(async r => {
    if (r.status === 401) {
      location.replace('/login');
      return null;
    }
    if (r.status === 403) {
      markWebWsBlocked();
      document.body.classList.add('localized');
      return null;
    }
    if (!r.ok) throw new Error(`HTTP ${r.status}`);
    return r.json();
  })
  .then(data => {
    if (data && !state.wsStateReceived)
      hooks.onWsState?.(data);
  })
  .catch(error => {
    console.error('Unable to load state:', error);
    reportWebClientError(error && error.message ? error.message : String(error), 'fetch(/api/state)', error && error.stack ? error.stack : '');
    document.body.classList.add('localized');
  });

}

export function registerPwaServiceWorker() {
  if (typeof navigator === 'undefined' || !('serviceWorker' in navigator)) return;
  const isLocal = location.hostname === 'localhost' || location.hostname === '127.0.0.1';
  if (!window.isSecureContext && !isLocal) return;
  navigator.serviceWorker.register('/sw.js', { scope: '/' }).catch(() => { });
}
