// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/js/operations.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Spansh, Ardent, EDSM, EDAstro, BGS, Galpedia, journal history/export, wishlist, boxel, route feeder, and overlays.
// -----------------------------------------------------------------------------

import { state } from './state.js';
import { copyWebQuickText, fetchWithTimeout, formatCount, formatText, isRedactedValue, navigateToTabSection, parseCsvRow, postWebJson, renderTableRows, runWebTableQuery, safeCsvCell, safeHttpsUrl, safeReadJson, showToast, syncWebQuickToolsBadge } from './utils.js';
import { confirmTwoTapReset } from './ops-tactical.js';
import { countTableBodyRows, selectSubTab, setSubTabBadge } from './subtabs.js';

const _opsInFlight = new Set();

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
    const resp = await fetchWithTimeout('/api/galpedia/lookup', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ station })
    }, 20000);
    if (resp.status === 401) { location.replace('/login'); return; }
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
    const hasPublicStation = !isRedactedValue(targetStation);
    const rawInara = (entry && entry.InaraUrl) || (hasPublicStation ? `https://inara.cz/elite/station/?search=${encodeURIComponent(targetStation)}` : 'https://inara.cz/elite/stations/');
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
  selectSubTab('nav-spansh', 'services');
  await runWebTableQuery(
    `/api/spansh/nearest?service=${encodeURIComponent(serviceKey)}`,
    'webSpanshServiceStatus', 'webSpanshServiceTableBody', 'Spansh...', 'results',
    [r => r.systemName || '', r => r.stationName || '', r => r.distanceDisplay || '', r => r.landingPad || '']
  );
  setSubTabBadge('nav-spansh', 'services', countTableBodyRows('webSpanshServiceTableBody'));
}

export async function searchWebSpanshBodies() {
  selectSubTab('nav-spansh', 'deep');
  const q = (document.getElementById('webSpanshBodyQuery')?.value || '').trim();
  await runWebTableQuery(
    `/api/spansh/bodies?query=${encodeURIComponent(q)}`,
    'webDeepSearchStatus', 'webDeepSearchTableBody', 'Spansh Bodies...', 'results',
    [r => r.bodyName || '', r => r.systemName || '', r => r.distanceDisplay || '', r => r.materialsSummary || r.subType || '']
  );
  setSubTabBadge('nav-spansh', 'deep', countTableBodyRows('webDeepSearchTableBody'));
}

export async function searchWebSpanshCarriers(service) {
  selectSubTab('nav-spansh', 'deep');
  const sel = document.getElementById('webSpanshCarrierService');
  const chosen = service || (sel ? sel.value : 'Vista Genomics');
  await runWebTableQuery(
    `/api/spansh/carriers?service=${encodeURIComponent(chosen)}`,
    'webDeepSearchStatus', 'webDeepSearchTableBody', 'Spansh Carriers...', 'results',
    [r => r.callsign || '', r => r.systemName || '', r => r.distanceDisplay || '', r => r.servicesSummary || '']
  );
  setSubTabBadge('nav-spansh', 'deep', countTableBodyRows('webDeepSearchTableBody'));
}

export async function searchWebSpanshItem() {
  selectSubTab('nav-spansh', 'services');
  const query = (document.getElementById('webSpanshItemQuery')?.value || '').trim();
  const isShip = document.getElementById('webSpanshItemType')?.value === 'ship';
  const lyr = !!document.getElementById('webSpanshItemLyr')?.checked;
  await runWebTableQuery(
    `/api/spansh/item?query=${encodeURIComponent(query)}&isShip=${isShip}&lyr=${lyr}`,
    'webSpanshServiceStatus', 'webSpanshServiceTableBody', 'Spansh...', 'results',
    [r => r.systemName || '', r => r.stationName || '', r => r.distanceDisplay || '', r => r.landingPad || '']
  );
  setSubTabBadge('nav-spansh', 'services', countTableBodyRows('webSpanshServiceTableBody'));
}

