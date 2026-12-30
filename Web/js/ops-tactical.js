// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/js/ops-tactical.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Tactical combat, PIPs, watchlist, rescue/canopy, GCZ, checklist, AX, smuggling, and rare goods actions.
// -----------------------------------------------------------------------------

import { state } from './state.js';
import { copyWebQuickText, downloadWebApiFile, fetchWithTimeout, formatCount, formatText, isRedactedValue, postWebJson, safeReadJson, showToast } from './utils.js';
import { countTableBodyRows, selectSubTab, setSubTabBadge } from './subtabs.js';

let _wasWebDistressActive = false;

export function confirmTwoTapReset(key, promptText) {
  const now = Date.now();
  const until = state.webResetConfirmPending.get(key) || 0;
  if (until > now) {
    state.webResetConfirmPending.delete(key);
    return true;
  }
  state.webResetConfirmPending.set(key, now + 2500);
  showToast(`⚠ ${promptText || (state.deckTranslations?.confirmTapAgain || 'Tap again to confirm')}`);
  return false;
}

export async function resetWebCombatSession() {
  if (!confirmTwoTapReset('combat', state.dashboardTranslations?.sessionResetConfirm)) return;
  try {
    const resp = await fetchWithTimeout('/api/combat/reset', { method: 'POST' }, 15000);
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
    const resp = await fetchWithTimeout('/api/mining/reset', { method: 'POST' }, 15000);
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

let _pipPresetBusy = false;

export async function applyWebPipPreset(preset) {
  if (!preset || _pipPresetBusy) return;
  _pipPresetBusy = true;
  try {
    const data = await postWebJson('/api/pips/preset', { preset });
    if (data?.success) showToast(`⚡ PIP: ${preset}`);
    else if (!data?.message) showToast(`⚠ PIP: ${preset}`);
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  } finally {
    _pipPresetBusy = false;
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
  void downloadWebApiFile('/api/tactical/encounters/export', 'hudnopy-tactical-encounters.csv');
}

export async function archiveWebSessionLedger() {
  try {
    const data = await postWebJson('/api/session/ledger/archive', {});
    if (data?.success === false || data?.ok === false) {
      return;
    }
    showToast(data?.archived
      ? (state.dashboardTranslations?.ledgerArchivedOk || '💾 Session archived')
      : (state.dashboardTranslations?.ledgerResetOk || '🔄 Session reset'));
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

export function exportWebSessionLedgerCsv() {
  void downloadWebApiFile('/api/session/ledger/export?format=csv', 'hudnopy-session-ledger.csv');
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

export async function importWebTargetBuild() {
  selectSubTab('inv-outfitting', 'comparator');
  const inputEl = document.getElementById('webTargetBuildInput');
  const spec = (inputEl?.value || '').trim();
  try {
    const data = await postWebJson('/api/outfitting/target', { spec }, { silent: true });
    showToast(data?.success ? `✓ ${data.message || 'Imported'}` : `⚠ ${data?.message || 'Error'}`);
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

export async function clearWebTargetBuild() {
  selectSubTab('inv-outfitting', 'comparator');
  const inputEl = document.getElementById('webTargetBuildInput');
  try {
    const data = await postWebJson('/api/outfitting/target', { clear: true }, { silent: true });
    if (data?.success === false || data?.ok === false) {
      if (data.message) showToast(`⚠ ${data.message}`);
      return;
    }
    if (inputEl) inputEl.value = '';
    showToast(state.operationsTranslations?.webTargetBuildClearedToast || '✕ Target build cleared.');
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

export function copyWebRescueReport(kind) {
  const rescue = state.lastPayload?.emergencyRescue;
  if (!rescue) return;
  const text = kind === 'hull'
    ? (rescue.HullSealsText || rescue.hullSealsText || '')
    : (rescue.FuelRatsText || rescue.fuelRatsText || '');
  if (!text) return;
  copyWebQuickText(text, kind === 'hull' ? (state.operationsTranslations?.webHullSealsCopiedToast || '🦭 Hull Seals report copied') : (state.operationsTranslations?.webFuelRatsCopiedToast || '🐀 Fuel Rats report copied'));
}

export async function findWebRepairStation() {
  const btn = document.getElementById('btnWebFindRepair');
  if (btn) btn.disabled = true;
  try {
    const data = await postWebJson('/api/emergency/find-repair', {});
    if (data?.ok) {
      if (state.lastPayload && data.canopy) state.lastPayload.canopyBreach = data.canopy;
      renderWebSurvivalAndGcz({
        emergencyRescue: state.lastPayload?.emergencyRescue,
        canopyBreach: data.canopy,
        groundCz: state.lastPayload?.groundCz
      });
      const stn = data.canopy?.nearestRepairStation || data.canopy?.NearestRepairStation;
      showToast(stn ? `🔧 ${stn}` : (state.operationsTranslations?.webRepairSearchCompleteToast || '🔧 Search complete'));
    }
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  } finally {
    if (btn) btn.disabled = false;
  }
}

export function copyWebRepairSystem() {
  const canopy = state.lastPayload?.canopyBreach;
  const sys = canopy?.NearestRepairSystem || canopy?.nearestRepairSystem || '';
  if (!sys || isRedactedValue(sys)) return;
  copyWebQuickText(sys, `📋 ${sys}`);
}

export async function sendWebGczOutcome(outcome) {
  try {
    const data = await postWebJson('/api/gcz/outcome', { outcome });
    if (data?.ok) {
      if (state.lastPayload && data.gcz) state.lastPayload.groundCz = data.gcz;
      renderWebSurvivalAndGcz({ groundCz: data.gcz });
    }
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

export function renderWebSurvivalAndGcz(payload) {
  if (!payload) return;
  const rescue = payload.emergencyRescue;
  const canopy = payload.canopyBreach;
  const emStatusEl = document.getElementById('webEmergencyStatus');
  const isDistress = !!(rescue && (rescue.IsDistress ?? rescue.isDistress));
  const isCanopyActive = !!(canopy && (canopy.Active ?? canopy.active));
  if (emStatusEl && rescue) {
    const isCodeRed = rescue.IsCodeRed ?? rescue.isCodeRed;
    const standby = state.operationsTranslations?.webSurvivalStandby || 'Standby';
    const reason = rescue.DistressReason || rescue.distressReason || standby;
    const sys = rescue.StarSystem || rescue.starSystem || '---';
    const body = rescue.NearestBody || rescue.nearestBody || '';
    const fuelPct = Number(rescue.FuelPercent ?? rescue.fuelPercent ?? 100).toFixed(0);
    const hullPct = Number(rescue.HullPercent ?? rescue.hullPercent ?? 100).toFixed(0);
    emStatusEl.textContent = isDistress
      ? `⚠ ${reason} · ${sys} (${body})`
      : formatText(state.operationsTranslations?.webSurvivalStatusFmt || '{0} · {1} · Fuel {2}% · Hull {3}%', sys, body, fuelPct, hullPct);
    emStatusEl.style.color = isCodeRed ? 'var(--hud-danger)' : (isDistress ? 'var(--hud-secondary)' : 'var(--hud-muted)');
  }
  const anyDistress = isDistress || isCanopyActive;
  setSubTabBadge('flight-resources', 'integrity-rescue', anyDistress ? 1 : 0, { isAlert: anyDistress, customText: anyDistress ? '!' : '' });
  if (anyDistress && !_wasWebDistressActive) selectSubTab('flight-resources', 'integrity-rescue');
  _wasWebDistressActive = anyDistress;

  const canopyEl = document.getElementById('webCanopyProtocol');
  const copyRepairBtn = document.getElementById('btnWebCopyRepair');
  if (canopyEl && canopy) {
    const active = canopy.Active ?? canopy.active;
    canopyEl.textContent = canopy.GuidanceText || canopy.guidanceText || '';
    canopyEl.style.color = active ? 'var(--hud-danger)' : 'var(--hud-secondary)';
    if (copyRepairBtn) {
      const hasRepair = !!(canopy.NearestRepairSystem || canopy.nearestRepairSystem);
      copyRepairBtn.hidden = !hasRepair;
    }
  }

  const gcz = payload.groundCz;
  const gczStatusEl = document.getElementById('webGczStatus');
  const gczStatsEl = document.getElementById('webGczStats');
  if (gcz && gczStatusEl && gczStatsEl) {
    const active = gcz.Active ?? gcz.active;
    const rounds = gcz.SessionRounds ?? gcz.sessionRounds ?? 0;
    const wins = gcz.Wins ?? gcz.wins ?? 0;
    const losses = gcz.Losses ?? gcz.losses ?? 0;
    const kills = gcz.SessionKills ?? gcz.sessionKills ?? 0;
    const bonds = Number(gcz.SessionBondCredits ?? gcz.sessionBondCredits ?? 0);
    const cph = Number(gcz.CreditsPerHour ?? gcz.creditsPerHour ?? 0);
    const standby = state.operationsTranslations?.webSurvivalStandby || 'Standby';
    gczStatusEl.textContent = gcz.StatusText || gcz.statusText || standby;
    gczStatusEl.style.color = active ? 'var(--hud-accent)' : 'var(--hud-secondary)';
    gczStatsEl.textContent = formatText(
      state.operationsTranslations?.webGczStatsFmt || 'Rounds: {0} ({1}W / {2}L) · Kills: {3} · Bonds: {4} CR ({5} CR/h)',
      rounds,
      wins,
      losses,
      kills,
      formatCount(bonds),
      formatCount(cph)
    );
  }
}

export async function checklistWebAction(action, extra = {}) {
  try {
    const data = await postWebJson('/api/checklist/action', { action, ...extra });
    if (data?.ok && data.checklist) {
      renderWebFlightChecklist(data.checklist);
    }
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

export function renderWebFlightChecklist(snap) {
  const host = document.getElementById('webChecklistItems');
  const sumEl = document.getElementById('webChecklistSummary');
  const profEl = document.getElementById('webChecklistProfile');
  if (!host || !sumEl || !snap) return;

  const profileId = snap.ProfileId || snap.profileId || 'standard';
  if (profEl && profEl.value !== profileId) profEl.value = profileId;

  const warnings = Number(snap.AutoWarningCount ?? snap.autoWarningCount ?? 0);
  const done = Number(snap.CompletedCount ?? snap.completedCount ?? 0);
  const total = Number(snap.TotalCount ?? snap.totalCount ?? 0);
  sumEl.textContent = snap.StatusSummary || snap.statusSummary || '';
  sumEl.style.color = warnings > 0 ? 'var(--hud-danger)' : (total > 0 && done === total ? 'var(--hud-ok)' : 'var(--hud-secondary)');
  setSubTabBadge('flight-resources', 'checklist', Math.max(0, total - done), { isAlert: warnings > 0 });

  const items = snap.Items || snap.items || [];
  const sig = `${profileId}|${done}|${total}|` + items.map(i => `${i.Id || i.id}:${(i.IsComplete ?? i.isComplete) ? 1 : 0}:${i.StatusDetail || i.statusDetail}`).join('|');
  if (host.dataset.sig === sig) return;
  host.dataset.sig = sig;

  host.replaceChildren();
  for (const item of items) {
    const id = item.Id || item.id || '';
    const isComplete = !!(item.IsComplete ?? item.isComplete);
    const label = item.Label || item.label || '';
    const detail = item.StatusDetail || item.statusDetail || '';
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'deck-button';
    btn.style.cssText = 'min-height:38px;width:100%;display:flex;justify-content:space-between;align-items:center;gap:8px;padding:6px 10px;text-align:left;';
    btn.dataset.action = 'checklist-toggle';
    btn.dataset.itemId = id;

    const left = document.createElement('span');
    left.textContent = `${isComplete ? '☑' : '☐'} ${label}`;
    left.style.fontWeight = '700';
    left.style.color = isComplete ? 'var(--hud-ok)' : 'var(--hud-text)';

    const right = document.createElement('span');
    right.textContent = detail;
    right.style.cssText = 'font-size:0.75rem;color:var(--hud-muted);';

    btn.append(left, right);
    host.appendChild(btn);
  }
}

export async function refreshWebCarrierArbitrage() {
  const btn = document.getElementById('btnWebCarrierArbitrage');
  if (btn) btn.disabled = true;
  try {
    const res = await postWebJson('/api/carrier/arbitrage', {}, { silent: true });
    showToast(`${res?.ok ? '✓' : '⚠'} ${res?.message || 'Checked'}`);
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  } finally {
    if (btn) btn.disabled = false;
  }
}

export async function axWebAction(action) {
  try {
    const res = await postWebJson('/api/tactical/ax/action', { action });
    if (res?.ok) showToast(action === 'reset' ? (state.operationsTranslations?.webAxResetToast || '🔄 AX reset') : (state.operationsTranslations?.webAxCausticClearedToast || '✓ Caustic cleared'));
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

export async function clearWebRareGoods() {
  try {
    const res = await postWebJson('/api/trade/rares/clear', {});
    if (res?.ok) showToast(state.operationsTranslations?.webRareGoodsClearedToast || '✓ Rare goods cleared');
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

let _nearbyRareTimer = null;
let _nearbyRareAbort = null;
let _nearbyRareSeq = 0;

if (typeof window !== 'undefined') {
  window.addEventListener('pagehide', () => {
    if (_nearbyRareTimer) {
      clearTimeout(_nearbyRareTimer);
      _nearbyRareTimer = null;
    }
    if (_nearbyRareAbort) {
      try { _nearbyRareAbort.abort(); } catch { }
      _nearbyRareAbort = null;
    }
  });
}

export function clearWebNearbyRareGoodsForPrivacy(message) {
  if (_nearbyRareTimer) {
    clearTimeout(_nearbyRareTimer);
    _nearbyRareTimer = null;
  }
  ++_nearbyRareSeq;
  if (_nearbyRareAbort) {
    try { _nearbyRareAbort.abort(); } catch { }
    _nearbyRareAbort = null;
  }
  const body = document.getElementById('webNearbyRareBody');
  const statusEl = document.getElementById('webNearbyRareStatus');
  if (body) body.replaceChildren();
  if (statusEl) statusEl.textContent = message || state.operationsTranslations?.rareFinderPrivacyHidden || 'Nearby rare goods hidden under Streamer Privacy.';
}

export function refreshWebNearbyRareGoods(debounceMs = 0) {
  if (_nearbyRareTimer) {
    clearTimeout(_nearbyRareTimer);
    _nearbyRareTimer = null;
  }

  const runFetch = async () => {
    const body = document.getElementById('webNearbyRareBody');
    const statusEl = document.getElementById('webNearbyRareStatus');
    if (!body || !statusEl) return;

    const seq = ++_nearbyRareSeq;
    if (_nearbyRareAbort) {
      try { _nearbyRareAbort.abort(); } catch { }
    }
    const ac = typeof AbortController !== 'undefined' ? new AbortController() : null;
    _nearbyRareAbort = ac;
    const timer = ac ? setTimeout(() => ac.abort(), 15000) : null;

    try {
      const q = encodeURIComponent((document.getElementById('webNearbyRareSearch')?.value || '').trim());
      const maxLy = encodeURIComponent(document.getElementById('webNearbyRareMaxLy')?.value || '150');
      const maxLs = encodeURIComponent(document.getElementById('webNearbyRareMaxLs')?.value || '5000');
      const largePad = document.getElementById('webNearbyRareLargePad')?.checked ? '1' : '0';
      const excludePermit = document.getElementById('webNearbyRareExcludePermit')?.checked === false ? '0' : '1';
      const excludeIllegal = document.getElementById('webNearbyRareExcludeIllegal')?.checked ? '1' : '0';

      const resp = await fetch(
        `/api/trade/rares/nearby?q=${q}&maxLy=${maxLy}&maxLs=${maxLs}&largePad=${largePad}&excludePermit=${excludePermit}&excludeIllegal=${excludeIllegal}&limit=30`,
        ac ? { signal: ac.signal } : undefined
      );
      if (resp.status === 401) { location.replace('/login'); return; }
      const data = await safeReadJson(resp);
      if (!resp.ok || !data) {
        if (seq === _nearbyRareSeq) {
          state.lastNearbyRareTriggerSig = '';
          state.nearbyRareRetryAfterMs = Date.now() + 15000;
          statusEl.textContent = `⚠ ${(data && data.message) || ('HTTP ' + resp.status)}`;
        }
        return;
      }
      if (seq !== _nearbyRareSeq) return;
      state.nearbyRareRetryAfterMs = 0;

      const ops = state.operationsTranslations || {};
      if (data.redacted) {
        body.replaceChildren();
        statusEl.textContent = ops.rareFinderPrivacyHidden || 'Nearby rare goods hidden under Streamer Privacy.';
        setSubTabBadge('inv-cargo', 'rares-finder', 0);
        return;
      }

      const items = Array.isArray(data.items) ? data.items : [];
      if (items.length === 0) {
        statusEl.textContent = ops.rareFinderEmpty || 'No rare goods match your current filters.';
      } else if (data.usingLivePosition) {
        const tpl = ops.rareFinderStatusFromSystem || '{0} nearby rare goods from {1}';
        statusEl.textContent = formatText(tpl, items.length, data.referenceSystem || 'Sol');
      } else {
        const tpl = ops.rareFinderStatusFromSol || '{0} nearby rare goods (Sol fallback — jump or log in for live position)';
        statusEl.textContent = formatText(tpl, items.length);
      }

      body.replaceChildren();
      for (const item of items) {
        const tr = document.createElement('tr');
        const tdComm = document.createElement('td');
        tdComm.textContent = item.commodityName ?? '';

        const tdSys = document.createElement('td');
        const sysName = item.systemName ?? '';
        const copyBtn = document.createElement('button');
        copyBtn.type = 'button';
        copyBtn.className = 'deck-button';
        copyBtn.style.minHeight = '38px';
        copyBtn.style.padding = '4px 10px';
        copyBtn.dataset.action = 'copy-nearby-rare-system';
        copyBtn.dataset.arg = sysName;
        copyBtn.textContent = `📋 ${sysName}`;
        tdSys.appendChild(copyBtn);

        const tdStation = document.createElement('td');
        tdStation.textContent = item.stationName ?? '';

        const tdDist = document.createElement('td');
        tdDist.textContent = item.distanceLyDisplay ?? '';

        const tdLs = document.createElement('td');
        tdLs.textContent = item.arrivalLsDisplay ?? '';

        const tdPad = document.createElement('td');
        tdPad.textContent = item.padSize ?? '';

        const tdAlloc = document.createElement('td');
        tdAlloc.textContent = item.allocationDisplay ?? '';

        const tdFlags = document.createElement('td');
        tdFlags.textContent = item.flagsDisplay ?? '';

        tr.append(tdComm, tdSys, tdStation, tdDist, tdLs, tdPad, tdAlloc, tdFlags);
        body.appendChild(tr);
      }
      setSubTabBadge('inv-cargo', 'rares-finder', countTableBodyRows('webNearbyRareBody'));
    } catch (err) {
      // Transient abort or network interruption: back off auto-retries and surface status.
      if (seq === _nearbyRareSeq) {
        state.lastNearbyRareTriggerSig = '';
        state.nearbyRareRetryAfterMs = Date.now() + 15000;
        const msg = err && err.name === 'AbortError'
          ? 'Request timed out.'
          : (err && err.message ? err.message : String(err));
        statusEl.textContent = `⚠ ${msg}`;
      }
    } finally {
      if (timer) clearTimeout(timer);
      if (_nearbyRareAbort === ac) _nearbyRareAbort = null;
    }
  };

  if (debounceMs > 0) {
    _nearbyRareTimer = setTimeout(runFetch, debounceMs);
  } else {
    runFetch();
  }
}

export function copyWebNearbyRareSystem(systemName) {
  if (!systemName || isRedactedValue(systemName)) return;
  copyWebQuickText(systemName);
}

export async function adjustWebNotoriety(action) {
  const res = await postWebJson('/api/notoriety/adjust', { action });
  if (res && res.success && res.notoriety && state.lastPayload) {
    state.lastPayload.notorietyTracker = res.notoriety;
    return true;
  }
  return false;
}

export async function auditWebSlfCrew() {
  const btn = document.getElementById('btnWebAuditSlfCrew');
  if (btn) btn.disabled = true;
  try {
    const res = await postWebJson('/api/slf-crew/audit', {});
    if (res && res.success && res.slfCrew && state.lastPayload) {
      state.lastPayload.slfCrew = res.slfCrew;
      showToast((state.operationsTranslations && state.operationsTranslations.slfCrewAuditDoneToast) || 'SLF crew historical audit complete.');
      return true;
    }
    return false;
  } finally {
    if (btn) btn.disabled = false;
  }
}

export async function clearWebCombatPostMortem() {
  const res = await postWebJson('/api/combat/post-mortem/clear', {});
  if (res && res.success) {
    if (state.lastPayload && res.combatPostMortem)
      state.lastPayload.combatPostMortem = res.combatPostMortem;
    showToast((state.operationsTranslations && state.operationsTranslations.postMortemClearToast) || 'Post-mortem history cleared.');
    return true;
  }
  return false;
}

export async function controlWebAfkGuardian(action) {
  const payload = action === 'ack' ? { acknowledge: true } : { toggle: true };
  const res = await postWebJson('/api/afk-guardian/control', payload);
  if (res && res.success && res.afkGuardian && state.lastPayload) {
    state.lastPayload.afkGuardian = res.afkGuardian;
    if (action === 'ack') {
      const ft = state.flightTranslations || {};
      showToast(ft.afkGuardianAckToast || 'AFK Guardian alarm silenced.');
    }
    return true;
  }
  return false;
}

export async function auditWebCqcHistory() {
  const btn = document.getElementById('btnWebAuditCqc');
  if (btn) btn.disabled = true;
  try {
    const res = await postWebJson('/api/cqc/audit', {});
    if (res && res.success && res.cqcTracker && state.lastPayload) {
      state.lastPayload.cqcTracker = res.cqcTracker;
      showToast((state.operationsTranslations && state.operationsTranslations.cqcAuditDoneToast) || 'CQC history audit complete.');
      return true;
    }
    return false;
  } finally {
    if (btn) btn.disabled = false;
  }
}

export async function logWebCqcMatch() {
  const mapEl = document.getElementById('webCqcMapInput');
  const killsEl = document.getElementById('webCqcKillsInput');
  const deathsEl = document.getElementById('webCqcDeathsInput');
  const wonEl = document.getElementById('chkWebCqcWon');
  const kills = Math.max(0, Math.round(Number(killsEl?.value || 0) || 0));
  const deaths = Math.max(0, Math.round(Number(deathsEl?.value || 0) || 0));
  const res = await postWebJson('/api/cqc/match', {
    mode: 'CQC',
    map: (mapEl?.value || '').trim() || 'Arena Match',
    kills,
    deaths,
    won: !!wonEl?.checked
  }, { silent: true });
  if (res && res.success && res.cqcTracker && state.lastPayload) {
    state.lastPayload.cqcTracker = res.cqcTracker;
    if (mapEl) mapEl.value = '';
    showToast(`✓ CQC: ${kills}K / ${deaths}D`);
    return true;
  }
  if (res && res.success === false && res.message) showToast(`⚠ ${res.message}`);
  return false;
}
