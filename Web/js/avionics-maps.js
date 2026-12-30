// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/js/avionics-maps.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: SVG avionics gauges, 2D system orrery map, exobiology radar, and surface bearing bookmarks.
// -----------------------------------------------------------------------------

import { state } from './state.js';
import { ensureWebVizBars, escapeHtml, fetchWithTimeout, formatText, postWebJson, showToast } from './utils.js';
import { openWebRowDetailFromTr } from './detail-popup.js';
import { setSubTabBadge } from './subtabs.js';

function isElementInActiveView(el) {
  if (!el || document.hidden) return false;
  if (el.closest('[hidden]')) return false;
  const tabView = el.closest('.tab-view');
  if (tabView && !tabView.classList.contains('active')) return false;
  const modSec = el.closest('.module-section');
  if (modSec && !modSec.classList.contains('active')) return false;
  if (!tabView && !modSec && el.offsetParent === null) return false;
  return true;
}

export function updateWebSurfaceGuidance(stateArg) {
  const s = stateArg || (state.lastPayload && state.lastPayload.state);
  const guideEl = document.getElementById('webSurfaceGuidance');
  const tapeEl = document.getElementById('webSurfaceCompassTape');
  if (!guideEl) return;

  const rawLat = document.getElementById('webTargetLat')?.value || '';
  const rawLon = document.getElementById('webTargetLon')?.value || '';
  const surfSig = `${state.sectionLanguage || ''}|${rawLat}|${rawLon}|${s?.HasLatLong ? 1 : 0}|${s?.Latitude ?? ''}|${s?.Longitude ?? ''}|${s?.PlanetRadius ?? ''}|${s?.Heading ?? ''}`;
  if (state.renderSigs.get('webSurfaceGuidance') === surfSig) return;
  state.renderSigs.set('webSurfaceGuidance', surfSig);

  const tLat = parseFloat(rawLat.replace(',', '.'));
  const tLon = parseFloat(rawLon.replace(',', '.'));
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


let _surfaceSyncTimer = null;
let _surfaceTargetLocalLockUntil = 0;

if (typeof window !== 'undefined') {
  window.addEventListener('pagehide', () => {
    if (_surfaceSyncTimer) {
      clearTimeout(_surfaceSyncTimer);
      _surfaceSyncTimer = null;
    }
  });
}

async function syncWebSurfaceTargetNow(lat, lon) {
  if (_surfaceSyncTimer) {
    clearTimeout(_surfaceSyncTimer);
    _surfaceSyncTimer = null;
  }
  if (!Number.isFinite(lat) || lat < -90 || lat > 90 || !Number.isFinite(lon) || lon < -180 || lon > 180)
    return;
  _surfaceTargetLocalLockUntil = Date.now() + 1500;
  try { await postWebJson('/api/surface/target', { latitude: lat, longitude: lon }); } catch { }
}

function scheduleWebSurfaceTargetSync() {
  if (_surfaceSyncTimer) clearTimeout(_surfaceSyncTimer);
  _surfaceTargetLocalLockUntil = Date.now() + 1200;
  _surfaceSyncTimer = setTimeout(async () => {
    const latRaw = (document.getElementById('webTargetLat')?.value || '').trim().replace(',', '.');
    const lonRaw = (document.getElementById('webTargetLon')?.value || '').trim().replace(',', '.');
    if (!latRaw && !lonRaw) {
      _surfaceTargetLocalLockUntil = Date.now() + 1000;
      try { await postWebJson('/api/surface/target', { clear: true }); } catch {}
      return;
    }
    const lat = parseFloat(latRaw);
    const lon = parseFloat(lonRaw);
    if (Number.isFinite(lat) && lat >= -90 && lat <= 90 && Number.isFinite(lon) && lon >= -180 && lon <= 180) {
      _surfaceTargetLocalLockUntil = Date.now() + 1000;
      try { await postWebJson('/api/surface/target', { latitude: lat, longitude: lon }); } catch {}
    }
  }, 350);
}

export async function clearWebSurfaceTarget() {
  if (_surfaceSyncTimer) {
    clearTimeout(_surfaceSyncTimer);
    _surfaceSyncTimer = null;
  }
  const latEl = document.getElementById('webTargetLat');
  const lonEl = document.getElementById('webTargetLon');
  if (latEl) latEl.value = '';
  if (lonEl) lonEl.value = '';
  _surfaceTargetLocalLockUntil = Date.now() + 1200;
  await postWebJson('/api/surface/target', { clear: true });
  updateWebSurfaceGuidance();
}

export async function updateWebSurfaceOptions() {
  const voiceGuidance = !!document.getElementById('webSurfaceVoiceToggle')?.checked;
  const glideAudio = !!document.getElementById('webGlideAudioToggle')?.checked;
  try {
    await postWebJson('/api/surface/options', { voiceGuidance, glideAudio });
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

export function renderWebPlanetaryNav(payload) {
  const nav = payload?.planetaryNav;
  if (!nav) return;

  const latEl = document.getElementById('webTargetLat');
  const lonEl = document.getElementById('webTargetLon');
  const hasTarget = Boolean(nav.HasTarget ?? nav.hasTarget);
  const tLat = nav.TargetLatitude ?? nav.targetLatitude;
  const tLon = nav.TargetLongitude ?? nav.targetLongitude;

  if (latEl && lonEl && Date.now() >= _surfaceTargetLocalLockUntil && document.activeElement !== latEl && document.activeElement !== lonEl) {
    if (hasTarget && Number.isFinite(tLat) && Number.isFinite(tLon)) {
      const sLat = Number(tLat).toFixed(4);
      const sLon = Number(tLon).toFixed(4);
      if (latEl.value !== sLat) latEl.value = sLat;
      if (lonEl.value !== sLon) lonEl.value = sLon;
    } else if (!hasTarget && (latEl.value || lonEl.value)) {
      latEl.value = '';
      lonEl.value = '';
    }
  }

  const vChk = document.getElementById('webSurfaceVoiceToggle');
  if (vChk) vChk.checked = Boolean(nav.VoiceGuidanceEnabled ?? nav.voiceGuidanceEnabled);
  const gChk = document.getElementById('webGlideAudioToggle');
  if (gChk) gChk.checked = Boolean(nav.GlideAudioEnabled ?? nav.glideAudioEnabled);

  const badge = document.getElementById('webGlideStatusBadge');
  const metrics = document.getElementById('webGlideMetrics');
  const fill = document.getElementById('webGlideAngleFill');
  const gStatus = String(nav.GlideStatus ?? nav.glideStatus ?? 'off');
  const gAdvice = String(nav.GlideAdvice ?? nav.glideAdvice ?? 'Standby');
  const vs = Number(nav.VerticalSpeedMps ?? nav.verticalSpeedMps ?? 0);
  const fpa = Number(nav.FlightPathAngleDeg ?? nav.flightPathAngleDeg ?? 0);
  const reqA = nav.RequiredGlideAngleDeg ?? nav.requiredGlideAngleDeg;

  if (badge) {
    badge.textContent = gAdvice;
    badge.style.color = (gStatus === 'steep' || gStatus === 'sink-rate')
      ? 'var(--hud-danger)'
      : gStatus === 'shallow'
        ? 'var(--hud-accent)'
        : (gStatus === 'optimal' || gStatus === 'glide-active')
          ? 'var(--hud-ok)'
          : 'var(--hud-secondary)';
  }
  if (metrics) {
    metrics.textContent = `V/S ${Math.round(vs)} m/s · FPA ${fpa.toFixed(1)}°` + (typeof reqA === 'number' ? ` · Req ${reqA.toFixed(1)}°` : '');
  }
  if (fill) {
    const pct = Math.max(0, Math.min(100, (fpa / 90) * 100));
    fill.style.width = `${pct.toFixed(1)}%`;
  }
}

export function initAvionicsListeners() {

document.getElementById('webTargetLat')?.addEventListener('input', () => { updateWebSurfaceGuidance(); scheduleWebSurfaceTargetSync(); });
document.getElementById('webTargetLon')?.addEventListener('input', () => { updateWebSurfaceGuidance(); scheduleWebSurfaceTargetSync(); });

const routeCanvas = document.getElementById('webRouteStarMapCanvas');
if (routeCanvas) {
  let dragPt = null;
  routeCanvas.addEventListener('pointerdown', e => {
    dragPt = { x: e.clientX, y: e.clientY };
    routeCanvas.setPointerCapture?.(e.pointerId);
  });
  routeCanvas.addEventListener('pointermove', e => {
    if (!dragPt) return;
    state.routeMapYaw += (e.clientX - dragPt.x) * 0.012;
    state.routeMapPitch = Math.max(-1.35, Math.min(1.35, state.routeMapPitch + (e.clientY - dragPt.y) * 0.012));
    dragPt = { x: e.clientX, y: e.clientY };
    renderWebRouteStarMap(state.lastPayload);
  });
  const endDrag = () => { dragPt = null; };
  routeCanvas.addEventListener('pointerup', endDrag);
  routeCanvas.addEventListener('pointercancel', endDrag);
}

let _avionicsResizeRaf = 0;
window.addEventListener('resize', () => {
  if (_avionicsResizeRaf) return;
  _avionicsResizeRaf = requestAnimationFrame(() => {
    _avionicsResizeRaf = 0;
    if (state.lastPayload) {
      renderWebRouteStarMap(state.lastPayload);
      renderWebExoRadar(state.lastPayload);
    }
    redrawWebGalaxyHeatmap();
  });
});

loadWebSurfaceSites();

}

async function loadWebSurfaceSites() {
  try {
    const resp = await fetchWithTimeout('/api/surface/tactical-sites', {}, 15000);
    if (resp.status === 401) { location.replace('/login'); return; }
    if (!resp.ok) return;
    const data = await resp.json();
    const sites = Array.isArray(data.sites) ? data.sites : [];
    state.surfaceSites = sites;
    const sel = document.getElementById('webSurfaceSiteSelect');
    if (sel && sites.length > 0) {
      sel.replaceChildren();
      for (const s of sites) {
        const opt = document.createElement('option');
        opt.value = s.id;
        opt.textContent = s.name;
        sel.appendChild(opt);
      }
      state.surfaceSiteSelectedId = data.recommendedId || sites[0].id;
      sel.value = state.surfaceSiteSelectedId;
    }
    renderWebSurfaceSiteMap();
  } catch { /* offline */ }
}

export function selectWebSurfaceSite(siteId) {
  state.surfaceSiteSelectedId = siteId || '';
  state.surfaceSiteDoneNodes = new Set();
  renderWebSurfaceSiteMap();
}

export function resetWebSurfaceSiteChecklist() {
  state.surfaceSiteDoneNodes = new Set();
  renderWebSurfaceSiteMap();
}

function renderWebSurfaceSiteMap() {
  const svg = document.getElementById('webSurfaceSiteSvg');
  const sumEl = document.getElementById('webSurfaceSiteSummary');
  const chkEl = document.getElementById('webSurfaceSiteChecklist');
  if (!svg) return;
  const site = (state.surfaceSites || []).find(s => s.id === state.surfaceSiteSelectedId) || (state.surfaceSites || [])[0];
  if (!site) return;
  if (sumEl) sumEl.textContent = site.summary || '';
  if (chkEl) chkEl.textContent = Array.isArray(site.checklistSteps) ? site.checklistSteps.join('\n') : '';

  const ns = 'http://www.w3.org/2000/svg';
  svg.replaceChildren();
  const rect = document.createElementNS(ns, 'rect');
  rect.setAttribute('x', '10'); rect.setAttribute('y', '10');
  rect.setAttribute('width', '340'); rect.setAttribute('height', '170');
  rect.setAttribute('rx', '6'); rect.setAttribute('fill', 'none');
  rect.setAttribute('stroke', 'rgba(255,255,255,0.14)');
  svg.appendChild(rect);

  const kindColor = k => ({
    pylon: '#38BDF8',
    obelisk: '#A855F7',
    relic: '#FACC15',
    terminal: '#FFFFFF',
    'building-pwr': '#F97316',
    'building-cmd': '#EF4444',
    'building-sec': '#EAB308',
    'building-loot': '#2DD4BF'
  }[k] || '#38BDF8');

  for (const node of (site.nodes || [])) {
    const nx = Number(node.x);
    const ny = Number(node.y);
    const px = 20 + ((Number.isFinite(nx) ? nx : 50) / 100) * 320;
    const py = 20 + ((Number.isFinite(ny) ? ny : 50) / 100) * 150;
    const done = state.surfaceSiteDoneNodes.has(node.id);
    const col = done ? '#22C55E' : kindColor(node.kind);

    const g = document.createElementNS(ns, 'g');
    g.setAttribute('cursor', 'pointer');
    const box = document.createElementNS(ns, 'rect');
    box.setAttribute('x', String(px - 22));
    box.setAttribute('y', String(py - 12));
    box.setAttribute('width', '44');
    box.setAttribute('height', '24');
    box.setAttribute('rx', node.kind === 'pylon' || node.kind === 'terminal' ? '12' : '4');
    box.setAttribute('fill', '#080B10');
    box.setAttribute('stroke', col);
    box.setAttribute('stroke-width', done ? '2.2' : '1.4');
    g.appendChild(box);

    const txt = document.createElementNS(ns, 'text');
    txt.setAttribute('x', String(px));
    txt.setAttribute('y', String(py + 4));
    txt.setAttribute('text-anchor', 'middle');
    txt.setAttribute('fill', done ? '#22C55E' : '#F1F5F9');
    txt.setAttribute('font-size', '10');
    txt.setAttribute('font-family', 'Consolas, monospace');
    txt.setAttribute('font-weight', 'bold');
    txt.textContent = done ? `✓ ${node.label}` : node.label;
    g.appendChild(txt);

    const tip = document.createElementNS(ns, 'title');
    tip.textContent = node.details || node.label;
    g.appendChild(tip);

    const hit = document.createElementNS(ns, 'circle');
    hit.setAttribute('cx', String(px));
    hit.setAttribute('cy', String(py));
    hit.setAttribute('r', '20');
    hit.setAttribute('fill', 'transparent');
    g.appendChild(hit);

    g.addEventListener('click', () => {
      if (state.surfaceSiteDoneNodes.has(node.id)) state.surfaceSiteDoneNodes.delete(node.id);
      else state.surfaceSiteDoneNodes.add(node.id);
      renderWebSurfaceSiteMap();
    });
    svg.appendChild(g);
  }
}

export function controlWebRouteStarMap(action) {
  if (action === 'route-map-mode') {
    state.routeMapSource = state.routeMapSource === 'spansh' ? 'nav' : 'spansh';
    const btn = document.getElementById('btnWebRouteMapMode');
    const fl = state.flightTranslations || {};
    if (btn) btn.textContent = state.routeMapSource === 'spansh' ? (fl.routeMapSourceSpansh || '🧭 Spansh') : (fl.routeMapSourceNav || '🛰 NavRoute');
  } else if (action === 'route-map-zoom-in') {
    state.routeMapZoom = Math.min(3.5, state.routeMapZoom * 1.25);
  } else if (action === 'route-map-zoom-out') {
    state.routeMapZoom = Math.max(0.5, state.routeMapZoom / 1.25);
  } else if (action === 'route-map-reset') {
    state.routeMapYaw = 0.55;
    state.routeMapPitch = 0.35;
    state.routeMapZoom = 1.0;
  }
  renderWebRouteStarMap(state.lastPayload);
}

export function renderWebRouteStarMap(payload) {
  const canvas = document.getElementById('webRouteStarMapCanvas');
  const metaEl = document.getElementById('webRouteStarMapMeta');
  if (!payload || !payload.state || !isElementInActiveView(canvas)) return;
  const ctx = canvas.getContext('2d');
  if (!ctx) return;

  const dpr = Math.min(2, window.devicePixelRatio || 1);
  const w = canvas.clientWidth || 560;
  const h = canvas.clientHeight || 260;
  const targetW = Math.max(1, Math.round(w * dpr));
  const targetH = Math.max(1, Math.round(h * dpr));
  if (canvas.width !== targetW || canvas.height !== targetH) {
    canvas.width = targetW;
    canvas.height = targetH;
  }

  const s = payload.state;
  const navRoute = Array.isArray(s.NavRoute) ? s.NavRoute : [];
  const spanshRoute = Array.isArray(payload.activeSpanshRoute) ? payload.activeSpanshRoute : [];
  const trail = Array.isArray(s.RecentVisitedSystems) ? s.RecentVisitedSystems : [];
  const dssa = Array.isArray(s.NearestDssaCarriers) ? s.NearestDssaCarriers.slice(0, 5) : [];

  const points = [];
  const routePts = [];
  const trailPts = [];
  let dryStreak = 0;
  let maxDryStreak = 0;

  if (state.routeMapSource === 'spansh') {
    for (const wp of spanshRoute) {
      const wx = wp.X ?? wp.x;
      const wy = wp.Y ?? wp.y;
      const wz = wp.Z ?? wp.z;
      if (!Number.isFinite(wx) || !Number.isFinite(wy) || !Number.isFinite(wz)) continue;
      const wName = String(wp.SystemName ?? wp.systemName ?? '').toLowerCase();
      const pt = { x: wx, y: wy, z: wz, kind: (wp.IsNeutron ?? wp.isNeutron) ? 'neutron' : 'other', cur: wName !== '' && wName === (s.CurrentSystem || '').toLowerCase() };
      routePts.push(pt);
      points.push(pt);
    }
  } else {
    for (const wp of navRoute) {
      if (!Number.isFinite(wp.X) || !Number.isFinite(wp.Y) || !Number.isFinite(wp.Z)) continue;
      const isNeutron = String(wp.StarClass || '').toUpperCase() === 'N';
      const kind = isNeutron ? 'neutron' : wp.IsFuelStar ? 'scoop' : 'dry';
      if (!isNeutron && !wp.IsFuelStar) {
        dryStreak++;
        if (dryStreak > maxDryStreak) maxDryStreak = dryStreak;
      } else {
        dryStreak = 0;
      }
      const pt = { x: wp.X, y: wp.Y, z: wp.Z, kind, cur: !!wp.IsCurrentSystem };
      routePts.push(pt);
      points.push(pt);
    }
  }

  for (const v of trail) {
    if (!Number.isFinite(v.X) || !Number.isFinite(v.Y) || !Number.isFinite(v.Z)) continue;
    const pt = { x: v.X, y: v.Y, z: v.Z, kind: 'trail', cur: false };
    trailPts.push(pt);
    points.push(pt);
  }
  for (const d of dssa) {
    if (!Number.isFinite(d.X) || !Number.isFinite(d.Y) || !Number.isFinite(d.Z)) continue;
    points.push({ x: d.X, y: d.Y, z: d.Z, kind: 'dssa', cur: false });
  }

  const coordsSig = points.map(p => `${p.x.toFixed(1)},${p.y.toFixed(1)},${p.z.toFixed(1)}:${p.kind}:${p.cur ? 1 : 0}`).join('|');
  const mapSig = `${state.routeMapSource}|${state.routeMapYaw.toFixed(3)}|${state.routeMapPitch.toFixed(3)}|${state.routeMapZoom.toFixed(2)}|${targetW}x${targetH}|${coordsSig}`;
  if (state.renderSigs.get('webRouteStarMapCanvas') === mapSig) return;
  state.renderSigs.set('webRouteStarMapCanvas', mapSig);

  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  ctx.clearRect(0, 0, w, h);
  if (points.length === 0) {
    if (metaEl) metaEl.textContent = '';
    ctx.fillStyle = '#94A3B8';
    ctx.font = '12px Segoe UI, sans-serif';
    ctx.textAlign = 'center';
    ctx.fillText(state.flightTranslations?.routeMapNoCoords || 'No 3D star coordinates yet', w / 2, h / 2);
    return;
  }

  if (metaEl) {
    const fl = state.flightTranslations || {};
    const src = state.routeMapSource === 'spansh' ? 'Spansh' : 'NavRoute';
    const warn = maxDryStreak >= 2 ? formatText(fl.routeMapNoScoopWarnFmt || '  ·  ⚠ {0}× No-Scoop', maxDryStreak) : '';
    metaEl.textContent = formatText(fl.routeMapMetaFmt || '{0}: {1} · Trail: {2} · DSSA: {3}', src, routePts.length, trailPts.length, dssa.length) + warn;
  }

  let minX = Infinity, maxX = -Infinity, minY = Infinity, maxY = -Infinity, minZ = Infinity, maxZ = -Infinity;
  for (const p of points) {
    if (p.x < minX) minX = p.x; if (p.x > maxX) maxX = p.x;
    if (p.y < minY) minY = p.y; if (p.y > maxY) maxY = p.y;
    if (p.z < minZ) minZ = p.z; if (p.z > maxZ) maxZ = p.z;
  }
  const cx = (minX + maxX) * 0.5, cy = (minY + maxY) * 0.5, cz = (minZ + maxZ) * 0.5;
  const span = Math.max(10, maxX - minX, maxY - minY, maxZ - minZ);
  const scale = (Math.min(w, h) * 0.72 / span) * state.routeMapZoom;
  const cosY = Math.cos(state.routeMapYaw), sinY = Math.sin(state.routeMapYaw);
  const cosP = Math.cos(state.routeMapPitch), sinP = Math.sin(state.routeMapPitch);

  const proj = p => {
    const dx = p.x - cx, dy = p.y - cy, dz = p.z - cz;
    const rx = dx * cosY - dz * sinY;
    const rz1 = dx * sinY + dz * cosY;
    const ry = dy * cosP - rz1 * sinP;
    const rz = dy * sinP + rz1 * cosP;
    return { px: w * 0.5 + rx * scale, py: h * 0.5 - ry * scale, depth: rz };
  };

  if (trailPts.length >= 2) {
    ctx.strokeStyle = 'rgba(148,163,184,0.35)';
    ctx.setLineDash([4, 3]);
    ctx.lineWidth = 1.2;
    ctx.beginPath();
    trailPts.forEach((p, idx) => {
      const q = proj(p);
      if (idx === 0) ctx.moveTo(q.px, q.py);
      else ctx.lineTo(q.px, q.py);
    });
    ctx.stroke();
    ctx.setLineDash([]);
  }

  if (routePts.length >= 2) {
    ctx.strokeStyle = 'rgba(56,189,248,0.65)';
    ctx.lineWidth = 1.7;
    ctx.beginPath();
    routePts.forEach((p, idx) => {
      const q = proj(p);
      if (idx === 0) ctx.moveTo(q.px, q.py);
      else ctx.lineTo(q.px, q.py);
    });
    ctx.stroke();
  }

  const ordered = points.map(p => ({ p, q: proj(p) })).sort((a, b) => a.q.depth - b.q.depth);
  for (const { p, q } of ordered) {
    if (p.kind === 'dssa') {
      ctx.fillStyle = '#FBBF24';
      ctx.beginPath();
      ctx.moveTo(q.px, q.py - 4.5);
      ctx.lineTo(q.px + 4.5, q.py);
      ctx.lineTo(q.px, q.py + 4.5);
      ctx.lineTo(q.px - 4.5, q.py);
      ctx.closePath();
      ctx.fill();
      continue;
    }
    const r = p.cur ? 5 : p.kind === 'trail' ? 2.5 : 3.8;
    ctx.fillStyle = p.kind === 'neutron' ? '#38BDF8' : p.kind === 'scoop' ? '#22C55E' : p.kind === 'dry' ? '#EF4444' : p.kind === 'trail' ? '#94A3B8' : '#CBD5E1';
    ctx.beginPath();
    ctx.arc(q.px, q.py, r, 0, Math.PI * 2);
    ctx.fill();
    if (p.cur) {
      ctx.strokeStyle = '#FFFFFF';
      ctx.lineWidth = 1.4;
      ctx.beginPath();
      ctx.arc(q.px, q.py, r + 3, 0, Math.PI * 2);
      ctx.stroke();
    }
  }
}

export function targetWebLastExoSample() {
  const s = state.lastPayload && state.lastPayload.state;
  const exo = s && s.ExobiologyTracker;
  if (!exo || typeof exo.LastSampleLatitude !== 'number' || typeof exo.LastSampleLongitude !== 'number') {
    showToast(state.inputTranslations?.webNoExoCoords || 'No exobiology sample coordinates.');
    return;
  }
  _surfaceTargetLocalLockUntil = Date.now() + 1500;
  const latEl = document.getElementById('webTargetLat');
  const lonEl = document.getElementById('webTargetLon');
  if (latEl) latEl.value = exo.LastSampleLatitude.toFixed(4);
  if (lonEl) lonEl.value = exo.LastSampleLongitude.toFixed(4);
  if (typeof updateWebSurfaceGuidance === 'function') updateWebSurfaceGuidance();
  void syncWebSurfaceTargetNow(exo.LastSampleLatitude, exo.LastSampleLongitude);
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
  const latNum = Number(lat);
  const lonNum = Number(lon);
  if (!Number.isFinite(latNum) || !Number.isFinite(lonNum)) return;
  _surfaceTargetLocalLockUntil = Date.now() + 1500;
  const latEl = document.getElementById('webTargetLat');
  const lonEl = document.getElementById('webTargetLon');
  if (latEl) latEl.value = latNum.toFixed(4);
  if (lonEl) lonEl.value = lonNum.toFixed(4);
  if (typeof updateWebSurfaceGuidance === 'function') updateWebSurfaceGuidance();
  void syncWebSurfaceTargetNow(latNum, lonNum);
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
  setSubTabBadge('nav-surface', 'bookmarks', list.length);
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

function buildWebVitalsSvg(hullPct, shieldsUp, fuelPct, cargoPct, modeTag, fuelLbl, cargoLbl, fl) {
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
    `<text x="60" y="58" text-anchor="middle" fill="var(--hud-text)" ${pctHalo} font-family="Consolas,monospace" font-size="13" font-weight="900">${hullPct > 0 && hullPct < 1 ? 1 : Math.floor(hullPct)}%</text>` +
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

function renderWebSegmentedBar(containerId, segments, totalOverride) {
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

  const vitalsSig = `${langKey}|${hullPct.toFixed(1)}|${!!s.ShieldsUp}|${fuelPct.toFixed(0)}|${cargoPct.toFixed(0)}|${modeTag}|${fuelLbl}|${cargoLbl}`;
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

  const bgsList = Array.isArray(s.SystemFactions) ? s.SystemFactions : [];
  let bgsInSig = `${bgsList.length}`;
  for (let i = 0; i < bgsList.length; i++) {
    const f = bgsList[i];
    if ((f.InfluencePercent || 0) > 0) bgsInSig += `|${f.Name || ''}:${f.InfluencePercent}`;
  }
  if (state.renderSigs.get('segIn:bgs') !== bgsInSig) {
    state.renderSigs.set('segIn:bgs', bgsInSig);
    const bgsFacs = bgsList
      .filter(f => (f.InfluencePercent || 0) > 0)
      .sort((a, b) => (b.InfluencePercent || 0) - (a.InfluencePercent || 0))
      .slice(0, 6)
      .map(f => ({ label: f.Name, value: f.InfluencePercent }));
    renderWebSegmentedBar('webBgsStackedBar', bgsFacs, 100);
  }

  const refinedList = s.MiningSession && Array.isArray(s.MiningSession.RefinedByMineral)
    ? s.MiningSession.RefinedByMineral : [];
  let minInSig = `${refinedList.length}`;
  for (let i = 0; i < refinedList.length; i++) {
    const m = refinedList[i];
    const tVal = Number(m.Tons) || 0;
    if (tVal > 0) minInSig += `|${m.Mineral || ''}:${tVal}`;
  }
  if (state.renderSigs.get('segIn:mining') !== minInSig) {
    state.renderSigs.set('segIn:mining', minInSig);
    const miningSegs = refinedList
      .filter(m => (Number(m.Tons) || 0) > 0)
      .sort((a, b) => (Number(b.Tons) || 0) - (Number(a.Tons) || 0))
      .slice(0, 6)
      .map(m => ({ label: m.Mineral, value: Number(m.Tons) || 0 }));
    renderWebSegmentedBar('webMiningRefinedBar', miningSegs, null);
  }

  const colRes = s.Colonisation && Array.isArray(s.Colonisation.Resources) ? s.Colonisation.Resources : [];
  let colInSig = `${langKey}|${colRes.length}`;
  let colReq = 0, colProv = 0;
  for (let i = 0; i < colRes.length; i++) {
    const r = colRes[i];
    const rq = Math.max(0, r.RequiredAmount || 0);
    colReq += rq;
    colProv += Math.max(0, Math.min(r.ProvidedAmount || 0, rq));
  }
  colInSig += `|${colReq}:${colProv}`;
  if (state.renderSigs.get('segIn:col') !== colInSig) {
    state.renderSigs.set('segIn:col', colInSig);
    if (colRes.length > 0) {
      renderWebSegmentedBar('webColonisationBar', [{ label: t('colonisationDelivered', 'Delivered'), value: colProv, color: 'var(--hud-ok)' }], Math.max(colReq, 1));
    } else {
      renderWebSegmentedBar('webColonisationBar', [], null);
    }
  }

  const cargoInv = Array.isArray(s.CargoInventory) ? s.CargoInventory : [];
  let cargoInSig = `${cargoCap}|${cargoInv.length}`;
  for (let i = 0; i < cargoInv.length; i++) {
    const c = cargoInv[i];
    if ((c.Count || 0) > 0) cargoInSig += `|${c.DisplayName || c.Name || ''}:${c.Count}`;
  }
  if (state.renderSigs.get('segIn:cargo') !== cargoInSig) {
    state.renderSigs.set('segIn:cargo', cargoInSig);
    const cargoSegs = cargoInv
      .filter(c => (c.Count || 0) > 0)
      .sort((a, b) => (b.Count || 0) - (a.Count || 0))
      .slice(0, 6)
      .map(c => ({ label: c.DisplayName || c.Name, value: c.Count }));
    renderWebSegmentedBar('webCargoHoldBar', cargoSegs, cargoCap > 0 ? cargoCap : null);
  }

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
    const nowPlaying = playing ? (rs.NowPlaying || rs.nowPlaying || rs.StationName || rs.stationName || rs.StatusMessage || rs.statusMessage || '') : t('vizNoStream', 'No active stream');
    const visSig = `${playing ? 1 : 0}|${ducked ? 1 : 0}|${nowPlaying}|${state.sectionLanguage || ''}`;
    if (state.renderSigs.get('webRadioVisualizer') !== visSig) {
      state.renderSigs.set('webRadioVisualizer', visSig);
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
      radioSub.textContent = nowPlaying;
    }
  }
  const aiBeacon = document.getElementById('webAiVizBeacon');
  const aiSub = document.getElementById('webAiVizSub');
  const aiBox = document.getElementById('webAiVisualizer');
  if (aiBox && aiBeacon && aiSub && !aiBox.classList.contains('active')) {
    const nextBeacon = t('vizStandby', '● STANDBY');
    const nextSub = t('vizCovasReady', 'COVAS ready');
    if (aiBeacon.textContent !== nextBeacon) aiBeacon.textContent = nextBeacon;
    if (aiSub.textContent !== nextSub) aiSub.textContent = nextSub;
  }
}



let _exoRadarAccentKey = '';
let _exoRadarAccentColor = '#FF7100';

export function renderWebExoRadar(exo) {
  const canvas = document.getElementById('webExoRadarCanvas');
  if (!exo || !isElementInActiveView(canvas)) return;
  const ctx = canvas.getContext('2d');
  if (!ctx) return;

  const dpr = Math.min(window.devicePixelRatio || 1, 3);
  const w = 144;
  const h = 144;
  const points = Array.isArray(exo.SamplePoints) ? exo.SamplePoints : [];
  const isNight = document.body.classList.contains('night-red-shift');
  const accentKey = `${isNight ? 1 : 0}|${state.lastThemePaletteSig || ''}|${state.lastThemeAccent || ''}`;
  if (_exoRadarAccentKey !== accentKey) {
    _exoRadarAccentKey = accentKey;
    _exoRadarAccentColor = (getComputedStyle(document.body).getPropertyValue('--hud-accent') || state.lastThemeAccent || '#FF7100').trim() || '#FF7100';
  }
  const accentColor = _exoRadarAccentColor;
  const sig = `${dpr}|${isNight ? 1 : 0}|${accentColor}|${exo.RequiredDistanceMeters ?? 500}|${Math.round(Number(exo.PlayerHeadingDegrees) || 0)}|` +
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

export function toggleWebSystemMapMode() {
  state.systemMapMode = state.systemMapMode === 'orrery' ? 'schematic' : 'orrery';
  const btn = document.getElementById('btnWebSystemMapMode');
  const fl = state.flightTranslations || {};
  if (btn) btn.textContent = state.systemMapMode === 'orrery' ? (fl.systemMapModeSchematic || '🗺 Schematic') : (fl.systemMapModeOrrery || '🪐 Orrery 2D');
  state.lastWebSystemMapSig = '';
  renderWebSystemMap(state.lastPayload?.systemMap);
}

export function setWebSystemMapFilter(filterKey) {
  state.systemMapFilter = (filterKey || 'all').toLowerCase();
  state.lastWebSystemMapSig = '';
  renderWebSystemMap(state.lastPayload?.systemMap);
}

function matchesWebSystemMapFilter(n, filterKey) {
  if (!filterKey || filterKey === 'all') return true;
  if (filterKey === 'bio') return !!n.hasBioHalo;
  if (filterKey === 'geo') return !!n.hasGeoSignals;
  if (filterKey === 'tf') return !!n.isTerraformable || !!n.isEarthLike;
  if (filterKey === 'pristine') return !!n.isPristineRing;
  if (filterKey === 'stations') return (n.stationCount || 0) > 0;
  if (filterKey === 'highg') return !!n.isHighGravity;
  return true;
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
  const sig = `${state.systemMapMode}|${state.systemMapFilter}|${mapData.width}x${mapData.height}|s${(mapData.spineLines || []).length}|b${(mapData.brackets || []).length}|m${(mapData.moonBrackets || []).length}|` +
    nodes.map(n => `${n.x},${n.y},${n.radiusPx}:${n.bodyName || ''}:${n.shortLabel || ''}:${n.bodyType || ''}:${n.starType || ''}:${n.fillHex}:${n.strokeHex}:${n.atmosphereHaloHex || ''}:${n.isStar ? 1 : 0}:${n.isRootStar ? 1 : 0}:${n.isBarycentre ? 1 : 0}:${n.isAsteroidBelt ? 1 : 0}:${n.isEarthLike ? 1 : 0}:${n.isHighGravity ? 1 : 0}:${n.isTerraformable ? 1 : 0}:${n.hasGeoSignals ? 1 : 0}:${n.isPristineRing ? 1 : 0}:${n.hasRings ? 1 : 0}:${n.stationCount || 0}:${n.stationsSummary || ''}:${n.hasBioHalo ? 1 : 0}:${n.isSpanshOnly ? 1 : 0}:${n.parentIndex ?? -1}:${n.semiMajorAxisMeters || 0}:${n.periapsisDeg ?? ''}:${n.indentLevel ?? 0}:${n.starBandIndex ?? 0}`).join('|');
  if (sig === state.lastWebSystemMapSig) return;
  state.lastWebSystemMapSig = sig;

  const ns = "http://www.w3.org/2000/svg";
  svg.replaceChildren();

  const makeEl = (tag, attrs) => {
    const el = document.createElementNS(ns, tag);
    for (const [k, v] of Object.entries(attrs)) el.setAttribute(k, String(v));
    return el;
  };

  if (state.systemMapMode === 'orrery') {
    renderWebSystemMapOrrery(nodes, svg, makeEl);
    return;
  }

  svg.setAttribute('width', String(mapData.width || 420));
  svg.setAttribute('height', String(mapData.height || 150));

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
      tip.textContent = `${n.bodyName || n.shortLabel || state.explorationTranslations?.barycentre || 'Barycentre'}`;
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
      const beltLabel = state.explorationTranslations?.asteroidBelt || 'Asteroid Belt';
      tip.textContent = `${n.bodyName || n.shortLabel || beltLabel} (${n.bodyType || beltLabel})`;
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
    if (!matchesWebSystemMapFilter(n, state.systemMapFilter)) {
      g.setAttribute('opacity', '0.22');
    }

    const badges = [];
    if (n.hasGeoSignals) badges.push({ t: 'GEO', c: '#F97316' });
    if (n.isTerraformable) badges.push({ t: 'TF', c: '#38BDF8' });
    if (n.isPristineRing) badges.push({ t: 'PRIS', c: '#FACC15' });
    badges.forEach((b, bi) => {
      const bText = makeEl('text', {
        x: n.x + (bi - (badges.length - 1) / 2) * 22,
        y: n.y + n.radiusPx + 11,
        'text-anchor': 'middle',
        fill: b.c,
        'font-size': '8.5',
        'font-family': 'Consolas, monospace',
        'font-weight': 'bold'
      });
      bText.textContent = b.t;
      g.appendChild(bText);
    });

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

function renderWebSystemMapOrrery(nodes, svg, makeEl) {
  const w = 680, h = 250;
  svg.setAttribute('width', String(w));
  svg.setAttribute('height', String(h));
  const cx = w * 0.5, cy = h * 0.5;
  const indexed = nodes
    .map((node, origIdx) => ({ node, origIdx }))
    .filter(({ node: n }) => !n.isBarycentre && !n.isAsteroidBelt);
  const rootStarEntry = indexed.find(({ node: n }) => n.isStar) || null;
  const rootStar = rootStarEntry ? rootStarEntry.node : null;
  const planets = indexed.filter(({ node: n }) => n !== rootStar && (n.isStar || (n.indentLevel ?? 0) === 0));

  const attachInspect = (el, n) => {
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
      if (matchTr) openWebRowDetailFromTr(matchTr);
    };
    el.addEventListener('click', activateNode);
    el.addEventListener('keydown', e => {
      if (e.key === 'Enter' || e.key === ' ') {
        e.preventDefault();
        activateNode();
      }
    });
  };

  if (rootStar) {
    const label = rootStar.bodyName || rootStar.shortLabel || 'Star';
    const gStar = makeEl('g', { cursor: 'pointer', tabindex: '0', role: 'button', 'aria-label': label, opacity: matchesWebSystemMapFilter(rootStar, state.systemMapFilter) ? '1' : '0.22' });
    gStar.appendChild(makeEl('circle', { cx, cy, r: Math.max(10, Math.min(18, rootStar.radiusPx || 14)), fill: rootStar.fillHex || '#FFCC66', stroke: rootStar.strokeHex || '#FDBA74' }));
    const tipStar = makeEl('title', {});
    tipStar.textContent = `${label} (${rootStar.bodyType || rootStar.starType || 'Star'})`;
    gStar.appendChild(tipStar);
    gStar.appendChild(makeEl('circle', { cx, cy, r: 20, fill: 'transparent' }));
    attachInspect(gStar, rootStar);
    svg.appendChild(gStar);
  }

  const maxOrbit = Math.min(w, h) * 0.44;
  const minOrbit = 28;
  const hasAnySma = planets.some(({ node: p }) => Number(p.semiMajorAxisMeters) > 0);
  const bodyPos = new Map();
  if (rootStarEntry) bodyPos.set(rootStarEntry.origIdx, { px: cx, py: cy });

  planets.forEach(({ node: p, origIdx }, idx) => {
    const orbitR = hasAnySma && Number(p.semiMajorAxisMeters) > 0
      ? Math.max(minOrbit, Math.min(maxOrbit, minOrbit + (Math.log10(Math.max(1e8, p.semiMajorAxisMeters)) - 8.5) * ((maxOrbit - minOrbit) / 5.5)))
      : minOrbit + ((idx + 1) / (planets.length + 0.5)) * (maxOrbit - minOrbit);
    svg.appendChild(makeEl('ellipse', { cx, cy, rx: orbitR, ry: orbitR * 0.72, fill: 'none', stroke: 'rgba(226,232,240,0.28)', 'stroke-width': 0.9 }));

    const angle = (typeof p.periapsisDeg === 'number' ? p.periapsisDeg : (idx * 137.5) % 360) * Math.PI / 180;
    const px = cx + orbitR * Math.cos(angle);
    const py = cy + orbitR * 0.72 * Math.sin(angle);
    bodyPos.set(origIdx, { px, py });

    const label = p.bodyName || p.shortLabel || '';
    const g = makeEl('g', { cursor: 'pointer', tabindex: '0', role: 'button', 'aria-label': label, opacity: matchesWebSystemMapFilter(p, state.systemMapFilter) ? '1' : '0.22' });
    const r = p.isStar ? Math.max(7.5, Math.min(13, (p.radiusPx || 11) * 0.85)) : Math.max(4.5, Math.min(11, (p.radiusPx || 8) * 0.72));
    if (p.hasBioHalo) g.appendChild(makeEl('circle', { cx: px, cy: py, r: r + 3.5, fill: 'none', stroke: '#42D674', 'stroke-width': 1.2, 'stroke-dasharray': '3 2' }));
    if (p.isStar) g.appendChild(makeEl('circle', { cx: px, cy: py, r: r + 4, fill: 'none', stroke: p.strokeHex || '#FDBA74', 'stroke-width': 1.0, opacity: '0.55' }));
    g.appendChild(makeEl('circle', { cx: px, cy: py, r, fill: p.fillHex || '#94A3B8', stroke: p.strokeHex || '#CBD5E1', 'stroke-width': p.isHighGravity ? 2 : 1.2 }));
    const tip = makeEl('title', {});
    tip.textContent = `${label} (${p.bodyType || ''})`;
    g.appendChild(tip);
    g.appendChild(makeEl('circle', { cx: px, cy: py, r: 19, fill: 'transparent' }));
    attachInspect(g, p);
    svg.appendChild(g);
  });

  const moonCounts = new Map();
  const moons = indexed
    .filter(({ node: n }) => !n.isStar && (n.indentLevel ?? 0) > 0)
    .sort((a, b) => (a.node.indentLevel ?? 0) - (b.node.indentLevel ?? 0));
  for (const { node: m, origIdx } of moons) {
    const host = bodyPos.get(m.parentIndex);
    if (!host) continue;
    const ord = moonCounts.get(m.parentIndex) || 0;
    moonCounts.set(m.parentIndex, ord + 1);
    const ma = (ord * 72 + 25) * Math.PI / 180;
    const isSubMoon = (m.indentLevel ?? 0) >= 2;
    const mr = (isSubMoon ? 9 : 14) + ord * 4.5;
    const mx = host.px + mr * Math.cos(ma);
    const my = host.py + mr * Math.sin(ma);
    bodyPos.set(origIdx, { px: mx, py: my });

    const label = m.bodyName || m.shortLabel || '';
    const gm = makeEl('g', { cursor: 'pointer', tabindex: '0', role: 'button', 'aria-label': label, opacity: matchesWebSystemMapFilter(m, state.systemMapFilter) ? '1' : '0.22' });
    gm.appendChild(makeEl('circle', { cx: mx, cy: my, r: isSubMoon ? 2.5 : 3.2, fill: m.fillHex || '#94A3B8', stroke: m.strokeHex || '#CBD5E1' }));
    const tipMoon = makeEl('title', {});
    tipMoon.textContent = `${label} (${m.bodyType || 'Moon'})`;
    gm.appendChild(tipMoon);
    gm.appendChild(makeEl('circle', { cx: mx, cy: my, r: 19, fill: 'transparent' }));
    attachInspect(gm, m);
    svg.appendChild(gm);
  }
}

let _lastGalaxyHeatmapSnapshot = null;
let _lastGalaxyHeatmapRenderedSnapshot = null;
let _lastGalaxyHeatmapRenderSig = '';
export function redrawWebGalaxyHeatmap() {
  if (_lastGalaxyHeatmapSnapshot) renderWebGalaxyHeatmap(_lastGalaxyHeatmapSnapshot);
}
export function renderWebGalaxyHeatmap(snapshot) {
  _lastGalaxyHeatmapSnapshot = snapshot;
  const canvas = document.getElementById('webGalaxyHeatmapCanvas');
  if (!canvas || !canvas.getContext || document.hidden || canvas.offsetParent === null) return;
  const ctx = canvas.getContext('2d');
  if (!ctx) return;

  const dpr = Math.min(2, window.devicePixelRatio || 1);
  const w = canvas.clientWidth || 560;
  const h = canvas.clientHeight || 220;
  const targetW = Math.max(1, Math.round(w * dpr));
  const targetH = Math.max(1, Math.round(h * dpr));
  const css = getComputedStyle(document.body);
  const accent = css.getPropertyValue('--hud-accent').trim() || '#FF7100';
  const cells = snapshot?.heatmapCells || snapshot?.HeatmapCells || [];
  const firstCell = cells.length > 0 ? cells[0] : null;
  const lastCell = cells.length > 0 ? cells[cells.length - 1] : null;
  const cellKey = c => c ? `${c.gridX ?? c.GridX ?? 0},${c.gridZ ?? c.GridZ ?? 0}:${c.visits ?? c.Visits ?? 0}` : '';
  const renderSig = `${targetW}x${targetH}|${dpr}|${accent}|${cells.length}|${cellKey(firstCell)}|${cellKey(lastCell)}`;
  if (_lastGalaxyHeatmapRenderedSnapshot === snapshot && _lastGalaxyHeatmapRenderSig === renderSig) return;
  _lastGalaxyHeatmapRenderedSnapshot = snapshot;
  _lastGalaxyHeatmapRenderSig = renderSig;
  if (canvas.width !== targetW || canvas.height !== targetH) {
    canvas.width = targetW;
    canvas.height = targetH;
  }
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  ctx.fillStyle = '#080B10';
  ctx.fillRect(0, 0, w, h);

  const minX = -45000, maxX = 45000;
  const minZ = -25000, maxZ = 70000;
  const proj = (gx, gz) => [
    Math.max(2, Math.min(w - 2, ((gx - minX) / (maxX - minX)) * w)),
    Math.max(2, Math.min(h - 2, (1 - (gz - minZ) / (maxZ - minZ)) * h))
  ];

  ctx.strokeStyle = 'rgba(255,255,255,0.14)';
  ctx.lineWidth = 0.8;
  for (let x = -40000; x <= 40000; x += 20000) {
    const [px1, py1] = proj(x, minZ);
    const [px2, py2] = proj(x, maxZ);
    ctx.beginPath(); ctx.moveTo(px1, py1); ctx.lineTo(px2, py2); ctx.stroke();
  }
  for (let z = -20000; z <= 60000; z += 20000) {
    const [px1, py1] = proj(minX, z);
    const [px2, py2] = proj(maxX, z);
    ctx.beginPath(); ctx.moveTo(px1, py1); ctx.lineTo(px2, py2); ctx.stroke();
  }

  const [sx, sy] = proj(25, 25900);
  const rxScale = w / (maxX - minX);
  const rzScale = h / (maxZ - minZ);
  ctx.strokeStyle = 'rgba(255,255,255,0.18)';
  for (const rLy of [15000, 30000, 45000]) {
    ctx.beginPath();
    ctx.ellipse(sx, sy, rLy * rxScale, rLy * rzScale, 0, 0, Math.PI * 2);
    ctx.stroke();
  }

  if (cells.length > 0) {
    let maxV = 1;
    for (const c of cells) {
      const v = Number(c.visits ?? c.Visits ?? 1);
      if (Number.isFinite(v) && v > maxV) maxV = v;
    }
    const cw = Math.max(4, 1000 * rxScale);
    const ch = Math.max(4, 1000 * rzScale);
    const denom = Math.log(1 + maxV);
    for (const c of cells) {
      const gx = Number(c.gridX ?? c.GridX ?? 0) * 1000;
      const gz = Number(c.gridZ ?? c.GridZ ?? 0) * 1000;
      const rawV = Number(c.visits ?? c.Visits ?? 1);
      const v = Number.isFinite(rawV) ? Math.max(0, rawV) : 0;
      const t = denom > 0 ? Math.log(1 + v) / denom : 1;
      const [px, py] = proj(gx, gz);
      ctx.globalAlpha = Math.min(1, 0.3 + t * 0.7);
      ctx.fillStyle = accent;
      ctx.fillRect(px - cw * 0.5, py - ch * 0.5, cw, ch);
    }
    ctx.globalAlpha = 1;
  }

  ctx.font = '10px Consolas, monospace';
  const marks = [
    ['Sol', 0, 0, '#FFB300'],
    ['Sag A*', 25, 25900, '#FF7100'],
    ['Colonia', -9530, 19808, '#F2F5FA'],
    ['Beagle', -1111, 65269, '#9FB0C7']
  ];
  for (const [label, x, z, color] of marks) {
    const [px, py] = proj(x, z);
    ctx.fillStyle = color;
    ctx.beginPath(); ctx.arc(px, py, 3.2, 0, Math.PI * 2); ctx.fill();
    ctx.fillStyle = '#F2F5FA';
    ctx.fillText(label, Math.min(w - 46, px + 5), Math.max(10, py + 3));
  }
}