export async function plotWebSpanshRoute() {
  selectSubTab('nav-route', 'spansh-route');
  const mode = document.getElementById('webSpanshRouteMode')?.value || 'neutron';
  const dest = (document.getElementById('webSpanshRouteDest')?.value || '').trim();
  const range = document.getElementById('webSpanshRouteRange')?.value || '50';
  const data = await runWebTableQuery(
    `/api/spansh/route?mode=${encodeURIComponent(mode)}&to=${encodeURIComponent(dest)}&range=${encodeURIComponent(range)}`,
    'webSpanshRouteStatus', 'webSpanshRouteTableBody', 'Spansh Route...', 'waypoints',
    [w => String(w.index || ''), w => w.systemName || '', w => w.distanceDisplay || '', w => w.details || '']
  );
  setSubTabBadge('nav-route', 'spansh-route', countTableBodyRows('webSpanshRouteTableBody'));
  if (data && Array.isArray(data.waypoints) && data.waypoints.length > 0 &&
      document.getElementById('webSpanshAutoCopy')?.checked) {
    const firstSys = data.waypoints[0]?.systemName;
    if (firstSys && !isRedactedValue(firstSys)) copyWebQuickText(firstSys, null, true);
  }
}

export async function plotWebSpanshTrade() {
  selectSubTab('inv-market', 'spansh-trade');
  await runWebTableQuery(
    '/api/spansh/trade',
    'webSpanshTradeStatus', 'webSpanshTradeTableBody', 'Spansh Trade...', 'hops',
    [h => String(h.hop || ''), h => h.routeDisplay || '', h => h.commodity || '', h => h.profitDisplay || '', h => h.distanceDisplay || '']
  );
  setSubTabBadge('inv-market', 'spansh-trade', countTableBodyRows('webSpanshTradeTableBody'));
}

export async function searchWebSpanshMining() {
  selectSubTab('ops-mining', 'rings');
  const mineral = document.getElementById('webSpanshMiningMineral')?.value || 'Platinum';
  await runWebTableQuery(
    `/api/spansh/mining?mineral=${encodeURIComponent(mineral)}`,
    'webSpanshMiningStatus', 'webSpanshMiningTableBody', 'Spansh Mining...', 'results',
    [r => r.systemName || '', r => r.ringName || '', r => r.ringType || '', r => r.distanceDisplay || '', r => r.signals || '']
  );
  setSubTabBadge('ops-mining', 'rings', countTableBodyRows('webSpanshMiningTableBody'));
}

export async function searchWebColonisationSupplier() {
  selectSubTab('ops-colonisation', 'suppliers');
  await runWebTableQuery(
    '/api/spansh/colonisation',
    'webColonisationSupplierStatus', 'webColonisationSupplierTableBody', 'Spansh Colonisation...', 'results',
    [r => r.systemName || '', r => r.stationName || '', r => r.distanceDisplay || '', r => r.landingPad || ''],
    data => `${data.commodity ? data.commodity + ' — ' : ''}${data.message || ''}`
  );
  setSubTabBadge('ops-colonisation', 'suppliers', countTableBodyRows('webColonisationSupplierTableBody'));
}

