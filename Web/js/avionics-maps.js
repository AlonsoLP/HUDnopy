// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/js/avionics-maps.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: SVG avionics gauges, 2D system orrery map, exobiology radar, and surface bearing bookmarks.
// -----------------------------------------------------------------------------

import { state } from './state.js';
import { ensureWebVizBars, escapeHtml, formatText, postWebJson, showToast } from './utils.js';
import { openWebRowDetailFromTr } from './detail-popup.js';

export function updateWebSurfaceGuidance(stateArg) {
  const s = stateArg || (state.lastPayload && state.lastPayload.state);
  const guideEl = document.getElementById('webSurfaceGuidance');
  const tapeEl = document.getElementById('webSurfaceCompassTape');
  if (!guideEl) return;

  const tLat = parseFloat((document.getElementById('webTargetLat')?.value || '').replace(',', '.'));
  const tLon = parseFloat((document.getElementById('webTargetLon')?.value || '').replace(',', '.'));
  if (!Number.isFinite(tLat) || tLat < -90 || tLat > 90 || !Number.isFinite(tLon) || tLon < -180 || tLon > 180) {
    if (tapeEl) tapeEl.hidden = true;
    guideEl.textContent = state.flightTranslations?.surfaceGuidancePrompt || '';
    return;
  }

  if (!s || !s.HasLatLong || !Number.isFinite(s.Latitude) || !Number.isFinite(s.Longitude)) {
    if (tapeEl) tapeEl.hidden = true;
    guideEl.textContent = state.flightTranslations?.noSurface || '';
    return;
  }

  const toRad = Math.PI / 180;
  const lat1 = s.Latitude * toRad;
  const lat2 = tLat * toRad;
  const dLon = (tLon - s.Longitude) * toRad;
  const dLat = (tLat - s.Latitude) * toRad;
  const y = Math.sin(dLon) * Math.cos(lat2);
  const x = Math.cos(lat1) * Math.sin(lat2) - Math.sin(lat1) * Math.cos(lat2) * Math.cos(dLon);
  const rawBearing = ((Math.atan2(y, x) * 180 / Math.PI) + 360) % 360;
  const bearing = Number.isFinite(rawBearing) ? rawBearing : 0;
  const radius = Number.isFinite(s.PlanetRadius) && s.PlanetRadius > 1000 ? s.PlanetRadius : 1500000;
  const a = Math.sin(dLat / 2) ** 2 + Math.cos(lat1) * Math.cos(lat2) * Math.sin(dLon / 2) ** 2;
  const rawDistM = radius * 2 * Math.atan2(Math.sqrt(a), Math.sqrt(Math.max(0, 1 - a)));
  const distM = Number.isFinite(rawDistM) && rawDistM >= 0 ? rawDistM : 0;
  const distStr = distM >= 1000 ? `${(distM / 1000).toFixed(2)} km` : `${Math.round(distM)} m`;

  const rawHeading = Number.isFinite(s.Heading) ? s.Heading : 0;
  const heading = ((rawHeading % 360) + 360) % 360;
  const delta = (((bearing - heading + 540) % 360) + 360) % 360 - 180;
  const arrow = delta < -25 ? '◀◀' : delta < -4 ? '◀' : delta <= 4 ? '▲' : delta <= 25 ? '▶' : '▶▶';

  if (tapeEl) {
    const slots = 21;
    const center = Math.floor(slots / 2);
    const chars = Array(slots).fill('·');
    chars[center] = '│';
    const offset = Math.round(Math.max(-center, Math.min(center, delta / 9)));
    chars[center + offset] = '◆';
    const hdgPad = String(((Math.round(heading) % 360) + 360) % 360).padStart(3, '0');
    const brgPad = String(((Math.round(bearing) % 360) + 360) % 360).padStart(3, '0');
    tapeEl.textContent = `${arrow}  [${chars.join('')}]  HDG ${hdgPad}°  ▸  BRG ${brgPad}°`;
    tapeEl.hidden = false;
  }

  const normBrg = ((Math.round(bearing) % 360) + 360) % 360;
  guideEl.textContent = `${arrow} ` + formatText(state.flightTranslations?.surfaceGuidanceResult || '{0}° · {1}', normBrg, distStr);
}


export function initAvionicsListeners() {

document.getElementById('webTargetLat')?.addEventListener('input', () => updateWebSurfaceGuidance());
document.getElementById('webTargetLon')?.addEventListener('input', () => updateWebSurfaceGuidance());

}

export function targetWebLastExoSample() {
  const s = state.lastPayload && state.lastPayload.state;
  const exo = s && s.ExobiologyTracker;
  if (!exo || typeof exo.LastSampleLatitude !== 'number' || typeof exo.LastSampleLongitude !== 'number') {
    showToast(state.inputTranslations?.webNoExoCoords || 'No exobiology sample coordinates.');
    return;
  }
  const latEl = document.getElementById('webTargetLat');
  const lonEl = document.getElementById('webTargetLon');
  if (latEl) latEl.value = exo.LastSampleLatitude.toFixed(4);
  if (lonEl) lonEl.value = exo.LastSampleLongitude.toFixed(4);
  if (typeof updateWebSurfaceGuidance === 'function') updateWebSurfaceGuidance();
}

let _bookmarkBusy = false;

export async function saveWebSurfaceBookmark() {
  if (_bookmarkBusy) return;
  const labelEl = document.getElementById('webBookmarkLabel');
  const label = (labelEl?.value || '').trim();
  _bookmarkBusy = true;
  try {
    const data = await postWebJson('/api/surface/bookmarks', { action: 'add', label });
    if (data && data.success) {
      if (labelEl) labelEl.value = '';
      renderWebSurfaceBookmarks(data.bookmarks || []);
      showToast(state.inputTranslations?.webBookmarkSaved || 'Bookmark saved');
    } else if (data && data.message) {
      showToast(data.message);
    }
  } catch (err) {
    showToast(String(err));
  } finally {
    _bookmarkBusy = false;
  }
}

export async function deleteWebSurfaceBookmark(label) {
  if (_bookmarkBusy) return;
  _bookmarkBusy = true;
  try {
    const data = await postWebJson('/api/surface/bookmarks', { action: 'delete', label });
    if (data && data.success) renderWebSurfaceBookmarks(data.bookmarks || []);
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  } finally {
    _bookmarkBusy = false;
  }
}

export function navigateWebBookmark(lat, lon) {
  const latEl = document.getElementById('webTargetLat');
  const lonEl = document.getElementById('webTargetLon');
  if (latEl) latEl.value = Number(lat).toFixed(4);
  if (lonEl) lonEl.value = Number(lon).toFixed(4);
  if (typeof updateWebSurfaceGuidance === 'function') updateWebSurfaceGuidance();
}

