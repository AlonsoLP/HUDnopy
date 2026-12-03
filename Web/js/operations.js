// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/js/operations.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Spansh, Ardent, EDSM, EDAstro, BGS, Galpedia, journal history/export, wishlist, and health overlays.
// -----------------------------------------------------------------------------

import { state } from './state.js';
import { escapeHtml, formatCount, parseCsvRow, postWebJson, renderTableRows, runWebTableQuery, safeCsvCell, safeHttpsUrl, safeReadJson, showToast, switchTab, updateSectionTabs } from './utils.js';


export async function lookupWebGalpedia() {
  const inp = document.getElementById('webGalpediaInput');
  const station = inp ? inp.value.trim() : '';
  const sumEl = document.getElementById('webGalpediaSummary');
  const fl = (state.lastPayload && state.lastPayload.flightTranslations) || {};
  const mySeq = ++state.galpediaLookupSeq;
  if (sumEl) {
    sumEl.textContent = (fl.galpediaLoading || 'Searching Galpedia for {0}...').replace('{0}', station || '...');
  }
  try {
    const resp = await fetch('/api/galpedia/lookup', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ station })
    });
    const data = await safeReadJson(resp);
    if (mySeq !== state.galpediaLookupSeq) return;
    if (resp.ok && data && data.entry && state.lastPayload) {
      state.lastPayload.galpedia = { isLoading: false, entry: data.entry };
      renderWebGalpedia(state.lastPayload);
    } else if (sumEl) {
      sumEl.textContent = (data && data.message) || (fl.galpediaNotFound || 'No historical biography or lore entry found for {0}.').replace('{0}', station || '...');
    }
  } catch (err) {
    if (mySeq !== state.galpediaLookupSeq) return;
    if (sumEl) sumEl.textContent = `⚠ ${err?.message || err}`;
  }
}

export async function speakWebGalpedia(stop) {
  try {
    await fetch('/api/galpedia/speak', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ stop: !!stop })
    });
  } catch { }
}

export function renderWebGalpedia(payload) {
  const headEl = document.getElementById('webGalpediaHeading');
  const sumEl = document.getElementById('webGalpediaSummary');
  const wikiLink = document.getElementById('webGalpediaWikiLink');
  const inaraLink = document.getElementById('webGalpediaInaraLink');
  if (!headEl || !sumEl) return;
  const fl = (payload && payload.flightTranslations) || {};
  const g = payload && payload.galpedia;
  const entry = g && g.entry;
  const curStation = (payload && payload.state && payload.state.StationName) || '';
  if (inaraLink) {
    const targetStation = (entry && entry.StationName) || curStation;
    const rawInara = (entry && entry.InaraUrl) || (targetStation ? `https://inara.cz/elite/station/?search=${encodeURIComponent(targetStation)}` : 'https://inara.cz/elite/stations/');
    inaraLink.href = safeHttpsUrl(rawInara) || '#';
  }
  if (g && g.isLoading) {
    headEl.hidden = true;
    sumEl.textContent = (fl.galpediaLoading || 'Searching Galpedia for {0}...').replace('{0}', curStation || '...');
    if (wikiLink) wikiLink.hidden = true;
    return;
  }
  if (!entry || !entry.StationName) {
    headEl.hidden = true;
    sumEl.textContent = fl.galpediaEmpty || 'Dock at a station or enter a station name to explore its historical origin.';
    if (wikiLink) wikiLink.hidden = true;
    return;
  }
  if (!entry.Found) {
    headEl.hidden = true;
    sumEl.textContent = (fl.galpediaNotFound || 'No historical biography or lore entry found for {0}.').replace('{0}', entry.StationName);
    if (wikiLink) wikiLink.hidden = true;
    return;
  }
  const sub = entry.Subtitle ? ` · ${entry.Subtitle}` : '';
  const src = entry.Source ? ` [${entry.Source}]` : '';
  headEl.textContent = `${entry.Title}${sub}${src}`;
  headEl.hidden = false;
  sumEl.textContent = entry.Summary || '';
  if (wikiLink) {
    const safeWikiUrl = /^https:\/\//i.test(entry.ArticleUrl || '') ? entry.ArticleUrl : '';
    wikiLink.href = safeWikiUrl || '#';
    wikiLink.hidden = !safeWikiUrl;
  }
}

export async function refreshWebGalaxyStatus() {
  try { await fetch('/api/galaxy-status/refresh', { method: 'POST' }); } catch { }
}


