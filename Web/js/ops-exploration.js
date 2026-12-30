// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/js/ops-exploration.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Web HUD exploration actions for DSSA, Boxel survey, Buckyball splits, jump sandbox presets, Codex scan, and Lore radar.
// -----------------------------------------------------------------------------

import { state } from './state.js';
import { copyWebQuickText, downloadWebApiFile, formatText, isRedactedValue, postWebJson, renderTableRows, runWebTableQuery, showToast } from './utils.js';
import { countTableBodyRows, selectSubTab, setSubTabBadge } from './subtabs.js';

export async function fetchWebNearestDssa() {
  selectSubTab('nav-spansh', 'deep');
  await runWebTableQuery(
    '/api/dssa/nearest',
    'webDeepSearchStatus', 'webDeepSearchTableBody', 'EDAstro DSSA...', 'carriers',
    [c => `${c.callsign || ''} ${c.name || ''}`.trim(), c => c.systemName || '', c => c.distanceDisplay || '', c => c.region || '']
  );
  setSubTabBadge('nav-spansh', 'deep', countTableBodyRows('webDeepSearchTableBody'));
}

export function renderWebBoxelSurvey(boxelInfo) {
  const card = document.getElementById('webBoxelCard');
  if (!card) return;
  card.hidden = false;
  if (!boxelInfo || !boxelInfo.boxelPrefix) {
    state.renderSigs.delete('webBoxelSurvey');
    state.lastBoxelInfo = null;
    const sumEl = document.getElementById('webBoxelSummary');
    const profEl = document.getElementById('webBoxelProfile');
    const heEl = document.getElementById('webBoxelHeliumBadge');
    const tbody = document.getElementById('webBoxelCandidatesBody');
    if (sumEl) sumEl.textContent = '';
    if (profEl) profEl.textContent = '';
    if (heEl) heEl.hidden = true;
    if (tbody) tbody.replaceChildren();
    return;
  }
  state.lastBoxelInfo = boxelInfo;
  card.hidden = false;
  const fl = state.flightTranslations || {};
  const cands = Array.isArray(boxelInfo.candidates) ? boxelInfo.candidates : [];
  const boxelSig = `${state.sectionLanguage}|${boxelInfo.boxelPrefix}|${boxelInfo.massCode}|${boxelInfo.cubeSizeLy}|${boxelInfo.currentIndex}|${boxelInfo.expectedProfileKey}|${boxelInfo.heliumRich ? 1 : 0}|` +
    cands.map(c => `${c.index}:${c.systemName}:${c.statusBadge}`).join('|');
  if (state.renderSigs.get('webBoxelSurvey') === boxelSig) return;
  state.renderSigs.set('webBoxelSurvey', boxelSig);

  const sumEl = document.getElementById('webBoxelSummary');
  const profEl = document.getElementById('webBoxelProfile');
  const heEl = document.getElementById('webBoxelHeliumBadge');
  if (sumEl) sumEl.textContent = formatText(fl.boxelSummaryFmt || '{0} · Mass {1} ({2} LY) · #{3}', boxelInfo.boxelPrefix, boxelInfo.massCode, boxelInfo.cubeSizeLy, boxelInfo.currentIndex);
  if (profEl) profEl.textContent = fl[boxelInfo.expectedProfileKey] || '';
  if (heEl) {
    heEl.textContent = fl.boxelHeliumRich || 'Helium-Rich Boxel';
    heEl.hidden = !boxelInfo.heliumRich;
  }
  renderTableRows('webBoxelCandidatesBody', cands, [
    c => c.index,
    c => c.systemName,
    c => c.statusBadge
  ], '');
}

export function copyNextWebBoxel() {
  const next = state.lastBoxelInfo?.nextCandidate;
  if (!next || isRedactedValue(next)) return;
  copyWebQuickText(next, `📋 ${next}`);
}