export function renderWebSurfaceBookmarks(bookmarks) {
  const tbody = document.getElementById('webSurfaceBookmarksTableBody');
  if (!tbody) return;
  const list = Array.isArray(bookmarks) ? bookmarks : [];
  const sig = list.map(b => `${b.systemName ?? b.SystemName ?? ''}|${b.bodyName ?? b.BodyName ?? ''}|${b.label ?? b.Label ?? ''}|${b.latitude ?? b.Latitude ?? ''}|${b.longitude ?? b.Longitude ?? ''}`).join('\n');
  if (state.renderSigs.get('webSurfaceBookmarksTableBody') === sig) return;
  state.renderSigs.set('webSurfaceBookmarksTableBody', sig);
  tbody.innerHTML = list.map(b => {
    const latRaw = Number(b.latitude ?? b.Latitude);
    const lonRaw = Number(b.longitude ?? b.Longitude);
    const lat = Number.isFinite(latRaw) ? latRaw : 0;
    const lon = Number.isFinite(lonRaw) ? lonRaw : 0;
    const lbl = b.label ?? b.Label ?? '';
    return `<tr><td>${escapeHtml(b.systemName ?? b.SystemName ?? '')}</td><td>${escapeHtml(b.bodyName ?? b.BodyName ?? '')}</td><td>${escapeHtml(lbl)}</td><td>${lat.toFixed(3)}, ${lon.toFixed(3)}</td><td><div class="bookmark-actions-cell"><button class="deck-button" style="min-height:38px;min-width:38px;padding:4px 10px;" type="button" data-action="nav-bookmark" data-lat="${lat}" data-lon="${lon}" data-stop-propagation="true">🧭</button><button class="deck-button" style="min-height:38px;min-width:38px;padding:4px 10px;" type="button" data-action="del-bookmark" data-label="${escapeHtml(lbl)}" data-stop-propagation="true">🗑</button></div></td></tr>`;
  }).join('');
}


export function buildAvionicsArcPath(cx, cy, r, startDeg, sweepDeg) {
  const clamped = Math.max(0.5, Math.min(359.5, sweepDeg));
  const sRad = (startDeg - 90) * Math.PI / 180;
  const eRad = (startDeg + clamped - 90) * Math.PI / 180;
  const x1 = (cx + r * Math.cos(sRad)).toFixed(1);
  const y1 = (cy + r * Math.sin(sRad)).toFixed(1);
  const x2 = (cx + r * Math.cos(eRad)).toFixed(1);
  const y2 = (cy + r * Math.sin(eRad)).toFixed(1);
  const large = clamped > 180 ? 1 : 0;
  return `M ${x1} ${y1} A ${r} ${r} 0 ${large} 1 ${x2} ${y2}`;
}

export function buildWebVitalsSvg(hullPct, shieldsUp, fuelPct, cargoPct, modeTag, fuelLbl, cargoLbl, fl) {
  const t = (k, fb) => (fl && fl[k]) ? fl[k] : fb;
  const hullCol = hullPct <= 30 ? 'var(--hud-danger)' : (hullPct <= 65 ? 'var(--hud-accent)' : 'var(--hud-ok)');
  const shdCol = shieldsUp ? 'var(--hud-secondary)' : 'var(--hud-danger)';
  const fuelCol = fuelPct <= 15 ? 'var(--hud-danger)' : (fuelPct <= 35 ? 'var(--hud-accent)' : 'var(--hud-secondary)');
  const cargoCol = cargoPct >= 95 ? 'var(--hud-accent)' : 'var(--hud-ok)';
  const silD = modeTag === 'SRV'
    ? 'M 48,62 L 54,50 L 66,50 L 72,62 Z M 46,64 L 52,64 L 52,68 L 46,68 Z M 68,64 L 74,64 L 74,68 L 68,68 Z'
    : modeTag === 'FOOT'
      ? 'M 60,44 A 6,6 0 1 1 59.9,44 Z M 51,68 C 51,57 69,57 69,68 Z'
      : 'M 60,39 L 76,65 L 65,62 L 60,67 L 55,62 L 44,65 Z';
  const track = 'rgba(138,150,168,0.22)';
  const pctHalo = 'paint-order="stroke" stroke="rgba(4,8,14,0.94)" stroke-width="3.5" stroke-linejoin="round"';
  const subHalo = 'paint-order="stroke" stroke="rgba(4,8,14,0.9)" stroke-width="2.4" stroke-linejoin="round"';
  const fuelIconD = 'M 166,37 C 166,37 179,52 179,60 A 13,13 0 1 1 153,60 C 153,52 166,37 166,37 Z';
  const cargoIconD = 'M 262,40 L 276,48 L 276,64 L 262,72 L 248,64 L 248,48 Z M 248,48 L 262,56 L 276,48 M 262,56 L 262,72';
  return `<svg viewBox="0 0 320 116" width="640" height="232" style="max-width:100%;height:auto;display:block;">` +
    `<circle cx="60" cy="58" r="46" fill="none" stroke="${track}" stroke-width="5" />` +
    `<circle cx="60" cy="58" r="37" fill="none" stroke="${track}" stroke-width="6" />` +
    `<path d="${buildAvionicsArcPath(60, 58, 46, 210, 300)}" fill="none" stroke="${shdCol}" stroke-width="${shieldsUp ? 5 : 3}" stroke-linecap="round" ${shieldsUp ? '' : 'stroke-dasharray="4 4"'} />` +
    (hullPct > 0.5 ? `<path d="${buildAvionicsArcPath(60, 58, 37, 210, 300 * Math.min(100, Math.max(0, hullPct)) / 100)}" fill="none" stroke="${hullCol}" stroke-width="6" stroke-linecap="round" />` : '') +
    `<path d="${silD}" fill="var(--hud-accent)" fill-opacity="0.20" stroke="var(--hud-text)" stroke-opacity="0.28" stroke-width="0.85" />` +
    `<text x="60" y="58" text-anchor="middle" fill="var(--hud-text)" ${pctHalo} font-family="Consolas,monospace" font-size="13" font-weight="900">${Math.round(hullPct)}%</text>` +
    (shieldsUp ? `<text x="60" y="105" text-anchor="middle" fill="${shdCol}" font-family="Consolas,monospace" font-size="8.5" font-weight="700">${escapeHtml(t('gaugeShieldOn', 'SHD ON'))}</text>` : '') +
    `<path d="${buildAvionicsArcPath(166, 58, 38, 210, 300)}" fill="none" stroke="${track}" stroke-width="6" stroke-linecap="round" />` +
    (fuelPct > 0.5 ? `<path d="${buildAvionicsArcPath(166, 58, 38, 210, 300 * Math.min(100, Math.max(0, fuelPct)) / 100)}" fill="none" stroke="${fuelCol}" stroke-width="6" stroke-linecap="round" />` : '') +
    `<path d="${fuelIconD}" fill="${fuelCol}" fill-opacity="0.18" stroke="var(--hud-text)" stroke-opacity="0.26" stroke-width="0.85" />` +
    `<text x="166" y="58" text-anchor="middle" fill="var(--hud-text)" ${pctHalo} font-family="Consolas,monospace" font-size="13" font-weight="900">${Math.round(fuelPct)}%</text>` +
    `<text x="166" y="74" text-anchor="middle" fill="var(--hud-muted)" ${subHalo} font-family="Consolas,monospace" font-size="8.5" font-weight="700">${escapeHtml(t('gaugeFuel', 'FUEL'))}</text>` +
    `<text x="166" y="105" text-anchor="middle" fill="${fuelCol}" font-family="Consolas,monospace" font-size="8.5" font-weight="700">${escapeHtml(fuelLbl)}</text>` +
    `<path d="${buildAvionicsArcPath(262, 58, 38, 210, 300)}" fill="none" stroke="${track}" stroke-width="6" stroke-linecap="round" />` +
    (cargoPct > 0.5 ? `<path d="${buildAvionicsArcPath(262, 58, 38, 210, 300 * Math.min(100, Math.max(0, cargoPct)) / 100)}" fill="none" stroke="${cargoCol}" stroke-width="6" stroke-linecap="round" />` : '') +
    `<path d="${cargoIconD}" fill="${cargoCol}" fill-opacity="0.18" stroke="var(--hud-text)" stroke-opacity="0.26" stroke-width="0.85" />` +
    `<text x="262" y="58" text-anchor="middle" fill="var(--hud-text)" ${pctHalo} font-family="Consolas,monospace" font-size="13" font-weight="900">${Math.round(cargoPct)}%</text>` +
    `<text x="262" y="74" text-anchor="middle" fill="var(--hud-muted)" ${subHalo} font-family="Consolas,monospace" font-size="8.5" font-weight="700">${escapeHtml(t('gaugeCargo', 'CARGO'))}</text>` +
    `<text x="262" y="105" text-anchor="middle" fill="var(--hud-muted)" font-family="Consolas,monospace" font-size="8.5" font-weight="700">${escapeHtml(cargoLbl)}</text>` +
    `</svg>`;
}