export async function searchWebSpanshService(serviceKey) {
  await runWebTableQuery(
    `/api/spansh/nearest?service=${encodeURIComponent(serviceKey)}`,
    'webSpanshServiceStatus', 'webSpanshServiceTableBody', 'Spansh...', 'results',
    r => `<tr><td>${escapeHtml(r.systemName || '')}</td><td>${escapeHtml(r.stationName || '')}</td><td>${escapeHtml(r.distanceDisplay || '')}</td><td>${escapeHtml(r.landingPad || '')}</td></tr>`
  );
}

export async function searchWebSpanshBodies() {
  const q = (document.getElementById('webSpanshBodyQuery')?.value || '').trim();
  await runWebTableQuery(
    `/api/spansh/bodies?query=${encodeURIComponent(q)}`,
    'webDeepSearchStatus', 'webDeepSearchTableBody', 'Spansh Bodies...', 'results',
    r => `<tr><td>${escapeHtml(r.bodyName || '')}</td><td>${escapeHtml(r.systemName || '')}</td><td>${escapeHtml(r.distanceDisplay || '')}</td><td>${escapeHtml(r.materialsSummary || r.subType || '')}</td></tr>`
  );
}

export async function searchWebSpanshCarriers(service) {
  const sel = document.getElementById('webSpanshCarrierService');
  const chosen = service || (sel ? sel.value : 'Vista Genomics');
  await runWebTableQuery(
    `/api/spansh/carriers?service=${encodeURIComponent(chosen)}`,
    'webDeepSearchStatus', 'webDeepSearchTableBody', 'Spansh Carriers...', 'results',
    r => `<tr><td>${escapeHtml(r.callsign || '')}</td><td>${escapeHtml(r.systemName || '')}</td><td>${escapeHtml(r.distanceDisplay || '')}</td><td>${escapeHtml(r.servicesSummary || '')}</td></tr>`
  );
}

export async function searchWebSpanshItem() {
  const query = (document.getElementById('webSpanshItemQuery')?.value || '').trim();
  const isShip = document.getElementById('webSpanshItemType')?.value === 'ship';
  const lyr = !!document.getElementById('webSpanshItemLyr')?.checked;
  await runWebTableQuery(
    `/api/spansh/item?query=${encodeURIComponent(query)}&isShip=${isShip}&lyr=${lyr}`,
    'webSpanshServiceStatus', 'webSpanshServiceTableBody', 'Spansh...', 'results',
    r => `<tr><td>${escapeHtml(r.systemName || '')}</td><td>${escapeHtml(r.stationName || '')}</td><td>${escapeHtml(r.distanceDisplay || '')}</td><td>${escapeHtml(r.landingPad || '')}</td></tr>`
  );
}

export async function plotWebSpanshRoute() {
  const mode = document.getElementById('webSpanshRouteMode')?.value || 'neutron';
  const dest = (document.getElementById('webSpanshRouteDest')?.value || '').trim();
  const range = document.getElementById('webSpanshRouteRange')?.value || '50';
  const data = await runWebTableQuery(
    `/api/spansh/route?mode=${encodeURIComponent(mode)}&to=${encodeURIComponent(dest)}&range=${encodeURIComponent(range)}`,
    'webSpanshRouteStatus', 'webSpanshRouteTableBody', 'Spansh Route...', 'waypoints',
    w => `<tr><td>${escapeHtml(String(w.index || ''))}</td><td>${escapeHtml(w.systemName || '')}</td><td>${escapeHtml(w.distanceDisplay || '')}</td><td>${escapeHtml(w.details || '')}</td></tr>`
  );
  if (data && Array.isArray(data.waypoints) && data.waypoints.length > 0 &&
      document.getElementById('webSpanshAutoCopy')?.checked && navigator.clipboard) {
    const firstSys = data.waypoints[0]?.systemName;
    if (firstSys) navigator.clipboard.writeText(firstSys).catch(() => { });
  }
}

export async function plotWebSpanshTrade() {
  await runWebTableQuery(
    '/api/spansh/trade',
    'webSpanshTradeStatus', 'webSpanshTradeTableBody', 'Spansh Trade...', 'hops',
    h => `<tr><td>${escapeHtml(String(h.hop || ''))}</td><td>${escapeHtml(h.routeDisplay || '')}</td><td>${escapeHtml(h.commodity || '')}</td><td>${escapeHtml(h.profitDisplay || '')}</td><td>${escapeHtml(h.distanceDisplay || '')}</td></tr>`
  );
}

