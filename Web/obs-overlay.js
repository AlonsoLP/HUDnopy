// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/obs-overlay.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Read-only transparent OBS Browser Source telemetry overlay poller
//              with strict CSP DOM textContent rendering and auto-backoff recovery.
// -----------------------------------------------------------------------------

const params = new URLSearchParams(window.location.search);
const layoutParam = (params.get('layout') || 'bar').trim().toLowerCase();
const allowedLayouts = new Set(['bar', 'card', 'compact']);
const layout = allowedLayouts.has(layoutParam) ? layoutParam : 'bar';

const showRaw = (params.get('show') || 'ship,system,exobio,covas').trim().toLowerCase();
const activeWidgets = new Set(
  showRaw.split(',').map(s => s.trim()).filter(Boolean)
);

const rawScale = Number(params.get('scale') || '1');
const scale = Number.isFinite(rawScale) ? Math.min(2.0, Math.max(0.6, rawScale)) : 1.0;

const rawBg = Number(params.get('bg') || '0.72');
const bgAlpha = Number.isFinite(rawBg) ? Math.min(1.0, Math.max(0.0, rawBg)) : 0.72;

const rootStyle = document.documentElement.style;
rootStyle.setProperty('--obs-scale', String(scale));
rootStyle.setProperty('--obs-bg-alpha', String(bgAlpha));

const shell = document.getElementById('obsShell');
if (shell) {
  shell.className = `obs-shell layout-${layout}`;
  shell.querySelectorAll('[data-widget]').forEach(el => {
    const key = el.getAttribute('data-widget') || '';
    el.hidden = !activeWidgets.has(key);
  });
}

function isValidHex(hex) {
  return typeof hex === 'string' && /^#[0-9A-Fa-f]{6}$/.test(hex);
}

function fmtCredits(val) {
  const num = Number(val || 0);
  if (!Number.isFinite(num)) return '0 CR';
  return `${Math.round(num).toLocaleString()} CR`;
}

let _lastObsAccent = '';
let _lastObsSecondary = '';
function applySnapshot(d) {
  if (!d || typeof d !== 'object') return;
  if (isValidHex(d.accentHex) && d.accentHex !== _lastObsAccent) {
    _lastObsAccent = d.accentHex;
    rootStyle.setProperty('--obs-accent', d.accentHex);
  }
  if (isValidHex(d.secondaryHex) && d.secondaryHex !== _lastObsSecondary) {
    _lastObsSecondary = d.secondaryHex;
    rootStyle.setProperty('--obs-secondary', d.secondaryHex);
  }

  const rawShipName = String(d.shipName || '').trim();
  const isStandbyName = !rawShipName || rawShipName === 'SIN SEÑAL' || rawShipName === 'NO SIGNAL' || rawShipName === '---';
  const cleanShipType = String(d.shipType || '').trim();
  const shipTitle = !isStandbyName
    ? (cleanShipType ? `${rawShipName} (${cleanShipType})` : rawShipName)
    : (cleanShipType || '---');
  setText('obsShipMain', shipTitle);
  const hull = typeof d.hullPercent === 'number' && Number.isFinite(d.hullPercent) && d.hullPercent >= 0 ? `${d.hullPercent}%` : '---';
  const fuel = typeof d.fuelPercent === 'number' && Number.isFinite(d.fuelPercent) && d.fuelPercent >= 0 ? `${d.fuelPercent}%` : '---';
  const shdLabel = (!d.isGameDetected && hull === '---') ? '---' : (d.shieldsUp ? 'UP' : 'DOWN');
  setText('obsShipSub', `HULL ${hull} · FUEL ${fuel} · SHD ${shdLabel}`);

  setText('obsSystemMain', d.privacyActive ? `🕶 ${d.currentSystem || '[HIDDEN]'}` : (d.currentSystem || '---'));
  setText('obsSystemSub', d.stationName || d.bodyName || (d.isGameDetected ? 'Deep Space' : 'Standby'));

  setText('obsExobioMain', `🧬 ${fmtCredits(d.unsoldExobiologyCredits)}`);
  setText('obsExobioSub', `🗺 ${fmtCredits(d.unsoldCartographyCredits)}`);

  const net = Number(d.sessionNetCredits || 0);
  const prefix = net > 0 ? '+' : '';
  setText('obsSessionMain', `${prefix}${fmtCredits(net)}`);
  const sysVisited = Number(d.sessionSystemsVisited);
  setText('obsSessionSub', `Systems: ${Number.isFinite(sysVisited) ? Math.max(0, Math.round(sysVisited)) : 0}`);

  setText('obsRadioMain', d.radioStation || 'Standby');
  setText('obsRadioSub', d.radioNowPlaying || '---');

  setText('obsCovasPrompt', d.lastCovasPrompt ? `CMDR: ${d.lastCovasPrompt}` : 'COVAS ready');
  setText('obsCovasReply', d.lastCovasReply || '---');
}

function setText(id, text) {
  const el = document.getElementById(id);
  if (el && el.textContent !== text) el.textContent = text;
}

let pollDelayMs = 1500;
let _pollTimer = null;
let _pollAbort = null;
let _disposed = false;

function scheduleNextPoll(delayMs) {
  if (_disposed || document.hidden) return;
  if (_pollTimer !== null) window.clearTimeout(_pollTimer);
  _pollTimer = window.setTimeout(pollLoop, delayMs);
}

async function pollLoop() {
  if (_disposed || document.hidden) return;
  _pollTimer = null;
  _pollAbort = typeof AbortController !== 'undefined' ? new AbortController() : null;
  const ac = _pollAbort;
  const timeout = ac ? window.setTimeout(() => ac.abort(), 4000) : null;
  try {
    const res = await fetch('/api/obs-state', { cache: 'no-store', signal: ac ? ac.signal : undefined });
    if (res.ok) {
      const data = await res.json();
      applySnapshot(data);
      pollDelayMs = 1500;
    } else {
      pollDelayMs = Math.min(6000, pollDelayMs * 2);
    }
  } catch {
    pollDelayMs = Math.min(6000, pollDelayMs * 2);
  } finally {
    if (timeout !== null) window.clearTimeout(timeout);
    if (_pollAbort === ac) _pollAbort = null;
  }
  scheduleNextPoll(pollDelayMs);
}

document.addEventListener('visibilitychange', () => {
  if (document.hidden) {
    if (_pollTimer !== null) { window.clearTimeout(_pollTimer); _pollTimer = null; }
    if (_pollAbort) { try { _pollAbort.abort(); } catch {} _pollAbort = null; }
  } else if (!_disposed && _pollTimer === null) {
    pollDelayMs = 1500;
    pollLoop();
  }
});

window.addEventListener('pagehide', () => {
  _disposed = true;
  if (_pollTimer !== null) { window.clearTimeout(_pollTimer); _pollTimer = null; }
  if (_pollAbort) { try { _pollAbort.abort(); } catch {} _pollAbort = null; }
});

pollLoop();