export function renderWebSegmentedBar(containerId, segments, totalOverride) {
  const host = document.getElementById(containerId);
  if (!host) return;
  const valid = (segments || []).filter(s => s && s.value > 0);
  if (!valid.length) {
    if (state.renderSigs.get('seg:' + containerId) !== 'hidden') {
      state.renderSigs.set('seg:' + containerId, 'hidden');
      host.hidden = true;
    }
    return;
  }
  const sum = valid.reduce((acc, s) => acc + s.value, 0);
  const total = totalOverride && totalOverride > sum ? totalOverride : sum;
  if (total <= 0) {
    if (state.renderSigs.get('seg:' + containerId) !== 'hidden') {
      state.renderSigs.set('seg:' + containerId, 'hidden');
      host.hidden = true;
    }
    return;
  }
  const segSig = `${total}|` + valid.map(s => `${s.label}:${s.value}:${s.color || ''}`).join('|');
  if (state.renderSigs.get('seg:' + containerId) === segSig) return;
  state.renderSigs.set('seg:' + containerId, segSig);

  const palette = ['var(--hud-accent)', 'var(--hud-secondary)', 'var(--hud-ok)', '#FFCC00', '#BA68C8', 'var(--hud-danger)', 'var(--hud-muted)'];
  const slices = valid.map((s, idx) => {
    const col = s.color || palette[idx % palette.length];
    const pct = (s.value / total * 100).toFixed(1);
    return `<div class="seg-bar-slice" style="width:${pct}%;background:${col};" title="${escapeHtml(s.label)}: ${pct}%"></div>`;
  }).join('');
  const legend = valid.slice(0, 6).map((s, idx) => {
    const col = s.color || palette[idx % palette.length];
    const pct = Math.round(s.value / total * 100);
    return `<span class="seg-bar-legend-item"><span class="seg-bar-swatch" style="background:${col};"></span>${escapeHtml(s.label)} (${pct}%)</span>`;
  }).join('');
  host.innerHTML = `<div class="seg-bar-track">${slices}</div><div class="seg-bar-legend">${legend}</div>`;
  host.hidden = false;
}