export async function searchWebSpanshMining() {
  const mineral = document.getElementById('webSpanshMiningMineral')?.value || 'Platinum';
  await runWebTableQuery(
    `/api/spansh/mining?mineral=${encodeURIComponent(mineral)}`,
    'webSpanshMiningStatus', 'webSpanshMiningTableBody', 'Spansh Mining...', 'results',
    r => `<tr><td>${escapeHtml(r.systemName || '')}</td><td>${escapeHtml(r.ringName || '')}</td><td>${escapeHtml(r.ringType || '')}</td><td>${escapeHtml(r.distanceDisplay || '')}</td><td>${escapeHtml(r.signals || '')}</td></tr>`
  );
}

export async function searchWebColonisationSupplier() {
  await runWebTableQuery(
    '/api/spansh/colonisation',
    'webColonisationSupplierStatus', 'webColonisationSupplierTableBody', 'Spansh Colonisation...', 'results',
    r => `<tr><td>${escapeHtml(r.systemName || '')}</td><td>${escapeHtml(r.stationName || '')}</td><td>${escapeHtml(r.distanceDisplay || '')}</td><td>${escapeHtml(r.landingPad || '')}</td></tr>`,
    data => `${data.commodity ? data.commodity + ' — ' : ''}${data.message || ''}`
  );
}

export async function fetchWebEdsmIntel() {
  const el = document.getElementById('webEdsmTrafficText');
  if (!el) return;
  el.hidden = false;
  el.textContent = 'EDSM...';
  try {
    const resp = await fetch('/api/edsm/intel');
    const data = await safeReadJson(resp);
    if (!resp.ok || !data) {
      el.textContent = (data && data.message) || `EDSM HTTP ${resp.status}`;
      return;
    }
    if (data.success && data.intel) {
      const i = data.intel;
      const notePart = i.remoteComment ? ` · 📝 ${i.remoteComment}` : '';
      el.textContent = `EDSM ${i.systemName}: Traffic ${i.trafficDay}/24h (${i.trafficWeek}/7d) · Deaths ${i.deathsDay}/24h (${i.deathsWeek}/7d)${notePart}`;
      const noteInput = document.getElementById('webSystemNoteInput');
      if (noteInput && !noteInput.value.trim() && i.remoteComment) {
        noteInput.value = i.remoteComment;
      }
    } else {
      el.textContent = data.message || 'EDSM unavailable';
    }
  } catch (err) {
    el.textContent = String(err);
  }
}

export async function saveWebSystemNote() {
  const input = document.getElementById('webSystemNoteInput');
  if (!input) return;
  try {
    const data = await postWebJson('/api/system-note', { note: input.value || '' });
    if (data.success) showToast((state.inputTranslations?.webNoteSaved || 'Note saved ({0})').replace('{0}', data.system));
  } catch (err) {
    showToast(String(err));
  }
}


export function onWebServiceHealthStripKeydown(event) {
  if (event && (event.key === 'Enter' || event.key === ' ')) {
    event.preventDefault();
    toggleWebServiceHealthOverlay();
  }
}

export function toggleWebServiceHealthOverlay() {
  const overlay = document.getElementById('webServiceHealthOverlay');
  if (!overlay) return;
  closeWebIssuesOverlay();
  overlay.hidden = !overlay.hidden;
}

export function closeWebServiceHealthOverlay() {
  const overlay = document.getElementById('webServiceHealthOverlay');
  if (overlay) overlay.hidden = true;
}

export async function refreshWebServicesHealth() {
  const btn = document.getElementById('btnWebRefreshServicesHealth');
  if (btn) btn.disabled = true;
  try {
    await postWebJson('/api/services/refresh', {});
    showToast('✓');
  } catch (err) {
    console.error('Error refreshing external services:', err);
  } finally {
    if (btn) btn.disabled = false;
  }
}

export function toggleWebIssuesOverlay() {
  const overlay = document.getElementById('webIssuesOverlay');
  if (!overlay) return;
  closeWebServiceHealthOverlay();
  overlay.hidden = !overlay.hidden;
}

export function closeWebIssuesOverlay() {
  const overlay = document.getElementById('webIssuesOverlay');
  if (overlay) overlay.hidden = true;
}


