// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/js/operations.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Spansh, Ardent, EDSM, EDAstro, BGS, Galpedia, journal history/export, wishlist, and health overlays.
// -----------------------------------------------------------------------------

import { state } from './state.js';
import { formatCount, formatText, parseCsvRow, postWebJson, renderTableRows, runWebTableQuery, safeCsvCell, safeHttpsUrl, safeReadJson, showToast, switchTab, updateSectionTabs } from './utils.js';

const _opsInFlight = new Set();

function confirmTwoTapReset(key, promptText) {
  const now = Date.now();
  const until = state.webResetConfirmPending.get(key) || 0;
  if (until > now) {
    state.webResetConfirmPending.delete(key);
    return true;
  }
  state.webResetConfirmPending.set(key, now + 2500);
  showToast(`⚠ ${promptText || (state.deckTranslations?.tapAgainConfirm || 'Tap again to confirm')}`);
  return false;
}

export function initOperationsListeners() {
  document.addEventListener('keydown', e => {
    if (e.key !== 'Escape') return;
    closeWebServiceHealthOverlay();
    closeWebIssuesOverlay();
  });
  for (const [id, closeFn] of [['webServiceHealthOverlay', closeWebServiceHealthOverlay], ['webIssuesOverlay', closeWebIssuesOverlay]]) {
    const ov = document.getElementById(id);
    if (ov) {
      ov.addEventListener('click', e => {
        if (e.target === ov) closeFn();
      });
    }
  }
}

export async function lookupWebGalpedia() {
  const inp = document.getElementById('webGalpediaInput');
  const station = inp ? inp.value.trim() : '';
  const sumEl = document.getElementById('webGalpediaSummary');
  const fl = (state.lastPayload && state.lastPayload.flightTranslations) || {};
  const mySeq = ++state.galpediaLookupSeq;
  state.webGalpediaManualPending = Date.now() + 30000;
  if (sumEl) {
    sumEl.textContent = formatText(fl.galpediaLoading || 'Searching Galpedia for {0}...', station || '...');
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
      state.webGalpediaManualPending = 0;
      state.lastPayload.galpedia = { isLoading: false, entry: data.entry };
      renderWebGalpedia(state.lastPayload, true);
    } else if (sumEl) {
      state.webGalpediaManualPending = Date.now() + 8000;
      sumEl.textContent = (data && data.message) || formatText(fl.galpediaNotFound || 'No historical biography or lore entry found for {0}.', station || '...');
    }
  } catch (err) {
    if (mySeq !== state.galpediaLookupSeq) return;
    state.webGalpediaManualPending = Date.now() + 8000;
    if (sumEl) sumEl.textContent = `⚠ ${err?.message || err}`;
  }
}

export async function speakWebGalpedia(stop) {
  return postWebJson('/api/galpedia/speak', { stop: !!stop });
}

export function renderWebGalpedia(payload, forceManual = false) {
  if (!forceManual && Number(state.webGalpediaManualPending) > Date.now()) return;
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
    sumEl.textContent = formatText(fl.galpediaLoading || 'Searching Galpedia for {0}...', curStation || '...');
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
    sumEl.textContent = formatText(fl.galpediaNotFound || 'No historical biography or lore entry found for {0}.', entry.StationName);
    if (wikiLink) wikiLink.hidden = true;
    return;
  }
  const sub = entry.Subtitle ? ` · ${entry.Subtitle}` : '';
  const src = entry.Source ? ` [${entry.Source}]` : '';
  headEl.textContent = `${entry.Title}${sub}${src}`;
  headEl.hidden = false;
  sumEl.textContent = entry.Summary || '';
  if (wikiLink) {
    const safeWikiUrl = safeHttpsUrl(entry.ArticleUrl || '');
    wikiLink.href = safeWikiUrl || '#';
    wikiLink.hidden = !safeWikiUrl;
  }
}

export async function refreshWebGalaxyStatus() {
  return postWebJson('/api/galaxy-status/refresh', {});
}


export async function searchWebSpanshService(serviceKey) {
  await runWebTableQuery(
    `/api/spansh/nearest?service=${encodeURIComponent(serviceKey)}`,
    'webSpanshServiceStatus', 'webSpanshServiceTableBody', 'Spansh...', 'results',
    [r => r.systemName || '', r => r.stationName || '', r => r.distanceDisplay || '', r => r.landingPad || '']
  );
}

