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

function applySnapshot(d) {
  if (!d || typeof d !== 'object') return;
  if (isValidHex(d.accentHex)) rootStyle.setProperty('--obs-accent', d.accentHex);
  if (isValidHex(d.secondaryHex)) rootStyle.setProperty('--obs-secondary', d.secondaryHex);

  const cleanShipType = (d.shipType || '').trim();
  const shipTitle = d.shipName && d.shipName !== 'SIN SEÑAL'
    ? (cleanShipType ? `${d.shipName} (${cleanShipType})` : d.shipName)
    : (cleanShipType || '---');
  setText('obsShipMain', shipTitle);
  const hull = typeof d.hullPercent === 'number' && Number.isFinite(d.hullPercent) && d.hullPercent >= 0 ? `${d.hullPercent}%` : '---';
  const fuel = typeof d.fuelPercent === 'number' && Number.isFinite(d.fuelPercent) && d.fuelPercent >= 0 ? `${d.fuelPercent}%` : '---';
  setText('obsShipSub', `HULL ${hull} · FUEL ${fuel} · SHD ${d.shieldsUp ? 'UP' : 'DOWN'}`);

  setText('obsSystemMain', d.privacyActive ? `🕶 ${d.currentSystem || '[HIDDEN]'}` : (d.currentSystem || '---'));
  setText('obsSystemSub', d.stationName || d.bodyName || (d.isGameDetected ? 'Deep Space' : 'Standby'));

  setText('obsExobioMain', `🧬 ${fmtCredits(d.unsoldExobiologyCredits)}`);
  setText('obsExobioSub', `🗺 ${fmtCredits(d.unsoldCartographyCredits)}`);

  const net = Number(d.sessionNetCredits || 0);
  const prefix = net > 0 ? '+' : '';
  setText('obsSessionMain', `${prefix}${fmtCredits(net)}`);
  setText('obsSessionSub', `Systems: ${Number(d.sessionSystemsVisited || 0)}`);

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
async function pollLoop() {
  const ac = typeof AbortController !== 'undefined' ? new AbortController() : null;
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
  }
  window.setTimeout(pollLoop, pollDelayMs);
}

pollLoop();