export async function toggleSelectedWebMaterialWishlist() {
  const materialId = state.webSelectedMaterialId;
  if (!materialId) {
    showToast(state.materialTranslations?.wishlistToggle || 'Select a material row first');
    return;
  }
  const target = Number(document.getElementById('webWishlistTarget')?.value || 50) || 50;
  try {
    const resp = await fetch('/api/materials/wishlist/toggle', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ materialId, target })
    });
    if (resp.status === 401) { location.replace('/login'); return; }
    if (!resp.ok) showToast(`⚠ HTTP ${resp.status}`);
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

export async function toggleWebAutoContextDeck(enabled) {
  try {
    const resp = await fetch('/api/deck/auto-context', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ enabled: Boolean(enabled) })
    });
    if (resp.status === 401) { location.replace('/login'); return; }
    if (!resp.ok) showToast(`⚠ HTTP ${resp.status}`);
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}


export function importWebSpanshCsv(input) {
  const file = input?.files?.[0];
  if (!file) return;
  if (file.size > 2 * 1024 * 1024) {
    showToast('⚠ CSV too large (max 2 MB)');
    input.value = '';
    return;
  }
  const reader = new FileReader();
  reader.onload = () => {
    const lines = String(reader.result || '').split(/\r?\n/).map(l => l.trim()).filter(Boolean);
    const tbody = document.getElementById('webSpanshRouteTableBody');
    const status = document.getElementById('webSpanshRouteStatus');
    if (!tbody || lines.length < 2) return;
    const rows = [];
    const maxRows = Math.min(lines.length, 5001);
    for (let i = 1; i < maxRows; i++) {
      const cols = parseCsvRow(lines[i]);
      if (!cols[0]) continue;
      rows.push({ index: i, systemName: cols[0], distanceDisplay: cols[1] ? `${cols[1]} LY` : '—', details: cols.slice(2).filter(Boolean).join(' · ') });
    }
    tbody.innerHTML = rows.map(w => `<tr><td>${escapeHtml(String(w.index))}</td><td>${escapeHtml(w.systemName)}</td><td>${escapeHtml(w.distanceDisplay)}</td><td>${escapeHtml(w.details)}</td></tr>`).join('');
    const wrap = tbody.closest('.table-scroll');
    if (wrap) wrap.hidden = rows.length === 0;
    if (status) status.textContent = `${file.name} (${rows.length})`;
    if (rows.length > 0 && document.getElementById('webSpanshAutoCopy')?.checked && navigator.clipboard) {
      navigator.clipboard.writeText(rows[0].systemName).catch(() => { });
    }
  };
  reader.readAsText(file);
  input.value = '';
}