export async function fetchWebEdsmIntel() {
  if (_opsInFlight.has('edsmIntel')) return;
  const el = document.getElementById('webEdsmTrafficText');
  if (!el) return;
  _opsInFlight.add('edsmIntel');
  el.hidden = false;
  el.textContent = 'EDSM...';
  try {
    const resp = await fetchWithTimeout('/api/edsm/intel', {}, 20000);
    if (resp.status === 401) { location.replace('/login'); return; }
    const data = await safeReadJson(resp);
    if (!resp.ok || !data) {
      el.textContent = (data && data.message) || `EDSM HTTP ${resp.status}`;
      return;
    }
    if (data.success && data.intel) {
      const i = data.intel;
      const notePart = i.remoteComment ? ` · 📝 ${i.remoteComment}` : '';
      const opsT = state.operationsTranslations || {};
      el.textContent = formatText(
        opsT.edsmIntelSummaryFmt || 'EDSM {0}: Traffic {1}/24h ({2}/7d) · Deaths {3}/24h ({4}/7d)',
        i.systemName, i.trafficDay, i.trafficWeek, i.deathsDay, i.deathsWeek) + notePart;
      const noteInput = document.getElementById('webSystemNoteInput');
      if (noteInput && !noteInput.value.trim() && i.remoteComment) {
        noteInput.value = i.remoteComment;
      }
    } else {
      el.textContent = data.message || state.operationsTranslations?.edsmUnavailableMsg || 'EDSM unavailable';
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
    const data = await postWebJson('/api/colonisation/raven-sync', {}, { silent: true });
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
    const resp = await fetchWithTimeout('/api/materials/wishlist/toggle', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ materialId, target })
    }, 15000);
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
    const resp = await fetchWithTimeout('/api/deck/auto-context', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ enabled: Boolean(enabled) })
    }, 15000);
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
    showToast(state.operationsTranslations?.webCsvTooLargeToast || '⚠ CSV too large (max 2 MB)');
    input.value = '';
    return;
  }
  const reader = new FileReader();
  reader.onerror = () => {
    showToast(state.operationsTranslations?.webCsvReadErrorToast || '⚠ Error reading CSV file');
  };
  reader.onload = () => {
    const lines = String(reader.result || '').split(/\r?\n/).map(l => l.trim()).filter(Boolean);
    const tbody = document.getElementById('webSpanshRouteTableBody');
    const status = document.getElementById('webSpanshRouteStatus');
    if (lines.length < 2) showToast(state.operationsTranslations?.webCsvEmptyToast || '⚠ CSV is empty or has no data rows');
    const rawCsv = String(reader.result || '');
    if (rawCsv.trim()) {
      if (rawCsv.length > 1.4 * 1024 * 1024) {
        showToast(state.operationsTranslations?.webCsvTooLargeFeederToast || '⚠ CSV too large for route feeder import (max 1.4 MB)');
      } else {
        void postWebJson('/api/route-feeder/import', { text: rawCsv, sourceName: file.name || 'CSV Route' });
      }
    }
    if (!tbody || lines.length < 2) {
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
    state.renderSigs.delete('webSpanshRouteTableBody');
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
    if (rows.length > 0 && document.getElementById('webSpanshAutoCopy')?.checked && !isRedactedValue(rows[0].systemName)) {
      copyWebQuickText(rows[0].systemName, null, true);
    }
  };
  reader.readAsText(file);
  input.value = '';
}

export function toggleWebRoutePastePanel() {
  const panel = document.getElementById('webRoutePastePanel');
  if (!panel) return;
  panel.hidden = !panel.hidden;
  if (!panel.hidden) document.getElementById('webRoutePasteInput')?.focus();
}