export function renderWebAvionicsVisuals(payload) {
  const s = payload && payload.state;
  if (!s) return;
  const fl = (payload && payload.flightTranslations) || state.flightTranslations || {};
  const t = (k, fb) => (fl && fl[k]) ? fl[k] : fb;
  const langKey = state.sectionLanguage || '';

  const rawHull = typeof s.HullHealth === 'number' && Number.isFinite(s.HullHealth) ? s.HullHealth : 0;
  const hullPct = s.HasHullTelemetry ? Math.min(100, Math.max(0, rawHull)) : 0;
  const fuelCap = Number(s.FuelMax) || 0;
  const fuelPct = fuelCap > 0 ? Math.min(100, Math.max(0, (Number(s.FuelMain) || 0) / fuelCap * 100)) : 0;
  const cargoCap = Number(s.CargoCapacity) || 0;
  const cargoUsed = Number(s.CargoUsed) || 0;
  const cargoPct = cargoCap > 0 ? Math.min(100, Math.max(0, cargoUsed / cargoCap * 100)) : 0;
  const modeTag = s.InSRV ? 'SRV' : (s.OnFoot ? 'FOOT' : 'SHIP');
  const fuelLbl = fuelCap > 0 ? `${(Number(s.FuelMain) || 0).toFixed(1)}/${fuelCap.toFixed(0)}t` : '---';
  const cargoLbl = cargoCap > 0 ? `${cargoUsed}/${cargoCap}t` : `${cargoUsed}t`;

  const vitalsSig = `${langKey}|${hullPct.toFixed(0)}|${!!s.ShieldsUp}|${fuelPct.toFixed(0)}|${cargoPct.toFixed(0)}|${modeTag}|${fuelLbl}|${cargoLbl}`;
  if (vitalsSig !== state.lastWebVitalsSig) {
    state.lastWebVitalsSig = vitalsSig;
    const svg = buildWebVitalsSvg(hullPct, !!s.ShieldsUp, fuelPct, cargoPct, modeTag, fuelLbl, cargoLbl, fl);
    const dashHost = document.getElementById('webDashVitals');
    const flightHost = document.getElementById('webFlightVitals');
    if (dashHost) dashHost.innerHTML = svg;
    if (flightHost) flightHost.innerHTML = svg;
  }

  const annHost = document.getElementById('webAnnunciatorGrid');
  if (annHost) {
    const tiles = [
      [t('annGear', 'GEAR'), !!s.LandingGearDown, 'active-ok'],
      [t('annCargo', 'CARGO'), !!s.CargoScoopDeployed, 'active-warn'],
      [t('annHardpoints', 'HARDPTS'), !!s.HardpointsDeployed, 'active-danger'],
      [t('annSilent', 'SILENT'), !!s.SilentRunning, 'active-danger'],
      [t('annFaOff', 'FA-OFF'), !!s.FlightAssistOff, 'active-warn'],
      [t('annNight', 'NIGHT'), !!s.NightVision, 'active-ok'],
      [t('annLights', 'LIGHTS'), !!s.LightsOn, 'active-ok'],
      [t('annScoop', 'SCOOP'), !!s.ScoopingFuel, 'active-ok'],
      [t('annMassLock', 'MASS LCK'), !!s.FsdMassLocked, 'active-warn'],
      [t('annOverheat', 'OVERHEAT'), !!s.OverHeating, 'active-danger']
    ];
    const annSig = `${langKey}|` + tiles.map(([lbl, on]) => `${lbl}:${on ? 1 : 0}`).join('|');
    if (state.renderSigs.get('annunciator') !== annSig) {
      state.renderSigs.set('annunciator', annSig);
      annHost.innerHTML = tiles.map(([lbl, on, cls]) => `<span class="annunciator-tile ${on ? cls : ''}">${escapeHtml(lbl)}</span>`).join('');
    }
  }

  const hsiHost = document.getElementById('webSurfaceHsi');
  if (hsiHost) {
    const hasHdg = s.HasLatLong && Number.isFinite(s.Heading);
    const normHdg = hasHdg ? (((Math.round(s.Heading) % 360) + 360) % 360) : -1;
    const cN = t('compassNorth', 'N'), cE = t('compassEast', 'E'), cS = t('compassSouth', 'S'), cW = t('compassWest', 'W');
    const hsiSig = `${langKey}|${normHdg}|${cN}|${cE}|${cS}|${cW}`;
    if (state.renderSigs.get('hsi') !== hsiSig) {
      state.renderSigs.set('hsi', hsiSig);
      const hdg = hasHdg ? normHdg : 0;
      const cx = 64, cy = 64, r = 52;
      let ticks = '';
      for (let deg = 0; deg < 360; deg += 30) {
        const rad = (deg - hdg - 90) * Math.PI / 180;
        const maj = deg % 90 === 0;
        const r1 = r - (maj ? 9 : 5);
        ticks += `<line x1="${(cx + r1 * Math.cos(rad)).toFixed(1)}" y1="${(cy + r1 * Math.sin(rad)).toFixed(1)}" x2="${(cx + r * Math.cos(rad)).toFixed(1)}" y2="${(cy + r * Math.sin(rad)).toFixed(1)}" stroke="${maj ? 'var(--hud-accent)' : 'rgba(138,150,168,0.5)'}" stroke-width="${maj ? 1.6 : 1}" />`;
        if (maj) {
          const card = deg === 0 ? cN : deg === 90 ? cE : deg === 180 ? cS : cW;
          ticks += `<text x="${(cx + (r - 16) * Math.cos(rad)).toFixed(1)}" y="${(cy + (r - 16) * Math.sin(rad) + 3.5).toFixed(1)}" text-anchor="middle" fill="${deg === 0 ? 'var(--hud-accent)' : 'var(--hud-text)'}" font-family="Consolas,monospace" font-size="9.5" font-weight="700">${escapeHtml(card)}</text>`;
        }
      }
      hsiHost.innerHTML = `<svg viewBox="0 0 128 128" width="128" height="128" style="display:block;">` +
        `<circle cx="${cx}" cy="${cy}" r="${r}" fill="#070A0F" stroke="var(--hud-accent)" stroke-opacity="0.55" stroke-width="1.4" />` +
        ticks +
        `<polygon points="${cx},${cy - r - 2} ${cx - 5},${cy - r + 5} ${cx + 5},${cy - r + 5}" fill="var(--hud-secondary)" />` +
        `<text x="${cx}" y="${cy + 4}" text-anchor="middle" fill="var(--hud-text)" font-family="Consolas,monospace" font-size="12" font-weight="900">${hasHdg ? String(normHdg).padStart(3, '0') + '°' : '---°'}</text>` +
        `</svg>`;
    }
  }

  const stripHost = document.getElementById('webRouteFlightStrip');
  if (stripHost) {
    const route = Array.isArray(s.NavRoute) ? s.NavRoute.slice(0, 14) : [];
    const stripSig = `${langKey}|` + route.map(r => `${r.Index}:${r.StarSystem || ''}:${r.StarClass}:${r.IsFuelStar}:${r.IsCurrentSystem}`).join('|');
    if (stripSig !== state.lastWebRouteStripSig) {
      state.lastWebRouteStripSig = stripSig;
      if (!route.length) {
        stripHost.hidden = true;
      } else {
        const starColor = c => {
          if (c === 'O' || c === 'B') return '#82C3FF';
          if (c === 'A') return '#E1F0FF';
          if (c === 'F') return '#FFF6BE';
          if (c === 'G') return '#FFD65C';
          if (c === 'K') return '#FF9A38';
          if (c === 'M') return '#FF5C40';
          if (c === 'N' || c === 'D') return '#00E5FF';
          return '#965F7D';
        };
        const fuelTip = t('routeFuelStar', 'Fuel star');
        const noFuelTip = t('routeNonScoopable', 'Non-scoopable');
        stripHost.innerHTML = route.map((wp, idx) => {
          const line = idx > 0 ? '<span class="route-node-line"></span>' : '';
          const cls = `route-node-dot${wp.IsFuelStar ? '' : ' non-scoop'}${wp.IsCurrentSystem ? ' current' : ''}`;
          return `<span class="route-node-wrap">${line}<span class="route-node-col" title="${escapeHtml(wp.StarSystem || '')} (${escapeHtml(wp.StarClass || '?')}) · ${escapeHtml(wp.IsFuelStar ? fuelTip : noFuelTip)}">` +
            `<span class="${cls}" style="background:${starColor(wp.StarClass)};">${escapeHtml(wp.StarClass || '?')}</span>` +
            `<span class="route-node-lbl">#${wp.Index}${wp.IsFuelStar ? '⛽' : ''}</span></span></span>`;
        }).join('');
        stripHost.hidden = false;
      }
    }
  }

  const bgsFacs = (Array.isArray(s.SystemFactions) ? s.SystemFactions : [])
    .filter(f => (f.InfluencePercent || 0) > 0)
    .sort((a, b) => (b.InfluencePercent || 0) - (a.InfluencePercent || 0))
    .slice(0, 6)
    .map(f => ({ label: f.Name, value: f.InfluencePercent }));
  renderWebSegmentedBar('webBgsStackedBar', bgsFacs, 100);

  const refinedList = s.MiningSession && Array.isArray(s.MiningSession.RefinedByMineral)
    ? s.MiningSession.RefinedByMineral : [];
  const miningSegs = refinedList
    .filter(m => (Number(m.Tons) || 0) > 0)
    .sort((a, b) => (Number(b.Tons) || 0) - (Number(a.Tons) || 0))
    .slice(0, 6)
    .map(m => ({ label: m.Mineral, value: Number(m.Tons) || 0 }));
  renderWebSegmentedBar('webMiningRefinedBar', miningSegs, null);

  const colRes = s.Colonisation && Array.isArray(s.Colonisation.Resources) ? s.Colonisation.Resources : [];
  if (colRes.length > 0) {
    const req = colRes.reduce((a, r) => a + Math.max(0, r.RequiredAmount || 0), 0);
    const prov = colRes.reduce((a, r) => a + Math.max(0, Math.min(r.ProvidedAmount || 0, r.RequiredAmount || 0)), 0);
    renderWebSegmentedBar('webColonisationBar', [{ label: t('colonisationDelivered', 'Delivered'), value: prov, color: 'var(--hud-ok)' }], Math.max(req, 1));
  } else {
    renderWebSegmentedBar('webColonisationBar', [], null);
  }

  const cargoSegs = (Array.isArray(s.CargoInventory) ? s.CargoInventory : [])
    .filter(c => (c.Count || 0) > 0)
    .sort((a, b) => (b.Count || 0) - (a.Count || 0))
    .slice(0, 6)
    .map(c => ({ label: c.DisplayName || c.Name, value: c.Count }));
  renderWebSegmentedBar('webCargoHoldBar', cargoSegs, cargoCap > 0 ? cargoCap : null);

  // Streaming Radio & COVAS AI Spectrum Equalizer Visualizers
  ensureWebVizBars('webRadioVizBars', 24);
  ensureWebVizBars('webAiVizBars', 18);
  const radioBox = document.getElementById('webRadioVisualizer');
  const radioBeacon = document.getElementById('webRadioVizBeacon');
  const radioSub = document.getElementById('webRadioVizSub');
  const rs = payload.radioStatus;
  if (radioBox && radioBeacon && radioSub) {
    const playing = !!(rs && (rs.IsPlaying || rs.isPlaying));
    const ducked = !!(rs && (rs.IsDucked || rs.isDucked));
    radioBox.classList.toggle('active', playing);
    radioBox.classList.toggle('ducked', playing && ducked);
    if (!playing) {
      radioBox.classList.remove('live-fft');
      const barsHost = document.getElementById('webRadioVizBars');
      if (barsHost) {
        for (let i = 0; i < barsHost.children.length; i++)
          barsHost.children[i].style.transform = '';
      }
    }
    radioBeacon.textContent = playing ? (ducked ? t('vizDucked', '● DUCKED') : t('vizOnAir', '● ON AIR')) : t('vizStandby', '● STANDBY');
    radioSub.textContent = playing ? (rs.NowPlaying || rs.nowPlaying || rs.StationName || rs.stationName || rs.StatusMessage || rs.statusMessage || '') : t('vizNoStream', 'No active stream');
  }
  const aiBeacon = document.getElementById('webAiVizBeacon');
  const aiSub = document.getElementById('webAiVizSub');
  const aiBox = document.getElementById('webAiVisualizer');
  if (aiBox && aiBeacon && aiSub && !aiBox.classList.contains('active')) {
    aiBeacon.textContent = t('vizStandby', '● STANDBY');
    aiSub.textContent = t('vizCovasReady', 'COVAS ready');
  }
}