export async function resetWebSessionStats() {
  try {
    const resp = await fetch('/api/session/reset', { method: 'POST' });
    if (resp.status === 401) { location.replace('/login'); return; }
    if (!resp.ok) { showToast(`⚠ HTTP ${resp.status}`); return; }
    showToast(state.dashboardTranslations?.sessionReset || 'Session reset');
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

export async function refreshWebJournalFiles() {
  const sel = document.getElementById('webJournalHistorySelect');
  if (!sel) return;
  const prev = sel.value || '';
  try {
    const resp = await fetch('/api/journal/files');
    const data = await safeReadJson(resp);
    if (!resp.ok || !data) return;
    sel.replaceChildren();
    const liveOpt = document.createElement('option');
    liveOpt.value = '';
    liveOpt.textContent = state.operationsTranslations?.journalLiveSession || 'Live session';
    sel.append(liveOpt);
    for (const f of (data.files || [])) {
      const opt = document.createElement('option');
      opt.value = f.name;
      opt.textContent = f.label;
      sel.append(opt);
    }
    if ([...sel.options].some(o => o.value === prev)) sel.value = prev;
  } catch { }
}


export async function onWebJournalHistoryChange() {
  const sel = document.getElementById('webJournalHistorySelect');
  if (!sel) return;
  const file = sel.value || '';
  state.webViewingHistoricalJournal = Boolean(file);
  const mySeq = ++state.webJournalHistorySeq;
  try {
    const url = file ? `/api/journal/events?file=${encodeURIComponent(file)}` : '/api/journal/events';
    const resp = await fetch(url);
    const data = await safeReadJson(resp);
    if (mySeq !== state.webJournalHistorySeq || Boolean(file) !== state.webViewingHistoricalJournal) return;
    if (resp.ok && data && data.success && Array.isArray(data.events)) {
      state.webCurrentJournalEvents = data.events;
      const eventColumns = [ev => ev.Timestamp, ev => ev.EventType, ev => ev.Summary];
      renderTableRows('journalTableBody', data.events, eventColumns, state.explorationTranslations?.journalEmpty || '');
      for (const row of document.getElementById('journalTableBody').rows) {
        if (row.cells.length !== 3) continue;
        row.cells[0].style.fontFamily = 'Consolas,monospace';
        row.cells[0].style.color = 'var(--hud-muted)';
        row.cells[1].style.color = 'var(--hud-accent)';
        row.cells[1].style.fontWeight = '700';
      }
    }
  } catch { }
}

export function exportWebJournal(format) {
  const rows = state.webCurrentJournalEvents || [];
  if (!rows.length) return;
  let content = '';
  let mime = 'text/plain;charset=utf-8';
  let ext = format === 'json' ? 'json' : 'csv';
  if (format === 'json') {
    content = JSON.stringify(rows, null, 2);
    mime = 'application/json;charset=utf-8';
  } else {
    content = 'Timestamp,EventType,Summary\n' + rows.map(r => [safeCsvCell(r.Timestamp), safeCsvCell(r.EventType), safeCsvCell(r.Summary)].join(',')).join('\n');
    mime = 'text/csv;charset=utf-8';
  }
  const blob = new Blob([content], { type: mime });
  const a = document.createElement('a');
  a.href = URL.createObjectURL(blob);
  a.download = `hudnopy-journal.${ext}`;
  a.click();
  setTimeout(() => URL.revokeObjectURL(a.href), 1000);
}

export function exportWebExpeditionMarkdown() {
  if (!state.webLastExpeditionMarkdown) return;
  const blob = new Blob([state.webLastExpeditionMarkdown], { type: 'text/markdown;charset=utf-8' });
  const a = document.createElement('a');
  a.href = URL.createObjectURL(blob);
  a.download = 'hudnopy-expedition-report.md';
  a.click();
  setTimeout(() => URL.revokeObjectURL(a.href), 1000);
}

export async function analyzeWebExpedition() {
  const el = document.getElementById('webExpeditionSummary');
  const mdBtn = document.getElementById('btnWebExportExpeditionMd');
  if (!el) return;
  el.hidden = false;
  el.textContent = state.inputTranslations?.webAnalyzingJournals || 'Analyzing journals...';
  try {
    const resp = await fetch('/api/expedition/analyze', { method: 'POST' });
    const data = await safeReadJson(resp);
    if (!resp.ok || !data) {
      el.textContent = `⚠ ${(data && data.message) || ('HTTP ' + resp.status)}`;
      return;
    }
    if (data.success && data.stats) {
      const st = data.stats;
      el.textContent = `Journals: ${st.journalsScanned} · Jumps: ${st.totalJumps} (${Number(st.totalDistanceLy || 0).toFixed(1)} LY) · Systems: ${st.uniqueSystems} · ELW/WW/AW: ${st.earthLikeWorlds}/${st.waterWorlds}/${st.ammoniaWorlds} · Exo: ${st.organicsAnalysed} · Missions: ${st.missionsCompleted}`;
      state.webLastExpeditionMarkdown = data.markdown || '';
      if (mdBtn) mdBtn.disabled = !state.webLastExpeditionMarkdown;
    }
  } catch (err) {
    el.textContent = String(err);
  }
}

export async function resetWebCombatSession() {
  try {
    const resp = await fetch('/api/combat/reset', { method: 'POST' });
    if (resp.status === 401) { location.replace('/login'); return; }
    if (!resp.ok) { showToast(`⚠ HTTP ${resp.status}`); return; }
    showToast(state.inputTranslations?.webCombatReset || 'Combat session reset');
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

export async function resetWebMiningSession() {
  try {
    const resp = await fetch('/api/mining/reset', { method: 'POST' });
    if (resp.status === 401) { location.replace('/login'); return; }
    if (!resp.ok) { showToast(`⚠ HTTP ${resp.status}`); return; }
    showToast(state.inputTranslations?.webMiningReset || 'Mining session reset');
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

export async function saveWebMiningFilter() {
  const targets = document.getElementById('webMiningTargets')?.value || '';
  const minPercent = parseInt(document.getElementById('webMiningMinPercent')?.value || '25', 10) || 25;
  try {
    const res = await postWebJson('/api/mining/filter', { targets, minPercent });
    if (res && res.success !== false)
      showToast(state.inputTranslations?.webMiningFilterApplied || 'Mining filter applied');
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

export async function updateWebWishlist(action) {
  const bpId = document.getElementById('webEngineeringBlueprint')?.value || '';
  const data = await postWebJson('/api/wishlist/update', { action, blueprintId: bpId });
  if (data.success && Array.isArray(data.rows)) {
    renderTableRows('webWishlistTableBody', data.rows, [
      r => r.materialName ?? r.MaterialName,
      r => r.category ?? r.Category,
      r => formatCount(r.required ?? r.Required),
      r => formatCount(r.owned ?? r.Owned),
      r => r.statusDisplay ?? r.StatusDisplay
    ], '');
  }
}

export function findWebWishlistTrader() {
  const navBtn = document.querySelector('nav.tabs button[data-action="switch-tab"][data-arg="nav"]');
  if (navBtn) switchTab('nav', navBtn);
  const sec = document.querySelector('#tab-nav .module-section[data-section-key="spansh-services"]');
  if (sec) {
    document.querySelectorAll('#tab-nav .module-section').forEach(el => el.classList.toggle('active', el === sec));
    state.activeSectionByTab.set('tab-nav', sec.dataset.sectionTitle || null);
    updateSectionTabs();
  }
  searchWebSpanshService('material_trader');
}

export function renderWebShipLockerFilter() {
  const items = Array.isArray(state.lastUnifiedOnFoot) ? state.lastUnifiedOnFoot : [];
  const q = (document.getElementById('webShipLockerSearch')?.value || '').trim().toLowerCase();
  const loc = document.getElementById('webOnFootLocationFilter')?.value || 'all';
  let filtered = items;
  if (loc === 'backpack') filtered = filtered.filter(i => (i.BackpackCount || 0) > 0);
  else if (loc === 'locker') filtered = filtered.filter(i => (i.ShipLockerCount || 0) > 0);
  if (q) filtered = filtered.filter(i => `${i.DisplayName || ''} ${i.Type || ''}`.toLowerCase().includes(q));
  renderTableRows('backpackTableBody', filtered, [
    i => i.DisplayName || i.Name,
    i => i.BackpackDisplay || '—',
    i => i.ShipLockerDisplay || '—',
    i => i.Type || '—',
    i => i.TotalDisplay || '0',
    i => i.LocationSummary || '—',
    i => i.DataSource || '—'
  ], (state.operationsTranslations && state.operationsTranslations.backpackEmpty) || '');
}

export async function fetchWebNearestDssa() {
  await runWebTableQuery(
    '/api/dssa/nearest',
    'webDeepSearchStatus', 'webDeepSearchTableBody', 'EDAstro DSSA...', 'carriers',
    c => `<tr><td>${escapeHtml((c.callsign || '') + ' ' + (c.name || ''))}</td><td>${escapeHtml(c.systemName || '')}</td><td>${escapeHtml(c.distanceDisplay || '')}</td><td>${escapeHtml(c.region || '')}</td></tr>`
  );
}

export async function searchWebArdentMarket() {
  const commodity = (document.getElementById('webArdentCommodity')?.value || '').trim();
  const mode = document.getElementById('webArdentMode')?.value || 'sell';
  await runWebTableQuery(
    `/api/ardent/market?commodity=${encodeURIComponent(commodity)}&mode=${encodeURIComponent(mode)}`,
    'webArdentStatus', 'webArdentTableBody', 'Ardent Insight...', 'offers',
    o => `<tr><td>${escapeHtml(o.systemName || '')}</td><td>${escapeHtml(o.stationName || '')}</td><td>${escapeHtml(o.priceDisplay || '')}</td><td>${escapeHtml(o.quantityDisplay || '')}</td><td>${escapeHtml(o.maxLandingPad || '')}</td><td>${escapeHtml(o.distanceDisplay || '')}</td></tr>`
  );
}

export async function refreshWebEliteBgs() {
  const status = document.getElementById('webEliteBgsStatus');
  if (status) { status.hidden = false; status.textContent = 'EliteBGS...'; }
  try {
    const resp = await fetch('/api/bgs/refresh', { method: 'POST' });
    const data = await safeReadJson(resp);
    if (status) {
      status.hidden = false;
      status.textContent = (data && data.message) || (resp.ok ? '' : `HTTP ${resp.status}`);
    }
  } catch (err) {
    if (status) { status.hidden = false; status.textContent = String(err); }
  }
}