export async function searchWebSpanshBodies() {
  const q = (document.getElementById('webSpanshBodyQuery')?.value || '').trim();
  await runWebTableQuery(
    `/api/spansh/bodies?query=${encodeURIComponent(q)}`,
    'webDeepSearchStatus', 'webDeepSearchTableBody', 'Spansh Bodies...', 'results',
    [r => r.bodyName || '', r => r.systemName || '', r => r.distanceDisplay || '', r => r.materialsSummary || r.subType || '']
  );
}

export async function searchWebSpanshCarriers(service) {
  const sel = document.getElementById('webSpanshCarrierService');
  const chosen = service || (sel ? sel.value : 'Vista Genomics');
  await runWebTableQuery(
    `/api/spansh/carriers?service=${encodeURIComponent(chosen)}`,
    'webDeepSearchStatus', 'webDeepSearchTableBody', 'Spansh Carriers...', 'results',
    [r => r.callsign || '', r => r.systemName || '', r => r.distanceDisplay || '', r => r.servicesSummary || '']
  );
}

export async function searchWebSpanshItem() {
  const query = (document.getElementById('webSpanshItemQuery')?.value || '').trim();
  const isShip = document.getElementById('webSpanshItemType')?.value === 'ship';
  const lyr = !!document.getElementById('webSpanshItemLyr')?.checked;
  await runWebTableQuery(
    `/api/spansh/item?query=${encodeURIComponent(query)}&isShip=${isShip}&lyr=${lyr}`,
    'webSpanshServiceStatus', 'webSpanshServiceTableBody', 'Spansh...', 'results',
    [r => r.systemName || '', r => r.stationName || '', r => r.distanceDisplay || '', r => r.landingPad || '']
  );
}

export async function plotWebSpanshRoute() {
  const mode = document.getElementById('webSpanshRouteMode')?.value || 'neutron';
  const dest = (document.getElementById('webSpanshRouteDest')?.value || '').trim();
  const range = document.getElementById('webSpanshRouteRange')?.value || '50';
  const data = await runWebTableQuery(
    `/api/spansh/route?mode=${encodeURIComponent(mode)}&to=${encodeURIComponent(dest)}&range=${encodeURIComponent(range)}`,
    'webSpanshRouteStatus', 'webSpanshRouteTableBody', 'Spansh Route...', 'waypoints',
    [w => String(w.index || ''), w => w.systemName || '', w => w.distanceDisplay || '', w => w.details || '']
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
    [h => String(h.hop || ''), h => h.routeDisplay || '', h => h.commodity || '', h => h.profitDisplay || '', h => h.distanceDisplay || '']
  );
}

export async function searchWebSpanshMining() {
  const mineral = document.getElementById('webSpanshMiningMineral')?.value || 'Platinum';
  await runWebTableQuery(
    `/api/spansh/mining?mineral=${encodeURIComponent(mineral)}`,
    'webSpanshMiningStatus', 'webSpanshMiningTableBody', 'Spansh Mining...', 'results',
    [r => r.systemName || '', r => r.ringName || '', r => r.ringType || '', r => r.distanceDisplay || '', r => r.signals || '']
  );
}

export async function searchWebColonisationSupplier() {
  await runWebTableQuery(
    '/api/spansh/colonisation',
    'webColonisationSupplierStatus', 'webColonisationSupplierTableBody', 'Spansh Colonisation...', 'results',
    [r => r.systemName || '', r => r.stationName || '', r => r.distanceDisplay || '', r => r.landingPad || ''],
    data => `${data.commodity ? data.commodity + ' — ' : ''}${data.message || ''}`
  );
}

export async function fetchWebEdsmIntel() {
  if (_opsInFlight.has('edsmIntel')) return;
  const el = document.getElementById('webEdsmTrafficText');
  if (!el) return;
  _opsInFlight.add('edsmIntel');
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
  } finally {
    _opsInFlight.delete('edsmIntel');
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
    const res = await postWebJson('/api/services/refresh', {});
    if (res && res.success !== false && res.ok !== false) showToast('✓');
  } catch (err) {
    console.error('Error refreshing external services:', err);
    showToast(`⚠ ${String(err)}`);
  } finally {
    if (btn) btn.disabled = false;
  }
}