export function renderWebExoRadar(exo) {
  const canvas = document.getElementById('webExoRadarCanvas');
  if (!canvas || !exo || document.hidden || canvas.offsetParent === null) return;
  const ctx = canvas.getContext('2d');
  if (!ctx) return;

  const dpr = Math.min(window.devicePixelRatio || 1, 3);
  const w = 144;
  const h = 144;
  const points = Array.isArray(exo.SamplePoints) ? exo.SamplePoints : [];
  const accentColor = state.lastThemeAccent || (getComputedStyle(document.documentElement).getPropertyValue('--hud-accent') || '#FF7100').trim() || '#FF7100';
  const sig = `${dpr}|${accentColor}|${exo.RequiredDistanceMeters ?? 500}|${Math.round(Number(exo.PlayerHeadingDegrees) || 0)}|` +
    points.map(p => p ? `${p.Index}:${Math.round(Number(p.RelativeX) || 0)},${Math.round(Number(p.RelativeY) || 0)}:${Math.round(Number(p.DistanceMeters) || 0)}` : '').join(';');
  if (state.renderSigs.get('exoRadar') === sig) return;
  state.renderSigs.set('exoRadar', sig);

  const backingW = Math.round(w * dpr);
  const backingH = Math.round(h * dpr);
  if (canvas.width !== backingW || canvas.height !== backingH) {
    canvas.width = backingW;
    canvas.height = backingH;
    canvas.style.width = `${w}px`;
    canvas.style.height = `${h}px`;
  }
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);

  const cx = w / 2;
  const cy = h / 2;
  const maxR = Math.min(cx, cy) - 10;
  ctx.clearRect(0, 0, w, h);

  const rawReq = Number(exo.RequiredDistanceMeters);
  const req = Math.max(50, Number.isFinite(rawReq) && rawReq > 0 ? rawReq : 500);
  let maxDist = req * 1.65;
  for (const p of points) {
    if (!p) continue;
    const dist = Number(p.DistanceMeters);
    const rx = Number(p.RelativeX);
    const ry = Number(p.RelativeY);
    const relDist = Number.isFinite(rx) && Number.isFinite(ry) ? Math.hypot(rx, ry) : 0;
    const pointExtent = Math.max(Number.isFinite(dist) ? dist : 0, relDist);
    if (pointExtent * 1.15 > maxDist) maxDist = pointExtent * 1.15;
  }
  const pxPerM = maxR / maxDist;
  const minCircleR = req * pxPerM;

  // Concentric range rings
  ctx.strokeStyle = 'rgba(255,255,255,0.12)';
  ctx.lineWidth = 1;
  ctx.setLineDash([3, 3]);
  for (const frac of [0.33, 0.66, 1.0]) {
    ctx.beginPath();
    ctx.arc(cx, cy, maxR * frac, 0, Math.PI * 2);
    ctx.stroke();
  }
  // Exact minimum CCR distance ring centered on player
  ctx.strokeStyle = 'rgba(255, 200, 80, 0.48)';
  ctx.lineWidth = 1.2;
  ctx.setLineDash([4, 3]);
  ctx.beginPath();
  ctx.arc(cx, cy, minCircleR, 0, Math.PI * 2);
  ctx.stroke();
  ctx.setLineDash([]);

  // Crosshairs
  ctx.strokeStyle = 'rgba(255,255,255,0.08)';
  ctx.beginPath();
  ctx.moveTo(cx - maxR, cy); ctx.lineTo(cx + maxR, cy);
  ctx.moveTo(cx, cy - maxR); ctx.lineTo(cx, cy + maxR);
  ctx.stroke();

  // Rotated compass N indicator (heading-up)
  const rawHeading = Number(exo.PlayerHeadingDegrees);
  const headingRad = ((Number.isFinite(rawHeading) ? rawHeading : 0) * Math.PI) / 180;
  const nx = cx - Math.sin(headingRad) * (maxR - 2);
  const ny = cy - Math.cos(headingRad) * (maxR - 2);
  ctx.fillStyle = accentColor;
  ctx.font = 'bold 9px Consolas, monospace';
  ctx.textAlign = 'center';
  ctx.textBaseline = 'middle';
  ctx.fillText('N', nx, ny);

  // Sample points & minimum genetic diversity circles
  for (let i = 0; i < points.length; i++) {
    const p = points[i];
    if (!p) continue;
    const rx = Number(p.RelativeX);
    const ry = Number(p.RelativeY);
    const dist = Number(p.DistanceMeters);
    const sx = cx + (Number.isFinite(rx) ? rx : 0) * pxPerM;
    const sy = cy - (Number.isFinite(ry) ? ry : 0) * pxPerM;
    const cleared = Number.isFinite(dist) && dist >= req;

    ctx.beginPath();
    ctx.arc(sx, sy, minCircleR, 0, Math.PI * 2);
    ctx.fillStyle = cleared ? 'rgba(66, 214, 116, 0.14)' : 'rgba(255, 76, 76, 0.18)';
    ctx.fill();
    ctx.strokeStyle = cleared ? '#42D674' : '#FF4C4C';
    ctx.lineWidth = 1.2;
    ctx.stroke();

    ctx.beginPath();
    ctx.arc(sx, sy, 3.5, 0, Math.PI * 2);
    ctx.fillStyle = cleared ? '#42D674' : '#FF4C4C';
    ctx.fill();

    const rawIdx = Number(p.Index);
    const idxLabel = `#${Number.isFinite(rawIdx) ? rawIdx : (i + 1)}`;
    ctx.fillStyle = '#E2E8F0';
    ctx.font = 'bold 9px Consolas, monospace';
    ctx.textAlign = 'left';
    ctx.textBaseline = 'bottom';
    ctx.fillText(idxLabel, sx + 5, sy - 4);
  }

  // Center player heading triangle (pointing UP)
  ctx.beginPath();
  ctx.moveTo(cx, cy - 6);
  ctx.lineTo(cx - 4.5, cy + 5);
  ctx.lineTo(cx + 4.5, cy + 5);
  ctx.closePath();
  ctx.fillStyle = '#FFFFFF';
  ctx.fill();
}