export async function importWebPastedRoute() {
  const ta = document.getElementById('webRoutePasteInput');
  const raw = (ta?.value || '').trim();
  if (!raw) {
    showToast(state.operationsTranslations?.webPasteRouteFirstToast || '⚠ Paste a route list or CSV first');
    return;
  }
  try {
    const res = await postWebJson('/api/route-feeder/import', { text: raw, sourceName: 'Web Paste' }, { silent: true });
    if (res?.ok) {
      const panel = document.getElementById('webRoutePastePanel');
      if (panel) panel.hidden = true;
      showToast(`✓ ${res.message || 'Route loaded'}`);
    } else {
      showToast(`⚠ ${res?.message || 'No valid systems found'}`);
    }
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

export async function routeFeederWebAction(action, extra = {}) {
  try {
    const res = await postWebJson('/api/route-feeder/action', { action, ...extra }, { silent: true });
    if (res?.ok === false || res?.success === false) {
      if (res.message) showToast(`⚠ ${res.message}`);
      return;
    }
    const sys = res?.copiedSystem || res?.routeFeeder?.nextSystemName || '';
    if (action === 'copy' && sys && !isRedactedValue(sys)) {
      copyWebQuickText(sys);
    } else if (action === 'clear') {
      showToast('✓ Route cleared');
    }
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

export async function resetWebSessionStats() {
  if (!confirmTwoTapReset('session', state.dashboardTranslations?.sessionResetConfirm)) return;
  try {
    const resp = await fetchWithTimeout('/api/session/reset', { method: 'POST' }, 15000);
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
    const resp = await fetchWithTimeout('/api/journal/files', {}, 15000);
    if (resp.status === 401) { location.replace('/login'); return; }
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
    const resp = await fetchWithTimeout(url, {}, 20000);
    if (resp.status === 401) { location.replace('/login'); return; }
    const data = await safeReadJson(resp);
    if (mySeq !== state.webJournalHistorySeq || Boolean(file) !== state.webViewingHistoricalJournal) return;
    if (resp.ok && data && data.success && Array.isArray(data.events)) {
      state.webCurrentJournalEvents = data.events;
      const eventColumns = [ev => ev.Timestamp, ev => ev.EventType, ev => ev.Summary];
      renderTableRows('journalTableBody', data.events, eventColumns, state.explorationTranslations?.journalEmpty || '');
      const jBody = document.getElementById('journalTableBody');
      if (jBody) {
        for (const row of jBody.rows) {
          if (row.cells.length !== 3) continue;
          row.cells[0].style.fontFamily = 'Consolas,monospace';
          row.cells[0].style.color = 'var(--hud-muted)';
          row.cells[1].style.color = 'var(--hud-accent)';
          row.cells[1].style.fontWeight = '700';
        }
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
    const resp = await fetchWithTimeout('/api/expedition/analyze', { method: 'POST' }, 30000);
    if (resp.status === 401) { location.replace('/login'); return; }
    const data = await safeReadJson(resp);
    if (!resp.ok || !data) {
      el.textContent = `⚠ ${(data && data.message) || ('HTTP ' + resp.status)}`;
      return;
    }
    if (data.success && data.stats) {
      const st = data.stats;
      const opsT = state.operationsTranslations || {};
      el.textContent = formatText(
        opsT.expeditionStatsFmt || 'Journals: {0} · Jumps: {1} ({2} LY) · Systems: {3} · ELW/WW/AW: {4}/{5}/{6} · Exo: {7} · Missions: {8}',
        st.journalsScanned, st.totalJumps, Number(st.totalDistanceLy || 0).toFixed(1),
        st.uniqueSystems, st.earthLikeWorlds, st.waterWorlds, st.ammoniaWorlds,
        st.organicsAnalysed, st.missionsCompleted);
      const md = typeof data.markdown === 'string' ? data.markdown : '';
      const isRedacted = md === '[HIDDEN]' || md === '[REDACTED]';
      state.webLastExpeditionMarkdown = isRedacted ? '' : md;
      if (mdBtn) mdBtn.disabled = !state.webLastExpeditionMarkdown;
    } else {
      el.textContent = `⚠ ${data.message || state.operationsTranslations?.expeditionAnalysisFailed || 'Analysis failed'}`;
      state.webLastExpeditionMarkdown = '';
      if (mdBtn) mdBtn.disabled = true;
    }
  } catch (err) {
    el.textContent = String(err);
  } finally {
    _opsInFlight.delete('expeditionAnalyze');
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
        r => r.traderCategory ?? r.TraderCategory ?? r.category ?? r.Category,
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
  navigateToTabSection('nav', 'spansh-services');
  searchWebSpanshService('material_trader');
}

export function renderWebShipLockerFilter() {
  const items = Array.isArray(state.lastUnifiedOnFoot) ? state.lastUnifiedOnFoot : [];
  const q = (document.getElementById('webShipLockerSearch')?.value || '').trim().toLowerCase();
  const loc = document.getElementById('webOnFootLocationFilter')?.value || 'all';
  const bart = document.getElementById('webOnFootBartenderFilter')?.value || 'all';
  let filtered = items;
  if (loc === 'backpack') filtered = filtered.filter(i => (i.BackpackCount || 0) > 0);
  else if (loc === 'locker') filtered = filtered.filter(i => (i.ShipLockerCount || 0) > 0);
  if (bart !== 'all') {
    filtered = filtered.filter(i => (i.BartenderCategory || i.bartenderCategory || 'engineering') === bart);
  }
  if (q) {
    filtered = filtered.filter(i => `${i.DisplayName || ''} ${i.Type || ''} ${i.BartenderReason || ''}`.toLowerCase().includes(q));
  }
  const emptyText = (state.operationsTranslations && state.operationsTranslations.backpackEmpty) || '';
  const sig = `${state.sectionLanguage || ''}|${q}|${loc}|${bart}|${emptyText}|` +
    filtered.map(i => `${i.DisplayName || i.Name || ''}:${i.BackpackDisplay || ''}:${i.ShipLockerDisplay || ''}:${i.BartenderBadge || i.bartenderBadge || ''}:${i.BartenderReason || i.bartenderReason || ''}:${i.Type || ''}:${i.TotalDisplay || ''}:${i.LocationSummary || ''}:${i.DataSource || ''}`).join('|');
  if (state.renderSigs.get('backpackTableBody') === sig) return;
  state.renderSigs.set('backpackTableBody', sig);
  renderTableRows('backpackTableBody', filtered, [
    i => i.DisplayName || i.Name,
    i => i.BackpackDisplay || '—',
    i => i.ShipLockerDisplay || '—',
    i => i.BartenderBadge || i.bartenderBadge || '⚙ ENG',
    i => i.BartenderReason || i.bartenderReason || '—',
    i => i.Type || '—',
    i => i.TotalDisplay || '0',
    i => i.LocationSummary || '—',
    i => i.DataSource || '—'
  ], emptyText);
}

export async function searchWebArdentMarket(minDemandOverride = 0) {
  const ardentBtn = document.getElementById('tabBtnInvMarketArdent');
  if (ardentBtn && !ardentBtn.hidden) selectSubTab('inv-market', 'ardent');
  const commodity = (document.getElementById('webArdentCommodity')?.value || '').trim();
  const mode = document.getElementById('webArdentMode')?.value || 'sell';
  const parsedMin = Number(minDemandOverride);
  const minParam = Number.isFinite(parsedMin) && parsedMin > 0 ? `&minDemand=${Math.round(parsedMin)}` : '';
  await runWebTableQuery(
    `/api/ardent/market?commodity=${encodeURIComponent(commodity)}&mode=${encodeURIComponent(mode)}${minParam}`,
    'webArdentStatus', 'webArdentTableBody', 'Ardent Insight...', 'offers',
    [o => o.systemName || '', o => o.stationName || '', o => o.priceDisplay || '', o => o.quantityDisplay || '', o => o.maxLandingPad || '', o => o.distanceDisplay || '']
  );
  setSubTabBadge('inv-market', 'ardent', countTableBodyRows('webArdentTableBody'));
}

export async function resetWebShipIntegrity() {
  const res = await postWebJson('/api/ship/integrity/reset', {});
  if (res && res.ok) {
    const badge = document.getElementById('webShipIntegrityBadge');
    const summary = document.getElementById('webShipIntegritySummary');
    const si = res.shipIntegrity;
    if (si && summary) summary.textContent = si.statusSummary || si.StatusSummary || '100% (Nominal)';
    if (badge) {
      badge.textContent = (state.flightTranslations && state.flightTranslations.shipIntegrityRepairedToast) || 'Integrity reset to 100%';
      badge.style.color = 'var(--hud-accent)';
    }
    showToast((state.flightTranslations && state.flightTranslations.shipIntegrityRepairedToast) || 'Integrity reset to 100%');
  }
}

export async function markWebAsteroidRespawn(mode) {
  const ringEl = document.getElementById('webRespawnRingInput');
  const minEl = document.getElementById('webRespawnMineralInput');
  const action = mode === 'core' ? 'mark-core' : 'mark-laser';
  const res = await postWebJson('/api/mining/respawns', {
    action,
    ring: (ringEl?.value || '').trim(),
    mineral: (minEl?.value || '').trim()
  });
  if (res && res.success) {
    if (ringEl) ringEl.value = '';
    if (minEl) minEl.value = '';
    if (state.lastPayload) state.lastPayload.asteroidRespawns = res.respawns;
    showToast((state.operationsTranslations && state.operationsTranslations.asteroidRespawnSavedToast) || 'Respawn timer saved.');
    return true;
  }
  return false;
}

export async function deleteWebAsteroidRespawn(el) {
  const id = (el && el.dataset && el.dataset.respawnId ? el.dataset.respawnId : '').trim();
  if (!id) return false;
  const res = await postWebJson('/api/mining/respawns', { action: 'delete', id });
  if (res && res.success && state.lastPayload) {
    state.lastPayload.asteroidRespawns = res.respawns;
    return true;
  }
  return false;
}

export async function clearReadyWebAsteroidRespawns() {
  const res = await postWebJson('/api/mining/respawns', { action: 'clear-ready' });
  if (res && res.success && state.lastPayload) {
    state.lastPayload.asteroidRespawns = res.respawns;
    return true;
  }
  return false;
}

export async function searchArdentNoBulkTax(el) {
  const dsCommodity = (el && el.dataset && el.dataset.commodity ? el.dataset.commodity : '').trim();
  const dsMin = Number(el && el.dataset && el.dataset.minDemand ? el.dataset.minDemand : 0);
  const tax = state.lastPayload && state.lastPayload.bulkSalesTax;
  const items = tax && (tax.Items || tax.items);
  const top = Array.isArray(items) && items.length > 0 ? items[0] : null;
  const commodity = dsCommodity || (top ? (top.DisplayName || top.displayName || top.CommodityKey || top.commodityKey || '') : '').trim();
  const minDemand = Number.isFinite(dsMin) && dsMin > 0
    ? dsMin
    : (top ? Number(top.RecommendedMinDemand ?? top.recommendedMinDemand ?? 0) : 0);
  if (!commodity) return;

  navigateToTabSection('inventory', 'market');
  const input = document.getElementById('webArdentCommodity');
  if (input) input.value = commodity;
  const modeSel = document.getElementById('webArdentMode');
  if (modeSel) modeSel.value = 'sell';
  const ardentBtn = document.getElementById('tabBtnInvMarketArdent');
  if (ardentBtn && !ardentBtn.hidden) selectSubTab('inv-market', 'ardent');
  await searchWebArdentMarket(minDemand);
}

export async function refreshWebEliteBgs() {
  if (_opsInFlight.has('eliteBgs')) return;
  const status = document.getElementById('webEliteBgsStatus');
  const btn = document.getElementById('btnWebRefreshEliteBgs');
  _opsInFlight.add('eliteBgs');
  if (btn) btn.disabled = true;
  if (status) { status.hidden = false; status.textContent = 'EliteBGS...'; }
  try {
    const resp = await fetchWithTimeout('/api/bgs/refresh', { method: 'POST' }, 20000);
    if (resp.status === 401) { location.replace('/login'); return; }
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
      if (data?.success === false) return data.message || fl.spanshFactionSearchEmpty || '0';
      const count = Array.isArray(data?.results) ? data.results.length : 0;
      if (count === 0) return fl.spanshFactionSearchEmpty || (data?.message || '0');
      return formatText(fl.spanshFactionSearchCount || '{0} factions found', count);
    }
  );
}

export async function planWebShoppingTrip(loadRoute = false) {
  if (_opsInFlight.has('shopping-trip')) return;
  _opsInFlight.add('shopping-trip');
  selectSubTab('inv-engineers', 'wishlist');
  const sumEl = document.getElementById('webShoppingTripSummary');
  const wrapEl = document.getElementById('webShoppingTripWrap');
  const loadBtn = document.getElementById('btnWebLoadShoppingTripRoute');
  try {
    const data = await postWebJson('/api/wishlist/shopping-trip', { loadRoute: !!loadRoute }, { silent: true });
    if (!data || (data.success === false && !data.summaryText)) {
      if (data?.message) showToast(`⚠ ${data.message}`);
      return;
    }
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
      showToast(`⚠ ${data.summaryText || data.message || state.operationsTranslations?.shoppingTripEmpty || 'No stops'}`);
    }
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  } finally {
    _opsInFlight.delete('shopping-trip');
    setSubTabBadge('inv-engineers', 'wishlist',
      countTableBodyRows('webWishlistTableBody') + countTableBodyRows('webShoppingTripBody'));
  }
}

export async function loadWebShoppingTripRoute() {
  await planWebShoppingTrip(true);
}

export function findWebInterstellarFactors() {
  navigateToTabSection('nav', 'spansh-services');
  searchWebSpanshService('interstellar_factors');
}

export async function toggleWebNightMode() {
  const res = await postWebJson('/api/ui/night-mode', { toggle: true });
  if (res && res.success) {
    const nm = res.nightMode;
    const isOn = !!(nm && (nm.isActiveNow ?? nm.IsActiveNow));
    document.body.classList.toggle('night-red-shift', isOn);
    const themeMeta = document.getElementById('pwaThemeColor');
    if (themeMeta) themeMeta.setAttribute('content', isOn ? '#D93636' : (state.lastThemeAccent || '#FF7100'));
    const btn = document.getElementById('btnWebNightMode');
    if (btn) {
      btn.classList.toggle('night-active', isOn);
      btn.setAttribute('aria-pressed', isOn ? 'true' : 'false');
    }
    syncWebQuickToolsBadge();
    if (state.lastPayload && nm) state.lastPayload.nightMode = nm;
    const msg = isOn
      ? ((state.flightTranslations && state.flightTranslations.webNightModeOnToast) || 'Cockpit Red Shift: ON')
      : ((state.flightTranslations && state.flightTranslations.webNightModeOffToast) || 'Cockpit Red Shift: OFF');
    showToast(msg);
  }
}

export async function toggleWebPaintGuard() {
  const res = await postWebJson('/api/ship/integrity/paint-guard', { toggle: true });
  if (res && res.success && res.shipIntegrity && state.lastPayload) {
    state.lastPayload.shipIntegrity = res.shipIntegrity;
    const on = !!(res.shipIntegrity.protectZeroPaintjob ?? res.shipIntegrity.ProtectZeroPaintjob);
    const ft = state.flightTranslations || {};
    showToast(on ? (ft.paintGuardOnToast || '0% Paint Trophy Guard: ON') : (ft.paintGuardOffToast || '0% Paint Trophy Guard: OFF'));
    return true;
  }
  return false;
}

export async function findWebQuickFlipBuyer() {
  const qf = state.lastPayload?.stationQuickFlip;
  const items = qf ? (qf.Items || qf.items || []) : [];
  if (items.length === 0) return;
  const top = items[0];
  const input = document.getElementById('webArdentCommodity');
  const modeSel = document.getElementById('webArdentMode');
  if (input) input.value = top.DisplayName || top.displayName || top.CommodityKey || '';
  if (modeSel) modeSel.value = 'sell';
  const ardentBtn = document.getElementById('tabBtnInvMarketArdent');
  if (ardentBtn && !ardentBtn.hidden) selectSubTab('inv-market', 'ardent');
  await searchWebArdentMarket(Number(top.RecommendedMinDemand ?? top.recommendedMinDemand ?? 0));
}