export async function syncWebRavenColonial() {
  const btn = document.getElementById('btnWebSyncRaven');
  if (btn) btn.disabled = true;
  try {
    const data = await postWebJson('/api/colonisation/raven-sync', {});
    const stEl = document.getElementById('webRavenStatus');
    if (stEl && data?.message) {
      stEl.textContent = data.message;
      stEl.hidden = false;
    }
    if (data?.message) showToast(`${data.success ? '✓' : '⚠'} ${data.message}`);
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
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
  if (_opsInFlight.has('wishlistToggle')) return;
  const materialId = state.webSelectedMaterialId;
  if (!materialId) {
    showToast(state.materialTranslations?.wishlistToggle || 'Select a material row first');
    return;
  }
  const btn = document.getElementById('btnWebToggleWishlist');
  _opsInFlight.add('wishlistToggle');
  if (btn) btn.disabled = true;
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
  } finally {
    _opsInFlight.delete('wishlistToggle');
    if (btn) btn.disabled = false;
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
  reader.onerror = () => {
    showToast('⚠ Error reading CSV file');
  };
  reader.onload = () => {
    const lines = String(reader.result || '').split(/\r?\n/).map(l => l.trim()).filter(Boolean);
    const tbody = document.getElementById('webSpanshRouteTableBody');
    const status = document.getElementById('webSpanshRouteStatus');
    if (!tbody || lines.length < 2) {
      if (lines.length < 2) showToast('⚠ CSV is empty or has no data rows');
      return;
    }
    const rows = [];
    const maxDisplay = 1000;
    const totalDataLines = lines.length - 1;
    const maxRows = Math.min(lines.length, maxDisplay + 1);
    for (let i = 1; i < maxRows; i++) {
      const cols = parseCsvRow(lines[i]);
      if (!cols[0]) continue;
      rows.push({ index: i, systemName: cols[0], distanceDisplay: cols[1] ? `${cols[1]} LY` : '—', details: cols.slice(2).filter(Boolean).join(' · ') });
    }
    renderTableRows('webSpanshRouteTableBody', rows, [
      w => String(w.index),
      w => w.systemName,
      w => w.distanceDisplay,
      w => w.details
    ], '');
    const wrap = tbody.closest('.table-scroll');
    if (wrap) wrap.hidden = rows.length === 0;
    const truncNote = totalDataLines > maxDisplay ? ` (showing first ${maxDisplay} of ${totalDataLines})` : '';
    if (status) status.textContent = `${file.name} (${rows.length})${truncNote}`;
    if (rows.length > 0 && document.getElementById('webSpanshAutoCopy')?.checked && navigator.clipboard) {
      navigator.clipboard.writeText(rows[0].systemName).catch(() => { });
    }
  };
  reader.readAsText(file);
  input.value = '';
}

export async function resetWebSessionStats() {
  if (!confirmTwoTapReset('session', state.dashboardTranslations?.sessionResetConfirm)) return;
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
    if (document.activeElement === sel) return;
    const liveLabel = state.operationsTranslations?.journalLiveSession || 'Live session';
    const nextOpts = [['', liveLabel], ...(data.files || []).map(f => [f.name, f.label])];
    if (sel.options.length === nextOpts.length &&
        nextOpts.every(([v, l], idx) => sel.options[idx].value === v && sel.options[idx].textContent === l)) {
      return;
    }
    sel.replaceChildren();
    for (const [val, lbl] of nextOpts) {
      const opt = document.createElement('option');
      opt.value = val;
      opt.textContent = lbl;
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
    } else {
      state.webViewingHistoricalJournal = false;
      sel.value = '';
      showToast(`⚠ ${(data && data.message) || ('HTTP ' + resp.status)}`);
    }
  } catch (err) {
    if (mySeq !== state.webJournalHistorySeq) return;
    state.webViewingHistoricalJournal = false;
    sel.value = '';
    showToast(`⚠ ${String(err)}`);
  }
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
  if (_opsInFlight.has('expeditionAnalyze')) return;
  const el = document.getElementById('webExpeditionSummary');
  const mdBtn = document.getElementById('btnWebExportExpeditionMd');
  if (!el) return;
  _opsInFlight.add('expeditionAnalyze');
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
  } finally {
    _opsInFlight.delete('expeditionAnalyze');
  }
}