export function toggleWebSystemMap() {
  const body = document.getElementById('webSystemMapBody');
  const btn = document.getElementById('btnWebToggleSystemMap');
  if (!body || !btn) return;
  const isNowHidden = !body.hidden;
  body.hidden = isNowHidden;
  const curText = btn.textContent || '🗺 2D SYSTEM MAP  ▴';
  btn.textContent = /[▴▾]\s*$/.test(curText)
    ? curText.replace(/[▴▾]\s*$/, isNowHidden ? '▾' : '▴')
    : `${curText.trim()}  ${isNowHidden ? '▾' : '▴'}`;
}

export function renderWebSystemMap(mapData) {
  const sec = document.getElementById('webSystemMapSection');
  const svg = document.getElementById('webSystemMapSvg');
  if (!sec || !svg) return;

  const nodes = mapData && Array.isArray(mapData.nodes) ? mapData.nodes : [];
  if (nodes.length === 0) {
    sec.hidden = true;
    state.lastWebSystemMapSig = '';
    return;
  }

  sec.hidden = false;
  const sig = `${mapData.width}x${mapData.height}|s${(mapData.spineLines || []).length}|b${(mapData.brackets || []).length}|m${(mapData.moonBrackets || []).length}|` +
    nodes.map(n => `${n.x},${n.y},${n.radiusPx}:${n.bodyName || ''}:${n.shortLabel || ''}:${n.bodyType || ''}:${n.starType || ''}:${n.fillHex}:${n.strokeHex}:${n.atmosphereHaloHex || ''}:${n.isStar ? 1 : 0}:${n.isRootStar ? 1 : 0}:${n.isBarycentre ? 1 : 0}:${n.isAsteroidBelt ? 1 : 0}:${n.isEarthLike ? 1 : 0}:${n.isHighGravity ? 1 : 0}:${n.hasRings ? 1 : 0}:${n.stationCount || 0}:${n.stationsSummary || ''}:${n.hasBioHalo ? 1 : 0}:${n.isSpanshOnly ? 1 : 0}:${n.parentIndex ?? -1}`).join('|');
  if (sig === state.lastWebSystemMapSig) return;
  state.lastWebSystemMapSig = sig;

  const ns = "http://www.w3.org/2000/svg";
  svg.setAttribute('width', String(mapData.width || 420));
  svg.setAttribute('height', String(mapData.height || 150));
  svg.replaceChildren();

  const makeEl = (tag, attrs) => {
    const el = document.createElementNS(ns, tag);
    for (const [k, v] of Object.entries(attrs)) el.setAttribute(k, String(v));
    return el;
  };

  const defs = makeEl('defs', {});
  svg.appendChild(defs);

  // 1. Left-hand orthogonal stellar barycentre tree bus
  const spineLines = Array.isArray(mapData.spineLines) ? mapData.spineLines : [];
  for (const sl of spineLines) {
    svg.appendChild(makeEl('line', {
      x1: sl.x1, y1: sl.y1, x2: sl.x2, y2: sl.y2,
      stroke: 'rgba(226,232,240,0.58)', 'stroke-width': 1.4
    }));
  }

  // 2. Connect main horizontal bodies per star/barycentre band,
  //    and primary moons edge-to-edge along each vertical moon column
  const lastHorizByBand = new Map();
  const lastMoonByParent = new Map();
  for (let i = 0; i < nodes.length; i++) {
    const n = nodes[i];
    const band = n.starBandIndex ?? 0;
    const indent = n.indentLevel ?? 0;
    if (n.isRootStar || n.isBarycentre) {
      lastHorizByBand.set(band, n);
    } else if (indent === 0) {
      const prev = lastHorizByBand.get(band);
      if (prev) {
        const prevPad = prev.isStar ? 4 : (prev.isAsteroidBelt ? -3 : 0);
        const curPad = n.isStar ? 4 : (n.isAsteroidBelt ? -3 : 0);
        svg.appendChild(makeEl('line', {
          x1: prev.x + prev.radiusPx + prevPad, y1: prev.y,
          x2: n.x - n.radiusPx - curPad, y2: n.y,
          stroke: 'rgba(255,255,255,0.22)', 'stroke-width': 1.2
        }));
      }
      lastHorizByBand.set(band, n);
      lastMoonByParent.set(i, n);
    } else if (n.parentIndex >= 0 && nodes[n.parentIndex]) {
      const p = nodes[n.parentIndex];
      if (Math.abs(n.x - p.x) < 1) {
        const prevInCol = lastMoonByParent.get(n.parentIndex) || p;
        svg.appendChild(makeEl('line', {
          x1: prevInCol.x, y1: prevInCol.y + prevInCol.radiusPx, x2: n.x, y2: n.y - n.radiusPx,
          stroke: 'rgba(255,255,255,0.22)', 'stroke-width': 1.1
        }));
        lastMoonByParent.set(n.parentIndex, n);
      } else if (Math.abs(n.y - p.y) < 1) {
        svg.appendChild(makeEl('line', {
          x1: p.x + p.radiusPx, y1: p.y, x2: n.x - n.radiusPx, y2: n.y,
          stroke: 'rgba(255,255,255,0.22)', 'stroke-width': 1.1
        }));
        lastMoonByParent.set(n.parentIndex, n);
      } else {
        const prevSub = lastMoonByParent.get(n.parentIndex) || p;
        svg.appendChild(makeEl('line', {
          x1: n.x, y1: prevSub.y + prevSub.radiusPx, x2: n.x, y2: n.y - n.radiusPx,
          stroke: 'rgba(255,255,255,0.22)', 'stroke-width': 1.1
        }));
        lastMoonByParent.set(n.parentIndex, n);
      }
    }
  }

  // 3. Binary pair top brackets
  const brackets = Array.isArray(mapData.brackets) ? mapData.brackets : [];
  for (const br of brackets) {
    svg.appendChild(makeEl('polyline', {
      points: `${br.x1},${br.anchorY1} ${br.x1},${br.topY} ${br.x2},${br.topY} ${br.x2},${br.anchorY2}`,
      fill: 'none', stroke: 'rgba(255, 195, 75, 0.72)', 'stroke-width': 1.3
    }));
  }

  // 3b. Binary moon left-side vertical brackets
  const moonBrackets = Array.isArray(mapData.moonBrackets) ? mapData.moonBrackets : [];
  for (const mb of moonBrackets) {
    svg.appendChild(makeEl('polyline', {
      points: `${mb.anchorX1},${mb.y1} ${mb.leftX},${mb.y1} ${mb.leftX},${mb.y2} ${mb.anchorX2},${mb.y2}`,
      fill: 'none', stroke: 'rgba(255, 195, 75, 0.72)', 'stroke-width': 1.25
    }));
  }

  // 4. Nodes (Barycentres ×, Asteroid Belts, Stars, Planets, Moons, Sub-moons, and Station badges)
  nodes.forEach((n, idx) => {
    const isInteractive = !n.isBarycentre && !n.isAsteroidBelt;
    const g = makeEl('g', {
      opacity: n.isSpanshOnly ? '0.52' : '1',
      ...(isInteractive ? { style: 'cursor:pointer;', tabindex: '0', role: 'button', 'aria-label': `${n.bodyName || n.shortLabel || ''}` } : {})
    });

    if (n.isBarycentre) {
      const arm = 5.5;
      g.appendChild(makeEl('line', {
        x1: n.x - arm, y1: n.y - arm, x2: n.x + arm, y2: n.y + arm,
        stroke: '#F1F5F9', 'stroke-width': 1.8
      }));
      g.appendChild(makeEl('line', {
        x1: n.x - arm, y1: n.y + arm, x2: n.x + arm, y2: n.y - arm,
        stroke: '#F1F5F9', 'stroke-width': 1.8
      }));
      const tip = makeEl('title', {});
      tip.textContent = `${n.bodyName || n.shortLabel || 'Barycentre'}`;
      g.appendChild(tip);
      svg.appendChild(g);
      return;
    }

    if (n.isAsteroidBelt) {
      const rocks = [
        [-2.0, -13.0, 1.8, 0.6],
        [ 1.2,  -9.0, 2.3, 0.85],
        [-1.5,  -5.0, 1.9, 0.85],
        [ 2.2,  -1.5, 2.6, 0.9],
        [-1.0,   2.5, 2.2, 0.85],
        [ 1.8,   6.5, 2.4, 0.85],
        [-1.4,  10.0, 1.9, 0.65],
        [ 0.8,  13.2, 1.6, 0.55]
      ];
      for (const [dx, dy, r, op] of rocks) {
        g.appendChild(makeEl('circle', {
          cx: n.x + dx, cy: n.y + dy, r: r,
          fill: '#CBD5E1', opacity: String(op)
        }));
      }
      const tip = makeEl('title', {});
      tip.textContent = `${n.bodyName || n.shortLabel || 'Asteroid Belt'} (${n.bodyType || 'Asteroid Belt'})`;
      g.appendChild(tip);
      svg.appendChild(g);
      return;
    }

    let fillAttr = n.fillHex;
    if (n.isStar) {
      const glowId = `starGlow_${idx}`;
      const glowGrad = makeEl('radialGradient', { id: glowId });
      glowGrad.appendChild(makeEl('stop', { offset: '30%', 'stop-color': n.fillHex, 'stop-opacity': '0.65' }));
      glowGrad.appendChild(makeEl('stop', { offset: '70%', 'stop-color': n.fillHex, 'stop-opacity': '0.2' }));
      glowGrad.appendChild(makeEl('stop', { offset: '100%', 'stop-color': n.fillHex, 'stop-opacity': '0' }));
      defs.appendChild(glowGrad);
      g.appendChild(makeEl('circle', {
        cx: n.x, cy: n.y, r: n.radiusPx * 1.48,
        fill: `url(#${glowId})`
      }));

      if ((n.fillHex || '').toUpperCase() !== '#0B0E17') {
        const discId = `starDisc_${idx}`;
        const discGrad = makeEl('radialGradient', { id: discId, cx: '38%', cy: '38%', r: '62%' });
        const starTypeUpper = (n.starType || '').toUpperCase();
        const isBrownDwarf = starTypeUpper === 'L' || starTypeUpper === 'T' || starTypeUpper === 'Y';
        discGrad.appendChild(makeEl('stop', { offset: '0%', 'stop-color': isBrownDwarf ? '#D966A8' : '#FFFFFF' }));
        discGrad.appendChild(makeEl('stop', { offset: '55%', 'stop-color': n.fillHex }));
        discGrad.appendChild(makeEl('stop', { offset: '100%', 'stop-color': n.fillHex, 'stop-opacity': '0.78' }));
        defs.appendChild(discGrad);
        fillAttr = `url(#${discId})`;
      }
    } else if (n.isEarthLike) {
      const elwId = `elwDisc_${idx}`;
      const elwGrad = makeEl('linearGradient', { id: elwId, x1: '10%', y1: '10%', x2: '90%', y2: '90%' });
      elwGrad.appendChild(makeEl('stop', { offset: '0%', 'stop-color': '#EBF5FF' }));
      elwGrad.appendChild(makeEl('stop', { offset: '25%', 'stop-color': '#1E6BD6' }));
      elwGrad.appendChild(makeEl('stop', { offset: '58%', 'stop-color': '#388E3C' }));
      elwGrad.appendChild(makeEl('stop', { offset: '82%', 'stop-color': '#185AB4' }));
      elwGrad.appendChild(makeEl('stop', { offset: '100%', 'stop-color': '#786948' }));
      defs.appendChild(elwGrad);
      fillAttr = `url(#${elwId})`;
    }

    if (n.atmosphereHaloHex) {
      g.appendChild(makeEl('circle', {
        cx: n.x, cy: n.y, r: n.radiusPx + 3.2,
        fill: 'none', stroke: n.atmosphereHaloHex, 'stroke-width': 2.0, opacity: '0.55'
      }));
    }
    if (n.hasBioHalo) {
      g.appendChild(makeEl('circle', {
        cx: n.x, cy: n.y, r: n.radiusPx + 5.5,
        fill: 'none', stroke: '#42D674', 'stroke-width': 1.5, 'stroke-dasharray': '3 2'
      }));
    }
    g.appendChild(makeEl('circle', {
      cx: n.x, cy: n.y, r: n.radiusPx,
      fill: fillAttr, stroke: n.strokeHex, 'stroke-width': n.isStar ? 1 : (n.isHighGravity ? 2 : 1.2)
    }));
    if (n.hasRings) {
      g.appendChild(makeEl('ellipse', {
        cx: n.x, cy: n.y, rx: n.radiusPx * 1.68, ry: n.radiusPx * 0.48,
        fill: 'none', stroke: 'rgba(238,222,184,0.92)', 'stroke-width': n.isStar ? 2.6 : 2.1,
        transform: `rotate(-18 ${n.x} ${n.y})`
      }));
      g.appendChild(makeEl('ellipse', {
        cx: n.x, cy: n.y, rx: n.radiusPx * 1.34, ry: n.radiusPx * 0.36,
        fill: 'none', stroke: 'rgba(200,182,145,0.6)', 'stroke-width': 1.2,
        transform: `rotate(-18 ${n.x} ${n.y})`
      }));
    }
    if ((n.stationCount || 0) > 0) {
      const bx = n.x + n.radiusPx * 0.78 + 4.5;
      const by = n.y - n.radiusPx * 0.78 - 3.5;
      const hr = 5.4;
      const hexPts = [];
      for (let hi = 0; hi < 6; hi++) {
        const ang = (hi * 60 - 30) * Math.PI / 180.0;
        hexPts.push(`${(bx + hr * Math.cos(ang)).toFixed(1)},${(by + hr * Math.sin(ang)).toFixed(1)}`);
      }
      g.appendChild(makeEl('polygon', {
        points: hexPts.join(' '),
        fill: '#0F172A', stroke: '#FBBF24', 'stroke-width': 1.4
      }));
      g.appendChild(makeEl('circle', {
        cx: bx, cy: by, r: 1.8,
        fill: '#FEF08A'
      }));
    }

    const tip = makeEl('title', {});
    const stInfo = n.stationsSummary ? ` — ⬡ ${n.stationsSummary}` : '';
    tip.textContent = `${n.bodyName || n.shortLabel || ''} (${n.bodyType || ''})${stInfo}`;
    g.appendChild(tip);

    // Invisible 38px+ touch target around interactive celestial nodes
    g.appendChild(makeEl('circle', {
      cx: n.x, cy: n.y, r: Math.max(19, (Number(n.radiusPx) || 6) + 4),
      fill: 'transparent'
    }));

    const activateNode = () => {
      const tbody = document.getElementById('explorationBodiesTableBody');
      if (!tbody) return;
      const rows = [...tbody.querySelectorAll('tr')].filter(r => r.children.length > 1);
      const targetFull = (n.bodyName || '').trim().toLowerCase();
      const targetShort = (n.shortLabel || '').trim().toLowerCase();
      const cleanCell = r => (r.children[0]?.textContent || '').replace(/^[└─\s]+/, '').trim().toLowerCase();
      const matchTr = (targetFull && rows.find(r => cleanCell(r) === targetFull))
        || (targetShort && rows.find(r => cleanCell(r) === targetShort))
        || (targetFull && rows.find(r => {
          const c = cleanCell(r);
          return c.endsWith(' ' + targetFull) || targetFull.endsWith(' ' + c);
        }));
      if (matchTr) {
        openWebRowDetailFromTr(matchTr);
      }
    };
    g.addEventListener('click', activateNode);
    g.addEventListener('keydown', e => {
      if (e.key === 'Enter' || e.key === ' ') {
        e.preventDefault();
        activateNode();
      }
    });

    svg.appendChild(g);
  });
}