export async function checkWebBoxelSpansh() {
  const btn = document.getElementById('btnWebCheckBoxelSpansh');
  if (btn) btn.disabled = true;
  try {
    const data = await postWebJson('/api/exploration/boxel-check', {}, { silent: true });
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
      if (data.nextCandidate && !isRedactedValue(data.nextCandidate)) {
        copyWebQuickText(data.nextCandidate, null, true);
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

export async function controlWebBuckyball(action) {
  const res = await postWebJson('/api/buckyball/control', { action: action === 'reset' ? 'reset' : 'start' });
  if (res && res.success) {
    if (state.lastPayload && res.buckyballTimer)
      state.lastPayload.buckyballTimer = res.buckyballTimer;
    return true;
  }
  return false;
}

export function exportWebBuckyballCsv() {
  void downloadWebApiFile('/api/buckyball/export-csv', 'hudnopy-buckyball-splits.csv');
}

export function applyWebJumpSandboxPreset(preset) {
  const tel = state.lastJumpSandboxTelemetry || state.lastPayload?.jumpSandbox;
  const cargoInp = document.getElementById('webJumpSandboxCargo');
  const fuelInp = document.getElementById('webJumpSandboxFuel');
  if (!cargoInp || !fuelInp) return;
  const cap = tel ? Number(tel.CargoCapacityTons ?? tel.cargoCapacityTons ?? 64) : Number(cargoInp.max || 64);
  const rawMaxFuel = tel ? Number(tel.FuelMaxTons ?? tel.fuelMaxTons ?? 32) : Number(fuelInp.max || 32);
  const maxFuel = Number.isFinite(rawMaxFuel) && rawMaxFuel > 0 ? rawMaxFuel : 1;
  const curCargo = tel ? Number(tel.CurrentCargoTons ?? tel.currentCargoTons ?? 0) : 0;
  const curFuel = tel ? Number(tel.FuelMainTons ?? tel.fuelMainTons ?? 8) : 8;
  const rawPerJump = tel ? Number(tel.FsdMaxFuelPerJumpTons ?? tel.fsdMaxFuelPerJumpTons ?? 5) : 5;
  const perJump = Number.isFinite(rawPerJump) && rawPerJump > 0.1 ? rawPerJump : 5;
  if (preset === 'empty') {
    cargoInp.value = '0';
    fuelInp.value = maxFuel.toFixed(1);
  } else if (preset === 'full') {
    cargoInp.value = String(Math.max(0, Math.round(Number.isFinite(cap) ? cap : 64)));
    fuelInp.value = maxFuel.toFixed(1);
  } else if (preset === 'half') {
    fuelInp.value = (maxFuel * 0.5).toFixed(1);
  } else if (preset === 'fume') {
    fuelInp.value = Math.min(maxFuel, Math.max(0.5, perJump)).toFixed(1);
  } else {
    cargoInp.value = String(Math.min(Math.max(0, cap), Math.max(0, curCargo)));
    fuelInp.value = Math.min(maxFuel, Math.max(0, curFuel)).toFixed(1);
  }
}

export async function scanWebCodexHistory() {
  const btn = document.getElementById('btnWebScanCodexHistory');
  if (btn) btn.disabled = true;
  try {
    const res = await postWebJson('/api/exploration/codex-scan', {});
    if (res && res.success && res.codexTracker && state.lastPayload) {
      state.lastPayload.codexTracker = res.codexTracker;
      showToast((state.flightTranslations && state.flightTranslations.codexScanDoneToast) || 'Codex history scan completed.');
      return true;
    }
    return false;
  } finally {
    if (btn) btn.disabled = false;
  }
}

export async function toggleWebLoreVisited(id, currentVisited) {
  if (!id) return false;
  const res = await postWebJson('/api/exploration/lore-visited', { id, visited: !currentVisited });
  if (res && res.success && res.loreRadar && state.lastPayload) {
    state.lastPayload.loreRadar = res.loreRadar;
    showToast((state.flightTranslations && state.flightTranslations.loreVisitedToast) || 'Lore site status updated.');
    return true;
  }
  return false;
}