export async function resetWebCombatSession() {
  if (!confirmTwoTapReset('combat', state.dashboardTranslations?.sessionResetConfirm)) return;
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
  if (!confirmTwoTapReset('mining', state.dashboardTranslations?.sessionResetConfirm)) return;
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
  const cores = document.getElementById('webMiningTargetCores')?.value || '';
  const parsedMin = parseInt(document.getElementById('webMiningMinPercent')?.value ?? '25', 10);
  const minPercent = Number.isFinite(parsedMin) ? Math.max(1, Math.min(100, parsedMin)) : 25;
  try {
    const res = await postWebJson('/api/mining/filter', { targets, minPercent, cores });
    if (res && res.success !== false)
      showToast(state.inputTranslations?.webMiningFilterApplied || 'Mining filter applied');
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

export async function applyWebPipPreset(preset) {
  if (!preset) return;
  try {
    const data = await postWebJson('/api/pips/preset', { preset });
    showToast(`${data?.success ? '⚡' : '⚠'} PIP: ${preset}`);
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

export async function saveWebWatchlistTag() {
  const pilotName = (document.getElementById('webWatchlistPilot')?.value || '').trim();
  if (!pilotName) return;
  const tag = document.getElementById('webWatchlistTag')?.value || '';
  const notes = (document.getElementById('webWatchlistNotes')?.value || '').trim();
  try {
    const data = await postWebJson('/api/tactical/watchlist', { pilotName, tag, notes });
    if (data?.success) showToast(`🏷 ${pilotName} [${tag || 'cleared'}]`);
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

export function exportWebEncountersCsv() {
  window.open('/api/tactical/encounters/export', '_blank', 'noopener');
}

export async function archiveWebSessionLedger() {
  try {
    const data = await postWebJson('/api/session/ledger/archive', {});
    showToast(data?.archived ? '💾 Session archived' : '🔄 Session reset');
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

export function exportWebSessionLedgerCsv() {
  window.open('/api/session/ledger/export?format=csv', '_blank', 'noopener');
}

export async function toggleWebFlightRecording() {
  try {
    const data = await postWebJson('/api/recorder/record/toggle', {});
    if (data?.message) showToast(`${data.success ? '⏺' : '⚠'} ${data.message}`);
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

export async function controlWebFlightReplay(action, speed) {
  try {
    const body = speed !== undefined ? { action, speed: Number(speed) } : { action };
    const data = await postWebJson('/api/recorder/replay/control', body);
    if (data?.status?.statusText) showToast(data.status.statusText);
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

export async function updateWebWishlist(action) {
  const mySeq = ++state.webWishlistUpdateSeq;
  const bpId = document.getElementById('webEngineeringBlueprint')?.value || '';
  try {
    const data = await postWebJson('/api/wishlist/update', { action, blueprintId: bpId });
    if (mySeq !== state.webWishlistUpdateSeq) return;
    if (data && data.success && Array.isArray(data.rows)) {
      renderTableRows('webWishlistTableBody', data.rows, [
        r => r.materialName ?? r.MaterialName,
        r => r.category ?? r.Category,
        r => formatCount(r.required ?? r.Required),
        r => formatCount(r.owned ?? r.Owned),
        r => r.statusDisplay ?? r.StatusDisplay
      ], '');
    }
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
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
    [c => `${c.callsign || ''} ${c.name || ''}`.trim(), c => c.systemName || '', c => c.distanceDisplay || '', c => c.region || '']
  );
}

export async function searchWebArdentMarket() {
  const commodity = (document.getElementById('webArdentCommodity')?.value || '').trim();
  const mode = document.getElementById('webArdentMode')?.value || 'sell';
  await runWebTableQuery(
    `/api/ardent/market?commodity=${encodeURIComponent(commodity)}&mode=${encodeURIComponent(mode)}`,
    'webArdentStatus', 'webArdentTableBody', 'Ardent Insight...', 'offers',
    [o => o.systemName || '', o => o.stationName || '', o => o.priceDisplay || '', o => o.quantityDisplay || '', o => o.maxLandingPad || '', o => o.distanceDisplay || '']
  );
}

export async function refreshWebEliteBgs() {
  if (_opsInFlight.has('eliteBgs')) return;
  const status = document.getElementById('webEliteBgsStatus');
  const btn = document.getElementById('btnWebRefreshEliteBgs');
  _opsInFlight.add('eliteBgs');
  if (btn) btn.disabled = true;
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
  } finally {
    _opsInFlight.delete('eliteBgs');
    if (btn) btn.disabled = false;
  }
}

export async function searchWebSpanshFactions() {
  const input = document.getElementById('webFactionSearchInput');
  const q = (input?.value || '').trim();
  const fl = state.flightTranslations || {};
  await runWebTableQuery(
    `/api/spansh/factions?q=${encodeURIComponent(q)}`,
    'webFactionSearchStatus',
    'webFactionSearchTableBody',
    'Spansh...',
    'results',
    [
      r => r.name || '',
      r => r.systemCount ?? 0,
      r => r.controlledCount ?? 0,
      r => r.allegiance || '—',
      r => r.government || '—',
      r => r.topSystemsDisplay || '—'
    ],
    data => {
      const count = Array.isArray(data?.results) ? data.results.length : 0;
      if (count === 0) return fl.spanshFactionSearchEmpty || (data?.message || '0');
      return formatText(fl.spanshFactionSearchCount || '{0} factions found', count);
    }
  );
}

// =========================================================================
// Commander Logbook & Timed Macros (v0.8.0)
// =========================================================================

function getSelectedWebLogbookEntry() {
  const entries = Array.isArray(state.lastPayload?.logbookEntries) ? state.lastPayload.logbookEntries : [];
  if (entries.length === 0) return null;
  const sel = document.getElementById('webLogbookEntrySelect');
  const id = sel?.value || '';
  return entries.find(e => (e.id ?? e.Id) === id) || entries[0];
}

export function onWebLogbookEntrySelected() {
  const entry = getSelectedWebLogbookEntry();
  const preview = document.getElementById('webLogbookPreview');
  if (preview) preview.value = entry ? (entry.markdown ?? entry.Markdown ?? '') : '';
}

export async function generateWebLogbook(useAi) {
  if (_opsInFlight.has('logbookGen')) return;
  _opsInFlight.add('logbookGen');
  const btn0 = document.getElementById('btnWebLogbookGenZero');
  const btnAi = document.getElementById('btnWebLogbookGenAi');
  const statusEl = document.getElementById('webLogbookStatus');
  if (btn0) btn0.disabled = true;
  if (btnAi) btnAi.disabled = true;
  try {
    const scope = document.getElementById('webLogbookScopeSelect')?.value || 'session';
    const res = await postWebJson('/api/logbook/generate', { scope, useAi: !!useAi });
    const data = await safeReadJson(res);
    if (statusEl) {
      statusEl.textContent = data?.message || (res.ok ? 'OK' : `HTTP ${res.status}`);
    }
    if (res.ok && data?.success && data.entry) {
      showToast(`✓ ${data.entry.title || 'Logbook'}`);
      const preview = document.getElementById('webLogbookPreview');
      if (preview) preview.value = data.entry.markdown || '';
    } else if (data?.message) {
      showToast(`⚠ ${data.message}`);
    }
  } catch (err) {
    if (statusEl) statusEl.textContent = `⚠ ${err?.message || err}`;
  } finally {
    _opsInFlight.delete('logbookGen');
    if (btn0) btn0.disabled = false;
    if (btnAi) btnAi.disabled = false;
  }
}

export async function copyWebLogbookFormat(kind) {
  const entry = getSelectedWebLogbookEntry();
  if (!entry) return;
  const text = kind === 'inara' ? (entry.inaraBbCode ?? entry.InaraBbCode ?? '') : (entry.markdown ?? entry.Markdown ?? '');
  if (!text) return;
  try {
    await navigator.clipboard.writeText(text);
    showToast(kind === 'inara' ? '✓ Inara BBCode copied' : '✓ Markdown copied');
  } catch {
    showToast('⚠ Clipboard blocked');
  }
}

export function downloadWebLogbookMarkdown() {
  const entry = getSelectedWebLogbookEntry();
  const md = entry ? (entry.markdown ?? entry.Markdown ?? '') : '';
  if (!entry || !md) return;
  const blob = new Blob([md], { type: 'text/markdown;charset=utf-8' });
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = `HUDnopy_Logbook_${entry.scope ?? entry.Scope ?? 'session'}_${(entry.createdUtc ?? entry.CreatedUtc ?? '').slice(0, 10) || 'entry'}.md`;
  document.body.appendChild(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}

export async function deleteWebLogbookEntry() {
  const entry = getSelectedWebLogbookEntry();
  if (!entry) return;
  try {
    const res = await postWebJson('/api/logbook/delete', { id: entry.id ?? entry.Id });
    if (res.ok) showToast('🗑 Logbook entry removed');
  } catch { /* ignore */ }
}

export async function runWebTimedMacroSteps(steps) {
  if (!steps) return;
  const cmd = steps.includes(',') && !steps.startsWith('Seq:') && !steps.startsWith('Macro:')
    ? `Seq:${steps}`
    : steps;
  try {
    const res = await fetch(`/api/command/${encodeURIComponent(cmd)}`, { method: 'POST', credentials: 'same-origin' });
    const data = await safeReadJson(res);
    showToast(data?.message ? (data.success ? `✓ ${data.message}` : `⚠ ${data.message}`) : 'OK');
  } catch (err) {
    showToast(`⚠ ${err?.message || err}`);
  }
}

export async function cancelWebTimedMacro() {
  try {
    const res = await postWebJson('/api/macro/cancel', {});
    if (res.ok) showToast('⏹ Macro stopped');
  } catch { /* ignore */ }
}

export function appendWebMacroStep(token) {
  const input = document.getElementById('webMacroStepsInput');
  if (!input || !token) return;
  const cur = input.value.trim();
  input.value = cur ? `${cur}, ${token}` : token;
}

export function addWebMacroSelectedAction() {
  const action = document.getElementById('webMacroActionSelect')?.value || '';
  if (!action) return;
  const repeat = document.getElementById('webMacroRepeatSelect')?.value || '1';
  appendWebMacroStep(['2', '3', '4'].includes(repeat) ? `${action}*${repeat}` : action);
}

export function addWebMacroSelectedDelay() {
  const ms = document.getElementById('webMacroDelaySelect')?.value || '1000';
  appendWebMacroStep(`DELAY:${ms}`);
}

export function loadWebMacroPreset() {
  const preset = document.getElementById('webMacroPresetSelect')?.value || 'Macro:TakeoffSequence';
  const input = document.getElementById('webMacroStepsInput');
  if (!input) return;
  const map = {
    'Macro:TakeoffSequence': 'LandingGearToggle, DELAY:2000, ResetPowerDistribution, IncreaseEnginesPower*4, UseBoostJuice',
    'Macro:LandingPrep': 'SetSpeedZero, DELAY:150, LandingGearToggle, DELAY:150, ShipSpotLightToggle',
    'Macro:ExplorationFss': 'SetSpeedZero, DELAY:200, PlayerHUDModeToggle, DELAY:150, ExplorationFSSEnter',
    'Macro:CombatPosture': 'ResetPowerDistribution, IncreaseSystemsPower*2, IncreaseWeaponsPower*2, DeployHardpointToggle',
    'Macro:EscapePosture': 'ResetPowerDistribution, IncreaseSystemsPower*2, IncreaseEnginesPower*2, UseBoostJuice',
    'Macro:SilentEscape': 'ToggleButtonUpInput, DeployHeatSink, UseBoostJuice'
  };
  input.value = map[preset] || preset;
}

export async function saveWebTimedMacro() {
  const triggerPhrase = (document.getElementById('webMacroTriggerInput')?.value || '').trim();
  const steps = (document.getElementById('webMacroStepsInput')?.value || '').trim();
  const spokenConfirmation = (document.getElementById('webMacroConfirmInput')?.value || '').trim();
  if (!triggerPhrase || !steps) {
    showToast('⚠ Trigger & steps required');
    return;
  }
  try {
    const res = await postWebJson('/api/voice-macros', { action: 'add', triggerPhrase, steps, spokenConfirmation });
    const data = await safeReadJson(res);
    if (res.ok && data?.success) {
      document.getElementById('webMacroTriggerInput').value = '';
      document.getElementById('webMacroStepsInput').value = '';
      document.getElementById('webMacroConfirmInput').value = '';
      showToast(`✓ ${state.operationsTranslations?.webMacroSavedMsg || 'Saved'}`);
    } else {
      showToast(`⚠ ${data?.message || `HTTP ${res.status}`}`);
    }
  } catch (err) {
    showToast(`⚠ ${err?.message || err}`);
  }
}

export async function deleteWebTimedMacro(index) {
  try {
    const res = await postWebJson('/api/voice-macros', { action: 'delete', index: Number(index) });
    const data = await safeReadJson(res);
    showToast(res.ok ? '🗑 Macro removed' : `⚠ ${data?.message || res.status}`);
  } catch { /* ignore */ }
}

export async function resetWebTimedMacros() {
  try {
    const res = await postWebJson('/api/voice-macros', { action: 'reset' });
    if (res.ok) showToast('↺ Macros reset');
  } catch { /* ignore */ }
}

export async function planWebShoppingTrip(loadRoute = false) {
  const sumEl = document.getElementById('webShoppingTripSummary');
  const wrapEl = document.getElementById('webShoppingTripWrap');
  const loadBtn = document.getElementById('btnWebLoadShoppingTripRoute');
  try {
    const data = await postWebJson('/api/wishlist/shopping-trip', { loadRoute: !!loadRoute });
    state.lastShoppingTrip = data;
    if (sumEl) {
      const notes = [data.summaryText, data.odysseyWarning, data.spanshSkippedWarning].filter(Boolean);
      sumEl.textContent = notes.join(' · ');
      sumEl.hidden = notes.length === 0;
    }
    const stops = Array.isArray(data.stops) ? data.stops : [];
    if (data.success && stops.length > 0) {
      renderTableRows('webShoppingTripBody', stops, [
        st => st.index,
        st => st.role,
        st => st.systemName,
        st => st.stationOrBase
      ], '');
      if (wrapEl) wrapEl.hidden = false;
      if (loadBtn) loadBtn.hidden = false;
      showToast(loadRoute ? `🧭 ${data.summaryText}` : `✓ ${data.summaryText}`);
    } else {
      if (wrapEl) wrapEl.hidden = true;
      if (loadBtn) loadBtn.hidden = true;
      showToast(`⚠ ${data.summaryText || state.operationsTranslations?.shoppingTripEmpty || 'No stops'}`);
    }
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

export async function loadWebShoppingTripRoute() {
  await planWebShoppingTrip(true);
}

export function renderWebBoxelSurvey(boxelInfo) {
  const card = document.getElementById('webBoxelCard');
  if (!card) return;
  if (!boxelInfo || !boxelInfo.boxelPrefix) {
    card.hidden = true;
    state.lastBoxelInfo = null;
    return;
  }
  state.lastBoxelInfo = boxelInfo;
  card.hidden = false;
  const fl = state.flightTranslations || {};
  const sumEl = document.getElementById('webBoxelSummary');
  const profEl = document.getElementById('webBoxelProfile');
  const heEl = document.getElementById('webBoxelHeliumBadge');
  if (sumEl) sumEl.textContent = `${boxelInfo.boxelPrefix} · Mass ${boxelInfo.massCode} (${boxelInfo.cubeSizeLy} AL) · #${boxelInfo.currentIndex}`;
  if (profEl) profEl.textContent = fl[boxelInfo.expectedProfileKey] || '';
  if (heEl) {
    heEl.textContent = fl.boxelHeliumRich || 'Boxel Rico en Helio';
    heEl.hidden = !boxelInfo.heliumRich;
  }
  const cands = Array.isArray(boxelInfo.candidates) ? boxelInfo.candidates : [];
  renderTableRows('webBoxelCandidatesBody', cands, [
    c => c.index,
    c => c.systemName,
    c => c.statusBadge
  ], '');
}

export function copyNextWebBoxel() {
  const next = state.lastBoxelInfo?.nextCandidate;
  if (!next) return;
  navigator.clipboard?.writeText(next).then(
    () => showToast(`📋 ${next}`),
    () => showToast(next)
  );
}

export async function checkWebBoxelSpansh() {
  const btn = document.getElementById('btnWebCheckBoxelSpansh');
  if (btn) btn.disabled = true;
  try {
    const data = await postWebJson('/api/exploration/boxel-check', {});
    if (data && data.success && Array.isArray(data.candidates)) {
      if (state.lastBoxelInfo) {
        state.lastBoxelInfo.candidates = data.candidates;
        state.lastBoxelInfo.nextCandidate = data.nextCandidate || state.lastBoxelInfo.nextCandidate;
      }
      renderTableRows('webBoxelCandidatesBody', data.candidates, [
        c => c.index,
        c => c.systemName,
        c => c.statusBadge
      ], '');
      if (data.nextCandidate) {
        navigator.clipboard?.writeText(data.nextCandidate).catch(() => {});
        showToast(`✓ ${data.nextCandidate}`);
      }
    } else {
      showToast(`⚠ ${data?.message || 'Spansh disabled'}`);
    }
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  } finally {
    if (btn) btn.disabled = false;
  }
}


